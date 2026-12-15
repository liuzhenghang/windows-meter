using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TaskbarMeter
{
    /// <summary>
    /// 分层窗口绘制器：把内容画进 32 位预乘 ARGB 位图，再交给 UpdateLayeredWindow。
    ///
    /// 这样才能做到"只有文字不透明、其余像素全透明"——背景不再是覆盖一层取色块，
    /// 而是真正的 per-pixel alpha 合成，任务栏的亚克力/渐变都会原样透出来。
    ///
    /// 给整块画布填 alpha=1 的底色：肉眼不可见，但分层窗口是**按 alpha 命中测试**的，
    /// 全透明的像素会把鼠标消息透传给任务栏，右键菜单和拖动就失效了。
    /// </summary>
    internal sealed class LayeredPainter : IDisposable
    {
        private readonly IntPtr _hwnd;

        private Bitmap _bitmap;
        private Graphics _graphics;
        private int _width, _height;

        private IntPtr _memDc;
        private IntPtr _dib;
        private IntPtr _dibBits;
        private IntPtr _oldBitmap;
        private byte[] _scratch;

        public LayeredPainter(IntPtr hwnd)
        {
            _hwnd = hwnd;
        }

        /// <summary>把当前内容合成到窗口上。调用前先用返回的 Graphics 画。</summary>
        public Graphics Begin(int width, int height)
        {
            if (width <= 0 || height <= 0) return null;

            if (_bitmap == null || _width != width || _height != height)
                Recreate(width, height);

            _graphics.Clear(Color.Transparent);
            // 极淡的底色，保证整块区域都能命中鼠标
            using (SolidBrush b = new SolidBrush(Color.FromArgb(1, 0, 0, 0)))
                _graphics.FillRectangle(b, 0, 0, width, height);

            _graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
            _graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            return _graphics;
        }

        /// <summary>提交到窗口。</summary>
        public void Commit(int width, int height)
        {
            if (_bitmap == null || _dib == IntPtr.Zero) return;

            BitmapData data = _bitmap.LockBits(new Rectangle(0, 0, width, height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                int bytes = width * height * 4;
                if (_scratch == null || _scratch.Length < bytes) _scratch = new byte[bytes];
                Marshal.Copy(data.Scan0, _scratch, 0, bytes);
                Marshal.Copy(_scratch, 0, _dibBits, bytes);
            }
            finally
            {
                _bitmap.UnlockBits(data);
            }

            Native.SIZE size;
            size.cx = width;
            size.cy = height;

            Native.POINT src;
            src.X = 0;
            src.Y = 0;

            Native.BLENDFUNCTION blend;
            blend.BlendOp = 0;              // AC_SRC_OVER
            blend.BlendFlags = 0;
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = 1;          // AC_SRC_ALPHA

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            try
            {
                Native.UpdateLayeredWindow(_hwnd, screenDc, IntPtr.Zero, ref size, _memDc, ref src,
                    0, ref blend, Native.ULW_ALPHA);
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void Recreate(int width, int height)
        {
            Release();

            _width = width;
            _height = height;

            _bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            float dpi = 96f;
            if (_hwnd != IntPtr.Zero)
            {
                try
                {
                    uint d = Native.GetDpiForWindow(_hwnd);
                    if (d >= 96) dpi = d;
                }
                catch { }
            }
            _bitmap.SetResolution(dpi, dpi);
            _graphics = Graphics.FromImage(_bitmap);

            Native.BITMAPINFO bmi = new Native.BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height;    // 负数 = 自上而下
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0;     // BI_RGB

            _memDc = Native.CreateCompatibleDC(IntPtr.Zero);
            _dib = Native.CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_dib != IntPtr.Zero) _oldBitmap = Native.SelectObject(_memDc, _dib);
        }

        private void Release()
        {
            if (_graphics != null) { _graphics.Dispose(); _graphics = null; }
            if (_bitmap != null) { _bitmap.Dispose(); _bitmap = null; }

            if (_memDc != IntPtr.Zero)
            {
                if (_oldBitmap != IntPtr.Zero) Native.SelectObject(_memDc, _oldBitmap);
                Native.DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
                _oldBitmap = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero)
            {
                Native.DeleteObject(_dib);
                _dib = IntPtr.Zero;
                _dibBits = IntPtr.Zero;
            }
        }

        public void Dispose()
        {
            Release();
        }
    }
}
