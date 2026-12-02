using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace AdaptiveMedia;

/// <summary>Owns the native parent for mpv's child. Input stays on the WPF chrome.</summary>
internal sealed class HostedVideoHwnd : HwndHost
{
    private delegate bool ChildCallback(nint window, nint state);

    protected override HandleRef BuildWindowCore(HandleRef parent)
    {
        const uint childVisibleDisabledClipped = 0x5E000000;
        const uint blackRectangle = 0x00000004;
        nint window = CreateWindowEx(0, "static", "", childVisibleDisabledClipped | blackRectangle,
            0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(this, window);
    }

    protected override void DestroyWindowCore(HandleRef window) => DestroyWindow(window.Handle);

    internal static bool HasPlayerChild(nint host, int processId)
    {
        bool attached = false;
        EnumChildWindows(host, (child, _) =>
        {
            GetWindowThreadProcessId(child, out uint owner);
            attached = owner == processId && GetParent(child) == host && IsWindowVisible(child);
            return !attached;
        }, 0);
        return attached;
    }

    [DllImport("user32", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string windowClass, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern bool EnumChildWindows(nint parent, ChildCallback callback, nint state);
    [DllImport("user32")] private static extern nint GetParent(nint window);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { internal int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { internal uint Size; internal Rect Screen, Work; internal uint Flags; }

    internal static bool PlaceFullscreen(nint window)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        const uint nearestMonitor = 2;
        const uint keepZOrderAndActivation = 0x0014;
        if (!GetMonitorInfo(MonitorFromWindow(window, nearestMonitor), ref info)) return false;
        var screen = info.Screen;
        // Both calls use virtual-desktop pixels for this per-monitor-aware top-level
        // HWND. Scaling the virtual origin with the current monitor's DPI can shift
        // the window onto another monitor with a different scale.
        return SetWindowPos(window, 0, screen.Left, screen.Top, screen.Right - screen.Left,
            screen.Bottom - screen.Top, keepZOrderAndActivation);
    }

    [DllImport("user32")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y,
        int width, int height, uint flags);
}
