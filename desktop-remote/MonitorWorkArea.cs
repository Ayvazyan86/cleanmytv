using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TclRemote;

internal static class MonitorWorkArea
{
    private const uint MonitorDefaultToNearest = 2;

    internal static Rect For(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var source = PresentationSource.FromVisual(window);
        if (handle == IntPtr.Zero || source?.CompositionTarget is not { } target)
            return SystemParameters.WorkArea;

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return SystemParameters.WorkArea;

        var toDip = target.TransformFromDevice;
        var topLeft = toDip.Transform(new Point(info.Work.Left, info.Work.Top));
        var bottomRight = toDip.Transform(new Point(info.Work.Right, info.Work.Bottom));
        return new Rect(topLeft, bottomRight);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
