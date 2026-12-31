using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KokomiCollector
{
    public sealed class ImgChecker
    {
        public const int SIZE = 512;
        public const int MAX_IMAGES = 10;
        public const int MAX_TRIES = 2;

        public static readonly Regex ADULT = new Regex(
            @"(?<![a-z0-9])(?:nsfw|r-?18|nude|nudity|naked|topless|bottomless|nipples?|areolae?|pussy|vagina\w*|vulva|clitoris|penis\w*|cock|dick|testicles|" +
            @"anus|anal|cum\w*|semen|sex|sexual|sexually|hetero|fellatio|blow ?job|hand ?job|paizuri|cunnilingus|masturbat\w*|fingering|orgasm|ahegao|" +
            @"creampie|bukkake|gangbang|futanari|futa|dildo|vibrator|sex toy|bondage|bdsm|rape|penetration|missionary|doggystyle|cowgirl position|" +
            @"spread legs|spread pussy|pubic hair|cameltoe|uncensored|censored|mosaic censoring|explicit|erotic|hentai|porn\w*|lewd|loli\w*|shota\w*|" +
            @"breasts out|breast sucking|grabbing (?:own )?breasts?|no panties|no bra|pussy juice|see-through|undress\w*|topless male|tentacle sex)(?![a-z0-9])" +
            @"|色情|涉黄|成人向|成人内容|裸体|全裸|半裸|赤裸|裸露|乳头|乳首|乳晕|露点|阴部|阴道|阴茎|小穴|肉棒|精液|射精|内射|中出|性交|性爱|做爱|口交|自慰|高潮|" +
            @"调教|触手|捆绑|淫|情趣|走光|不穿内|没穿内|无码|萝莉|幼女|正太",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static readonly Regex SIM_TOKEN_RE = new Regex(@"[a-z0-9]{3,}|[\u4e00-\u9fff]{2}", RegexOptions.Compiled);
        private static readonly Regex TRANSIENT_ERR_RE = new Regex(
            @"额度|余额|登录|连不上|\b(?:401|402|429|5\d\d)\b|limit|quota|timed? ?out",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private sealed class CheckJob
        {
            public Dictionary<string, object> Row;
            public List<string> Md5s;
            public List<string> Ask;
        }

        private readonly Store _store;
        private readonly AppSettings _settings;
        private readonly AiManager _ai;
        private readonly Func<string, byte[]> _visionImageProvider;
        private readonly object _stepLock = new object();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Dictionary<string, int> _tries = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        private double _nextLook = 0;
        private double _pauseUntil = 0;
        private double _firstSeen = 0;
        private int _fails = 0;
        private volatile bool _busy = false;
        public volatile bool StopFlag = false;

        public ImgChecker(Store store, AppSettings settings, AiManager ai, Func<string, byte[]> visionImageProvider)
        {
            _store = store;
            _settings = settings;
            _ai = ai;
            _visionImageProvider = visionImageProvider;
        }

        public bool IsBusy()
        {
            return _busy;
        }

        public void Kick()
        {
            _nextLook = 0;
            try { _wake.Set(); } catch { }
        }

        public void RunLoop()
        {
            while (!StopFlag)
            {
                bool didWork = false;
                try
                {
                    if (_ai != null && !_ai.HasAuthError() && !_ai.DailyReached() && !_ai.IsBusy())
                        didWork = Step();
                }
                catch (Exception ex)
                {
                    Logger.Warn("imgcheck", "看图核对线程异常：" + ex.Message);
                }
                if (StopFlag) break;
                if (!didWork)
                    _wake.WaitOne(2000);
            }
        }

        public bool Step()
        {
            lock (_stepLock)
            {
                double now = JsonUtil.UnixNowDouble();
                if (now < _nextLook || now < _pauseUntil || !_settings.GetBool("ai_vision", false))
                    return false;
                _nextLook = now + 5.0;
                if (_ai == null || !_ai.CanSee() || _ai.HasAuthError() || _ai.DailyReached())
                    return false;

                List<CheckJob> jobs = Waiting();
                if (jobs.Count == 0)
                {
                    _firstSeen = 0;
                    return false;
                }
                if (_firstSeen <= 0) _firstSeen = now;
                int batch = Math.Max(1, Math.Min(MAX_IMAGES, _settings.GetInt("ai_batch", 6)));
                int totalAsk = 0;
                for (int i = 0; i < jobs.Count; i++) totalAsk += jobs[i].Ask.Count;
                double waitSec = Math.Max(0.0, _settings.GetDouble("ai_wait", 300.0));
                if (totalAsk < batch && (now - _firstSeen) < waitSec)
                    return false;

                List<CheckJob> source = jobs;
                for (int i = 0; i < jobs.Count; i++)
                {
                    bool hasRetry = false;
                    for (int j = 0; j < jobs[i].Ask.Count; j++)
                    {
                        int t;
                        if (_tries.TryGetValue(jobs[i].Ask[j], out t) && t > 0)
                        {
                            hasRetry = true;
                            break;
                        }
                    }
                    if (hasRetry)
                    {
                        source = new List<CheckJob> { jobs[i] };
                        break;
                    }
                }

                var take = new List<CheckJob>();
                int k = 0;
                for (int i = 0; i < source.Count; i++)
                {
                    CheckJob j = source[i];
                    if (take.Count > 0 && k + j.Ask.Count > batch) break;
                    take.Add(j);
                    k += j.Ask.Count;
                }

                bool called = Ask(take);
                _firstSeen = 0;
                return called;
            }
        }

        private List<CheckJob> Waiting()
        {
            long since = 0;
            object sv = _settings.Get("ai_vision_since");
            if (sv != null)
            {
                long tmp;
                if (long.TryParse(sv.ToString(), out tmp)) since = tmp;
            }

            List<Dictionary<string, object>> rows;
            lock (_store.SyncRoot)
            {
                rows = _store.Db.QueryRows(
                    "SELECT id, text, text_hash, title, summary, tags, images_local, src FROM messages " +
                    "WHERE is_prompt=1 AND src_state='linked' AND captured_at>=? AND COALESCE(ai_state,'')<>'pending' " +
                    "AND src NOT LIKE '%\"chk\"%' ORDER BY id LIMIT 40",
                    since);
            }

            var protectedHashes = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                if (LocalOnly(rows[i]))
                    protectedHashes.Add(JsonUtil.GetStr(rows[i], "text_hash"));
            }

            var jobs = new List<CheckJob>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var src = JsonUtil.ParseDict(JsonUtil.GetStr(r, "src"));
                if (src == null) continue;
                List<string> md5s = ExtractMd5List(src);
                string th = JsonUtil.GetStr(r, "text_hash");
                string dedupKey = th + "\0" + string.Join(",", md5s.ToArray());
                if (!seen.Add(dedupKey)) continue;

                if (protectedHashes.Contains(th))
                {
                    Done(r, md5s, null);
                    continue;
                }

                var ask = new List<string>();
                if (JsonUtil.GetStr(src, "how") != "meta" && md5s.Count > 0)
                {
                    string first = md5s[0];
                    int t;
                    _tries.TryGetValue(first, out t);
                    if (t < MAX_TRIES) ask.Add(first);
                }

                if (ask.Count > 0)
                {
                    jobs.Add(new CheckJob { Row = r, Md5s = md5s, Ask = ask });
                }
                else
                {
                    Done(r, md5s, null);
                }
            }
            return jobs;
        }

        private bool Ask(List<CheckJob> jobs)
        {
            var items = new List<Dictionary<string, object>>();
            var where = new Dictionary<int, Tuple<CheckJob, string>>();

            for (int ji = 0; ji < jobs.Count; ji++)
            {
                CheckJob j = jobs[ji];
                var r = j.Row;
                string th = JsonUtil.GetStr(r, "text_hash");
                object prot;
                lock (_store.SyncRoot)
                {
                    prot = _store.Db.QueryScalar("SELECT 1 FROM messages WHERE text_hash=? AND images_local=1 LIMIT 1", th);
                }
                if (prot != null) continue;

                string text = JsonUtil.GetStr(r, "text");
                for (int mi = 0; mi < j.Ask.Count; mi++)
                {
                    string md5 = j.Ask[mi];
                    try
                    {
                        byte[] content = _visionImageProvider != null ? _visionImageProvider(md5) : null;
                        if (content == null || content.Length == 0 || SameParams(content, text))
                            continue;
                        byte[] img = SmallJpeg(content, SIZE);
                        if (img == null || img.Length == 0)
                            continue;
                        int idx = items.Count + 1;
                        items.Add(new Dictionary<string, object>
                        {
                            { "id", idx },
                            { "text", text },
                            { "image", img }
                        });
                        where[idx] = Tuple.Create(j, md5);
                    }
                    catch (Exception ex)
                    {
                        string shortMd5 = md5.Length > 8 ? md5.Substring(0, 8) : md5;
                        Logger.Info("imgcheck", string.Format("读取或解混淆失败，图片只留在本地：{0}（{1}）", shortMd5, ex.Message));
                    }
                }
            }

            Dictionary<int, Dictionary<string, object>> got = null;
            if (items.Count > 0)
            {
                _busy = true;
                try
                {
                    got = _ai.CheckImages(items);
                    _fails = 0;
                }
                catch (Exception ex)
                {
                    _fails++;
                    double backoff = Math.Min(900.0, 20.0 * Math.Pow(2.0, Math.Min(_fails, 10)));
                    _pauseUntil = JsonUtil.UnixNowDouble() + backoff;
                    Logger.Warn("imgcheck", "AI 看图失败：" + ex.Message);
                    if (!TRANSIENT_ERR_RE.IsMatch(ex.Message ?? ""))
                    {
                        foreach (var kv in where)
                        {
                            string m = kv.Value.Item2;
                            int old;
                            _tries.TryGetValue(m, out old);
                            _tries[m] = old + 1;
                        }
                    }
                    return true;
                }
                finally
                {
                    _busy = false;
                }
            }

            int off = 0;
            for (int ji = 0; ji < jobs.Count; ji++)
            {
                CheckJob j = jobs[ji];
                var drop = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (got != null)
                {
                    foreach (var kv in where)
                    {
                        if (object.ReferenceEquals(kv.Value.Item1, j))
                        {
                            Dictionary<string, object> res;
                            if (got.TryGetValue(kv.Key, out res) && res != null && res.ContainsKey("related") && res["related"] is bool && !((bool)res["related"]))
                            {
                                drop[kv.Value.Item2] = "与提示词无关";
                            }
                        }
                    }
                }
                off += drop.Count;
                Done(j.Row, j.Md5s, drop);
            }

            Logger.Info("imgcheck", string.Format("核对配图：看了 {0} 张，{1} 张和提示词不相关，没放进卡片", items.Count, off));
            return items.Count > 0;
        }

        private void Done(Dictionary<string, object> row, List<string> md5s, Dictionary<string, string> drop)
        {
            long rowId = JsonUtil.GetLong(row, "id", 0);
            if (rowId <= 0) return;
            List<long> ids = _store.SameHashIds(rowId);
            for (int i = 0; i < ids.Count; i++)
            {
                long id = ids[i];
                lock (_store.SyncRoot)
                {
                    var current = _store.Get(id);
                    if (current == null) continue;
                    string srcRaw = JsonUtil.GetStr(current, "src");
                    if (string.IsNullOrEmpty(srcRaw) || JsonUtil.GetStr(current, "src_state") != "linked") continue;
                    var src = JsonUtil.ParseDict(srcRaw);
                    if (src == null || src.ContainsKey("chk")) continue;
                    List<string> curMd5s = ExtractMd5List(src);
                    if (!ListEquals(curMd5s, md5s)) continue;

                    src["chk"] = 1;
                    if (drop != null && drop.Count > 0 && !LocalOnly(current))
                    {
                        var kept = new List<string>();
                        for (int k = 0; k < md5s.Count; k++)
                            if (!drop.ContainsKey(md5s[k])) kept.Add(md5s[k]);
                        var offList = new List<Dictionary<string, object>>();
                        foreach (var kv in drop)
                        {
                            offList.Add(new Dictionary<string, object>
                            {
                                { "m", kv.Key },
                                { "why", kv.Value }
                            });
                        }
                        src["md5s"] = kept;
                        src["off"] = offList;
                        curMd5s = kept;
                    }
                    src.Remove("meta");
                    src.Remove("plain");
                    _store.Update(id, new Dictionary<string, object>
                    {
                        { "src", JsonUtil.Serialize(src) },
                        { "src_state", curMd5s.Count > 0 ? "linked" : "off" }
                    });
                }
            }
        }

        // ---- Static Helpers (shared with AiManager) ----

        public static bool IsAdult(params object[] texts)
        {
            if (texts == null) return false;
            for (int i = 0; i < texts.Length; i++)
            {
                string s = FlattenText(texts[i]);
                if (!string.IsNullOrEmpty(s) && ADULT.IsMatch(s.Replace('_', ' ')))
                    return true;
            }
            return false;
        }

        private static string FlattenText(object v)
        {
            if (v == null) return "";
            if (v is string) return (string)v;
            var list = JsonUtil.AsList(v);
            if (list != null)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] != null)
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(list[i].ToString());
                    }
                }
                return sb.ToString();
            }
            return v.ToString();
        }

        public static bool LocalOnly(Dictionary<string, object> row)
        {
            if (row == null) return false;
            if (JsonUtil.GetInt(row, "images_local", 0) != 0) return true;
            object t1 = row.ContainsKey("text") ? row["text"] : null;
            object t2 = row.ContainsKey("title") ? row["title"] : null;
            object t3 = row.ContainsKey("summary") ? row["summary"] : null;
            object t4 = row.ContainsKey("tags") ? row["tags"] : null;
            return IsAdult(t1, t2, t3, t4);
        }

        public static void KeepLocalImages(Dictionary<string, object> row, Dictionary<string, object> fields)
        {
            if (row == null || fields == null) return;
            var merged = new Dictionary<string, object>(row, StringComparer.Ordinal);
            foreach (var kv in fields) merged[kv.Key] = kv.Value;
            if (!LocalOnly(merged)) return;

            fields["images_local"] = 1;
            string srcState = JsonUtil.GetStr(row, "src_state");
            if (srcState != "linked" && srcState != "off") return;
            string srcRaw = JsonUtil.GetStr(row, "src");
            var src = JsonUtil.ParseDict(srcRaw);
            if (src == null) return;

            List<string> md5s = ExtractMd5List(src);
            var offs = JsonUtil.AsList(src.ContainsKey("off") ? src["off"] : null);
            src.Remove("off");
            if (offs != null)
            {
                for (int i = 0; i < offs.Count; i++)
                {
                    var od = offs[i] as Dictionary<string, object>;
                    if (od == null) continue;
                    string m = JsonUtil.GetStr(od, "m").ToLowerInvariant();
                    if (!string.IsNullOrEmpty(m) && !ContainsIgnoreCase(md5s, m))
                        md5s.Add(m);
                }
            }
            if (md5s.Count > 0)
            {
                src["md5s"] = md5s;
                src["chk"] = 1;
                src.Remove("meta");
                src.Remove("plain");
                fields["src"] = JsonUtil.Serialize(src);
                fields["src_state"] = "linked";
            }
        }

        public static double TextSimilarity(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
            var ta = new HashSet<string>(StringComparer.Ordinal);
            var tb = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in SIM_TOKEN_RE.Matches(a.ToLowerInvariant())) ta.Add(m.Value);
            foreach (Match m in SIM_TOKEN_RE.Matches(b.ToLowerInvariant())) tb.Add(m.Value);
            if (ta.Count == 0 || tb.Count == 0) return 0.0;
            int inter = 0;
            foreach (string s in ta) if (tb.Contains(s)) inter++;
            return (double)inter / Math.Min(ta.Count, tb.Count);
        }

        public static bool SameParams(byte[] content, string text)
        {
            if (content == null || content.Length == 0 || string.IsNullOrEmpty(text)) return false;
            try
            {
                var m = ImgMeta.ReadMeta(content);
                if (m == null) return false;
                string pos = JsonUtil.GetStr(m, "positive");
                return !string.IsNullOrEmpty(pos) && TextSimilarity(pos, text) >= 0.5;
            }
            catch
            {
                return false;
            }
        }

        public static bool IsAnimated(byte[] raw)
        {
            if (raw == null || raw.Length < 12) return false;
            // APNG check: acTL chunk before IDAT
            if (raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47)
            {
                int p = 8;
                while (p + 8 <= raw.Length)
                {
                    uint len = ((uint)raw[p] << 24) | ((uint)raw[p + 1] << 16) | ((uint)raw[p + 2] << 8) | raw[p + 3];
                    string tag = Encoding.ASCII.GetString(raw, p + 4, 4);
                    if (tag == "acTL") return true;
                    if (tag == "IDAT" || tag == "IEND") break;
                    long next = (long)p + 12 + len;
                    if (next > raw.Length) break;
                    p = (int)next;
                }
                return false;
            }
            // WebP check: VP8X animation flag (bit 1) or ANIM chunk
            if (raw[0] == 'R' && raw[1] == 'I' && raw[2] == 'F' && raw[3] == 'F' &&
                raw[8] == 'W' && raw[9] == 'E' && raw[10] == 'B' && raw[11] == 'P')
            {
                int p = 12;
                while (p + 8 <= raw.Length)
                {
                    string tag = Encoding.ASCII.GetString(raw, p, 4);
                    uint len = raw[p + 4] | ((uint)raw[p + 5] << 8) | ((uint)raw[p + 6] << 16) | ((uint)raw[p + 7] << 24);
                    if (tag == "ANIM") return true;
                    if (tag == "VP8X" && p + 9 <= raw.Length && (raw[p + 8] & 0x02) != 0) return true;
                    long step = (long)p + 8 + len + (len & 1);
                    if (step > raw.Length || step <= p) break;
                    p = (int)step;
                }
                return false;
            }
            // GIF check via GDI+ frame count
            if (raw[0] == 'G' && raw[1] == 'I' && raw[2] == 'F')
            {
                try
                {
                    using (var ms = new MemoryStream(raw))
                    using (var bmp = new Bitmap(ms))
                    {
                        return bmp.GetFrameCount(FrameDimension.Time) > 1;
                    }
                }
                catch { return true; }
            }
            return false;
        }

        public static byte[] SmallJpeg(byte[] src, int size)
        {
            if (src == null || src.Length == 0) return null;
            if (IsAnimated(src)) return null;
            try
            {
                using (var ms = new MemoryStream(src))
                using (var bmp = new Bitmap(ms))
                {
                    try
                    {
                        if (bmp.GetFrameCount(FrameDimension.Time) > 1) return null;
                    }
                    catch { }
                    ApplyExifOrientation(bmp);
                    return ResizeAndEncodeJpeg(bmp, size, 85);
                }
            }
            catch
            {
                // Fallback to WIC (handles WebP and exotic formats on Windows 10/11)
                return SmallJpegViaWic(src, size, 85);
            }
        }

        private static byte[] SmallJpegViaWic(byte[] src, int size, int quality)
        {
            try
            {
                using (var ms = new MemoryStream(src))
                {
                    BitmapDecoder dec = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    if (dec.Frames.Count != 1) return null;
                    BitmapSource frame = dec.Frames[0];
                    if (frame.Format != PixelFormats.Bgra32)
                        frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                    int w = frame.PixelWidth, h = frame.PixelHeight;
                    if (w <= 0 || h <= 0) return null;
                    int stride = w * 4;
                    byte[] pixels = new byte[stride * h];
                    frame.CopyPixels(pixels, stride, 0);
                    using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                    {
                        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        try
                        {
                            for (int y = 0; y < h; y++)
                                Marshal.Copy(pixels, y * stride, IntPtr.Add(bd.Scan0, y * bd.Stride), stride);
                        }
                        finally { bmp.UnlockBits(bd); }
                        return ResizeAndEncodeJpeg(bmp, size, quality);
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static void ApplyExifOrientation(Bitmap bmp)
        {
            try
            {
                int[] ids = bmp.PropertyIdList;
                bool hasOrient = false;
                for (int i = 0; i < ids.Length; i++) if (ids[i] == 0x0112) { hasOrient = true; break; }
                if (!hasOrient) return;
                PropertyItem prop = bmp.GetPropertyItem(0x0112);
                if (prop == null || prop.Value == null || prop.Value.Length < 2) return;
                int orient = BitConverter.ToUInt16(prop.Value, 0);
                switch (orient)
                {
                    case 2: bmp.RotateFlip(RotateFlipType.RotateNoneFlipX); break;
                    case 3: bmp.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
                    case 4: bmp.RotateFlip(RotateFlipType.Rotate180FlipX); break;
                    case 5: bmp.RotateFlip(RotateFlipType.Rotate90FlipX); break;
                    case 6: bmp.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
                    case 7: bmp.RotateFlip(RotateFlipType.Rotate270FlipX); break;
                    case 8: bmp.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
                }
            }
            catch { }
        }

        private static byte[] ResizeAndEncodeJpeg(Bitmap src, int size, int quality)
        {
            int w = src.Width, h = src.Height;
            if (w <= 0 || h <= 0) return null;
            double k = (double)size / Math.Max(w, h);
            int nw = k < 1.0 ? Math.Max(1, (int)Math.Round(w * k)) : w;
            int nh = k < 1.0 ? Math.Max(1, (int)Math.Round(h * k)) : h;
            using (var dst = new Bitmap(nw, nh, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(dst))
                {
                    g.Clear(System.Drawing.Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(src, 0, 0, nw, nh);
                }
                return SaveJpegBytes(dst, quality);
            }
        }

        private static byte[] SaveJpegBytes(Bitmap bmp, int quality)
        {
            ImageCodecInfo jpgEnc = null;
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) { jpgEnc = codecs[i]; break; }
            using (var ms = new MemoryStream())
            {
                if (jpgEnc != null)
                {
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
                        bmp.Save(ms, jpgEnc, ep);
                    }
                }
                else
                {
                    bmp.Save(ms, ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
        }

        public static List<Dictionary<string, object>> TestItems()
        {
            var list = new List<Dictionary<string, object>>(2);
            string[] shapes = new string[] { "circle", "bars" };
            string[] texts = new string[]
            {
                "a single big red circle in the center, plain white background, flat vector poster, minimalist",
                "a fluffy orange cat sleeping on a sofa, cozy living room, warm afternoon light, detailed fur"
            };
            int[] barWidths = new int[] { 250, 180, 220, 120 };

            for (int i = 0; i < 2; i++)
            {
                using (var bmp = new Bitmap(320, 320, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(System.Drawing.Color.White);
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        if (shapes[i] == "circle")
                        {
                            using (var br = new SolidBrush(System.Drawing.Color.FromArgb(220, 30, 30)))
                                g.FillEllipse(br, 70, 70, 180, 180);
                        }
                        else
                        {
                            using (var br = new SolidBrush(System.Drawing.Color.FromArgb(50, 110, 220)))
                            {
                                for (int n = 0; n < barWidths.Length; n++)
                                    g.FillRectangle(br, 30, 50 + n * 60, barWidths[n], 24);
                            }
                        }
                    }
                    list.Add(new Dictionary<string, object>
                    {
                        { "id", i + 1 },
                        { "text", texts[i] },
                        { "image", SaveJpegBytes(bmp, 85) }
                    });
                }
            }
            return list;
        }

        public static int PutBack(Store store, long rowId, string md5)
        {
            if (store == null || rowId <= 0 || string.IsNullOrEmpty(md5)) return 0;
            md5 = md5.ToLowerInvariant();
            int n = 0;
            List<long> ids = store.SameHashIds(rowId);
            for (int i = 0; i < ids.Count; i++)
            {
                long id = ids[i];
                lock (store.SyncRoot)
                {
                    string raw = store.Db.QueryString("SELECT src FROM messages WHERE id=?", id);
                    var src = JsonUtil.ParseDict(raw);
                    if (src == null) continue;
                    var offs = JsonUtil.AsList(src.ContainsKey("off") ? src["off"] : null);
                    if (offs == null) continue;
                    var keepOff = new List<object>();
                    bool found = false;
                    for (int k = 0; k < offs.Count; k++)
                    {
                        var od = offs[k] as Dictionary<string, object>;
                        if (od != null && JsonUtil.GetStr(od, "m").ToLowerInvariant() == md5)
                        {
                            found = true;
                            continue;
                        }
                        keepOff.Add(offs[k]);
                    }
                    if (!found) continue;
                    src["off"] = keepOff;
                    List<string> oldMd5s = ExtractMd5List(src);
                    var newMd5s = new List<string> { md5 };
                    for (int k = 0; k < oldMd5s.Count; k++)
                        if (!string.Equals(oldMd5s[k], md5, StringComparison.OrdinalIgnoreCase)) newMd5s.Add(oldMd5s[k]);
                    src["md5s"] = newMd5s;
                    src["chk"] = 1;
                    src.Remove("meta");
                    src.Remove("plain");
                    store.Update(id, new Dictionary<string, object>
                    {
                        { "src", JsonUtil.Serialize(src) },
                        { "src_state", "linked" }
                    });
                    n++;
                }
            }
            return n;
        }

        private static List<string> ExtractMd5List(Dictionary<string, object> src)
        {
            var res = new List<string>();
            if (src == null) return res;
            var al = JsonUtil.AsList(src.ContainsKey("md5s") ? src["md5s"] : null);
            if (al != null)
            {
                for (int i = 0; i < al.Count; i++)
                {
                    if (al[i] != null)
                    {
                        string s = al[i].ToString().Trim().ToLowerInvariant();
                        if (s.Length > 0) res.Add(s);
                    }
                }
            }
            return res;
        }

        private static bool ContainsIgnoreCase(List<string> list, string val)
        {
            for (int i = 0; i < list.Count; i++)
                if (string.Equals(list[i], val, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool ListEquals(List<string> a, List<string> b)
        {
            if (a == null || b == null || a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
    }
}
