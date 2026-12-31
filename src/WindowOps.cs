using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KokomiCollector
{
    internal static class WinOpsNative
    {
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const int SW_HIDE = 0;
        public const int SW_MAXIMIZE = 3;
        public const int SW_SHOWNOACTIVATE = 4;
        public const int SW_RESTORE = 9;

        public const uint WS_POPUP = 0x80000000;
        public const uint WS_EX_TOPMOST = 0x00000008;
        public const uint WS_EX_TRANSPARENT = 0x00000020;
        public const uint WS_EX_TOOLWINDOW = 0x00000080;
        public const uint WS_EX_LAYERED = 0x00080000;
        public const uint WS_EX_NOACTIVATE = 0x08000000;

        public const uint LWA_ALPHA = 0x00000002;
        public const int RGN_DIFF = 4;
        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        public const uint WM_DESTROY = 0x0002;
        public const uint WM_CLOSE = 0x0010;
        public const uint WM_QUERYENDSESSION = 0x0011;
        public const uint WM_ENDSESSION = 0x0016;
        public const uint WM_MOUSEACTIVATE = 0x0021;
        public const uint WM_DISPLAYCHANGE = 0x007E;
        public const uint WM_NCHITTEST = 0x0084;
        public const uint WM_TIMER = 0x0113;
        public const uint WM_MOUSEWHEEL = 0x020A;
        public const uint WM_POWERBROADCAST = 0x0218;
        public const int PBT_POWERSETTINGCHANGE = 0x8013;

        public const int MA_NOACTIVATE = 3;
        public const int HTTRANSPARENT = -1;
        public const int BLACK_BRUSH = 4;

        public const uint SYNCHRONIZE = 0x00100000;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint WAIT_TIMEOUT = 0x00000102;
        public const int ERROR_ALREADY_EXISTS = 183;

        public const uint ES_CONTINUOUS = 0x80000000;
        public const uint ES_SYSTEM_REQUIRED = 0x00000001;
        public const uint ES_DISPLAY_REQUIRED = 0x00000002;

        public const int SM_CXSCREEN = 0;
        public const int SM_CYSCREEN = 1;
        public const int SM_CXVIRTUALSCREEN = 78;

        public const uint GA_ROOT = 2;
        public const uint MONITOR_DEFAULTTONULL = 0;
        public const uint SMTO_ABORTIFHUNG = 0x0002;

        public const uint CREATE_NEW_PROCESS_GROUP = 0x00000200;
        public const uint CREATE_NO_WINDOW = 0x08000000;

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSW
        {
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public uint dwProcessId;
            public uint dwThreadId;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("user32.dll")]
        public static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromRect(ref RECT lprc, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT Point);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        public static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll")]
        public static extern bool KillTimer(IntPtr hWnd, IntPtr nIDEvent);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid PowerSettingGuid, uint Flags);

        [DllImport("user32.dll")]
        public static extern bool UnregisterPowerSettingNotification(IntPtr Handle);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

        [DllImport("gdi32.dll")]
        public static extern int CombineRgn(IntPtr hrgnDst, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int iMode);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        public static extern IntPtr GetStockObject(int fnObject);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("kernel32.dll")]
        public static extern uint GetTickCount();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandleW(string lpModuleName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr OpenMutexW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint esFlags);

        [DllImport("kernel32.dll")]
        public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcessW(
            string lpApplicationName,
            StringBuilder lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFOW lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("powrprof.dll")]
        public static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

        [DllImport("powrprof.dll")]
        public static extern uint PowerReadACValueIndex(IntPtr RootPowerKey, IntPtr SchemeGuid, ref Guid SubGroupOfPowerSettingsGuid, ref Guid PowerSettingGuid, out uint AcValueIndex);

        [DllImport("powrprof.dll")]
        public static extern uint PowerReadDCValueIndex(IntPtr RootPowerKey, IntPtr SchemeGuid, ref Guid SubGroupOfPowerSettingsGuid, ref Guid PowerSettingGuid, out uint DcValueIndex);

        [DllImport("powrprof.dll")]
        public static extern uint CallNtPowerInformation(int InformationLevel, IntPtr lpInputBuffer, uint nInputBufferSize, out uint lpOutputBuffer, uint nOutputBufferSize);

        public sealed class PerMonitorDpiScope : IDisposable
        {
            private readonly IntPtr _old;

            public PerMonitorDpiScope()
            {
                _old = IntPtr.Zero;
                try { _old = SetThreadDpiAwarenessContext(new IntPtr(-4)); }
                catch { }
            }

            public void Dispose()
            {
                if (_old != IntPtr.Zero)
                {
                    try { SetThreadDpiAwarenessContext(_old); }
                    catch { }
                }
            }
        }

        public static uint SafeGetDpiForWindow(IntPtr hwnd)
        {
            try
            {
                uint d = GetDpiForWindow(hwnd);
                return d > 0 ? d : 96u;
            }
            catch
            {
                return 96u;
            }
        }

        public static RECT GetVisibleBounds(IntPtr hwnd)
        {
            RECT r;
            try
            {
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0)
                    return r;
            }
            catch { }
            GetWindowRect(hwnd, out r);
            return r;
        }

        public static double GetIdleSeconds()
        {
            var lii = new LASTINPUTINFO();
            lii.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref lii)) return 0.0;
            uint diff = unchecked(GetTickCount() - lii.dwTime);
            return diff / 1000.0;
        }

        public static string GetProcessExePath(uint pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    uint cap = (uint)sb.Capacity;
                    if (QueryFullProcessImageNameW(h, 0, sb, ref cap) && cap > 0)
                        return sb.ToString();
                }
                catch { }
                finally { CloseHandle(h); }
            }
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    return p.MainModule != null ? (p.MainModule.FileName ?? "") : "";
                }
            }
            catch
            {
                return "";
            }
        }
    }

    // =========================================================================
    // 1. FlashBorder: 橙色半透明无焦点提醒边框（不抢焦点、点得穿、自动销毁）
    // =========================================================================
    public static class FlashBorder
    {
        private static readonly Color BORDER_COLOR = Color.FromArgb(255, 138, 31); // 0x1F8AFF BGR

        private sealed class FlashOverlayForm : Form
        {
            public FlashOverlayForm()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                TopMost = true;
                BackColor = BORDER_COLOR;
                Enabled = false;
                Size = new System.Drawing.Size(10, 10);
            }

            protected override bool ShowWithoutActivation
            {
                get { return true; }
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.Style = unchecked((int)WinOpsNative.WS_POPUP);
                    cp.ExStyle |= (int)(
                        WinOpsNative.WS_EX_LAYERED |
                        WinOpsNative.WS_EX_TRANSPARENT |
                        WinOpsNative.WS_EX_TOPMOST |
                        WinOpsNative.WS_EX_TOOLWINDOW |
                        WinOpsNative.WS_EX_NOACTIVATE);
                    return cp;
                }
            }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                using (var br = new SolidBrush(BORDER_COLOR))
                {
                    e.Graphics.FillRectangle(br, ClientRectangle);
                }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == (int)WinOpsNative.WM_MOUSEACTIVATE)
                {
                    m.Result = new IntPtr(WinOpsNative.MA_NOACTIVATE);
                    return;
                }
                if (m.Msg == (int)WinOpsNative.WM_NCHITTEST)
                {
                    m.Result = new IntPtr(WinOpsNative.HTTRANSPARENT);
                    return;
                }
                base.WndProc(ref m);
            }
        }

        public static void Flash(long hwnd)
        {
            Flash(hwnd, 3, 0.35, 0.18, false);
        }

        public static void Flash(long hwnd, bool wait)
        {
            Flash(hwnd, 3, 0.35, 0.18, wait);
        }

        public static void Flash(long hwnd, int times, double onSec, double offSec, bool wait)
        {
            if (hwnd <= 0 || times <= 0) return;
            var th = new Thread(delegate()
            {
                try
                {
                    RunFlash(hwnd, times, onSec, offSec);
                }
                catch (Exception ex)
                {
                    Logger.Warn("flash", "闪边框时出错：" + ex.Message);
                }
            });
            th.Name = "flash";
            th.IsBackground = true;
            try { th.SetApartmentState(ApartmentState.STA); }
            catch { }
            th.Start();
            if (wait)
            {
                try { th.Join(3000); }
                catch { }
            }
        }

        private static void PumpFor(double seconds)
        {
            if (seconds <= 0) return;
            var sw = Stopwatch.StartNew();
            long targetMs = (long)Math.Round(seconds * 1000.0);
            WinOpsNative.MSG msg;
            while (sw.ElapsedMilliseconds < targetMs)
            {
                while (WinOpsNative.PeekMessageW(out msg, IntPtr.Zero, 0, 0, 1))
                {
                    WinOpsNative.TranslateMessage(ref msg);
                    WinOpsNative.DispatchMessageW(ref msg);
                }
                Thread.Sleep(20);
            }
        }

        private static void RunFlash(long targetHwnd, int times, double onSec, double offSec)
        {
            using (new WinOpsNative.PerMonitorDpiScope())
            {
                IntPtr target = new IntPtr(targetHwnd);
                if (!WinOpsNative.IsWindow(target) || WinOpsNative.IsIconic(target)) return;

                using (var form = new FlashOverlayForm())
                {
                    IntPtr fh = form.Handle;
                    if (fh == IntPtr.Zero) return;
                    WinOpsNative.SetLayeredWindowAttributes(fh, 0, 240, WinOpsNative.LWA_ALPHA);

                    uint dpi = WinOpsNative.SafeGetDpiForWindow(target);
                    int t = Math.Max(5, (int)Math.Round(6.0 * dpi / 96.0));

                    for (int i = 0; i < times; i++)
                    {
                        if (!WinOpsNative.IsWindow(target) || WinOpsNative.IsIconic(target)) break;

                        WinOpsNative.RECT r = WinOpsNative.GetVisibleBounds(target);
                        int w = r.Right - r.Left;
                        int h = r.Bottom - r.Top;
                        if (w <= 0 || h <= 0) break;

                        IntPtr rgn = WinOpsNative.CreateRectRgn(0, 0, w + 2 * t, h + 2 * t);
                        IntPtr hole = WinOpsNative.CreateRectRgn(t, t, w + t, h + t);
                        WinOpsNative.CombineRgn(rgn, rgn, hole, WinOpsNative.RGN_DIFF);
                        WinOpsNative.DeleteObject(hole);
                        // Windows owns rgn once SetWindowRgn succeeds
                        if (WinOpsNative.SetWindowRgn(fh, rgn, true) == 0)
                            WinOpsNative.DeleteObject(rgn);

                        WinOpsNative.SetWindowPos(
                            fh,
                            WinOpsNative.HWND_TOPMOST,
                            r.Left - t,
                            r.Top - t,
                            w + 2 * t,
                            h + 2 * t,
                            WinOpsNative.SWP_NOACTIVATE | WinOpsNative.SWP_SHOWWINDOW);
                        PumpFor(onSec);

                        WinOpsNative.ShowWindow(fh, WinOpsNative.SW_HIDE);
                        if (i + 1 < times) PumpFor(offSec);
                    }
                }
            }
        }
    }

    // =========================================================================
    // 2. QqOpen: 查找 QQ.exe、以「挡住也刷新」参数启动、关标准 QQ 重开
    // =========================================================================
    public sealed class QqOpen
    {
        public const string FLAGS = "--disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion";

        private readonly AppSettings _settings;
        private readonly Func<Dictionary<uint, bool>> _getMains;
        private readonly object _lock = new object();
        private volatile bool _busy = false;

        public QqOpen(AppSettings settings)
            : this(settings, (Func<Dictionary<uint, bool>>)null)
        {
        }

        public QqOpen(AppSettings settings, Func<Dictionary<uint, bool>> getMains)
        {
            _settings = settings;
            _getMains = getMains ?? DefaultGetMains;
        }

        public QqOpen(AppSettings settings, Collector collector)
            : this(settings, collector != null ? (Func<Dictionary<uint, bool>>)collector.GetQqMains : null)
        {
        }

        private static Dictionary<uint, bool> DefaultGetMains()
        {
            var ps = Collector.GetQqProcs();
            var mains = new Dictionary<uint, bool>();
            foreach (var kv in ps)
            {
                if (ps.ContainsKey(kv.Value)) continue;
                string cmd = Collector.ReadProcessCommandLine(kv.Key);
                bool draws = cmd.IndexOf("--disable-backgrounding-occluded-windows", StringComparison.OrdinalIgnoreCase) >= 0
                    || cmd.IndexOf("CalculateNativeWinOcclusion", StringComparison.OrdinalIgnoreCase) >= 0;
                mains[kv.Key] = draws;
            }
            return mains;
        }

        public bool Busy
        {
            get { return _busy; }
        }

        /// <summary>正在运行的 QQ.exe 路径；没开返回 ""；开着但看不到路径返回 "?"。</summary>
        public static string Running()
        {
            var procs = Collector.GetQqProcs();
            string found = "";
            foreach (uint pid in procs.Keys)
            {
                string path = WinOpsNative.GetProcessExePath(pid);
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return path;
                if (string.IsNullOrEmpty(found))
                    found = "?";
            }
            return found;
        }

        /// <summary>从注册表与常见安装路径查找本机 QQ.exe。</summary>
        public static string Installed()
        {
            RegistryKey[] roots = new RegistryKey[] { Registry.LocalMachine, Registry.LocalMachine, Registry.CurrentUser };
            string[] bases = new string[]
            {
                @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\QQ",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\QQ",
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\QQ"
            };
            string[] valNames = new string[] { "InstallLocation", "UninstallString", "DisplayIcon" };

            for (int i = 0; i < roots.Length; i++)
            {
                try
                {
                    using (RegistryKey k = roots[i].OpenSubKey(bases[i], false))
                    {
                        if (k == null) continue;
                        for (int j = 0; j < valNames.Length; j++)
                        {
                            object raw = k.GetValue(valNames[j]);
                            if (raw == null) continue;
                            string v = raw.ToString().Trim('"', ' ');
                            int comma = v.IndexOf(',');
                            if (comma >= 0) v = v.Substring(0, comma).Trim('"', ' ');
                            if (string.IsNullOrEmpty(v)) continue;
                            string dir = Directory.Exists(v) ? v : Path.GetDirectoryName(v);
                            if (string.IsNullOrEmpty(dir)) continue;
                            string exe = Path.Combine(dir, "QQ.exe");
                            if (File.Exists(exe)) return exe;
                        }
                    }
                }
                catch { }
            }

            // 额外查 Tencent\QQNT 注册表键
            string[] qqntKeys = new string[]
            {
                @"SOFTWARE\WOW6432Node\Tencent\QQNT",
                @"SOFTWARE\Tencent\QQNT"
            };
            for (int i = 0; i < qqntKeys.Length; i++)
            {
                RegistryKey[] hives = new RegistryKey[] { Registry.LocalMachine, Registry.CurrentUser };
                for (int h = 0; h < hives.Length; h++)
                {
                    try
                    {
                        using (RegistryKey k = hives[h].OpenSubKey(qqntKeys[i], false))
                        {
                            if (k == null) continue;
                            string[] fields = new string[] { "Install", "InstallLocation", "InstallPath" };
                            for (int f = 0; f < fields.Length; f++)
                            {
                                object raw = k.GetValue(fields[f]);
                                if (raw == null) continue;
                                string v = raw.ToString().Trim('"', ' ');
                                if (string.IsNullOrEmpty(v)) continue;
                                string exe = Directory.Exists(v) ? Path.Combine(v, "QQ.exe") : v;
                                if (File.Exists(exe)) return exe;
                            }
                        }
                    }
                    catch { }
                }
            }

            // 常见安装路径兜底
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] common = new string[]
            {
                Path.Combine(pf, @"Tencent\QQNT\QQ.exe"),
                Path.Combine(pf86, @"Tencent\QQNT\QQ.exe"),
                Path.Combine(localApp, @"Tencent\QQNT\QQ.exe"),
                @"C:\Program Files\Tencent\QQNT\QQ.exe",
                @"D:\Program Files\Tencent\QQNT\QQ.exe",
                @"D:\Tencent\QQNT\QQ.exe",
                @"E:\Tencent\QQNT\QQ.exe",
                Path.Combine(pf86, @"Tencent\QQ\Bin\QQ.exe")
            };
            for (int i = 0; i < common.Length; i++)
            {
                try
                {
                    if (!string.IsNullOrEmpty(common[i]) && File.Exists(common[i]))
                        return common[i];
                }
                catch { }
            }
            return "";
        }

        private static void AskClose(HashSet<uint> pids)
        {
            if (pids == null || pids.Count == 0) return;
            var wins = new List<IntPtr>();
            WinOpsNative.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                uint pid;
                WinOpsNative.GetWindowThreadProcessId(h, out pid);
                if (pids.Contains(pid)) wins.Add(h);
                return true;
            }, IntPtr.Zero);

            UIntPtr dummy;
            uint[] msgs = new uint[] { WinOpsNative.WM_QUERYENDSESSION, WinOpsNative.WM_ENDSESSION };
            IntPtr[] wparams = new IntPtr[] { IntPtr.Zero, new IntPtr(1) };
            for (int m = 0; m < msgs.Length; m++)
            {
                for (int i = 0; i < wins.Count; i++)
                {
                    WinOpsNative.SendMessageTimeoutW(
                        wins[i],
                        msgs[m],
                        wparams[m],
                        new IntPtr(1), // ENDSESSION_CLOSEAPP
                        WinOpsNative.SMTO_ABORTIFHUNG,
                        300,
                        out dummy);
                }
            }
        }

        private sealed class TrackedProc
        {
            public uint Pid;
            public bool IsMain;
            public Process Proc;
            public DateTime? StartTime;

            public bool IsStillRunning()
            {
                try
                {
                    if (Proc == null) return false;
                    Proc.Refresh();
                    if (Proc.HasExited) return false;
                    if (StartTime.HasValue)
                    {
                        try
                        {
                            if (Proc.StartTime != StartTime.Value) return false;
                        }
                        catch { }
                    }
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            public void DisposeSafe()
            {
                try { if (Proc != null) Proc.Dispose(); }
                catch { }
            }
        }

        /// <summary>只关闭指定主进程及其 QQ.exe 子进程，不碰其他已带参数的 QQ。先优雅请退，超时再强杀。</summary>
        public static bool CloseQq(IEnumerable<uint> mainPids, int gentleSec)
        {
            var mainSet = new HashSet<uint>();
            if (mainPids != null)
            {
                foreach (uint pid in mainPids) mainSet.Add(pid);
            }
            if (mainSet.Count == 0) return true;

            var allQq = Collector.GetQqProcs();
            var targetPids = new HashSet<uint>();
            foreach (uint m in mainSet)
            {
                if (allQq.ContainsKey(m)) targetPids.Add(m);
            }
            // BFS 收集属于目标主进程的所有子 QQ.exe 进程
            bool added = true;
            while (added)
            {
                added = false;
                foreach (var kv in allQq)
                {
                    if (!targetPids.Contains(kv.Key) && targetPids.Contains(kv.Value))
                    {
                        targetPids.Add(kv.Key);
                        added = true;
                    }
                }
            }

            var tracked = new List<TrackedProc>();
            foreach (uint pid in targetPids)
            {
                try
                {
                    Process p = Process.GetProcessById((int)pid);
                    if (!string.Equals(p.ProcessName, "QQ", StringComparison.OrdinalIgnoreCase))
                    {
                        p.Dispose();
                        continue;
                    }
                    DateTime? st = null;
                    try { st = p.StartTime; }
                    catch { }
                    tracked.Add(new TrackedProc { Pid = pid, IsMain = mainSet.Contains(pid), Proc = p, StartTime = st });
                }
                catch { }
            }

            try
            {
                if (tracked.Count == 0) return true;

                var alivePids = new HashSet<uint>();
                for (int i = 0; i < tracked.Count; i++)
                {
                    if (tracked[i].IsStillRunning()) alivePids.Add(tracked[i].Pid);
                }

                try
                {
                    AskClose(alivePids);
                }
                catch (Exception ex)
                {
                    Logger.Warn("qqopen", "请 QQ 退出时出错：" + ex.Message);
                }

                var sw = Stopwatch.StartNew();
                long gentleMs = Math.Max(0, gentleSec) * 1000L;
                while (sw.ElapsedMilliseconds < gentleMs)
                {
                    bool anyAlive = false;
                    for (int i = 0; i < tracked.Count; i++)
                    {
                        if (tracked[i].IsStillRunning()) { anyAlive = true; break; }
                    }
                    if (!anyAlive) return true;
                    Thread.Sleep(300);
                }

                var left = new List<TrackedProc>();
                for (int i = 0; i < tracked.Count; i++)
                {
                    if (tracked[i].IsStillRunning()) left.Add(tracked[i]);
                }

                if (left.Count > 0)
                {
                    Logger.Info("qqopen", "QQ 没有自己退出，强制结束");
                    // 先结束主进程，避免它再次拉起子进程
                    left.Sort(delegate(TrackedProc a, TrackedProc b)
                    {
                        if (a.IsMain == b.IsMain) return a.Pid.CompareTo(b.Pid);
                        return a.IsMain ? -1 : 1;
                    });
                    for (int i = 0; i < left.Count; i++)
                    {
                        try { left[i].Proc.Kill(); }
                        catch { }
                    }
                    var waitSw = Stopwatch.StartNew();
                    while (waitSw.ElapsedMilliseconds < 8000)
                    {
                        bool anyLeft = false;
                        for (int i = 0; i < left.Count; i++)
                        {
                            if (left[i].IsStillRunning()) { anyLeft = true; break; }
                        }
                        if (!anyLeft) break;
                        Thread.Sleep(200);
                    }
                }

                for (int i = 0; i < tracked.Count; i++)
                {
                    if (tracked[i].IsStillRunning()) return false;
                }
                return true;
            }
            finally
            {
                for (int i = 0; i < tracked.Count; i++) tracked[i].DisposeSafe();
            }
        }

        public void Remember(string exe)
        {
            if (_settings == null) return;
            if (!string.IsNullOrEmpty(exe) && exe != "?" && exe != _settings.GetStr("qq_exe", ""))
            {
                _settings.Set("qq_exe", exe);
                _settings.Save();
            }
        }

        public string FindExe()
        {
            if (_settings != null)
            {
                string saved = _settings.GetStr("qq_exe", "");
                if (!string.IsNullOrEmpty(saved) && File.Exists(saved)) return saved;
            }
            string run = Running();
            if (!string.IsNullOrEmpty(run) && run != "?" && File.Exists(run))
            {
                Remember(run);
                return run;
            }
            return Installed();
        }

        public Dictionary<string, object> Open(bool replace)
        {
            List<uint> std;
            string exe;
            lock (_lock)
            {
                if (_busy)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "state", "busy" },
                        { "message", "正在重开 QQ，等一下" }
                    };
                }

                string now = Running();
                var mains = _getMains != null ? _getMains() : new Dictionary<uint, bool>();
                std = new List<uint>();
                foreach (var kv in mains)
                {
                    if (!kv.Value) std.Add(kv.Key);
                }
                Remember(now);

                if (mains.Count > 0 && std.Count == 0)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "state", "already" },
                        { "message", "现在开着的就是「挡住也刷新」的 QQ" }
                    };
                }

                exe = FindExe();
                if (string.IsNullOrEmpty(exe))
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "找不到 QQ 装在哪。先照平时的方式打开一次 QQ，我就记住了" }
                    };
                }

                if (string.IsNullOrEmpty(now))
                {
                    try
                    {
                        StartQq(exe);
                        return new Dictionary<string, object>
                        {
                            { "ok", true },
                            { "state", "opened" },
                            { "message", "正在打开 QQ，登录以后把群窗口点开就行" }
                        };
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("qqopen", "启动 QQ 失败：" + ex.Message);
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "message", "打开 QQ 失败：" + ex.Message }
                        };
                    }
                }

                if (!replace)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "QQ 正开着，要先关掉才能换" }
                    };
                }

                _busy = true;
            }

            List<uint> stdCopy = new List<uint>(std);
            string exeCopy = exe;
            var th = new Thread(delegate() { ReopenWorker(stdCopy, exeCopy); });
            th.Name = "qqopen";
            th.IsBackground = true;
            th.Start();

            string msg = stdCopy.Count > 1
                ? string.Format("正在关掉 {0} 个 QQ 并重新打开", stdCopy.Count)
                : "正在关掉 QQ 并重新打开";
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "state", "busy" },
                { "message", msg }
            };
        }

        private static void StartQq(string exe)
        {
            var psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = FLAGS;
            psi.WorkingDirectory = Path.GetDirectoryName(exe) ?? "";
            psi.UseShellExecute = true;
            Process.Start(psi);
            Logger.Info("qqopen", "用「挡住也刷新」的方式打开了 QQ");
        }

        private void ReopenWorker(List<uint> std, string fallbackExe)
        {
            try
            {
                Logger.Info("qqopen", string.Format("按你的要求关掉 {0} 个标准 QQ，换成「挡住也刷新」的", std.Count));
                var exes = new List<string>(std.Count);
                for (int i = 0; i < std.Count; i++)
                {
                    string pExe = WinOpsNative.GetProcessExePath(std[i]);
                    exes.Add((!string.IsNullOrEmpty(pExe) && File.Exists(pExe)) ? pExe : fallbackExe);
                }
                if (CloseQq(std, 6))
                {
                    for (int i = 0; i < exes.Count; i++)
                    {
                        Thread.Sleep(i == 0 ? 1500 : 4000);
                        StartQq(exes[i]);
                    }
                }
                else
                {
                    Logger.Warn("qqopen", "关不掉 QQ，没有重开");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("qqopen", "重开 QQ 失败：" + ex.Message);
            }
            finally
            {
                _busy = false;
            }
        }
    }

    // =========================================================================
    // 3. HideWin: 移出屏幕隐藏 + 崩溃自动恢复 + 看门守护进程
    // =========================================================================
    public sealed class HideWin
    {
        private const uint SWP_MOVE = WinOpsNative.SWP_NOZORDER | WinOpsNative.SWP_NOACTIVATE;
        private const int FAR = 3000;
        public const string STATE_FILE_NAME = "away.json";

        private sealed class HiddenEntry
        {
            public int[] Rect; // [x, y, w, h]
            public bool Maximized;
            public string Title;
        }

        private readonly string _dataDir;
        private readonly string _statePath;
        private readonly object _lock = new object();
        private readonly Dictionary<long, HiddenEntry> _items = new Dictionary<long, HiddenEntry>();
        private long _fg = 0;
        private int _tickCount = 0;
        public Action<long> OnBack;
        public volatile bool StopFlag = false;

        public HideWin(string dataDir)
            : this(dataDir, Path.Combine(AppPaths.CacheDir(Path.GetFullPath(dataDir)), STATE_FILE_NAME))
        {
        }

        public HideWin(string dataDir, string statePath)
        {
            _dataDir = Path.GetFullPath(dataDir);
            _statePath = Path.GetFullPath(statePath);
            LoadExistingAndRecover();
        }

        public string StatePath
        {
            get { return _statePath; }
        }

        public int HiddenCount
        {
            get
            {
                lock (_lock) { return _items.Count; }
            }
        }

        public bool IsHidden(long hwnd)
        {
            lock (_lock) { return _items.ContainsKey(hwnd); }
        }

        private static void RetryIo(Action action)
        {
            for (int i = 0; i < 15; i++)
            {
                try
                {
                    action();
                    return;
                }
                catch (IOException)
                {
                    if (i == 14) throw;
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    if (i == 14) throw;
                    Thread.Sleep(100);
                }
            }
        }

        private static T RetryIo<T>(Func<T> func)
        {
            for (int i = 0; i < 15; i++)
            {
                try
                {
                    return func();
                }
                catch (IOException)
                {
                    if (i == 14) throw;
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    if (i == 14) throw;
                    Thread.Sleep(100);
                }
            }
            return default(T);
        }

        private void LoadExistingAndRecover()
        {
            if (File.Exists(_statePath))
            {
                try
                {
                    string raw = RetryIo<string>(delegate() { return File.ReadAllText(_statePath, Encoding.UTF8); });
                    var dict = JsonUtil.ParseDict(raw);
                    if (dict != null)
                    {
                        foreach (var kv in dict)
                        {
                            long h;
                            if (!long.TryParse(kv.Key, out h)) continue;
                            var entryDict = kv.Value as Dictionary<string, object>;
                            if (entryDict == null) continue;
                            var rectList = JsonUtil.AsList(entryDict.ContainsKey("rect") ? entryDict["rect"] : null);
                            if (rectList == null || rectList.Count < 4) continue;
                            int[] rect = new int[4];
                            for (int i = 0; i < 4; i++) rect[i] = Convert.ToInt32(rectList[i]);
                            _items[h] = new HiddenEntry
                            {
                                Rect = rect,
                                Maximized = JsonUtil.GetBool(entryDict, "max", false),
                                Title = JsonUtil.GetStr(entryDict, "title", "")
                            };
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("hidewin", "读不了藏起来的窗口的记录：" + ex.Message);
                }
            }

            Tidy();
            if (_items.Count > 0)
            {
                Logger.Info("hidewin", string.Format("上次有 {0} 个窗口还藏着，放回来", _items.Count));
                try
                {
                    RestoreAll();
                }
                catch (Exception ex)
                {
                    Logger.Warn("hidewin", "放回上次藏着的窗口时出错：" + ex.Message);
                }
            }
        }

        private void SaveLocked()
        {
            try
            {
                if (_items.Count > 0)
                {
                    string dir = Path.GetDirectoryName(_statePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    var payload = new Dictionary<string, object>();
                    foreach (var kv in _items)
                    {
                        payload[kv.Key.ToString()] = new Dictionary<string, object>
                        {
                            { "rect", kv.Value.Rect },
                            { "max", kv.Value.Maximized },
                            { "title", kv.Value.Title ?? "" }
                        };
                    }
                    string tmp = _statePath + ".tmp";
                    string json = JsonUtil.Serialize(payload);
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    RetryIo(delegate()
                    {
                        if (File.Exists(_statePath))
                            File.Replace(tmp, _statePath, null);
                        else
                            File.Move(tmp, _statePath);
                    });
                }
                else
                {
                    if (File.Exists(_statePath))
                    {
                        try
                        {
                            RetryIo(delegate()
                            {
                                if (File.Exists(_statePath)) File.Delete(_statePath);
                            });
                        }
                        catch (FileNotFoundException) { }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("hidewin", "保存藏起来的窗口的位置失败：" + ex.Message);
                throw;
            }
        }

        private static int[] GetRect(long hwnd)
        {
            WinOpsNative.RECT r;
            WinOpsNative.GetWindowRect(new IntPtr(hwnd), out r);
            return new int[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top };
        }

        private static void MoveWindow(long hwnd, int[] r)
        {
            WinOpsNative.SetWindowPos(new IntPtr(hwnd), IntPtr.Zero, r[0], r[1], r[2], r[3], SWP_MOVE);
        }

        public static bool OnScreen(long hwnd)
        {
            using (new WinOpsNative.PerMonitorDpiScope())
            {
                return WinOpsNative.MonitorFromWindow(new IntPtr(hwnd), WinOpsNative.MONITOR_DEFAULTTONULL) != IntPtr.Zero;
            }
        }

        private static void PlaceWindow(long hwnd, int[] r)
        {
            int[] target = new int[] { r[0], r[1], r[2], r[3] };
            var box = new WinOpsNative.RECT
            {
                Left = target[0],
                Top = target[1],
                Right = target[0] + target[2],
                Bottom = target[1] + target[3]
            };
            if (WinOpsNative.MonitorFromRect(ref box, WinOpsNative.MONITOR_DEFAULTTONULL) == IntPtr.Zero)
            {
                int sw = Math.Max(400, WinOpsNative.GetSystemMetrics(WinOpsNative.SM_CXSCREEN) - 160);
                int sh = Math.Max(300, WinOpsNative.GetSystemMetrics(WinOpsNative.SM_CYSCREEN) - 160);
                target = new int[] { 80, 80, Math.Min(target[2], sw), Math.Min(target[3], sh) };
            }

            for (int i = 0; i < 3; i++)
            {
                MoveWindow(hwnd, target);
                int[] cur = GetRect(hwnd);
                if (cur[0] == target[0] && cur[1] == target[1] && cur[2] == target[2] && cur[3] == target[3])
                    break;
                Thread.Sleep(150);
            }
        }

        public void Tidy()
        {
            lock (_lock)
            {
                var gone = new List<long>();
                foreach (long h in _items.Keys)
                {
                    IntPtr ptr = new IntPtr(h);
                    if (!WinOpsNative.IsWindow(ptr) || (!WinOpsNative.IsIconic(ptr) && OnScreen(h)))
                        gone.Add(h);
                }
                if (gone.Count > 0)
                {
                    for (int i = 0; i < gone.Count; i++) _items.Remove(gone[i]);
                    try { SaveLocked(); }
                    catch { }
                }
            }
        }

        public Dictionary<string, object> Status(bool canHide, bool qqBusy)
        {
            lock (_lock)
            {
                var list = new List<long>(_items.Keys);
                return new Dictionary<string, object>
                {
                    { "items", list },
                    { "can", canHide },
                    { "qq_busy", qqBusy }
                };
            }
        }

        /// <summary>
        /// 把开启了「挡住也刷新」的 QQ 群窗口移到屏幕外。
        /// hwnd 有值时只藏该窗（藏前橙色边框闪 2 下）；hwnd 为 null 时默认不藏主窗口（除非只有主窗口）。
        /// </summary>
        public Dictionary<string, object> Hide(long? hwnd, List<QqWindowInfo> wins, HashSet<long> mainHwnds)
        {
            if (wins == null || wins.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "message", "没有能藏的 QQ 聊天窗口" }
                };
            }

            var targets = new List<QqWindowInfo>();
            if (hwnd.HasValue)
            {
                for (int i = 0; i < wins.Count; i++)
                {
                    if (wins[i].Hwnd == hwnd.Value) { targets.Add(wins[i]); break; }
                }
                if (targets.Count == 0)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "message", "没有能藏的 QQ 聊天窗口" }
                    };
                }
            }
            else
            {
                for (int i = 0; i < wins.Count; i++)
                {
                    bool isMain = mainHwnds != null ? mainHwnds.Contains(wins[i].Hwnd) : (wins[i].Title == "QQ");
                    if (!isMain) targets.Add(wins[i]);
                }
                if (targets.Count == 0)
                {
                    // 一个单独的群窗口都没开、只有主窗口时，藏主窗口
                    targets.AddRange(wins);
                }
            }

            if (hwnd.HasValue && targets.Count == 1 && !IsHidden(hwnd.Value))
            {
                FlashBorder.Flash(hwnd.Value, 2, 0.28, 0.12, true);
            }

            int n = HideList(targets);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "n", n }
            };
        }

        public int HideList(IList<QqWindowInfo> targets)
        {
            if (targets == null || targets.Count == 0) return 0;
            lock (_lock)
            {
                using (new WinOpsNative.PerMonitorDpiScope())
                {
                    var todo = new List<long>();
                    for (int i = 0; i < targets.Count; i++)
                    {
                        long h = targets[i].Hwnd;
                        IntPtr ptr = new IntPtr(h);
                        if (_items.ContainsKey(h) || !WinOpsNative.IsWindow(ptr)) continue;
                        bool big = WinOpsNative.IsZoomed(ptr);
                        if (WinOpsNative.IsIconic(ptr) || big)
                            WinOpsNative.ShowWindow(ptr, WinOpsNative.SW_SHOWNOACTIVATE);
                        int[] r = GetRect(h);
                        if (OnScreen(h))
                        {
                            todo.Add(h);
                            _items[h] = new HiddenEntry
                            {
                                Rect = r,
                                Maximized = big,
                                Title = targets[i].Title ?? ""
                            };
                        }
                    }

                    if (todo.Count == 0) return 0;

                    SaveLocked();
                    EnsureGuard();

                    long fgNow = WinOpsNative.GetForegroundWindow().ToInt64();
                    if (todo.Contains(fgNow))
                    {
                        IntPtr shell = WinOpsNative.GetShellWindow();
                        if (shell != IntPtr.Zero) WinOpsNative.SetForegroundWindow(shell);
                    }
                    _fg = WinOpsNative.GetForegroundWindow().ToInt64();

                    int off = WinOpsNative.GetSystemMetrics(WinOpsNative.SM_CXVIRTUALSCREEN) + FAR;
                    for (int i = 0; i < todo.Count; i++)
                    {
                        long h = todo[i];
                        int[] r = _items[h].Rect;
                        MoveWindow(h, new int[] { r[0] + off, r[1], r[2], r[3] });
                    }
                    Logger.Info("hidewin", string.Format("把 {0} 个 QQ 窗口藏到了屏幕外面", todo.Count));
                    return todo.Count;
                }
            }
        }

        public int Restore(long? hwnd)
        {
            if (!hwnd.HasValue) return RestoreAll();
            int n = 0;
            lock (_lock)
            {
                using (new WinOpsNative.PerMonitorDpiScope())
                {
                    HiddenEntry entry;
                    if (_items.TryGetValue(hwnd.Value, out entry))
                    {
                        IntPtr ptr = new IntPtr(hwnd.Value);
                        if (WinOpsNative.IsWindow(ptr))
                        {
                            if (WinOpsNative.IsIconic(ptr))
                                WinOpsNative.ShowWindow(ptr, WinOpsNative.SW_SHOWNOACTIVATE);
                            PlaceWindow(hwnd.Value, entry.Rect);
                            if (entry.Maximized) WinOpsNative.ShowWindow(ptr, WinOpsNative.SW_MAXIMIZE);
                            n = 1;
                        }
                        _items.Remove(hwnd.Value);
                        try { SaveLocked(); }
                        catch { }
                    }
                }
            }
            if (n > 0) Logger.Info("hidewin", "放回来 1 个 QQ 窗口");
            return n;
        }

        public int RestoreAll()
        {
            int n = 0;
            lock (_lock)
            {
                if (_items.Count == 0) return 0;
                using (new WinOpsNative.PerMonitorDpiScope())
                {
                    var keys = new List<long>(_items.Keys);
                    for (int i = 0; i < keys.Count; i++)
                    {
                        long h = keys[i];
                        HiddenEntry entry = _items[h];
                        IntPtr ptr = new IntPtr(h);
                        if (WinOpsNative.IsWindow(ptr))
                        {
                            if (WinOpsNative.IsIconic(ptr))
                                WinOpsNative.ShowWindow(ptr, WinOpsNative.SW_SHOWNOACTIVATE);
                            PlaceWindow(h, entry.Rect);
                            if (entry.Maximized) WinOpsNative.ShowWindow(ptr, WinOpsNative.SW_MAXIMIZE);
                            n++;
                        }
                        _items.Remove(h);
                    }
                    try { SaveLocked(); }
                    catch { }
                }
            }
            if (n > 0) Logger.Info("hidewin", string.Format("放回来 {0} 个 QQ 窗口", n));
            return n;
        }

        /// <summary>不是我们藏的、但整个在屏幕外的窗口，挪回主屏幕。</summary>
        public void Rescue(long hwnd)
        {
            using (new WinOpsNative.PerMonitorDpiScope())
            {
                IntPtr ptr = new IntPtr(hwnd);
                if (WinOpsNative.IsWindow(ptr) && !WinOpsNative.IsIconic(ptr) && !OnScreen(hwnd))
                {
                    int[] r = GetRect(hwnd);
                    PlaceWindow(hwnd, new int[] { 80, 80, r[2], r[3] });
                }
            }
        }

        /// <summary>定期检测用户在任务栏/Alt+Tab/主面板切回的隐藏窗口，自动放回原位并保活看门进程。</summary>
        public void Tick()
        {
            if (HiddenCount == 0) return;
            try
            {
                long fg = WinOpsNative.GetForegroundWindow().ToInt64();
                bool broughtBack = false;
                lock (_lock)
                {
                    if (fg != _fg)
                    {
                        _fg = 0;
                        if (_items.ContainsKey(fg))
                            broughtBack = true;
                    }
                }
                if (broughtBack)
                {
                    if (Restore(fg) > 0 && OnBack != null)
                    {
                        try { OnBack(fg); }
                        catch { }
                    }
                }
                _tickCount++;
                if (_tickCount % 10 == 0)
                {
                    Tidy();
                    if (HiddenCount > 0) EnsureGuard();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("hidewin", "检查藏起来的窗口时出错：" + ex.Message);
            }
        }

        public void RunWatchLoop()
        {
            while (!StopFlag)
            {
                Thread.Sleep(300);
                if (StopFlag) break;
                Tick();
            }
        }

        // ---- 看门守护子进程 ----
        private static string GuardMutexName(string statePath)
        {
            string norm = Path.GetFullPath(statePath).ToLowerInvariant();
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(norm));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
                return "KouKouMiHideGuard-" + sb.ToString();
            }
        }

        public bool IsGuarded()
        {
            IntPtr h = WinOpsNative.OpenMutexW(WinOpsNative.SYNCHRONIZE, false, GuardMutexName(_statePath));
            if (h != IntPtr.Zero)
            {
                WinOpsNative.CloseHandle(h);
                return true;
            }
            return false;
        }

        public void EnsureGuard()
        {
            if (IsGuarded()) return;
            try
            {
                string selfExe = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
                int pid = Process.GetCurrentProcess().Id;
                string args = string.Format("--hidewin-guard {0} \"{1}\"", pid, _statePath);
                string cmdLine = "\"" + selfExe + "\" " + args;
                string cwd = Path.GetDirectoryName(selfExe) ?? "";

                var si = new WinOpsNative.STARTUPINFOW();
                si.cb = Marshal.SizeOf(typeof(WinOpsNative.STARTUPINFOW));
                WinOpsNative.PROCESS_INFORMATION pi;
                bool ok = WinOpsNative.CreateProcessW(
                    selfExe,
                    new StringBuilder(cmdLine),
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    WinOpsNative.CREATE_NO_WINDOW | WinOpsNative.CREATE_NEW_PROCESS_GROUP,
                    IntPtr.Zero,
                    cwd,
                    ref si,
                    out pi);
                if (ok)
                {
                    if (pi.hThread != IntPtr.Zero) WinOpsNative.CloseHandle(pi.hThread);
                    if (pi.hProcess != IntPtr.Zero) WinOpsNative.CloseHandle(pi.hProcess);
                }
                else
                {
                    var psi = new ProcessStartInfo(selfExe, args);
                    psi.WorkingDirectory = cwd;
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    Process.Start(psi);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("hidewin", "看门进程没能打开：" + ex.Message);
            }
        }

        /// <summary>
        /// 看门守护子进程入口：自身 exe --hidewin-guard &lt;parentPid&gt; &lt;statePath&gt;。
        /// 盯着主进程；若主进程意外消失且 away.json 仍存在，立刻把所有隐藏窗口放回原位并退出。
        /// </summary>
        public static void RunGuardCli(int parentPid, string statePath)
        {
            if (string.IsNullOrEmpty(statePath)) return;
            string fullPath = Path.GetFullPath(statePath);
            if (Directory.Exists(fullPath))
                fullPath = Path.Combine(AppPaths.CacheDir(fullPath), STATE_FILE_NAME);

            IntPtr hMutex = WinOpsNative.CreateMutexW(IntPtr.Zero, false, GuardMutexName(fullPath));
            if (hMutex == IntPtr.Zero || Marshal.GetLastWin32Error() == WinOpsNative.ERROR_ALREADY_EXISTS)
            {
                if (hMutex != IntPtr.Zero) WinOpsNative.CloseHandle(hMutex);
                return;
            }

            IntPtr hProc = parentPid > 0
                ? WinOpsNative.OpenProcess(WinOpsNative.SYNCHRONIZE, false, (uint)parentPid)
                : IntPtr.Zero;
            try
            {
                int gone = 0;
                while (true)
                {
                    bool dead = (hProc == IntPtr.Zero) || (WinOpsNative.WaitForSingleObject(hProc, 1500) != WinOpsNative.WAIT_TIMEOUT);
                    gone = File.Exists(fullPath) ? 0 : (gone + 1);
                    if (dead) break;
                    if (gone >= 3) return;
                }

                if (File.Exists(fullPath))
                {
                    string cacheDir = Path.GetDirectoryName(fullPath) ?? "";
                    string dataDir = string.Equals(Path.GetFileName(cacheDir), AppPaths.CACHE_DIR, StringComparison.OrdinalIgnoreCase)
                        ? (Path.GetDirectoryName(cacheDir) ?? cacheDir)
                        : cacheDir;
                    try
                    {
                        if (!string.IsNullOrEmpty(dataDir))
                            Logger.Init(AppPaths.LogFile(dataDir));
                    }
                    catch { }
                    Logger.Info("hidewin", "收集器没有正常退出，看门进程把藏着的 QQ 窗口放回来");
                    // 构造函数会自动加载 away.json 并调用 RestoreAll()
                    new HideWin(string.IsNullOrEmpty(dataDir) ? AppPaths.AppRoot() : dataDir, fullPath);
                }
            }
            finally
            {
                if (hProc != IntPtr.Zero) WinOpsNative.CloseHandle(hProc);
                WinOpsNative.CloseHandle(hMutex);
            }
        }
    }

    // =========================================================================
    // 4. BottomScroll: QQ 聊天假死自动下拉复活（防误伤看图窗口）
    // =========================================================================
    public sealed class BottomScroll
    {
        public const double QUIET_SEC = 300.0;      // 无人操作电脑：5 分钟无新消息推一次
        public const double ACTIVE_SEC = 600.0;     // 正在操作电脑或上翻过历史：10 分钟推一次
        public const double IDLE_LIMIT_SEC = 60.0;  // 1 分钟无键鼠操作视为无人操作
        private const double PUSH_PX = 120.0;
        private const double MIN_PUSH_PCT = 0.05;
        private const int PUSH_WAIT_MS = 80;
        private const int MAX_PUSH_PER_SCAN = 2;
        private const int WHEEL_DELTA = 120;
        private const int OVERSHOOT_NOTCHES = 3;
        private static readonly int[] MODIFIER_VKS = new int[] { 0x11, 0x12, 0x10 }; // Ctrl / Alt / Shift

        public static bool UserActive(double idleLimitSec)
        {
            return WinOpsNative.GetIdleSeconds() <= idleLimitSec;
        }

        public static bool UserActive()
        {
            return UserActive(IDLE_LIMIT_SEC);
        }

        public static bool InUse(long hwnd)
        {
            if (!UserActive(IDLE_LIMIT_SEC)) return false;
            if (WinOpsNative.GetForegroundWindow().ToInt64() == hwnd) return true;
            WinOpsNative.POINT pt;
            if (!WinOpsNative.GetCursorPos(out pt)) return false;
            IntPtr hit = WinOpsNative.WindowFromPoint(pt);
            if (hit == IntPtr.Zero) return false;
            return WinOpsNative.GetAncestor(hit, WinOpsNative.GA_ROOT).ToInt64() == hwnd;
        }

        private static bool IsModifierDown()
        {
            for (int i = 0; i < MODIFIER_VKS.Length; i++)
            {
                if ((WinOpsNative.GetAsyncKeyState(MODIFIER_VKS[i]) & 0x8000) != 0)
                    return true;
            }
            return false;
        }

        private static long RootAt(int x, int y)
        {
            var pt = new WinOpsNative.POINT { X = x, Y = y };
            IntPtr hit = WinOpsNative.WindowFromPoint(pt);
            if (hit == IntPtr.Zero) return 0;
            return WinOpsNative.GetAncestor(hit, WinOpsNative.GA_ROOT).ToInt64();
        }

        /// <summary>
        /// 在聊天列表矩形内寻找真正裸露、未被任何遮挡窗口（如看图软件）盖住的屏幕坐标。
        /// 防止 Chromium 将 WM_MOUSEWHEEL 转发给盖在上面的看图器导致图片误缩放。
        /// </summary>
        public static bool TryFindSafeWheelPoint(long hwnd, Rect rect, out int outX, out int outY)
        {
            outX = 0;
            outY = 0;
            if (hwnd <= 0 || rect.IsEmpty) return false;
            int w = (int)(rect.Right - rect.Left);
            int h = (int)(rect.Bottom - rect.Top);
            if (w <= 8 || h <= 8) return false;

            int left = (int)rect.Left;
            int top = (int)rect.Top;
            int[,] pts = new int[,]
            {
                { left + w / 2, top + h / 2 },
                { left + w / 2, top + h * 3 / 4 },
                { left + w / 2, top + h / 4 },
                { left + w / 4, top + h / 2 },
                { left + w * 3 / 4, top + h / 2 }
            };

            for (int i = 0; i < pts.GetLength(0); i++)
            {
                int px = pts[i, 0];
                int py = pts[i, 1];
                if (px >= -32768 && px <= 32767 && py >= -32768 && py <= 32767 && RootAt(px, py) == hwnd)
                {
                    outX = px;
                    outY = py;
                    return true;
                }
            }
            return false;
        }

        private static bool WheelDown(long hwnd, Rect rect, int notches)
        {
            if (IsModifierDown()) return false;
            int cx, cy;
            if (!TryFindSafeWheelPoint(hwnd, rect, out cx, out cy)) return false;

            IntPtr h = new IntPtr(hwnd);
            IntPtr target = WinOpsNative.FindWindowExW(h, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
            if (target == IntPtr.Zero) target = h;

            int delta = unchecked((short)(-WHEEL_DELTA * notches));
            uint wp = unchecked((uint)((delta & 0xFFFF) << 16));
            uint lp = unchecked((uint)(((cy & 0xFFFF) << 16) | (cx & 0xFFFF)));
            IntPtr wParam = new IntPtr((long)wp);
            IntPtr lParam = new IntPtr((long)lp);
            return WinOpsNative.PostMessageW(target, WinOpsNative.WM_MOUSEWHEEL, wParam, lParam);
        }

        public sealed class ScrollPane
        {
            private readonly ScrollPattern _pat;
            private readonly AutomationElement _box;
            private readonly AutomationElement _last;
            private readonly long _hwnd;

            public ScrollPane(AutomationElement scrollElement, AutomationElement boxElement, AutomationElement lastElement, long hwnd)
            {
                _box = boxElement;
                _last = lastElement;
                _hwnd = hwnd;
                if (scrollElement != null)
                {
                    try
                    {
                        object p;
                        if (scrollElement.TryGetCurrentPattern(ScrollPattern.Pattern, out p))
                            _pat = p as ScrollPattern;
                    }
                    catch { }
                }
            }

            public static ScrollPane FromMessageList(AutomationElement listCtrl, AutomationElement lastItem, long hwnd)
            {
                if (listCtrl == null || lastItem == null) return null;
                try
                {
                    AutomationElement firstChild = TreeWalker.RawViewWalker.GetFirstChild(listCtrl);
                    if (firstChild == null) return null;
                    return new ScrollPane(firstChild, listCtrl, lastItem, hwnd);
                }
                catch
                {
                    return null;
                }
            }

            public bool Ok
            {
                get
                {
                    try { return _pat != null && _pat.Current.VerticallyScrollable; }
                    catch { return false; }
                }
            }

            public bool Where(out double pct, out double gap)
            {
                pct = 100.0;
                gap = 0.0;
                try
                {
                    pct = _pat.Current.VerticalScrollPercent;
                    Rect lr = _last.Current.BoundingRectangle;
                    Rect br = _box.Current.BoundingRectangle;
                    gap = lr.Bottom - br.Bottom;
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            private void Overshoot()
            {
                try { _pat.Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement); }
                catch { }

                if (_hwnd <= 0 || _box == null) return;
                Rect rect;
                try { rect = _box.Current.BoundingRectangle; }
                catch { return; }

                if (WheelDown(_hwnd, rect, OVERSHOOT_NOTCHES))
                {
                    Thread.Sleep(PUSH_WAIT_MS);
                    WheelDown(_hwnd, rect, OVERSHOOT_NOTCHES);
                }
                else
                {
                    // 窗口被其他窗口（如看图软件）遮挡或藏在屏外：绝不发 WM_MOUSEWHEEL，纯 UIA 补推一次
                    Thread.Sleep(PUSH_WAIT_MS);
                    try { _pat.Scroll(ScrollAmount.NoAmount, ScrollAmount.LargeIncrement); }
                    catch { }
                }
            }

            public void Push(bool off)
            {
                if (_pat == null) return;
                if (!off)
                {
                    // 已在假底部：先往上拉离开吸底阈值，再拉回 100% 并过冲触发渲染
                    double h = 1.0;
                    double viewSize = 10.0;
                    try
                    {
                        Rect br = _box.Current.BoundingRectangle;
                        if (!br.IsEmpty && br.Height > 1.0) h = br.Height;
                        viewSize = _pat.Current.VerticalViewSize;
                    }
                    catch { }

                    double step = Math.Max(MIN_PUSH_PCT, viewSize * PUSH_PX / h);
                    double upPct = Math.Max(0.0, 100.0 - step);
                    try
                    {
                        _pat.SetScrollPercent(ScrollPattern.NoScroll, upPct);
                        Thread.Sleep(PUSH_WAIT_MS);
                        _pat.SetScrollPercent(ScrollPattern.NoScroll, 100.0);
                        Thread.Sleep(PUSH_WAIT_MS);
                    }
                    catch { }
                    Overshoot();
                    return;
                }

                // 离开最底部：拉到 100%（虚拟列表动态拉长时最多补拉 2 次），再过冲
                try { _pat.SetScrollPercent(ScrollPattern.NoScroll, 100.0); }
                catch { }
                for (int i = 0; i < 2; i++)
                {
                    Thread.Sleep(PUSH_WAIT_MS);
                    double pct, gap;
                    if (!Where(out pct, out gap)) break;
                    if (pct >= 99.99 && gap <= 8.0) break;
                    try { _pat.SetScrollPercent(ScrollPattern.NoScroll, 100.0); }
                    catch { break; }
                }
                Overshoot();
            }
        }

        private sealed class WindowState
        {
            public string Name;
            public string LastId;
            public HashSet<string> Seen;
            public double NewAt;
            public double OffAt;
            public bool Mine;
            public double PushAt;
            public string Was;
        }

        private readonly AppSettings _settings;
        private readonly Func<long, bool> _inUse;
        private readonly Func<double> _clock;
        private readonly Func<double, bool> _userActive;
        private readonly Dictionary<long, WindowState> _st = new Dictionary<long, WindowState>();
        private int? _scanBudget = null;
        public int SavedCount = 0;

        public BottomScroll(AppSettings settings)
            : this(settings, InUse, JsonUtil.UnixNowDouble, UserActive)
        {
        }

        public BottomScroll(AppSettings settings, Func<long, bool> inUse, Func<double> clock, Func<double, bool> userActive)
        {
            _settings = settings;
            _inUse = inUse ?? InUse;
            _clock = clock ?? JsonUtil.UnixNowDouble;
            _userActive = userActive ?? UserActive;
        }

        public void BeginScan()
        {
            _scanBudget = MAX_PUSH_PER_SCAN;
        }

        public void Forget(HashSet<long> aliveHwnds)
        {
            var dead = new List<long>();
            foreach (long h in _st.Keys)
            {
                if (aliveHwnds == null || !aliveHwnds.Contains(h)) dead.Add(h);
            }
            for (int i = 0; i < dead.Count; i++) _st.Remove(dead[i]);
        }

        public void Look(long hwnd, string chatName, IList<string> ids, Func<string, long?> sentTs, AutomationElement listCtrl, AutomationElement lastItem)
        {
            Look(hwnd, chatName, ids, sentTs, delegate() { return ScrollPane.FromMessageList(listCtrl, lastItem, hwnd); });
        }

        public void Look(long hwnd, string chatName, IList<string> ids, Func<string, long?> sentTs, Func<ScrollPane> paneFactory)
        {
            if (ids == null || ids.Count == 0) return;
            double now = _clock();
            string lastId = ids[ids.Count - 1];

            WindowState s;
            if (!_st.TryGetValue(hwnd, out s) || s.Name != chatName)
            {
                s = new WindowState
                {
                    Name = chatName,
                    LastId = lastId,
                    Seen = new HashSet<string>(ids, StringComparer.Ordinal),
                    NewAt = now,
                    OffAt = 0.0,
                    Mine = false,
                    PushAt = 0.0,
                    Was = ""
                };
                _st[hwnd] = s;
            }

            if (lastId != s.LastId)
            {
                if (s.PushAt > 0.0 && now - s.PushAt < 10.0 && sentTs != null)
                {
                    int lateCount = 0;
                    double minSent = double.MaxValue;
                    for (int i = 0; i < ids.Count; i++)
                    {
                        string id = ids[i];
                        if (s.Seen.Contains(id)) continue;
                        long? ts = sentTs(id);
                        if (ts.HasValue && ts.Value > 0 && ts.Value < s.PushAt - 5.0)
                        {
                            lateCount++;
                            if (ts.Value < minSent) minSent = ts.Value;
                        }
                    }
                    if (lateCount > 0)
                    {
                        SavedCount += lateCount;
                        Logger.Info("bottom", string.Format("「{0}」定住了，推了一下补出 {1} 条，最早的晚了 {2} 秒（推之前：{3}）",
                            chatName, lateCount, (int)Math.Round(s.PushAt - minSent), s.Was));
                    }
                }
                s.LastId = lastId;
                s.NewAt = now;
            }

            var nextSeen = new HashSet<string>(ids, StringComparer.Ordinal);
            foreach (string oldId in s.Seen)
            {
                if (nextSeen.Contains(oldId)) continue;
                long? ts = sentTs != null ? sentTs(oldId) : null;
                if (ts.HasValue && now - ts.Value < 600.0) nextSeen.Add(oldId);
            }
            s.Seen = nextSeen;

            if (_settings != null && !_settings.GetBool("keep_bottom", true)) return;

            bool usingNow = _inUse(hwnd);
            ScrollPane p = paneFactory != null ? paneFactory() : null;
            if (p == null || !p.Ok) return;

            double pct, gap;
            if (!p.Where(out pct, out gap)) return;
            bool off = pct < 99.99 || gap > 8.0;

            if (usingNow)
            {
                s.Mine = off;
                s.OffAt = off ? now : 0.0;
                return;
            }

            if (off)
            {
                if (s.OffAt <= 0.0) s.OffAt = now;
            }
            else
            {
                s.OffAt = 0.0;
                s.Mine = false;
            }

            double interval = (_userActive(IDLE_LIMIT_SEC) || s.Mine) ? ACTIVE_SEC : QUIET_SEC;
            double baseTs = Math.Max(s.NewAt, Math.Max(s.PushAt, s.Mine ? s.OffAt : 0.0));
            if (now - baseTs >= interval)
            {
                if (_scanBudget.HasValue)
                {
                    if (_scanBudget.Value <= 0) return;
                    _scanBudget = _scanBudget.Value - 1;
                }
                s.PushAt = now;
                s.Was = string.Format("{0:F3}%，差 {1:F0} 像素", pct, gap);
                p.Push(off);
            }
        }
    }

    // =========================================================================
    // 5. ScreenGuard: 息屏守护（防息屏后 QQ 停止刷新，支持 off / auto / black(always)）
    // =========================================================================
    public sealed class ScreenGuard
    {
        private const string CLASS_NAME = "PromptCatcherScreenGuardCS";
        private static readonly Guid GUID_SUB_VIDEO = new Guid("7516b95f-f776-4464-8c53-06167f40cc99");
        private static readonly Guid GUID_VIDEOIDLE = new Guid("3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e");
        private static readonly Guid GUID_DISPLAY_STATE = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");

        private static readonly object _classLock = new object();
        private static bool _classRegistered = false;
        private static readonly WinOpsNative.WndProcDelegate _staticWndProc = StaticWndProc;
        private static readonly Dictionary<IntPtr, ScreenGuard> _hwndMap = new Dictionary<IntPtr, ScreenGuard>();
        [ThreadStatic]
        private static ScreenGuard _creatingInstance;

        private readonly AppSettings _settings;
        private readonly Func<bool> _needBlack;
        private readonly object _statusLock = new object();

        private Thread _thread;
        private IntPtr _ctrl = IntPtr.Zero;
        private IntPtr _powerNotify = IntPtr.Zero;
        private readonly List<IntPtr> _hwnds = new List<IntPtr>();
        private string _hold = ""; // "", "black", "real"
        private bool _shown = false;
        private double _offAt = 0.0;
        private double _lastTopmostAt = 0.0;
        private int? _timeout = null;
        private double _timeoutChecked = 0.0;

        private bool _stEnabled = false;
        private bool _stActive = false;
        private double _stSince = 0.0;
        private string _stError = "";
        private int? _stDisplayTimeout = null;
        private bool _stDisplayOff = false;

        public volatile bool StopFlag = false;

        public ScreenGuard(AppSettings settings)
            : this(settings, delegate() { return true; })
        {
        }

        public ScreenGuard(AppSettings settings, Func<bool> needBlack)
        {
            _settings = settings;
            _needBlack = needBlack ?? delegate() { return true; };
        }

        /// <summary>规范化模式：auto / black(兼容 always) / off。</summary>
        public static string ModeOf(object val)
        {
            if (val is bool) return ((bool)val) ? "auto" : "off";
            string s = val == null ? "auto" : val.ToString().Trim().ToLowerInvariant();
            if (s == "off" || s == "false" || s == "0") return "off";
            if (s == "black" || s == "always") return "black";
            return "auto";
        }

        /// <summary>读取当前 Windows 电源方案（按交流/电池区分）的关闭显示器超时（秒）。0 表示从不关闭，null 表示读不到。</summary>
        public static int? DisplayTimeout()
        {
            IntPtr scheme = IntPtr.Zero;
            try
            {
                if (WinOpsNative.PowerGetActiveScheme(IntPtr.Zero, out scheme) != 0 || scheme == IntPtr.Zero)
                    return null;
                WinOpsNative.SYSTEM_POWER_STATUS sps;
                WinOpsNative.GetSystemPowerStatus(out sps);
                Guid sub = GUID_SUB_VIDEO;
                Guid idle = GUID_VIDEOIDLE;
                uint val;
                uint rc = (sps.ACLineStatus == 0)
                    ? WinOpsNative.PowerReadDCValueIndex(IntPtr.Zero, scheme, ref sub, ref idle, out val)
                    : WinOpsNative.PowerReadACValueIndex(IntPtr.Zero, scheme, ref sub, ref idle, out val);
                return rc == 0 ? (int?)((int)val) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (scheme != IntPtr.Zero)
                {
                    try { WinOpsNative.LocalFree(scheme); }
                    catch { }
                }
            }
        }

        /// <summary>有其他程序（如视频播放）要求屏幕常亮时返回 true。</summary>
        public static bool OthersKeepDisplayOn()
        {
            try
            {
                uint st;
                if (WinOpsNative.CallNtPowerInformation(16, IntPtr.Zero, 0, out st, 4) == 0)
                    return (st & WinOpsNative.ES_DISPLAY_REQUIRED) != 0;
            }
            catch { }
            return false;
        }

        public static List<int[]> MonitorRects()
        {
            var rects = new List<int[]>();
            WinOpsNative.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
                delegate(IntPtr hMon, IntPtr hdc, ref WinOpsNative.RECT r, IntPtr data)
                {
                    rects.Add(new int[] { r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top });
                    return true;
                }, IntPtr.Zero);
            return rects;
        }

        public void Start()
        {
            if (_thread != null && _thread.IsAlive) return;
            StopFlag = false;
            _thread = new Thread(RunLoop);
            _thread.Name = "screenguard";
            _thread.IsBackground = true;
            _thread.Start();
        }

        public void Stop()
        {
            StopFlag = true;
            IntPtr ctrl = _ctrl;
            if (ctrl != IntPtr.Zero)
                WinOpsNative.PostMessageW(ctrl, WinOpsNative.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        public bool IsOverlayActive()
        {
            lock (_statusLock) { return _stActive; }
        }

        public Dictionary<string, object> GetStatus()
        {
            lock (_statusLock)
            {
                return new Dictionary<string, object>
                {
                    { "enabled", _stEnabled },
                    { "active", _stActive },
                    { "since", _stSince },
                    { "error", _stError },
                    { "display_timeout", _stDisplayTimeout.HasValue ? (object)_stDisplayTimeout.Value : null },
                    { "display_off", _stDisplayOff }
                };
            }
        }

        private static void EnsureClassRegistered()
        {
            lock (_classLock)
            {
                if (_classRegistered) return;
                IntPtr hInst = WinOpsNative.GetModuleHandleW(null);
                var wc = new WinOpsNative.WNDCLASSW();
                wc.lpfnWndProc = _staticWndProc;
                wc.hInstance = hInst;
                wc.hbrBackground = WinOpsNative.GetStockObject(WinOpsNative.BLACK_BRUSH);
                wc.hCursor = WinOpsNative.LoadCursorW(IntPtr.Zero, new IntPtr(32512)); // IDC_ARROW
                wc.lpszClassName = CLASS_NAME;
                WinOpsNative.RegisterClassW(ref wc);
                _classRegistered = true;
            }
        }

        private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            ScreenGuard inst = null;
            lock (_classLock)
            {
                _hwndMap.TryGetValue(hwnd, out inst);
            }
            if (inst == null) inst = _creatingInstance;
            if (inst != null) return inst.InstanceWndProc(hwnd, msg, wParam, lParam);
            return WinOpsNative.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WinOpsNative.WM_TIMER)
            {
                if (StopFlag)
                {
                    if (_ctrl != IntPtr.Zero)
                        WinOpsNative.DestroyWindow(_ctrl);
                    return IntPtr.Zero;
                }
                Tick();
                return IntPtr.Zero;
            }
            if (msg == WinOpsNative.WM_DISPLAYCHANGE)
            {
                if (hwnd == _ctrl) Layout();
                return IntPtr.Zero;
            }
            if (msg == WinOpsNative.WM_POWERBROADCAST && wParam.ToInt64() == WinOpsNative.PBT_POWERSETTINGCHANGE && hwnd == _ctrl && lParam != IntPtr.Zero)
            {
                try
                {
                    int dataLen = Marshal.ReadInt32(lParam, 16);
                    if (dataLen >= 1)
                    {
                        byte state = Marshal.ReadByte(lParam, 20); // 0 关 / 1 开 / 2 变暗
                        OnDisplayState(state);
                    }
                }
                catch { }
                return new IntPtr(1);
            }
            if (msg == WinOpsNative.WM_CLOSE)
            {
                WinOpsNative.DestroyWindow(hwnd);
                return IntPtr.Zero;
            }
            if (msg == WinOpsNative.WM_DESTROY)
            {
                lock (_classLock) { _hwndMap.Remove(hwnd); }
                _hwnds.Remove(hwnd);
                if (hwnd == _ctrl)
                {
                    _ctrl = IntPtr.Zero;
                    WinOpsNative.PostQuitMessage(0);
                }
                return IntPtr.Zero;
            }
            return WinOpsNative.DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        private void MakeWindows()
        {
            EnsureClassRegistered();
            IntPtr hInst = WinOpsNative.GetModuleHandleW(null);
            _creatingInstance = this;
            try
            {
                if (_ctrl == IntPtr.Zero)
                {
                    _ctrl = WinOpsNative.CreateWindowExW(
                        WinOpsNative.WS_EX_TOOLWINDOW,
                        CLASS_NAME,
                        "息屏守护控制",
                        WinOpsNative.WS_POPUP,
                        0, 0, 0, 0,
                        IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                    if (_ctrl != IntPtr.Zero)
                    {
                        lock (_classLock) { _hwndMap[_ctrl] = this; }
                    }
                }

                uint ex = WinOpsNative.WS_EX_LAYERED
                    | WinOpsNative.WS_EX_TRANSPARENT
                    | WinOpsNative.WS_EX_TOPMOST
                    | WinOpsNative.WS_EX_TOOLWINDOW
                    | WinOpsNative.WS_EX_NOACTIVATE;

                var rects = MonitorRects();
                for (int i = 0; i < rects.Count; i++)
                {
                    int[] r = rects[i];
                    IntPtr h = WinOpsNative.CreateWindowExW(
                        ex,
                        CLASS_NAME,
                        "息屏守护",
                        WinOpsNative.WS_POPUP,
                        r[0], r[1], r[2], r[3],
                        IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
                    if (h != IntPtr.Zero)
                    {
                        lock (_classLock) { _hwndMap[h] = this; }
                        // 254/255 半透明分层窗体：Chromium 不视作完全遮挡，QQ 持续渲染，OLED 上纯黑不烧屏
                        WinOpsNative.SetLayeredWindowAttributes(h, 0, 254, WinOpsNative.LWA_ALPHA);
                        _hwnds.Add(h);
                    }
                }
            }
            finally
            {
                _creatingInstance = null;
            }
        }

        private void Layout()
        {
            var rects = MonitorRects();
            if (rects.Count != _hwnds.Count)
            {
                bool was = _shown;
                HideOverlay("显示器布局变化");
                var old = new List<IntPtr>(_hwnds);
                _hwnds.Clear();
                for (int i = 0; i < old.Count; i++) WinOpsNative.DestroyWindow(old[i]);
                MakeWindows();
                if (was) ShowOverlay();
                return;
            }
            for (int i = 0; i < _hwnds.Count && i < rects.Count; i++)
            {
                int[] r = rects[i];
                WinOpsNative.SetWindowPos(_hwnds[i], WinOpsNative.HWND_TOPMOST, r[0], r[1], r[2], r[3], WinOpsNative.SWP_NOACTIVATE);
            }
        }

        private void ShowOverlay()
        {
            var rects = MonitorRects();
            for (int i = 0; i < _hwnds.Count && i < rects.Count; i++)
            {
                int[] r = rects[i];
                WinOpsNative.SetWindowPos(_hwnds[i], WinOpsNative.HWND_TOPMOST, r[0], r[1], r[2], r[3],
                    WinOpsNative.SWP_NOACTIVATE | WinOpsNative.SWP_SHOWWINDOW);
            }
            for (int i = 0; i < _hwnds.Count; i++)
                WinOpsNative.ShowWindow(_hwnds[i], WinOpsNative.SW_SHOWNOACTIVATE);
            _shown = true;
            lock (_statusLock)
            {
                _stActive = true;
                _stSince = JsonUtil.UnixNowDouble();
            }
            Logger.Info("screenguard", "你离开了电脑，已开启黑屏遮罩，QQ 继续刷新");
        }

        private void HideOverlay(string why)
        {
            for (int i = 0; i < _hwnds.Count; i++)
                WinOpsNative.ShowWindow(_hwnds[i], WinOpsNative.SW_HIDE);
            if (_shown)
                Logger.Info("screenguard", (string.IsNullOrEmpty(why) ? "检测到操作" : why) + "，已撤下黑屏遮罩");
            _shown = false;
            lock (_statusLock) { _stActive = false; }
        }

        private void OnDisplayState(byte state)
        {
            bool off = (state == 0);
            bool changed = false;
            lock (_statusLock)
            {
                if (off != _stDisplayOff)
                {
                    _stDisplayOff = off;
                    changed = true;
                }
            }
            if (changed)
            {
                double now = JsonUtil.UnixNowDouble();
                if (off)
                {
                    _offAt = now;
                    Logger.Info("screenguard", "显示器关了");
                }
                else
                {
                    int sec = _offAt > 0 ? (int)Math.Max(0, Math.Round(now - _offAt)) : 0;
                    Logger.Info("screenguard", string.Format("显示器亮了，一共关了 {0} 秒", sec));
                }
            }
        }

        private void ReleaseExecutionState()
        {
            _hold = "";
            WinOpsNative.SetThreadExecutionState(WinOpsNative.ES_CONTINUOUS);
        }

        private string WantMode()
        {
            string mode = StopFlag ? "off" : ModeOf(_settings != null ? _settings.Get("screen_guard") : "auto");
            if (mode != "auto") return mode;
            bool need = true;
            try { need = _needBlack(); }
            catch { need = true; }
            return need ? "black" : "real";
        }

        private void TakeControl(string want)
        {
            uint flags = WinOpsNative.ES_CONTINUOUS | WinOpsNative.ES_SYSTEM_REQUIRED
                | (want == "black" ? WinOpsNative.ES_DISPLAY_REQUIRED : 0u);
            WinOpsNative.SetThreadExecutionState(flags);
            if (want == _hold) return;
            _hold = want;
            if (want == "black")
            {
                ShowOverlay();
            }
            else
            {
                if (_shown) HideOverlay("现在的 QQ 关屏也能收消息");
                Logger.Info("screenguard", "你离开了电脑，让屏幕照常关，QQ 继续刷新");
            }
        }

        private void Tick()
        {
            string want = WantMode();
            lock (_statusLock) { _stEnabled = (want != "off"); }

            double now = JsonUtil.UnixNowDouble();
            if (now - _timeoutChecked > 60.0)
            {
                _timeoutChecked = now;
                _timeout = DisplayTimeout();
                lock (_statusLock) { _stDisplayTimeout = _timeout; }
            }

            if (want == "off")
            {
                if (!string.IsNullOrEmpty(_hold))
                {
                    HideOverlay("息屏守护关掉了");
                    ReleaseExecutionState();
                }
                return;
            }

            double idle = WinOpsNative.GetIdleSeconds();
            if (!string.IsNullOrEmpty(_hold))
            {
                if (idle < 1.0)
                {
                    HideOverlay("检测到操作");
                    ReleaseExecutionState();
                }
                else
                {
                    TakeControl(want);
                    if (_shown && now - _lastTopmostAt >= 10.0)
                    {
                        _lastTopmostAt = now;
                        for (int i = 0; i < _hwnds.Count; i++)
                        {
                            WinOpsNative.SetWindowPos(_hwnds[i], WinOpsNative.HWND_TOPMOST, 0, 0, 0, 0,
                                WinOpsNative.SWP_NOSIZE | WinOpsNative.SWP_NOMOVE | WinOpsNative.SWP_NOACTIVATE);
                        }
                    }
                }
                return;
            }

            int t = _timeout.HasValue ? _timeout.Value : 60;
            if (t == 0) return; // 系统设置为从不关屏，不需要遮罩
            double threshold = Math.Max(10.0, t - 5.0);
            if (idle >= threshold && !OthersKeepDisplayOn())
            {
                TakeControl(want);
            }
        }

        public void RunLoop()
        {
            using (new WinOpsNative.PerMonitorDpiScope())
            {
                try
                {
                    MakeWindows();
                    if (_ctrl == IntPtr.Zero || _hwnds.Count == 0)
                    {
                        lock (_statusLock) { _stError = "创建遮罩窗口失败"; }
                        return;
                    }
                    WinOpsNative.SetTimer(_ctrl, new IntPtr(1), 150, IntPtr.Zero);
                    Guid dispGuid = GUID_DISPLAY_STATE;
                    _powerNotify = WinOpsNative.RegisterPowerSettingNotification(_ctrl, ref dispGuid, 0);

                    WinOpsNative.MSG msg;
                    while (WinOpsNative.GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        WinOpsNative.TranslateMessage(ref msg);
                        WinOpsNative.DispatchMessageW(ref msg);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("screenguard", "息屏守护出错：" + ex.Message);
                    lock (_statusLock) { _stError = ex.Message; }
                }
                finally
                {
                    if (_powerNotify != IntPtr.Zero)
                    {
                        try { WinOpsNative.UnregisterPowerSettingNotification(_powerNotify); }
                        catch { }
                        _powerNotify = IntPtr.Zero;
                    }
                    if (_ctrl != IntPtr.Zero)
                    {
                        try { WinOpsNative.KillTimer(_ctrl, new IntPtr(1)); }
                        catch { }
                    }
                    var leftover = new List<IntPtr>(_hwnds);
                    _hwnds.Clear();
                    for (int i = 0; i < leftover.Count; i++)
                    {
                        try
                        {
                            WinOpsNative.ShowWindow(leftover[i], WinOpsNative.SW_HIDE);
                            WinOpsNative.DestroyWindow(leftover[i]);
                        }
                        catch { }
                    }
                    if (_ctrl != IntPtr.Zero)
                    {
                        try { WinOpsNative.DestroyWindow(_ctrl); }
                        catch { }
                        _ctrl = IntPtr.Zero;
                    }
                    ReleaseExecutionState();
                    _shown = false;
                    lock (_statusLock) { _stActive = false; }
                }
            }
        }
    }
}
