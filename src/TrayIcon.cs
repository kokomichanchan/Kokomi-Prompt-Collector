using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace KokomiCollector
{
    public sealed class TrayIcon : IDisposable
    {
        private readonly NotifyIcon _ni;
        private readonly Icon _normalIcon;
        private readonly Icon _warnIcon;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly Action _onOpen;
        private readonly Action _onTogglePause;
        private readonly Func<bool> _isPaused;
        private readonly Action _onToggleAutoStart;
        private readonly Func<bool> _isWarn;
        private readonly Func<int> _hiddenCount;
        private readonly Action _onToggleHide;
        private readonly Func<string> _qqState;
        private readonly Action _onOpenQq;
        private readonly Action _onQuit;
        private readonly ToolStripMenuItem _pauseItem;
        private readonly ToolStripMenuItem _autoItem;
        private readonly ToolStripMenuItem _hideItem;
        private readonly ToolStripMenuItem _qqItem;
        private bool _currentWarn = false;

        public TrayIcon(
            Action onOpen,
            Func<bool> isPaused,
            Action onTogglePause,
            Action onToggleAutoStart,
            Func<bool> isWarn,
            Func<int> hiddenCount,
            Action onToggleHide,
            Func<string> qqState,
            Action onOpenQq,
            Action onQuit)
        {
            _onOpen = onOpen;
            _isPaused = isPaused;
            _onTogglePause = onTogglePause;
            _onToggleAutoStart = onToggleAutoStart;
            _isWarn = isWarn;
            _hiddenCount = hiddenCount;
            _onToggleHide = onToggleHide;
            _qqState = qqState;
            _onOpenQq = onOpenQq;
            _onQuit = onQuit;

            _normalIcon = LoadEmbeddedIcon();
            _warnIcon = MakeWarnIcon(_normalIcon);

            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("打开扣扣米提示词收集器");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { SafeRun(_onOpen); };
            menu.Items.Add(openItem);

            _pauseItem = new ToolStripMenuItem("暂停采集");
            _pauseItem.Click += delegate { SafeRun(_onTogglePause); };
            menu.Items.Add(_pauseItem);

            _hideItem = new ToolStripMenuItem("把 QQ 群窗口藏起来");
            _hideItem.Click += delegate { SafeRun(_onToggleHide); };
            menu.Items.Add(_hideItem);

            _qqItem = new ToolStripMenuItem("用「挡住也刷新」打开 QQ");
            _qqItem.Click += delegate { SafeRun(_onOpenQq); };
            menu.Items.Add(_qqItem);

            _autoItem = new ToolStripMenuItem("开机自动启动");
            _autoItem.Click += delegate { SafeRun(_onToggleAutoStart); };
            menu.Items.Add(_autoItem);

            menu.Items.Add(new ToolStripSeparator());
            var quitMenu = new ToolStripMenuItem("退出");
            var confirmQuit = new ToolStripMenuItem("确认退出");
            confirmQuit.Click += delegate { SafeRun(_onQuit); };
            quitMenu.DropDownItems.Add(confirmQuit);
            menu.Items.Add(quitMenu);

            menu.Opening += delegate
            {
                try
                {
                    _pauseItem.Checked = _isPaused != null && _isPaused();
                    _autoItem.Checked = AutoStart.IsEnabled();
                    int hc = _hiddenCount != null ? _hiddenCount() : 0;
                    _hideItem.Text = hc > 0 ? ("把藏着的 " + hc + " 个 QQ 窗口放回来") : "把 QQ 群窗口藏起来";
                    string qs = _qqState != null ? _qqState() : "ok";
                    _qqItem.Visible = (qs == "none" || qs == "std");
                    _qqItem.Text = qs == "std" ? "换一种方式打开 QQ（挡住也刷新）" : "用「挡住也刷新」打开 QQ";
                }
                catch { }
            };

            _ni = new NotifyIcon();
            _ni.Icon = _normalIcon;
            _ni.Text = "扣扣米提示词收集器（点一下打开页面）";
            _ni.ContextMenuStrip = menu;
            _ni.MouseClick += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) SafeRun(_onOpen);
            };
            _ni.Visible = true;

            _timer = new System.Windows.Forms.Timer();
            _timer.Interval = 2500;
            _timer.Tick += delegate { SyncIcon(); };
            _timer.Start();
        }

        private void SyncIcon()
        {
            try
            {
                bool w = _isWarn != null && _isWarn();
                if (w != _currentWarn)
                {
                    _currentWarn = w;
                    _ni.Icon = (w && _warnIcon != null) ? _warnIcon : _normalIcon;
                    _ni.Text = w ? "扣扣米提示词收集器（当前有标准 QQ，被挡住会停止刷新）" : "扣扣米提示词收集器（点一下打开页面）";
                }
            }
            catch { }
        }

        private static Icon LoadEmbeddedIcon()
        {
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico"))
                {
                    if (s != null) return new Icon(s, new Size(32, 32));
                }
            }
            catch { }
            return SystemIcons.Application;
        }

        private static Icon MakeWarnIcon(Icon src)
        {
            try
            {
                using (Bitmap bmp = src.ToBitmap())
                {
                    int w = bmp.Width, h = bmp.Height;
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        int d = Math.Max(8, (int)Math.Round(Math.Min(w, h) * 0.44));
                        int pad = Math.Max(1, (int)Math.Round(Math.Min(w, h) * 0.06));
                        int x0 = w - 1 - d, y0 = h - 1 - d;
                        using (var brBg = new SolidBrush(Color.FromArgb(255, 14, 15, 33)))
                            g.FillEllipse(brBg, Math.Max(0, x0 - pad), Math.Max(0, y0 - pad), d + pad, d + pad);
                        using (var brDot = new SolidBrush(Color.FromArgb(255, 241, 196, 15)))
                            g.FillEllipse(brDot, x0, y0, d - pad, d - pad);
                    }
                    IntPtr hIcon = bmp.GetHicon();
                    return Icon.FromHandle(hIcon);
                }
            }
            catch { return null; }
        }

        private static void SafeRun(Action a)
        {
            if (a == null) return;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try { a(); } catch (Exception ex) { Logger.Error("tray", ex.Message); }
            });
        }

        public void Dispose()
        {
            try { _timer.Stop(); _timer.Dispose(); } catch { }
            try { _ni.Visible = false; _ni.Dispose(); } catch { }
        }
    }
}
