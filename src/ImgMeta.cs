using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace KokomiCollector
{
    public static class ImgMeta
    {
        public const int VERSION = 1;
        private const int MAX_SEG = 16 * 1024 * 1024;
        private const long MAX_PIXELS = 120000000L;
        private const int RAW_LIMIT = 20000;

        private sealed class Chunks
        {
            private readonly Dictionary<string, Tuple<string, string>> _m = new Dictionary<string, Tuple<string, string>>(StringComparer.OrdinalIgnoreCase);
            private readonly List<string> _order = new List<string>();

            public int Count { get { return _m.Count; } }
            public bool Has(string k) { return _m.ContainsKey(k); }
            public string Get(string k)
            {
                Tuple<string, string> v;
                return _m.TryGetValue(k, out v) ? v.Item2 : "";
            }
            public void Set(string k, string v)
            {
                if (!_m.ContainsKey(k)) _order.Add(k);
                _m[k] = Tuple.Create(k, v ?? "");
            }
            public void Add(string k, string v)
            {
                if (!Has(k)) Set(k, v);
            }
            public List<Tuple<string, string>> Items()
            {
                var list = new List<Tuple<string, string>>(_order.Count);
                for (int i = 0; i < _order.Count; i++) list.Add(_m[_order[i]]);
                return list;
            }
        }

        private sealed class MetaOut
        {
            public string Source = "none";
            public string Model = "";
            public string Pos = "";
            public string Neg = "";
            public readonly List<Dictionary<string, object>> Chars = new List<Dictionary<string, object>>();
            public readonly List<Dictionary<string, object>> Loras = new List<Dictionary<string, object>>();
            public readonly List<string[]> Params = new List<string[]>();
            public readonly List<string[]> Gens = new List<string[]>();

            public void Param(string label, object val)
            {
                string v = Str(val);
                if (string.IsNullOrEmpty(v)) return;
                for (int i = 0; i < Params.Count; i++) if (Params[i][0] == label) return;
                Params.Add(new string[] { label, v.Length > 500 ? v.Substring(0, 500) : v });
            }

            public void Lora(string name, object weight)
            {
                name = (name ?? "").Trim();
                if (string.IsNullOrEmpty(name)) return;
                for (int i = 0; i < Loras.Count; i++)
                    if (string.Equals(JsonUtil.GetStr(Loras[i], "name"), name, StringComparison.OrdinalIgnoreCase)) return;
                Loras.Add(new Dictionary<string, object> { { "name", name }, { "weight", Str(weight) } });
            }
        }

        private static string Str(object v)
        {
            if (v == null || v is Dictionary<string, object> || v is List<object> || v is object[]) return "";
            if (v is bool) return ((bool)v) ? "true" : "false";
            if (v is double)
            {
                double d = (double)v;
                if (d == Math.Truncate(d) && Math.Abs(d) < 1e15) return ((long)d).ToString(CultureInfo.InvariantCulture);
                return d.ToString("G", CultureInfo.InvariantCulture);
            }
            if (v is decimal)
            {
                decimal dec = (decimal)v;
                if (dec == Math.Truncate(dec)) return ((long)dec).ToString(CultureInfo.InvariantCulture);
                return dec.ToString("G29", CultureInfo.InvariantCulture);
            }
            string s = v.ToString().Trim();
            return s == "null" ? "" : s;
        }

        private static double? Num(object v)
        {
            string s = Str(v);
            double d;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? (double?)d : null;
        }

        private static object PathGet(object obj, params string[] keys)
        {
            object cur = obj;
            for (int i = 0; i < keys.Length; i++)
            {
                var d = cur as Dictionary<string, object>;
                if (d == null || !d.TryGetValue(keys[i], out cur)) return null;
            }
            return cur;
        }

        private static string FirstStr(params object[] vals)
        {
            for (int i = 0; i < vals.Length; i++)
            {
                string s = Str(vals[i]);
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return "";
        }

        private static string DecodeUtf8OrLatin1(byte[] b, int off, int len)
        {
            try
            {
                return new UTF8Encoding(false, true).GetString(b, off, len);
            }
            catch
            {
                return Encoding.GetEncoding(28591).GetString(b, off, len);
            }
        }

        private static byte[] InflateZlibOrGzip(byte[] data, int off, int len)
        {
            if (len < 2) return null;
            using (var outMs = new MemoryStream())
            {
                Stream dec;
                if (data[off] == 0x1F && data[off + 1] == 0x8B)
                    dec = new GZipStream(new MemoryStream(data, off, len, false), CompressionMode.Decompress);
                else if (len > 2 && (data[off] & 0x0F) == 8 && (((data[off] << 8) + data[off + 1]) % 31 == 0))
                    dec = new DeflateStream(new MemoryStream(data, off + 2, len - 2, false), CompressionMode.Decompress);
                else
                    dec = new DeflateStream(new MemoryStream(data, off, len, false), CompressionMode.Decompress);
                using (dec)
                {
                    byte[] buf = new byte[16384];
                    int total = 0;
                    int r;
                    while ((r = dec.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += r;
                        if (total > 32 * 1024 * 1024) break;
                        outMs.Write(buf, 0, r);
                    }
                }
                return outMs.ToArray();
            }
        }

        private static uint ReadBE32(byte[] b, int p) { return ((uint)b[p] << 24) | ((uint)b[p + 1] << 16) | ((uint)b[p + 2] << 8) | b[p + 3]; }
        private static ushort ReadBE16(byte[] b, int p) { return (ushort)((b[p] << 8) | b[p + 1]); }
        private static uint ReadLE32(byte[] b, int p) { return b[p] | ((uint)b[p + 1] << 8) | ((uint)b[p + 2] << 16) | ((uint)b[p + 3] << 24); }
        private static ushort ReadLE16(byte[] b, int p) { return (ushort)(b[p] | (b[p + 1] << 8)); }

        private static string DetectFormat(byte[] b)
        {
            if (b == null || b.Length < 12) return "";
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A) return "PNG";
            if (b[0] == 0xFF && b[1] == 0xD8) return "JPEG";
            if (b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "WebP";
            if (b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p' && b[8] == 'a' && b[9] == 'v' && b[10] == 'i') return "AVIF";
            if (b[0] == 'G' && b[1] == 'I' && b[2] == 'F') return "GIF";
            if (b[0] == 'B' && b[1] == 'M') return "BMP";
            return "";
        }

        private static readonly Regex XMP_LI = new Regex(@"<rdf:li[^>]*>([^<]*)</rdf:li>", RegexOptions.Compiled);
        private static readonly Regex XMP_ATTR = new Regex(@"(?:UserComment|description|ImageDescription|parameters|prompt|workflow)=""([^""]*)""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex XMP_EL = new Regex(@"<(?:\w+:)?(?:UserComment|description|ImageDescription|parameters|prompt|workflow)\b[^>]*>([^<]+)</", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static List<string> XmpTexts(string x)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(x)) return res;
            Regex[] rs = new Regex[] { XMP_LI, XMP_ATTR, XMP_EL };
            for (int i = 0; i < rs.Length; i++)
                foreach (Match m in rs[i].Matches(x))
                    res.Add(WebUtility.HtmlDecode(m.Groups[1].Value));
            return res;
        }

        private static Chunks ReadPngChunks(byte[] b, out int ctype, out int depth)
        {
            ctype = -1; depth = 0;
            var ch = new Chunks();
            var exifs = new List<byte[]>();
            int p = 8;
            while (p + 8 <= b.Length)
            {
                uint n = ReadBE32(b, p);
                string t = Encoding.ASCII.GetString(b, p + 4, 4);
                p += 8;
                if (t == "IEND" || n > (uint)(b.Length - p)) break;
                int ni = (int)n;
                if (t == "IHDR" && ni == 13)
                {
                    depth = b[p + 8];
                    ctype = b[p + 9];
                }
                else if (t == "eXIf" && ni < MAX_SEG)
                {
                    byte[] d = new byte[ni];
                    Buffer.BlockCopy(b, p, d, 0, ni);
                    exifs.Add(d);
                }
                else if ((t == "tEXt" || t == "zTXt" || t == "iTXt") && ni < MAX_SEG)
                {
                    try
                    {
                        int nul = Array.IndexOf<byte>(b, 0, p, ni);
                        if (nul > p)
                        {
                            string key = Encoding.GetEncoding(28591).GetString(b, p, nul - p);
                            int roff = nul + 1;
                            int rlen = p + ni - roff;
                            string val = null;
                            if (t == "tEXt" && rlen > 0)
                            {
                                val = DecodeUtf8OrLatin1(b, roff, rlen);
                            }
                            else if (t == "zTXt" && rlen > 2)
                            {
                                byte[] inf = InflateZlibOrGzip(b, roff + 1, rlen - 1);
                                if (inf != null) val = DecodeUtf8OrLatin1(inf, 0, inf.Length);
                            }
                            else if (t == "iTXt" && rlen > 3)
                            {
                                byte comp = b[roff];
                                int n1 = Array.IndexOf<byte>(b, 0, roff + 2, p + ni - (roff + 2));
                                if (n1 >= 0)
                                {
                                    int n2 = Array.IndexOf<byte>(b, 0, n1 + 1, p + ni - (n1 + 1));
                                    if (n2 >= 0)
                                    {
                                        int toff = n2 + 1;
                                        int tlen = p + ni - toff;
                                        if (tlen > 0)
                                        {
                                            if (comp != 0)
                                            {
                                                byte[] inf = InflateZlibOrGzip(b, toff, tlen);
                                                if (inf != null) val = DecodeUtf8OrLatin1(inf, 0, inf.Length);
                                            }
                                            else val = DecodeUtf8OrLatin1(b, toff, tlen);
                                        }
                                    }
                                }
                            }
                            if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(val))
                                ch.Set(key, val);
                        }
                    }
                    catch { }
                }
                p += ni + 4;
            }

            var texts = XmpTexts(ch.Get("XML:com.adobe.xmp"));
            if (exifs.Count > 0 || texts.Count > 0)
            {
                var ex = FromExif(exifs, texts);
                foreach (var kv in ex.Items()) ch.Add(kv.Item1, kv.Item2);
            }
            return ch;
        }

        private static Chunks ReadJpegChunks(byte[] b, out string blob)
        {
            var exifs = new List<byte[]>();
            var texts = new List<string>();
            var blobs = new List<string>();
            int p = 2;
            while (p + 4 <= b.Length)
            {
                if (b[p] != 0xFF) { p++; continue; }
                byte m = b[p + 1];
                if (m == 0xFF) { p++; continue; }
                if (m == 0xDA || m == 0xD9 || m == 0x00) break;
                if ((m >= 0xD0 && m <= 0xD7) || m == 0x01) { p += 2; continue; }
                int n = ReadBE16(b, p + 2);
                if (n < 2 || p + 2 + n > b.Length) break;
                int doff = p + 4, dlen = n - 2;
                p += 2 + n;
                if (!((m >= 0xE0 && m <= 0xEF) || m == 0xFE) || dlen <= 0) continue;
                string txt = Encoding.UTF8.GetString(b, doff, dlen).Replace("\0", "");
                if (Regex.IsMatch(txt, @"novelai|parameters|steps:|class_type|""nodes""", RegexOptions.IgnoreCase))
                    blobs.Add(txt);
                if (m == 0xE1 && dlen >= 6 && b[doff] == 'E' && b[doff + 1] == 'x' && b[doff + 2] == 'i' && b[doff + 3] == 'f' && b[doff + 4] == 0)
                {
                    byte[] d = new byte[dlen];
                    Buffer.BlockCopy(b, doff, d, 0, dlen);
                    exifs.Add(d);
                }
                else if (m == 0xE1 && txt.StartsWith("http://ns.adobe.com/xap/1.0/", StringComparison.Ordinal))
                {
                    texts.AddRange(XmpTexts(DecodeUtf8OrLatin1(b, doff, dlen)));
                }
                else if (m == 0xFE)
                {
                    texts.Add(DecodeUtf8OrLatin1(b, doff, dlen).TrimEnd('\0'));
                }
            }
            blob = string.Join("\n", blobs.ToArray());
            return FromExif(exifs, texts);
        }

        private static Chunks ReadWebpChunks(byte[] b, out string blob, out bool lossless)
        {
            var exifs = new List<byte[]>();
            var texts = new List<string>();
            var blobs = new List<string>();
            lossless = false;
            int p = 12;
            while (p + 8 <= b.Length)
            {
                string t = Encoding.ASCII.GetString(b, p, 4);
                uint n = ReadLE32(b, p + 4);
                if (n > (uint)(b.Length - p - 8)) break;
                int ni = (int)n;
                if (t == "VP8L") lossless = true;
                else if ((t == "EXIF" || t == "XMP ") && ni < MAX_SEG)
                {
                    blobs.Add(Encoding.UTF8.GetString(b, p + 8, ni).Replace("\0", ""));
                    if (t == "EXIF")
                    {
                        byte[] d = new byte[ni];
                        Buffer.BlockCopy(b, p + 8, d, 0, ni);
                        exifs.Add(d);
                    }
                    else texts.AddRange(XmpTexts(DecodeUtf8OrLatin1(b, p + 8, ni)));
                }
                p += 8 + ni + (ni & 1);
            }
            blob = string.Join("\n", blobs.ToArray());
            return FromExif(exifs, texts);
        }

        private static void ParseExifTags(byte[] d, Dictionary<int, string> tags)
        {
            int bse = (d.Length >= 6 && d[0] == 'E' && d[1] == 'x' && d[2] == 'i' && d[3] == 'f' && d[4] == 0 && d[5] == 0) ? 6 : 0;
            if (d.Length < bse + 8) return;
            bool le;
            if (d[bse] == 'I' && d[bse + 1] == 'I') le = true;
            else if (d[bse] == 'M' && d[bse + 1] == 'M') le = false;
            else return;
            ushort magic = le ? ReadLE16(d, bse + 2) : ReadBE16(d, bse + 2);
            if (magic != 42) return;

            var todo = new Stack<uint>();
            var seen = new HashSet<uint>();
            todo.Push(le ? ReadLE32(d, bse + 4) : ReadBE32(d, bse + 4));
            while (todo.Count > 0 && seen.Count < 6)
            {
                uint off = todo.Pop();
                int p = bse + (int)off;
                if (off == 0 || !seen.Add(off) || p + 2 > d.Length) continue;
                ushort cnt = le ? ReadLE16(d, p) : ReadBE16(d, p);
                if (cnt > 512) continue;
                for (int i = 0; i < cnt; i++)
                {
                    int q = p + 2 + 12 * i;
                    if (q + 12 > d.Length) break;
                    ushort tag = le ? ReadLE16(d, q) : ReadBE16(d, q);
                    ushort typ = le ? ReadLE16(d, q + 2) : ReadBE16(d, q + 2);
                    uint n = le ? ReadLE32(d, q + 4) : ReadBE32(d, q + 4);
                    uint val = le ? ReadLE32(d, q + 8) : ReadBE32(d, q + 8);
                    if (tag == 0x8769) { todo.Push(val); continue; }
                    int unit = (typ == 3 || typ == 8) ? 2 : (typ == 4 || typ == 9 || typ == 11) ? 4 : (typ == 5 || typ == 10 || typ == 12) ? 8 : 1;
                    long sz = (long)n * unit;
                    bool xp = tag >= 0x9C9B && tag <= 0x9C9F;
                    if (sz <= 0 || sz > MAX_SEG) continue;
                    if (!(typ == 2 || tag == 0x9286 || xp || ((typ == 1 || typ == 7) && (tag == 0x010E || tag == 0x0131 || tag == 0x010F || tag == 0x0110)))) continue;
                    int a = sz <= 4 ? (q + 8) : (bse + (int)val);
                    if (a < 0 || a + sz > d.Length) continue;
                    int szi = (int)sz;
                    string txt;
                    if (tag == 0x9286) txt = DecodeUserComment(d, a, szi, le);
                    else if (xp) txt = Encoding.Unicode.GetString(d, a, szi & ~1);
                    else txt = DecodeUtf8OrLatin1(d, a, szi);
                    txt = txt.TrimEnd('\0').Trim();
                    if (!string.IsNullOrEmpty(txt) && !tags.ContainsKey(tag)) tags[tag] = txt;
                }
            }
        }

        private static string DecodeUserComment(byte[] b, int off, int len, bool le)
        {
            if (len >= 8)
            {
                string head = Encoding.ASCII.GetString(b, off, 8);
                if (head == "ASCII\0\0\0") return DecodeUtf8OrLatin1(b, off + 8, len - 8);
                if (head == "UNICODE\0") return DecodeUtf16(b, off + 8, len - 8, le);
                if (head == "\0\0\0\0\0\0\0\0") { off += 8; len -= 8; }
            }
            if (len >= 3 && b[off] == 0xEF && b[off + 1] == 0xBB && b[off + 2] == 0xBF)
                return DecodeUtf8OrLatin1(b, off + 3, len - 3);
            int zeros = 0, sample = Math.Min(len, 4096);
            for (int i = 0; i < sample; i++) if (b[off + i] == 0) zeros++;
            if (len >= 4 && zeros * 4 >= sample) return DecodeUtf16(b, off, len, le);
            return DecodeUtf8OrLatin1(b, off, len);
        }

        private static string DecodeUtf16(byte[] b, int off, int len, bool le)
        {
            len &= ~1;
            if (len < 2) return "";
            if (b[off] == 0xFF && b[off + 1] == 0xFE) return Encoding.Unicode.GetString(b, off + 2, len - 2);
            if (b[off] == 0xFE && b[off + 1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, off + 2, len - 2);
            int even = 0, odd = 0, lim = Math.Min(len, 8192);
            for (int i = 0; i < lim; i += 2) { if (b[off + i] == 0) even++; if (b[off + i + 1] == 0) odd++; }
            if (even > odd * 2) return Encoding.BigEndianUnicode.GetString(b, off, len);
            if (odd > even * 2) return Encoding.Unicode.GetString(b, off, len);
            return le ? Encoding.Unicode.GetString(b, off, len) : Encoding.BigEndianUnicode.GetString(b, off, len);
        }

        private static Chunks FromExif(List<byte[]> exifs, List<string> texts)
        {
            var ch = new Chunks();
            var tags = new Dictionary<int, string>();
            for (int i = 0; i < exifs.Count; i++)
            {
                try { ParseExifTags(exifs[i], tags); } catch { }
            }
            bool descUsed = false;
            int[] order = new int[] { 0x9286, 0x9C9C, 0x010F, 0x0110, 0x010E, 0x9C9B, 0x9C9F, 0x013B, 0x8298 };
            for (int i = 0; i < order.Length; i++)
            {
                string val;
                if (tags.TryGetValue(order[i], out val) && Absorb(val, ch) && order[i] == 0x010E) descUsed = true;
            }
            for (int i = 0; i < texts.Count; i++) Absorb(texts[i], ch);
            string sw; if (tags.TryGetValue(0x0131, out sw) && sw.Length < 300 && !sw.StartsWith("{")) ch.Add("Software", sw);
            string ti; if (tags.TryGetValue(0x010D, out ti) && ti.Length < 300) ch.Add("Title", ti);
            string ds; if (!descUsed && tags.TryGetValue(0x010E, out ds) && !ds.StartsWith("{") && (ch.Get("Software") + ch.Get("Source")).ToLowerInvariant().IndexOf("novelai") >= 0)
                ch.Add("Description", ds);
            return ch;
        }

        private static List<string> ExtractJsonObjects(string text, int maxCount)
        {
            var outList = new List<string>();
            int i = 0;
            while (outList.Count < maxCount)
            {
                int a = text.IndexOf('{', i);
                if (a < 0) break;
                int depth = 0, end = -1;
                bool ins = false;
                for (int k = a; k < text.Length; k++)
                {
                    char c = text[k];
                    if (ins)
                    {
                        if (c == '\\') { k++; continue; }
                        if (c == '"') ins = false;
                    }
                    else
                    {
                        if (c == '"') ins = true;
                        else if (c == '{') depth++;
                        else if (c == '}') { depth--; if (depth == 0) { end = k + 1; break; } }
                    }
                }
                if (end < 0) break;
                outList.Add(text.Substring(a, end - a));
                i = end;
            }
            return outList;
        }

        private static bool Absorb(string raw, Chunks ch)
        {
            string t = (raw ?? "").Trim().Trim('\0').Trim();
            if (t.Length < 2) return false;
            string forced = null;
            Match m = Regex.Match(t, @"^\s*(prompt|workflow)\s*:\s*(?=\{)", RegexOptions.IgnoreCase);
            if (m.Success) { forced = m.Groups[1].Value.ToLowerInvariant(); t = t.Substring(m.Length); }
            bool got = false;
            if (t[0] == '{' || (t.IndexOf('{') >= 0 && Regex.IsMatch(t, @"class_type|""nodes""|""uc""")))
            {
                var objs = ExtractJsonObjects(t, 8);
                for (int i = 0; i < objs.Count; i++) got |= AbsorbJson(objs[i], forced, ch);
                if (got && t[0] == '{') return true;
            }
            if (!ch.Has("parameters") && t.IndexOf("Steps:", StringComparison.Ordinal) >= 0 &&
                (t.IndexOf("Sampler:", StringComparison.Ordinal) >= 0 || t.IndexOf("Seed:", StringComparison.Ordinal) >= 0))
            {
                ch.Set("parameters", t);
                return true;
            }
            return got;
        }

        private static bool AbsorbJson(string js, string forced, Chunks ch)
        {
            var o = JsonUtil.ParseDict(js);
            if (o == null) return false;
            if (forced == "workflow" || (o.ContainsKey("nodes") && o.ContainsKey("links"))) { ch.Add("workflow", js); return true; }
            bool hasClassType = false;
            foreach (var v in o.Values) { var d = v as Dictionary<string, object>; if (d != null && d.ContainsKey("class_type")) { hasClassType = true; break; } }
            if (forced == "prompt" || hasClassType) { ch.Add("prompt", js); return true; }
            int naiKeys = 0;
            string[] nk = new string[] { "Title", "Description", "Software", "Source", "Generation time", "Comment" };
            for (int i = 0; i < nk.Length; i++) if (o.ContainsKey(nk[i])) naiKeys++;
            if ((o.ContainsKey("Comment") || o.ContainsKey("Source")) && naiKeys >= 2)
            {
                foreach (var kv in o)
                    if (kv.Value != null && !string.IsNullOrEmpty(kv.Key) && !kv.Key.StartsWith("_"))
                        ch.Set(kv.Key, (kv.Value is Dictionary<string, object> || kv.Value is object[] || kv.Value is List<object>) ? JsonUtil.Serialize(kv.Value) : kv.Value.ToString());
                return true;
            }
            if (o.ContainsKey("uc") || o.ContainsKey("v4_prompt") || (o.ContainsKey("prompt") && (o.ContainsKey("steps") || o.ContainsKey("sampler") || o.ContainsKey("scale"))))
            {
                ch.Add("Comment", js);
                return true;
            }
            return false;
        }

        // NovelAI Stealth PNG/RGB LSB decoder (column-major, top-to-bottom)
        private static Chunks ReadStealth(byte[] data)
        {
            try
            {
                using (var ms = new MemoryStream(data))
                using (var bmp = new Bitmap(ms))
                {
                    int w = bmp.Width, h = bmp.Height;
                    if ((long)w * h < 160 || (long)w * h > MAX_PIXELS) return null;
                    bool hasAlpha = (bmp.PixelFormat & PixelFormat.Alpha) != 0;
                    PixelFormat pf = hasAlpha ? PixelFormat.Format32bppArgb : PixelFormat.Format24bppRgb;
                    Bitmap work = bmp.PixelFormat == pf ? bmp : bmp.Clone(new Rectangle(0, 0, w, h), pf);
                    try
                    {
                        BitmapData bd = work.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, pf);
                        try
                        {
                            int stride = Math.Abs(bd.Stride);
                            byte[] raw = new byte[stride * h];
                            Marshal.Copy(bd.Scan0, raw, 0, raw.Length);
                            int bpp = hasAlpha ? 4 : 3;

                            bool[] modes = hasAlpha ? new bool[] { true, false } : new bool[] { false };
                            for (int mi = 0; mi < modes.Length; mi++)
                            {
                                bool alpha = modes[mi];
                                Chunks found = TryStealthMode(raw, stride, w, h, bpp, alpha);
                                if (found != null) return found;
                            }
                        }
                        finally { work.UnlockBits(bd); }
                    }
                    finally { if (work != bmp) work.Dispose(); }
                }
            }
            catch { }
            return null;
        }

        private static byte[] ReadStealthBits(byte[] raw, int stride, int w, int h, int bpp, bool alpha, int bitStart, int nBytes)
        {
            int per = alpha ? 1 : 3;
            long totalBits = (long)w * h * per;
            if ((long)bitStart + (long)nBytes * 8 > totalBits) return null;
            byte[] outBytes = new byte[nBytes];
            int bitIdx = bitStart;
            for (int bi = 0; bi < nBytes; bi++)
            {
                int val = 0;
                for (int b = 0; b < 8; b++)
                {
                    int col = bitIdx / (h * per);
                    int rem = bitIdx % (h * per);
                    int row = alpha ? rem : (rem / 3);
                    int chIdx = alpha ? 3 : (2 - (rem % 3)); // Format32bppArgb/24bppRgb in memory is B,G,R,(A) -> RGB order is R(2), G(1), B(0)!
                    int pxOff = row * stride + col * bpp + chIdx;
                    val = (val << 1) | (raw[pxOff] & 1);
                    bitIdx++;
                }
                outBytes[bi] = (byte)val;
            }
            return outBytes;
        }

        private static Chunks TryStealthMode(byte[] raw, int stride, int w, int h, int bpp, bool alpha)
        {
            byte[] sigBytes = ReadStealthBits(raw, stride, w, h, bpp, alpha, 0, 15);
            if (sigBytes == null) return null;
            string sig = Encoding.ASCII.GetString(sigBytes);
            bool comp;
            if (alpha)
            {
                if (sig == "stealth_pngcomp") comp = true;
                else if (sig == "stealth_pnginfo") comp = false;
                else return null;
            }
            else
            {
                if (sig == "stealth_rgbcomp") comp = true;
                else if (sig == "stealth_rgbinfo") comp = false;
                else return null;
            }
            byte[] lenBytes = ReadStealthBits(raw, stride, w, h, bpp, alpha, 120, 4);
            if (lenBytes == null) return null;
            uint bitLen = ReadBE32(lenBytes, 0);
            int n = (int)(bitLen / 8);
            if (n <= 0 || n > 4 * 1024 * 1024) return null;
            byte[] body = ReadStealthBits(raw, stride, w, h, bpp, alpha, 152, n);
            if (body == null) return null;
            if (comp)
            {
                body = InflateZlibOrGzip(body, 0, body.Length);
                if (body == null) return null;
            }
            string t = Encoding.UTF8.GetString(body).Trim();
            var ch = new Chunks();
            var o = JsonUtil.ParseDict(t);
            if (o != null)
            {
                foreach (var kv in o)
                    if (kv.Value != null && !string.IsNullOrEmpty(kv.Key) && !kv.Key.StartsWith("_"))
                        ch.Set(kv.Key, (kv.Value is Dictionary<string, object> || kv.Value is object[] || kv.Value is List<object>) ? JsonUtil.Serialize(kv.Value) : kv.Value.ToString());
            }
            else
            {
                ch.Set("parameters", Regex.Replace(t, @"[\x00-\x08\x0b\x0c\x0e-\x1f]+", " "));
            }
            return ch;
        }

        private static readonly Dictionary<string, string> A1111_KEYS = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "steps", "步数" }, { "sampler", "采样器" }, { "schedule type", "调度器" }, { "cfg scale", "CFG" },
            { "seed", "种子" }, { "size", "尺寸" }, { "model", "模型" }, { "model hash", "模型哈希" },
            { "denoising strength", "重绘幅度" }, { "clip skip", "Clip Skip" }, { "hires upscale", "高清放大倍数" },
            { "hires upscaler", "高清放大算法" }, { "hires steps", "高清步数" }, { "vae hash", "VAE 哈希" },
            { "version", "版本" }, { "software", "软件" }, { "styles", "风格" }, { "performance", "性能" }
        };

        private static void ParseA1111(string text, MetaOut d)
        {
            text = (text ?? "").Replace("\r\n", "\n").Trim();
            if (text.StartsWith("{") && text.IndexOf("\nSteps: ", StringComparison.Ordinal) < 0) { d.Pos = text; return; }
            int i = text.StartsWith("Steps: ", StringComparison.Ordinal) ? 0 : text.LastIndexOf("\nSteps: ", StringComparison.Ordinal);
            string head = i >= 0 ? text.Substring(0, i) : text;
            string line = i >= 0 ? text.Substring(i).Trim() : "";
            int j = head.StartsWith("Negative prompt:", StringComparison.Ordinal) ? 0 : head.IndexOf("\nNegative prompt:", StringComparison.Ordinal);
            d.Pos = (j >= 0 ? head.Substring(0, j) : head).Trim();
            d.Neg = j >= 0 ? head.Substring(j).Trim().Substring(16).Trim() : "";
            string limLine = line.Length > 20000 ? line.Substring(0, 20000) : line;
            foreach (Match m in Regex.Matches(limLine, @"\s*([A-Za-z][\w \-/.()]{0,60}?)\s*:\s*(""(?:\\.|[^\\""])*""|[^,]*)(?:,|$)"))
            {
                string k = m.Groups[1].Value.Trim();
                string v = m.Groups[2].Value.Trim();
                if (v.Length >= 2 && v[0] == '"' && v[v.Length - 1] == '"')
                    v = v.Substring(1, v.Length - 2).Replace("\\\"", "\"");
                if (!string.IsNullOrEmpty(v) && v != "?")
                {
                    string lbl;
                    if (!A1111_KEYS.TryGetValue(k, out lbl)) lbl = k;
                    d.Param(lbl, v);
                    if (string.IsNullOrEmpty(d.Model) && string.Equals(k, "Model", StringComparison.OrdinalIgnoreCase))
                        d.Model = v;
                }
            }
        }

        private static string NaiModel(Chunks ch, Dictionary<string, object> c)
        {
            Func<string, bool> isBlank = delegate(string s) { string l = (s ?? "").Trim().ToLowerInvariant(); return l == "" || l == "novelai" || l == "cleaned"; };
            string src = ch.Get("Source").Trim();
            if (!isBlank(src)) return src.Length > 80 ? src.Substring(0, 80) : src;
            string cs = Str(c.ContainsKey("source") ? c["source"] : null);
            if (!isBlank(cs)) return cs.Length > 80 ? cs.Substring(0, 80) : cs;
            string mn = Str(c.ContainsKey("model_name") ? c["model_name"] : null);
            if (!string.IsNullOrEmpty(mn)) return mn.Length > 80 ? mn.Substring(0, 80) : mn;
            if (c.ContainsKey("v4_prompt")) return "NovelAI V4+";
            return string.IsNullOrEmpty(src) ? "NovelAI" : src;
        }

        private static string NaiCell(Dictionary<string, object> cc)
        {
            var centers = JsonUtil.AsList(cc != null && cc.ContainsKey("centers") ? cc["centers"] : null);
            var c0 = centers != null && centers.Count > 0 ? centers[0] as Dictionary<string, object> : null;
            if (c0 == null) return "";
            double? x = Num(c0.ContainsKey("x") ? c0["x"] : null);
            double? y = Num(c0.ContainsKey("y") ? c0["y"] : null);
            if (!x.HasValue || !y.HasValue) return "";
            int col = Math.Max(0, Math.Min(4, (int)Math.Round((x.Value - 0.1) / 0.2)));
            int row = Math.Max(0, Math.Min(4, (int)Math.Round((y.Value - 0.1) / 0.2)));
            string cell = "ABCDE"[col].ToString() + (row + 1).ToString(CultureInfo.InvariantCulture);
            if (Math.Abs(x.Value - (0.1 + col * 0.2)) < 0.011 && Math.Abs(y.Value - (0.1 + row * 0.2)) < 0.011) return cell;
            return string.Format(CultureInfo.InvariantCulture, "约 {0}（x {1:F2} · y {2:F2}）", cell, x.Value, y.Value);
        }

        private static void ParseNovelAi(Chunks ch, MetaOut d)
        {
            var c = JsonUtil.ParseDict(ch.Get("Comment")) ?? new Dictionary<string, object>();
            d.Model = NaiModel(ch, c);
            d.Pos = FirstStr(PathGet(c, "v4_prompt", "caption", "base_caption"), c.ContainsKey("prompt") ? c["prompt"] : null, ch.Get("Description"), ch.Get("prompt"));
            d.Neg = FirstStr(PathGet(c, "v4_negative_prompt", "caption", "base_caption"), c.ContainsKey("uc") ? c["uc"] : null, ch.Get("uc"));
            var posChars = JsonUtil.AsList(PathGet(c, "v4_prompt", "caption", "char_captions"));
            var negChars = JsonUtil.AsList(PathGet(c, "v4_negative_prompt", "caption", "char_captions"));
            bool coords = PathGet(c, "v4_prompt", "use_coords") is bool && (bool)PathGet(c, "v4_prompt", "use_coords");
            if (posChars != null)
            {
                for (int i = 0; i < posChars.Count; i++)
                {
                    var pc = posChars[i] as Dictionary<string, object>;
                    if (pc == null) continue;
                    var nc = (negChars != null && i < negChars.Count) ? negChars[i] as Dictionary<string, object> : null;
                    d.Chars.Add(new Dictionary<string, object>
                    {
                        { "prompt", Str(pc.ContainsKey("char_caption") ? pc["char_caption"] : null) },
                        { "negative", nc != null && nc.ContainsKey("char_caption") ? Str(nc["char_caption"]) : "" },
                        { "position", coords ? NaiCell(pc) : "AI 自动" }
                    });
                }
            }
            string w = Str(c.ContainsKey("width") ? c["width"] : null);
            string h = Str(c.ContainsKey("height") ? c["height"] : null);
            if (!string.IsNullOrEmpty(w) && !string.IsNullOrEmpty(h)) d.Param("尺寸", w + " × " + h);
            string[][] pk = new string[][] {
                new string[] { "步数", "steps" }, new string[] { "CFG", "scale" }, new string[] { "CFG Rescale", "cfg_rescale" },
                new string[] { "采样器", "sampler" }, new string[] { "噪声调度", "noise_schedule" }, new string[] { "种子", "seed" }
            };
            for (int i = 0; i < pk.Length; i++) if (c.ContainsKey(pk[i][1])) d.Param(pk[i][0], c[pk[i][1]]);
            if (c.ContainsKey("sm") && c["sm"] is bool && (bool)c["sm"])
                d.Param("SMEA", (c.ContainsKey("sm_dyn") && c["sm_dyn"] is bool && (bool)c["sm_dyn"]) ? "SMEA + DYN" : "SMEA");
            d.Param("软件", ch.Get("Software"));
        }

        private static void ParseComfyUi(Chunks ch, MetaOut d)
        {
            var api = JsonUtil.ParseDict(ch.Get("prompt"));
            if (api != null)
            {
                var posList = new List<string>();
                var negList = new List<string>();
                foreach (var kv in api)
                {
                    var node = kv.Value as Dictionary<string, object>;
                    if (node == null) continue;
                    string ct = Str(node.ContainsKey("class_type") ? node["class_type"] : null).ToLowerInvariant();
                    var inp = JsonUtil.GetDict(node, "inputs");
                    if (inp == null) continue;
                    if (ct.IndexOf("sampler") >= 0)
                    {
                        if (inp.ContainsKey("seed")) d.Param("种子", inp["seed"]);
                        if (inp.ContainsKey("noise_seed")) d.Param("种子", inp["noise_seed"]);
                        if (inp.ContainsKey("steps")) d.Param("步数", inp["steps"]);
                        if (inp.ContainsKey("cfg")) d.Param("CFG", inp["cfg"]);
                        if (inp.ContainsKey("sampler_name")) d.Param("采样器", inp["sampler_name"]);
                        if (inp.ContainsKey("scheduler")) d.Param("调度器", inp["scheduler"]);
                    }
                    if (ct.IndexOf("checkpoint") >= 0 || ct.IndexOf("unet") >= 0 || ct.IndexOf("loader") >= 0)
                    {
                        if (string.IsNullOrEmpty(d.Model) && ct.IndexOf("lora") < 0)
                        {
                            string mn = FirstStr(inp.ContainsKey("ckpt_name") ? inp["ckpt_name"] : null, inp.ContainsKey("unet_name") ? inp["unet_name"] : null);
                            if (!string.IsNullOrEmpty(mn)) d.Model = Path.GetFileNameWithoutExtension(mn);
                        }
                    }
                    if (ct.IndexOf("lora") >= 0 && inp.ContainsKey("lora_name"))
                    {
                        string ln = Str(inp["lora_name"]);
                        if (!string.IsNullOrEmpty(ln) && !string.Equals(ln, "none", StringComparison.OrdinalIgnoreCase))
                            d.Lora(Path.GetFileNameWithoutExtension(ln), inp.ContainsKey("strength_model") ? inp["strength_model"] : (inp.ContainsKey("strength") ? inp["strength"] : ""));
                    }
                    if (ct.IndexOf("cliptextencode") >= 0 || ct.IndexOf("text") >= 0 || ct.IndexOf("prompt") >= 0)
                    {
                        foreach (var ikv in inp)
                        {
                            if (ikv.Value is string)
                            {
                                string sv = ((string)ikv.Value).Trim();
                                if (sv.Length < 2) continue;
                                string kl = ikv.Key.ToLowerInvariant();
                                if (kl.IndexOf("neg") >= 0) { if (!negList.Contains(sv)) negList.Add(sv); }
                                else if (kl.IndexOf("text") >= 0 || kl.IndexOf("prompt") >= 0 || kl.IndexOf("pos") >= 0) { if (!posList.Contains(sv)) posList.Add(sv); }
                            }
                        }
                    }
                }
                if (posList.Count > 0) d.Pos = string.Join("\n\n", posList.ToArray());
                if (negList.Count > 0) d.Neg = string.Join("\n\n", negList.ToArray());
            }
            if (string.IsNullOrEmpty(d.Pos) && !string.IsNullOrEmpty(ch.Get("parameters")))
                ParseA1111(ch.Get("parameters"), d);
        }

        private static void Classify(Chunks ch, MetaOut d)
        {
            if (ch == null || ch.Count == 0) return;
            string cmt = ch.Get("Comment");
            string swSrc = (ch.Get("Software") + " " + ch.Get("Source")).ToLowerInvariant();
            if (swSrc.IndexOf("novelai") >= 0 || (ch.Has("uc") && (ch.Has("prompt") || ch.Has("Description"))) ||
                (cmt.IndexOf("\"uc\"") >= 0 && (cmt.IndexOf("\"prompt\"") >= 0 || cmt.IndexOf("\"v4_prompt\"") >= 0)))
            {
                d.Source = "novelai";
                ParseNovelAi(ch, d);
                return;
            }
            if (ch.Get("prompt").IndexOf("class_type") >= 0 || ch.Get("workflow").IndexOf("\"nodes\"") >= 0)
            {
                d.Source = "comfyui";
                ParseComfyUi(ch, d);
                return;
            }
            string text = ch.Get("parameters");
            if (string.IsNullOrEmpty(text)) text = ch.Get("invokeai_metadata");
            if (string.IsNullOrEmpty(text)) text = ch.Get("Dream");
            if (!string.IsNullOrEmpty(text))
            {
                d.Source = "other_ai";
                ParseA1111(text, d);
            }
        }

        public static Dictionary<string, object> ReadMeta(byte[] b)
        {
            string fmt = DetectFormat(b);
            if (string.IsNullOrEmpty(fmt)) return null;
            var d = new MetaOut();
            Chunks ch = null;
            string blob = "";
            bool look = false, hidden = false;
            try
            {
                if (fmt == "PNG")
                {
                    int ctype, depth;
                    ch = ReadPngChunks(b, out ctype, out depth);
                    look = (ctype == 2 || ctype == 6) && depth == 8;
                }
                else if (fmt == "JPEG") ch = ReadJpegChunks(b, out blob);
                else if (fmt == "WebP") ch = ReadWebpChunks(b, out blob, out look);

                Classify(ch, d);
                if (d.Source == "none" && look)
                {
                    Chunks st = ReadStealth(b);
                    if (st != null)
                    {
                        Classify(st, d);
                        if (d.Source != "none") { ch = st; hidden = true; }
                    }
                }
                if (d.Source == "none" && !string.IsNullOrEmpty(blob))
                {
                    var ch2 = new Chunks();
                    var objs = ExtractJsonObjects(blob, 8);
                    for (int i = 0; i < objs.Count; i++) AbsorbJson(objs[i], null, ch2);
                    if (ch2.Count == 0 && Regex.IsMatch(blob, "steps:", RegexOptions.IgnoreCase) && Regex.IsMatch(blob, "sampler:", RegexOptions.IgnoreCase))
                        ch2.Set("parameters", Regex.Replace(blob, @"[\x00-\x08\x0b\x0c\x0e-\x1f]+", " ").Trim());
                    Classify(ch2, d);
                    if (d.Source != "none") ch = ch2;
                }

                foreach (Match m in Regex.Matches(d.Pos ?? "", @"<(?:lora|lyco|lycoris|hypernet):([^:>]+)(?::([\-+]?[\d.]+))?[^>]*>", RegexOptions.IgnoreCase))
                    d.Lora(m.Groups[1].Value, m.Groups[2].Value);

                if (!string.IsNullOrEmpty(d.Model))
                {
                    var newP = new List<string[]> { new string[] { "模型", d.Model } };
                    for (int i = 0; i < d.Params.Count; i++) if (d.Params[i][0] != "模型") newP.Add(d.Params[i]);
                    d.Params.Clear();
                    d.Params.AddRange(newP);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("imgmeta", "解析元数据异常：" + ex.Message);
            }

            string raw = "";
            if (d.Source != "none" && ch != null)
            {
                var parts = new List<string>();
                foreach (var kv in ch.Items())
                {
                    if (string.Equals(kv.Item1, "workflow", StringComparison.OrdinalIgnoreCase) && ch.Has("prompt")) continue;
                    string v = kv.Item2.Length > RAW_LIMIT ? kv.Item2.Substring(0, RAW_LIMIT) : kv.Item2;
                    parts.Add(kv.Item1 + ":\n" + v);
                }
                raw = string.Join("\n\n", parts.ToArray());
            }
            string wf = "";
            if (d.Source == "comfyui" && ch != null)
            {
                string w1 = ch.Get("workflow").Trim();
                string w2 = ch.Get("prompt").Trim();
                if (w1.StartsWith("{")) wf = w1;
                else if (w2.StartsWith("{")) wf = w2;
            }
            return new Dictionary<string, object>
            {
                { "source", d.Source }, { "format", fmt }, { "stealth", hidden }, { "model", d.Model },
                { "positive", d.Pos }, { "negative", d.Neg }, { "characters", d.Chars }, { "loras", d.Loras },
                { "params", d.Params }, { "gens", d.Gens }, { "raw", raw }, { "workflow", wf }
            };
        }

        public static string HasMeta(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
            try
            {
                var m = ReadMeta(File.ReadAllBytes(path));
                if (m == null) return "";
                string src = JsonUtil.GetStr(m, "source", "none");
                return src == "none" ? "" : src;
            }
            catch { return ""; }
        }
    }
}
