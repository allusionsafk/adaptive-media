using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace AdaptiveMedia;

/// <summary>Reads sustained-health evidence from one running player and feeds it
/// to that attempt's classifier.
///
/// It uses its own diagnostics connection, separate from the startup monitor, for
/// two reasons: a query that times out leaves a connection in an unknown state,
/// so an unresponsive player is detected by dropping and reconnecting this one
/// rather than by corrupting the startup monitor's; and the startup-health path
/// stays exactly as it was. It connects only after the startup monitor has, so it
/// can never take the player's first connection.
///
/// One sample per <see cref="PlaybackHealthPolicy.SampleInterval"/>, a fixed
/// handful of properties, no per-frame work, and nothing retained beyond the
/// classifier's bounded state.</summary>
public sealed class PlaybackHealthMonitor
{
    /// <summary>mpv properties read per sample. Each exists in mpv 0.35+; any the
    /// running build does not report is simply absent from the sample.</summary>
    public static readonly string[] Properties =
    [
        "time-pos", "duration", "pause", "paused-for-cache", "seeking", "eof-reached",
        "estimated-vf-fps", "container-fps",
        "frame-drop-count", "decoder-frame-drop-count", "mistimed-frame-count", "vo-delayed-frame-count",
    ];

    private readonly string _pipeName;
    private readonly PlaybackHealthPolicy _policy;
    private readonly PlaybackHealthClassifier _classifier;
    private readonly object _gate = new();
    private volatile string? _endFileReason;
    private volatile bool _fileEventsConnected;
    private long? _currentPlaylistEntry;
    private long _fileEpoch;
    private long _lastAnsweredEpoch;
    private bool _playlistPositionVerified;
    private (int Index, long EntryId)? _playlistItem;
    private bool _runtimeQueueDiffers;
    private (long Epoch, double Position)? _recoveryStopAnchor;
    internal IReadOnlyList<string>? ExpectedPlaylist { get; init; }

    public PlaybackHealthMonitor(long attemptId, string pipeName, string runtime, PlaybackHealthPolicy? policy = null)
    {
        _pipeName = pipeName;
        _policy = policy ?? PlaybackHealthPolicy.Default;
        _classifier = new(attemptId, _policy);
        Runtime = runtime;
    }

    public long AttemptId => _classifier.AttemptId;
    /// <summary>Which runtime this attempt ran on, for diagnostics only.</summary>
    public string Runtime { get; }
    public bool StopRequested { get; private set; }
    /// <summary>Why the player said the file ended, if it said so before exiting.</summary>
    public string? EndFileReason => _endFileReason;
    internal bool FileEventsConnected => _fileEventsConnected;
    public event Action<PlaybackHealthTransition>? Transitioned;

    public bool RecoveryStop { get; private set; }
    public void MarkStopRequested() => StopRequested = true;
    /// <summary>Save a proven single-file position before stopping our player.
    /// The terminal loss of the playing flag during quit does not erase it.</summary>
    internal bool TryMarkRecoveryStop()
    {
        lock (_gate)
        {
            if (ExpectedPlaylist?.Count != 1 || Snapshot().ResumePosition is not double position) return false;
            RecoveryStop = true;
            _recoveryStopAnchor = (_fileEpoch, position);
            return true;
        }
    }

    public PlaybackHealthSnapshot Snapshot()
    {
        lock (_gate)
        {
            var snapshot = _classifier.Snapshot() with { RuntimeQueueDiffers = _runtimeQueueDiffers };
            if (ExpectedPlaylist is not { } expected) return snapshot;
            if (_recoveryStopAnchor is { } anchor && anchor.Epoch == _fileEpoch)
                return snapshot with { ResumePosition = anchor.Position };
            if (_playlistPositionVerified && _lastAnsweredEpoch == _fileEpoch && _playlistItem is { } item &&
                snapshot.ResumePosition is not null)
                return snapshot with { ResumePlaylistIndex = expected.Count > 1 ? item.Index : null };
            return snapshot with { ResumePosition = null };
        }
    }

    public void Finish(TimeSpan at, bool processStarted, int exitCode)
    {
        PlaybackHealthTransition? transition;
        lock (_gate)
            transition = _classifier.Finish(new PlaybackEnd { AttemptId = AttemptId, At = at,
                ProcessStarted = processStarted, ExitCode = exitCode, StopRequested = StopRequested, RecoveryStop = RecoveryStop,
                EndFileReason = _endFileReason, SampleMatchesFinalFile = _lastAnsweredEpoch == _fileEpoch });
        if (transition is not null) Transitioned?.Invoke(transition);
    }

    /// <summary>Keep terminal evidence between polls. The attempt drains this
    /// connection after the player exits, within its own short deadline.</summary>
    internal async Task ListenForFileEventsAsync(CancellationToken token)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (!pipe.IsConnected)
            {
                try { await pipe.ConnectAsync(connectTimeout.Token); }
                catch (IOException) { await Task.Delay(100, connectTimeout.Token); }
            }
            _fileEventsConnected = true;
            if (ExpectedPlaylist is not null)
            {
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                await writer.WriteLineAsync("""{"command":["observe_property",1,"playlist"]}""".AsMemory(), connectTimeout.Token);
            }
            using var reader = new StreamReader(pipe);
            while (await reader.ReadLineAsync(token) is { } line)
            {
                try
                {
                    using var message = JsonDocument.Parse(line);
                    ObserveFileEvent(message.RootElement);
                }
                catch (JsonException) { /* Continue reading after a malformed message. */ }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException) { }
    }

    private void ObserveFileEvent(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("event", out var name) ||
            name.ValueKind != JsonValueKind.String) return;
        long? entry = message.TryGetProperty("playlist_entry_id", out var id) && id.ValueKind == JsonValueKind.Number &&
            id.TryGetInt64(out long value) ? value : null;
        switch (name.GetString())
        {
            case "start-file" when entry is not null:
                lock (_gate)
                {
                    _currentPlaylistEntry = entry;
                    _endFileReason = null;
                    _fileEpoch++;
                }
                break;
            case "end-file" when _currentPlaylistEntry is null || entry == _currentPlaylistEntry:
                if (message.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                    _endFileReason = reason.GetString();
                break;
            case "property-change" when ExpectedPlaylist is { } expected && message.TryGetProperty("name", out var property) &&
                property.ValueKind == JsonValueKind.String && property.GetString() == "playlist":
                message.TryGetProperty("data", out var data);
                bool matches = TryMatchPlaylist(data, expected, out var item);
                lock (_gate)
                {
                    // An empty notification before load is not evidence of an
                    // expanded queue. An observed different queue is evidence.
                    if (matches) _runtimeQueueDiffers = false;
                    else if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0) _runtimeQueueDiffers = true;
                    if (matches && item is null && RecoveryStop) break;
                    if (_playlistItem == item) break;
                    _playlistItem = item;
                    _fileEpoch++;
                }
                break;
        }
    }

    private static bool TryMatchPlaylist(JsonElement value, IReadOnlyList<string> expected, out (int Index, long EntryId)? playing)
    {
        playing = null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != expected.Count) return false;
        for (int i = 0; i < expected.Count; i++)
        {
            var item = value[i];
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("filename", out var file) ||
                file.ValueKind != JsonValueKind.String || file.GetString() != expected[i])
            {
                playing = null;
                return false;
            }
            if (!item.TryGetProperty("playing", out var active) || active.ValueKind != JsonValueKind.True) continue;
            if (playing is not null || !item.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out long entry) || entry < 0)
            {
                playing = null;
                return false;
            }
            playing = (i, entry);
        }
        return true;
    }

    public async Task RunAsync(Task startupMonitorConnected, Stopwatch clock, CancellationToken token)
    {
        await Task.WhenAny(startupMonitorConnected, Task.Delay(Timeout.Infinite, token));
        MpvIpc? ipc = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                long fileEpoch;
                (int Index, long EntryId)? item;
                lock (_gate)
                {
                    fileEpoch = _fileEpoch;
                    item = _playlistItem is { } active && (_currentPlaylistEntry is null || active.EntryId == _currentPlaylistEntry)
                        ? active : null;
                }
                (var sample, var verified, ipc) = await ReadAsync(ipc, clock, item, token);
                if (token.IsCancellationRequested) return;
                PlaybackHealthTransition? transition = null;
                lock (_gate)
                {
                    // A poll straddling a playlist transition cannot describe either file reliably.
                    if (fileEpoch == _fileEpoch)
                    {
                        if (sample.Responsive)
                        {
                            _lastAnsweredEpoch = fileEpoch;
                            _playlistPositionVerified = verified;
                        }
                        // Discard the old recovery anchor when item proof is lost,
                        // even if normal health telemetry still answers.
                        long sourceEpoch = fileEpoch * 2 + (_playlistPositionVerified && _lastAnsweredEpoch == fileEpoch ? 1 : 0);
                        transition = _classifier.Observe(ExpectedPlaylist is null ? sample : sample with { SourceEpoch = sourceEpoch });
                    }
                }
                if (transition is not null) Transitioned?.Invoke(transition);
                await Task.Delay(_policy.SampleInterval, token);
            }
        }
        catch (OperationCanceledException) { }
        finally { if (ipc is not null) await ipc.DisposeAsync(); }
    }

    private static async Task<bool> IsPlayingAsync(MpvIpc ipc, (int Index, long EntryId) item, CancellationToken token)
    {
        if (await ipc.CommandAsync(["get_property", "playlist-playing-pos"], token) is not { ValueKind: JsonValueKind.Number } position ||
            !position.TryGetInt32(out int index) || index != item.Index) return false;
        string property = FormattableString.Invariant($"playlist/{item.Index}/id");
        return await ipc.CommandAsync(["get_property", property], token) is { ValueKind: JsonValueKind.Number } id &&
            id.TryGetInt64(out long entry) && entry == item.EntryId;
    }

    private async Task<(PlaybackHealthSample Sample, bool Verified, MpvIpc? Ipc)> ReadAsync(MpvIpc? ipc, Stopwatch clock,
        (int Index, long EntryId)? item, CancellationToken token)
    {
        var values = new Dictionary<string, JsonElement>(Properties.Length);
        // An unanswered poll has been unanswered since it was sent, not since its
        // timeout expired; stamping it at the send keeps freeze timing honest.
        TimeSpan sent = clock.Elapsed;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(_policy.SampleInterval * 3);
        bool verified = false;
        try
        {
            if (ipc is null)
            {
                ipc = new MpvIpc(_pipeName);
                await ipc.ConnectAsync(timeout.Token);
            }
            // Bracket the time and duration reads on the same connection, so
            // delayed file events cannot pair one item's time with another.
            bool matchedBefore = item is { } before && await IsPlayingAsync(ipc, before, timeout.Token);
            foreach (string name in Properties)
                if (await ipc.CommandAsync(["get_property", name], timeout.Token) is { } value) values[name] = value;
            verified = matchedBefore && item is { } after && await IsPlayingAsync(ipc, after, timeout.Token);
        }
        // Including while the attempt is being cancelled: a player closing breaks
        // this connection as a matter of course, and observing health must never
        // be able to fail the playback it is only watching.
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or
            JsonException or InvalidOperationException or UnauthorizedAccessException or ObjectDisposedException)
        {
            // No answer inside the budget. The connection is discarded, never
            // reused mid-reply, and this poll is recorded as unanswered.
            if (ipc is not null) await ipc.DisposeAsync();
            return (new PlaybackHealthSample { AttemptId = AttemptId, At = sent, Responsive = false }, false, null);
        }
        return (Normalize(AttemptId, clock.Elapsed, values), verified, ipc);
    }

    /// <summary>Turn raw property replies into a sample. Only values of the
    /// expected JSON type are used; anything else is "not observed".</summary>
    public static PlaybackHealthSample Normalize(long attemptId, TimeSpan at, IReadOnlyDictionary<string, JsonElement> values)
    {
        double? Number(string name) => values.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetDouble(out double d) && double.IsFinite(d) ? d : null;
        long? Count(string name) => values.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt64(out long l) && l >= 0 ? l : null;
        bool? Flag(string name) => values.TryGetValue(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;
        return new PlaybackHealthSample
        {
            AttemptId = attemptId, At = at, Responsive = true,
            Position = Number("time-pos"), Duration = Number("duration"),
            Paused = Flag("pause"), PausedForCache = Flag("paused-for-cache"), Seeking = Flag("seeking"),
            EofReached = Flag("eof-reached"),
            FrameRate = Number("estimated-vf-fps") ?? Number("container-fps"),
            OutputDrops = Count("frame-drop-count"), DecoderDrops = Count("decoder-frame-drop-count"),
            MistimedFrames = Count("mistimed-frame-count"), DelayedFrames = Count("vo-delayed-frame-count"),
        };
    }
}
