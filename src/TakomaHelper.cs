using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace KokomiCollector
{
    /// <summary>
    /// 左上角的 Takoma 按钮：浏览器里已经开着 Takoma 生图页就切过去、把窗口提到前台；没开就新开一个。
    /// 使用 Windows 原生 UIAutomationClient 在 Chrome / Edge 等 Chromium 内核浏览器的标签栏查找
    /// 标题以「Image Generation - Takoma」开头的标签；Firefox 读不到标签栏，仅检查窗口标题。
    /// </summary>
    public static class TakomaHelper
    {
        public const string URL = "https://staging.takoma.app/image/";
        public const string TITLE_PREFIX = "image generation - takoma";

        private const int SW_RESTORE = 9;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        private static readonly HashSet<string> CHROMIUM = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "brave", "vivaldi", "opera", "chromium", "thorium", "centbrowser", "yandex",
            "360se", "360chrome", "360chromex", "qqbrowser", "sogouexplorer", "2345explorer", "liebao", "doubao", "quark"
        };

        private static readonly HashSet<string> FIREFOX = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "firefox", "waterfox", "librewolf", "floorp"
        };

        private static readonly Dictionary<string, string> LABEL = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "chrome", "Chrome" },
            { "msedge", "Edge" },
            { "firefox", "Firefox" }
        };

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private sealed class BrowserWindow
        {
            public IntPtr Hwnd;
            public uint Pid;
            public string ProcName;
            public string ExePath;
            public bool IsFirefox;
        }

        private sealed class TabCandidate
        {
            public IntPtr Hwnd;
            public uint Pid;
            public string ProcName;
            public string ExePath;
            public bool Selected;
            public bool IsFirefox;
            public AutomationElement TabElement;
        }

        private static readonly object _lock = new object();
        private static bool _busy = false;

        private static bool IsTakomaTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return false;
            return title.Trim().ToLowerInvariant().StartsWith(TITLE_PREFIX, StringComparison.Ordinal);
        }

        private static string GetClassName(IntPtr hwnd)
        {
            var sb = new StringBuilder(512);
            GetClassNameW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string GetWindowText(IntPtr hwnd)
        {
            var sb = new StringBuilder(512);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static bool TryGetProcessInfo(uint pid, out string procName, out string exePath)
        {
            procName = "";
            exePath = "";
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    uint size = (uint)sb.Capacity;
                    if (QueryFullProcessImageNameW(hProc, 0, sb, ref size))
                    {
                        exePath = sb.ToString();
                        string fn = Path.GetFileNameWithoutExtension(exePath);
                        procName = (fn ?? "").ToLowerInvariant();
                        return !string.IsNullOrEmpty(procName);
                    }
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            try
            {
                using (Process p = Process.GetProcessById((int)pid))
                {
                    procName = (p.ProcessName ?? "").ToLowerInvariant();
                    try { exePath = p.MainModule != null ? p.MainModule.FileName : ""; } catch { }
                    return !string.IsNullOrEmpty(procName);
                }
            }
            catch
            {
                return false;
            }
        }

        private static List<BrowserWindow> EnumerateBrowserWindows()
        {
            var res = new List<BrowserWindow>();
            EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
            {
                if (!IsWindowVisible(hwnd)) return true;
                string cls = GetClassName(hwnd);
                if (cls != "Chrome_WidgetWin_1" && cls != "MozillaWindowClass") return true;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return true;
                string name;
                string exe;
                if (!TryGetProcessInfo(pid, out name, out exe)) return true;
                if (cls == "MozillaWindowClass" && FIREFOX.Contains(name))
                {
                    res.Add(new BrowserWindow { Hwnd = hwnd, Pid = pid, ProcName = name, ExePath = exe, IsFirefox = true });
                }
                else if (cls == "Chrome_WidgetWin_1" && CHROMIUM.Contains(name))
                {
                    res.Add(new BrowserWindow { Hwnd = hwnd, Pid = pid, ProcName = name, ExePath = exe, IsFirefox = false });
                }
                return true;
            }, IntPtr.Zero);
            return res;
        }

        private static List<TabCandidate> FindTabs()
        {
            var tabs = new List<TabCandidate>();
            var windows = EnumerateBrowserWindows();
            var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);

            for (int w = 0; w < windows.Count; w++)
            {
                BrowserWindow win = windows[w];
                try
                {
                    if (win.IsFirefox)
                    {
                        if (IsTakomaTitle(GetWindowText(win.Hwnd)))
                        {
                            tabs.Add(new TabCandidate
                            {
                                Hwnd = win.Hwnd,
                                Pid = win.Pid,
                                ProcName = win.ProcName,
                                ExePath = win.ExePath,
                                Selected = true,
                                IsFirefox = true,
                                TabElement = null
                            });
                        }
                        continue;
                    }

                    AutomationElement root = AutomationElement.FromHandle(win.Hwnd);
                    if (root == null) continue;
                    AutomationElementCollection found = root.FindAll(TreeScope.Descendants, cond);
                    if (found == null) continue;

                    for (int i = 0; i < found.Count; i++)
                    {
                        AutomationElement el = found[i];
                        string name = "";
                        try { name = el.Current.Name; } catch { continue; }
                        if (!IsTakomaTitle(name)) continue;

                        bool sel = false;
                        try
                        {
                            object patObj;
                            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out patObj))
                                sel = ((SelectionItemPattern)patObj).Current.IsSelected;
                        }
                        catch { }

                        tabs.Add(new TabCandidate
                        {
                            Hwnd = win.Hwnd,
                            Pid = win.Pid,
                            ProcName = win.ProcName,
                            ExePath = win.ExePath,
                            Selected = sel,
                            IsFirefox = false,
                            TabElement = el
                        });
                    }
                }
                catch (Exception ex)
                {
                    Logger.Info("takoma", "读取浏览器标签出错：" + ex.Message);
                }
            }
            return tabs;
        }

        private static TabCandidate PickBest(List<TabCandidate> tabs)
        {
            if (tabs == null || tabs.Count == 0) return null;
            IntPtr fg = GetForegroundWindow();
            TabCandidate best = null;
            int bestScore = -1;
            for (int i = 0; i < tabs.Count; i++)
            {
                TabCandidate t = tabs[i];
                int score = (t.Hwnd == fg ? 4 : 0) + (t.Selected ? 2 : 0) + (t.IsFirefox ? 0 : 1);
                if (best == null || score > bestScore)
                {
                    best = t;
                    bestScore = score;
                }
            }
            return best;
        }

        private static void BringToFront(IntPtr hwnd)
        {
            if (IsIconic(hwnd))
                ShowWindow(hwnd, SW_RESTORE);
            IntPtr fg = GetForegroundWindow();
            if (fg == hwnd) return;

            uint me = GetCurrentThreadId();
            uint fgPid;
            uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out fgPid) : 0;
            bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(me, fgThread, false);
            }
        }

        private static string OpenNew(string url, string preferredBrowser)
        {
            string targetUrl = string.IsNullOrEmpty(url) ? URL : url;
            string exe = (preferredBrowser ?? "").Trim();
            if (!string.IsNullOrEmpty(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe, "\"" + targetUrl + "\"") { UseShellExecute = false });
                    return "上次用的浏览器";
                }
                catch (Exception ex)
                {
                    Logger.Info("takoma", string.Format("用 {0} 打开失败，改用默认浏览器：{1}", exe, ex.Message));
                }
            }
            Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
            return "默认浏览器";
        }

        /// <summary>
        /// 对应 POST /api/takoma_focus：有已打开的 Takoma 生图页标签则切换并置前，没有则新开标签页。
        /// </summary>
        public static Dictionary<string, object> FocusOrOpen(string url, string preferredBrowser)
        {
            string ignored;
            return FocusOrOpen(url, preferredBrowser, out ignored);
        }

        public static Dictionary<string, object> FocusOrOpen(string url, string preferredBrowser, out string detectedBrowserExe)
        {
            detectedBrowserExe = "";
            lock (_lock)
            {
                if (_busy)
                    return new Dictionary<string, object> { { "error", "正在切换到 Takoma，请稍等" } };
                _busy = true;
            }
            try
            {
                string targetUrl = string.IsNullOrEmpty(url) ? URL : url;
                TabCandidate tab = PickBest(FindTabs());
                if (tab == null)
                {
                    string how = OpenNew(targetUrl, preferredBrowser);
                    Logger.Info("takoma", "打开 Takoma：没找到已经开着的生图页，用" + how + "新开");
                    return new Dictionary<string, object> { { "ok", true }, { "opened", true } };
                }

                if (tab.TabElement != null)
                {
                    bool selected = false;
                    try
                    {
                        object patObj;
                        if (tab.TabElement.TryGetCurrentPattern(SelectionItemPattern.Pattern, out patObj))
                        {
                            ((SelectionItemPattern)patObj).Select();
                            selected = true;
                        }
                    }
                    catch { }
                    if (!selected)
                    {
                        try
                        {
                            object patObj;
                            if (tab.TabElement.TryGetCurrentPattern(InvokePattern.Pattern, out patObj))
                                ((InvokePattern)patObj).Invoke();
                        }
                        catch { }
                    }
                }

                BringToFront(tab.Hwnd);
                Thread.Sleep(250);
                if (GetForegroundWindow() != tab.Hwnd)
                {
                    Thread.Sleep(300);
                    BringToFront(tab.Hwnd);
                }

                if (!string.IsNullOrEmpty(tab.ExePath))
                    detectedBrowserExe = tab.ExePath;

                string displayName;
                if (!LABEL.TryGetValue(tab.ProcName, out displayName))
                    displayName = tab.ProcName;
                Logger.Info("takoma", "打开 Takoma：切到 " + displayName + " 里已经开着的生图页");
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "focused", true },
                    { "browser", displayName }
                };
            }
            catch (Exception ex)
            {
                Logger.Error("takoma", "切换到 Takoma 失败：" + ex.Message);
                return new Dictionary<string, object> { { "error", "切换到 Takoma 时出错：" + ex.Message } };
            }
            finally
            {
                lock (_lock)
                {
                    _busy = false;
                }
            }
        }

        /// <summary>
        /// 结合 AppSettings 使用：切换成功后自动记住浏览器可执行文件路径（takoma_browser）。
        /// </summary>
        public static Dictionary<string, object> Focus(AppSettings settings)
        {
            string preferred = settings != null ? settings.GetStr("takoma_browser", "") : "";
            string detected;
            var res = FocusOrOpen(URL, preferred, out detected);
            if (settings != null && !string.IsNullOrEmpty(detected))
            {
                try
                {
                    if (settings.GetStr("takoma_browser", "") != detected)
                    {
                        settings.Set("takoma_browser", detected);
                        settings.Save();
                    }
                }
                catch { }
            }
            return res;
        }
    }
}
