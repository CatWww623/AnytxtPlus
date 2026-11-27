using System;
using System.Runtime.InteropServices;

namespace AnytxtPlus.App;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point
    {
        public int X;
        public int Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public IntPtr Window;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
    [DllImport("user32.dll")]
    private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out WindowRectangle bounds);
    internal static IntPtr AdjustMaximizedBounds(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmWindowPosChanging = 0x0046;
        const uint noSize = 0x0001;
        const uint noMove = 0x0002;
        if (message != wmWindowPosChanging || lParam == IntPtr.Zero || !IsZoomed(window))
        {
            return IntPtr.Zero;
        }
        var position = Marshal.PtrToStructure<WindowPosition>(lParam);
        if ((position.Flags & (noSize | noMove)) == (noSize | noMove) || !GetWindowRect(window, out var current))
        {
            return IntPtr.Zero;
        }
        // 此时系统已完成最大化换算。用即将落位的屏幕矩形选屏，可覆盖跨屏移动和负坐标。
        var x = (position.Flags & noMove) == 0 ? position.X : current.Left;
        var y = (position.Flags & noMove) == 0 ? position.Y : current.Top;
        var width = (position.Flags & noSize) == 0 ? position.Width : current.Right - current.Left;
        var height = (position.Flags & noSize) == 0 ? position.Height : current.Bottom - current.Top;
        var work = System.Windows.Forms.Screen.FromRectangle(new System.Drawing.Rectangle(x, y, width, height)).WorkingArea;
        position.X = work.Left;
        position.Y = work.Top;
        position.Width = work.Width;
        position.Height = work.Height;
        position.Flags &= ~(noMove | noSize);
        Marshal.StructureToPtr(position, lParam, false);
        // 保留系统的后续消息处理，以更新还原位置和窗口布局。
        return IntPtr.Zero;
    }
    [DllImport("user32.dll")]
    internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    internal static double MonitorScale(System.Windows.Forms.Screen screen)
    {
        var monitor = MonitorFromPoint(new Point { X = screen.Bounds.Left + screen.Bounds.Width / 2, Y = screen.Bounds.Top + screen.Bounds.Height / 2 }, 2);
        return GetDpiForMonitor(monitor, 0, out var x, out _) == 0 ? x / 96.0 : 1;
    }
}
