using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AdaptiveMedia;

internal sealed class HostedPlaybackWindow : Window
{
    private readonly HostedVideoHwnd _video = new() { Focusable = false };
    private readonly DockPanel _layout = new() { LastChildFill = true, Focusable = true };
    private readonly StackPanel _toolbar = new() { Orientation = Orientation.Horizontal, Margin = new(8, 4, 8, 4) };
    private readonly Button _pause = new() { Content = "_Pause", IsEnabled = false };
    private readonly Button _fullscreen = new() { Content = "_Fullscreen" };
    private readonly Button _back = new() { Content = "_Return to launcher" };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 0, 0, 0), Text = "Opening playback…" };
    private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HostedPlaybackTarget? _target;
    private bool _stop, _allowClose, _commandInProgress;
    private Rect? _normal;
    private IInputElement? _windowedFocus;
    private WindowState _returnState;

    internal HostedPlaybackWindow(Window owner)
    {
        Owner = owner;
        Title = "DemiMedia playback";
        Style = (Style)FindResource("Dm.Window");
        WindowTheme.UseDarkFrame(this);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowActivated = owner.IsActive;
        Width = 900;
        Height = 600;
        MinWidth = 460;
        MinHeight = 310;
        foreach (var button in new[] { _pause, _fullscreen, _back })
        {
            button.Style = (Style)FindResource("Dm.ToolButton");
            button.Margin = new(0, 0, 8, 0);
            _toolbar.Children.Add(button);
        }
        AutomationProperties.SetHelpText(_fullscreen, "F11 toggles fullscreen. Escape exits fullscreen.");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        _toolbar.Children.Add(_status);
        DockPanel.SetDock(_toolbar, Dock.Bottom);
        _layout.Children.Add(_toolbar);
        _layout.Children.Add(_video);
        Content = _layout;
        _pause.Click += async (_, _) => await TogglePauseAsync();
        _fullscreen.Click += (_, _) => ToggleFullscreen();
        _back.Click += (_, _) => RequestStop();
        Closing += OnClosing;
        PreviewKeyDown += HandleKeys;
    }

    internal async Task<HostedPlaybackTarget?> OpenAsync()
    {
        try
        {
            Show();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (_video.Handle == 0) return null;
            _target = new(_video.Handle, HostedVideoHwnd.HasPlayerChild, () =>
            {
                Finish();
                return Task.CompletedTask;
            });
            if (_stop) _target.RequestStop();
            _ = EnableControlsAsync(_target);
            return _target;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            DiagnosticsStore.Event("warning", "hosted-window", "The app-owned window could not be opened.");
            return null;
        }
    }

    private async Task EnableControlsAsync(HostedPlaybackTarget target)
    {
        await Task.WhenAny(target.Attached, _finished.Task);
        if (_finished.Task.IsCompleted || _stop) return;
        _status.Visibility = Visibility.Collapsed;
        _pause.IsEnabled = true;
        if (IsActive) _pause.Focus();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        RequestStop();
    }

    internal void RequestStop()
    {
        if (_stop) return;
        _stop = true;
        _pause.IsEnabled = _fullscreen.IsEnabled = _back.IsEnabled = false;
        _status.Visibility = Visibility.Visible;
        _status.Text = "Closing playback…";
        _target?.RequestStop();
    }

    internal bool StopRequested => _stop;

    internal void Finish()
    {
        if (_allowClose) return;
        _allowClose = true;
        _finished.TrySetResult();
        Close();
    }

    private async Task TogglePauseAsync()
    {
        if (!_pause.IsEnabled || _commandInProgress || _target?.PipeName is not { } pipe) return;
        _commandInProgress = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await using var ipc = new MpvIpc(pipe);
            await ipc.ConnectAsync(timeout.Token);
            if (await ipc.CommandSucceededAsync(["cycle", "pause"], timeout.Token) &&
                await ipc.CommandAsync(["get_property", "pause"], timeout.Token) is { } paused)
                _pause.Content = paused.GetBoolean() ? "_Resume" : "_Pause";
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            if (!_stop && !_finished.Task.IsCompleted)
            {
                _status.Visibility = Visibility.Visible;
                _status.Text = "The player did not answer.";
            }
        }
        finally { _commandInProgress = false; }
    }

    private async void HandleKeys(object sender, KeyEventArgs e)
    {
        if (e.IsRepeat && (e.Key is Key.F11 or Key.Escape || e.Key == Key.Space && Keyboard.FocusedElement is not Button))
        {
            e.Handled = true;
            return;
        }
        if (e.Key == Key.F11 && !_stop) ToggleFullscreen();
        else if (e.Key == Key.Escape && _normal is not null) ToggleFullscreen();
        else if (e.Key == Key.Escape) RequestStop();
        else if (e.Key == Key.Space && Keyboard.FocusedElement is not Button)
        {
            e.Handled = true;
            await TogglePauseAsync();
        }
        else return;
        e.Handled = true;
    }

    private void ToggleFullscreen()
    {
        if (_normal is not null)
        {
            RestoreWindowed();
            return;
        }

        _windowedFocus = FocusManager.GetFocusedElement(this);
        _returnState = WindowState;
        if (_returnState != WindowState.Normal) WindowState = WindowState.Normal;
        _normal = new(Left, Top, Width, Height);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        if (IsActive) _layout.Focus();
        _toolbar.Visibility = Visibility.Collapsed;
        if (!HostedVideoHwnd.PlaceFullscreen(new WindowInteropHelper(this).Handle))
        {
            RestoreWindowed();
            _status.Visibility = Visibility.Visible;
            _status.Text = "Fullscreen is unavailable on this display.";
        }
    }

    private void RestoreWindowed()
    {
        if (_normal is not { } normal) return;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        (Left, Top, Width, Height) = (normal.Left, normal.Top, normal.Width, normal.Height);
        WindowState = _returnState;
        _toolbar.Visibility = Visibility.Visible;
        _normal = null;
        var focus = _windowedFocus ?? _fullscreen;
        _windowedFocus = null;
        FocusManager.SetFocusedElement(this, focus);
        if (IsActive) Keyboard.Focus(focus);
    }
}
