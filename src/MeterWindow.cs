using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TaskbarMeter
{
    /// <summary>
    /// 任务栏贴条本体。
    ///
    /// 关键实现：Win11 的任务栏是 XAML 重写的，DeskBand 已被彻底移除，
    /// 不存在“把控件塞进任务栏”的官方 API，而且 SetParent 成子窗口会被
    /// 任务栏自己的 XAML 内容盖住。可行做法是把一个无边框顶层窗口
    /// （WS_EX_TOOLWINDOW | NOACTIVATE | TOPMOST）压在任务栏上面，
    /// 位置锚定 TrayNotifyWnd 的左边界（也就是「展开三角按钮」左侧），
    /// 并每秒跟着任务栏几何走。ElevenClock / TrafficMonitor 也是这条路子。
    /// </summary>
    internal sealed class MeterWindow : Form
    {
        private const TextFormatFlags BaseFlags =
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        private readonly Settings _settings;
        private readonly Sampler _sampler;
        private readonly Timer _uiTimer = new Timer();
        private readonly Timer _watchTimer = new Timer();
        private readonly Timer _hoverTimer = new Timer();
        private readonly NotifyIcon _notify;
        private readonly InfoPopup _popup;
        private readonly ProcessNetworkMonitor _procNet;

        // 悬浮面板状态
        private int _popupKind;              // 0 无 / 1 功耗 / 2 网速
        private int _hoverPendingKind;
        private DateTime _hoverPendingAt = DateTime.MinValue;
        private DateTime _popupLeftAt = DateTime.MinValue;
        private readonly Dictionary<string, Bitmap> _procIcons =
            new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        // 命中区域（局部坐标，EnsureMetrics 里算）
        private int _hitPowerX0, _hitPowerX1, _hitNetX0, _hitNetX1;

        private Font _font;
        private Sample _sample;
        private IntPtr _hwnd;
        private bool _lightTheme;
        private DateTime _themeCheckedAt = DateTime.MinValue;

        // 布局度量（物理像素）
        private float _scale = 1f;
        private int _lineH, _padX, _padY, _gapCol, _sepW, _lineGap;
        private int _cellDown, _cellUp, _cellPower;
        private int _contentW, _contentH, _totalW, _totalH;
        private bool _twoLine;

        private int _lastX = int.MinValue, _lastY, _lastW, _lastH;

        // 拖动
        private bool _dragging;
        private int _dragStartCursorX;
        private int _dragStartOffset;

        private bool _restarted;
        private bool _overlay;
        private bool _hidden;
        private Color _bgRight = Color.Empty;
        private LayeredPainter _painter;
        private Graphics _measureG;
        private Bitmap _measureBmp;

        // 缓存：布局度量、取色结果、上一次绘制的文字签名。
        // 1 Hz 的贴条如果每帧都重算文字尺寸、每秒都做一次屏幕取色回读，
        // 在笔记本上是实打实的耗电，这里全部按需刷新。
        private bool _metricsDirty = true;
        private int _metricsTaskbarH = -1;
        private float _metricsScale = -1f;
        private float _metricsFontPt = -1f;
        private string _metricsLayout;
        private bool _metricsAcRows;
        private Color _bgLeft = Color.Empty;
        private DateTime _bgSampledAt = DateTime.MinValue;
        private string _lastSignature;
        private int _tick;

        // 基线标定
        private bool _calibrating;
        private DateTime _calibStart;
        private readonly List<double> _calibValues = new List<double>();
        private const int CalibrationSeconds = 20;

        public MeterWindow(Settings settings, Sampler sampler)
        {
            _settings = settings;
            _sampler = sampler;
            _overlay = settings.DockMode != "child";

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = new Rectangle(-10000, -10000, 1, 1);
            BackColor = Color.Black;
            Text = "TaskbarMeter";

            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint, true);

            if (_overlay) TopMost = true;

            _font = CreateFont();
            _lightTheme = IsLightTheme();

            _notify = new NotifyIcon();
            _notify.Icon = IconFactory.Create();
            _notify.Text = "任务栏功耗/网速";
            ContextMenuStrip menu = BuildMenu();
            _notify.ContextMenuStrip = menu;
            ContextMenuStrip = menu;     // 贴条本体右键也要能弹出同一个菜单
            _notify.Visible = true;

            _uiTimer.Interval = 1000;
            _uiTimer.Tick += UiTick;
            _watchTimer.Interval = 2000;
            _watchTimer.Tick += WatchTick;
            _hoverTimer.Interval = 120;
            _hoverTimer.Tick += HoverTick;

            _popup = new InfoPopup();
            _procNet = new ProcessNetworkMonitor();
            _procNet.Updated += OnProcessNetUpdated;

            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        }

        // ---------------- 生命周期 ----------------

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _hwnd = Handle;
            _painter = new LayeredPainter(_hwnd);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_ERASEBKGND)
            {
                m.Result = (IntPtr)1;
                return;
            }
            if (m.Msg == Native.WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)Native.MA_NOACTIVATE;
                return;
            }
            if (m.Msg == Native.WM_DPICHANGED)
            {
                HidePopupNow();
                _font.Dispose();
                _font = CreateFont();
                if (_measureG != null) { _measureG.Dispose(); _measureG = null; }
                if (_measureBmp != null) { _measureBmp.Dispose(); _measureBmp = null; }
                WidthCache.Clear();
                _metricsDirty = true;
                _dpiCached = 0;
                _lastW = -1;
                Relayout();
                Render();
            }
            else if (m.Msg == Native.WM_SETTINGCHANGE)
            {
                _themeCheckedAt = DateTime.MinValue;
            }
            base.WndProc(ref m);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
            _uiTimer.Stop();
            _watchTimer.Stop();
            _hoverTimer.Stop();
            HidePopupNow();
            _procNet.Updated -= OnProcessNetUpdated;
            if (_notify != null)
            {
                _notify.Visible = false;
                _notify.Dispose();
            }
            base.OnFormClosed(e);
        }

        public void StartTimers()
        {
            _uiTimer.Start();
            _watchTimer.Start();
            _hoverTimer.Start();
        }

        // ---------------- 挂到任务栏 ----------------

        public void DockToTaskbar()
        {
            IntPtr taskbar = Taskbar;
            if (taskbar == IntPtr.Zero || !Native.IsWindow(_hwnd)) return;

            if (_overlay)
            {
                // 顶层覆盖：不 SetParent（Win11 的 XAML 内容会盖住同级子窗口）
                Relayout();
                Render();
                return;
            }

            int style = Native.GetWindowLong(_hwnd, Native.GWL_STYLE);
            style &= ~Native.WS_POPUP;
            style |= Native.WS_CHILD | Native.WS_VISIBLE;
            Native.SetWindowLong(_hwnd, Native.GWL_STYLE, style);

            Native.SetParent(_hwnd, taskbar);
            Native.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);

            Relayout();
            Render();
        }

        /// <summary>重新计算位置与尺寸。1 秒一次很便宜。</summary>
        public void Relayout()
        {
            if (_hwnd == IntPtr.Zero || !Native.IsWindow(_hwnd)) return;
            IntPtr taskbar = Taskbar;
            if (taskbar == IntPtr.Zero) return;

            Native.RECT client;
            if (!Native.GetClientRect(taskbar, out client)) return;
            if (client.Width <= 20 || client.Height <= 8) return;

            EnsureMetrics(client.Height);

            int rightBoundary = ComputeRightBoundary(taskbar, client.Width);

            Native.POINT origin = new Native.POINT(0, 0);
            Native.ClientToScreen(taskbar, ref origin);

            int x, y;
            if (_overlay)
            {
                int screenRight = origin.X + rightBoundary;
                x = screenRight - _settings.GapPx - _totalW + _settings.OffsetPx;
                y = origin.Y + (client.Height - _totalH) / 2;

                int minX = origin.X + 4;
                int maxX = origin.X + client.Width - 4 - _totalW;
                if (maxX < minX) maxX = minX;
                if (x < minX) x = minX;
                if (x > maxX) x = maxX;
                if (y < origin.Y + 2) y = origin.Y + 2;
                if (y + _totalH > origin.Y + client.Height - 2) y = origin.Y + client.Height - 2 - _totalH;
            }
            else
            {
                x = rightBoundary - _settings.GapPx - _totalW + _settings.OffsetPx;
                y = (client.Height - _totalH) / 2;
                int maxX2 = client.Width - 4 - _totalW;
                if (maxX2 < 4) maxX2 = 4;
                if (x < 4) x = 4;
                if (x > maxX2) x = maxX2;
                if (y < 2) y = 2;
                if (y + _totalH > client.Height - 2) y = Math.Max(2, client.Height - 2 - _totalH);
            }

            UpdateVisibility();

            if (x == _lastX && y == _lastY && _totalW == _lastW && _totalH == _lastH)
            {
                // 位置没变时：被盖住了立刻顶回来；否则每 5 秒补一次
                // （Win11 任务栏自己会周期性重新置顶，完全不顶会偶尔被压下去）
                if (_overlay && (Native.GetWindow(_hwnd, Native.GW_HWNDPREV) != IntPtr.Zero || (_tick % 5) == 0))
                {
                    Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                }
                return;
            }
            _lastX = x;
            _lastY = y;
            _lastW = _totalW;
            _lastH = _totalH;
            _bgSampledAt = DateTime.MinValue;   // 位置变了，底色要重新取

            Native.SetWindowPos(_hwnd, _overlay ? Native.HWND_TOPMOST : IntPtr.Zero, x, y, _totalW, _totalH,
                Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            Render();   // 尺寸变了，分层表面要重画
        }

        /// <summary>锚点：TrayNotifyWnd 左边界（= 展开三角按钮左侧）。取不到就按右边缘留白兜底。</summary>
        private int ComputeRightBoundary(IntPtr taskbar, int taskbarWidth)
        {
            IntPtr notify = NotifyArea(taskbar);
            Native.RECT nr;
            if (notify != IntPtr.Zero && Native.GetWindowRect(notify, out nr) && nr.Width > 4)
            {
                Native.POINT pt = new Native.POINT(nr.Left, nr.Top);
                if (Native.ScreenToClient(taskbar, ref pt))
                    return pt.X;
            }
            return taskbarWidth - (int)Math.Round(300 * _scale);
        }

        /// <summary>
        /// 覆盖层模式要自己判断该不该露面：
        /// 任务栏自动隐藏（整个被推出屏幕）或前台是全屏应用时，藏起来。
        /// </summary>
        private DateTime _visCheckedAt = DateTime.MinValue;
        private int _showVotes;

        private void UpdateVisibility()
        {
            if (!_overlay || _hwnd == IntPtr.Zero) return;

            // 判断本身只有几个 syscall，1 秒一次足够
            if (DateTime.UtcNow - _visCheckedAt < TimeSpan.FromSeconds(1)) return;
            _visCheckedAt = DateTime.UtcNow;

            // 把"为什么藏"记下来：以后复现时能直接看出是哪条判断误触发
            string reason = null;
            if (IsTaskbarMostlyOffscreen())
            {
                reason = "taskbar-offscreen";
            }
            else
            {
                IntPtr fg = Native.GetForegroundWindow();
                if (IsFullscreenForeground())
                    reason = "fullscreen class=" + Native.ClassNameOf(fg) + " fg=0x" + fg.ToString("X");
            }

            bool hideNow = reason != null;
            if (!hideNow) _showVotes = Math.Min(_showVotes + 1, 2); else _showVotes = 0;

            // 不对称迟滞：被遮住立刻藏；恢复要连续两次判断才显示，
            // 免得 Alt+Tab、全屏切换的那一瞬间把贴条闪一下。
            bool hide = _hidden ? (hideNow || _showVotes < 2) : hideNow;

            if (hide == _hidden) return;
            _hidden = hide;
            Native.ShowWindow(_hwnd, hide ? Native.SW_HIDE : Native.SW_SHOWNOACTIVATE);
            if (hide) HidePopupNow();
            // 只在"藏"的时候记一笔：这是排查"贴条怎么不见了"的唯一线索
            if (hide) Log.Write("visibility -> hidden (" + reason + ")");
        }

        private bool IsTaskbarMostlyOffscreen()
        {
            IntPtr taskbar = Taskbar;
            if (taskbar == IntPtr.Zero) return true;

            Native.RECT tr;
            if (!Native.GetWindowRect(taskbar, out tr)) return true;

            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            IntPtr mon = Native.MonitorFromWindow(taskbar, Native.MONITOR_DEFAULTTONEAREST);
            if (!Native.GetMonitorInfo(mon, ref mi)) return false;

            Native.RECT m = mi.rcMonitor;
            long visibleW = Math.Min(tr.Right, m.Right) - Math.Max(tr.Left, m.Left);
            long visibleH = Math.Min(tr.Bottom, m.Bottom) - Math.Max(tr.Top, m.Top);
            if (visibleW < 0) visibleW = 0;
            if (visibleH < 0) visibleH = 0;

            long total = (long)Math.Max(1, tr.Width) * Math.Max(1, tr.Height);
            return visibleW * visibleH * 100 < total * 55; // 露出不到 55% 就当它自动隐藏了
        }

        /// <summary>
        /// 前台是不是真正的全屏应用。两条信号，命中任意一条就算：
        ///   1. SHQueryUserNotificationState —— 系统文档化的"全屏应用运行中/演示模式"判断，
        ///      对独占全屏游戏、全屏视频都有效；
        ///   2. 前台窗口的 DWM 可见边界铺满整个显示器 —— 兜住那些系统没标成全屏的边框全屏程序。
        /// 注意不能用 GetWindowRect：最大化窗口的窗口矩形会含 DWM 隐形边框，铺到任务栏下面。
        /// </summary>
        private bool IsFullscreenForeground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == _hwnd) return false;
            if (IsShellSurface(Native.ClassNameOf(fg))) return false;

            int quns;
            if (Native.SHQueryUserNotificationState(out quns) == 0)
            {
                if (quns == Native.QUNS_BUSY ||
                    quns == Native.QUNS_RUNNING_D3D_FULL_SCREEN ||
                    quns == Native.QUNS_PRESENTATION_MODE)
                    return true;
            }

            Native.RECT vis;
            if (!Native.TryGetFrame(fg, out vis)) return false;

            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            IntPtr mon = Native.MonitorFromWindow(fg, Native.MONITOR_DEFAULTTONEAREST);
            if (!Native.GetMonitorInfo(mon, ref mi)) return false;

            Native.RECT m = mi.rcMonitor;
            const int tol = 2;
            return vis.Left <= m.Left + tol && vis.Top <= m.Top + tol &&
                   vis.Right >= m.Right - tol && vis.Bottom >= m.Bottom - tol;
        }

        /// <summary>桌面、任务栏、Alt+Tab/任务视图这些 shell 表面不算"全屏应用"。</summary>
        internal static bool IsShellSurface(string cls)
        {
            switch (cls)
            {
                case "Progman":
                case "WorkerW":
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "TaskSwitcherWnd":
                case "MultitaskingViewFrame":
                case "XamlExplorerHostIslandWindow":
                case "ForegroundStaging":
                case "Windows.UI.Core.CoreWindow":
                case "Windows.UI.Composition.DesktopWindowContentBridge":
                    return true;
                default:
                    return false;
            }
        }

        // ---------------- 度量 ----------------

        private Font CreateFont()
        {
            return new Font("Segoe UI", _settings.FontSizePt, FontStyle.Regular, GraphicsUnit.Point);
        }

        private int S(int v)
        {
            return (int)Math.Round(v * _scale);
        }

        /// <summary>
        /// 文字宽度：用 GDI+ 量（与绘制同一个引擎，避免 GDI 量、GDI+ 画导致的 1~2px 偏差）。
        /// 量之前必须让 Graphics 的 DPI 与窗口一致，否则按点值算出来的宽度会错。
        /// </summary>
        private Graphics MeasureGraphics()
        {
            if (_measureG != null) return _measureG;
            try
            {
                uint dpi = _dpiCached != 0 ? _dpiCached : 96;
                _measureBmp = new Bitmap(8, 8);
                _measureBmp.SetResolution(dpi, dpi);
                _measureG = Graphics.FromImage(_measureBmp);
                _measureG.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            }
            catch
            {
                _measureG = null;
            }
            return _measureG;
        }

        private int TextWidth(string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            Graphics g = MeasureGraphics();
            if (g == null) return 0;
            SizeF s = g.MeasureString(text, font, PointF.Empty, StringFormat.GenericTypographic);
            return (int)Math.Ceiling(s.Width);
        }

        private static readonly Dictionary<string, int> WidthCache = new Dictionary<string, int>();

        /// <summary>带缓存的文字宽度：1 Hz 重绘里每秒重算十几次文字尺寸并不便宜。</summary>
        private int TextWidthCached(string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int w;
            if (WidthCache.TryGetValue(text, out w)) return w;
            w = TextWidth(text, font);
            if (WidthCache.Count > 400) WidthCache.Clear();
            WidthCache[text] = w;
            return w;
        }

        private void DrawText(Graphics g, string text, int x, int y, Color color)
        {
            using (SolidBrush b = new SolidBrush(color))
                g.DrawString(text, _font, b, x, y, StringFormat.GenericTypographic);
        }

        private void DrawCentered(Graphics g, string text, int width, int height, Color color)
        {
            SizeF s = g.MeasureString(text, _font, PointF.Empty, StringFormat.GenericTypographic);
            using (SolidBrush b = new SolidBrush(color))
                g.DrawString(text, _font, b, (width - s.Width) / 2f, (height - s.Height) / 2f,
                    StringFormat.GenericTypographic);
        }

        private void EnsureMetrics(int taskbarHeight)
        {
            float scale = DpiScale();
            bool acRows = _sample != null && _sample.AcMode && _sample.BatteryRowMw.HasValue;
            if (!_metricsDirty
                && taskbarHeight == _metricsTaskbarH
                && Math.Abs(scale - _metricsScale) < 0.01f
                && _settings.FontSizePt == _metricsFontPt
                && _settings.Layout == _metricsLayout
                && acRows == _metricsAcRows)
                return;

            _metricsDirty = false;
            _metricsTaskbarH = taskbarHeight;
            _metricsScale = scale;
            _metricsFontPt = _settings.FontSizePt;
            _metricsLayout = _settings.Layout;
            _metricsAcRows = acRows;
            WidthCache.Clear();

            _scale = scale;
            _padX = S(7);
            _padY = S(3);
            _gapCol = S(12);
            _sepW = S(16);
            _lineGap = S(1);

            _lineH = (int)Math.Ceiling(_font.GetHeight(_scale * 96f));
            if (_lineH <= 0) _lineH = S(16);

            _cellDown = TextWidth("\u2193 999.9 KB/s", _font);
            _cellUp = TextWidth("\u2191 999.9 KB/s", _font);
            _cellPower = Math.Max(
                Math.Max(TextWidth("\u2248 999.9 W", _font), TextWidth("BAT +999.9 W", _font)),
                Math.Max(TextWidth("CPU 999.9 W", _font),
                    Math.Max(TextWidth("合计 ≈999.9 W", _font),
                        Math.Max(TextWidth("内存 999.9 W", _font), TextWidth("9999.9 W", _font)))));

            bool canTwoLines = taskbarHeight >= _lineH * 2 + _lineGap + S(6);
            _twoLine = _settings.Layout == "two-line" || (_settings.Layout == "auto" && canTwoLines);
            if (_settings.Layout == "one-line") _twoLine = false;
            // 接电时功耗列要两行（输入 / 电池），单行模式下临时升为双行
            if (acRows && canTwoLines) _twoLine = true;

            int powW = _settings.ShowPower ? _cellPower : 0;
            int netW = _settings.ShowNet
                ? (_twoLine ? Math.Max(_cellDown, _cellUp) : _cellUp + _gapCol + _cellDown)
                : 0;
            bool both = _settings.ShowPower && _settings.ShowNet;

            int sep = both ? _sepW : 0;

            if (_twoLine)
            {
                _contentW = powW + sep + netW;
                _contentH = Math.Max(_lineH, _lineH * 2 + _lineGap);
                if (!_settings.ShowNet) _contentH = _lineH;
            }
            else
            {
                _contentW = powW + sep + netW;
                _contentH = _lineH;
            }

            if (_contentW <= 0) _contentW = TextWidth("--", _font) * 2;

            _totalW = _contentW + _padX * 2;
            _totalH = _contentH + _padY * 2;
            if (_totalH > taskbarHeight - 4) _totalH = Math.Max(_lineH, taskbarHeight - 4);

            int sepHalf = both ? _sepW / 2 : 0;
            if (_settings.ShowPower)
            {
                _hitPowerX0 = 0;
                _hitPowerX1 = _settings.ShowNet ? _padX + powW + sepHalf : _totalW;
            }
            else
            {
                _hitPowerX0 = 0;
                _hitPowerX1 = 0;
            }
            if (_settings.ShowNet)
            {
                _hitNetX0 = _settings.ShowPower ? _padX + powW + sepHalf : 0;
                _hitNetX1 = _totalW;
            }
            else
            {
                _hitNetX0 = 0;
                _hitNetX1 = 0;
            }
        }

        private IntPtr _taskbarCache;
        private IntPtr _notifyCache;
        private IntPtr _dpiHwnd;
        private uint _dpiCached;

        /// <summary>Shell_TrayWnd 句柄缓存：每秒 FindWindow 一次没必要，失效了再找。</summary>
        private IntPtr Taskbar
        {
            get
            {
                if (_taskbarCache != IntPtr.Zero && Native.IsWindow(_taskbarCache)) return _taskbarCache;
                _taskbarCache = Native.GetTaskbar();
                _notifyCache = IntPtr.Zero;
                return _taskbarCache;
            }
        }

        /// <summary>TrayNotifyWnd 句柄缓存（锚点，每秒要读它的位置）。</summary>
        private IntPtr NotifyArea(IntPtr taskbar)
        {
            if (_notifyCache != IntPtr.Zero && Native.IsWindow(_notifyCache)) return _notifyCache;
            _notifyCache = Native.GetNotifyArea(taskbar);
            return _notifyCache;
        }

        private float DpiScale()
        {
            if (_dpiHwnd == _hwnd && _dpiCached != 0) return _dpiCached / 96f;

            uint dpi = 96;
            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    uint d = Native.GetDpiForWindow(_hwnd);
                    if (d >= 96) dpi = d;
                }
                catch { }
            }
            _dpiHwnd = _hwnd;
            _dpiCached = dpi;
            return dpi / 96f;
        }

        // ---------------- 绘制 ----------------

        /// <summary>分层窗口不走 WM_PAINT：内容由 UpdateLayeredWindow 直接合成。</summary>
        protected override void OnPaint(PaintEventArgs e)
        {
        }

        /// <summary>把当前内容重画到分层表面。所有需要刷新的地方都调它。</summary>
        private void Render()
        {
            if (_painter == null || _hwnd == IntPtr.Zero) return;
            int w = _totalW, h = _totalH;
            if (w <= 0 || h <= 0) return;
            try
            {
                Graphics g = _painter.Begin(w, h);
                if (g == null) return;
                PaintContent(g, w, h);
                _painter.Commit(w, h);
            }
            catch (Exception ex)
            {
                Log.Error("Render", ex);
            }
        }

        private void PaintContent(Graphics g, int width, int height)
        {
            Rectangle r = new Rectangle(0, 0, width, height);
            if (r.Width <= 0 || r.Height <= 0) return;

            PaintBackground(g, r);

            Color text = _lightTheme ? _settings.TextLight : _settings.TextDark;

            // 透明模式下文字直接浮在任务栏（或别的窗口）上，靠主题猜颜色会翻车：
            // 深色底 + 深色字就看不清了。这里看窗口两侧的实际像素亮度来决定用深字还是浅字。
            if (_settings.Background != "sampled" && BackdropIsDark(r))
                text = _settings.TextDark;

            // 半透明标签：分层窗口有真 alpha，直接给低不透明度就行，不用跟背景做混色
            Color dim = Color.FromArgb(150, text);

            if (_calibrating)
            {
                int remain = Math.Max(0, CalibrationSeconds - (int)(DateTime.UtcNow - _calibStart).TotalSeconds);
                DrawCentered(g, "标定中 " + remain + "s", width, height, dim);
                return;
            }

            Sample s = _sample;
            if (s == null)
            {
                DrawCentered(g, "\u2026", width, height, dim);
                return;
            }

            if (_twoLine) PaintTwoLines(g, s, text, dim);
            else PaintOneLine(g, s, text, dim);
        }

        /// <summary>两行布局：左边功耗列，右边「↑ 上行 / ↓ 下行」两行。</summary>
        private void PaintTwoLines(Graphics g, Sample s, Color text, Color dim)
        {
            int x = _padX;

            if (_settings.ShowPower)
            {
                PaintPowerColumn(g, x, _cellPower, _padY, s, text, dim);
                x += _cellPower;
            }

            if (_settings.ShowPower && _settings.ShowNet)
            {
                int sepX = x + _sepW / 2;
                int top = _padY + (_contentH - (_lineH * 2 + _lineGap)) / 2;
                DrawDivider(g, sepX, top, _lineH * 2 + _lineGap, text);
                x += _sepW;
            }

            if (_settings.ShowNet)
            {
                int w = Math.Max(_cellDown, _cellUp);
                int top = _padY + (_contentH - (_lineH * 2 + _lineGap)) / 2;

                DrawLabeledValue(g, x, w, top, "\u2191", Sample.FormatRate(s.UpBps),
                    _settings.UpColor, _settings.UpColor);
                DrawLabeledValue(g, x, w, top + _lineH + _lineGap, "\u2193", Sample.FormatRate(s.DownBps),
                    _settings.DownColor, _settings.DownColor);
            }
        }

        /// <summary>单行布局：功耗 │ ↑ 上行 ↓ 下行（接电两行时由双行布局接管）。</summary>
        private void PaintOneLine(Graphics g, Sample s, Color text, Color dim)
        {
            int x = _padX;

            if (_settings.ShowPower)
            {
                string value;
                string label = null;
                if (s.Settling)
                {
                    label = s.AcMode && s.BatteryRowMw.HasValue ? "AC" : s.PowerLabel;
                    value = "\u2026";
                }
                else if (s.AcMode && s.BatteryRowMw.HasValue)
                {
                    label = "AC";
                    value = s.InputMw.HasValue
                        ? (s.InputEstimated ? "\u2248" : "") + (s.InputMw.Value / 1000.0).ToString("0.0") + " W"
                        : "--";
                }
                else
                {
                    label = s.PowerLabel;
                    value = !s.TotalMw.HasValue
                        ? "--"
                        : (s.Estimated ? "\u2248" : "") + (s.TotalMw.Value / 1000.0).ToString("0.0") + " W";
                }
                DrawLabeledValue(g, x, _cellPower, _padY, label, value,
                    s.Settling ? dim : PowerValueColor(s, text), dim);
                x += _cellPower;
            }

            if (_settings.ShowPower && _settings.ShowNet)
            {
                DrawDivider(g, x + _sepW / 2, _padY + S(3), _lineH - S(6), text);
                x += _sepW;
            }

            if (_settings.ShowNet)
            {
                DrawLabeledValue(g, x, _cellUp, _padY, "\u2191", Sample.FormatRate(s.UpBps),
                    _settings.UpColor, _settings.UpColor);
                x += _cellUp + _gapCol;
                DrawLabeledValue(g, x, _cellDown, _padY, "\u2193", Sample.FormatRate(s.DownBps),
                    _settings.DownColor, _settings.DownColor);
            }
        }

        /// <summary>
        /// 功耗列。
        /// 离电：单行「整机功率」，跟随主题文字色（浅色主题即黑字），无标签。
        /// 接电：两行——上层适配器输入功率，下层电池充放电功率（充电绿、放电红）。
        /// </summary>
        private void PaintPowerColumn(Graphics g, int x, int w, int topY, Sample s, Color text, Color dim)
        {
            if (s.AcMode && s.BatteryRowMw.HasValue)
            {
                if (s.Settling)
                {
                    // 刚插拔电源：电池功率还是切换前的缓存值，宁可不显示也不显示错的
                    DrawLabeledValue(g, x, w, topY, "AC", "\u2026", dim, dim);
                    DrawLabeledValue(g, x, w, topY + _lineH + _lineGap, "BAT", "\u2026", dim, dim);
                    return;
                }

                string input = s.InputMw.HasValue
                    ? (s.InputEstimated ? "\u2248" : "") + (s.InputMw.Value / 1000.0).ToString("0.0") + " W"
                    : "--";
                DrawLabeledValue(g, x, w, topY, "AC", input, PowerValueColor(s, text), dim);

                bool charging = s.BatteryCharging;
                string bat = (charging ? "+" : "\u2212") + (s.BatteryRowMw.Value / 1000.0).ToString("0.0") + " W";
                Color bc = charging ? _settings.BatteryChargeColor : _settings.BatteryDischargeColor;
                DrawLabeledValue(g, x, w, topY + _lineH + _lineGap, "BAT", bat, bc, dim);
                return;
            }

            if (s.Settling)
            {
                int ys = topY + (_contentH - _lineH) / 2;
                DrawLabeledValue(g, x, w, ys, s.PowerLabel, "\u2026", dim, dim);
                return;
            }

            string value = !s.TotalMw.HasValue
                ? "--"
                : (s.Estimated ? "\u2248" : "") + (s.TotalMw.Value / 1000.0).ToString("0.0") + " W";
            int y = topY + (_contentH - _lineH) / 2;
            DrawLabeledValue(g, x, w, y, s.PowerLabel, value, PowerValueColor(s, text), dim);
        }

        private Color PowerValueColor(Sample s, Color text)
        {
            if (!s.TotalMw.HasValue || _settings.PowerColorMode != "level") return text;
            double watts = s.TotalMw.Value / 1000.0;
            if (watts >= _settings.PowerHighW) return _settings.PowerHigh;
            if (watts >= _settings.PowerMidW) return _settings.PowerMid;
            return _settings.PowerLow;
        }

        private void DrawDivider(Graphics g, int x, int y, int h, Color text)
        {
            if (h <= 2) return;
            using (Pen p = new Pen(Color.FromArgb(70, text), 1f))
                g.DrawLine(p, x, y, x, y + h);
        }

        /// <summary>「可选标签 + 数值」作为一组整体右对齐画在 [x, x+w] 里。</summary>
        private void DrawLabeledValue(Graphics g, int x, int w, int y, string label, string value,
            Color valueColor, Color labelColor)
        {
            if (w <= 0) return;
            int gap = S(4);
            int lw = string.IsNullOrEmpty(label) ? 0 : TextWidthCached(label, _font);
            int vw = TextWidthCached(value, _font);
            int total = lw + (lw > 0 ? gap : 0) + vw;
            int start = x + w - total;
            if (start < x) start = x;

            if (lw > 0)
            {
                DrawText(g, label, start, y, labelColor);
                start += lw + gap;
            }
            DrawText(g, value, start, y, valueColor);
        }

        private bool _backdropDark;
        private DateTime _backdropCheckedAt = DateTime.MinValue;

        /// <summary>背景是不是偏暗（5 秒判一次，取样点在窗口左右两侧，不读自己）。</summary>
        private bool BackdropIsDark(Rectangle r)
        {
            if (DateTime.UtcNow - _backdropCheckedAt < TimeSpan.FromSeconds(5)) return _backdropDark;
            _backdropCheckedAt = DateTime.UtcNow;

            Color left, right;
            if (!TrySampleTaskbar(r, out left, out right)) return _backdropDark;

            int lum1 = (left.R * 299 + left.G * 587 + left.B * 114) / 1000;
            int lum2 = (right.R * 299 + right.G * 587 + right.B * 114) / 1000;
            _backdropDark = (lum1 + lum2) / 2 < 128;
            return _backdropDark;
        }

        private void PaintBackground(Graphics g, Rectangle r)
        {
            // 默认透明：什么都不画，任务栏的亚克力/渐变原样透出来
            if (_settings.Background != "sampled") return;

            // 取色是唯一会"读屏幕"的操作（DWM 回读，最贵），5 秒刷一次足够，
            // 位置变化/主题变化时由 Relayout 置脏立即重取。
            bool stale = _bgLeft == Color.Empty ||
                         (DateTime.UtcNow - _bgSampledAt).TotalSeconds >= 5;
            if (stale)
            {
                Color l, rr;
                if (TrySampleTaskbar(r, out l, out rr))
                {
                    _bgLeft = l;
                    _bgRight = rr;
                }
                else
                {
                    Color c = _lightTheme ? Color.FromArgb(0xF3, 0xF3, 0xF3) : Color.FromArgb(0x20, 0x20, 0x20);
                    _bgLeft = c;
                    _bgRight = c;
                }
                _bgSampledAt = DateTime.UtcNow;
            }

            // 两侧颜色几乎一致时用纯色填充：省掉每秒一次 LinearGradientBrush 的构造与渐变计算
            int dr = Math.Abs(_bgLeft.R - _bgRight.R);
            int dg = Math.Abs(_bgLeft.G - _bgRight.G);
            int db = Math.Abs(_bgLeft.B - _bgRight.B);
            if (dr + dg + db <= 3)
            {
                using (Brush b = new SolidBrush(_bgRight)) g.FillRectangle(b, r);
            }
            else
            {
                using (Brush b = new LinearGradientBrush(
                           new Rectangle(r.X, r.Y, r.Width, r.Height), _bgLeft, _bgRight, LinearGradientMode.Horizontal))
                    g.FillRectangle(b, r);
            }
        }

        /// <summary>
        /// 从任务栏上"我们窗口左右两侧"各取几点像素，用真实颜色铺底，
        /// 让贴条和任务栏之间看不出接缝（壁纸/主题变化时会自动跟着变）。
        /// </summary>
        private bool TrySampleTaskbar(Rectangle r, out Color left, out Color right)
        {
            left = Color.Empty;
            right = Color.Empty;
            if (_hwnd == IntPtr.Zero) return false;

            Native.POINT origin = new Native.POINT(0, 0);
            if (!Native.ClientToScreen(_hwnd, ref origin)) return false;

            Rectangle screen = SystemInformation.VirtualScreen;
            int y = origin.Y + r.Height / 2;
            if (y < screen.Top || y >= screen.Bottom) return false;

            int gap = Math.Max(3, S(5));
            int edge = Math.Max(2, S(2));
            int x0 = origin.X - gap;
            int x1 = origin.X + r.Width + gap;
            if (x0 < screen.Left) x0 = screen.Left;
            if (x1 > screen.Right - 1) x1 = screen.Right - 1;
            int width = x1 - x0 + 1;
            if (width < edge * 2 + 2) return false;

            try
            {
                using (Bitmap strip = new Bitmap(width, 1, PixelFormat.Format32bppArgb))
                using (Graphics g = Graphics.FromImage(strip))
                {
                    g.CopyFromScreen(x0, y, 0, 0, strip.Size, CopyPixelOperation.SourceCopy);
                    left = Average(strip, 0, edge);
                    right = Average(strip, width - edge, edge);
                }
                return left != Color.Empty && right != Color.Empty;
            }
            catch
            {
                return false;
            }
        }

        private static Color Average(Bitmap strip, int xStart, int count)
        {
            int r = 0, g = 0, b = 0, n = 0;
            for (int i = 0; i < count; i++)
            {
                int x = xStart + i;
                if (x < 0 || x >= strip.Width) continue;
                Color c = strip.GetPixel(x, 0);
                r += c.R;
                g += c.G;
                b += c.B;
                n++;
            }
            if (n == 0) return Color.Empty;
            return Color.FromArgb(r / n, g / n, b / n);
        }

        private static Color Blend(Color a, Color b, float amountOfA)
        {
            if (b == Color.Empty) b = a;
            float k = Math.Max(0f, Math.Min(1f, amountOfA));
            return Color.FromArgb(
                (int)(a.R * k + b.R * (1 - k)),
                (int)(a.G * k + b.G * (1 - k)),
                (int)(a.B * k + b.B * (1 - k)));
        }

        // ---------------- 采样回调 ----------------

        public void OnSample(object sender, Sample sample)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    _sample = sample;

                    // 只有画面内容真的变了才重绘；网速没变化时一秒一次的全窗口重绘纯属浪费
                    string sig = Signature(sample);
                    bool changed = sig != _lastSignature;
                    _lastSignature = sig;

                    if (_calibrating) CollectCalibration(sample);
                    if (_popup.Visible && _popupKind == 1)
                    {
                        try { _popup.UpdateContent(BuildPowerContent()); }
                        catch (Exception ex) { Log.Error("UpdatePowerPopup", ex); }
                    }

                    if (changed || _calibrating) Render();
                });
            }
            catch (Exception ex)
            {
                Log.Error("OnSample.BeginInvoke", ex);
            }
        }

        // ---------------- 悬浮面板 ----------------

        private void HoverTick(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated || _hwnd == IntPtr.Zero)
            {
                HidePopupNow();
                return;
            }
            if (_dragging || _calibrating || _hidden || !Native.IsWindowVisible(_hwnd) ||
                (ContextMenuStrip != null && ContextMenuStrip.Visible))
            {
                HidePopupNow();
                return;
            }

            Native.POINT pt;
            if (!Native.GetCursorPos(out pt)) return;

            int kind = 0;
            Native.POINT local = pt;
            if (Native.ScreenToClient(_hwnd, ref local) &&
                local.X >= 0 && local.Y >= 0 && local.X < _totalW && local.Y < _totalH)
            {
                kind = HitTestKind(local.X);
            }

            bool overPopup = false;
            if (kind == 0 && _popup.Visible && _popup.Handle != IntPtr.Zero)
            {
                Native.RECT pr;
                if (Native.GetWindowRect(_popup.Handle, out pr))
                    overPopup = pt.X >= pr.Left && pt.X < pr.Right && pt.Y >= pr.Top && pt.Y < pr.Bottom;
            }

            DateTime now = DateTime.UtcNow;
            if (kind != 0)
            {
                _popupLeftAt = DateTime.MinValue;
                if (_popup.Visible)
                {
                    _hoverPendingKind = kind;
                    _hoverPendingAt = now;
                    if (kind != _popupKind) ShowPopup(kind);
                }
                else
                {
                    if (kind != _hoverPendingKind)
                    {
                        _hoverPendingKind = kind;
                        _hoverPendingAt = now;
                    }
                    if ((now - _hoverPendingAt).TotalMilliseconds >= 250) ShowPopup(kind);
                }
            }
            else if (overPopup)
            {
                _hoverPendingKind = 0;
                _hoverPendingAt = DateTime.MinValue;
                _popupLeftAt = DateTime.MinValue;
            }
            else
            {
                _hoverPendingKind = 0;
                _hoverPendingAt = DateTime.MinValue;
                if (_popup.Visible)
                {
                    if (_popupLeftAt == DateTime.MinValue) _popupLeftAt = now;
                    if ((now - _popupLeftAt).TotalMilliseconds >= 300) HidePopupNow();
                }
            }
        }

        private int HitTestKind(int x)
        {
            if (_hitPowerX1 > _hitPowerX0 && x >= _hitPowerX0 && x < _hitPowerX1) return 1;
            if (_hitNetX1 > _hitNetX0 && x >= _hitNetX0 && x < _hitNetX1) return 2;
            return 0;
        }

        private Rectangle GetWidgetScreenRect()
        {
            Native.RECT r;
            if (_hwnd != IntPtr.Zero && Native.GetWindowRect(_hwnd, out r))
                return new Rectangle(r.Left, r.Top, r.Width, r.Height);
            return new Rectangle(_lastX, _lastY, _totalW, _totalH);
        }

        private void ShowPopup(int kind)
        {
            try
            {
                _popupKind = kind;
                _hoverPendingKind = kind;
                _hoverPendingAt = DateTime.UtcNow;
                _popupLeftAt = DateTime.MinValue;
                if (kind == 2) _procNet.Start();
                else _procNet.Stop();
                PopupContent content = kind == 2 ? BuildNetContent() : BuildPowerContent();
                _popup.ShowContent(content, GetWidgetScreenRect(), _scale);
            }
            catch (Exception ex)
            {
                Log.Error("ShowPopup", ex);
                _popupKind = 0;
                _hoverPendingKind = 0;
                if (_procNet != null) _procNet.Stop();
                if (_popup != null) _popup.HideNow();
            }
        }

        private void HidePopupNow()
        {
            _hoverPendingKind = 0;
            _hoverPendingAt = DateTime.MinValue;
            _popupLeftAt = DateTime.MinValue;
            if (_popupKind != 0)
            {
                _popupKind = 0;
                if (_procNet != null) _procNet.Stop();
            }
            if (_popup != null && _popup.Visible) _popup.HideNow();
        }

        private void OnProcessNetUpdated(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (IsDisposed || _popup == null || !_popup.Visible || _popupKind != 2) return;
                    try { _popup.UpdateContent(BuildNetContent()); }
                    catch (Exception ex) { Log.Error("UpdateNetPopup", ex); }
                });
            }
            catch { }
        }

        private PopupContent BuildNetContent()
        {
            PopupContent c = new PopupContent();
            c.Title = "TaskbarMeter";

            if (!_procNet.Supported)
            {
                PopupSection unsupported = new PopupSection();
                unsupported.Title = "实时网速";
                unsupported.EmptyText = "逐进程网速需要 Windows 11 24H2 或更高版本";
                c.Sections.Add(unsupported);
                return c;
            }

            string empty = _procNet.Ready ? "当前没有网络活动" : "正在统计…";

            PopupSection up = new PopupSection();
            up.Title = "实时上传";
            up.EmptyText = empty;
            List<ProcessNetworkMonitor.Entry> ups = _procNet.TopUp;
            for (int i = 0; i < ups.Count; i++)
            {
                ProcessNetworkMonitor.Entry e = ups[i];
                PopupRow row = new PopupRow();
                row.Text = e.Name;
                row.Icon = GetProcessIcon(e.Path);
                row.Value = "\u2191 " + Sample.FormatRate(e.UpBps);
                row.ValueColor = _settings.UpColor;
                up.Rows.Add(row);
            }
            c.Sections.Add(up);

            PopupSection down = new PopupSection();
            down.Title = "实时下载";
            down.EmptyText = empty;
            List<ProcessNetworkMonitor.Entry> downs = _procNet.TopDown;
            for (int i = 0; i < downs.Count; i++)
            {
                ProcessNetworkMonitor.Entry e = downs[i];
                PopupRow row = new PopupRow();
                row.Text = e.Name;
                row.Icon = GetProcessIcon(e.Path);
                row.Value = "\u2193 " + Sample.FormatRate(e.DownBps);
                row.ValueColor = _settings.DownColor;
                down.Rows.Add(row);
            }
            c.Sections.Add(down);
            return c;
        }

        private PopupContent BuildPowerContent()
        {
            PopupContent c = new PopupContent();
            c.Title = "TaskbarMeter";
            Sample s = _sample;

            string heroLabel = "功耗";
            string heroValue = "--";
            string heroNote = s == null ? "正在采样…" : s.SourceText;

            if (s != null)
            {
                if (!s.HasBattery)
                {
                    if (s.PowerLabel == "AC") heroLabel = "输入总功率";
                    else if (s.PowerLabel == "CPU") heroLabel = "CPU 封装功耗";
                    else if (s.PowerLabel == "GPU") heroLabel = "GPU 功耗";
                    else if (s.PowerLabel == "合计") heroLabel = "总功耗";
                    heroValue = Sample.FormatPower(s.TotalMw, s.Estimated);
                }
                else if (s.AcMode && s.BatteryRowMw.HasValue)
                {
                    heroLabel = "电源输入";
                    heroValue = Sample.FormatPower(s.InputMw, s.InputEstimated);
                }
                else
                {
                    heroLabel = "整机功耗";
                    heroValue = Sample.FormatPower(s.TotalMw, s.Estimated);
                }
                if (s.Settling) heroNote = "供电刚切换，等待电池功率稳定…";
            }

            c.HeroLabel = heroLabel;
            c.HeroValue = heroValue;
            c.HeroNote = heroNote;

            PopupSection hw = new PopupSection();
            hw.Title = "硬件功耗";
            hw.EmptyText = "没有可用的硬件功耗读数";
            if (s != null)
            {
                for (int i = 0; i < s.PowerParts.Count; i++)
                {
                    PowerPart p = s.PowerParts[i];
                    PopupRow row = new PopupRow();
                    row.Text = p.Label;
                    row.Badge = BadgeFor(p.Kind);
                    if (p.Kind == PowerPartKind.Battery)
                    {
                        string sign = p.Charging ? "+" : (p.Discharging ? "\u2212" : "");
                        row.Value = sign + (p.Mw / 1000.0).ToString("0.0") + " W";
                        row.ValueColor = p.Charging ? _settings.BatteryChargeColor
                            : (p.Discharging ? _settings.BatteryDischargeColor : InfoPopup.ValueText);
                    }
                    else
                    {
                        string prefix = p.Kind == PowerPartKind.Baseline ? "≈" : "";
                        row.Value = prefix + (p.Mw / 1000.0).ToString("0.0") + " W";
                    }
                    hw.Rows.Add(row);
                }
            }
            c.Sections.Add(hw);
            return c;
        }

        private static PopupBadgeKind BadgeFor(PowerPartKind kind)
        {
            switch (kind)
            {
                case PowerPartKind.Cpu: return PopupBadgeKind.Cpu;
                case PowerPartKind.Gpu: return PopupBadgeKind.Gpu;
                case PowerPartKind.Dram: return PopupBadgeKind.Dram;
                case PowerPartKind.Battery: return PopupBadgeKind.Battery;
                case PowerPartKind.Platform: return PopupBadgeKind.Platform;
                default: return PopupBadgeKind.Baseline;
            }
        }

        private Image GetProcessIcon(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            Bitmap cached;
            if (_procIcons.TryGetValue(path, out cached)) return cached;
            if (_procIcons.Count > 200)
            {
                foreach (Bitmap bmp in _procIcons.Values) { if (bmp != null) bmp.Dispose(); }
                _procIcons.Clear();
            }
            Bitmap result = null;
            try
            {
                using (Icon ico = Icon.ExtractAssociatedIcon(path))
                {
                    if (ico != null) result = ico.ToBitmap();
                }
            }
            catch { }
            _procIcons[path] = result;
            return result;
        }

        private void DisposeProcessIcons()
        {
            foreach (Bitmap bmp in _procIcons.Values) { if (bmp != null) bmp.Dispose(); }
            _procIcons.Clear();
        }

        // ---------------- 基线标定 ----------------

        /// <summary>
        /// 用「电池放电功率 − CPU 封装功耗」反推本机的非 CPU 部分功耗。
        /// 拔电时电池放电功率是整机直流侧实测值，所以差值就是可信的真实基线，
        /// 插电时再拿它去补 CPU 封装功耗，才有资格叫“整机”。
        /// </summary>
        private void StartCalibration()
        {
            HidePopupNow();
            Sample s = _sample;
            if (_calibrating) return;

            if (s != null && !s.HasBattery)
            {
                MessageBox.Show(this,
                    "未检测到电池（按台式机处理），没有可以拿来做差值的电池放电功率，因此不需要标定。\r\n\r\n" +
                    "台式机会优先读整机输入功率（Power Meter）；读不到时会汇总 CPU / GPU / 内存等可读硬件功耗。",
                    "标定整机基线", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (s != null && s.AcMode)
            {
                MessageBox.Show(this,
                    "标定必须在电池供电状态下进行。\r\n\r\n" +
                    "请先拔掉电源适配器，等 3~5 秒读数稳定后再点这个菜单——\r\n" +
                    "原理是拿“电池放电功率（整机直流侧实测）”减掉“CPU 封装功耗”，\r\n" +
                    "差值就是屏幕、内存、硬盘、风扇等非 CPU 部分的真实功耗。",
                    "标定整机基线", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (s == null || !s.BatteryMw.HasValue || !s.CpuMw.HasValue)
            {
                MessageBox.Show(this,
                    "现在读不到电池放电功率或 CPU 功耗，无法标定。\r\n" +
                    "请确认在用电池供电，并且程序没有以受限权限运行。",
                    "标定整机基线", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            DialogResult ok = MessageBox.Show(this,
                "接下来 " + CalibrationSeconds + " 秒会记录「电池放电功率 − CPU 封装功耗」的中位数，作为本机的整机估算基线。\r\n\r\n" +
                "期间请保持正常负载（别跑烤机，也别让机器空载休眠），贴条上会显示标定进度。\r\n\r\n开始？",
                "标定整机基线", MessageBoxButtons.OKCancel, MessageBoxIcon.Question);
            if (ok != DialogResult.OK) return;

            _calibValues.Clear();
            _calibStart = DateTime.UtcNow;
            _calibrating = true;
            Log.Write("calibration started");
            Render();
        }

        private void CollectCalibration(Sample s)
        {
            if (!s.AcMode && s.BatteryMw.HasValue && s.CpuMw.HasValue)
                _calibValues.Add(s.BatteryMw.Value - s.CpuMw.Value);

            double elapsed = (DateTime.UtcNow - _calibStart).TotalSeconds;
            if (elapsed >= CalibrationSeconds && _calibValues.Count >= 5) FinishCalibration(true);
            else if (elapsed >= CalibrationSeconds + 15) FinishCalibration(false);
            Render();
        }

        private void FinishCalibration(bool enough)
        {
            _calibrating = false;

            if (!enough || _calibValues.Count < 5)
            {
                MessageBox.Show(this, "标定期间没有采到足够的电池数据，已取消。\r\n" +
                                      "请确认拔掉了电源，再试一次。",
                    "标定整机基线", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Render();
                return;
            }

            _calibValues.Sort();
            double median = _calibValues[_calibValues.Count / 2];
            int mw = (int)Math.Round(median);
            if (mw < 0) mw = 0;
            if (mw > 60000) mw = 60000;

            _settings.BaselineMw = mw;
            _settings.BaselineCalibrated = true;
            _settings.Save();
            Log.Write("calibration done: baseline=" + mw + " mW, samples=" + _calibValues.Count +
                      ", min=" + _calibValues[0].ToString("0") + ", max=" + _calibValues[_calibValues.Count - 1].ToString("0"));

            MessageBox.Show(this,
                "标定完成：非 CPU 部分基线 = " + (mw / 1000.0).ToString("0.0") + " W\r\n" +
                "（" + _calibValues.Count + " 个样本，范围 " +
                (_calibValues[0] / 1000.0).ToString("0.0") + " ~ " +
                (_calibValues[_calibValues.Count - 1] / 1000.0).ToString("0.0") + " W）\r\n\r\n" +
                "插电时会用「CPU 封装 + 这个基线」估算整机功耗，并显示 ≈。\r\n" +
                "换了电源方案或屏幕亮度变化较大时，建议重新标定。",
                "标定整机基线", MessageBoxButtons.OK, MessageBoxIcon.Information);

            _lastW = -1;
            Render();
        }

        private static string Signature(Sample s)
        {
            return Sample.FormatRate(s.UpBps) + "|" + Sample.FormatRate(s.DownBps) + "|" +
                   (s.AcMode ? "ac" : "bat") + "|" +
                   (s.TotalMw.HasValue ? ((long)Math.Round(s.TotalMw.Value)).ToString() : "-") + "|" +
                   (s.InputMw.HasValue ? ((long)Math.Round(s.InputMw.Value)).ToString() : "-") + "|" +
                   (s.BatteryRowMw.HasValue ? ((long)Math.Round(s.BatteryRowMw.Value)).ToString() : "-") + "|" +
                   (s.BatteryCharging ? "chg" : (s.BatteryDischarging ? "dis" : "-")) + "|" +
                   (s.Estimated ? "e" : "") + (s.InputEstimated ? "E" : "") + "|" + (s.PowerLabel ?? "-") +
                   (s.Settling ? "|S" : "");
        }

        private void UiTick(object sender, EventArgs e)
        {
            _tick++;
            // 内容稳定时也每 15 秒重绘一次：换壁纸/任务栏变色时底色要跟着更新，
            // 否则"没变化就不重绘"会让色块一直留在旧颜色上。
            if (_tick % 15 == 0 && !_calibrating)
            {
                _bgSampledAt = DateTime.MinValue;
                Render();
            }
            if (DateTime.UtcNow - _themeCheckedAt > TimeSpan.FromSeconds(5))
            {
                _themeCheckedAt = DateTime.UtcNow;
                bool light = IsLightTheme();
                if (light != _lightTheme)
                {
                    _lightTheme = light;
                    _bgSampledAt = DateTime.MinValue;
                    Render();
                }
            }
            Relayout();   // 任务栏尺寸/图标增减都会导致锚点变化
            if (_popup.Visible) _popup.UpdateAnchor(GetWidgetScreenRect());
        }

        private void WatchTick(object sender, EventArgs e)
        {
            if (_hwnd == IntPtr.Zero) return;

            IntPtr taskbar = Taskbar;
            if (taskbar == IntPtr.Zero) return;

            if (!Native.IsWindow(_hwnd))
            {
                // 任务栏被销毁（explorer 重启）时子窗口也会没：静默换一个新生
                SelfRestart();
                return;
            }
            if (!_overlay && Native.GetParent(_hwnd) != taskbar)
            {
                DockToTaskbar();
            }
        }

        private void SelfRestart()
        {
            if (_restarted) return;
            _restarted = true;
            try
            {
                Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--restart"));
            }
            catch { }
            Application.Exit();
        }

        private void OnDisplayChanged(object sender, EventArgs e)
        {
            HidePopupNow();
            _lastW = -1;
            Relayout();
            Render();
        }

        // ---------------- 交互 ----------------

        protected override void OnMouseDown(MouseEventArgs e)
        {
            HidePopupNow();
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                _dragStartCursorX = Cursor.Position.X;
                _dragStartOffset = _settings.OffsetPx;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragging)
            {
                _settings.OffsetPx = _dragStartOffset + (Cursor.Position.X - _dragStartCursorX);
                Relayout();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragging)
            {
                _dragging = false;
                _settings.Save();
            }
            base.OnMouseUp(e);
        }

        // ---------------- 菜单 ----------------

        private ToolStripMenuItem _miNet, _miPower, _miTwo, _miOne, _miAuto, _miStartup, _miOverlay, _miChild;
        private ToolStripMenuItem _miPowerAuto, _miPowerCpu, _miBgTransparent, _miBgSampled, _miCalib;

        private ContextMenuStrip BuildMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.ShowImageMargin = false;
            try { m.Font = new Font("Microsoft YaHei UI", 9f); } catch { }

            _miNet = new ToolStripMenuItem("显示网速");
            _miNet.Click += delegate { _settings.ShowNet = !_settings.ShowNet; Persist(); };
            _miPower = new ToolStripMenuItem("显示功耗");
            _miPower.Click += delegate { _settings.ShowPower = !_settings.ShowPower; Persist(); };
            m.Items.Add(_miNet);
            m.Items.Add(_miPower);
            m.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem left = new ToolStripMenuItem("左移 20 px");
            left.Click += delegate { _settings.OffsetPx -= 20; Relayout(); _settings.Save(); };
            ToolStripMenuItem right = new ToolStripMenuItem("右移 20 px");
            right.Click += delegate { _settings.OffsetPx += 20; Relayout(); _settings.Save(); };
            ToolStripMenuItem reset = new ToolStripMenuItem("恢复默认位置");
            reset.Click += delegate { _settings.OffsetPx = 0; Relayout(); _settings.Save(); };
            m.Items.Add(left);
            m.Items.Add(right);
            m.Items.Add(reset);

            ToolStripMenuItem layout = new ToolStripMenuItem("布局");
            _miAuto = new ToolStripMenuItem("自适应");
            _miOne = new ToolStripMenuItem("单行");
            _miTwo = new ToolStripMenuItem("双行");
            _miAuto.Click += delegate { SetLayout("auto"); };
            _miOne.Click += delegate { SetLayout("one-line"); };
            _miTwo.Click += delegate { SetLayout("two-line"); };
            layout.DropDownItems.Add(_miAuto);
            layout.DropDownItems.Add(_miOne);
            layout.DropDownItems.Add(_miTwo);
            m.Items.Add(layout);

            ToolStripMenuItem powerMode = new ToolStripMenuItem("功耗显示");
            _miPowerAuto = new ToolStripMenuItem("自动（标定后估算整机）");
            _miPowerCpu = new ToolStripMenuItem("仅 CPU 封装功耗");
            _miPowerAuto.Click += delegate { SetPowerMode("auto"); };
            _miPowerCpu.Click += delegate { SetPowerMode("cpu"); };
            powerMode.DropDownItems.Add(_miPowerAuto);
            powerMode.DropDownItems.Add(_miPowerCpu);
            m.Items.Add(powerMode);

            _miCalib = new ToolStripMenuItem("标定整机基线（先拔掉电源）…");
            _miCalib.Click += delegate { StartCalibration(); };
            m.Items.Add(_miCalib);

            ToolStripMenuItem bg = new ToolStripMenuItem("背景");
            _miBgTransparent = new ToolStripMenuItem("透明");
            _miBgSampled = new ToolStripMenuItem("取色（对齐任务栏）");
            _miBgTransparent.Click += delegate { SetBackground("transparent"); };
            _miBgSampled.Click += delegate { SetBackground("sampled"); };
            bg.DropDownItems.Add(_miBgTransparent);
            bg.DropDownItems.Add(_miBgSampled);
            m.Items.Add(bg);

            ToolStripMenuItem dock = new ToolStripMenuItem("挂载方式");
            _miOverlay = new ToolStripMenuItem("覆盖层（推荐，Win11）");
            _miChild = new ToolStripMenuItem("任务栏子窗口（Win10）");
            _miOverlay.Click += delegate { ApplyDockMode(true); };
            _miChild.Click += delegate { ApplyDockMode(false); };
            dock.DropDownItems.Add(_miOverlay);
            dock.DropDownItems.Add(_miChild);
            m.Items.Add(dock);

            m.Items.Add(new ToolStripSeparator());
            _miStartup = new ToolStripMenuItem("开机启动");
            _miStartup.Click += delegate { SetStartup(!IsStartupEnabled()); };
            m.Items.Add(_miStartup);

            ToolStripMenuItem about = new ToolStripMenuItem("数据来源说明…");
            about.Click += ShowAbout;
            m.Items.Add(about);

            m.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem exit = new ToolStripMenuItem("退出");
            exit.Click += delegate { Application.Exit(); };
            m.Items.Add(exit);

            m.Opening += delegate { SyncMenu(); };
            return m;
        }

        private void SetLayout(string layout)
        {
            _settings.Layout = layout;
            Persist();
        }

        private void SyncMenu()
        {
            _miNet.Checked = _settings.ShowNet;
            _miPower.Checked = _settings.ShowPower;
            _miAuto.Checked = _settings.Layout == "auto";
            _miOne.Checked = _settings.Layout == "one-line";
            _miTwo.Checked = _settings.Layout == "two-line";
            _miOverlay.Checked = _overlay;
            _miChild.Checked = !_overlay;
            _miPowerAuto.Checked = _settings.PowerMode != "cpu";
            _miPowerCpu.Checked = _settings.PowerMode == "cpu";
            bool laptop = _sample == null || _sample.HasBattery;
            _miCalib.Enabled = laptop;
            _miPowerAuto.Text = _sample == null
                ? "自动（优先整机实测）"
                : (laptop ? "自动（标定后估算整机）" : "自动（输入总功率 / 硬件合计）");
            _miBgTransparent.Checked = _settings.Background != "sampled";
            _miBgSampled.Checked = _settings.Background == "sampled";
            _miStartup.Checked = IsStartupEnabled();
        }

        private void SetBackground(string mode)
        {
            HidePopupNow();
            _settings.Background = mode;
            _settings.Save();
            if (mode == "sampled") _bgSampledAt = DateTime.MinValue;
            Render();
        }

        private void SetPowerMode(string mode)
        {
            HidePopupNow();
            _settings.PowerMode = mode;
            _settings.Save();
            _lastW = -1;
            Relayout();
            Render();
        }

        /// <summary>在覆盖层与子窗口两种挂载方式之间就地切换。</summary>
        private void ApplyDockMode(bool overlay)
        {
            if (overlay == _overlay) return;
            HidePopupNow();
            _overlay = overlay;
            _settings.DockMode = overlay ? "overlay" : "child";
            _settings.Save();

            if (_hwnd != IntPtr.Zero && Native.IsWindow(_hwnd))
            {
                if (overlay)
                {
                    Native.SetParent(_hwnd, IntPtr.Zero);
                    int style = Native.GetWindowLong(_hwnd, Native.GWL_STYLE);
                    style &= ~Native.WS_CHILD;
                    style |= Native.WS_POPUP;
                    Native.SetWindowLong(_hwnd, Native.GWL_STYLE, style);
                    Native.SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER |
                        Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }
                TopMost = overlay;
                _lastW = -1;
                _hidden = false;
                DockToTaskbar();
                Render();
            }
            Log.Write("dock mode -> " + (overlay ? "overlay" : "child"));
        }

        private void Persist()
        {
            HidePopupNow();
            _settings.Save();
            _metricsDirty = true;
            _lastW = -1;
            Relayout();
            Render();
        }

        private void ShowAbout(object sender, EventArgs e)
        {
            string extra = _sample != null ? _sample.TooltipText() : "尚未采样";
            string device = _sample == null ? "尚未采样"
                : (_sample.HasBattery ? "笔记本（检测到电池）" : "台式机（未检测到电池）");
            MessageBox.Show(this,
                "任务栏贴条：网速与整机功耗\r\n\r\n" + extra + "\r\n" +
                "当前判定：" + device + "\r\n\r\n" +
                "鼠标悬停：悬停网速看逐进程上传/下载前 10 名，\r\n" +
                "悬停功耗看各硬件功耗明细；面板可滚轮/拖动滚动。\r\n\r\n" +
                "笔记本功耗说明：\r\n" +
                "  • 不插电时读电池放电功率，是整机直流侧实测值；\r\n" +
                "  • 插电且平台有功耗计时直接读，标记为实测；\r\n" +
                "  • 插电且只有 CPU 封装功耗时，默认只显示 CPU（前缀 CPU），\r\n" +
                "    不拿猜测值冒充整机；\r\n" +
                "  • 想显示整机估算，请右键「标定整机基线」：拔掉电源后\r\n" +
                "    用电池放电功率反推非 CPU 部分，之后显示 ≈ 估算值。\r\n\r\n" +
                "台式机功耗说明：\r\n" +
                "  • 优先读平台功耗计的输入总功率（实测）；\r\n" +
                "  • 没有整机功耗计时汇总 CPU 封装 / NVIDIA GPU（NVML）/ DRAM，\r\n" +
                "    多个来源时显示合计并标 ≈，其余硬件无传感器；\r\n" +
                "  • 可在右键菜单「功耗显示」里改为只显示 CPU 封装功耗。\r\n\r\n" +
                "逐进程网速：Windows 11 24H2 起系统才提供该数据；更早版本只能看整机网速。\r\n\r\n" +
                "拖动贴条可左右微调位置；右键菜单可开关项目。",
                "TaskbarMeter", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------------- 开机启动 ----------------

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "TaskbarMeter";

        private static bool IsStartupEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    return k != null && k.GetValue(RunValue) != null;
                }
            }
            catch { return false; }
        }

        private static void SetStartup(bool enable)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (k == null) return;
                    if (enable) k.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(RunValue, false);
                }
            }
            catch { }
        }

        // ---------------- 主题 ----------------

        private static bool IsLightTheme()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                           @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", false))
                {
                    if (k != null)
                    {
                        object v = k.GetValue("SystemUsesLightTheme");
                        if (v is int) return (int)v != 0;
                    }
                }
            }
            catch { }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_font != null) { _font.Dispose(); _font = null; }
                if (_painter != null) { _painter.Dispose(); _painter = null; }
                if (_measureG != null) { _measureG.Dispose(); _measureG = null; }
                if (_measureBmp != null) { _measureBmp.Dispose(); _measureBmp = null; }
                _uiTimer.Dispose();
                _watchTimer.Dispose();
                _hoverTimer.Dispose();
                if (_procNet != null) _procNet.Dispose();
                if (_popup != null) _popup.Dispose();
                DisposeProcessIcons();
            }
            base.Dispose(disposing);
        }
    }
}
