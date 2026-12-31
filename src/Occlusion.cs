using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace KokomiCollector
{
    public static class Occlusion
    {
        private const int RGN_AND = 1;
        private const int RGN_OR = 2;
        private const int RGN_DIFF = 4;
        private const int NULLREGION = 1;
        private const int COMPLEXREGION = 3;
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x20;
        private const int WS_EX_TOOLWINDOW = 0x80;
        private const int WS_EX_LAYERED = 0x80000;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int DWMWA_CLOAKED = 14;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr hWnd, out uint pcrKey, out byte pbAlpha, out uint pdwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr hWnd, IntPtr hRgn);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);
        [DllImport("gdi32.dll")] private static extern int CombineRgn(IntPtr hrgnDst, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int iMode);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out uint pvAttribute, int cbAttribute);

        private static RECT GetRect(IntPtr h)
        {
            RECT r;
            if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) != 0)
                GetWindowRect(h, out r);
            return r;
        }

        private static bool IsCloaked(IntPtr h)
        {
            uint c;
            DwmGetWindowAttribute(h, DWMWA_CLOAKED, out c, 4);
            return c != 0;
        }

        private static bool IsOpaque(IntPtr h)
        {
            int ex = GetWindowLongW(h, GWL_EXSTYLE);
            if ((ex & WS_EX_TRANSPARENT) != 0) return false;
            if ((ex & WS_EX_LAYERED) != 0)
            {
                uint key, flags;
                byte alpha;
                if (!GetLayeredWindowAttributes(h, out key, out alpha, out flags)) return false;
                if ((flags & 1) != 0 || ((flags & 2) != 0 && alpha < 255)) return false;
            }
            if ((ex & WS_EX_TOOLWINDOW) != 0)
            {
                var sb = new StringBuilder(64);
                GetClassNameW(h, sb, 64);
                string cls = sb.ToString();
                if (cls != "Shell_TrayWnd" && cls != "Shell_SecondaryTrayWnd") return false;
            }
            IntPtr rgn = CreateRectRgn(0, 0, 0, 0);
            int kind = GetWindowRgn(h, rgn);
            DeleteObject(rgn);
            return kind != COMPLEXREGION && !IsCloaked(h);
        }

        public static HashSet<long> FullyCovered(IEnumerable<long> hwnds)
        {
            var want = new HashSet<long>();
            foreach (long h in hwnds)
            {
                if (!IsIconic(new IntPtr(h))) want.Add(h);
            }
            if (want.Count == 0) return new HashSet<long>();

            IntPtr oldDpi = IntPtr.Zero;
            try { oldDpi = SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }

            IntPtr left = CreateRectRgn(0, 0, 0, 0);
            var hidden = new HashSet<long>();
            var todo = new HashSet<long>();
            foreach (long h in want)
            {
                if (IsCloaked(new IntPtr(h))) hidden.Add(h);
                else todo.Add(h);
            }

            try
            {
                if (todo.Count > 0)
                {
                    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr hm, IntPtr hdc, ref RECT r, IntPtr l)
                    {
                        IntPtr q = CreateRectRgn(r.Left, r.Top, r.Right, r.Bottom);
                        CombineRgn(left, left, q, RGN_OR);
                        DeleteObject(q);
                        return true;
                    }, IntPtr.Zero);

                    EnumWindows(delegate(IntPtr h, IntPtr l)
                    {
                        if (!IsWindowVisible(h) || IsIconic(h)) return true;
                        RECT r = GetRect(h);
                        if (r.Right <= r.Left || r.Bottom <= r.Top) return true;
                        IntPtr q = CreateRectRgn(r.Left, r.Top, r.Right, r.Bottom);
                        try
                        {
                            long hv = h.ToInt64();
                            if (todo.Contains(hv))
                            {
                                IntPtr seen = CreateRectRgn(0, 0, 0, 0);
                                if (CombineRgn(seen, left, q, RGN_AND) == NULLREGION)
                                    hidden.Add(hv);
                                DeleteObject(seen);
                                todo.Remove(hv);
                            }
                            if (todo.Count > 0 && IsOpaque(h))
                                CombineRgn(left, left, q, RGN_DIFF);
                        }
                        finally
                        {
                            DeleteObject(q);
                        }
                        return todo.Count > 0;
                    }, IntPtr.Zero);
                }
            }
            finally
            {
                DeleteObject(left);
                if (oldDpi != IntPtr.Zero)
                {
                    try { SetThreadDpiAwarenessContext(oldDpi); } catch { }
                }
            }
            return hidden;
        }
    }
}
