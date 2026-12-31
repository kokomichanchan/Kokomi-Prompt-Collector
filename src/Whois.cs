using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Automation;

namespace KokomiCollector
{
    public sealed class Whois
    {
        public const double GAP = 30.0;
        private const double PRESS_WAIT = 5.0;
        private const double DELAY_CLEAN = 8.0;
        private const string CARD_TITLE = "资料卡";
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_LBUTTONUP = 0x0202;
        private const uint MK_LBUTTON = 0x0001;
        private const int UIA_LegacyIAccessiblePatternId = 10018;
        private const int UIA_PaneControlTypeId = 50033;

        private static readonly Regex UIN_RE = new Regex(@"^[1-9]\d{4,11}$", RegexOptions.Compiled);
        private static readonly Guid CLSID_CUIAutomation = new Guid("ff48dba4-60ef-4201-aa87-54103eef594e");
        private static readonly Guid IID_IUIAutomation = new Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
        private static readonly Guid IID_IUIAutomationLegacyIAccessiblePattern = new Guid("828055ad-355b-4435-86d5-3b51c14a9b1b");

        // ---- Win32 P/Invoke ----
        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
        [DllImport("kernel32.dll")] private static extern uint GetTickCount();
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
        [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

        // ---- COM vtable delegates verified against Windows SDK UIAutomationClient.h ----
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaElementFromHandleDelegate(IntPtr self, IntPtr hwnd, out IntPtr element);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetWalkerDelegate(IntPtr self, out IntPtr walker);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaWalkerNavDelegate(IntPtr self, IntPtr element, out IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetCurrentPatternDelegate(IntPtr self, int patternId, out IntPtr patternObj);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetIntPropDelegate(IntPtr self, out int retVal);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaGetBstrPropDelegate(IntPtr self, out IntPtr bstrVal);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int UiaDoDefaultActionDelegate(IntPtr self);

        private sealed class ActiveChatWin
        {
            public long Hwnd;
            public string Title;
            public string ChatName;
        }

        private sealed class TodoEntry
        {
            public string Chat;
            public string Name;
            public long NewestId;
            public readonly HashSet<string> MsgIds = new HashSet<string>(StringComparer.Ordinal);
        }

        private readonly Store _store;
        private readonly AppSettings _settings;
        private readonly Func<bool> _isBlocked;
        private readonly Collector _collector;
        private readonly object _lock = new object();
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);

        private readonly Dictionary<string, long> _looked = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Queue<Tuple<string, string>> _queued = new Queue<Tuple<string, string>>();
        private readonly HashSet<string> _queuedSet = new HashSet<string>(StringComparer.Ordinal);

        private double _nextAt = 0.0;
        private string _lastName = "";
        private string _lastUin = "";
        private double _lastAt = 0.0;
        private int _foundCount = 0;
        private int _tryCount = 0;
        private bool _running = false;
        private string _lastError = "";

        // Delayed cleanup state if QQ opened a profile card slowly after click
        private double _cleanUntil = 0.0;
        private HashSet<long> _cleanKeep = new HashSet<long>();
        private Tuple<string, string> _cleanTarget = null;

        public volatile bool StopFlag = false;

        public Whois(Store store, AppSettings settings)
            : this(store, settings, null, null)
        {
        }

        public Whois(Store store, AppSettings settings, Func<bool> isBlocked)
            : this(store, settings, isBlocked, null)
        {
        }

        public Whois(Store store, AppSettings settings, Func<bool> isBlocked, Collector collector)
        {
            _store = store;
            _settings = settings;
            _isBlocked = isBlocked;
            _collector = collector;
        }

        public void QueueName(string chat, string name)
        {
            if (string.IsNullOrEmpty(chat) || string.IsNullOrEmpty(name)) return;
            chat = chat.Trim();
            name = name.Trim();
            if (chat.Length == 0 || name.Length == 0 || chat == "QQ") return;
            string key = chat + "\0" + name;
            lock (_lock)
            {
                _looked.Remove(key);
                if (_queuedSet.Add(key))
                    _queued.Enqueue(Tuple.Create(chat, name));
            }
            try { _wakeEvent.Set(); } catch { }
        }

        public Dictionary<string, object> GetStatus()
        {
            lock (_lock)
            {
                return new Dictionary<string, object>
                {
                    { "running", _running },
                    { "enabled", _settings == null || _settings.GetBool("find_uin", true) },
                    { "found", _foundCount },
                    { "tries", _tryCount },
                    { "last_name", _lastName },
                    { "last_uin", _lastUin },
                    { "last_at", _lastAt },
                    { "next_at", _nextAt },
                    { "error", _lastError }
                };
            }
        }

        // ================================================================ Idle / QQ window / Card helpers
        public static double IdleSeconds()
        {
            var li = new LASTINPUTINFO();
            li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref li)) return 0.0;
            uint diff = unchecked(GetTickCount() - li.dwTime);
            return diff / 1000.0;
        }

        private static uint WindowPid(IntPtr hwnd)
        {
            uint pid;
            GetWindowThreadProcessId(hwnd, out pid);
            return pid;
        }

        public static bool UsingQq()
        {
            if (IdleSeconds() >= 5.0) return false;
            var procs = Collector.GetQqProcs();
            if (procs.Count == 0) return false;
            uint fgPid = WindowPid(GetForegroundWindow());
            return procs.ContainsKey(fgPid);
        }

        public static List<long> Cards()
        {
            var procs = Collector.GetQqProcs();
            var outList = new List<long>();
            if (procs.Count == 0) return outList;

            var buf = new StringBuilder(64);
            EnumWindows(delegate(IntPtr hwnd, IntPtr lp)
            {
                if (IsWindowVisible(hwnd) && procs.ContainsKey(WindowPid(hwnd)))
                {
                    buf.Length = 0;
                    GetWindowTextW(hwnd, buf, buf.Capacity);
                    if (buf.ToString() == CARD_TITLE)
                    {
                        buf.Length = 0;
                        GetClassNameW(hwnd, buf, buf.Capacity);
                        if (buf.ToString() == "Chrome_WidgetWin_1")
                            outList.Add(hwnd.ToInt64());
                    }
                }
                return true;
            }, IntPtr.Zero);
            return outList;
        }

        private static void CloseOneCard(long hwnd, bool tryUia)
        {
            PostMessageW(new IntPtr(hwnd), WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            if (tryUia)
            {
                try
                {
                    var el = AutomationElement.FromHandle(new IntPtr(hwnd));
                    if (el != null)
                    {
                        object pat;
                        if (el.TryGetCurrentPattern(WindowPattern.Pattern, out pat))
                            ((WindowPattern)pat).Close();
                    }
                }
                catch { }
            }
        }

        private static bool CloseCards(HashSet<long> keep, int retries, int waitMs)
        {
            for (int attempt = 0; attempt < Math.Max(1, retries); attempt++)
            {
                var cur = Cards();
                var left = new List<long>();
                for (int i = 0; i < cur.Count; i++)
                    if (keep == null || !keep.Contains(cur[i])) left.Add(cur[i]);
                if (left.Count == 0) return true;

                for (int i = 0; i < left.Count; i++)
                    CloseOneCard(left[i], attempt >= 2);
                Thread.Sleep(waitMs);
            }
            var rem = Cards();
            for (int i = 0; i < rem.Count; i++)
                if (keep == null || !keep.Contains(rem[i])) return false;
            return true;
        }

        // ================================================================ Reading QQ number from profile card
        private static string ReadCard(long hwnd)
        {
            var texts = new List<Tuple<string, bool>>();
            try
            {
                var root = AutomationElement.FromHandle(new IntPtr(hwnd));
                if (root == null) return "";

                var req = new CacheRequest();
                req.Add(AutomationElement.ClassNameProperty);
                req.Add(AutomationElement.ControlTypeProperty);
                req.Add(AutomationElement.NameProperty);
                req.TreeScope = TreeScope.Element | TreeScope.Subtree;
                req.TreeFilter = Automation.ControlViewCondition;

                AutomationElement cachedRoot;
                using (req.Activate())
                {
                    cachedRoot = root.GetUpdatedCache(req);
                }

                Action<AutomationElement, bool, int> walk = null;
                walk = delegate(AutomationElement ctrl, bool inUid, int depth)
                {
                    AutomationElementCollection kids;
                    try { kids = ctrl.CachedChildren; } catch { return; }
                    if (kids == null) return;
                    for (int i = 0; i < kids.Count; i++)
                    {
                        AutomationElement c = kids[i];
                        bool uid = inUid;
                        try
                        {
                            string cls = c.Cached.ClassName ?? "";
                            if (cls.IndexOf("header-uid", StringComparison.Ordinal) >= 0) uid = true;
                            if (c.Cached.ControlType == ControlType.Text)
                            {
                                string nm = (c.Cached.Name ?? "").Trim();
                                texts.Add(Tuple.Create(nm, uid));
                            }
                        }
                        catch { continue; }
                        if (depth > 0) walk(c, uid, depth - 1);
                    }
                };
                walk(cachedRoot, false, 24);
            }
            catch { return ""; }

            for (int i = 0; i < texts.Count; i++)
            {
                string t = texts[i].Item1;
                if (!UIN_RE.IsMatch(t)) continue;
                if (texts[i].Item2) return t;
                if (i > 0)
                {
                    string prev = texts[i - 1].Item1.TrimEnd(':', '：');
                    if (prev == "QQ" || prev == "QQ号") return t;
                }
            }
            return "";
        }

        // ================================================================ Database queries (people table)
        private List<TodoEntry> UinTodo()
        {
            long cutoff = JsonUtil.UnixNow() - 1800;
            var result = new List<TodoEntry>();
            var byKey = new Dictionary<string, TodoEntry>(StringComparer.Ordinal);

            // First drain any explicitly queued (chat, name) pairs
            var queuedBatch = new List<Tuple<string, string>>();
            lock (_lock)
            {
                while (_queued.Count > 0)
                {
                    var item = _queued.Dequeue();
                    _queuedSet.Remove(item.Item1 + "\0" + item.Item2);
                    queuedBatch.Add(item);
                }
            }

            lock (_store.SyncRoot)
            {
                for (int qi = 0; qi < queuedBatch.Count; qi++)
                {
                    string qChat = queuedBatch[qi].Item1;
                    string qName = queuedBatch[qi].Item2;
                    var pRow = _store.Db.QuerySingleRow("SELECT uin, tries FROM people WHERE chat=? AND name=?", qChat, qName);
                    if (pRow != null)
                    {
                        string u = JsonUtil.GetStr(pRow, "uin", "");
                        long tr = JsonUtil.GetLong(pRow, "tries", 0);
                        if (!string.IsNullOrEmpty(u) || tr >= 2) continue;
                    }
                    var msgRows = _store.Db.QueryArrays(
                        "SELECT msg_id, id FROM messages WHERE chat=? AND sender=? AND is_self=0 AND kind NOT IN ('system','deleted') ORDER BY id DESC LIMIT 20",
                        qChat, qName);
                    if (msgRows.Count == 0) continue;
                    string key = qChat + "\0" + qName;
                    var entry = new TodoEntry { Chat = qChat, Name = qName, NewestId = Convert.ToInt64(msgRows[0][1]) };
                    for (int mi = 0; mi < msgRows.Count; mi++)
                        if (msgRows[mi][0] != null) entry.MsgIds.Add(msgRows[mi][0].ToString());
                    byKey[key] = entry;
                    result.Add(entry);
                }

                var rows = _store.Db.QueryArrays(
                    "SELECT m.chat, m.sender, m.msg_id, m.id FROM messages m " +
                    "LEFT JOIN people p ON p.chat=m.chat AND p.name=m.sender " +
                    "WHERE m.id > COALESCE((SELECT MAX(id) FROM messages), 0) - 5000 " +
                    "  AND m.captured_at > ? AND m.is_self=0 AND m.chat<>'QQ' " +
                    "  AND m.kind NOT IN ('system','deleted') AND TRIM(COALESCE(m.sender,''))<>'' " +
                    "  AND p.uin IS NULL AND COALESCE(p.tries,0)<2 " +
                    "  AND (m.chat, m.sender) IN (SELECT chat, sender FROM messages WHERE is_prompt=1) " +
                    "ORDER BY m.id DESC",
                    cutoff);

                for (int i = 0; i < rows.Count; i++)
                {
                    string chat = rows[i][0] == null ? "" : rows[i][0].ToString();
                    string name = rows[i][1] == null ? "" : rows[i][1].ToString();
                    string msgId = rows[i][2] == null ? "" : rows[i][2].ToString();
                    long rid = Convert.ToInt64(rows[i][3]);
                    if (chat.Length == 0 || name.Length == 0 || msgId.Length == 0) continue;

                    string key = chat + "\0" + name;
                    TodoEntry entry;
                    if (!byKey.TryGetValue(key, out entry))
                    {
                        entry = new TodoEntry { Chat = chat, Name = name, NewestId = rid };
                        byKey[key] = entry;
                        result.Add(entry);
                    }
                    entry.MsgIds.Add(msgId);
                }
            }
            return result;
        }

        private void SetUin(string chat, string name, string uin)
        {
            long now = JsonUtil.UnixNow();
            string uinVal = string.IsNullOrEmpty(uin) ? null : uin;
            lock (_store.SyncRoot)
            {
                var existing = _store.Db.QuerySingleRow("SELECT uin, tries FROM people WHERE chat=? AND name=?", chat, name);
                if (existing == null)
                {
                    _store.Db.ExecuteNonQuery(
                        "INSERT INTO people (chat, name, uin, tries, at) VALUES (?,?,?,1,?)",
                        chat, name, (object)uinVal, now);
                }
                else
                {
                    string oldUin = JsonUtil.GetStr(existing, "uin", null);
                    long tries = JsonUtil.GetLong(existing, "tries", 0) + 1;
                    string finalUin = !string.IsNullOrEmpty(uinVal) ? uinVal : (string.IsNullOrEmpty(oldUin) ? null : oldUin);
                    _store.Db.ExecuteNonQuery(
                        "UPDATE people SET uin=?, tries=?, at=? WHERE chat=? AND name=?",
                        (object)finalUin, tries, now, chat, name);
                }
            }
        }

        // ================================================================ UIA tree discovery & avatar invocation
        private static AutomationElement FindBoundedControl(AutomationElement root, Func<AutomationElement, bool> match, int maxDepth)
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

        private static AutomationElement FindDescendantByClass(AutomationElement el, string clsPart, int depth)
        {
            if (el == null) return null;
            try
            {
                var walker = TreeWalker.ControlViewWalker;
                AutomationElement ch = walker.GetFirstChild(el);
                while (ch != null)
                {
                    try
                    {
                        string cls = ch.Current.ClassName ?? "";
                        if (cls.IndexOf(clsPart, StringComparison.Ordinal) >= 0) return ch;
                    }
                    catch { }
                    if (depth > 0)
                    {
                        var got = FindDescendantByClass(ch, clsPart, depth - 1);
                        if (got != null) return got;
                    }
                    ch = walker.GetNextSibling(ch);
                }
            }
            catch { }
            return null;
        }

        private static string ReadWindowChatName(AutomationElement root, string fallbackTitle)
        {
            try
            {
                var btn = FindBoundedControl(root, delegate(AutomationElement e)
                {
                    if (e.Current.ControlType != ControlType.Button) return false;
                    string cls = e.Current.ClassName ?? "";
                    return cls.IndexOf("chat-header__contact-name", StringComparison.Ordinal) >= 0;
                }, 22);
                if (btn != null)
                {
                    string nm = btn.Current.Name ?? "";
                    if (!string.IsNullOrEmpty(nm)) return nm;
                }
            }
            catch { }
            return fallbackTitle;
        }

        private List<ActiveChatWin> GetActiveWindowsForChat(string chat)
        {
            var res = new List<ActiveChatWin>();
            if (_collector != null)
            {
                var st = _collector.GetStatusSnapshot();
                var wins = JsonUtil.AsList(st.ContainsKey("windows") ? st["windows"] : null);
                if (wins != null)
                {
                    for (int i = 0; i < wins.Count; i++)
                    {
                        var d = wins[i] as Dictionary<string, object>;
                        if (d == null) continue;
                        if (JsonUtil.GetStr(d, "chat", "") != chat) continue;
                        if (JsonUtil.GetBool(d, "minimized", false)) continue;
                        if (JsonUtil.GetBool(d, "hidden", false)) continue;
                        if (!JsonUtil.GetBool(d, "ok", false)) continue;
                        res.Add(new ActiveChatWin
                        {
                            Hwnd = JsonUtil.GetLong(d, "hwnd", 0),
                            Title = JsonUtil.GetStr(d, "title", ""),
                            ChatName = chat
                        });
                    }
                }
                return res;
            }

            // Standalone mode without Collector reference: discover QQ windows directly
            var procs = Collector.GetQqProcs();
            var qqWins = Collector.ListQqWindows(new HashSet<uint>(procs.Keys));
            for (int i = 0; i < qqWins.Count; i++)
            {
                QqWindowInfo w = qqWins[i];
                if (w.Iconic) continue;
                bool titleMatches = w.Title == chat || Store.IsTruncatedTitle(w.Title, chat) || w.Title == "QQ";
                if (!titleMatches) continue;
                try
                {
                    var root = AutomationElement.FromHandle(new IntPtr(w.Hwnd));
                    if (root == null) continue;
                    string cn = ReadWindowChatName(root, w.Title);
                    if (cn == chat)
                        res.Add(new ActiveChatWin { Hwnd = w.Hwnd, Title = w.Title, ChatName = cn });
                }
                catch { }
            }
            return res;
        }

        private static AutomationElement FindAvatarInWindow(long hwnd, HashSet<string> msgIds, string expectedName, out string matchedMsgId)
        {
            matchedMsgId = null;
            try
            {
                var root = AutomationElement.FromHandle(new IntPtr(hwnd));
                if (root == null) return null;
                var listCtrl = FindBoundedControl(root, delegate(AutomationElement e)
                {
                    return e.Current.ControlType == ControlType.Pane && e.Current.Name == "消息列表";
                }, 22);
                if (listCtrl == null) return null;

                var sv = GetRawChildren(listCtrl);
                if (sv.Count == 0) return null;
                var lstNode = GetRawChildren(sv[0]);
                if (lstNode.Count == 0) return null;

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
                if (kids == null || kids.Count == 0) return null;

                for (int i = kids.Count - 1; i >= 0; i--)
                {
                    string cls = "", aid = "";
                    try
                    {
                        cls = kids[i].Cached.ClassName ?? "";
                        aid = kids[i].Cached.AutomationId ?? "";
                    }
                    catch { continue; }

                    if (!cls.StartsWith("ml-item", StringComparison.Ordinal)) continue;
                    if (!msgIds.Contains(aid)) continue;

                    AutomationElement span = FindDescendantByClass(kids[i], "avatar-span", 8);
                    if (span != null)
                    {
                        string spName = "";
                        try { spName = span.Current.Name ?? ""; } catch { }
                        if (spName == expectedName)
                        {
                            matchedMsgId = aid;
                            return span;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        // ---- Native COM UIAutomation LegacyIAccessiblePattern.DoDefaultAction() helper ----
        private static string ComGetBstr(IntPtr elem, int slot)
        {
            IntPtr vtbl = Marshal.ReadIntPtr(elem);
            var fn = (UiaGetBstrPropDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size), typeof(UiaGetBstrPropDelegate));
            IntPtr bstr;
            if (fn(elem, out bstr) != 0 || bstr == IntPtr.Zero) return "";
            try { return Marshal.PtrToStringBSTR(bstr) ?? ""; }
            finally { Marshal.FreeBSTR(bstr); }
        }

        private static int ComGetInt(IntPtr elem, int slot)
        {
            IntPtr vtbl = Marshal.ReadIntPtr(elem);
            var fn = (UiaGetIntPropDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size), typeof(UiaGetIntPropDelegate));
            int val;
            return fn(elem, out val) == 0 ? val : 0;
        }

        private static IntPtr ComWalkChild(IntPtr walker, IntPtr elem)
        {
            IntPtr vtbl = Marshal.ReadIntPtr(walker);
            var fn = (UiaWalkerNavDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size), typeof(UiaWalkerNavDelegate));
            IntPtr child;
            return fn(walker, elem, out child) == 0 ? child : IntPtr.Zero;
        }

        private static IntPtr ComWalkNext(IntPtr walker, IntPtr elem)
        {
            IntPtr vtbl = Marshal.ReadIntPtr(walker);
            var fn = (UiaWalkerNavDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(vtbl, 6 * IntPtr.Size), typeof(UiaWalkerNavDelegate));
            IntPtr next;
            return fn(walker, elem, out next) == 0 ? next : IntPtr.Zero;
        }

        private static IntPtr ComFindMessageList(IntPtr root, IntPtr ctrlWalker)
        {
            var q = new Queue<Tuple<IntPtr, int>>();
            Marshal.AddRef(root);
            q.Enqueue(Tuple.Create(root, 0));
            int visited = 0;
            IntPtr found = IntPtr.Zero;
            try
            {
                while (q.Count > 0 && visited < 1500 && found == IntPtr.Zero)
                {
                    var cur = q.Dequeue();
                    IntPtr el = cur.Item1;
                    int depth = cur.Item2;
                    try
                    {
                        if (depth > 0)
                        {
                            visited++;
                            if (ComGetInt(el, 21) == UIA_PaneControlTypeId && ComGetBstr(el, 23) == "消息列表")
                            {
                                Marshal.AddRef(el);
                                found = el;
                                break;
                            }
                        }
                        if (depth < 22)
                        {
                            IntPtr ch = ComWalkChild(ctrlWalker, el);
                            while (ch != IntPtr.Zero)
                            {
                                q.Enqueue(Tuple.Create(ch, depth + 1));
                                ch = ComWalkNext(ctrlWalker, ch);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.Release(el);
                    }
                }
            }
            finally
            {
                while (q.Count > 0) Marshal.Release(q.Dequeue().Item1);
            }
            return found;
        }

        private static IntPtr ComFindAvatarInItem(IntPtr item, IntPtr ctrlWalker, string expectedName, int depth)
        {
            IntPtr ch = ComWalkChild(ctrlWalker, item);
            while (ch != IntPtr.Zero)
            {
                IntPtr next = IntPtr.Zero;
                try
                {
                    next = ComWalkNext(ctrlWalker, ch);
                    string cls = ComGetBstr(ch, 30);
                    if (cls.IndexOf("avatar-span", StringComparison.Ordinal) >= 0)
                    {
                        if (ComGetBstr(ch, 23) == expectedName)
                        {
                            if (next != IntPtr.Zero) Marshal.Release(next);
                            return ch; // caller owns reference
                        }
                    }
                    if (depth > 0)
                    {
                        IntPtr got = ComFindAvatarInItem(ch, ctrlWalker, expectedName, depth - 1);
                        if (got != IntPtr.Zero)
                        {
                            Marshal.Release(ch);
                            if (next != IntPtr.Zero) Marshal.Release(next);
                            return got;
                        }
                    }
                }
                catch
                {
                    Marshal.Release(ch);
                    if (next != IntPtr.Zero) Marshal.Release(next);
                    return IntPtr.Zero;
                }
                Marshal.Release(ch);
                ch = next;
            }
            return IntPtr.Zero;
        }

        private static bool TryLegacyDoDefaultAction(long hwnd, string msgId, string expectedName)
        {
            if (string.IsNullOrEmpty(msgId)) return false;
            Guid clsid = CLSID_CUIAutomation;
            Guid iid = IID_IUIAutomation;
            IntPtr uia = IntPtr.Zero;
            IntPtr ctrlWalker = IntPtr.Zero;
            IntPtr rawWalker = IntPtr.Zero;
            IntPtr root = IntPtr.Zero;
            IntPtr listCtrl = IntPtr.Zero;
            IntPtr sv0 = IntPtr.Zero;
            IntPtr lst0 = IntPtr.Zero;
            IntPtr avatar = IntPtr.Zero;
            try
            {
                if (CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out uia) != 0 || uia == IntPtr.Zero)
                    return false;

                IntPtr uiaVtbl = Marshal.ReadIntPtr(uia);
                var elemFromHwnd = (UiaElementFromHandleDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(uiaVtbl, 6 * IntPtr.Size), typeof(UiaElementFromHandleDelegate));
                var getCtrlWalker = (UiaGetWalkerDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(uiaVtbl, 14 * IntPtr.Size), typeof(UiaGetWalkerDelegate));
                var getRawWalker = (UiaGetWalkerDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(uiaVtbl, 16 * IntPtr.Size), typeof(UiaGetWalkerDelegate));

                if (getCtrlWalker(uia, out ctrlWalker) != 0 || ctrlWalker == IntPtr.Zero) return false;
                if (getRawWalker(uia, out rawWalker) != 0 || rawWalker == IntPtr.Zero) return false;
                if (elemFromHwnd(uia, new IntPtr(hwnd), out root) != 0 || root == IntPtr.Zero) return false;

                listCtrl = ComFindMessageList(root, ctrlWalker);
                if (listCtrl == IntPtr.Zero) return false;

                sv0 = ComWalkChild(rawWalker, listCtrl);
                if (sv0 == IntPtr.Zero) return false;
                lst0 = ComWalkChild(rawWalker, sv0);
                if (lst0 == IntPtr.Zero) return false;

                // Walk ml-item children of lst0 to find msgId
                IntPtr child = ComWalkChild(rawWalker, lst0);
                while (child != IntPtr.Zero)
                {
                    IntPtr next = ComWalkNext(rawWalker, child);
                    string cls = ComGetBstr(child, 30);
                    if (cls.StartsWith("ml-item", StringComparison.Ordinal) && ComGetBstr(child, 29) == msgId)
                    {
                        avatar = ComFindAvatarInItem(child, ctrlWalker, expectedName, 8);
                        Marshal.Release(child);
                        if (next != IntPtr.Zero) Marshal.Release(next);
                        break;
                    }
                    Marshal.Release(child);
                    child = next;
                }
                if (avatar == IntPtr.Zero) return false;

                IntPtr avVtbl = Marshal.ReadIntPtr(avatar);
                var getPat = (UiaGetCurrentPatternDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(avVtbl, 16 * IntPtr.Size), typeof(UiaGetCurrentPatternDelegate));
                IntPtr patUnk;
                if (getPat(avatar, UIA_LegacyIAccessiblePatternId, out patUnk) != 0 || patUnk == IntPtr.Zero)
                    return false;
                try
                {
                    Guid legacyIid = IID_IUIAutomationLegacyIAccessiblePattern;
                    IntPtr legacyPat;
                    if (Marshal.QueryInterface(patUnk, ref legacyIid, out legacyPat) != 0 || legacyPat == IntPtr.Zero)
                        return false;
                    try
                    {
                        IntPtr lpVtbl = Marshal.ReadIntPtr(legacyPat);
                        var doDef = (UiaDoDefaultActionDelegate)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(lpVtbl, 4 * IntPtr.Size), typeof(UiaDoDefaultActionDelegate));
                        return doDef(legacyPat) == 0;
                    }
                    finally { Marshal.Release(legacyPat); }
                }
                finally { Marshal.Release(patUnk); }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (avatar != IntPtr.Zero) Marshal.Release(avatar);
                if (lst0 != IntPtr.Zero) Marshal.Release(lst0);
                if (sv0 != IntPtr.Zero) Marshal.Release(sv0);
                if (listCtrl != IntPtr.Zero) Marshal.Release(listCtrl);
                if (root != IntPtr.Zero) Marshal.Release(root);
                if (rawWalker != IntPtr.Zero) Marshal.Release(rawWalker);
                if (ctrlWalker != IntPtr.Zero) Marshal.Release(ctrlWalker);
                if (uia != IntPtr.Zero) Marshal.Release(uia);
            }
        }

        private static bool TriggerAvatar(AutomationElement span, long hwnd, string msgId, string expectedName)
        {
            // 1. Prefer native UIA InvokePattern (zero cursor movement)
            try
            {
                object pat;
                if (span.TryGetCurrentPattern(InvokePattern.Pattern, out pat))
                {
                    ((InvokePattern)pat).Invoke();
                    return true;
                }
            }
            catch { }

            // 2. Fallback to UIA LegacyIAccessiblePattern.DoDefaultAction() (exact QQNT compatibility even when occluded)
            if (TryLegacyDoDefaultAction(hwnd, msgId, expectedName))
                return true;

            // 3. Final cursor-less fallback: WM_LBUTTONDOWN/UP directly to chat window client coordinates
            try
            {
                Rect r = span.Current.BoundingRectangle;
                if (!r.IsEmpty && r.Width > 0 && r.Height > 0)
                {
                    POINT pt = new POINT
                    {
                        X = (int)Math.Round(r.Left + r.Width * 0.5),
                        Y = (int)Math.Round(r.Top + r.Height * 0.5)
                    };
                    IntPtr h = new IntPtr(hwnd);
                    if (ScreenToClient(h, ref pt) && pt.X >= 0 && pt.Y >= 0)
                    {
                        IntPtr lParam = new IntPtr((pt.Y << 16) | (pt.X & 0xFFFF));
                        PostMessageW(h, WM_LBUTTONDOWN, new IntPtr((int)MK_LBUTTON), lParam);
                        Thread.Sleep(25);
                        PostMessageW(h, WM_LBUTTONUP, IntPtr.Zero, lParam);
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // ================================================================ Core lookup & delayed cleanup
        private void SweepDelayed(double now)
        {
            if (_cleanUntil <= 0.0) return;
            if (now >= _cleanUntil || UsingQq())
            {
                _cleanUntil = 0.0;
                _cleanKeep.Clear();
                _cleanTarget = null;
                return;
            }
            var cur = Cards();
            var leaked = new List<long>();
            for (int i = 0; i < cur.Count; i++)
                if (!_cleanKeep.Contains(cur[i])) leaked.Add(cur[i]);
            if (leaked.Count == 0) return;

            if (_cleanTarget != null)
            {
                string got = "";
                for (int i = 0; i < leaked.Count && got.Length == 0; i++)
                    got = ReadCard(leaked[i]);
                if (got.Length > 0)
                {
                    string chat = _cleanTarget.Item1;
                    string name = _cleanTarget.Item2;
                    SetUin(chat, name, got);
                    lock (_lock)
                    {
                        _lastName = name;
                        _lastUin = got;
                        _lastAt = now;
                        _foundCount++;
                    }
                    _cleanTarget = null;
                    Logger.Info("whois", string.Format("延迟弹出的资料卡里补读到了「{0}」{1}的 QQ 号", chat, name));
                }
            }
            if (CloseCards(_cleanKeep, 6, 150))
            {
                Logger.Info("whois", "已关闭延迟弹出的资料卡");
                _cleanUntil = 0.0;
                _cleanKeep.Clear();
                _cleanTarget = null;
            }
        }

        private void Press(AutomationElement span, long hwnd, string msgId, string name, HashSet<long> before, out string resultUin, out bool seenNew, out bool closed)
        {
            resultUin = "";
            seenNew = false;
            closed = true;
            bool clicked = false;
            try
            {
                clicked = TriggerAvatar(span, hwnd, msgId, name);
                if (!clicked) return;

                double end = JsonUtil.UnixNowDouble() + PRESS_WAIT;
                string prevRead = "";
                while (JsonUtil.UnixNowDouble() < end && !StopFlag)
                {
                    Thread.Sleep(50);
                    var all = Cards();
                    var cur = new List<long>();
                    for (int i = 0; i < all.Count; i++)
                        if (!before.Contains(all[i])) cur.Add(all[i]);
                    if (cur.Count > 0) seenNew = true;

                    string got = "";
                    for (int i = 0; i < cur.Count && got.Length == 0; i++)
                        got = ReadCard(cur[i]);

                    if (got.Length > 0 && got == prevRead)
                    {
                        // Two consecutive identical reads confirm card finished loading
                        string lastName, lastUin;
                        lock (_lock) { lastName = _lastName; lastUin = _lastUin; }
                        if (got == lastUin && name != lastName && JsonUtil.UnixNowDouble() < end - 0.8)
                        {
                            lock (_lock) { _lastName = ""; _lastUin = ""; }
                            Thread.Sleep(800);
                            prevRead = "";
                            continue;
                        }
                        lock (_lock)
                        {
                            _lastName = name;
                            _lastUin = got;
                            _lastAt = JsonUtil.UnixNowDouble();
                        }
                        resultUin = got;
                        break;
                    }
                    prevRead = got;
                }
            }
            catch (Exception ex)
            {
                Logger.Error("whois", "看资料卡时出错：" + ex.Message);
                lock (_lock) { _lastError = ex.Message; }
            }
            finally
            {
                if (clicked)
                {
                    closed = CloseCards(before, 6, 150);
                    if (!seenNew && closed)
                    {
                        Thread.Sleep(200);
                        var all = Cards();
                        for (int i = 0; i < all.Count; i++)
                        {
                            if (!before.Contains(all[i]))
                            {
                                seenNew = true;
                                closed = CloseCards(before, 6, 150);
                                break;
                            }
                        }
                    }
                    if (!closed)
                        Logger.Warn("whois", "资料卡关闭重试后仍在，将由下一轮扫描继续补关");
                }
            }
        }

        public void StepOnce()
        {
            double now = JsonUtil.UnixNowDouble();
            SweepDelayed(now);

            if (_settings != null && (!_settings.GetBool("find_uin", true) || _settings.GetBool("paused", false))) return;
            if (now < _nextAt) return;
            if (_isBlocked != null)
            {
                try { if (_isBlocked()) return; }
                catch { return; }
            }

            var todo = UinTodo();
            for (int ti = 0; ti < todo.Count && !StopFlag; ti++)
            {
                TodoEntry item = todo[ti];
                string key = item.Chat + "\0" + item.Name;
                lock (_lock)
                {
                    long prevId;
                    if (_looked.TryGetValue(key, out prevId) && prevId == item.NewestId)
                        continue;
                }

                var wins = GetActiveWindowsForChat(item.Chat);
                if (wins.Count == 0) continue;

                // Prefer dedicated group window over main "QQ" panel
                wins.Sort(delegate(ActiveChatWin a, ActiveChatWin b)
                {
                    return (a.Title == "QQ").CompareTo(b.Title == "QQ");
                });
                ActiveChatWin w = wins[0];

                string matchedMsgId;
                AutomationElement span = FindAvatarInWindow(w.Hwnd, item.MsgIds, item.Name, out matchedMsgId);
                if (span == null)
                {
                    lock (_lock) { _looked[key] = item.NewestId; }
                    continue;
                }

                if (UsingQq() || Cards().Count > 0) return;

                _nextAt = now + GAP;
                bool behind = Occlusion.FullyCovered(new long[] { w.Hwnd }).Count > 0;
                var before = new HashSet<long>(Cards());
                double t0 = JsonUtil.UnixNowDouble();

                string uin;
                bool seenNew, closed;
                Press(span, w.Hwnd, matchedMsgId, item.Name, before, out uin, out seenNew, out closed);
                SetUin(item.Chat, item.Name, uin);

                lock (_lock)
                {
                    _tryCount++;
                    if (!string.IsNullOrEmpty(uin)) _foundCount++;
                    _lastError = "";
                }

                if (!seenNew || !closed)
                {
                    _cleanUntil = JsonUtil.UnixNowDouble() + DELAY_CLEAN;
                    _cleanKeep = before;
                    _cleanTarget = string.IsNullOrEmpty(uin) ? Tuple.Create(item.Chat, item.Name) : null;
                }

                Logger.Info("whois", string.Format("{0}「{1}」{2}的 QQ 号，用时 {3:F1} 秒{4}{5}",
                    !string.IsNullOrEmpty(uin) ? "认出了" : "没读到",
                    item.Chat,
                    item.Name,
                    JsonUtil.UnixNowDouble() - t0,
                    behind ? "（窗口当时被完全挡住）" : "",
                    closed ? "" : "（资料卡暂未关掉，稍后自动补关）"));
                return;
            }
        }

        public void RunLoop()
        {
            lock (_lock) { _running = true; }
            try
            {
                while (!StopFlag)
                {
                    try
                    {
                        StepOnce();
                    }
                    catch (Exception ex)
                    {
                        Logger.Error("whois", "识别群友 QQ 号出错：" + ex.Message);
                        lock (_lock) { _lastError = ex.Message; }
                    }

                    int waitTicks = _cleanUntil > 0.0 ? 3 : 15; // ~0.6s while cleaning delayed card, else ~3s
                    for (int i = 0; i < waitTicks && !StopFlag; i++)
                    {
                        if (_wakeEvent.WaitOne(200)) break;
                    }
                }
            }
            finally
            {
                lock (_lock) { _running = false; }
            }
        }
    }
}
