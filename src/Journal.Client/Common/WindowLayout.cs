using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Journal.Client;

internal static class WindowLayout
{
    internal static void Fit(Window window, bool center)
    {
        if (window.WindowState != WindowState.Normal) return;
        var handle = new WindowInteropHelper(window).Handle;
        var source = HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is not { } target) return;
        var owner = window.Owner is { } parent ? new WindowInteropHelper(parent).Handle : IntPtr.Zero;
        var monitor = MonitorFromWindow(center && owner != IntPtr.Zero ? owner : handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;
        var transform = target.TransformFromDevice;
        var work = Rect.Transform(info.Work.ToRect(), transform);
        var requested = new Rect(window.Left, window.Top, window.Width, window.Height);
        if (center)
        {
            var anchor = owner != IntPtr.Zero && GetWindowRect(owner, out var ownerRect) ? Rect.Transform(ownerRect.ToRect(), transform) : work;
            requested.Location = new Point(anchor.Left + (anchor.Width - requested.Width) / 2, anchor.Top + (anchor.Height - requested.Height) / 2);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
        }
        var bounds = Constrain(work, requested);
        // Keep native resizing/maximizing unrestricted when the window later moves to a larger monitor.
        window.MinWidth = Math.Min(window.MinWidth, bounds.Width);
        window.MinHeight = Math.Min(window.MinHeight, bounds.Height);
        window.Width = bounds.Width; window.Height = bounds.Height;
        window.Left = bounds.Left; window.Top = bounds.Top;
    }

    internal static Rect Constrain(Rect workArea, Rect requested)
    {
        var width = Math.Min(requested.Width, workArea.Width);
        var height = Math.Min(requested.Height, workArea.Height);
        return new Rect(Math.Clamp(requested.Left, workArea.Left, workArea.Right - width),
            Math.Clamp(requested.Top, workArea.Top, workArea.Bottom - height), width, height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);
}
