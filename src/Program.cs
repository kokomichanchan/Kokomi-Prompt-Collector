using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace KokomiCollector
{
    public sealed class CollectorApp
    {
        public readonly string DataDir;
        public readonly AppSettings Settings;
        public readonly Store Store;
        public readonly ImageService Images;
        public readonly QqCache QqCache;
        public readonly ImageLinker Linker;
        public readonly Collector Collector;
        public readonly Whois Whois;
        public readonly AiManager Ai;
        public readonly ImgChecker ImgChecker;
        public readonly NaiManager Nai;
        public readonly QqOpen Qq;
        public readonly HideWin Hider;
        public readonly BottomScroll Bottom;
        public readonly ScreenGuard Guard;
        public readonly Updater Updater;
        public HttpServer Server;
        public TrayIcon Tray;
        public readonly double Started = JsonUtil.UnixNowDouble();
        private volatile bool _stopFlag = false;
        private long _cachedCountsVer = -1;
        private Dictionary<string, object> _cachedCounts;
        private Dictionary<string, object> _cachedStats;
        private readonly object _countsLock = new object();
        private string _portFile;

        public CollectorApp(string dataDir)
        {
            DataDir = dataDir;
            AppPaths.EnsureLayout(dataDir);
            Logger.Init(AppPaths.LogFile(dataDir));
            Settings = new AppSettings(AppPaths.SettingsFile(dataDir));
            Store = new Store(AppPaths.DbFile(dataDir));
            Images = new ImageService(Store, dataDir);
            QqCache = new QqCache(Settings);
            Linker = new ImageLinker(Store, QqCache, dataDir, Settings);
            Bottom = new BottomScroll(Settings);
            Hider = new HideWin(dataDir);
            Hider.OnBack = FlashBorder.Flash;
            Collector = new Collector(Store, OnMessage, Settings);
            Collector.Bottom = Bottom;
            Collector.IsAway = Hider.IsHidden;
            Qq = new QqOpen(Settings, Collector);
            Guard = new ScreenGuard(Settings, NeedBlackGuard);
            Whois = new Whois(Store, Settings, delegate { return Guard.IsOverlayActive(); }, Collector);
            Ai = new AiManager(Store, Settings, dataDir);
            ImgChecker = new ImgChecker(Store, Settings, Ai, Linker.VisionImage);
            Ai.ImgChecker = ImgChecker;
            Nai = new NaiManager(
                Store,
                Settings,
                dataDir,
                AskLlmForEdit,
                Ai.Available,
                Ai.DailyReached,
                Ai.HasAuthError);
            Updater = new Updater(Settings, AppPaths.AppRoot(), dataDir);
        }

        private bool NeedBlackGuard()
        {
            var c = Collector.GetStatusSnapshot();
            if (!JsonUtil.GetBool(c, "qq_running", false)) return false;
            var wins = c["windows"] as List<object>;
            return wins != null && wins.Count > 0;
        }

        private Tuple<string, string> AskLlmForEdit(string prompt, string systemPrompt, int timeoutSec, string kind)
        {
            string err;
            string txt = Ai.AskText(prompt, systemPrompt, timeoutSec, string.IsNullOrEmpty(kind) ? "edit" : kind, out err);
            return Tuple.Create(txt ?? "", err ?? "");
        }

        public bool IsBusy()
        {
            try
            {
                if (Ai != null && Ai.IsBusy()) return true;
                if (Nai != null && Nai.IsBusy()) return true;
                if (ImgChecker != null && ImgChecker.IsBusy()) return true;
            }
            catch { }
            return false;
        }

        public void OnMessage(Dictionary<string, object> m)
        {
            string text = JsonUtil.GetStr(m, "text");
            string kind = JsonUtil.GetStr(m, "kind", "text");
            DetectResult dr = Detector.Analyze(text, kind);
            int score = dr.Score;
            string replyText = JsonUtil.GetStr(m, "reply_text");
            if (score >= 10 && !string.IsNullOrEmpty(replyText) && Detector.IsAsk(replyText))
                score = Math.Min(100, score + 20);

            m["score"] = score;
            m["rule_cat"] = dr.Category;
            if (JsonUtil.GetBool(m, "is_self", false) && !Settings.GetBool("include_self", true))
                score = 0;

            int ruleAccept = Settings.GetInt("rule_accept", 60);
            int candidate = Settings.GetInt("candidate", 25);
            int offlineAccept = Settings.GetInt("offline_accept", 50);
            bool useAi = Ai.Available() && !Ai.DailyReached();

            if (score >= ruleAccept)
            {
                m["is_prompt"] = 1;
                m["judged_by"] = "rule";
                m["category"] = Detector.CAT;
                m["confidence"] = Math.Round(score / 100.0, 2);
                m["ai_state"] = useAi ? "pending" : "none";
            }
            else if (score >= candidate)
            {
                if (useAi)
                {
                    m["is_prompt"] = null;
                    m["judged_by"] = null;
                    m["ai_state"] = "pending";
                }
                else
                {
                    m["is_prompt"] = score >= offlineAccept ? 1 : 0;
                    m["judged_by"] = "rule";
                    m["category"] = Detector.CAT;
                    if (score >= offlineAccept) m["confidence"] = Math.Round(score / 100.0, 2);
                    m["ai_state"] = "none";
                }
            }
            else
            {
                m["is_prompt"] = 0;
                m["judged_by"] = "rule";
                m["ai_state"] = "none";
            }

            long rid = Store.InsertMessage(m);
            bool reused = false;
            if (rid > 0 && score >= candidate)
            {
                var same = Store.FindJudgedSameText(Store.TextHash(text), rid);
                if (same != null)
                {
                    reused = true;
                    Store.Update(rid, new Dictionary<string, object>
                    {
                        { "is_prompt", same["is_prompt"] }, { "judged_by", same["judged_by"] }, { "ai_state", "done" },
                        { "category", Detector.CAT }, { "title", same["title"] }, { "summary", same["summary"] },
                        { "tags", same["tags"] }, { "confidence", same["confidence"] }, { "images_local", same["images_local"] }
                    });
                }
            }

            if (rid > 0)
            {
                if (!reused && JsonUtil.GetStr(m, "ai_state") == "pending")
                    Ai.NotifyPending();
                if (kind == "image" || (m.ContainsKey("imgs") && m["imgs"] != null) || JsonUtil.GetInt(m, "is_prompt", 0) == 1)
                    Linker.Kick();
                if (JsonUtil.GetInt(m, "is_prompt", 0) == 1)
                {
                    Nai.Kick();
                    string sender = JsonUtil.GetStr(m, "sender");
                    string chat = JsonUtil.GetStr(m, "chat");
                    if (!JsonUtil.GetBool(m, "is_self", false) && !string.IsNullOrEmpty(sender) && !string.IsNullOrEmpty(chat))
                        Whois.QueueName(chat, sender);
                    Logger.Info("main", string.Format("捕获提示词 [{0}] {1}", chat, sender));
                }
            }
        }

        public Dictionary<string, object> HideWindows(bool on, long? hwnd)
        {
            if (!on)
            {
                int restored = Hider.Restore(hwnd);
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "restored", restored },
                    { "away", Hider.Status(CanHideNow(), Qq.Busy) }
                };
            }
            if (!CanHideNow())
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "message", "请先用「挡住也刷新」方式打开 QQ 再藏窗口，否则 QQ 会停止刷新" }
                };
            }
            HashSet<long> mainHwnds;
            var wins = Collector.GetHideCandidates(out mainHwnds);
            var res = Hider.Hide(hwnd, wins, mainHwnds);
            res["away"] = Hider.Status(CanHideNow(), Qq.Busy);
            return res;
        }

        public bool CanHideNow()
        {
            var c = Collector.GetStatusSnapshot();
            int qc = JsonUtil.GetInt(c, "qq_count", 0);
            int sc = JsonUtil.GetInt(c, "std_qq", 0);
            return qc > 0 && qc > sc;
        }

        public Dictionary<string, object> BuildStatus(string pageVer)
        {
            long vp = Store.VersionPrompts;
            long vm = Store.VersionMessages;
            Dictionary<string, object> counts, stats;
            lock (_countsLock)
            {
                if (_cachedCountsVer != vp || _cachedCounts == null)
                {
                    _cachedCounts = Store.Counts();
                    _cachedStats = Store.Stats();
                    _cachedCountsVer = vp;
                }
                counts = new Dictionary<string, object>(_cachedCounts);
                stats = new Dictionary<string, object>(_cachedStats);
            }
            counts["messages"] = Store.MsgCount;
            stats["messages"] = Store.MsgCount;

            var c = Collector.GetStatusSnapshot();
            bool paused = Settings.GetBool("paused", false);
            var renames = Store.RenameSuggestions(Collector.ActiveChatNames(paused));
            bool canHide = JsonUtil.GetInt(c, "qq_count", 0) > JsonUtil.GetInt(c, "std_qq", 0);

            return new Dictionary<string, object>
            {
                { "version", new Dictionary<string, object> { { "prompts", vp }, { "messages", vm } } },
                { "page", pageVer },
                { "counts", counts },
                { "db_size", Store.DbSize() },
                { "stats", stats },
                { "renames", renames },
                { "away", Hider.Status(canHide, Qq.Busy) },
                { "autostart", AutoStart.IsEnabled() },
                { "collector", c },
                { "ai", Ai.GetStatus() },
                { "settings", Settings.PublicCopy() },
                { "guard", Guard.GetStatus() },
                { "images", Linker.GetStatus() },
                { "nai", Nai.GetStatus() },
                { "update", Updater.Status() },
                { "now", JsonUtil.UnixNowDouble() },
                { "started", Started }
            };
        }

        public Dictionary<string, object> DecideRename(string oldChat, string newChat, bool merge)
        {
            var sugs = Store.RenameSuggestions(null);
            bool found = false;
            for (int i = 0; i < sugs.Count; i++)
                if (JsonUtil.GetStr(sugs[i], "old") == oldChat && JsonUtil.GetStr(sugs[i], "new") == newChat) { found = true; break; }
            if (!found) return new Dictionary<string, object> { { "ok", false }, { "message", "这条提示已经处理过了" } };
            if (!merge)
            {
                Store.RenameIgnore(oldChat, newChat);
                return new Dictionary<string, object> { { "ok", true } };
            }
            var r = Store.MergeChats(oldChat, newChat);
            Collector.InvalidateSeen(oldChat);
            Collector.InvalidateSeen(newChat);
            return new Dictionary<string, object> { { "ok", true }, { "moved", r.Item1 }, { "dup", r.Item2 } };
        }

        public bool TrayWarn()
        {
            var c = Collector.GetStatusSnapshot();
            if (!JsonUtil.GetBool(c, "qq_running", false) || JsonUtil.GetBool(c, "keeps_drawing", false)) return false;
            int qc = JsonUtil.GetInt(c, "qq_count", 0), sc = JsonUtil.GetInt(c, "std_qq", 0);
            if (qc > sc) return false;
            return true;
        }

        public string TrayQqState()
        {
            var c = Collector.GetStatusSnapshot();
            if (!JsonUtil.GetBool(c, "qq_running", false)) return "none";
            if (JsonUtil.GetInt(c, "std_qq", 0) > 0) return "std";
            return "ok";
        }

        public void RunAutoPurgeLoop()
        {
            for (int i = 0; i < 300 && !_stopFlag; i++) Thread.Sleep(200);
            while (!_stopFlag)
            {
                try
                {
                    int days = Settings.GetInt("auto_purge_days", 30);
                    if (days > 0)
                    {
                        int n = Store.PurgeChatter(days);
                        if (n > 0) Logger.Info("main", "定期清理 " + days + " 天前旧闲聊：" + n + " 条");
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("main", "定期清理出错：" + ex.Message);
                }
                for (int i = 0; i < 24 * 3600 * 5 && !_stopFlag; i++) Thread.Sleep(200);
            }
        }

        public void WritePortFile(int port)
        {
            _portFile = AppPaths.PortFile(DataDir);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_portFile));
                File.WriteAllText(_portFile, port.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }

        public void RequestQuit()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                Thread.Sleep(200);
                Shutdown();
                Environment.Exit(0);
            });
        }

        public void Shutdown()
        {
            if (_stopFlag) return;
            _stopFlag = true;
            Collector.StopFlag = true;
            Linker.StopFlag = true;
            Whois.StopFlag = true;
            Ai.StopFlag = true;
            ImgChecker.StopFlag = true;
            Nai.StopFlag = true;
            Hider.StopFlag = true;
            Guard.StopFlag = true;
            Updater.StopFlag = true;
            try { Hider.RestoreAll(); } catch { }
            try { Guard.Stop(); } catch { }
            try { if (Server != null) Server.Stop(); } catch { }
            try { if (Tray != null) Tray.Dispose(); } catch { }
            try { Store.Dispose(); } catch { }
            if (!string.IsNullOrEmpty(_portFile))
            {
                try { if (File.Exists(_portFile)) File.Delete(_portFile); } catch { }
            }
        }
    }

    internal static class Program
    {
        private static string GetArg(string[] args, string name)
        {
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }

        private static bool HasFlag(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
                if (args[i] == flag) return true;
            return false;
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }

        private static Thread StartBg(ThreadStart fn, string name, bool mta)
        {
            var t = new Thread(fn);
            t.Name = name;
            t.IsBackground = true;
            if (mta) t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            return t;
        }

        [STAThread]
        public static void Main(string[] args)
        {
            // Early subcommand dispatch: HideWin watchdog process
            if (args.Length >= 3 && args[0] == "--hidewin-guard")
            {
                int parentPid;
                if (int.TryParse(args[1], out parentPid))
                    HideWin.RunGuardCli(parentPid, args[2]);
                return;
            }

            string dataArg = GetArg(args, "--data");
            string dataDir = !string.IsNullOrEmpty(dataArg)
                ? Path.GetFullPath(dataArg)
                : Path.Combine(AppPaths.AppRoot(), "data");

            string portArg = GetArg(args, "--port");
            int port;
            if (!int.TryParse(portArg, out port) || port <= 0 || port >= 65536)
                port = AppSettings.ReadSavedPort(AppPaths.SettingsFile(dataDir));

            bool noBrowser = HasFlag(args, "--no-browser") || HasFlag(args, "--autostart");
            bool noCollect = HasFlag(args, "--no-collect");
            bool noTray = HasFlag(args, "--no-tray");
            bool noGuard = HasFlag(args, "--no-guard");

            bool createdNew;
            using (var mutex = new Mutex(true, "KokomiPromptCollector_SingleInstance_" + port, out createdNew))
            {
                if (!createdNew)
                {
                    if (!noBrowser) OpenUrl("http://127.0.0.1:" + port + "/");
                    return;
                }

                var app = new CollectorApp(dataDir);
                bool alreadyRunning;
                HttpServer server;
                try
                {
                    server = HttpServer.StartWithFallback(app, port, out alreadyRunning);
                }
                catch (Exception ex)
                {
                    Logger.Error("main", ex.Message);
                    return;
                }
                if (alreadyRunning || server == null)
                {
                    if (!noBrowser) OpenUrl("http://127.0.0.1:" + port + "/");
                    app.Shutdown();
                    return;
                }

                app.Server = server;
                app.WritePortFile(server.Port);
                string url = "http://127.0.0.1:" + server.Port + "/";
                Logger.Info("main", "扣扣米提示词收集器启动：" + url);

                var httpThread = StartBg(server.RunAcceptLoop, "http", false);
                StartBg(app.Ai.RunLoop, "ai", false);
                StartBg(app.Nai.RunLoop, "nai", false);
                StartBg(app.RunAutoPurgeLoop, "autopurge", false);
                StartBg(delegate { app.Updater.RunAutoUpdateLoop(server.Port, app.IsBusy, app.RequestQuit); }, "updater", false);

                if (!noCollect)
                {
                    StartBg(app.Collector.RunLoop, "collector", true);
                    StartBg(app.Linker.RunLoop, "linker", false);
                    StartBg(app.Whois.RunLoop, "whois", true);
                    StartBg(app.Hider.RunWatchLoop, "hidewatch", false);
                }
                if (!noGuard)
                {
                    StartBg(app.Guard.RunLoop, "screenguard", false);
                }

                if (!noBrowser)
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(350);
                        OpenUrl(url);
                    });
                }

                if (!noTray)
                {
                    Application.EnableVisualStyles();
                    app.Tray = new TrayIcon(
                        delegate { OpenUrl(url); },
                        delegate { return app.Settings.GetBool("paused", false); },
                        delegate
                        {
                            app.Settings.Set("paused", !app.Settings.GetBool("paused", false));
                            app.Settings.Save();
                        },
                        delegate
                        {
                            string err;
                            AutoStart.SetEnabled(!AutoStart.IsEnabled(), out err);
                        },
                        app.TrayWarn,
                        delegate { return app.Hider.HiddenCount; },
                        delegate
                        {
                            bool wantHide = app.Hider.HiddenCount == 0;
                            app.HideWindows(wantHide, null);
                        },
                        app.TrayQqState,
                        delegate { app.Qq.Open(app.TrayQqState() == "std"); },
                        delegate
                        {
                            Logger.Info("main", "从托盘图标退出");
                            app.Shutdown();
                            Application.Exit();
                        });
                    Application.Run();
                    app.Shutdown();
                }
                else
                {
                    httpThread.Join();
                    app.Shutdown();
                }
            }
        }
    }
}
