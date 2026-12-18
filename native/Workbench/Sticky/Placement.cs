using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Workbench
{
    // 位置一律用「显示器工作区里的比例」，不用绝对坐标 —— 换分辨率/多屏都不会跑飞。
    public sealed record SavedPosition(string Monitor, double X, double Y);

    public readonly record struct PixelRect(int X, int Y, int Width, int Height);
    public readonly record struct PixelPoint(int X, int Y);

    public static class WindowPlacement
    {
        /// <summary>按比例还原：area 与 size 必须是同一套单位（这里统一用物理像素）。</summary>
        public static PixelPoint Restore(PixelRect area, int width, int height, SavedPosition saved)
        {
            var fx = ValidFraction(saved?.X, 1);
            var fy = ValidFraction(saved?.Y, 0);
            return new PixelPoint(
                area.X + (int)Math.Round(fx * Math.Max(0, area.Width - width)),
                area.Y + (int)Math.Round(fy * Math.Max(0, area.Height - height)));
        }

        /// <summary>先夹进工作区，再看哪条边离得够近就贴上去。</summary>
        public static PixelPoint Snap(PixelRect area, PixelRect window, int threshold)
        {
            var maxX = area.X + Math.Max(0, area.Width - window.Width);
            var maxY = area.Y + Math.Max(0, area.Height - window.Height);
            var x = Math.Clamp(window.X, area.X, maxX);
            var y = Math.Clamp(window.Y, area.Y, maxY);
            if (x - area.X <= threshold) x = area.X;
            else if (maxX - x <= threshold) x = maxX;
            if (y - area.Y <= threshold) y = area.Y;
            else if (maxY - y <= threshold) y = maxY;
            return new PixelPoint(x, y);
        }

        /// <summary>抓当前比例，写进配置。</summary>
        public static SavedPosition Capture(string monitor, PixelRect area, PixelRect window)
            => new(monitor,
                Fraction(window.X - area.X, area.Width - window.Width),
                Fraction(window.Y - area.Y, area.Height - window.Height));

        static double Fraction(int offset, int space)
            => space > 0 ? Math.Clamp((double)offset / space, 0, 1) : 0;

        static double ValidFraction(double? value, double fallback)
            => value is { } n && double.IsFinite(n) ? Math.Clamp(n, 0, 1) : fallback;
    }

    /// <summary>多屏枚举 + 工作区（物理像素）。</summary>
    public static class Screens
    {
        public sealed record Screen(string DeviceName, PixelRect Work, PixelRect Bounds);

        const uint MONITORINFOF_PRIMARY = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

        [DllImport("user32.dll")]
        static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

        public static List<Screen> All()
        {
            var list = new List<Screen>();
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr d) =>
                {
                    var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                    if (GetMonitorInfo(hMon, ref mi))
                    {
                        list.Add(new Screen(mi.szDevice,
                            new PixelRect(mi.rcWork.Left, mi.rcWork.Top,
                                mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top),
                            new PixelRect(mi.rcMonitor.Left, mi.rcMonitor.Top,
                                mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top)));
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return list;
        }

        /// <summary>窗口当前所在的那块屏。</summary>
        public static Screen Current(IntPtr hwnd)
        {
            try
            {
                var hMon = MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    return new Screen(mi.szDevice,
                        new PixelRect(mi.rcWork.Left, mi.rcWork.Top,
                            mi.rcWork.Right - mi.rcWork.Left, mi.rcWork.Bottom - mi.rcWork.Top),
                        new PixelRect(mi.rcMonitor.Left, mi.rcMonitor.Top,
                            mi.rcMonitor.Right - mi.rcMonitor.Left, mi.rcMonitor.Bottom - mi.rcMonitor.Top));
                }
            }
            catch { }
            var all = All();
            return all.Count > 0 ? all[0] : new Screen("", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080));
        }

        public static Screen ByName(string name)
        {
            var all = All();
            foreach (var s in all) if (string.Equals(s.DeviceName, name, StringComparison.OrdinalIgnoreCase)) return s;
            return all.Count > 0 ? all[0] : new Screen(name ?? "", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080));
        }
    }

    /// <summary>Win32 窗口移动（绕开 WPF 的 Left/Top，避免 DPI 换算）。</summary>
    public static class Win
    {
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

        public static PixelRect Bounds(IntPtr hwnd)
        {
            if (!GetWindowRect(hwnd, out var r)) return new PixelRect(0, 0, 0, 0);
            return new PixelRect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        public static void Move(IntPtr hwnd, PixelPoint p)
            => SetWindowPos(hwnd, IntPtr.Zero, p.X, p.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
}