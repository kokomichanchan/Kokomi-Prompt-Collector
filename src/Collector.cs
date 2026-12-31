using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;

namespace KokomiCollector
{
    public sealed class QqWindowInfo
    {
        public long Hwnd;
        public string Title;
        public bool Iconic;
        public QqWindowInfo(long hwnd, string title, bool iconic) { Hwnd = hwnd; Title = title; Iconic = iconic; }
    }

    public sealed class Collector
    {
        private const uint TH32CS_SNAPPROCESS = 0x00000002;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint PROCESS_VM_READ = 0x0010;
        private const int SW_RESTORE = 9;
        private const int GWL_EXSTYLE = -20;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr Reserved3;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UNICODE_STRING
        {
            public ushort Length;
            public ushort MaximumLength;
            public IntPtr Buffer;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32NextW(IntPtr hSnapshot, ref PROCESSENTRY32W lppe);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, int dwSize, out IntPtr lpNumberOfBytesRead);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr hObject);
        [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass, ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool FlashWindow(IntPtr hWnd, bool bInvert);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLengthW(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        private static readonly string[] SKIP_CLASSES = new string[]
        {
            "reaction-item", "more-reaction", "message-extra-top", "msg-extra-bottom", "md-tips"
        };

        private sealed class ChatWindow
        {
            public long Hwnd;
            public string Title;
            public string ChatName;
            public AutomationElement ListCtrl;
            public double LastOk;
            public string Error = "";
            public int MsgCount;
            public readonly Dictionary<string, int> Retry = new Dictionary<string, int>(StringComparer.Ordinal);
            public bool Iconic;
            public double MinSince;
            public bool MinWarned;
            public double HidSince;
            public uint Pid;
            public bool Keeps;
            public string Acct = "";
            public bool NotChat;
            public double Born;
            public int Misses;
            public double NextTry;
            public int NameWaits;

            public ChatWindow(long hwnd, string title)
            {
                Hwnd = hwnd;
                Title = title;
                ChatName = title;
                Born = JsonUtil.UnixNowDouble();
            }

            public bool IsHidden()
            {
                return HidSince > 0 && !Iconic && (JsonUtil.UnixNowDouble() - HidSince >= 6.0);
            }

            public void Judge()
            {
                if (LastOk > 0 || Title == "QQ") { NotChat = false; return; }
                Misses++;
                if (Misses >= 5 && JsonUtil.UnixNowDouble() - Born >= 15.0)
                {
                    if (!NotChat) Logger.Info("collector", "不是聊天窗口，不监听：「" + Title + "」");
                    NotChat = true;
                    NextTry = JsonUtil.UnixNowDouble() + 60.0;
                }
            }
        }

        private readonly Store _store;
        private readonly Action<Dictionary<string, object>> _onMessage;
        private readonly AppSettings _settings;
        private readonly object _statusLock = new object();
        private readonly Dictionary<long, ChatWindow> _windows = new Dictionary<long, ChatWindow>();
        private readonly Dictionary<string, HashSet<string>> _seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        private readonly Dictionary<uint, bool> _drawsCache = new Dictionary<uint, bool>();
        private Dictionary<string, object> _status;
        public volatile bool StopFlag = false;
        private int _scanNo = 0;
        public BottomScroll Bottom;
        public Func<long, bool> IsAway;

        public Collector(Store store, Action<Dictionary<string, object>> onMessage, AppSettings settings)
        {
            _store = store;
            _onMessage = onMessage;
            _settings = settings;
            _status = new Dictionary<string, object>
            {
                { "running", false }, { "last_scan", 0.0 }, { "scan_ms", 0 },
                { "windows", new List<object>() }, { "skipped", new List<string>() },
                { "keeps_drawing", false }, { "qq_count", 0 }, { "std_qq", 0 },
                { "qqs", new List<object>() }, { "qq_running", false }, { "error", "" }
            };
        }

        public Dictionary<string, object> GetStatusSnapshot()
        {
            lock (_statusLock)
            {
                return new Dictionary<string, object>(_status);
            }
        }

        public HashSet<string> ActiveChatNames(bool paused)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            double now = JsonUtil.UnixNowDouble();
            lock (_statusLock)
            {
                foreach (var w in _windows.Values)
                {
                    if (w.LastOk > 0 && (paused || now - w.LastOk < 30.0))
                        set.Add(w.ChatName);
                }
            }
            return set;
        }

        public void InvalidateSeen(string chat)
        {
            lock (_statusLock)
            {
                _seen.Remove(chat);
            }
        }

        // Fast Win32 Toolhelp snapshot to get all QQ.exe PIDs -> ParentPID
        public static Dictionary<uint, uint> GetQqProcs()
        {
            var res = new Dictionary<uint, uint>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return res;
            try
            {
                var pe = new PROCESSENTRY32W();
                pe.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                if (Process32FirstW(snap, ref pe))
                {
                    do
                    {
                        if (string.Equals(pe.szExeFile, "QQ.exe", StringComparison.OrdinalIgnoreCase))
                            res[pe.th32ProcessID] = pe.th32ParentProcessID;
                    } while (Process32NextW(snap, ref pe));
                }
            }
            finally
            {
                CloseHandle(snap);
            }
            return res;
        }

        // Fast x64 PEB CommandLine read (< 0.2 ms, read-only, zero WMI)
        public static string ReadProcessCommandLine(uint pid)
        {
            IntPtr hProc = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
            if (hProc == IntPtr.Zero) return "";
            try
            {
                var pbi = new PROCESS_BASIC_INFORMATION();
                int retLen;
                if (NtQueryInformationProcess(hProc, 0, ref pbi, Marshal.SizeOf(typeof(PROCESS_BASIC_INFORMATION)), out retLen) != 0)
                    return "";
                if (pbi.PebBaseAddress == IntPtr.Zero) return "";

                byte[] ptrBuf = new byte[8];
                IntPtr read;
                // x64 PEB + 0x20 = ProcessParameters pointer
                if (!ReadProcessMemory(hProc, new IntPtr(pbi.PebBaseAddress.ToInt64() + 0x20), ptrBuf, 8, out read))
                    return "";
                long rtlParams = BitConverter.ToInt64(ptrBuf, 0);
                if (rtlParams == 0) return "";

                // x64 RTL_USER_PROCESS_PARAMETERS + 0x70 = CommandLine (UNICODE_STRING: 16 bytes)
                byte[] usBuf = new byte[16];
                if (!ReadProcessMemory(hProc, new IntPtr(rtlParams + 0x70), usBuf, 16, out read))
                    return "";
                ushort len = BitConverter.ToUInt16(usBuf, 0);
                long bufPtr = BitConverter.ToInt64(usBuf, 8);
                if (len == 0 || len > 32768 || bufPtr == 0) return "";

                byte[] cmdBuf = new byte[len];
                if (!ReadProcessMemory(hProc, new IntPtr(bufPtr), cmdBuf, len, out read))
                    return "";
                return Encoding.Unicode.GetString(cmdBuf, 0, (int)read.ToInt64());
            }
            catch
            {
                return "";
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        public Dictionary<uint, bool> GetQqMains()
        {
            var ps = GetQqProcs();
            var mains = new Dictionary<uint, bool>();
            foreach (var kv in ps)
            {
                if (ps.ContainsKey(kv.Value)) continue; // child process
                uint pid = kv.Key;
                bool draws;
                if (!_drawsCache.TryGetValue(pid, out draws))
                {
                    string cmd = ReadProcessCommandLine(pid);
                    draws = cmd.IndexOf("--disable-backgrounding-occluded-windows", StringComparison.OrdinalIgnoreCase) >= 0
                         || cmd.IndexOf("CalculateNativeWinOcclusion", StringComparison.OrdinalIgnoreCase) >= 0;
                    _drawsCache[pid] = draws;
                }
                mains[pid] = draws;
            }
            // prune dead PIDs from cache
            var dead = new List<uint>();
            foreach (uint k in _drawsCache.Keys) if (!mains.ContainsKey(k)) dead.Add(k);
            for (int i = 0; i < dead.Count; i++) _drawsCache.Remove(dead[i]);
            return mains;
        }

        private static uint WindowPid(long hwnd)
        {
            uint pid;
            GetWindowThreadProcessId(new IntPtr(hwnd), out pid);
            return pid;
        }

        public static List<QqWindowInfo> ListQqWindows(HashSet<uint> pids)
        {
            var res = new List<QqWindowInfo>();
            if (pids == null || pids.Count == 0) return res;
            EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
            {
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (pids.Contains(pid) && IsWindowVisible(hwnd))
                {
                    var cls = new StringBuilder(256);
                    GetClassNameW(hwnd, cls, 256);
                    if (cls.ToString() == "Chrome_WidgetWin_1")
                    {
                        int n = GetWindowTextLengthW(hwnd);
                        if (n > 0)
                        {
                            var buf = new StringBuilder(n + 1);
                            GetWindowTextW(hwnd, buf, n + 1);
                            string title = buf.ToString();
                            if (!string.IsNullOrEmpty(title) && title != "资料卡")
                                res.Add(new QqWindowInfo(hwnd.ToInt64(), title, IsIconic(hwnd)));
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
            return res;
        }

        public int OpenWindows(long? targetHwnd)
        {
            var done = new HashSet<long>();
            lock (_statusLock)
            {
                if (targetHwnd.HasValue)
                {
                    ChatWindow w;
                    if (_windows.TryGetValue(targetHwnd.Value, out w) && FrontWindow(w.Hwnd))
                    {
                        done.Add(w.Hwnd);
                        w.Iconic = false; w.MinSince = 0; w.MinWarned = false; w.HidSince = 0;
                    }
                }
                else
                {
                    foreach (var w in _windows.Values)
                    {
                        if (w.Iconic && w.LastOk > 0)
                        {
                            if (ShowWindow(new IntPtr(w.Hwnd), SW_RESTORE))
                            {
                                done.Add(w.Hwnd);
                                w.Iconic = false; w.MinSince = 0; w.MinWarned = false; w.HidSince = 0;
                            }
                        }
                    }
                }
            }
            return done.Count;
        }

        private static bool FrontWindow(long hwnd)
        {
            IntPtr h = new IntPtr(hwnd);
            if (!IsWindow(h)) return false;
            if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
            if ((GetWindowLongW(h, GWL_EXSTYLE) & 0x8) == 0)
            {
                uint flags = 0x1 | 0x2 | 0x10 | 0x40;
                SetWindowPos(h, new IntPtr(-1), 0, 0, 0, 0, flags);
                SetWindowPos(h, new IntPtr(-2), 0, 0, 0, 0, flags);
            }
            if (!SetForegroundWindow(h)) FlashWindow(h, false);
            return true;
        }

        public static long? DecodeTs(string msgId)
        {
            long id;
            if (string.IsNullOrEmpty(msgId) || !long.TryParse(msgId, out id)) return null;
            long ts = (long)((ulong)id >> 32);
            long now = JsonUtil.UnixNow();
            if (ts > now - 3L * 365 * 86400 && ts < now + 86400) return ts;
            return null;
        }

        private static List<AutomationElement> GetRawChildren(AutomationElement el)
        {
            var list = new List<AutomationElement>();
            if (el == null) return list;
            try
            {
                var walker = TreeWalker.RawViewWalker;
                AutomationElement ch = walker.GetFirstChild(el);
                while (ch != null)
                {
                    list.Add(ch);
                    ch = walker.GetNextSibling(ch);
                }
            }
            catch { }
            return list;
        }

        private static AutomationElement FindBounded(AutomationElement root, Func<AutomationElement, bool> match, int maxDepth)
        {
            if (root == null) return null;
            var q = new Queue<Tuple<AutomationElement, int>>();
            q.Enqueue(Tuple.Create(root, 0));
            var walker = TreeWalker.ControlViewWalker;
            int visited = 0;
            while (q.Count > 0 && visited < 1500)
            {
                var cur = q.Dequeue();
                AutomationElement el = cur.Item1;
                int depth = cur.Item2;
                if (depth > 0)
                {
                    visited++;
                    try { if (match(el)) return el; } catch { continue; }
                }
                if (depth >= maxDepth) continue;
                try
                {
                    AutomationElement ch = walker.GetFirstChild(el);
                    while (ch != null)
                    {
                        q.Enqueue(Tuple.Create(ch, depth + 1));
                        ch = walker.GetNextSibling(ch);
                    }
                }
                catch { }
            }
            return null;
        }

        private static AutomationElement FindMessageList(long hwnd, out AutomationElement root)
        {
            root = null;
            try
            {
                root = AutomationElement.FromHandle(new IntPtr(hwnd));
                if (root == null) return null;
                return FindBounded(root, delegate(AutomationElement e)
                {
                    return e.Current.ControlType == ControlType.Pane && e.Current.Name == "消息列表";
                }, 22);
            }
            catch
            {
                return null;
            }
        }

        private static string ReadChatName(AutomationElement root, ChatWindow w)
        {
            try
            {
                if (root == null) root = AutomationElement.FromHandle(new IntPtr(w.Hwnd));
                if (root != null)
                {
                    var btn = FindBounded(root, delegate(AutomationElement e)
                    {
                        if (e.Current.ControlType != ControlType.Button) return false;
                        string cls = e.Current.ClassName ?? "";
                        return cls.IndexOf("chat-header__contact-name", StringComparison.Ordinal) >= 0;
                    }, 22);
                    if (btn != null)
                    {
                        string nm = btn.Current.Name ?? "";
                        if (!string.IsNullOrEmpty(nm)) { w.NameWaits = 0; return nm; }
                    }
                }
            }
            catch { }
            if (w.Title != "QQ" && !string.IsNullOrEmpty(w.ChatName) && w.ChatName != w.Title)
            {
                if (Store.IsTruncatedTitle(w.Title, w.ChatName)) return w.ChatName;
            }
            return w.Title;
        }

        private static List<Tuple<AutomationElement, string>> ReadItems(ChatWindow w)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    if (w.ListCtrl == null)
                    {
                        AutomationElement root;
                        AutomationElement lst = FindMessageList(w.Hwnd, out root);
                        if (lst == null)
                        {
                            w.Error = w.Title == "QQ" ? "主面板现在没打开聊天" : (w.LastOk > 0 ? "暂时读不到" : "正在确认是不是聊天窗口");
                            return new List<Tuple<AutomationElement, string>>();
                        }
                        w.ListCtrl = lst;
                        w.ChatName = ReadChatName(root, w);
                    }
                    var sv = GetRawChildren(w.ListCtrl);
                    if (sv.Count == 0) throw new InvalidOperationException("empty");
                    var lstNode = GetRawChildren(sv[0]);
                    if (lstNode.Count == 0) throw new InvalidOperationException("empty");

                    var req = new CacheRequest();
                    req.Add(AutomationElement.ClassNameProperty);
                    req.Add(AutomationElement.AutomationIdProperty);
                    req.TreeScope = TreeScope.Element | TreeScope.Children;
                    req.TreeFilter = Automation.RawViewCondition;
                    AutomationElement cachedList;
                    using (req.Activate())
                    {
                        cachedList = lstNode[0].GetUpdatedCache(req);
                    }

                    var kids = cachedList.CachedChildren;
                    var items = new List<Tuple<AutomationElement, string>>(kids != null ? kids.Count : 0);
                    if (kids != null)
                    {
                        for (int i = 0; i < kids.Count; i++)
                        {
                            try
                            {
                                string cls = kids[i].Cached.ClassName ?? "";
                                if (cls.StartsWith("ml-item", StringComparison.Ordinal))
                                    items.Add(Tuple.Create(kids[i], kids[i].Cached.AutomationId ?? ""));
                            }
                            catch { }
                        }
                    }
                    w.Error = "";
                    w.LastOk = JsonUtil.UnixNowDouble();
                    return items;
                }
                catch (Exception ex)
                {
                    w.ListCtrl = null;
                    w.Error = "读取失败：" + ex.Message;
                }
            }
            return new List<Tuple<AutomationElement, string>>();
        }

        private static bool ShouldSkipClass(string cls)
        {
            if (string.IsNullOrEmpty(cls)) return false;
            for (int i = 0; i < SKIP_CLASSES.Length; i++)
                if (cls.IndexOf(SKIP_CLASSES[i], StringComparison.Ordinal) >= 0) return true;
            return false;
        }

        private static Dictionary<string, object> ParseItem(AutomationElement item, string knownMsgId)
        {
            string msgId = knownMsgId ?? "";
            if (string.IsNullOrEmpty(msgId))
            {
                try { msgId = item.Current.AutomationId ?? ""; } catch { }
            }
            string sender = "";
            bool isSelf = false;
            string tsLabel = "";
            var parts = new List<string>();
            var reply = new List<string>();
            string replySender = null;
            var replyParts = new List<string>();
            var replyImgs = new List<object>();
            var mentions = new List<string>();
            var flags = new HashSet<string>(StringComparer.Ordinal);
            var imgs = new List<object>();
            var names = new List<string>();

            // Use CacheRequest with RawViewCondition to read the entire ml-item subtree in a single COM roundtrip!
            var req = new CacheRequest();
            req.Add(AutomationElement.ClassNameProperty);
            req.Add(AutomationElement.ControlTypeProperty);
            req.Add(AutomationElement.NameProperty);
            req.Add(AutomationElement.BoundingRectangleProperty);
            req.TreeScope = TreeScope.Element | TreeScope.Subtree;
            req.TreeFilter = Automation.RawViewCondition;

            AutomationElement cachedRoot;
            using (req.Activate())
            {
                cachedRoot = item.GetUpdatedCache(req);
            }

            Action<AutomationElement, string> walk = null;
            walk = delegate(AutomationElement ctrl, string zone)
            {
                AutomationElementCollection kids;
                try { kids = ctrl.CachedChildren; } catch { return; }
                if (kids == null) return;
                for (int i = 0; i < kids.Count; i++)
                {
                    AutomationElement ch = kids[i];
                    string cls = "", name = "";
                    ControlType ctype = null;
                    try
                    {
                        cls = ch.Cached.ClassName ?? "";
                        ctype = ch.Cached.ControlType;
                        name = ch.Cached.Name ?? "";
                    }
                    catch { continue; }

                    if (ShouldSkipClass(cls)) continue;
                    string z = zone;
                    if (cls.IndexOf("message__timestamp", StringComparison.Ordinal) >= 0) z = "time";
                    else if (cls.IndexOf("avatar-span", StringComparison.Ordinal) >= 0)
                    {
                        if (!string.IsNullOrEmpty(name) && string.IsNullOrEmpty(sender)) sender = name;
                        continue;
                    }
                    else if (cls.IndexOf("user-name", StringComparison.Ordinal) >= 0) z = "name";
                    else if (cls.IndexOf("group-member-label", StringComparison.Ordinal) >= 0 || cls.IndexOf("q-tag", StringComparison.Ordinal) >= 0) z = "label";
                    else if (cls.IndexOf("reply-element", StringComparison.Ordinal) >= 0) z = "reply";
                    else if (cls.IndexOf("gray-tip", StringComparison.Ordinal) >= 0) flags.Add("system");
                    else if (cls.IndexOf("forward-msg", StringComparison.Ordinal) >= 0) flags.Add("forward");
                    else if (cls.IndexOf("file-element", StringComparison.Ordinal) >= 0 || cls.IndexOf("file-message", StringComparison.Ordinal) >= 0) flags.Add("file");
                    else if (cls.IndexOf("ark-msg-content", StringComparison.Ordinal) >= 0) flags.Add("card");
                    else if (cls.IndexOf("video-element", StringComparison.Ordinal) >= 0) { flags.Add("video"); if (zone == "content") parts.Add("[视频]"); }
                    else if (cls.IndexOf("text-element--at", StringComparison.Ordinal) >= 0) z = "at";
                    else if (cls.IndexOf("lottie", StringComparison.Ordinal) >= 0 && zone == "content") { flags.Add("face"); parts.Add("[表情]"); continue; }

                    if (cls.IndexOf("message-container--self", StringComparison.Ordinal) >= 0) isSelf = true;
                    if (cls.IndexOf("fwd-content", StringComparison.Ordinal) >= 0 || cls.IndexOf("fwd-title", StringComparison.Ordinal) >= 0)
                        if (z == "content") z = "fwd";

                    if (ctype == ControlType.Text)
                    {
                        if (!string.IsNullOrEmpty(name))
                        {
                            if (z == "time") tsLabel = name;
                            else if (z == "name") names.Add(name);
                            else if (z == "label") { }
                            else if (z == "at")
                            {
                                string who = name.TrimStart('@', '＠').Trim();
                                if (!string.IsNullOrEmpty(who) && !mentions.Contains(who)) mentions.Add(who);
                            }
                            else if (z == "reply")
                            {
                                if (name != "false")
                                {
                                    reply.Add(name);
                                    if (replySender == null) replySender = name;
                                    else replyParts.Add(name);
                                }
                            }
                            else if (z == "fwd") parts.Add(name + "\n");
                            else parts.Add(name);
                        }
                        continue;
                    }
                    if (ctype == ControlType.Image && z == "reply" && !string.IsNullOrEmpty(cls))
                    {
                        reply.Add("[图片]");
                        replyParts.Add("[图片]");
                        try
                        {
                            Rect r = ch.Cached.BoundingRectangle;
                            int w = (int)Math.Round(r.Width), h = (int)Math.Round(r.Height);
                            replyImgs.Add(w > 0 && h > 0 ? (object)new int[] { w, h } : null);
                        }
                        catch { replyImgs.Add(null); }
                        continue;
                    }
                    if (ctype == ControlType.Image && z == "content")
                    {
                        if (cls.IndexOf("pic-element", StringComparison.Ordinal) >= 0)
                        {
                            flags.Add("image");
                            parts.Add("[图片]");
                            try
                            {
                                Rect r = ch.Cached.BoundingRectangle;
                                int w = (int)Math.Round(r.Width), h = (int)Math.Round(r.Height);
                                imgs.Add(w > 0 && h > 0 ? (object)new int[] { w, h } : null);
                            }
                            catch { imgs.Add(null); }
                        }
                        else if (cls.IndexOf("market-face", StringComparison.Ordinal) >= 0)
                        {
                            flags.Add("face");
                            parts.Add("[动画表情]");
                        }
                    }
                    if (cls.IndexOf("face-element", StringComparison.Ordinal) >= 0 && cls.IndexOf("market-face", StringComparison.Ordinal) < 0 && z == "content")
                    {
                        flags.Add("face");
                        parts.Add("[表情]");
                        continue;
                    }
                    if (cls.IndexOf("message-content__wrapper", StringComparison.Ordinal) >= 0) z = "content";
                    walk(ch, z);
                }
            };

            walk(cachedRoot, "other");

            if (string.IsNullOrEmpty(sender) && names.Count > 0)
                sender = names[0].Split('｜')[0];

            string text = string.Join("", parts.ToArray()).Trim();
            string kind;
            if (flags.Contains("system")) kind = "system";
            else if (flags.Contains("forward")) { kind = "forward"; text = "[合并转发]\n" + text; }
            else if (flags.Contains("file")) { kind = "file"; text = "[文件] " + text; }
            else if (flags.Contains("card")) { kind = "card"; text = "[卡片] " + text; }
            else if (!string.IsNullOrEmpty(text.Replace("[图片]", "").Replace("[表情]", "").Replace("[动画表情]", "").Trim())) kind = "text";
            else if (flags.Contains("image")) kind = "image";
            else if (flags.Contains("video")) kind = "video";
            else { kind = "other"; if (string.IsNullOrEmpty(text)) text = "[其他类型消息]"; }

            return new Dictionary<string, object>
            {
                { "msg_id", msgId },
                { "sender", sender },
                { "is_self", isSelf },
                { "ts_label", tsLabel },
                { "text", text },
                { "reply", string.Join("", reply.ToArray()).Trim() },
                { "reply_sender", string.IsNullOrEmpty(replySender) ? null : replySender.Trim() },
                { "reply_text", replyParts.Count > 0 ? string.Join("", replyParts.ToArray()).Trim() : null },
                { "reply_imgs", replyImgs.Count > 0 ? replyImgs : null },
                { "mentions", mentions.Count > 0 ? mentions : null },
                { "kind", kind },
                { "imgs", imgs.Count > 0 ? imgs : null }
            };
        }

        private HashSet<string> SeenFor(string chat)
        {
            HashSet<string> s;
            if (!_seen.TryGetValue(chat, out s))
            {
                s = _store.KnownIds(chat);
                _seen[chat] = s;
            }
            return s;
        }

        public bool HasWindow(long hwnd)
        {
            lock (_statusLock) { return _windows.ContainsKey(hwnd); }
        }

        public List<QqWindowInfo> GetHideCandidates(out HashSet<long> mainHwnds)
        {
            mainHwnds = new HashSet<long>();
            var list = new List<QqWindowInfo>();
            lock (_statusLock)
            {
                foreach (var w in _windows.Values)
                {
                    if (w.NotChat || !w.Keeps) continue;
                    list.Add(new QqWindowInfo(w.Hwnd, w.Title, w.Iconic));
                    if (w.Title == "QQ") mainHwnds.Add(w.Hwnd);
                }
            }
            return list;
        }

        public int ScanOnce()
        {
            var sw = Stopwatch.StartNew();
            _scanNo++;
            if (Bottom != null) Bottom.BeginScan();
            var qqProcs = GetQqProcs();
            var pidSet = new HashSet<uint>(qqProcs.Keys);
            var wins = ListQqWindows(pidSet);
            bool qqRunning = pidSet.Count > 0;
            var alive = new HashSet<long>();
            int newTotal = 0;

            for (int wi = 0; wi < wins.Count; wi++)
            {
                QqWindowInfo wiInfo = wins[wi];
                alive.Add(wiInfo.Hwnd);
                ChatWindow w;
                if (!_windows.TryGetValue(wiInfo.Hwnd, out w))
                {
                    w = new ChatWindow(wiInfo.Hwnd, wiInfo.Title);
                    _windows[wiInfo.Hwnd] = w;
                }
                else if (w.Title != wiInfo.Title)
                {
                    w.Title = wiInfo.Title;
                    w.ListCtrl = null;
                    w.NameWaits = 0;
                    w.NotChat = false;
                    w.Born = JsonUtil.UnixNowDouble();
                    w.Misses = 0;
                }
                else if (w.ListCtrl != null && wiInfo.Title != "QQ" && (_scanNo % 20 == 0 || (w.ChatName == w.Title && (w.Title.EndsWith("…") || w.Title.EndsWith("...")))))
                {
                    w.ChatName = ReadChatName(null, w);
                }

                if (wiInfo.Iconic && !w.Iconic)
                {
                    w.MinSince = JsonUtil.UnixNowDouble();
                    w.MinWarned = false;
                }
                w.Iconic = wiInfo.Iconic;
                if (w.NotChat && JsonUtil.UnixNowDouble() < w.NextTry) continue;

                var its = ReadItems(w);
                w.Judge();
                if (its.Count == 0) continue;

                if (wiInfo.Title == "QQ")
                {
                    string before = w.ChatName;
                    w.ChatName = ReadChatName(null, w);
                    if (w.ChatName != before || w.ChatName == "QQ") continue;
                }
                else if (w.ChatName == wiInfo.Title && (wiInfo.Title.EndsWith("…") || wiInfo.Title.EndsWith("...")))
                {
                    w.ChatName = ReadChatName(null, w);
                    if (w.ChatName == wiInfo.Title && w.NameWaits < 5) { w.NameWaits++; continue; }
                }

                string chat = w.ChatName;
                var seen = SeenFor(chat);
                string lastLabel = "";
                var roundIds = new List<string>(its.Count);
                for (int i = 0; i < its.Count; i++)
                {
                    string mid = its[i].Item2;
                    if (!string.IsNullOrEmpty(mid)) roundIds.Add(mid);
                    if (string.IsNullOrEmpty(mid) || seen.Contains(mid)) continue;
                    Dictionary<string, object> m;
                    try { m = ParseItem(its[i].Item1, mid); } catch { continue; }
                    string lbl = JsonUtil.GetStr(m, "ts_label");
                    if (!string.IsNullOrEmpty(lbl)) lastLabel = lbl;
                    if (JsonUtil.GetStr(m, "kind") == "other" && string.IsNullOrEmpty(JsonUtil.GetStr(m, "text")))
                    {
                        int tries = 0;
                        w.Retry.TryGetValue(mid, out tries);
                        tries++;
                        w.Retry[mid] = tries;
                        if (tries < 4) continue;
                    }
                    seen.Add(mid);
                    m["chat"] = chat;
                    m["acct"] = w.Acct;
                    bool isSelf = JsonUtil.GetBool(m, "is_self", false);
                    long? decTs = isSelf ? null : DecodeTs(mid);
                    m["ts"] = decTs.HasValue ? decTs.Value : JsonUtil.UnixNow();
                    if (string.IsNullOrEmpty(lbl)) m["ts_label"] = lastLabel;
                    try
                    {
                        if (_onMessage != null) _onMessage(m);
                        newTotal++;
                        w.MsgCount++;
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("collector", "onMessage 失败：" + ex.Message);
                    }
                }
                if (Bottom != null && !w.Iconic && roundIds.Count > 0 && w.ListCtrl != null)
                {
                    try
                    {
                        AutomationElement lastEl = its[its.Count - 1].Item1;
                        Bottom.Look(w.Hwnd, chat, roundIds, DecodeTs, w.ListCtrl, lastEl);
                    }
                    catch { }
                }
            }

            if (Bottom != null) Bottom.Forget(alive);
            var gone = new List<long>();
            foreach (long h in _windows.Keys) if (!alive.Contains(h)) gone.Add(h);
            for (int i = 0; i < gone.Count; i++) _windows.Remove(gone[i]);

            var mains = GetQqMains();
            var toCheckCover = new List<long>();
            foreach (var w in _windows.Values)
            {
                w.Pid = WindowPid(w.Hwnd);
                bool k;
                w.Keeps = mains.TryGetValue(w.Pid, out k) && k;
                string acct = QqCache.CachedAccount(w.Pid);
                if (!string.IsNullOrEmpty(acct)) w.Acct = acct;
                bool away = IsAway != null && IsAway(w.Hwnd);
                if (w.LastOk > 0 && !w.Keeps && !away) toCheckCover.Add(w.Hwnd);
            }
            var covered = Occlusion.FullyCovered(toCheckCover);
            double now = JsonUtil.UnixNowDouble();
            foreach (var w in _windows.Values)
                w.HidSince = covered.Contains(w.Hwnd) ? (w.HidSince > 0 ? w.HidSince : now) : 0;

            var reading = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in _windows.Values)
                if (!w.Iconic && !w.IsHidden() && w.LastOk > 0 && now - w.LastOk < 30.0) reading.Add(w.ChatName);

            int stdCount = 0;
            var qqsList = new List<object>();
            var mainPids = new List<uint>(mains.Keys);
            mainPids.Sort();
            for (int i = 0; i < mainPids.Count; i++)
            {
                uint pid = mainPids[i];
                bool keeps = mains[pid];
                if (!keeps) stdCount++;
                qqsList.Add(new Dictionary<string, object> { { "pid", (long)pid }, { "acct", QqCache.CachedAccount(pid) }, { "keeps", keeps } });
            }

            var winStatus = new List<object>();
            var skipped = new List<string>();
            foreach (var w in _windows.Values)
            {
                if (w.NotChat) { skipped.Add(w.Title); continue; }
                bool isHid = w.IsHidden();
                winStatus.Add(new Dictionary<string, object>
                {
                    { "hwnd", w.Hwnd },
                    { "pid", (long)w.Pid },
                    { "title", w.Title },
                    { "chat", w.ChatName },
                    { "acct", w.Acct },
                    { "ok", w.LastOk > 0 && now - w.LastOk < 30.0 },
                    { "error", w.Error },
                    { "count", w.MsgCount },
                    { "minimized", w.Iconic && w.LastOk > 0 },
                    { "keeps", w.Keeps },
                    { "hidden", isHid },
                    { "hid_since", isHid ? w.HidSince : 0.0 },
                    { "covered", (w.Iconic || isHid) && reading.Contains(w.ChatName) },
                    { "lost", w.LastOk > 0 && !w.Iconic && now - w.LastOk >= 30.0 && w.Title != "QQ" && !reading.Contains(w.ChatName) },
                    { "min_since", w.Iconic ? w.MinSince : 0.0 }
                });
            }

            sw.Stop();
            lock (_statusLock)
            {
                _status["qq_running"] = qqRunning;
                _status["qq_count"] = mains.Count;
                _status["std_qq"] = stdCount;
                _status["keeps_drawing"] = mains.Count > 0 && stdCount == 0;
                _status["qqs"] = qqsList;
                _status["last_scan"] = now;
                _status["scan_ms"] = (int)sw.ElapsedMilliseconds;
                _status["windows"] = winStatus;
                _status["skipped"] = skipped;
            }
            return newTotal;
        }

        public void RunLoop()
        {
            lock (_statusLock) { _status["running"] = true; }
            while (!StopFlag)
            {
                try
                {
                    if (!_settings.GetBool("paused", false))
                    {
                        ScanOnce();
                        lock (_statusLock) { _status["error"] = ""; }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("collector", "扫描出错：" + ex.Message);
                    lock (_statusLock) { _status["error"] = ex.Message; }
                }
                double interval = Math.Max(1.0, _settings.GetDouble("scan_interval", 3.0));
                int steps = (int)Math.Ceiling(interval / 0.2);
                for (int i = 0; i < steps && !StopFlag; i++)
                    Thread.Sleep(200);
            }
            lock (_statusLock) { _status["running"] = false; }
        }
    }
}
