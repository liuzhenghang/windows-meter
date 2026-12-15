using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TaskbarMeter
{
    internal static class IconFactory
    {
        /// <summary>运行时画一个托盘图标，免得打包 .ico 资源。</summary>
        public static Icon Create()
        {
            Bitmap bmp = CreateBitmap(32);
            return Icon.FromHandle(bmp.GetHicon());
        }

        /// <summary>把同一个图标按指定像素尺寸画出来（托盘/悬浮面板共用）。</summary>
        public static Bitmap CreateBitmap(int size)
        {
            if (size < 8) size = 8;
            Bitmap bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.ScaleTransform(size / 32f, size / 32f);

                using (GraphicsPath path = Rounded(new RectangleF(1, 1, 30, 30), 8f))
                using (Brush bg = new LinearGradientBrush(new PointF(1, 1), new PointF(1, 31),
                           Color.FromArgb(0x3B, 0x8E, 0xF0), Color.FromArgb(0x21, 0x5F, 0xC4)))
                {
                    g.FillPath(bg, path);
                }

                using (Pen p = new Pen(Color.White, 2.8f))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    p.LineJoin = LineJoin.Round;

                    // 下行箭头（左）
                    g.DrawLine(p, 11f, 8f, 11f, 21f);
                    g.DrawLine(p, 7f, 17f, 11f, 22f);
                    g.DrawLine(p, 15f, 17f, 11f, 22f);

                    // 上行箭头（右）
                    g.DrawLine(p, 21f, 24f, 21f, 11f);
                    g.DrawLine(p, 17f, 15f, 21f, 10f);
                    g.DrawLine(p, 25f, 15f, 21f, 10f);
                }
            }
            return bmp;
        }

        private static GraphicsPath Rounded(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
