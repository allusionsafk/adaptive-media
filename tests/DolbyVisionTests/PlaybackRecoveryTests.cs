using AdaptiveMedia;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

// The child is only an mpv protocol peer. Preparation, attempt sequencing,
// observation, health, fallback selection, and launch all belong to production.
internal static class PlaybackRecoveryTests
{
    public static async Task<int?> ChildAsync(string[] args)
    {
        if (args.FirstOrDefault() == "--pin-child")
        {
            using var pin = new NativeDvRuntimeStore(args[1]).PinGeneration(args[2]);
            Console.WriteLine(pin is null ? "unprotected" : "protected");
            Console.Out.Flush();
            Console.ReadLine();
            return 0;
        }
        if (!args.Contains("--no-config") && !args.Any(x => x.StartsWith("--input-ipc-server="))) return null;
        string version = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "version.txt"));
        if (args.Contains("--version")) { Console.WriteLine("mpv " + version); return 0; }
        if (args.Contains("--vf=help")) return 0;
        if (args.Contains("--frames=1"))
        {
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "require-probe-pin")))
            {
                string generation = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
                var store = new NativeDvRuntimeStore(Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!.FullName);
                if (!store.IsPinned(generation)) return 2;
            }
            // A peer may describe a different source, such as an SDR film for Generated Motion.
            string probe = Path.Combine(AppContext.BaseDirectory, "probe.txt");
            if (File.Exists(probe)) { Console.Write(File.ReadAllText(probe)); return 0; }
            Console.WriteLine("AMDV|7|6|hevc|pq|bt.2020|3840|2160");
            Console.WriteLine("AMPROBE|3840|2160|24|hevc|pq|bt.2020|aac|yuv420p10le|1.777777");
            return 0;
        }
        string mode = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "behavior.txt"));
        bool shortSession = mode is "short-eof" or "short-quit" or "playlist-transition";
        string? startArgument = args.FirstOrDefault(x => x.StartsWith("--start="))?[8..];
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "launches.txt"), mode + (startArgument is null ? "" : "|start=" + startArgument) + "\n");
        if (mode == "fail") return 1;
        if (mode == "host-fail" && args.TakeWhile(x => x != "--").Any(x => x.StartsWith("--wid=", StringComparison.Ordinal))) return 1;
        if (mode == "media") return 2;
        if (mode == "clean") return 0;
        string pipeName = args.Single(x => x.StartsWith("--input-ipc-server="))[19..];
        if (pipeName.StartsWith(@"\\.\pipe\")) pipeName = pipeName[9..];
        string? log = args.FirstOrDefault(x => x.StartsWith("--log-file="))?[11..];
        // Sustained-health modes compose like "full" at startup, then misbehave.
        bool composes = mode is "full" or "partial" or "reject-stop" or "freeze" or "stall" or "crash-late" or "freeze-crash" or "gpu-lost-late" or "power-fail-late";
        if (log is not null && mode != "silent")
            File.WriteAllText(log, "Initialized libplacebo test (API v371)\n" + (composes ?
                "Dolby Vision Profile 7 splitter: BL stream 0, virtual EL stream 1 (dependent_track)\n[vd] Opening decoder hevc\n[vd] Opening decoder hevc\n[vd] Selected decoder: hevc\n[vf] [el_pair]\nsh_dovi_compose_nlq\n[vd] Using hardware decoding (d3d11va).\n" : ""));

        // Playback position for the sustained-health modes: ten media seconds per
        // real second from --start, so a short test covers a meaningful span.
        // late-compose: the renderer reports first and the composed frames follow,
        // as when a real launch starts mid-file.
        if (mode == "late-compose" && log is not null)
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500);
                File.AppendAllText(log, "Dolby Vision Profile 7 splitter: BL stream 0, virtual EL stream 1 (dependent_track)\n[vd] Opening decoder hevc\n[vd] Opening decoder hevc\n[vd] Selected decoder: hevc\n[vf] [el_pair]\nsh_dovi_compose_nlq\n[vd] Using hardware decoding (d3d11va).\n");
            });
        bool progresses = mode is "play" or "late-compose" or "pause" or "freeze" or "stall" or "crash-late" or "freeze-crash" or "gpu-lost-late" or "power-fail-late" or "stop-fault" or "eof-fault";
        double from = double.TryParse(startArgument, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed) ? parsed : 0;
        var gate = new object();
        Stopwatch? playing = null;
        double Elapsed() { lock (gate) return playing?.Elapsed.TotalSeconds ?? 0; }
        double Position() => from + 10 * (mode switch { "stall" or "pause" => Math.Min(Elapsed(), 0.6), _ => Elapsed() });
        bool Frozen() => mode is "freeze" or "freeze-crash" && Elapsed() > 1.0;

        var exit = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstHealthPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool playlistAdvanced = false;
        // Like mpv, events go to every connected client.
        var writers = new List<StreamWriter>();
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task Serve(NamedPipeServerStream pipe)
        {
            bool healthClient = false;
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                lock (writers) writers.Add(writer);
                while (await reader.ReadLineAsync(lifetime.Token) is { } line)
                {
                    lock (gate) playing ??= Stopwatch.StartNew();
                    // A frozen player reads nothing more and answers nothing.
                    if (Frozen() || Volatile.Read(ref playlistAdvanced)) await Task.Delay(Timeout.Infinite, lifetime.Token);
                    using var message = JsonDocument.Parse(line);
                    var command = message.RootElement.GetProperty("command");
                    string name = command[0].GetString()!;
                    string? prop = command.GetArrayLength() > 1 ? command[1].GetString() : null;
                    if (prop == "container-fps") healthClient = true;
                    object? data = prop switch
                    {
                        "mpv-version" => version,
                        "video-codec" when mode != "partial" && mode != "silent" && mode != "reject-stop" => "hevc",
                        "video-out-params" when mode != "partial" && mode != "silent" && mode != "reject-stop" => new { w = 3840, h = 2160 },
                        "hwdec-current" when composes || mode == "late-compose" => "d3d11va",
                        // A replacement that plays decodes in software, so any hardware claim for it would have to be inherited.
                        "hwdec-current" when mode == "play" => "no",
                        "gpu-api" => "d3d11",
                        "gpu-context" => "d3d11",
                        "time-pos" when shortSession => 0.25,
                        "duration" when shortSession => 2.0,
                        "time-pos" when progresses => Position(),
                        "duration" when progresses => 600.0,
                        "pause" when progresses => mode == "pause" && Elapsed() > 0.6,
                        "paused-for-cache" or "seeking" or "eof-reached" when progresses => false,
                        _ => null
                    };
                    var response = JsonSerializer.Serialize(new { request_id = message.RootElement.GetProperty("request_id").GetInt32(), error = name == "quit" && mode == "reject-stop" ? "command failed" : data is null && name == "get_property" ? "property unavailable" : "success", data });
                    if (shortSession)
                    {
                        lock (writer) writer.WriteLine(response);
                        if (healthClient && prop == "vo-delayed-frame-count") firstHealthPoll.TrySetResult();
                    }
                    else await writer.WriteLineAsync(response);
                    // stop-fault: a teardown fault after a requested stop, as the FRUC runtime showed.
                    if (name == "quit") { exit.TrySetResult(mode == "reject-stop" ? 1 : mode == "stop-fault" ? unchecked((int)0xC0000005) : 0); return; }
                    // The monitor has consumed a complete poll and, for partial, its log.
                    if (name == "set_property" && prop == "msg-level" && mode == "partial") { exit.TrySetResult(1); return; }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            finally { await pipe.DisposeAsync(); }
        }
        // Like mpv, every client gets its own pipe instance, so the startup monitor,
        // the health sampler and a recovery stop can all connect.
        _ = Task.Run(async () =>
        {
            while (!exit.Task.IsCompleted)
            {
                var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try { await pipe.WaitForConnectionAsync(lifetime.Token); }
                catch (OperationCanceledException) { await pipe.DisposeAsync(); return; }
                _ = Serve(pipe);
            }
        });
        // Short clips can end between health polls, leaving the terminal event as
        // the only direct report of what happened.
        if (shortSession)
            _ = Task.Run(async () =>
            {
                await firstHealthPoll.Task.WaitAsync(lifetime.Token);
                await Task.Delay(100);
                if (mode == "playlist-transition") Volatile.Write(ref playlistAdvanced, true);
                StreamWriter[] all; lock (writers) all = writers.ToArray();
                string reason = mode == "short-quit" ? "quit" : "eof";
                foreach (var writer in all)
                    try
                    {
                        lock (writer)
                        {
                            writer.WriteLine(JsonSerializer.Serialize(new { @event = "end-file", reason, playlist_entry_id = 1 }));
                            if (mode == "playlist-transition") writer.WriteLine("""{"event":"start-file","playlist_entry_id":2}""");
                        }
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                // Allow event readers to drain before the process closes its pipes.
                await Task.Delay(50);
                exit.TrySetResult(0);
            });
        // eof-fault: the file ends normally, then the player faults on the way out.
        if (mode == "eof-fault")
            _ = Task.Run(async () =>
            {
                while (Elapsed() < 1.0) await Task.Delay(20);
                StreamWriter[] all; lock (writers) all = writers.ToArray();
                foreach (var w in all) { try { await w.WriteLineAsync("{\"event\":\"end-file\",\"reason\":\"eof\"}"); } catch (Exception) { } }
                await Task.Delay(400);
                Environment.Exit(unchecked((int)0xC0000005));
            });
        if (mode is "crash-late" or "freeze-crash" or "gpu-lost-late" or "power-fail-late")
            _ = Task.Run(async () =>
            {
                while (Elapsed() < (mode == "freeze-crash" ? 1.6 : 1.2)) await Task.Delay(20);
                if (mode is "gpu-lost-late" or "power-fail-late")
                {
                    if (mode == "gpu-lost-late") Console.Error.WriteLine("vkQueueSubmit failed: DXGI_ERROR_DEVICE_REMOVED (0x887A0005)");
                    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "behavior.txt"), "play");
                }
                Environment.Exit(unchecked((int)0xC0000005));
            });
        return await exit.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>The product policy with time compressed so a sustained failure is
    /// reached in about a second. Every rule is the same; only durations shrink.</summary>
    private static readonly PlaybackHealthPolicy FastHealth = new()
    {
        SampleInterval = TimeSpan.FromMilliseconds(100), WindowLength = TimeSpan.FromMilliseconds(500),
        StallAfter = TimeSpan.FromMilliseconds(600), StartupStallAfter = TimeSpan.FromSeconds(3),
        FrozenAfter = TimeSpan.FromMilliseconds(600), ProgressToClearStall = TimeSpan.FromMilliseconds(300),
        ResumeRewindSeconds = 0.25, RecoveryStopGrace = TimeSpan.FromMilliseconds(500),
    };

    public static async Task RunAsync(Action<bool, string> check, string? only = null)
    {
        string root = Path.Combine(Path.GetTempPath(), "adaptive-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string? prior = Environment.GetEnvironmentVariable("ADAPTIVE_MEDIA_DATA_DIR");
        Environment.SetEnvironmentVariable("ADAPTIVE_MEDIA_DATA_DIR", root);
        try
        {
            if (only is null or "pins") await PinsAsync(root, check);
            if (only == "pins") return;
            var brightnessReport = new SessionDiagnostics();
            brightnessReport.CinemaBoost.Add(new(7, "fixture-fingerprint", 80, 100));
            using (var saved = JsonDocument.Parse(File.ReadAllText(DiagnosticsStore.Save(brightnessReport))))
            {
                var entry = saved.RootElement.GetProperty("CinemaBoost")[0];
                check(entry.GetProperty("Attempt").GetInt64() == 7 &&
                      entry.GetProperty("OriginalBrightnessPercent").GetInt32() == 80 &&
                      entry.GetProperty("ObservedBoostedPercent").GetInt32() == 100,
                    "CINEMA BOOST: typed per-attempt brightness percentages survive report save");
            }            string storeRoot = Path.Combine(root, "runtimes", "native-dv");
            var store = new NativeDvRuntimeStore(storeRoot);
            NativeDvRuntimeDescriptor Install(char id, string mode, bool unlaunchable = false)
            {
                string generation = new(id, 64);
                string folder = Path.Combine(storeRoot, generation);
                CopyPeer(folder);
                File.WriteAllText(Path.Combine(folder, "behavior.txt"), mode);
                if (only is null or "probe") File.WriteAllText(Path.Combine(folder, "require-probe-pin"), "");
                string exe = Path.Combine(folder, "DolbyVisionTests.exe");
                // Hash-verified, but not a program Windows can start.
                if (unlaunchable) File.WriteAllText(exe, "verified bytes that are not an executable");
                string version = id == 'a' ? "0.41.0-1044-g14f2d48cb" : "0.41.0-1042-g7e4cb538a";
                File.WriteAllText(Path.Combine(folder, "version.txt"), version);
                var descriptor = new NativeDvRuntimeDescriptor(generation, version,
                    id == 'a' ? "14f2d48cbc7dda61adb4bd181e107a1f3f76e533" : "7e4cb538a3f30d25920ad8e87ba6571540fb729f", 371, "test", "https://example.invalid", new Uri("https://example.invalid/a.7z"), generation, 1,
                    "DolbyVisionTests.exe", [new("DolbyVisionTests.exe", NativeDvRuntimeStore.ComputeSha256(exe), new FileInfo(exe).Length)]);
                store.WriteDescriptorSnapshot(descriptor);
                return descriptor;
            }
            var b = Install('b', "base");
            var a = Install('a', "full");
            File.WriteAllText(Path.Combine(storeRoot, NativeDvRuntimeLifecycle.StateFileName), JsonSerializer.Serialize(new NativeDvLifecycleRecord(a.VersionId, b.VersionId, null)));
            string stableDir = Path.Combine(root, "stable");
            CopyPeer(stableDir);
            File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "base");
            File.WriteAllText(Path.Combine(stableDir, "version.txt"), "stable-protocol-peer");
            string stableExe = Path.Combine(stableDir, "DolbyVisionTests.exe");
            string media = Path.Combine(root, "source.mkv"); File.WriteAllText(media, "protocol fixture only");
            var service = new PlaybackService { NativeDolbyVision = new NativeDvLane(store, a), HealthPolicy = FastHealth };
            var plan = await service.PrepareAsync([media], new("Reference", "Off", "Off", false, false),
                new SystemSummary { MpvPath = stableExe }, new AppSettings { NativeDolbyVisionLane = true, AllowNativeDolbyVisionDownload = false, AutoHdrSwitch = false }, new(1280, 720));
            check(plan.Executable == Path.Combine(storeRoot, a.VersionId, "DolbyVisionTests.exe"), "RECOVERY: production PrepareAsync selected current generation");
            var disabled = await service.PrepareAsync([media], new("Reference", "Off", "Off", false, false),
                new SystemSummary { MpvPath = stableExe },
                new AppSettings { NativeDolbyVisionLane = false, AllowNativeDolbyVisionDownload = false, AutoHdrSwitch = false },
                new(1280, 720));
            check(!disabled.Renderer.StartsWith("Native Dolby Vision", StringComparison.Ordinal) && service.LastNativeOutcome is null,
                "RECOVERY: disabled native setting selects stable playback and clears a prior native decision");
            var nativeAudio = await service.PrepareAsync([media], new("Reference", "Off", "Off", false, false),
                new SystemSummary { MpvPath = stableExe },
                new AppSettings { NativeDolbyVisionLane = true, HdmiBitstream = true, AllowNativeDolbyVisionDownload = false, AutoHdrSwitch = false },
                new(1280, 720));
            check(nativeAudio.Renderer.StartsWith("Native Dolby Vision", StringComparison.Ordinal) &&
                  nativeAudio.BitstreamRequested && !nativeAudio.BitstreamPlanned &&
                  nativeAudio.Reasons.Any(x => x.Contains("passthrough is unavailable")),
                "RECOVERY: native DV keeps the audio request visible but does not pretend to plan unqualified passthrough");
            if (only == "probe") return;
            if (only is null or "hosted")
            {
                string local = Path.Combine(root, "hosted fixture.mp4");
                File.WriteAllText(local, "hosted protocol fixture");
                File.WriteAllText(Path.Combine(stableDir, "probe.txt"), "AMPROBE|384|216|24|h264|bt.1886|bt.709|aac|yuv420p|1.777777|12\n");
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "play");
                var hostedService = new PlaybackService { NativeDolbyVision = null, HealthPolicy = FastHealth };
                var eligible = await hostedService.PrepareAsync([local], new("Compatibility", "Off", "Off", false, false),
                    new SystemSummary { MpvPath = stableExe }, new AppSettings { AutoHdrSwitch = false, NativeDolbyVisionLane = false }, new(384, 216));
                eligible = WatchLaterResume.ApplyChoice(eligible, new(local, 6, "fixture", DateTime.UtcNow),
                    resume: true, WatchLaterResume.OwnedDirectory(root));
                string launchesFile = Path.Combine(stableDir, "launches.txt");
                int LaunchCount() => File.Exists(launchesFile) ? File.ReadAllLines(launchesFile).Length : 0;
                string bookmark = Path.Combine(WatchLaterResume.OwnedDirectory(root), Convert.ToHexString(
                    System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(local))));
                Directory.CreateDirectory(Path.GetDirectoryName(bookmark)!);
                File.WriteAllText(bookmark, "start=6\n");
                byte[] priorBookmark = File.ReadAllBytes(bookmark);
                check(HostedPlaybackTarget.CanHost(eligible), "HOSTED: compatibility H.264 SDR local media is eligible");
                await hostedService.LaunchAsync(eligible, 0);
                check(hostedService.LastReport!.Attempts.Single().Arguments.SequenceEqual(eligible.Arguments),
                    "HOSTED: the ordinary playback path still launches the exact original argument vector");

                var target = new HostedPlaybackTarget(123, (_, _) => true, () => Task.CompletedTask);
                var launched = hostedService.LaunchHostedAsync(eligible, target, 3);
                await target.Attached.WaitAsync(TimeSpan.FromSeconds(3));
                target.RequestStop();
                check(await launched == 0 && hostedService.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped &&
                      hostedService.LastReport!.Attempts.Count == 1,
                    "HOSTED: closing a confirmed child stops the owned attempt without a fallback");
                var hostPlan = hostedService.LastReport!.Attempts.Single();
                string[] hostOptions = hostPlan.Arguments.TakeWhile(x => x != "--").ToArray();
                check(hostOptions.Contains("--wid=123") && hostOptions.Contains("--start=6") &&
                      hostOptions.Contains("--resume-playback=no") &&
                      hostPlan.PipeName != eligible.PipeName && hostPlan.Arguments.SkipWhile(x => x != "--").SequenceEqual(
                          eligible.Arguments.SkipWhile(x => x != "--")),
                    "HOSTED: verified window, fresh IPC, bookmark choice, and media boundary coexist");

                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "host-fail");
                bool detached = false;
                var failed = new HostedPlaybackTarget(123, (_, _) => false, () => { detached = true; return Task.CompletedTask; });
                int code = await hostedService.LaunchHostedAsync(eligible, failed, 0);
                check(code == 0 && detached && hostedService.LastReport!.Attempts.Count == 2 &&
                      hostedService.LastReport.Attempts[1].Arguments.SequenceEqual(eligible.Arguments) &&
                      hostedService.LastReport.FallbackHistory.Any(line => line.Contains("separate player")),
                    "HOSTED: an unattached failed attempt retries once with the unchanged separate plan");
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "media");
                var sourceFailure = new HostedPlaybackTarget(123, (_, _) => false, () => Task.CompletedTask);
                check(await hostedService.LaunchHostedAsync(eligible, sourceFailure, 0) == 2 &&
                      hostedService.LastReport!.Attempts.Count == 1,
                    "HOSTED: a known media failure is not replayed in a different window");
                sourceFailure.NoteTimeout();
                foreach (var terminal in new[] { SustainedPlaybackHealth.SourceFailure, SustainedPlaybackHealth.UserStopped, SustainedPlaybackHealth.EndedNormally })
                    check(!sourceFailure.CanFallback(-1, new() { AttemptId = 1, State = terminal }),
                        $"HOSTED: an attachment timeout does not override {terminal}");
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "play");
                var cancelled = new HostedPlaybackTarget(123, (_, _) => false, () => Task.CompletedTask);
                cancelled.RequestStop();
                int beforeCancel = LaunchCount();
                check(await hostedService.LaunchHostedAsync(eligible, cancelled, 3) == 0 && LaunchCount() == beforeCancel &&
                      hostedService.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped,
                    "HOSTED: a target already stopped when handed off must start zero players");

                var initializing = new HostedPlaybackTarget(123, (_, _) => false, () => Task.CompletedTask);
                var initializingService = new PlaybackService
                {
                    NativeDolbyVision = null, HealthPolicy = FastHealth,
                    TransitionObserverFactory = display => { initializing.RequestStop(); return new(display); },
                };
                check(await initializingService.LaunchHostedAsync(eligible, initializing, 3) == 0 && LaunchCount() == beforeCancel,
                    "HOSTED: Stop during initialization still wins at the process creation boundary");

                HostedPlaybackTarget attaching = null!;
                int attachPid = 0;
                attaching = new(123, (_, pid) => { attachPid = pid; attaching.RequestStop(); return true; }, () => Task.CompletedTask);
                check(await hostedService.LaunchHostedAsync(eligible, attaching, 3) == 0 && LaunchCount() == beforeCancel + 1 &&
                      attachPid != 0 && !attaching.Attached.IsCompleted &&
                      hostedService.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped,
                    "HOSTED: Stop during attachment stops the owned peer and discards the late handle result");

                var single = new HostedPlaybackTarget(123, (_, _) => true, () => Task.CompletedTask);
                var firstLaunch = hostedService.LaunchHostedAsync(eligible, single, 3);
                try
                {
                    await single.Attached.WaitAsync(TimeSpan.FromSeconds(3));
                    var duplicate = hostedService.LaunchHostedAsync(eligible, single, 3);
                    single.RequestStop();
                    await Task.WhenAll(firstLaunch, duplicate);
                    check(LaunchCount() == beforeCancel + 2 && hostedService.LastReport!.Attempts.Count == 1,
                        "HOSTED: a duplicate request cannot launch a second peer or replace the active report");
                }
                finally { single.RequestStop(); await firstLaunch; }

                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "host-fail");
                int beforeRunningFallback = LaunchCount();
                var runningFallback = new HostedPlaybackTarget(123, (_, _) => false, () => Task.CompletedTask);
                var running = hostedService.LaunchHostedAsync(eligible, runningFallback);
                await using (var fallbackPeer = new MpvIpc(eligible.PipeName))
                {
                    using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await fallbackPeer.ConnectAsync(connect.Token);
                    runningFallback.RequestStop();
                    // A red run must also close its own fake peer before exiting.
                    bool stopped = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(4))) == running;
                    if (!stopped)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await fallbackPeer.CommandAsync(["quit"], cleanup.Token);
                    }
                    check(await running.WaitAsync(TimeSpan.FromSeconds(4)) == 0 && stopped &&
                          LaunchCount() == beforeRunningFallback + 2 &&
                          hostedService.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped,
                        "HOSTED: the target's Stop reaps its running separate fallback without a third start");
                }

                int beforeRelease = LaunchCount();
                HostedPlaybackTarget releasing = null!;
                int releases = 0;
                releasing = new(123, (_, _) => false, async () =>
                {
                    releases++;
                    releasing.RequestStop();
                    await Task.Yield();
                });
                check(await hostedService.LaunchHostedAsync(eligible, releasing, 0) == 1 &&
                      releases == 1 && LaunchCount() == beforeRelease + 1 &&
                      hostedService.LastPlaybackHealth?.State == SustainedPlaybackHealth.RuntimeFailure,
                    "HOSTED: late Stop vetoes fallback without hiding the prior hosted failure");

                var beforeFallback = new HostedPlaybackTarget(123, (_, _) => false, () => Task.CompletedTask);
                void StopAtFallback(string status)
                {
                    if (status.Contains("Opening the same playback plan", StringComparison.Ordinal)) beforeFallback.RequestStop();
                }
                hostedService.StatusChanged += StopAtFallback;
                try
                {
                    check(await hostedService.LaunchHostedAsync(eligible, beforeFallback, 0) == 0 && LaunchCount() == beforeRelease + 2,
                        "HOSTED: Stop after fallback selection still prevents separate process creation");
                }
                finally { hostedService.StatusChanged -= StopAtFallback; }
                check(File.ReadAllBytes(bookmark).SequenceEqual(priorBookmark),
                    "HOSTED: cancelled initialization, attachment and fallback preserve the owned bookmark");

                var hdr = eligible with { Source = eligible.Source with { Transfer = "pq" } };
                var playlist = eligible with { Arguments = eligible.Arguments.Add(local) };
                check(!HostedPlaybackTarget.CanHost(hdr) && !HostedPlaybackTarget.CanHost(playlist) &&
                      !HostedPlaybackTarget.CanHost(eligible with { Target = eligible.Target with { Fullscreen = true } }),
                    "HOSTED: HDR, playlists, and planned mpv fullscreen stay with the separate player");
                File.Delete(Path.Combine(stableDir, "probe.txt"));
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "base");
                if (only == "hosted") return;
            }
            if (only is null or "stable-end")
            {
                var stableService = new PlaybackService { NativeDolbyVision = null };
                foreach (var (mode, expected) in new[] { ("short-eof", SustainedPlaybackHealth.EndedNormally),
                    ("short-quit", SustainedPlaybackHealth.UserStopped),
                    ("playlist-transition", SustainedPlaybackHealth.Unknown) })
                {
                    File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), mode);
                    var stable = await stableService.PrepareAsync([media], new("Reference", "Off", "Off", false, false),
                        new SystemSummary { MpvPath = stableExe }, new AppSettings { AutoHdrSwitch = false }, new(1280, 720));
                    int exitCode = await stableService.LaunchAsync(stable, 3);
                    check(exitCode == 0 && stableService.LastPlaybackHealth?.State == expected,
                        $"STABLE END: {mode} expected {expected}, observed {stableService.LastPlaybackHealth?.State} " +
                        $"after {stableService.LastPlaybackHealth?.SamplesAccepted} samples (exit {exitCode}). {stableService.LastReport?.Error}");
                }
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "base");
                if (only == "stable-end") return;
            }
            void Mode(NativeDvRuntimeDescriptor d, string mode) => File.WriteAllText(Path.Combine(storeRoot, d.VersionId, "behavior.txt"), mode);
            if (only is null or "validation")
            {
                string marker = Path.Combine(storeRoot, NativeDvRuntimeStore.PinDirectoryName, b.VersionId + ".pin");
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                using (var deleting = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    check(!new NativeDvRuntimeLifecycle(store).ResolveFallback(a.VersionId).IsUsable,
                        "RECOVERY: retained validation cannot race a generation already owned by GC");
                using (var blocked = new FileStream(Path.Combine(storeRoot, b.VersionId, b.LauncherRelativePath), FileMode.Open, FileAccess.Read, FileShare.None))
                    check(!new NativeDvRuntimeLifecycle(store).ResolveFallback(a.VersionId).IsUsable,
                        "RECOVERY: a temporarily unreadable retained component declines fallback without throwing");
            }
            if (only is null or "replay")
            {
                bool activePinChecked = false;
                void CheckActivePin(string status)
                {
                    if (!status.Contains("composition active") || activePinChecked) return;
                    activePinChecked = true;
                    new NativeDvRuntimeLifecycle(store).CollectGarbage(null, new(null, null, null));
                    check(store.Resolve(a).IsUsable, "RECOVERY: actual playback lease protects the entire active generation during GC");
                }
                // Preserve B while deliberately removing A from GC's keep set.
                using var retainB = store.PinGeneration(b.VersionId);
                service.StatusChanged += CheckActivePin;
                await service.LaunchAsync(plan, 0);
                service.StatusChanged -= CheckActivePin;
                check(activePinChecked, "RECOVERY: active-generation GC ran during real production monitoring");
                check(service.LastNativeHealth?.ReachedUsefulPlayback == true && service.LastNativeObservation?.Delivered == NativeDvDelivered.FullEnhancementLayer, "RECOVERY: first launch establishes its own full evidence");
                string firstLog = service.LastReport!.Attempts[0].Arguments.Single(x => x.StartsWith("--log-file="));
                Mode(a, "fail");
                await service.LaunchAsync(plan, 0);
                check(service.LastReport!.Attempts.All(x => x.Arguments.Single(a => a.StartsWith("--log-file=")) != firstLog), "RECOVERY: replay and rollback use fresh log identities");
                check(service.LastReport!.Attempts.Count == 2, "RECOVERY: replay with a fresh startup failure rolls back instead of inheriting old health");
                check(service.NativeHealth.FaultCount(a.VersionId) == 1, "RECOVERY: only the new failed attempt counts against current generation");
                check(service.LastNativeObservation?.Delivered != NativeDvDelivered.FullEnhancementLayer && service.LastNativeObservation?.HardwareDecoderInUse != "d3d11va", "RECOVERY: base-layer rollback inherits no FEL or hwdec from first launch");
                check(service.LastNativePlaybackStatus == NativeDvPlaybackStatus.RolledBackToPreviousRuntime, "RECOVERY: successful base-layer rollback reports rollback independently of FEL");
            }
            if (only is null or "rejected-stop")
            {
                service.NativeHealth.Clear(a.VersionId); service.NativeHealth.Clear(b.VersionId);
                Mode(a, "reject-stop"); Mode(b, "base");
                await service.LaunchAsync(plan, 0);
                check(service.LastReport!.Attempts.Count == 2 && service.NativeHealth.FaultCount(a.VersionId) == 1,
                    "RECOVERY: rejected quit does not masquerade as user cancellation or suppress rollback");
            }
            if (only is null or "stable")
            {
                // Verify selected stable routing before allowing a synthetic launch.
                var stablePlan = (PlaybackPlan)typeof(PlaybackService).GetMethod("BuildStableFallbackPlan", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [plan])!;
                check(stablePlan.Executable == stableExe, "RECOVERY: stable fallback preserves the runtime selected during preparation");
                // The RTX compatibility retry must really be the compatibility path. With a
                // planner intent it was re-decided into an enhanced Vulkan plan (observed on
                // an RTX 4080) while the announcement said compatibility.
                var rtxIntent = PlaybackPlanBuilder.Build("mpv.exe", "config", ["movie.mkv"], new("Enhanced", "Off", "Off", false, false,
                        Intent: EnhancementIntent.ForEnhanced(DetailIntent.Maximum, MotionIntent.BlendSmooth, CleanupIntent.Clean, PerformanceIntent.MaximumQuality)),
                    new MediaInfo(960, 540, 25, "h264", "bt.1886", "bt.709"), new(2048, 1152, RefreshRateHz: 240), new(true, true, "RTX", Rtx: true), "rtx");
                foreach (var failedRtx in new[] { rtxIntent, rtxIntent with { Requested = new("Enhanced", "RtxVsr", "Smooth", true, false), Intent = null, Decision = null } })
                {
                    var retry = PlaybackService.CompatibilityRetryPlan(failedRtx, "config");
                    var args = retry.Arguments.TakeWhile(x => x != "--").ToArray();
                    check(retry.Renderer == "Compatibility D3D11" && args.Contains("--profile=compatibility") && !args.Contains("--profile=enhanced") &&
                          !args.Any(x => x.StartsWith("--vf=") || x == "--interpolation=yes" || x == "--video-sync=display-resample") &&
                          PlannedDelivery.From(retry) is { Decoder: "d3d11va-copy", VppScaling: false, RtxSuperResolution: false, DisplayResample: false },
                        "DELIVERY: the RTX compatibility retry is the compatibility path it announces (" + (failedRtx.Intent is null ? "legacy" : "intent") + ")");
                }
                var neutralRetry = PlaybackService.CompatibilityRetryPlan(rtxIntent with { Reasons = ["stale RTX explanation"] }, "config");
                check(neutralRetry is { Intent.Mode: EnhancementMode.Compatibility } &&
                      neutralRetry.Reasons[0].Contains("player stopped before useful playback") &&
                      !neutralRetry.Reasons.Any(x => x.Contains("stale RTX explanation") || x.Contains("RTX player failed")),
                    "DELIVERY: a pre-frame death chooses compatibility without blaming RTX or inheriting the failed attempt's reasons");
                var userStartArgs = rtxIntent.Arguments.ToList();
                userStartArgs.Insert(userStartArgs.IndexOf("--"), "--start=42");
                var userRtx = rtxIntent with { Arguments = [.. userStartArgs], UserResumeAt = 42,
                    Reasons = rtxIntent.Reasons.Add("User chose Resume near 00:00:42.") };
                var userRetry = PlaybackService.CompatibilityRetryPlan(userRtx, "config");
                check(userRetry.UserResumeAt == 42 && userRetry.RecoveryResumeAt is null &&
                      userRetry.Arguments.Contains("--start=42") && !userRetry.Reasons.Any(x => x.Contains("stale RTX")),
                    "DELIVERY: a pre-frame compatibility retry keeps the user's explicit resume point");
                Mode(a, "fail"); Mode(b, "partial");
                await service.LaunchAsync(plan, 0);
                check(service.LastReport!.Attempts.Count == 3 && service.LastReport.Attempts.Take(2).Select(x => x.Executable).Distinct().Count() == 2, "RECOVERY: exactly A then B then stable, with no third native launch");
                check(service.LastReport.Plan!.Executable == stableExe && service.LastReport.ExitCode == 0, "RECOVERY: stable playback wins after both native attempts fail");
                check(service.LastReport.FallbackHistory.Where(x => x.Contains("composition active")).All(x => x.StartsWith("Earlier native attempt")), "RECOVERY: prior composition is explicitly historical in the final report");
                check(service.LastNativeObservation is null && !service.LastReport.Observed.ContainsKey("hwdec-current"), "RECOVERY: stable result retains no native FEL or hwdec claim");
                check(service.LastReport.MpvVersion == "stable-protocol-peer", "RECOVERY: final runtime identity comes from the active attempt");
                var healths = service.LastReport.PlaybackHealth;
                check(healths.Count == 3 && healths.Select(x => x.Attempt).Distinct().Count() == 3 &&
                      healths[0].Runtime.Contains(a.VersionId) && healths[1].Runtime.Contains(b.VersionId) && healths[2].Runtime == "stable player",
                    "SUSTAINED HEALTH: every attempt, native and stable, has its own health record and runtime identity");
                check(healths[0].State == nameof(SustainedPlaybackHealth.RuntimeFailure) && healths[2].State == nameof(SustainedPlaybackHealth.UserStopped) &&
                      service.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped,
                    "SUSTAINED HEALTH: a failed native attempt's health is not donated to the stable attempt that followed");
                check(healths.All(x => !x.PlaybackProgressed && x.StallEpisodes == 0 && x.FreezeEpisodes == 0),
                    "SUSTAINED HEALTH: a peer that never reports position is never called healthy, stalled or frozen");
            }
            if (only is null or "outcomes")
            {
                service.NativeHealth.Clear(a.VersionId);
                service.NativeHealth.Clear(b.VersionId);
                foreach (string outcome in new[] { "media", "clean", "base" })
                {
                    Mode(a, outcome);
                    await service.LaunchAsync(plan, 0);
                    check(service.LastReport!.Attempts.Count == 1 && service.NativeHealth.FaultCount(a.VersionId) == 0,
                        "RECOVERY: production " + outcome + " outcome never poisons a runtime or retries");
                    if (outcome == "media") check(service.LastPlaybackHealth?.State == SustainedPlaybackHealth.SourceFailure &&
                        service.LastNativeHealth?.Health == NativeDvHealth.SourceNotPlayable, "SUSTAINED HEALTH: a media refusal is SourceFailure alongside the unchanged native verdict");
                }
            }
            if (only is null or "sustained")
            {
                string Launches(NativeDvRuntimeDescriptor d) => Path.Combine(storeRoot, d.VersionId, "launches.txt");
                int Count(string path) => File.Exists(path) ? File.ReadAllLines(path).Length : 0;
                string Last(string path) => File.ReadAllLines(path)[^1];
                double StartOf(PlaybackPlan p) => double.Parse(p.Arguments.Single(x => x.StartsWith("--start="))[8..], System.Globalization.CultureInfo.InvariantCulture);
                string stableLaunches = Path.Combine(stableDir, "launches.txt");
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "play");
                void Reset() { service.NativeHealth.Clear(a.VersionId); service.NativeHealth.Clear(b.VersionId); }

                // 1, 16-18, 21: current freezes after composing FEL -> previous, once, resumed.
                foreach (var (failure, trigger) in new[] { ("freeze", SustainedPlaybackHealth.Frozen), ("stall", SustainedPlaybackHealth.Stalled),
                    ("crash-late", SustainedPlaybackHealth.RuntimeFailure) })
                {
                    Reset(); Mode(a, failure); Mode(b, "play");
                    int aBefore = Count(Launches(a)), bBefore = Count(Launches(b)), stableBefore = Count(stableLaunches);
                    await service.LaunchAsync(plan, 3);
                    var report = service.LastReport!;
                    string tag = "SUSTAINED RECOVERY (" + failure + "): ";
                    check(report.Attempts.Count == 2 && Count(Launches(a)) == aBefore + 1 && Count(Launches(b)) == bBefore + 1 &&
                          Count(stableLaunches) == stableBefore, tag + "exactly one replacement, on the previous runtime");
                    check(report.Recovery.Count == 1 && service.LastRecovery?.Trigger == trigger.ToString() &&
                          service.LastRecovery.Step == nameof(PlaybackRecoveryStep.RetryOnPreviousNative), tag + "one recovery with the right trigger");
                    var failed = report.PlaybackHealth[0];
                    check(failed.State == (failure == "crash-late" ? nameof(SustainedPlaybackHealth.RuntimeFailure) : nameof(SustainedPlaybackHealth.RecoveryStopped)) &&
                          failed.State != nameof(SustainedPlaybackHealth.UserStopped), tag + "the failed attempt is not reported as a user stop");
                    double resume = StartOf(report.Attempts[1]);
                    check(failed.ResumePosition is double confirmed && Math.Abs(resume - confirmed) < 0.001 && resume > 1 &&
                          Last(Launches(b)).EndsWith("|start=" + PlaybackRecoveryText.StartArgument(resume)[8..]),
                        tag + $"the replacement launched at the failed attempt's own confirmed position ({resume:0.00})");
                    check(!report.Attempts[0].Arguments.Any(x => x.StartsWith("--start=")), tag + "the original plan was not mutated with a resume point");
                    var replacement = report.PlaybackHealth[1];
                    check(replacement.Attempt != failed.Attempt && replacement.PlaybackProgressed && replacement.StallEpisodes == 0 &&
                          replacement.FreezeEpisodes == 0 && replacement.State == nameof(SustainedPlaybackHealth.UserStopped),
                        tag + "the replacement established its own fresh health");
                    check(service.LastNativeObservation?.Delivered != NativeDvDelivered.FullEnhancementLayer &&
                          service.LastNativeObservation?.HardwareDecoderInUse != "d3d11va" &&
                          report.FallbackHistory.Where(x => x.Contains("composition active")).All(x => x.StartsWith("Earlier native attempt")),
                        tag + "the replacement inherits no FEL or hwdec evidence; rollback success is not composition success");
                    check(service.LastNativePlaybackStatus == NativeDvPlaybackStatus.RolledBackToPreviousRuntime &&
                          service.NativeHealth.FaultCount(a.VersionId) == 0, tag + "rolled back without poisoning the generation for the session");
                    check(report.FallbackHistory.Any(x => x.StartsWith(PlaybackHealthText.Describe(trigger) + "\nRecovery: Previous verified native runtime · resumed near ")),
                        tag + "calm recovery line");
                    // Truth surface: what launched, this attempt's own evidence, history for the rest.
                    var truth = service.CurrentTruth()!;
                    check(truth.Recovery.Lines.Single().Contains("→ Previous verified native runtime · resumed near ") &&
                          service.LastRecovery!.LaunchedKind == PlaybackAttemptKind.NativePrevious && service.LastRecovery.LaunchedAttempt == replacement.Attempt,
                        tag + "TRUTH: recovery names the previous runtime that actually launched");
                    check(!truth.Observed.Lines.Any(x => x.Contains("FEL")) && truth.History.Single().Lines[0] == "Full FEL observed",
                        tag + "TRUTH: the failed attempt's FEL is history only; the replacement's Observed is its own");
                    check(truth.Health.Lines[0] == "Stopped by user" && truth.Planned.Lines.Any(x => x.Contains("(previous)")) &&
                          truth.Planned.Lines.Any(x => x.StartsWith("Automatic recovery resume near 00:00:")), tag + "TRUTH: current attempt planned/health are the replacement's");
                    // Delivery evidence stays with the attempt that produced it.
                    check(truth.Delivery.Single(v => v.Feature == DeliveryFeature.HardwareDecoding).State == DeliveryState.FellBack &&
                          truth.Fallback.Lines.Contains("D3D11VA hardware decoding → software decoding observed (hwdec-current = no)") &&
                          !truth.Observed.Lines.Any(x => x.Contains(": verified")),
                        tag + "DELIVERY: the replacement reports its own software-decoding fallback, not the failed attempt's D3D11VA");
                    // A frozen or crashing peer stops answering about a second in, before
                    // its monitor has seen playback advance, so only the stalling peer,
                    // which keeps answering, is guaranteed to have established delivery.
                    string failedDelivery = report.Delivery[0].Verdicts.Single();
                    check(report.Delivery.Count == 2 && report.Delivery[0].Attempt != report.Delivery[1].Attempt &&
                          failedDelivery.StartsWith("D3D11VA hardware decoding: ") && !failedDelivery.Contains("fell back") &&
                          report.Delivery[1].Verdicts.Single().StartsWith("D3D11VA hardware decoding: fell back") &&
                          (failure != "stall" || failedDelivery == "D3D11VA hardware decoding: verified (hwdec-current = d3d11va)" &&
                              truth.History.Single().Lines.Contains("Verified: D3D11VA hardware decoding")),
                        tag + "DELIVERY: each attempt keeps its own record; a verification the failed attempt made stays in its history");
                    check(!report.FallbackHistory.Any(x => x.StartsWith("Live diagnostics unavailable")) &&
                          report.FallbackHistory.Count(x => x.StartsWith("Detailed live diagnostics stopped")) <= 1 && report.TruthChain is not null,
                        tag + "TRUTH: no duplicated diagnostics line; the truth chain is saved with the report");
                }

                // The replacement resumes mid-file, so its composed frames arrive after
                // its renderer reports: its own later evidence must still be read.
                Reset(); Mode(a, "freeze"); Mode(b, "late-compose");
                {
                    await service.LaunchAsync(plan, 4);
                    var report = service.LastReport!;
                    check(report.Attempts.Count == 2 && service.LastNativeObservation?.Delivered == NativeDvDelivered.FullEnhancementLayer &&
                          !report.FallbackHistory.Any(x => x.StartsWith("Base layer only")),
                        "SUSTAINED RECOVERY: a resumed replacement's late composition is established from its own log, not under-reported");
                }

                // The retained runtime validates (identity, hashes, adapter) and is
                // selected, but its launcher cannot be started: stable is what actually
                // launches, and every surface must say stable, never previous.
                {
                    var d = Install('d', "play", unlaunchable: true);
                    string state = Path.Combine(storeRoot, NativeDvRuntimeLifecycle.StateFileName);
                    string original = File.ReadAllText(state);
                    File.WriteAllText(state, JsonSerializer.Serialize(new NativeDvLifecycleRecord(a.VersionId, d.VersionId, null)));
                    try
                    {
                        Reset(); Mode(a, "freeze");
                        check(new NativeDvRuntimeLifecycle(store).ResolveFallback(a.VersionId).IsUsable,
                            "TRUTH: setup - the retained unlaunchable runtime validates as a fallback");
                        int dBefore = Count(Launches(d)), stableBefore = Count(stableLaunches);
                        await service.LaunchAsync(plan, 3);
                        var report = service.LastReport!;
                        var truth = service.CurrentTruth()!;
                        check(Count(Launches(d)) == dBefore && Count(stableLaunches) == stableBefore + 1 && report.Attempts.Count == 3 &&
                              report.Attempts[2].Executable == stableExe, "TRUTH: the selected previous runtime never launched; stable did");
                        check(service.LastRecovery is { LaunchedKind: PlaybackAttemptKind.Stable, Step: nameof(PlaybackRecoveryStep.UseStablePlayback) } r && r.Target.Contains(d.VersionId),
                            "TRUTH: the record keeps what was selected (previous) but reports what launched (stable)");
                        check(report.PlaybackHealth.Count == 3 && report.PlaybackHealth[1].Runtime.Contains(d.VersionId) &&
                              report.PlaybackHealth[1].State == nameof(SustainedPlaybackHealth.RuntimeFailure) && truth.History.Count == 2 &&
                              truth.History[1].Lines.Contains("Composition not observed"),
                            "TRUTH: the previous runtime's failed start is history, with nothing observed");
                        check(truth.Recovery.Lines.Single().Contains("→ Stable playback · resumed near ") && !truth.Recovery.Lines.Single().Contains("Previous") &&
                              truth.Why.Lines.Any(x => x.StartsWith("Stable playback selected after")),
                            "TRUTH: Recovery and Why say stable playback, not the previous runtime");
                        check(!report.FallbackHistory.Any(x => x.Contains("Recovery: Previous")) && (report.TruthChain ?? "").Contains("→ Stable playback"),
                            "TRUTH: no status line or saved report claims the previous runtime");
                        check(!truth.Observed.Lines.Any(x => x.Contains("FEL") || x.Contains("Composition")), "TRUTH: stable Observed carries no native evidence");
                        check(truth.Delivery.Single(v => v.Feature == DeliveryFeature.HardwareDecoding) is { State: DeliveryState.FellBack, Label: "Automatic hardware decoding" } &&
                              !truth.Observed.Lines.Any(x => x.Contains(": verified")) && !truth.History[0].Lines.Any(x => x.StartsWith("Fell back")) &&
                              report.Delivery.Count == 2 && report.Delivery[0].Verdicts.Single().StartsWith("D3D11VA hardware decoding: ") &&
                              report.Delivery[1].Verdicts.Single().StartsWith("Automatic hardware decoding: fell back"),
                            "DELIVERY: native → stable: the stable attempt is judged against its own plan and evidence; the native D3D11VA verification stays in history");
                    }
                    finally { File.WriteAllText(state, original); }
                }

                // 9, 11, 12: current and previous both freeze -> stable, never back to current.
                Reset(); Mode(a, "freeze"); Mode(b, "freeze");
                {
                    int aBefore = Count(Launches(a)), bBefore = Count(Launches(b)), stableBefore = Count(stableLaunches);
                    await service.LaunchAsync(plan, 3);
                    var report = service.LastReport!;
                    check(report.Attempts.Count == 3 && Count(Launches(a)) == aBefore + 1 && Count(Launches(b)) == bBefore + 1 &&
                          Count(stableLaunches) == stableBefore + 1 && report.Attempts[2].Executable == stableExe,
                        "SUSTAINED RECOVERY: current then previous freeze -> stable; two native attempts, no bounce");
                    check(report.Recovery.Select(x => x.Step).SequenceEqual([nameof(PlaybackRecoveryStep.RetryOnPreviousNative), nameof(PlaybackRecoveryStep.UseStablePlayback)]),
                        "SUSTAINED RECOVERY: one recovery per failed attempt, each a different step");
                    check(StartOf(report.Attempts[2]) > StartOf(report.Attempts[1]) && Last(stableLaunches).Contains("|start="),
                        "SUSTAINED RECOVERY: stable resumes from the previous runtime's own later position");
                    check(service.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped && service.LastNativeObservation is null,
                        "SUSTAINED RECOVERY: stable result carries its own health and no native evidence");
                }

                // 8: the startup rollback was already spent -> a later freeze goes straight to stable.
                Reset(); Mode(a, "fail"); Mode(b, "freeze");
                {
                    int bBefore = Count(Launches(b)), stableBefore = Count(stableLaunches);
                    await service.LaunchAsync(plan, 3);
                    var report = service.LastReport!;
                    check(report.Attempts.Count == 3 && Count(Launches(b)) == bBefore + 1 && Count(stableLaunches) == stableBefore + 1 &&
                          report.Recovery.Count == 1 && report.Recovery[0].Step == nameof(PlaybackRecoveryStep.UseStablePlayback),
                        "SUSTAINED RECOVERY: startup rollback + later freeze shares one budget -> stable");
                    check(service.LastNativePlaybackStatus == NativeDvPlaybackStatus.PreviousRuntimeAlsoFailed,
                        "SUSTAINED RECOVERY: the status says both native runtimes failed");
                }

                // 10: previous exists but no longer validates -> stable directly.
                Reset(); Mode(a, "freeze"); Mode(b, "play");
                {
                    int bBefore = Count(Launches(b)), stableBefore = Count(stableLaunches);
                    using (var unreadable = new FileStream(Path.Combine(storeRoot, b.VersionId, b.LauncherRelativePath), FileMode.Open, FileAccess.Read, FileShare.None))
                        await service.LaunchAsync(plan, 3);
                    var report = service.LastReport!;
                    check(report.Attempts.Count == 2 && Count(Launches(b)) == bBefore && Count(stableLaunches) == stableBefore + 1 &&
                          report.Recovery.Single().Step == nameof(PlaybackRecoveryStep.UseStablePlayback),
                        "SUSTAINED RECOVERY: an unverifiable previous runtime is never launched; stable instead");
                }

                // 13: a freeze and a crash racing each other still recover once.
                Reset(); Mode(a, "freeze-crash"); Mode(b, "play");
                {
                    await service.LaunchAsync(plan, 3);
                    check(service.LastReport!.Attempts.Count == 2 && service.LastReport.Recovery.Count == 1,
                        "SUSTAINED RECOVERY: racing freeze and crash produce exactly one recovery");
                }

                // E: user pause and user stop never recover.
                foreach (string calm in new[] { "pause", "play" })
                {
                    Reset(); Mode(a, calm);
                    int aBefore = Count(Launches(a));
                    await service.LaunchAsync(plan, 3);
                    check(service.LastReport!.Attempts.Count == 1 && service.LastReport.Recovery.Count == 0 && Count(Launches(a)) == aBefore + 1 &&
                          service.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped && service.LastPlaybackHealth.StallEpisodes == 0,
                        "SUSTAINED RECOVERY: " + calm + " then stop never triggers recovery");
                }

                // A graphics reset is a device failure, not a bad native runtime.
                // It goes directly to compatibility without trying another native generation.
                Reset(); Mode(a, "gpu-lost-late"); Mode(b, "play");
                {
                    int bBefore = Count(Launches(b)), stableBefore = Count(stableLaunches);
                    int nativeFaultsBefore = service.NativeHealth.FaultCount(a.VersionId);
                    await service.LaunchAsync(plan, 3);
                    var report = service.LastReport!;
                    check(service.NativeHealth.FaultCount(a.VersionId) == nativeFaultsBefore && service.LastNativeHealth is null,
                        "TRANSITION RECOVERY: device removal does not diagnose or demote the native generation");
                    check(Count(Launches(b)) == bBefore && Count(stableLaunches) == stableBefore + 1 &&
                          report.Attempts.Count == 2 && report.Attempts[1].Renderer == "Compatibility D3D11" &&
                          report.Attempts[1].RecoveryResumeAt is > 0,
                        "TRANSITION RECOVERY: native device loss bypasses runtime rollback and resumes in compatibility");
                }
                // 23: stable playback that fails hard is reported, not relaunched.
                var stablePlan = await service.PrepareAsync([media], new("Reference", "Off", "Off", false, false),
                    new SystemSummary { MpvPath = stableExe }, new AppSettings { NativeDolbyVisionLane = false, AutoHdrSwitch = false }, new(1280, 720));
                foreach (var (failure, trigger) in new[] { ("crash-late", SustainedPlaybackHealth.RuntimeFailure), ("stall", SustainedPlaybackHealth.Stalled) })
                {
                    File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), failure);
                    int before = Count(stableLaunches);
                    await service.LaunchAsync(stablePlan, 3);
                    check(Count(stableLaunches) == before + 1 && service.LastReport!.Attempts.Count == 1 &&
                          service.LastRecovery?.Step == nameof(PlaybackRecoveryStep.NoRecoveryAvailable) && service.LastRecovery.Trigger == trigger.ToString(),
                        "SUSTAINED RECOVERY: stable " + failure + " is reported and not relaunched");
                }
                // A device removal after real progress takes one conservative recovery,
                // resumes from confirmed position, and never upgrades mid-film.
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "gpu-lost-late");
                {
                    int before = Count(stableLaunches);
                    await service.LaunchAsync(stablePlan, 3);
                    var report = service.LastReport!;
                    check(Count(stableLaunches) == before + 2 && report.Attempts.Count == 2 &&
                          report.Attempts[1].Renderer == "Compatibility D3D11" &&
                          report.Attempts[1].RecoveryResumeAt is > 0 &&
                          report.Recovery.Single().LaunchedAttempt is not null,
                        "TRANSITION RECOVERY: device removal resumes once on compatibility playback");
                }
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "power-fail-late");
                var powerService = new PlaybackService
                {
                    NativeDolbyVision = null, HealthPolicy = FastHealth,
                    TransitionObserverFactory = display =>
                    {
                        int reads = 0;
                        return new PlaybackTransitionObserver(display, () => ++reads == 1
                            ? new(10_000, 10_000, 1, 0) : new(14_000, 11_000, 1, 0));
                    }
                };
                await powerService.LaunchAsync(stablePlan, 3);
                check(powerService.LastReport!.Attempts.Count == 2 &&
                      powerService.LastReport.Attempts[1].Renderer == "Compatibility D3D11" &&
                      powerService.LastReport.Attempts[1].RecoveryResumeAt is > 0 &&
                      powerService.LastReport.Recovery.Single().Explanation.Contains("power transition"),
                    "TRANSITION RECOVERY: a power gap and failed player cause one compatible resume");
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "base");
                Mode(a, "full"); Mode(b, "base"); Reset();
            }
            if (only is null or "generated")
            {
                // The experimental Generated Motion runtime is a separate player. If it
                // fails mid-film, the stock player resumes once with blend smoothing.
                string gmDir = Path.Combine(root, "generated-motion");
                CopyPeer(gmDir);
                File.WriteAllText(Path.Combine(gmDir, "version.txt"), "generated-motion-peer");
                const string sdrProbe = "AMPROBE|1920|1080|24|h264|bt.1886|bt.709|aac|yuv420p|1.777777|120\n";
                File.WriteAllText(Path.Combine(gmDir, "probe.txt"), sdrProbe);
                File.WriteAllText(Path.Combine(stableDir, "probe.txt"), sdrProbe);
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "play");
                string gmExe = Path.Combine(gmDir, "DolbyVisionTests.exe");
                int Lines(string path) => File.Exists(path) ? File.ReadAllLines(path).Length : 0;
                var gmService = new PlaybackService
                {
                    NativeDolbyVision = null, HealthPolicy = FastHealth,
                    GeneratedMotionRuntimeResolver = () => new(gmExe, "gm-test", "generated motion test peer"),
                    GeneratedMotionPowerSource = () => new(true, false),
                };
                var system = new SystemSummary { MpvPath = stableExe, HasNvidia = true, NvidiaAdapter = "NVIDIA GeForce RTX 4080 Laptop GPU" };
                var request = new PlaybackOptions("Enhanced", "Off", "Off", false, false,
                    Intent: EnhancementIntent.ForEnhanced(DetailIntent.Preserve, MotionIntent.GeneratedMotion, CleanupIntent.PreserveTexture));
                var gmPlan = await gmService.PrepareAsync([media], request, system,
                    new AppSettings { NativeDolbyVisionLane = false, AutoHdrSwitch = false }, new(1920, 1080));
                check(gmPlan.Renderer == GeneratedMotionPolicy.Renderer && gmPlan.Executable == gmExe &&
                      gmPlan.Arguments.Contains("--vf=@fruc:lavfi=[nvofruc=fps=48]"),
                    "GENERATED MOTION: an explicit request on an eligible SDR source prepares the experimental runtime (" +
                    gmPlan.Renderer + ": " + string.Join(" | ", gmPlan.Reasons) + ")");

                File.WriteAllText(Path.Combine(gmDir, "behavior.txt"), "crash-late");
                int stableBefore = Lines(Path.Combine(stableDir, "launches.txt"));
                await gmService.LaunchAsync(gmPlan, 3);
                var report = gmService.LastReport!;
                string lastStable = File.ReadAllLines(Path.Combine(stableDir, "launches.txt"))[^1];
                check(report.Attempts.Count == 2 && report.Attempts[1].Executable == stableExe &&
                      report.Attempts[1].Renderer != GeneratedMotionPolicy.Renderer &&
                      !report.Attempts[1].Arguments.Any(a => a.Contains("nvofruc")) &&
                      report.Attempts[1].Arguments.Contains("--interpolation=yes") &&
                      report.Attempts[1].RecoveryResumeAt is > 0 &&
                      Lines(Path.Combine(stableDir, "launches.txt")) == stableBefore + 1 && lastStable.StartsWith("play|start=", StringComparison.Ordinal),
                    "GENERATED MOTION: a runtime crash resumes once, from position, on the stock player with blend smoothing");
                check(report.Recovery.Single().Explanation.Contains("Generated Motion runtime stopped", StringComparison.Ordinal) &&
                      report.FallbackHistory.Any(x => x.Contains("stock player", StringComparison.Ordinal)),
                    "GENERATED MOTION: the recovery is recorded and explained");

                File.WriteAllText(Path.Combine(gmDir, "behavior.txt"), "play");
                await gmService.LaunchAsync(gmPlan, 3);
                check(gmService.LastReport!.Attempts.Count == 1 && gmService.LastReport.Recovery.Count == 0,
                    "GENERATED MOTION: a user stop is never second-guessed into a relaunch");

                // A fault in vendor teardown after the film is over is a completed stop, not a failure.
                File.WriteAllText(Path.Combine(gmDir, "behavior.txt"), "stop-fault");
                int stopFaultCode = await gmService.LaunchAsync(gmPlan, 3);
                check(stopFaultCode == 0 && gmService.LastReport!.ExitCode == 0 && gmService.LastReport.Attempts.Count == 1 &&
                      gmService.LastReport.Recovery.Count == 0 && gmService.LastPlaybackHealth?.State == SustainedPlaybackHealth.UserStopped,
                    "GENERATED MOTION: a teardown fault after a requested stop is contained as a completed stop");
                File.WriteAllText(Path.Combine(gmDir, "behavior.txt"), "eof-fault");
                int eofFaultCode = await gmService.LaunchAsync(gmPlan, 30);
                check(eofFaultCode == 0 && gmService.LastReport!.Attempts.Count == 1 && gmService.LastReport.Recovery.Count == 0 &&
                      gmService.LastPlaybackHealth?.State == SustainedPlaybackHealth.EndedNormally,
                    "GENERATED MOTION: a teardown fault after end of file is contained and never replays the film (code " + eofFaultCode +
                    ", attempts " + gmService.LastReport.Attempts.Count + ", health " + gmService.LastPlaybackHealth?.State + ")");

                File.Delete(Path.Combine(stableDir, "probe.txt"));
                File.WriteAllText(Path.Combine(stableDir, "behavior.txt"), "base");
            }
            if (only is null or "unprotected")
            {
                // An exclusive owner models GC winning the race after selection.
                string pins = Path.Combine(storeRoot, NativeDvRuntimeStore.PinDirectoryName); Directory.CreateDirectory(pins);
                using var deletion = new FileStream(Path.Combine(pins, a.VersionId + ".pin"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                int before = File.Exists(Path.Combine(storeRoot, a.VersionId, "launches.txt")) ? File.ReadAllLines(Path.Combine(storeRoot, a.VersionId, "launches.txt")).Length : 0;
                Mode(a, "full"); Mode(b, "base");
                int faultsBefore = service.NativeHealth.FaultCount(a.VersionId);
                await service.LaunchAsync(plan, 0);
                int after = File.Exists(Path.Combine(storeRoot, a.VersionId, "launches.txt")) ? File.ReadAllLines(Path.Combine(storeRoot, a.VersionId, "launches.txt")).Length : 0;
                check(before == after, "RECOVERY: production never launches when generation pin acquisition fails");
                check(service.NativeHealth.FaultCount(a.VersionId) == faultsBefore, "RECOVERY: a cleanup conflict does not poison a valid runtime");
                check(service.LastReport!.Plan!.Executable == stableExe && service.LastNativeObservation is null, "RECOVERY: protection failure falls through truthfully to the selected stable runtime");
            }
            if (only is null or "expired")
            {
                for (int i = 0; i < 32; i++)
                    await service.PrepareAsync([media], new("Reference", "Off", "Off", false, false),
                        new SystemSummary { MpvPath = stableExe }, new AppSettings { NativeDolbyVisionLane = true, AllowNativeDolbyVisionDownload = false, AutoHdrSwitch = false }, new(1280, 720));
                bool expired = false;
                try { await service.LaunchAsync(plan, 0); }
                catch (InvalidOperationException ex) when (ex.Message.Contains("expired")) { expired = true; }
                check(expired, "RECOVERY: expired native planning metadata can never bypass the protected launch path");
            }
        }
        finally { Environment.SetEnvironmentVariable("ADAPTIVE_MEDIA_DATA_DIR", prior); Directory.Delete(root, true); }
    }

    private static void CopyPeer(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "version.txt"), "0.41.0-1044-g14f2d48cb");
        foreach (string name in new[] { "DolbyVisionTests.exe", "DolbyVisionTests.dll", "DolbyVisionTests.deps.json", "DolbyVisionTests.runtimeconfig.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(folder, name));
    }

    private static async Task PinsAsync(string root, Action<bool, string> check)
    {
        string storeRoot = Path.Combine(root, "pins-store");
        string id = new('c', 64);
        string generation = Path.Combine(storeRoot, id); Directory.CreateDirectory(generation);
        File.WriteAllText(Path.Combine(generation, "runtime"), "intact");
        var store = new NativeDvRuntimeStore(storeRoot);
        Process StartOwner()
        {
            var psi = NativeProcess.StartInfo(Path.Combine(AppContext.BaseDirectory, "DolbyVisionTests.exe"), ["--pin-child", storeRoot, id]);
            psi.RedirectStandardInput = true;
            return Process.Start(psi)!;
        }
        using var first = StartOwner(); using var second = StartOwner();
        try
        {
            string? one = await first.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            string? two = await second.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            check(one == "protected" && two == "protected", "PINS: concurrent real playback processes both own protection");
            await first.StandardInput.WriteLineAsync("release"); await first.WaitForExitAsync();
            check(new NativeDvRuntimeLifecycle(store).CollectGarbage(null, new(null, null, null)) == 0 && File.ReadAllText(Path.Combine(generation, "runtime")) == "intact", "PINS: releasing first owner cannot expose second owner to partial GC");
            second.Kill(true); await second.WaitForExitAsync();
            // Windows can release a terminated owner's share lock a few milliseconds
            // after the process is reported exited (measured: up to ~7 ms under
            // contention). GC correctly skips a generation it cannot lease
            // exclusively and collects it on a later pass, so what must hold is
            // eventual collection, bounded, with the files intact until then.
            int collected = 0;
            var releaseDeadline = Stopwatch.StartNew();
            while (collected == 0 && releaseDeadline.Elapsed < TimeSpan.FromSeconds(10))
            {
                collected = new NativeDvRuntimeLifecycle(store).CollectGarbage(null, new(null, null, null));
                if (collected == 0)
                {
                    check(File.ReadAllText(Path.Combine(generation, "runtime")) == "intact", "PINS: a skipped collection never leaves a partial deletion");
                    await Task.Delay(25);
                }
            }
            check(collected == 1 && !Directory.Exists(generation), "PINS: GC resumes after the last owner releases");
            check(store.PinGeneration(id) is null, "PINS: generation deleted between selection and launch cannot be pinned");
            Directory.CreateDirectory(generation);
            using (var deleting = store.TryAcquireGenerationDeletionLock(id))
            {
                check(deleting is not null, "PINS: GC can acquire its exclusive lifetime lease");
                using var contender = StartOwner();
                try
                {
                    check(await contender.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)) == "unprotected",
                        "PINS: playback cannot acquire protection after deletion wins, even while files still exist");
                    Directory.Delete(generation, true);
                }
                finally { if (!contender.HasExited) contender.Kill(true); await contender.WaitForExitAsync(); }
            }
            check(store.PinGeneration(id) is null, "PINS: deletion lock release cannot resurrect a missing generation");
        }
        finally
        {
            foreach (var child in new[] { first, second }) { if (!child.HasExited) child.Kill(true); await child.WaitForExitAsync(); }
        }
    }
}
