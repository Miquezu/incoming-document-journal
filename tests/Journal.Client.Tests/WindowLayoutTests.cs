using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Journal.Client;

namespace Journal.Client.Tests;

public class WindowLayoutTests
{
    [Theory]
    [InlineData(1)] [InlineData(1.25)] [InlineData(1.5)] [InlineData(2)] [InlineData(3)]
    public void Oversized_windows_fit_the_work_area_at_different_dpi(double scale)
    {
        var work = new Rect(0, 0, 1920 / scale, 1030 / scale);
        foreach (var size in new[] { new Size(1440, 900), new Size(1100, 850), new Size(500, 560) })
        {
            var bounds = WindowLayout.Constrain(work, new Rect(new Point(-20, -38), size));
            Assert.True(work.Contains(bounds));
            Assert.Equal(Math.Min(work.Width, size.Width), bounds.Width);
            Assert.Equal(Math.Min(work.Height, size.Height), bounds.Height);
        }
    }

    [Theory]
    [InlineData(-1536, 0)] [InlineData(1920, 0)] [InlineData(0, -1080)] [InlineData(0, 40)]
    public void Monitor_offsets_and_taskbars_are_respected(double left, double top)
    {
        var work = new Rect(left, top, 1536, 824);
        Assert.Equal(work, WindowLayout.Constrain(work, new Rect(left - 100, top - 100, 1800, 1000)));
        var inside = new Rect(left + 20, top + 20, 500, 300);
        Assert.Equal(inside, WindowLayout.Constrain(work, inside));
        Assert.Equal(new Rect(left + 1036, top + 524, 500, 300),
            WindowLayout.Constrain(work, new Rect(left + 1500, top + 800, 500, 300)));
    }

    internal static void AssertNativeChromeAndBounds(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        const int controls = 0x80000 | 0x20000 | 0x10000; // WS_SYSMENU, WS_MINIMIZEBOX, WS_MAXIMIZEBOX
        Assert.Equal(controls, GetWindowLong(handle, -16) & controls);
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        Assert.True(GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor));
        Assert.True(GetWindowRect(handle, out var bounds));
        Assert.InRange(bounds.Left, monitor.Work.Left - 1, monitor.Work.Right);
        Assert.InRange(bounds.Top, monitor.Work.Top - 1, monitor.Work.Bottom);
        Assert.InRange(bounds.Right, monitor.Work.Left, monitor.Work.Right + 1);
        Assert.InRange(bounds.Bottom, monitor.Work.Top, monitor.Work.Bottom + 1);
    }

    internal static void RequestNativeClose(Window window) => SendMessage(new WindowInteropHelper(window).Handle, 0x112, 0xF060, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
