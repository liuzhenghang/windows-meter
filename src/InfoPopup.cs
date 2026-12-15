using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace TaskbarMeter
{
    internal enum PopupBadgeKind
    {
        None,
        Cpu,
        Gpu,
        Dram,
        Battery,
        Platform,
        Baseline
    }

    internal sealed class PopupRow
    {
        public string Text = "";
        public string Value = "";
        public Color ValueColor = InfoPopup.ValueText;
        public Image Icon;
        public PopupBadgeKind Badge = PopupBadgeKind.None;
    }

    internal sealed class PopupSection
    {
        public string Title = "";
        public List<PopupRow> Rows = new List<PopupRow>();
        public string EmptyText = "";
    }

    internal sealed class PopupContent
    {
        public string Title = "TaskbarMeter";
        public string HeroLabel;
        public string HeroValue;
        public string HeroNote;
        public List<PopupSection> Sections = new List<PopupSection>();
    }

    /// <summary>
    /// 悬停提示面板：暗色圆角卡片，样式参考常见的网速监控弹窗。
    /// 自己是分层窗口（per-pixel alpha），不抢焦点、不进任务栏、不占 Alt+Tab。
    /// </summary>
    internal sealed class InfoPopup : Form
    {
        internal static readonly Color ValueText = Color.FromArgb(0xF2, 0xF2, 0xF2);
        private static readonly Color DimText = Color.FromArgb(0x9C, 0x9C, 0x9C);
        private static readonly Color Panel = Color.FromArgb(0x2B, 0x2B, 0x2B);
        private static readonly Color HeroPanel = Color.FromArgb(0x35, 0x35, 0x35);
        private static readonly Color Band = Color.FromArgb(0x3C, 0x3C, 0x3C);
        private static readonly StringFormat Fmt = StringFormat.GenericTypographic;

        private LayeredPainter _painter;
        private PopupContent _content;
        private Rectangle _anchor;
        private float _scale = 1f;

        private Font _titleFont, _heroValueFont, _heroLabelFont, _noteFont, _sectionFont, _rowFont, _emptyFont;
        private Bitmap _measureBmp;
        private Graphics _measureG;
        private Bitmap _appIcon;

        // 布局度量（物理像素）
        private int _pad, _shadow, _panelW, _panelH, _winW, _winH;
        private int _titleH, _heroH, _sectionH, _rowH, _emptyH, _gapSec, _bottomPad, _contentTop;
        private int _contentHeight, _viewHeight, _scroll;
        private bool _scrollable;
        private int _winX, _winY;
        private int _appliedX = int.MinValue, _appliedY, _appliedW, _appliedH;
        private bool _applied;

        private bool _dragScroll;
        private int _dragStartY, _dragStartScroll;

        public InfoPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Bounds = new Rectangle(-10000, -10000, 1, 1);
            BackColor = Color.Black;
            Text = "TaskbarMeterPopup";
            TopMost = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint, true);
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
                cp.ExStyle |= Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _painter = new LayeredPainter(Handle);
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
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
        }

        // ---------------- 对外接口 ----------------

        public void ShowContent(PopupContent content, Rectangle anchor, float scale)
        {
            if (IsDisposed || content == null) return;
            _content = content;
            _anchor = anchor;
            if (Math.Abs(scale - _scale) > 0.0001f)
            {
                _scale = scale;
                DisposeFonts();
            }
            EnsureFonts();
            IntPtr dummy = Handle;   // 确保句柄/绘制器已创建
            if (dummy == IntPtr.Zero) return;
            LayoutInternal(true);
            ApplyBounds();
            Render();
            if (!Visible) Visible = true;
        }

        public void UpdateContent(PopupContent content)
        {
            if (IsDisposed || content == null || !Visible) return;
            _content = content;
            LayoutInternal(false);
            ApplyBounds();
            Render();
        }

        public void UpdateAnchor(Rectangle anchor)
        {
            if (IsDisposed || !Visible || anchor == _anchor) return;
            _anchor = anchor;
            LayoutInternal(false);
            ApplyBounds();
            Render();
        }

        public void HideNow()
        {
            _dragScroll = false;
            _scroll = 0;
            if (IsDisposed) return;
            try
            {
                if (Capture) Capture = false;
                if (Visible) Visible = false;
            }
            catch { }
        }

        // ---------------- 字体与测量 ----------------

        private void EnsureFonts()
        {
            if (_titleFont != null) return;
            float s = _scale;
            try
            {
                _titleFont = new Font("Microsoft YaHei UI", 15f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                _heroValueFont = new Font("Microsoft YaHei UI", 21f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                _heroLabelFont = new Font("Microsoft YaHei UI", 10f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                _noteFont = new Font("Microsoft YaHei UI", 9.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                _sectionFont = new Font("Microsoft YaHei UI", 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                _rowFont = new Font("Microsoft YaHei UI", 12f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                _emptyFont = new Font("Microsoft YaHei UI", 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            }
            catch
            {
                // 极端情况下退回默认字体，至少还能显示
                _titleFont = new Font(FontFamily.GenericSansSerif, 15f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                _heroValueFont = new Font(FontFamily.GenericSansSerif, 21f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                _heroLabelFont = new Font(FontFamily.GenericSansSerif, 10f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                _noteFont = new Font(FontFamily.GenericSansSerif, 9.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                _sectionFont = new Font(FontFamily.GenericSansSerif, 12f * s, FontStyle.Bold, GraphicsUnit.Pixel);
                _rowFont = new Font(FontFamily.GenericSansSerif, 12f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                _emptyFont = new Font(FontFamily.GenericSansSerif, 11f * s, FontStyle.Regular, GraphicsUnit.Pixel);
            }
            _appIcon = IconFactory.CreateBitmap(S(24));
        }

        private void DisposeFonts()
        {
            DisposeFont(ref _titleFont);
            DisposeFont(ref _heroValueFont);
            DisposeFont(ref _heroLabelFont);
            DisposeFont(ref _noteFont);
            DisposeFont(ref _sectionFont);
            DisposeFont(ref _rowFont);
            DisposeFont(ref _emptyFont);
            if (_appIcon != null) { _appIcon.Dispose(); _appIcon = null; }
        }

        private static void DisposeFont(ref Font f)
        {
            if (f != null) { f.Dispose(); f = null; }
        }

        private Graphics MeasureGraphics()
        {
            if (_measureG == null)
            {
                _measureBmp = new Bitmap(8, 8);
                _measureG = Graphics.FromImage(_measureBmp);
                _measureG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            }
            return _measureG;
        }

        private float TextW(string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return MeasureGraphics().MeasureString(text, font, PointF.Empty, Fmt).Width;
        }

        private float TextH(string text, Font font)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            return MeasureGraphics().MeasureString(text, font, PointF.Empty, Fmt).Height;
        }

        private string FitText(string text, Font font, float maxWidth)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (maxWidth <= 0) return "";
            if (TextW(text, font) <= maxWidth) return text;
            string ell = "\u2026";
            int lo = 0, hi = text.Length - 1, best = 0;
            while (lo <= hi)
            {
                int mid = (lo + hi) / 2;
                string candidate = mid <= 0 ? ell : text.Substring(0, mid) + ell;
                if (TextW(candidate, font) <= maxWidth)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
            return best <= 0 ? ell : text.Substring(0, best) + ell;
        }

        private int S(float v)
        {
            return (int)Math.Round(v * _scale);
        }

        // ---------------- 布局 ----------------

        private bool HasHero
        {
            get { return !string.IsNullOrEmpty(_content.HeroValue); }
        }

        private void ComputeMetrics()
        {
            _pad = S(14);
            _shadow = S(10);
            _panelW = S(360);
            _titleH = S(36);
            _heroH = S(58);
            _sectionH = S(30);
            _rowH = S(26);
            _emptyH = S(36);
            _gapSec = S(8);
            _bottomPad = S(12);
            _contentTop = S(10) + _titleH + S(10);
        }

        private int MeasureContentHeight()
        {
            int h = 0;
            if (HasHero) h += _heroH + S(8);
            for (int i = 0; i < _content.Sections.Count; i++)
            {
                PopupSection sec = _content.Sections[i];
                h += _sectionH + S(4);
                if (sec.Rows == null || sec.Rows.Count == 0) h += _emptyH;
                else h += sec.Rows.Count * _rowH;
                if (i < _content.Sections.Count - 1) h += _gapSec;
            }
            return h;
        }

        private void LayoutInternal(bool resetScroll)
        {
            if (_content == null) return;
            ComputeMetrics();
            _contentHeight = MeasureContentHeight();

            Rectangle bounds = Screen.FromRectangle(_anchor).Bounds;
            int gap = S(8);
            int aboveSpace = _anchor.Top - bounds.Top - gap;
            int belowSpace = bounds.Bottom - _anchor.Bottom - gap;
            bool useAbove = aboveSpace >= belowSpace;
            int available = useAbove ? aboveSpace : belowSpace;

            _winW = _panelW + _shadow * 2;
            int desired = _shadow * 2 + _contentTop + _contentHeight + _bottomPad;
            int minWinH = _shadow * 2 + _contentTop + _emptyH + _bottomPad;
            // 即便屏幕足够高也不铺满：像参考样式那样给列表一个上限，超出用滚动查看
            int preferredMax = S(600);
            int maxWinH = Math.Max(minWinH, Math.Min(available, preferredMax));
            _winH = Math.Min(desired, maxWinH);
            _panelH = _winH - _shadow * 2;
            _viewHeight = Math.Max(0, _panelH - _contentTop - _bottomPad);
            _scrollable = _contentHeight > _viewHeight;

            _winX = _anchor.Left + _anchor.Width / 2 - _winW / 2;
            _winY = useAbove ? _anchor.Top - gap - _winH : _anchor.Bottom + gap;

            int minX = bounds.Left + 4;
            int maxX = bounds.Right - 4 - _winW;
            if (maxX < minX) maxX = minX;
            if (_winX < minX) _winX = minX;
            if (_winX > maxX) _winX = maxX;

            int minY = bounds.Top + 4;
            int maxY = bounds.Bottom - 4 - _winH;
            if (maxY < minY) maxY = minY;
            if (_winY < minY) _winY = minY;
            if (_winY > maxY) _winY = maxY;

            int maxScroll = Math.Max(0, _contentHeight - _viewHeight);
            if (resetScroll) _scroll = 0;
            if (_scroll > maxScroll) _scroll = maxScroll;
            if (_scroll < 0) _scroll = 0;
        }

        private void ApplyBounds()
        {
            if (Handle == IntPtr.Zero) return;
            if (_applied && _appliedX == _winX && _appliedY == _winY &&
                _appliedW == _winW && _appliedH == _winH)
                return;
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, _winX, _winY, _winW, _winH, Native.SWP_NOACTIVATE);
            _applied = true;
            _appliedX = _winX;
            _appliedY = _winY;
            _appliedW = _winW;
            _appliedH = _winH;
        }

        // ---------------- 绘制 ----------------

        private void Render()
        {
            if (_painter == null || _content == null || _winW <= 0 || _winH <= 0) return;
            try
            {
                Graphics g = _painter.Begin(_winW, _winH);
                if (g == null) return;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                PaintInternal(g);
                _painter.Commit(_winW, _winH);
            }
            catch (Exception ex)
            {
                Log.Error("InfoPopup.Render", ex);
            }
        }

        private void PaintInternal(Graphics g)
        {
            int px = _shadow, py = _shadow;
            RectangleF panel = new RectangleF(px, py, _panelW, _panelH);

            DrawShadow(g, panel);
            using (GraphicsPath path = RoundRect(panel, S(10)))
            using (SolidBrush b = new SolidBrush(Panel)) g.FillPath(b, path);
            using (GraphicsPath path = RoundRect(new RectangleF(px + 0.5f, py + 0.5f, _panelW - 1, _panelH - 1), S(10)))
            using (Pen pen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f)) g.DrawPath(pen, path);

            // 标题栏
            int iconSize = S(24);
            if (_appIcon != null)
                g.DrawImage(_appIcon, px + _pad, py + S(10) + (_titleH - iconSize) / 2, iconSize, iconSize);
            float titleH = TextH(_content.Title, _titleFont);
            DrawStr(g, _content.Title, _titleFont,
                px + _pad + iconSize + S(9),
                py + S(10) + (_titleH - titleH) / 2f,
                ValueText);

            // 内容（可滚动）
            Rectangle clip = new Rectangle(px + _pad, py + _contentTop, _panelW - 2 * _pad, _viewHeight);
            GraphicsState state = g.Save();
            g.SetClip(clip, CombineMode.Intersect);
            int y = py + _contentTop - _scroll;
            PaintBlocks(g, px + _pad, y, _panelW - 2 * _pad);
            g.Restore(state);

            if (_scrollable) DrawScrollbar(g, px, py);
        }

        private void PaintBlocks(Graphics g, int x, int y, int width)
        {
            if (HasHero)
            {
                RectangleF r = new RectangleF(x, y, width, _heroH);
                using (GraphicsPath path = RoundRect(r, S(8)))
                using (SolidBrush b = new SolidBrush(HeroPanel)) g.FillPath(b, path);

                float valueW = TextW(_content.HeroValue, _heroValueFont);
                float valueH = TextH(_content.HeroValue, _heroValueFont);
                float valueX = r.Right - S(12) - valueW;
                DrawStr(g, _content.HeroValue, _heroValueFont, valueX,
                    r.Y + (r.Height - valueH) / 2f, ValueText);

                float labelMax = Math.Max(0, valueX - S(8) - (r.X + S(12)));
                DrawStr(g, FitText(_content.HeroLabel ?? "", _heroLabelFont, labelMax), _heroLabelFont,
                    r.X + S(12), r.Y + S(8), DimText);
                DrawStr(g, FitText(_content.HeroNote ?? "", _noteFont, labelMax), _noteFont,
                    r.X + S(12), r.Y + S(30), DimText);
                y += _heroH + S(8);
            }

            for (int i = 0; i < _content.Sections.Count; i++)
            {
                PopupSection sec = _content.Sections[i];
                RectangleF band = new RectangleF(x, y, width, _sectionH);
                using (GraphicsPath path = RoundRect(band, S(6)))
                using (SolidBrush b = new SolidBrush(Band)) g.FillPath(b, path);
                DrawVCentered(g, FitText(sec.Title, _sectionFont, width - S(24)), _sectionFont,
                    new RectangleF(x + S(12), y, width - S(24), _sectionH), ValueText);
                y += _sectionH + S(4);

                if (sec.Rows == null || sec.Rows.Count == 0)
                {
                    DrawVCentered(g, FitText(sec.EmptyText ?? "", _emptyFont, width - S(16)), _emptyFont,
                        new RectangleF(x + S(8), y, width - S(16), _emptyH), DimText);
                    y += _emptyH;
                }
                else
                {
                    for (int j = 0; j < sec.Rows.Count; j++)
                    {
                        DrawRow(g, sec.Rows[j], new RectangleF(x, y, width, _rowH));
                        y += _rowH;
                    }
                }
                if (i < _content.Sections.Count - 1) y += _gapSec;
            }
        }

        private void DrawRow(Graphics g, PopupRow row, RectangleF r)
        {
            int iconSize = S(20);
            RectangleF iconRect = new RectangleF(r.X + S(8), r.Y + (r.Height - iconSize) / 2f, iconSize, iconSize);
            float textX = iconRect.Right + S(8);
            float valueW = TextW(row.Value, _rowFont);
            float valueX = r.Right - S(8) - valueW;
            float nameW = Math.Max(0, valueX - S(10) - textX);

            DrawVCentered(g, FitText(row.Text, _rowFont, nameW), _rowFont,
                new RectangleF(textX, r.Y, nameW, r.Height), ValueText);

            float vh = TextH(row.Value, _rowFont);
            DrawStr(g, row.Value, _rowFont, valueX, r.Y + (r.Height - vh) / 2f, row.ValueColor);

            if (row.Icon != null)
            {
                try { g.DrawImage(row.Icon, iconRect.X, iconRect.Y, iconRect.Width, iconRect.Height); }
                catch { }
            }
            else if (row.Badge != PopupBadgeKind.None)
            {
                DrawBadge(g, iconRect, row.Badge, row.ValueColor);
            }
            else
            {
                // 兜底：字母头像
                string letter = string.IsNullOrEmpty(row.Text) ? "?" : row.Text.Substring(0, 1).ToUpperInvariant();
                using (GraphicsPath path = RoundRect(iconRect, S(5)))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(0x55, 0x55, 0x55))) g.FillPath(b, path);
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    sf.LineAlignment = StringAlignment.Center;
                    using (SolidBrush b = new SolidBrush(ValueText))
                        g.DrawString(letter, _rowFont, b, iconRect, sf);
                }
            }
        }

        private void DrawBadge(Graphics g, RectangleF r, PopupBadgeKind kind, Color batteryColor)
        {
            Color bg;
            switch (kind)
            {
                case PopupBadgeKind.Cpu: bg = Color.FromArgb(0x3B, 0x82, 0xF6); break;
                case PopupBadgeKind.Gpu: bg = Color.FromArgb(0x8B, 0x5C, 0xF6); break;
                case PopupBadgeKind.Dram: bg = Color.FromArgb(0x14, 0xB8, 0xA6); break;
                case PopupBadgeKind.Battery: bg = batteryColor; break;
                case PopupBadgeKind.Platform: bg = Color.FromArgb(0x64, 0x74, 0x8B); break;
                default: bg = Color.FromArgb(0x6B, 0x72, 0x80); break;
            }

            using (GraphicsPath path = RoundRect(r, S(5)))
            using (SolidBrush b = new SolidBrush(bg)) g.FillPath(b, path);

            float cx = r.X + r.Width / 2f;
            float cy = r.Y + r.Height / 2f;
            float sz = r.Width * 0.52f;
            using (Pen pen = new Pen(Color.White, Math.Max(1.1f, S(1.25f))))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                switch (kind)
                {
                    case PopupBadgeKind.Cpu:
                        g.DrawRectangle(pen, cx - sz / 2, cy - sz / 2, sz, sz);
                        g.DrawRectangle(pen, cx - sz * 0.18f, cy - sz * 0.18f, sz * 0.36f, sz * 0.36f);
                        for (int i = -1; i <= 1; i += 2)
                        {
                            float o = sz * 0.25f * i;
                            g.DrawLine(pen, cx + o, cy - sz / 2 - S(2), cx + o, cy - sz / 2);
                            g.DrawLine(pen, cx + o, cy + sz / 2, cx + o, cy + sz / 2 + S(2));
                            g.DrawLine(pen, cx - sz / 2 - S(2), cy + o, cx - sz / 2, cy + o);
                            g.DrawLine(pen, cx + sz / 2, cy + o, cx + sz / 2 + S(2), cy + o);
                        }
                        break;
                    case PopupBadgeKind.Gpu:
                        g.DrawEllipse(pen, cx - sz / 2, cy - sz / 2, sz, sz);
                        using (SolidBrush b = new SolidBrush(Color.White))
                            g.FillEllipse(b, cx - sz * 0.16f, cy - sz * 0.16f, sz * 0.32f, sz * 0.32f);
                        break;
                    case PopupBadgeKind.Dram:
                        g.DrawRectangle(pen, cx - sz * 0.6f, cy - sz / 2, sz * 1.2f, sz);
                        g.DrawLine(pen, cx - sz * 0.3f, cy - sz / 2, cx - sz * 0.3f, cy + sz / 2);
                        g.DrawLine(pen, cx + sz * 0.3f, cy - sz / 2, cx + sz * 0.3f, cy + sz / 2);
                        break;
                    case PopupBadgeKind.Battery:
                        g.DrawRectangle(pen, cx - sz * 0.55f, cy - sz * 0.4f, sz * 1.0f, sz * 0.8f);
                        g.DrawLine(pen, cx + sz * 0.45f, cy - sz * 0.18f, cx + sz * 0.45f, cy + sz * 0.18f);
                        using (SolidBrush b = new SolidBrush(Color.White))
                            g.FillRectangle(b, cx - sz * 0.42f, cy - sz * 0.27f, sz * 0.5f, sz * 0.54f);
                        break;
                    case PopupBadgeKind.Platform:
                        g.DrawRectangle(pen, cx - sz * 0.55f, cy - sz * 0.45f, sz * 1.1f, sz * 0.7f);
                        g.DrawLine(pen, cx, cy + sz * 0.25f, cx, cy + sz * 0.52f);
                        g.DrawLine(pen, cx - sz * 0.32f, cy + sz * 0.52f, cx + sz * 0.32f, cy + sz * 0.52f);
                        break;
                    default:
                        g.DrawLine(pen, cx - sz * 0.45f, cy - sz * 0.32f, cx + sz * 0.45f, cy - sz * 0.32f);
                        g.DrawLine(pen, cx - sz * 0.45f, cy, cx + sz * 0.45f, cy);
                        g.DrawLine(pen, cx - sz * 0.45f, cy + sz * 0.32f, cx + sz * 0.1f, cy + sz * 0.32f);
                        break;
                }
            }
        }

        private void DrawShadow(Graphics g, RectangleF panel)
        {
            for (int i = 6; i >= 1; i--)
            {
                float inflate = S(1.3f) * i;
                RectangleF r = RectangleF.Inflate(panel, inflate, inflate);
                r.Offset(0, S(2));
                int alpha = 7 + (6 - i) * 2;
                using (GraphicsPath path = RoundRect(r, S(10) + inflate))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0)))
                    g.FillPath(b, path);
            }
        }

        private void DrawScrollbar(Graphics g, int px, int py)
        {
            int maxScroll = Math.Max(0, _contentHeight - _viewHeight);
            if (maxScroll <= 0 || _viewHeight <= 0) return;
            int trackX = px + _panelW - S(7);
            int trackY = py + _contentTop;
            int thumbH = Math.Max(S(22), (int)(_viewHeight * (double)_viewHeight / _contentHeight));
            if (thumbH > _viewHeight) thumbH = _viewHeight;
            int thumbY = trackY + (int)((_viewHeight - thumbH) * ((double)_scroll / maxScroll));
            using (GraphicsPath path = RoundRect(new RectangleF(trackX, thumbY, S(3), thumbH), S(1.5f)))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(125, 255, 255, 255)))
                g.FillPath(b, path);
        }

        private void DrawStr(Graphics g, string text, Font font, float x, float y, Color color)
        {
            if (string.IsNullOrEmpty(text)) return;
            using (SolidBrush b = new SolidBrush(color))
                g.DrawString(text, font, b, x, y, Fmt);
        }

        private void DrawVCentered(Graphics g, string text, Font font, RectangleF r, Color color)
        {
            if (string.IsNullOrEmpty(text)) return;
            float h = TextH(text, font);
            DrawStr(g, text, font, r.X, r.Y + (r.Height - h) / 2f, color);
        }

        private static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            if (radius <= 0.1f || r.Width <= 0 || r.Height <= 0)
            {
                path.AddRectangle(r);
                return path;
            }
            float d = radius * 2;
            if (d > r.Width) d = r.Width;
            if (d > r.Height) d = r.Height;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ---------------- 滚动 ----------------

        private void SetScroll(int value)
        {
            int max = Math.Max(0, _contentHeight - _viewHeight);
            if (value < 0) value = 0;
            if (value > max) value = max;
            if (value == _scroll) return;
            _scroll = value;
            Render();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && _scrollable)
            {
                _dragScroll = true;
                _dragStartY = e.Y;
                _dragStartScroll = _scroll;
                Capture = true;
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (_dragScroll)
                SetScroll(_dragStartScroll + (_dragStartY - e.Y));
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_dragScroll)
            {
                _dragScroll = false;
                Capture = false;
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (_scrollable)
                SetScroll(_scroll - (int)Math.Round(e.Delta / 120.0 * _rowH * 3));
            base.OnMouseWheel(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeFonts();
                if (_measureG != null) { _measureG.Dispose(); _measureG = null; }
                if (_measureBmp != null) { _measureBmp.Dispose(); _measureBmp = null; }
                if (_painter != null) { _painter.Dispose(); _painter = null; }
            }
            base.Dispose(disposing);
        }
    }
}
