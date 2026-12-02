using System.Collections.Immutable;
using System.Globalization;

namespace AdaptiveMedia;

/// <summary>An app-owned window and its lifetime for one opt-in player attempt.</summary>
internal sealed class HostedPlaybackTarget(nint window, Func<nint, int, bool> hasChild, Func<Task> releaseWindow)
{
    internal const string LaunchSwitch = "--experimental-hosted-playback";
    private const string PipeArgument = @"--input-ipc-server=\\.\pipe\";
    private readonly TaskCompletionSource _attached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Attached => _attached.Task;
    internal Task StopRequested => _stop.Task;
    internal bool AttachTimedOut { get; private set; }
    internal string? PipeName { get; private set; }

    internal static bool CanHost(PlaybackPlan plan)
    {
        if (plan.Renderer != "Compatibility D3D11" || !plan.Source.Known || !plan.Source.IsKnownSdr ||
            !string.Equals(plan.Source.Codec, "h264", StringComparison.OrdinalIgnoreCase) || plan.Target.Fullscreen ||
            plan.Target.Display?.WindowsHdrPathActive == true || plan.Color?.RendererTarget != ColorDelivery.Sdr ||
            plan.BitstreamPlanned || plan.RtxHdrConstructed || plan.RtxSrConstructed || plan.FitPlanned) return false;
        int boundary = plan.Arguments.IndexOf("--");
        return boundary >= 0 && plan.Arguments.Length == boundary + 2 &&
            plan.Arguments.Take(boundary).Count(option => option == PipeArgument + plan.PipeName) == 1 &&
            Path.GetExtension(plan.Arguments[boundary + 1]).ToLowerInvariant() is ".mkv" or ".mp4" &&
            File.Exists(plan.Arguments[boundary + 1]);
    }

    internal PlaybackPlan CreatePlan(PlaybackPlan plan)
    {
        PipeName = "adaptive-media-hosted-" + Guid.NewGuid().ToString("N");
        int boundary = plan.Arguments.IndexOf("--");
        var options = plan.Arguments.Take(boundary)
            .Select(option => option == PipeArgument + plan.PipeName ? PipeArgument + PipeName : option).ToImmutableArray();
        string wid = unchecked((uint)window.ToInt64()).ToString(CultureInfo.InvariantCulture);
        return plan with
        {
            Arguments = [..options, "--wid=" + wid, "--focus-on=never", "--input-vo-keyboard=no", ..plan.Arguments.Skip(boundary)],
            PipeName = PipeName,
            Reasons = plan.Reasons.Insert(0, "An app-owned playback window was requested for this attempt."),
        };
    }

    internal void RequestStop() => _stop.TrySetResult();
    internal Task ReleaseWindowAsync() => releaseWindow();
    internal void NoteTimeout() => AttachTimedOut = true;

    internal bool TryAttach(int process)
    {
        if (!hasChild(window, process)) return false;
        _attached.TrySetResult();
        return true;
    }

    internal bool CanFallback(int exitCode, PlaybackHealthSnapshot? health) =>
        !_attached.Task.IsCompleted && !_stop.Task.IsCompleted && health?.PlaybackProgressed != true &&
        health?.State is not (SustainedPlaybackHealth.UserStopped or SustainedPlaybackHealth.EndedNormally or SustainedPlaybackHealth.SourceFailure) &&
        (AttachTimedOut || exitCode != 0);
}
