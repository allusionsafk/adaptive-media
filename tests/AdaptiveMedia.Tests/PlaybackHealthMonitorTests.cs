using AdaptiveMedia;
using System.Diagnostics;
using System.IO.Pipes;

/// <summary>The health sampler watches playback; it must never be able to fail it.
/// A player that closes its diagnostics connection, or one that never answers,
/// ends the sampler quietly.</summary>
internal static class PlaybackHealthMonitorTests
{
    public static async Task<int> RunAsync(Action<bool, string> check)
    {
        int count = 0;
        void Check(bool v, string m) { count++; check(v, "HEALTH SAMPLER: " + m); }
        var fast = new PlaybackHealthPolicy { SampleInterval = TimeSpan.FromMilliseconds(50) };

        // No player at the other end, cancelled while polling.
        {
            var monitor = new PlaybackHealthMonitor(1, "adaptive-absent-" + Guid.NewGuid().ToString("N"), "stable player", fast);
            using var cancellation = new CancellationTokenSource(250);
            var run = monitor.RunAsync(Task.CompletedTask, Stopwatch.StartNew(), cancellation.Token);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Check(run.IsCompletedSuccessfully, "a player that never answers ends the sampler quietly");
        }

        // A player that answers and then vanishes mid-poll, exactly as one closing does.
        {
            string pipeName = "adaptive-closing-" + Guid.NewGuid().ToString("N");
            using var cancellation = new CancellationTokenSource();
            var server = Task.Run(async () =>
            {
                var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(cancellation.Token);
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await reader.ReadLineAsync(cancellation.Token);
                // Break the connection and cancel the attempt at the same moment.
                pipe.Dispose();
                cancellation.Cancel();
            });
            var monitor = new PlaybackHealthMonitor(2, pipeName, "stable player", fast);
            var run = monitor.RunAsync(Task.CompletedTask, Stopwatch.StartNew(), cancellation.Token);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            try { await server.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
            Check(run.IsCompletedSuccessfully, "a player closing its connection while the attempt is cancelled cannot fault the sampler");
            Check(monitor.Snapshot().State == SustainedPlaybackHealth.Starting, "no health is claimed from a connection that produced nothing");
        }
        // A new entry invalidates the previous item's terminal evidence, even if
        // its own end event is absent or a stale event arrives out of order.
        {
            string pipeName = "adaptive-playlist-" + Guid.NewGuid().ToString("N");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var monitor = new PlaybackHealthMonitor(3, pipeName, "stable player", fast);
            var listening = monitor.ListenForFileEventsAsync(deadline.Token);
            await pipe.WaitForConnectionAsync(deadline.Token);
            await using (var writer = new StreamWriter(pipe))
            {
                await writer.WriteLineAsync("""{"event":"start-file","playlist_entry_id":1}""");
                await writer.WriteLineAsync("""{"event":"end-file","playlist_entry_id":1,"reason":"error"}""");
                await writer.WriteLineAsync("""{"event":"start-file","playlist_entry_id":2}""");
                await writer.WriteLineAsync("""{"event":"start-file","playlist_entry_id":"invalid"}""");
                await writer.WriteLineAsync("""{"event":"end-file","playlist_entry_id":1,"reason":"eof"}""");
            }
            await listening.WaitAsync(deadline.Token);
            Check(monitor.EndFileReason is null, "a prior or mismatched playlist entry cannot supply the current entry's end reason");
        }
        {
            string pipeName = "adaptive-file-events-" + Guid.NewGuid().ToString("N");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var monitor = new PlaybackHealthMonitor(4, pipeName, "stable player", fast);
            var listening = monitor.ListenForFileEventsAsync(deadline.Token);
            await pipe.WaitForConnectionAsync(deadline.Token);
            await using (var writer = new StreamWriter(pipe))
            {
                await writer.WriteLineAsync("""{"event":"start-file","playlist_entry_id":7}""");
                await writer.WriteLineAsync("{");
                await writer.WriteLineAsync("[]");
                await writer.WriteLineAsync("""{"event":"end-file","playlist_entry_id":"7","reason":"error"}""");
                await writer.WriteLineAsync("""{"event":"end-file","playlist_entry_id":7,"reason":"quit"}""");
            }
            await listening.WaitAsync(deadline.Token);
            Check(monitor.EndFileReason == "quit", "bad messages leave the listener able to capture the current entry's stop");
        }
        return count;
    }
}
