using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace KokomiCollector
{
    public static class Transfer
    {
        public const string CARD_FORMAT = "kokomi-cards";
        public const int SCHEMA_VERSION = 1;
        private static readonly Regex ILLEGAL_XML = new Regex(@"[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]", RegexOptions.Compiled);
        private static readonly Regex MD5_RE = new Regex(@"^[0-9a-f]{32}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly HashSet<string> IMG_EXTS = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".jfif"
        };

        private static string CleanXml(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return ILLEGAL_XML.Replace(s, "");
        }

        private static string XmlEscape(string s)
        {
            s = CleanXml(s);
            if (s.Length == 0) return "";
            var sb = new StringBuilder(s.Length + 16);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '&') sb.Append("&amp;");
                else if (c == '<') sb.Append("&lt;");
                else if (c == '>') sb.Append("&gt;");
                else if (c == '"') sb.Append("&quot;");
                else if (c == '\'') sb.Append("&apos;");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string OneLinePrompt(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string s = text.Replace("\r\n", "\n").Replace("\r", "\n");
            string[] lines = s.Split('\n');
            var parts = new List<string>(lines.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                string t = lines[i].Trim();
                if (t.Length > 0) parts.Add(t);
            }
            return string.Join(" ", parts.ToArray());
        }

        private static List<Dictionary<string, object>> MergePreviewItems(List<List<Dictionary<string, object>>> lists)
        {
            var merged = new List<Dictionary<string, object>>();
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < lists.Count; i++)
            {
                var lst = lists[i];
                if (lst == null) continue;
                for (int j = 0; j < lst.Count; j++)
                {
                    var it = lst[j];
                    string f = JsonUtil.GetStr(it, "file").Replace('\\', '/');
                    if (string.IsNullOrEmpty(f) || !seenFiles.Add(f)) continue;
                    var copy = new Dictionary<string, object>(it);
                    copy["file"] = f;
                    merged.Add(copy);
                }
            }
            merged.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                long ta = JsonUtil.GetLong(a, "at", 0), tb = JsonUtil.GetLong(b, "at", 0);
                int cmp = tb.CompareTo(ta);
                return cmp != 0 ? cmp : string.CompareOrdinal(JsonUtil.GetStr(b, "file"), JsonUtil.GetStr(a, "file"));
            });
            return merged;
        }

        private static Dictionary<string, object> MergeSrcDicts(List<Dictionary<string, object>> srcs)
        {
            var md5s = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offs = new List<object>();
            var seenOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, object> bse = null;

            for (int i = 0; i < srcs.Count; i++)
            {
                var s = srcs[i];
                if (s == null) continue;
                if (bse == null) bse = new Dictionary<string, object>(s);
                var ml = JsonUtil.AsList(s.ContainsKey("md5s") ? s["md5s"] : null);
                if (ml != null)
                {
                    for (int j = 0; j < ml.Count; j++)
                    {
                        string m = ml[j] == null ? "" : ml[j].ToString().ToLowerInvariant();
                        if (MD5_RE.IsMatch(m) && seen.Add(m)) md5s.Add(m);
                    }
                }
                var ol = JsonUtil.AsList(s.ContainsKey("off") ? s["off"] : null);
                if (ol != null)
                {
                    for (int j = 0; j < ol.Count; j++)
                    {
                        var od = ol[j] as Dictionary<string, object>;
                        if (od == null) continue;
                        string m = JsonUtil.GetStr(od, "m").ToLowerInvariant();
                        if (MD5_RE.IsMatch(m) && !seen.Contains(m) && seenOff.Add(m))
                        {
                            var copy = new Dictionary<string, object>(od);
                            copy["m"] = m;
                            offs.Add(copy);
                        }
                    }
                }
            }
            if (md5s.Count == 0 && offs.Count == 0) return null;
            var outD = new Dictionary<string, object>(bse ?? new Dictionary<string, object>());
            outD.Remove("meta");
            outD.Remove("plain");
            outD["md5s"] = md5s;
            if (offs.Count > 0) outD["off"] = offs;
            else outD.Remove("off");
            return outD;
        }

        public static List<Dictionary<string, object>> CollectExportCards(Store store, bool favOnly)
        {
            List<Dictionary<string, object>> rawRows;
            Dictionary<string, ImgMetaRecord> metaMap;
            lock (store.SyncRoot)
            {
                rawRows = store.Db.QueryRows("SELECT * FROM messages WHERE is_prompt=1 AND kind<>'deleted' ORDER BY id ASC");
                metaMap = new Dictionary<string, ImgMetaRecord>(store.ImgMeta, StringComparer.OrdinalIgnoreCase);
            }

            var groups = new Dictionary<string, List<Dictionary<string, object>>>(StringComparer.Ordinal);
            var orderKeys = new List<string>();
            for (int i = 0; i < rawRows.Count; i++)
            {
                var r = rawRows[i];
                string txt = JsonUtil.GetStr(r, "text");
                string th = JsonUtil.GetStr(r, "text_hash").Trim();
                if (th.Length == 0) th = Store.TextHash(txt);
                List<Dictionary<string, object>> grp;
                if (!groups.TryGetValue(th, out grp))
                {
                    grp = new List<Dictionary<string, object>>();
                    groups[th] = grp;
                    orderKeys.Add(th);
                }
                grp.Add(r);
            }

            var cards = new List<Dictionary<string, object>>(orderKeys.Count);
            for (int gi = 0; gi < orderKeys.Count; gi++)
            {
                string th = orderKeys[gi];
                var grp = groups[th];
                var bse = grp[0];
                bool fav = false;
                long favAt = 0, lastT = 0, manualAt = 0;
                for (int i = 0; i < grp.Count; i++)
                {
                    var x = grp[i];
                    if (JsonUtil.GetInt(x, "fav", 0) != 0)
                    {
                        fav = true;
                        long fa = JsonUtil.GetLong(x, "fav_at", 0);
                        if (fa > favAt) favAt = fa;
                    }
                    long t = JsonUtil.GetLong(x, "ts", 0);
                    if (t == 0) t = JsonUtil.GetLong(x, "captured_at", 0);
                    if (t > lastT) lastT = t;
                    long ma = (long)JsonUtil.GetDouble(x, "nai_manual_at", 0);
                    if (ma > manualAt) manualAt = ma;
                }
                if (favOnly && !fav) continue;

                Func<string, string> pick = delegate(string f)
                {
                    for (int i = 0; i < grp.Count; i++)
                    {
                        string v = JsonUtil.GetStr(grp[i], f);
                        if (!string.IsNullOrEmpty(v)) return v;
                    }
                    return JsonUtil.GetStr(bse, f);
                };

                var tags = new List<string>();
                for (int i = 0; i < grp.Count; i++)
                {
                    var tl = JsonUtil.ParseStringList(JsonUtil.GetStr(grp[i], "tags"));
                    if (tl.Count > 0) { tags = tl; break; }
                }
                var notes = new List<string>();
                for (int i = 0; i < grp.Count; i++)
                {
                    string n = JsonUtil.GetStr(grp[i], "note").Trim();
                    if (n.Length > 0 && !notes.Contains(n)) notes.Add(n);
                }
                var pvLists = new List<List<Dictionary<string, object>>>();
                var srcList = new List<Dictionary<string, object>>();
                var dupChats = new List<string>();
                for (int i = 0; i < grp.Count; i++)
                {
                    var x = grp[i];
                    string pvRaw = JsonUtil.GetStr(x, "nai_preview");
                    if (pvRaw.Length > 0) pvLists.Add(ImageService.PreviewItems(JsonUtil.ParseDict(pvRaw)));
                    string srcRaw = JsonUtil.GetStr(x, "src");
                    if (srcRaw.Length > 0) srcList.Add(JsonUtil.ParseDict(srcRaw));
                    string c = JsonUtil.GetStr(x, "chat");
                    if (c.Length > 0 && !dupChats.Contains(c)) dupChats.Add(c);
                }
                var pvItems = MergePreviewItems(pvLists);
                var naiPreview = pvItems.Count > 0 ? ImageService.PackPreviews(pvItems, null) : null;
                var srcMerged = MergeSrcDicts(srcList);

                var cardMeta = new Dictionary<string, object>();
                if (srcMerged != null)
                {
                    var allM = new List<string>();
                    var ml = JsonUtil.AsList(srcMerged.ContainsKey("md5s") ? srcMerged["md5s"] : null);
                    if (ml != null) foreach (object m in ml) if (m != null) allM.Add(m.ToString().ToLowerInvariant());
                    var ol = JsonUtil.AsList(srcMerged.ContainsKey("off") ? srcMerged["off"] : null);
                    if (ol != null) foreach (object o in ol) { var od = o as Dictionary<string, object>; if (od != null) allM.Add(JsonUtil.GetStr(od, "m").ToLowerInvariant()); }
                    for (int i = 0; i < allM.Count; i++)
                    {
                        ImgMetaRecord mr;
                        if (metaMap.TryGetValue(allM[i], out mr) && (!string.IsNullOrEmpty(mr.Source) || mr.Mix != 0))
                            cardMeta[allM[i]] = new Dictionary<string, object> { { "source", mr.Source }, { "mix", mr.Mix } };
                    }
                }

                long tsVal = JsonUtil.GetLong(bse, "ts", 0);
                long capVal = JsonUtil.GetLong(bse, "captured_at", lastT > 0 ? lastT : JsonUtil.UnixNow());
                cards.Add(new Dictionary<string, object>
                {
                    { "id", JsonUtil.GetLong(bse, "id", 0) },
                    { "text_hash", th },
                    { "text", JsonUtil.GetStr(bse, "text") },
                    { "chat", JsonUtil.GetStr(bse, "chat") },
                    { "msg_id", JsonUtil.GetStr(bse, "msg_id") },
                    { "sender", JsonUtil.GetStr(bse, "sender") },
                    { "is_self", JsonUtil.GetInt(bse, "is_self", 0) },
                    { "ts", tsVal > 0 ? (object)tsVal : null },
                    { "ts_label", JsonUtil.GetStr(bse, "ts_label") },
                    { "captured_at", capVal },
                    { "last_t", lastT },
                    { "reply", JsonUtil.GetStr(bse, "reply") },
                    { "score", JsonUtil.GetInt(bse, "score", 0) },
                    { "rule_cat", JsonUtil.GetStr(bse, "rule_cat") },
                    { "is_prompt", 1 },
                    { "judged_by", string.IsNullOrEmpty(pick("judged_by")) ? "rule" : pick("judged_by") },
                    { "ai_state", string.IsNullOrEmpty(pick("ai_state")) ? "done" : pick("ai_state") },
                    { "category", pick("category") },
                    { "title", pick("title") },
                    { "summary", pick("summary") },
                    { "tags", tags },
                    { "confidence", bse.ContainsKey("confidence") ? bse["confidence"] : null },
                    { "fav", fav ? 1 : 0 },
                    { "fav_at", favAt > 0 ? (object)favAt : null },
                    { "note", string.Join("\n", notes.ToArray()) },
                    { "dup_count", grp.Count },
                    { "dup_chats", dupChats },
                    { "nai_state", pvItems.Count > 0 ? "done" : pick("nai_state") },
                    { "nai_manual_at", manualAt > 0 ? (object)manualAt : null },
                    { "nai_preview", naiPreview },
                    { "src_state", (srcMerged != null && JsonUtil.AsList(srcMerged["md5s"]).Count > 0) ? "linked" : pick("src_state") },
                    { "src", srcMerged },
                    { "img_meta", cardMeta }
                });
            }

            cards.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                long ka = favOnly ? JsonUtil.GetLong(a, "fav_at", JsonUtil.GetLong(a, "last_t", 0)) : JsonUtil.GetLong(a, "last_t", 0);
                long kb = favOnly ? JsonUtil.GetLong(b, "fav_at", JsonUtil.GetLong(b, "last_t", 0)) : JsonUtil.GetLong(b, "last_t", 0);
                int c = kb.CompareTo(ka);
                return c != 0 ? c : JsonUtil.GetLong(b, "id", 0).CompareTo(JsonUtil.GetLong(a, "id", 0));
            });
            return cards;
        }

        // 1. TXT Export
        public static byte[] ExportTxt(Store store, bool favOnly, out string fileName)
        {
            var cards = CollectExportCards(store, favOnly);
            var sb = new StringBuilder();
            for (int i = 0; i < cards.Count; i++)
            {
                string line = OneLinePrompt(JsonUtil.GetStr(cards[i], "text"));
                if (line.Length > 0) sb.Append(line).Append("\r\n");
            }
            fileName = string.Format("提示词{0}_{1:yyMMdd_HHmm}.txt", favOnly ? "_仅收藏" : "", DateTime.Now);
            return new UTF8Encoding(false).GetBytes(sb.ToString());
        }

        // 2. Native OpenXML XLSX Export with embedded JPEG thumbnails
        private sealed class ExcelPic
        {
            public int Row0;  // 0-based
            public int Col0;  // 1=B, 2=C
            public int WidthPx;
            public int HeightPx;
            public int ImgId; // 1-based
            public byte[] Jpeg;
        }

        public static string ExportExcel(Store store, string dataDir, ImageService imgSvc, bool favOnly, out string fileName)
        {
            var cards = CollectExportCards(store, favOnly);
            string tmpDir = Path.Combine(AppPaths.CacheDir(dataDir), "export_tmp");
            Directory.CreateDirectory(tmpDir);
            string tmpPath = Path.Combine(tmpDir, "excel_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".xlsx");

            var pics = new List<ExcelPic>();
            var sheetRows = new StringBuilder(Math.Max(4096, cards.Count * 512));
            string[] headers = new string[] { "提示词", "生成图", "群友图", "标题", "收藏", "概括", "关键词", "备注", "群", "发送者", "时间" };
            double[] widths = new double[] { 58, 32, 32, 22, 7, 34, 22, 22, 20, 16, 18 };
            string[] colLetters = new string[] { "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K" };

            sheetRows.Append("<row r=\"1\" ht=\"24\" customHeight=\"1\">");
            for (int c = 0; c < headers.Length; c++)
                sheetRows.Append("<c r=\"").Append(colLetters[c]).Append("1\" t=\"inlineStr\" s=\"1\"><is><t>").Append(XmlEscape(headers[c])).Append("</t></is></c>");
            sheetRows.Append("</row>");

            for (int i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                int rowNum = i + 2;
                long ts = JsonUtil.GetLong(card, "last_t", 0);
                if (ts == 0) ts = JsonUtil.GetLong(card, "ts", JsonUtil.GetLong(card, "captured_at", 0));
                string tstr = ts > 0 ? JsonUtil.UnixToLocal(ts).ToString("yyyy-MM-dd HH:mm") : "";
                var tagsObj = card["tags"] as List<string>;
                string tagsStr = tagsObj != null ? string.Join("、", tagsObj.ToArray()) : "";
                string[] vals = new string[]
                {
                    JsonUtil.GetStr(card, "text"), "", "", JsonUtil.GetStr(card, "title"),
                    JsonUtil.GetInt(card, "fav", 0) != 0 ? "★" : "", JsonUtil.GetStr(card, "summary"),
                    tagsStr, JsonUtil.GetStr(card, "note"), JsonUtil.GetStr(card, "chat"),
                    JsonUtil.GetStr(card, "sender"), tstr
                };

                int maxImgH = 0;
                // Preview image -> Col B (index 1)
                string pvPath = ResolveCardPreviewPath(card, imgSvc);
                if (!string.IsNullOrEmpty(pvPath))
                {
                    int w, h;
                    byte[] jpg = ImageService.EncodeJpegThumbMaxBox(pvPath, 210, 86, out w, out h);
                    if (jpg != null && w > 0 && h > 0)
                    {
                        pics.Add(new ExcelPic { Row0 = rowNum - 1, Col0 = 1, WidthPx = w, HeightPx = h, ImgId = pics.Count + 1, Jpeg = jpg });
                        if (h > maxImgH) maxImgH = h;
                    }
                }
                // Source image -> Col C (index 2)
                string srcPath = ResolveCardSrcPath(card, imgSvc, store);
                if (!string.IsNullOrEmpty(srcPath))
                {
                    int w, h;
                    byte[] jpg = ImageService.EncodeJpegThumbMaxBox(srcPath, 210, 86, out w, out h);
                    if (jpg != null && w > 0 && h > 0)
                    {
                        pics.Add(new ExcelPic { Row0 = rowNum - 1, Col0 = 2, WidthPx = w, HeightPx = h, ImgId = pics.Count + 1, Jpeg = jpg });
                        if (h > maxImgH) maxImgH = h;
                    }
                }

                int rowH;
                if (maxImgH > 0) rowH = Math.Max(164, (int)(maxImgH * 0.78) + 12);
                else
                {
                    string txt = vals[0];
                    int nl = 1;
                    for (int k = 0; k < txt.Length; k++) if (txt[k] == '\n') nl++;
                    int est = Math.Max(2, Math.Max(nl, txt.Length / 52 + 1));
                    rowH = Math.Min(140, Math.Max(32, est * 16));
                }

                sheetRows.Append("<row r=\"").Append(rowNum).Append("\" ht=\"").Append(rowH).Append("\" customHeight=\"1\">");
                for (int c = 0; c < vals.Length; c++)
                {
                    string v = vals[c];
                    if (v.Length == 0) continue;
                    int style = (c == 1 || c == 2 || c == 4 || c == 10) ? 3 : 2;
                    sheetRows.Append("<c r=\"").Append(colLetters[c]).Append(rowNum).Append("\" t=\"inlineStr\" s=\"").Append(style).Append("\"><is><t xml:space=\"preserve\">")
                             .Append(XmlEscape(v)).Append("</t></is></c>");
                }
                sheetRows.Append("</row>");
            }

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                bool hasPics = pics.Count > 0;
                // [Content_Types].xml
                WriteZipString(zip, "[Content_Types].xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                    "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                    "<Default Extension=\"jpg\" ContentType=\"image/jpeg\"/>" +
                    "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                    "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                    "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                    (hasPics ? "<Override PartName=\"/xl/drawings/drawing1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.drawing+xml\"/>" : "") +
                    "</Types>");

                WriteZipString(zip, "_rels/.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                    "</Relationships>");

                WriteZipString(zip, "xl/workbook.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                    "<sheets><sheet name=\"提示词与图片\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");

                WriteZipString(zip, "xl/_rels/workbook.xml.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>" +
                    "</Relationships>");

                WriteZipString(zip, "xl/styles.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                    "<fonts count=\"2\">" +
                    "<font><sz val=\"10\"/><name val=\"Microsoft YaHei\"/></font>" +
                    "<font><b/><sz val=\"10\"/><color rgb=\"FFFFFFFF\"/><name val=\"Microsoft YaHei\"/></font>" +
                    "</fonts>" +
                    "<fills count=\"3\">" +
                    "<fill><patternFill patternType=\"none\"/></fill>" +
                    "<fill><patternFill patternType=\"gray125\"/></fill>" +
                    "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF1E293B\"/><bgColor rgb=\"FF1E293B\"/></patternFill></fill>" +
                    "</fills>" +
                    "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
                    "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
                    "<cellXfs count=\"4\">" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
                    "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyAlignment=\"1\"><alignment horizontal=\"left\" vertical=\"top\" wrapText=\"1\"/></xf>" +
                    "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
                    "</cellXfs><cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>");

                var colsXml = new StringBuilder("<cols>");
                for (int c = 0; c < widths.Length; c++)
                    colsXml.AppendFormat(CultureInfo.InvariantCulture, "<col min=\"{0}\" max=\"{0}\" width=\"{1}\" customWidth=\"1\"/>", c + 1, widths[c]);
                colsXml.Append("</cols>");

                string lastRef = "K" + Math.Max(1, cards.Count + 1);
                WriteZipString(zip, "xl/worksheets/sheet1.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                    "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                    "<sheetViews><sheetView tabSelected=\"1\" workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>" +
                    colsXml.ToString() +
                    "<sheetData>" + sheetRows.ToString() + "</sheetData>" +
                    "<autoFilter ref=\"A1:" + lastRef + "\"/>" +
                    (hasPics ? "<drawing r:id=\"rId1\"/>" : "") +
                    "</worksheet>");

                if (hasPics)
                {
                    WriteZipString(zip, "xl/worksheets/_rels/sheet1.xml.rels",
                        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                        "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing\" Target=\"../drawings/drawing1.xml\"/>" +
                        "</Relationships>");

                    var drwXml = new StringBuilder();
                    drwXml.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                    drwXml.Append("<xdr:wsDr xmlns:xdr=\"http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
                    var drwRels = new StringBuilder();
                    drwRels.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
                    drwRels.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");

                    for (int pi = 0; pi < pics.Count; pi++)
                    {
                        ExcelPic pic = pics[pi];
                        string rId = "rId" + pic.ImgId;
                        string mediaName = "image" + pic.ImgId + ".jpg";
                        long cx = (long)pic.WidthPx * 9525L;
                        long cy = (long)pic.HeightPx * 9525L;

                        drwRels.AppendFormat("<Relationship Id=\"{0}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/image\" Target=\"../media/{1}\"/>", rId, mediaName);
                        drwXml.AppendFormat(
                            "<xdr:oneCellAnchor><xdr:from><xdr:col>{0}</xdr:col><xdr:colOff>38100</xdr:colOff><xdr:row>{1}</xdr:row><xdr:rowOff>38100</xdr:rowOff></xdr:from>" +
                            "<xdr:ext cx=\"{2}\" cy=\"{3}\"/>" +
                            "<xdr:pic><xdr:nvPicPr><xdr:cNvPr id=\"{4}\" name=\"Pic{4}\"/><xdr:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></xdr:cNvPicPr></xdr:nvPicPr>" +
                            "<xdr:blipFill><a:blip r:embed=\"{5}\"/><a:stretch><a:fillRect/></a:stretch></xdr:blipFill>" +
                            "<xdr:spPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"{2}\" cy=\"{3}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></xdr:spPr></xdr:pic>" +
                            "<xdr:clientData/></xdr:oneCellAnchor>",
                            pic.Col0, pic.Row0, cx, cy, pic.ImgId + 1, rId);

                        var me = zip.CreateEntry("xl/media/" + mediaName, CompressionLevel.NoCompression);
                        using (var ms = me.Open()) ms.Write(pic.Jpeg, 0, pic.Jpeg.Length);
                    }
                    drwXml.Append("</xdr:wsDr>");
                    drwRels.Append("</Relationships>");
                    WriteZipString(zip, "xl/drawings/drawing1.xml", drwXml.ToString());
                    WriteZipString(zip, "xl/drawings/_rels/drawing1.xml.rels", drwRels.ToString());
                }
            }

            fileName = string.Format("提示词与图片{0}_{1:yyMMdd_HHmm}.xlsx", favOnly ? "_仅收藏" : "", DateTime.Now);
            return tmpPath;
        }

        private static void WriteZipString(ZipArchive zip, string entryName, string content)
        {
            var e = zip.CreateEntry(entryName, CompressionLevel.Optimal);
            byte[] b = new UTF8Encoding(false).GetBytes(content);
            using (var s = e.Open()) s.Write(b, 0, b.Length);
        }

        private static string ResolveCardPreviewPath(Dictionary<string, object> card, ImageService imgSvc)
        {
            var pv = card.ContainsKey("nai_preview") ? card["nai_preview"] as Dictionary<string, object> : null;
            var items = ImageService.PreviewItems(pv);
            for (int i = 0; i < items.Count; i++)
            {
                string p = imgSvc.PreviewPathOf(JsonUtil.GetStr(items[i], "file"));
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            }
            return null;
        }

        private static string ResolveCardSrcPath(Dictionary<string, object> card, ImageService imgSvc, Store store)
        {
            var src = card.ContainsKey("src") ? card["src"] as Dictionary<string, object> : null;
            if (src == null) return null;
            var md5s = JsonUtil.AsList(src.ContainsKey("md5s") ? src["md5s"] : null);
            if (md5s == null) return null;
            for (int i = 0; i < md5s.Count; i++)
            {
                string ml = md5s[i] == null ? "" : md5s[i].ToString().ToLowerInvariant();
                if (!MD5_RE.IsMatch(ml)) continue;
                bool wantPlain = store.GetImgMeta(ml).Mix == 1;
                string p = imgSvc.ShownPath(ml, wantPlain);
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            }
            return null;
        }

        // 3. .kokomi.zip Export
        public static string ExportCardsPackage(Store store, string dataDir, ImageService imgSvc, bool favOnly, out string fileName)
        {
            var cards = CollectExportCards(store, favOnly);
            string tmpDir = Path.Combine(AppPaths.CacheDir(dataDir), "export_tmp");
            Directory.CreateDirectory(tmpDir);
            string tmpPath = Path.Combine(tmpDir, "cards_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".kokomi.zip");

            var seenArc = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int nPv = 0, nSrc = 0, nRestored = 0, nFavs = 0;

            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var exportCards = new List<Dictionary<string, object>>(cards.Count);
                for (int ci = 0; ci < cards.Count; ci++)
                {
                    var c = new Dictionary<string, object>(cards[ci]);
                    if (JsonUtil.GetInt(c, "fav", 0) != 0) nFavs++;
                    var archived = new List<string>();

                    var pvItems = ImageService.PreviewItems(c.ContainsKey("nai_preview") ? c["nai_preview"] as Dictionary<string, object> : null);
                    var cleanPv = new List<Dictionary<string, object>>();
                    for (int i = 0; i < pvItems.Count; i++)
                    {
                        var it = new Dictionary<string, object>(pvItems[i]);
                        string rel = JsonUtil.GetStr(it, "file").Replace('\\', '/');
                        string p = imgSvc.PreviewPathOf(rel);
                        if (!string.IsNullOrEmpty(p) && File.Exists(p))
                        {
                            string arc = AppPaths.PREVIEWS_DIR + "/" + rel;
                            if (seenArc.Add(arc)) { WriteZipFileStream(zip, p, arc); nPv++; }
                            archived.Add(arc);
                        }
                        cleanPv.Add(it);
                    }
                    if (cleanPv.Count > 0) c["nai_preview"] = ImageService.PackPreviews(cleanPv, null);

                    var src = c.ContainsKey("src") ? c["src"] as Dictionary<string, object> : null;
                    if (src != null)
                    {
                        var allM = new List<string>();
                        var ml = JsonUtil.AsList(src.ContainsKey("md5s") ? src["md5s"] : null);
                        if (ml != null) foreach (object m in ml) if (m != null) allM.Add(m.ToString().ToLowerInvariant());
                        var ol = JsonUtil.AsList(src.ContainsKey("off") ? src["off"] : null);
                        if (ol != null) foreach (object o in ol) { var od = o as Dictionary<string, object>; if (od != null) allM.Add(JsonUtil.GetStr(od, "m").ToLowerInvariant()); }
                        for (int i = 0; i < allM.Count; i++)
                        {
                            string m = allM[i];
                            if (!MD5_RE.IsMatch(m)) continue;
                            string sp = imgSvc.SavedPath(m);
                            if (!string.IsNullOrEmpty(sp) && File.Exists(sp))
                            {
                                string ext = Path.GetExtension(sp).ToLowerInvariant();
                                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                                string arc = AppPaths.IMAGES_DIR + "/" + m + ext;
                                if (seenArc.Add(arc)) { WriteZipFileStream(zip, sp, arc); nSrc++; }
                                archived.Add(arc);
                            }
                            string rp = imgSvc.PlainPath(m);
                            if (!string.IsNullOrEmpty(rp) && File.Exists(rp))
                            {
                                string arc = AppPaths.RESTORED_DIR + "/" + m + ".png";
                                if (seenArc.Add(arc)) { WriteZipFileStream(zip, rp, arc); nRestored++; }
                                archived.Add(arc);
                            }
                        }
                    }
                    c["files"] = archived;
                    exportCards.Add(c);
                }

                var manifest = new Dictionary<string, object>
                {
                    { "format", CARD_FORMAT }, { "schema_version", SCHEMA_VERSION }, { "app_version", AppSettings.APP_VERSION },
                    { "exported_at", JsonUtil.UnixNow() }, { "fav_only", favOnly },
                    { "counts", new Dictionary<string, object>
                        { { "cards", exportCards.Count }, { "favs", nFavs }, { "previews", nPv }, { "src_images", nSrc }, { "restored_images", nRestored } }
                    }
                };
                WriteZipString(zip, "manifest.json", JsonUtil.Serialize(manifest));
                WriteZipString(zip, "cards.json", JsonUtil.Serialize(exportCards));
            }

            fileName = string.Format("扣扣米卡片数据{0}_{1:yyMMdd_HHmm}.kokomi.zip", favOnly ? "_仅收藏" : "", DateTime.Now);
            return tmpPath;
        }

        private static void WriteZipFileStream(ZipArchive zip, string diskPath, string arcName)
        {
            var e = zip.CreateEntry(arcName, CompressionLevel.NoCompression);
            using (var src = new FileStream(diskPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = e.Open())
            {
                src.CopyTo(dst, 262144);
            }
        }

        // 4. Import (.kokomi.zip / .json)
        public static string StagingDir(string dataDir)
        {
            string d = Path.Combine(AppPaths.CacheDir(dataDir), "import_staging");
            Directory.CreateDirectory(d);
            return d;
        }

        public static void CleanupStaleStaging(string dataDir)
        {
            try
            {
                string d = StagingDir(dataDir);
                DateTime cutoff = DateTime.UtcNow.AddMinutes(-30);
                foreach (string f in Directory.GetFiles(d))
                    try { if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f); } catch { }
            }
            catch { }
        }

        private static bool IsZipFile(string path)
        {
            try
            {
                byte[] b = new byte[4];
                using (var fs = File.OpenRead(path))
                    if (fs.Read(b, 0, 4) == 4) return b[0] == 'P' && b[1] == 'K';
            }
            catch { }
            return false;
        }

        private static Dictionary<string, object> NormalizeIncomingCard(Dictionary<string, object> raw)
        {
            if (raw == null) return null;
            string text = JsonUtil.GetStr(raw, "text").Trim();
            if (text.Length == 0) return null;
            string th = JsonUtil.GetStr(raw, "text_hash").Trim().ToLowerInvariant();
            if (th.Length == 0) th = Store.TextHash(text);

            var tags = new List<string>();
            object rawTags = raw.ContainsKey("tags") ? raw["tags"] : null;
            var tl = JsonUtil.AsList(rawTags);
            if (tl != null)
            {
                for (int i = 0; i < tl.Count; i++) { string s = tl[i] == null ? "" : tl[i].ToString().Trim(); if (s.Length > 0) tags.Add(s); }
            }
            else if (rawTags is string)
            {
                var parsed = JsonUtil.ParseStringList((string)rawTags);
                if (parsed.Count > 0) tags = parsed;
                else
                {
                    foreach (string s in Regex.Split((string)rawTags, @"[,，、\n]+"))
                        if (s.Trim().Length > 0) tags.Add(s.Trim());
                }
            }

            var pvDict = raw.ContainsKey("nai_preview") ? (raw["nai_preview"] as Dictionary<string, object> ?? JsonUtil.ParseDict(JsonUtil.GetStr(raw, "nai_preview"))) : null;
            var pvItems = ImageService.PreviewItems(pvDict);
            var srcDict = raw.ContainsKey("src") ? (raw["src"] as Dictionary<string, object> ?? JsonUtil.ParseDict(JsonUtil.GetStr(raw, "src"))) : null;
            var src = srcDict != null ? MergeSrcDicts(new List<Dictionary<string, object>> { srcDict }) : null;

            long ts = JsonUtil.GetLong(raw, "ts", 0);
            long cap = JsonUtil.GetLong(raw, "captured_at", ts > 0 ? ts : JsonUtil.GetLong(raw, "last_t", JsonUtil.UnixNow()));
            int fav = JsonUtil.GetBool(raw, "fav", false) ? 1 : 0;
            long favAt = JsonUtil.GetLong(raw, "fav_at", fav != 0 ? cap : 0);

            return new Dictionary<string, object>
            {
                { "text_hash", th }, { "text", text },
                { "chat", string.IsNullOrEmpty(JsonUtil.GetStr(raw, "chat")) ? "导入的卡片" : JsonUtil.GetStr(raw, "chat") },
                { "msg_id", string.IsNullOrEmpty(JsonUtil.GetStr(raw, "msg_id")) ? ("imp_" + th.Substring(0, Math.Min(12, th.Length)) + "_" + cap) : JsonUtil.GetStr(raw, "msg_id") },
                { "sender", JsonUtil.GetStr(raw, "sender") }, { "is_self", JsonUtil.GetBool(raw, "is_self", false) ? 1 : 0 },
                { "ts", ts > 0 ? (object)ts : null }, { "ts_label", JsonUtil.GetStr(raw, "ts_label") }, { "captured_at", cap },
                { "reply", JsonUtil.GetStr(raw, "reply") }, { "score", JsonUtil.GetInt(raw, "score", 80) },
                { "rule_cat", string.IsNullOrEmpty(JsonUtil.GetStr(raw, "rule_cat")) ? "绘画" : JsonUtil.GetStr(raw, "rule_cat") },
                { "judged_by", string.IsNullOrEmpty(JsonUtil.GetStr(raw, "judged_by")) ? "user" : JsonUtil.GetStr(raw, "judged_by") },
                { "ai_state", string.IsNullOrEmpty(JsonUtil.GetStr(raw, "ai_state")) ? "done" : JsonUtil.GetStr(raw, "ai_state") },
                { "category", string.IsNullOrEmpty(JsonUtil.GetStr(raw, "category")) ? "绘画" : JsonUtil.GetStr(raw, "category") },
                { "title", JsonUtil.GetStr(raw, "title") }, { "summary", JsonUtil.GetStr(raw, "summary") },
                { "tags", tags }, { "confidence", raw.ContainsKey("confidence") ? raw["confidence"] : null },
                { "fav", fav }, { "fav_at", favAt > 0 ? (object)favAt : null }, { "note", JsonUtil.GetStr(raw, "note") },
                { "nai_state", pvItems.Count > 0 ? "done" : JsonUtil.GetStr(raw, "nai_state") },
                { "nai_manual_at", JsonUtil.GetLong(raw, "nai_manual_at", 0) > 0 ? (object)JsonUtil.GetLong(raw, "nai_manual_at", 0) : null },
                { "nai_items", pvItems }, { "src", src },
                { "src_state", (src != null && JsonUtil.AsList(src["md5s"]).Count > 0) ? "linked" : JsonUtil.GetStr(raw, "src_state") },
                { "img_meta", raw.ContainsKey("img_meta") ? raw["img_meta"] as Dictionary<string, object> : null }
            };
        }

        private static List<Dictionary<string, object>> ReadPackage(string pkgPath, out Dictionary<string, object> manifest, out int nPv, out int nSrc, out int nRestored)
        {
            manifest = new Dictionary<string, object>();
            nPv = 0; nSrc = 0; nRestored = 0;
            var cards = new List<Dictionary<string, object>>();

            if (IsZipFile(pkgPath))
            {
                using (var zip = ZipFile.OpenRead(pkgPath))
                {
                    ZipArchiveEntry manifestEntry = null, cardsEntry = null, fallbackJson = null;
                    foreach (var e in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(e.Name)) continue;
                        string norm = e.FullName.Replace('\\', '/').TrimStart('/');
                        string[] parts = norm.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length == 0) continue;
                        string fl = parts[parts.Length - 1].ToLowerInvariant();
                        string ext = Path.GetExtension(fl);
                        if (fl == "manifest.json" && parts.Length <= 2) { manifestEntry = e; continue; }
                        if ((fl == "cards.json" || fl == "prompts.json") && parts.Length <= 2) { cardsEntry = e; continue; }
                        if (ext == ".json" && parts.Length == 1 && fallbackJson == null) { fallbackJson = e; continue; }
                        if (!IMG_EXTS.Contains(ext)) continue;
                        if (norm.IndexOf("混淆还原图/", StringComparison.OrdinalIgnoreCase) >= 0 || norm.IndexOf("restored/", StringComparison.OrdinalIgnoreCase) >= 0) nRestored++;
                        else if (norm.IndexOf("群友原图/", StringComparison.OrdinalIgnoreCase) >= 0 || norm.IndexOf("images/", StringComparison.OrdinalIgnoreCase) >= 0) nSrc++;
                        else if (norm.IndexOf("生成图/", StringComparison.OrdinalIgnoreCase) >= 0 || norm.IndexOf("previews/", StringComparison.OrdinalIgnoreCase) >= 0) nPv++;
                    }
                    if (manifestEntry != null)
                    {
                        using (var sr = new StreamReader(manifestEntry.Open(), Encoding.UTF8))
                            manifest = JsonUtil.ParseDict(sr.ReadToEnd()) ?? manifest;
                    }
                    var ce = cardsEntry ?? fallbackJson;
                    if (ce == null) throw new InvalidOperationException("压缩包里找不到卡片数据（cards.json）");
                    string jsonText;
                    using (var sr = new StreamReader(ce.Open(), Encoding.UTF8)) jsonText = sr.ReadToEnd();
                    object parsed = JsonUtil.Deserialize(jsonText);
                    var items = JsonUtil.AsList(parsed);
                    if (items == null && parsed is Dictionary<string, object>)
                    {
                        var pd = (Dictionary<string, object>)parsed;
                        items = JsonUtil.AsList(pd.ContainsKey("cards") ? pd["cards"] : (pd.ContainsKey("rows") ? pd["rows"] : null));
                    }
                    if (items != null)
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            var nc = NormalizeIncomingCard(items[i] as Dictionary<string, object>);
                            if (nc != null) cards.Add(nc);
                        }
                    }
                    return cards;
                }
            }

            // Legacy JSON
            string rawJson = File.ReadAllText(pkgPath, Encoding.UTF8);
            object obj = JsonUtil.Deserialize(rawJson);
            var list = JsonUtil.AsList(obj);
            if (list == null && obj is Dictionary<string, object>)
            {
                var d = (Dictionary<string, object>)obj;
                list = JsonUtil.AsList(d.ContainsKey("cards") ? d["cards"] : (d.ContainsKey("rows") ? d["rows"] : null));
            }
            if (list == null) throw new InvalidOperationException("无法识别这个文件，请拖入 .kokomi.zip 或旧版 .json 文件");
            for (int i = 0; i < list.Count; i++)
            {
                var nc = NormalizeIncomingCard(list[i] as Dictionary<string, object>);
                if (nc != null) cards.Add(nc);
            }
            manifest["format"] = "legacy-json";
            manifest["schema_version"] = 0;
            manifest["app_version"] = "旧版 JSON";
            return cards;
        }

        public static Dictionary<string, object> InspectCardPackage(string pkgPath, Store store, string filename)
        {
            Dictionary<string, object> manifest;
            int nPv, nSrc, nRestored;
            var cards = ReadPackage(pkgPath, out manifest, out nPv, out nSrc, out nRestored);
            if (cards.Count == 0) throw new InvalidOperationException("迁移包里没有提示词卡片");

            var existing = new HashSet<string>(StringComparer.Ordinal);
            lock (store.SyncRoot)
            {
                foreach (var r in store.Db.QueryArrays("SELECT DISTINCT text_hash FROM messages WHERE is_prompt=1 AND kind<>'deleted'"))
                    if (r[0] != null) existing.Add(r[0].ToString());
            }

            var inc = new HashSet<string>(StringComparer.Ordinal);
            int favs = 0;
            for (int i = 0; i < cards.Count; i++)
            {
                inc.Add(JsonUtil.GetStr(cards[i], "text_hash"));
                if (JsonUtil.GetInt(cards[i], "fav", 0) != 0) favs++;
            }
            int overlap = 0;
            foreach (string h in inc) if (existing.Contains(h)) overlap++;
            int newCards = inc.Count - overlap;

            return new Dictionary<string, object>
            {
                { "filename", string.IsNullOrEmpty(filename) ? Path.GetFileName(pkgPath) : filename },
                { "size", new FileInfo(pkgPath).Length },
                { "format", string.IsNullOrEmpty(JsonUtil.GetStr(manifest, "format")) ? CARD_FORMAT : JsonUtil.GetStr(manifest, "format") },
                { "schema_version", JsonUtil.GetInt(manifest, "schema_version", 1) },
                { "app_version", JsonUtil.GetStr(manifest, "app_version") },
                { "exported_at", JsonUtil.GetLong(manifest, "exported_at", 0) },
                { "fav_only", JsonUtil.GetBool(manifest, "fav_only", false) },
                { "cards", cards.Count }, { "favs", favs }, { "previews", nPv }, { "src_images", nSrc }, { "restored_images", nRestored },
                { "existing_overlap", overlap }, { "new_cards", newCards }, { "local_total", existing.Count },
                { "warning", JsonUtil.GetStr(manifest, "format") == "legacy-json" ? "检测到旧版纯 JSON 导出文件（不含图片文件），将只导入提示词和文字元数据。" : "" }
            };
        }

        public static Dictionary<string, object> ImportCardPackage(string pkgPath, Store store, string dataDir, string mode)
        {
            if (mode != "merge" && mode != "overwrite") throw new InvalidOperationException("导入模式只能是 merge 或 overwrite");
            Dictionary<string, object> manifest;
            int nPv, nSrc, nRestored;
            var cards = ReadPackage(pkgPath, out manifest, out nPv, out nSrc, out nRestored);
            if (cards.Count == 0) throw new InvalidOperationException("迁移包里没有提示词卡片");

            string backupPath = File.Exists(store.DbPath) ? store.Backup(mode == "overwrite" ? "覆盖导入前" : "导入卡片前") : "";
            string pvRoot = AppPaths.PreviewsDir(dataDir);
            string imgRoot = AppPaths.ImagesDir(dataDir);
            string resRoot = AppPaths.RestoredDir(dataDir);
            Directory.CreateDirectory(pvRoot); Directory.CreateDirectory(imgRoot); Directory.CreateDirectory(resRoot);

            int pvCopied = 0, srcCopied = 0, resCopied = 0;
            if (IsZipFile(pkgPath))
            {
                using (var zip = ZipFile.OpenRead(pkgPath))
                {
                    foreach (var e in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(e.Name)) continue;
                        string norm = e.FullName.Replace('\\', '/').TrimStart('/');
                        if (norm.IndexOf("..") >= 0) continue;
                        string ext = Path.GetExtension(e.Name).ToLowerInvariant();
                        if (!IMG_EXTS.Contains(ext)) continue;
                        if (norm.StartsWith(AppPaths.IMAGES_DIR + "/", StringComparison.OrdinalIgnoreCase) || norm.StartsWith("images/", StringComparison.OrdinalIgnoreCase))
                        {
                            string dst = Path.Combine(imgRoot, e.Name);
                            if (!File.Exists(dst)) { ExtractEntry(e, dst); srcCopied++; }
                        }
                        else if (norm.StartsWith(AppPaths.RESTORED_DIR + "/", StringComparison.OrdinalIgnoreCase) || norm.StartsWith("restored/", StringComparison.OrdinalIgnoreCase))
                        {
                            string dst = Path.Combine(resRoot, e.Name);
                            if (!File.Exists(dst)) { ExtractEntry(e, dst); resCopied++; }
                        }
                        else if (norm.StartsWith(AppPaths.PREVIEWS_DIR + "/", StringComparison.OrdinalIgnoreCase) || norm.StartsWith("previews/", StringComparison.OrdinalIgnoreCase))
                        {
                            int slash = norm.IndexOf('/');
                            string rel = norm.Substring(slash + 1);
                            string dst = Path.Combine(pvRoot, rel.Replace('/', '\\'));
                            if (!File.Exists(dst)) { ExtractEntry(e, dst); pvCopied++; }
                        }
                    }
                }
            }

            int added = 0, merged = 0, skipped = 0, removed = 0;
            lock (store.SyncRoot)
            {
                store.Db.Begin();
                try
                {
                    if (mode == "overwrite")
                        removed = store.Db.ExecuteNonQuery("DELETE FROM messages WHERE is_prompt=1");

                    var existingByHash = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
                    if (mode == "merge")
                    {
                        foreach (var r in store.Db.QueryRows("SELECT * FROM messages WHERE is_prompt=1 AND kind<>'deleted' ORDER BY id ASC"))
                        {
                            string h = JsonUtil.GetStr(r, "text_hash");
                            if (!existingByHash.ContainsKey(h)) existingByHash[h] = r;
                        }
                    }

                    for (int ci = 0; ci < cards.Count; ci++)
                    {
                        var card = cards[ci];
                        string th = JsonUtil.GetStr(card, "text_hash");
                        var pvItems = card["nai_items"] as List<Dictionary<string, object>>;
                        string pvJson = (pvItems != null && pvItems.Count > 0) ? JsonUtil.Serialize(ImageService.PackPreviews(pvItems, null)) : null;
                        var srcDict = card["src"] as Dictionary<string, object>;
                        string srcJson = srcDict != null ? JsonUtil.Serialize(srcDict) : null;

                        Dictionary<string, object> primary;
                        if (mode == "merge" && existingByHash.TryGetValue(th, out primary))
                        {
                            var up = new Dictionary<string, object>();
                            if (JsonUtil.GetInt(card, "fav", 0) != 0 && JsonUtil.GetInt(primary, "fav", 0) == 0)
                            {
                                up["fav"] = 1;
                                up["fav_at"] = card["fav_at"] ?? (object)JsonUtil.UnixNow();
                            }
                            if (!string.IsNullOrEmpty(JsonUtil.GetStr(card, "title")) && string.IsNullOrEmpty(JsonUtil.GetStr(primary, "title")))
                                up["title"] = card["title"];
                            if (!string.IsNullOrEmpty(JsonUtil.GetStr(card, "summary")) && string.IsNullOrEmpty(JsonUtil.GetStr(primary, "summary")))
                                up["summary"] = card["summary"];
                            if (!string.IsNullOrEmpty(JsonUtil.GetStr(card, "note")) && string.IsNullOrEmpty(JsonUtil.GetStr(primary, "note")))
                                up["note"] = card["note"];
                            if (pvJson != null && primary["nai_preview"] == null) { up["nai_preview"] = pvJson; up["nai_state"] = "done"; }
                            if (srcJson != null && primary["src"] == null) { up["src"] = srcJson; up["src_state"] = "linked"; }

                            if (up.Count > 0)
                            {
                                store.Update(JsonUtil.GetLong(primary, "id", 0), up);
                                merged++;
                            }
                            else skipped++;
                        }
                        else
                        {
                            string chat = JsonUtil.GetStr(card, "chat");
                            string mid = JsonUtil.GetStr(card, "msg_id");
                            if (store.Db.QueryScalar("SELECT 1 FROM messages WHERE chat=? AND msg_id=?", chat, mid) != null)
                                mid = mid + "_imp_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                            store.Db.ExecuteNonQuery(
                                @"INSERT INTO messages
                                  (chat, msg_id, sender, is_self, ts, ts_label, captured_at, kind, text, reply, text_hash,
                                   score, rule_cat, is_prompt, judged_by, ai_state, category, title, summary, tags,
                                   confidence, fav, fav_at, note, src, src_state, nai_preview, nai_state, nai_manual_at)
                                  VALUES (?,?,?,?,?,?,?,'text',?,?,?,?,?,1,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                                chat, mid, card["sender"], card["is_self"], card["ts"], card["ts_label"], card["captured_at"],
                                card["text"], card["reply"], th, card["score"], card["rule_cat"], card["judged_by"], card["ai_state"],
                                card["category"], card["title"], card["summary"], JsonUtil.Serialize(card["tags"]),
                                card["confidence"], card["fav"], card["fav_at"], card["note"],
                                srcJson, card["src_state"], pvJson, card["nai_state"], card["nai_manual_at"]);
                            added++;
                        }
                    }
                    store.Db.Commit();
                    store.VersionPrompts++;
                    store.VersionMessages++;
                    store.MsgCount = store.Db.QueryLong("SELECT COUNT(*) FROM messages WHERE kind<>'deleted'");
                }
                catch
                {
                    store.Db.Rollback();
                    throw;
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", true }, { "mode", mode }, { "added", added }, { "merged", merged }, { "skipped", skipped }, { "removed", removed },
                { "previews_copied", pvCopied }, { "src_copied", srcCopied }, { "restored_copied", resCopied },
                { "backup", string.IsNullOrEmpty(backupPath) ? "" : Path.GetFileName(backupPath) }
            };
        }

        private static void ExtractEntry(ZipArchiveEntry e, string dst)
        {
            string dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var s = e.Open())
            using (var fs = File.Create(dst))
                s.CopyTo(fs, 262144);
        }
    }
}
