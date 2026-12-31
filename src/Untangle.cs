using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace KokomiCollector
{
    public static class Untangle
    {
        public const int VERSION = 1;
        public const int MAX_PIXELS = 4096 * 4096;

        private static int Sign(int v) { return v > 0 ? 1 : (v < 0 ? -1 : 0); }

        private static int[] GilbertCurve(int w, int h)
        {
            int[] curve = new int[w * h];
            int idx = 0;
            Action<int, int, int, int, int, int> gen = null;
            gen = delegate(int x, int y, int ax, int ay, int bx, int by)
            {
                int pw = Math.Abs(ax + ay);
                int ph = Math.Abs(bx + by);
                int dax = Sign(ax), day = Sign(ay);
                int dbx = Sign(bx), dby = Sign(by);

                if (ph == 1)
                {
                    for (int i = 0; i < pw; i++) { curve[idx++] = x + y * w; x += dax; y += day; }
                    return;
                }
                if (pw == 1)
                {
                    for (int i = 0; i < ph; i++) { curve[idx++] = x + y * w; x += dbx; y += dby; }
                    return;
                }
                int ax2 = ax >> 1, ay2 = ay >> 1;
                int bx2 = bx >> 1, by2 = by >> 1;
                int w2 = Math.Abs(ax2 + ay2);
                int h2 = Math.Abs(bx2 + by2);

                if (2 * pw > 3 * ph)
                {
                    if ((w2 & 1) != 0 && pw > 2) { ax2 += dax; ay2 += day; }
                    gen(x, y, ax2, ay2, bx, by);
                    gen(x + ax2, y + ay2, ax - ax2, ay - ay2, bx, by);
                }
                else
                {
                    if ((h2 & 1) != 0 && ph > 2) { bx2 += dbx; by2 += dby; }
                    gen(x, y, bx2, by2, ax2, ay2);
                    gen(x + bx2, y + by2, ax, ay, bx - bx2, by - by2);
                    gen(x + (ax - dax) + (bx2 - dbx), y + (ay - day) + (by2 - dby), -bx2, -by2, -(ax - ax2), -(ay - ay2));
                }
            };

            if (w >= h) gen(0, 0, w, 0, 0, h);
            else gen(0, 0, 0, h, w, 0);
            return curve;
        }

        private static byte[] Permute(byte[] px, int bpp, int[] curve, bool decode)
        {
            int n = curve.Length;
            int off = (int)(n * (Math.Sqrt(5.0) - 1.0) / 2.0 + 0.5);
            byte[] outPx = new byte[px.Length];
            if (decode)
            {
                // out[curve[k]] = in[curve[(k + off) % n]]
                for (int k = 0; k < n; k++)
                {
                    int srcIdx = curve[(k + off) % n] * bpp;
                    int dstIdx = curve[k] * bpp;
                    for (int c = 0; c < bpp; c++) outPx[dstIdx + c] = px[srcIdx + c];
                }
            }
            else
            {
                // out[curve[(k + off) % n]] = in[curve[k]]
                for (int k = 0; k < n; k++)
                {
                    int srcIdx = curve[k] * bpp;
                    int dstIdx = curve[(k + off) % n] * bpp;
                    for (int c = 0; c < bpp; c++) outPx[dstIdx + c] = px[srcIdx + c];
                }
            }
            return outPx;
        }

        private static double Roughness(byte[] px, int w, int h, int bpp)
        {
            int step = Math.Max(1, (int)Math.Sqrt((double)w * h / 1000000.0));
            long sum = 0;
            long count = 0;
            for (int y = 0; y < h - 1; y += step)
            {
                int rowOff = y * w * bpp;
                int nextRowOff = (y + 1) * w * bpp;
                for (int x = 0; x < w - 1; x += step)
                {
                    int p = rowOff + x * bpp;
                    int pr = p + bpp;
                    int pd = nextRowOff + x * bpp;
                    for (int c = 0; c < bpp; c++)
                    {
                        int v = px[p + c];
                        sum += Math.Abs(v - px[pr + c]) + Math.Abs(v - px[pd + c]);
                    }
                    count++;
                }
            }
            return count == 0 ? 0.0 : (double)sum / (2.0 * count);
        }

        private static byte[] CopyPngTextChunks(byte[] src, byte[] png)
        {
            if (src.Length < 8 || png.Length < 33) return png;
            for (int i = 0; i < 8; i++) if (src[i] != png[i]) return png;
            using (var chunks = new MemoryStream())
            {
                int p = 8;
                while (p + 12 <= src.Length)
                {
                    uint n = ((uint)src[p] << 24) | ((uint)src[p + 1] << 16) | ((uint)src[p + 2] << 8) | src[p + 3];
                    if (n > (uint)(src.Length - p - 12)) break;
                    string t = System.Text.Encoding.ASCII.GetString(src, p + 4, 4);
                    if (t == "IEND") break;
                    if (t == "tEXt" || t == "zTXt" || t == "iTXt")
                        chunks.Write(src, p, (int)(12 + n));
                    p += (int)(12 + n);
                }
                if (chunks.Length == 0) return png;
                byte[] extra = chunks.ToArray();
                byte[] merged = new byte[png.Length + extra.Length];
                Buffer.BlockCopy(png, 0, merged, 0, 33);
                Buffer.BlockCopy(extra, 0, merged, 33, extra.Length);
                Buffer.BlockCopy(png, 33, merged, 33 + extra.Length, png.Length - 33);
                return merged;
            }
        }

        public static byte[] Restore(byte[] content)
        {
            if (content == null || content.Length < 64) return null;
            try
            {
                using (var ms = new MemoryStream(content))
                using (var bmp = new Bitmap(ms))
                {
                    try
                    {
                        if (bmp.GetFrameCount(FrameDimension.Time) > 1) return null;
                    }
                    catch { }
                    int w = bmp.Width, h = bmp.Height;
                    if (w < 16 || h < 16 || (long)w * h > MAX_PIXELS) return null;

                    bool hasAlpha = (bmp.PixelFormat & PixelFormat.Alpha) != 0;
                    PixelFormat pf = hasAlpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
                    int bpp = hasAlpha ? 4 : 3;
                    byte[] px = new byte[w * h * bpp];

                    Bitmap work = bmp.PixelFormat == pf ? bmp : bmp.Clone(new Rectangle(0, 0, w, h), pf);
                    try
                    {
                        BitmapData bd = work.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, pf);
                        try
                        {
                            int rowBytes = w * bpp;
                            for (int y = 0; y < h; y++)
                                Marshal.Copy(IntPtr.Add(bd.Scan0, y * bd.Stride), px, y * rowBytes, rowBytes);
                        }
                        finally { work.UnlockBits(bd); }
                    }
                    finally { if (work != bmp) work.Dispose(); }

                    double r0 = Roughness(px, w, h, bpp);
                    if (r0 < 1.5) return null;

                    int[] curve = GilbertCurve(w, h);
                    byte[] dec = Permute(px, bpp, curve, true);
                    byte[] enc = Permute(px, bpp, curve, false);
                    double r1 = Roughness(dec, w, h, bpp);
                    double r2 = Roughness(enc, w, h, bpp);

                    byte[] chosen;
                    if (r1 < r0 * 0.85 && r1 < r2 * 0.85) chosen = dec;
                    else if (r2 < r0 * 0.85 && r2 < r1 * 0.85) chosen = enc;
                    else return null;

                    using (var outBmp = new Bitmap(w, h, pf))
                    {
                        BitmapData obd = outBmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, pf);
                        try
                        {
                            int rowBytes = w * bpp;
                            for (int y = 0; y < h; y++)
                                Marshal.Copy(chosen, y * rowBytes, IntPtr.Add(obd.Scan0, y * obd.Stride), rowBytes);
                        }
                        finally { outBmp.UnlockBits(obd); }
                        using (var outMs = new MemoryStream())
                        {
                            outBmp.Save(outMs, ImageFormat.Png);
                            return CopyPngTextChunks(content, outMs.ToArray());
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
