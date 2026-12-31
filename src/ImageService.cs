using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KokomiCollector
{
    public sealed class ImageService
    {
        public const string PREVIEW_SUB_MANUAL = "手动生成";
        public const string PREVIEW_SUB_AUTO = "自动生成";
        private const long PREVIEW_REV_CEIL = 9999999999L;
        private const long MAX_STRIP_PIXELS = 80000000L;
        private const string STRIP_PREFIX = "无参数_";

        private static readonly Regex MD5_RE = new Regex(@"^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex OLD_PV_RE = new Regex(@"^[0-9a-f]{32}(-\d{10,16})?\.png$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        public static readonly Regex PREVIEW_REV_RE = new Regex(@"^\d{10}_\d{6}_\d{6}_", RegexOptions.Compiled);
        private static readonly Regex BAD_FNAME_RE = new Regex(@"[<>:""/\\|?*\x00-\x1f]+", RegexOptions.Compiled);

        private readonly Store _store;
        private readonly string _dataDir;
        private readonly string _imgDir;
        private readonly string _plainDir;
        private readonly string _pvDir;
        private readonly string _thumbsDir;
        private readonly object _dropLock = new object();
        private readonly List<string> _dropOrder = new List<string>();
        private readonly Dictionary<string, byte[]> _dropped = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        public ImageService(Store store, string dataDir)
        {
            _store = store;
            _dataDir = dataDir;
            _imgDir = AppPaths.ImagesDir(dataDir);
            _plainDir = AppPaths.RestoredDir(dataDir);
            _pvDir = AppPaths.PreviewsDir(dataDir);
            _thumbsDir = AppPaths.ThumbsDir(dataDir);
        }

        public string SavedPath(string md5)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return null;
            md5 = md5.ToLowerInvariant();
            string[] exts = new string[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" };
            for (int i = 0; i < exts.Length; i++)
            {
                string p = Path.Combine(_imgDir, md5 + exts[i]);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        public string PlainPath(string md5)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return null;
            string p = Path.Combine(_plainDir, md5.ToLowerInvariant() + ".png");
            return File.Exists(p) ? p : null;
        }

        public string ShownPath(string md5, bool plain)
        {
            if (plain)
            {
                string pp = PlainPath(md5);
                if (!string.IsNullOrEmpty(pp)) return pp;
            }
            return SavedPath(md5);
        }

        public bool SetPlain(string md5, bool on)
        {
            if (string.IsNullOrEmpty(md5) || !MD5_RE.IsMatch(md5)) return false;
            md5 = md5.ToLowerInvariant();
            string path = on ? PlainPath(md5) : SavedPath(md5);
            var old = _store.GetImgMeta(md5);
            if (string.IsNullOrEmpty(path) || old.Mix == 0) return false;
            if (_store.SetImgMeta(md5, old.Sig, ImgMeta.HasMeta(path), on ? 1 : 2))
            {
                lock (_store.SyncRoot) { _store.VersionPrompts++; }
            }
            return true;
        }

        public string PreviewPathOf(string name)
        {
            string raw = (name ?? "").Trim().Replace('\\', '/');
            if (string.IsNullOrEmpty(raw)) return null;
            string low = raw.ToLowerInvariant();
            if (MD5_RE.IsMatch(low)) { raw = low + ".png"; low = raw; }
            if (raw.IndexOf('/') < 0)
            {
                if (!OLD_PV_RE.IsMatch(low)) return null;
                string p = Path.Combine(_pvDir, raw);
                return File.Exists(p) ? p : null;
            }
            string[] parts = raw.Split('/');
            if (parts.Length != 2 || (parts[0] != PREVIEW_SUB_MANUAL && parts[0] != PREVIEW_SUB_AUTO)) return null;
            string fn = parts[1];
            if (string.IsNullOrEmpty(fn) || !fn.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || fn == "." || fn == ".." || fn.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return null;
            string root = Path.GetFullPath(_pvDir).TrimEnd('\\') + "\\";
            string target = Path.GetFullPath(Path.Combine(_pvDir, parts[0], fn));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(target) ? target : null;
        }

        public static List<Dictionary<string, object>> PreviewItems(Dictionary<string, object> pv)
        {
            var res = new List<Dictionary<string, object>>();
            if (pv == null) return res;
            var items = JsonUtil.AsList(pv.ContainsKey("items") ? pv["items"] : null);
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    var d = items[i] as Dictionary<string, object>;
                    if (d != null && !string.IsNullOrEmpty(JsonUtil.GetStr(d, "file"))) res.Add(d);
                }
                return res;
            }
            if (!string.IsNullOrEmpty(JsonUtil.GetStr(pv, "file")))
            {
                var copy = new Dictionary<string, object>();
                foreach (var kv in pv)
                    if (kv.Key != "error" && kv.Key != "error_at" && kv.Key != "items") copy[kv.Key] = kv.Value;
                res.Add(copy);
            }
            return res;
        }

        public static Dictionary<string, object> PackPreviews(List<Dictionary<string, object>> items, string error)
        {
            var d = items != null && items.Count > 0 ? new Dictionary<string, object>(items[0]) : new Dictionary<string, object>();
            d["items"] = items ?? new List<Dictionary<string, object>>();
            if (!string.IsNullOrEmpty(error))
            {
                d["error"] = error;
                d["error_at"] = JsonUtil.UnixNow();
            }
            return d;
        }

        public static string PreviewRelPath(string rootDir, string key, bool auto, string title, long at, HashSet<string> reserved)
        {
            string sub = auto ? PREVIEW_SUB_AUTO : PREVIEW_SUB_MANUAL;
            long ts = at > 0 ? at : JsonUtil.UnixNow();
            long inv = Math.Max(0, PREVIEW_REV_CEIL - ts);
            string stamp = JsonUtil.UnixToLocal(ts).ToString("yyMMdd_HHmmss");
            string cleanKey = Regex.Replace((key ?? "").ToLowerInvariant(), @"[^0-9a-f]", "");
            string sh = cleanKey.Length >= 6 ? cleanKey.Substring(0, 6) : (cleanKey.Length > 0 ? cleanKey : "img");
            string cleanTitle = Regex.Replace(BAD_FNAME_RE.Replace(title ?? "", " "), @"\s+", " ").Trim(' ', '.');
            if (cleanTitle.Length > 28) cleanTitle = cleanTitle.Substring(0, 28).TrimEnd(' ', '.');
            string stem = string.IsNullOrEmpty(cleanTitle)
                ? string.Format("{0:D10}_{1}_{2}", inv, stamp, sh)
                : string.Format("{0:D10}_{1}_{2}_{3}", inv, stamp, cleanTitle, sh);
            for (int seq = 1; seq < 1000; seq++)
            {
                string name = seq == 1 ? (stem + ".png") : (stem + "_" + seq + ".png");
                string rel = sub + "/" + name;
                string low = rel.ToLowerInvariant();
                if (reserved != null && reserved.Contains(low)) continue;
                if (!File.Exists(Path.Combine(rootDir, sub, name)))
                {
                    if (reserved != null) reserved.Add(low);
                    return rel;
                }
            }
            string fallback = sub + "/" + stem + "_" + DateTime.UtcNow.Ticks + ".png";
            if (reserved != null) reserved.Add(fallback.ToLowerInvariant());
            return fallback;
        }

        public byte[] GetOrMakeThumb(string srcPath, string cacheKey, int size, out string contentType)
        {
            contentType = "image/jpeg";
            if (string.IsNullOrEmpty(srcPath) || !File.Exists(srcPath)) return null;
            size = Math.Max(64, Math.Min(1200, size));
            string outPath = Path.Combine(_thumbsDir, cacheKey + "_" + size + ".jpg");
            try
            {
                if (!File.Exists(outPath) || File.GetLastWriteTimeUtc(outPath) < File.GetLastWriteTimeUtc(srcPath))
                {
                    byte[] jpg = EncodeJpegThumb(srcPath, size, 85);
                    if (jpg != null)
                    {
                        Directory.CreateDirectory(_thumbsDir);
                        try { File.WriteAllBytes(outPath, jpg); } catch { }
                        return jpg;
                    }
                }
                else
                {
                    return File.ReadAllBytes(outPath);
                }
            }
            catch { }
            string ext = Path.GetExtension(srcPath).ToLowerInvariant();
            contentType = ext == ".png" ? "image/png" : ext == ".webp" ? "image/webp" : ext == ".gif" ? "image/gif" : "image/jpeg";
            return File.ReadAllBytes(srcPath);
        }

        public static byte[] EncodeJpegThumb(string srcPath, int size, int quality)
        {
            // Fast WIC thumbnail via PresentationCore (fallback to GDI+)
            try
            {
                using (var fs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    BitmapDecoder dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    BitmapFrame frame = dec.Frames[0];
                    int w = frame.PixelWidth, h = frame.PixelHeight;
                    double scale = (double)size / (size <= 240 ? Math.Min(w, h) : Math.Max(w, h));
                    BitmapSource bmpSrc = frame;
                    if (scale < 1.0)
                        bmpSrc = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
                    var enc = new JpegBitmapEncoder();
                    enc.QualityLevel = quality;
                    enc.Frames.Add(BitmapFrame.Create(bmpSrc));
                    using (var ms = new MemoryStream())
                    {
                        enc.Save(ms);
                        return ms.ToArray();
                    }
                }
            }
            catch
            {
                return EncodeJpegThumbGdi(srcPath, size, quality);
            }
        }

        public static byte[] EncodeJpegThumbMaxBox(string srcPath, int maxPx, int quality, out int outW, out int outH)
        {
            outW = 0; outH = 0;
            try
            {
                using (var src = new Bitmap(srcPath))
                {
                    int w = src.Width, h = src.Height;
                    double scale = Math.Min(1.0, (double)maxPx / Math.Max(w, h));
                    outW = Math.Max(1, (int)Math.Round(w * scale));
                    outH = Math.Max(1, (int)Math.Round(h * scale));
                    using (var dst = new Bitmap(outW, outH, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(dst))
                        {
                            g.Clear(System.Drawing.Color.White);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(src, 0, 0, outW, outH);
                        }
                        return SaveJpeg(dst, quality);
                    }
                }
            }
            catch { return null; }
        }

        private static byte[] EncodeJpegThumbGdi(string srcPath, int size, int quality)
        {
            try
            {
                using (var src = new Bitmap(srcPath))
                {
                    int w = src.Width, h = src.Height;
                    double scale = (double)size / (size <= 240 ? Math.Min(w, h) : Math.Max(w, h));
                    int nw = scale < 1.0 ? Math.Max(1, (int)Math.Round(w * scale)) : w;
                    int nh = scale < 1.0 ? Math.Max(1, (int)Math.Round(h * scale)) : h;
                    using (var dst = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                    {
                        using (var g = Graphics.FromImage(dst))
                        {
                            g.Clear(System.Drawing.Color.White);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(src, 0, 0, nw, nh);
                        }
                        return SaveJpeg(dst, quality);
                    }
                }
            }
            catch { return null; }
        }

        private static byte[] SaveJpeg(Bitmap bmp, int quality)
        {
            ImageCodecInfo jpgEnc = null;
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) { jpgEnc = codecs[i]; break; }
            using (var ms = new MemoryStream())
            {
                if (jpgEnc != null)
                {
                    var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                    bmp.Save(ms, jpgEnc, ep);
                }
                else bmp.Save(ms, ImageFormat.Jpeg);
                return ms.ToArray();
            }
        }

        public static Dictionary<string, object> MetaReply(byte[] content)
        {
            var m = ImgMeta.ReadMeta(content);
            if (m == null)
                return new Dictionary<string, object> { { "ok", false }, { "message", "这个文件不是图片，或者是不认识的格式" } };
            m["ok"] = true;
            m["bytes"] = content.Length;
            return m;
        }

        public Dictionary<string, object> InspectReply(byte[] content)
        {
            var m = MetaReply(content);
            if (!JsonUtil.GetBool(m, "ok", false)) return m;
            bool isPng = content.Length >= 4 && content[0] == 0x89 && content[1] == 0x50 && content[2] == 0x4E && content[3] == 0x47;
            if (JsonUtil.GetStr(m, "source", "none") != "none" && !isPng) return m;
            byte[] png = Untangle.Restore(content);
            if (png == null) return m;
            var got = MetaReply(png);
            if (!JsonUtil.GetBool(got, "ok", false) || (JsonUtil.GetStr(m, "source", "none") != "none" && JsonUtil.GetStr(got, "source", "none") == "none"))
                return m;

            string key;
            using (var md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(content);
                var sb = new StringBuilder(32);
                for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                key = sb.ToString();
            }
            lock (_dropLock)
            {
                _dropOrder.Remove(key);
                _dropOrder.Add(key);
                _dropped[key] = png;
                while (_dropOrder.Count > 4)
                {
                    string oldK = _dropOrder[0];
                    _dropOrder.RemoveAt(0);
                    _dropped.Remove(oldK);
                }
            }
            var orig = new Dictionary<string, object>(m);
            orig["mix"] = 2;
            orig["plain"] = key;
            got["mix"] = 1;
            got["plain"] = key;
            got["orig"] = orig;
            return got;
        }

        public byte[] GetDroppedImage(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            lock (_dropLock)
            {
                byte[] b;
                return _dropped.TryGetValue(key, out b) ? b : null;
            }
        }

        // ---- Strip metadata & stealth LSB + Copy to Windows Clipboard (CF_HDROP) ----
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr hMem);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(IntPtr hMem);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalFree(IntPtr hMem);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
        [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();

        public static byte[] StripBytes(byte[] raw)
        {
            using (var ms = new MemoryStream(raw))
            using (var src = new Bitmap(ms))
            {
                int w = src.Width, h = src.Height;
                if ((long)w * h > MAX_STRIP_PIXELS)
                    throw new InvalidOperationException(string.Format("图片太大（{0}×{1}），暂不去参数", w, h));

                using (var rgba = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(rgba))
                        g.DrawImage(src, 0, 0, w, h);

                    BitmapData bd = rgba.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    bool hasAlpha = false;
                    try
                    {
                        int total = Math.Abs(bd.Stride) * h;
                        byte[] buf = new byte[total];
                        Marshal.Copy(bd.Scan0, buf, 0, total);
                        for (int y = 0; y < h; y++)
                        {
                            int row = y * bd.Stride;
                            for (int x = 0; x < w; x++)
                            {
                                int p = row + x * 4;
                                buf[p] &= 0xFE;     // B
                                buf[p + 1] &= 0xFE; // G
                                buf[p + 2] &= 0xFE; // R
                                byte a = buf[p + 3];
                                if (a >= 254) buf[p + 3] = 255;
                                else { hasAlpha = true; buf[p + 3] = (byte)(a & 0xFE); }
                            }
                        }
                        Marshal.Copy(buf, 0, bd.Scan0, total);
                    }
                    finally { rgba.UnlockBits(bd); }

                    using (var outMs = new MemoryStream())
                    {
                        if (hasAlpha)
                        {
                            rgba.Save(outMs, ImageFormat.Png);
                        }
                        else
                        {
                            using (var rgb = rgba.Clone(new Rectangle(0, 0, w, h), System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                                rgb.Save(outMs, ImageFormat.Png);
                        }
                        byte[] cleaned = outMs.ToArray();
                        var check = ImgMeta.ReadMeta(cleaned);
                        string checkSrc = check == null ? null : JsonUtil.GetStr(check, "source", "none");
                        if (check == null || (checkSrc != "" && checkSrc != "none"))
                            throw new InvalidOperationException("去掉参数后仍检测到元数据，为安全起见未复制");
                        return cleaned;
                    }
                }
            }
        }

        private static void CopyFileToClipboard(string path)
        {
            string full = Path.GetFullPath(path) + "\0\0";
            byte[] pathBytes = Encoding.Unicode.GetBytes(full);
            byte[] payload = new byte[20 + pathBytes.Length];
            BitConverter.GetBytes(20).CopyTo(payload, 0);  // pFiles
            BitConverter.GetBytes(1).CopyTo(payload, 16);  // fWide = 1
            Buffer.BlockCopy(pathBytes, 0, payload, 20, pathBytes.Length);

            IntPtr hMem = GlobalAlloc(0x0042, new UIntPtr((uint)payload.Length));
            if (hMem == IntPtr.Zero) throw new InvalidOperationException("分配剪贴板内存失败");
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero) { GlobalFree(hMem); throw new InvalidOperationException("锁定剪贴板内存失败"); }
            try { Marshal.Copy(payload, 0, ptr, payload.Length); }
            finally { GlobalUnlock(hMem); }

            bool opened = false;
            for (int i = 0; i < 8; i++)
            {
                if (OpenClipboard(IntPtr.Zero)) { opened = true; break; }
                Thread.Sleep(50);
            }
            if (!opened) { GlobalFree(hMem); throw new InvalidOperationException("剪贴板正被其他程序占用，请稍后再试"); }
            try
            {
                EmptyClipboard();
                if (SetClipboardData(15, hMem) == IntPtr.Zero) // CF_HDROP = 15
                {
                    GlobalFree(hMem);
                    throw new InvalidOperationException("写入剪贴板失败");
                }
            }
            finally { CloseClipboard(); }
        }

        public Dictionary<string, object> CopyStrippedToClipboard(string srcPath)
        {
            if (string.IsNullOrEmpty(srcPath) || !File.Exists(srcPath))
                return new Dictionary<string, object> { { "ok", false }, { "message", "找不到这张图片文件" } };
            try
            {
                byte[] cleaned = StripBytes(File.ReadAllBytes(srcPath));
                string tmpDir = AppPaths.CopyTmpDir(_dataDir);
                Directory.CreateDirectory(tmpDir);
                DateTime cutoff = DateTime.UtcNow.AddHours(-1);
                foreach (string f in Directory.GetFiles(tmpDir, STRIP_PREFIX + "*"))
                {
                    try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
                }
                string outFile = Path.Combine(tmpDir, STRIP_PREFIX + (long)(JsonUtil.UnixNowDouble() * 1000) + ".png");
                File.WriteAllBytes(outFile, cleaned);
                CopyFileToClipboard(outFile);
                return new Dictionary<string, object> { { "ok", true }, { "path", outFile } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }
    }
}
