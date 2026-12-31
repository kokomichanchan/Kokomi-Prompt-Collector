using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace KokomiCollector
{
    public sealed class QqCache
    {
        public const double KEEP = 24 * 3600;
        private const int PROBE_TIMEOUT_MS = 6000;
        private const double ACCT_TTL_KNOWN = 600.0;
        private const double ACCT_TTL_UNKNOWN = 15.0;
        private const double ACCT_TTL_TIMEOUT = 60.0;

        private static readonly DateTime EPOCH_UTC = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly Regex MD5_RE = new Regex(@"^([0-9a-f]{32})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TF_RE = new Regex(@"([A-Za-z]:(?:\\\\|\\|/)[^""'\r\n<>|*?]*?Tencent Files)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ACCOUNT_RE = new Regex(@"^[1-9]\d{4,11}$", RegexOptions.Compiled);
        private static readonly Regex ACCT_PATH_RE = new Regex(@"^(.*?\\Tencent Files)\\([1-9]\d{4,11})\\nt_qq(\\nt_db\\)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ACCT_ALT_RE = new Regex(@"^(.*?)\\([1-9]\d{4,11})\\nt_qq(\\nt_db\\)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NTQQ_DIRECT_RE = new Regex(@"^(.*?\\nt_qq)\\", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SIM_TOK_RE = new Regex(@"[a-z0-9]{3,}|[\u4e00-\u9fff]{2}", RegexOptions.Compiled);
        private static readonly Regex MANUAL_SPLIT_RE = new Regex(@"[;；|\r\n]+", RegexOptions.Compiled);

        // ---- Win32 P/Invoke for safe read-only disk handle inspection ----
        private const int SystemExtendedHandleInformation = 64;
        private const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
        private const uint PROCESS_DUP_HANDLE = 0x0040;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint DUPLICATE_SAME_ACCESS = 0x00000002;
        private const uint FILE_TYPE_DISK = 0x0001;
        private const uint VOLUME_NAME_DOS = 0x0;

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
        {
            public IntPtr Object;
            public UIntPtr UniqueProcessId;
            public UIntPtr HandleValue;
            public uint GrantedAccess;
            public ushort CreatorBackTraceIndex;
            public ushort ObjectTypeIndex;
            public uint HandleAttributes;
            public uint Reserved;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength, out int ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(
            IntPtr hSourceProcessHandle, IntPtr hSourceHandle,
            IntPtr hTargetProcessHandle, out IntPtr lpTargetHandle,
            uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(IntPtr hFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessTimes(IntPtr hProcess, out long lpCreationTime, out long lpExitTime, out long lpKernelTime, out long lpUserTime);

        // ---- Static account probe cache (mirrors qqcache.py) ----
        private sealed class AcctRecord
        {
            public string Acct;
            public List<string> Dirs;
            public long CreateTime;
            public double At;
        }

        private static readonly object _acctsLock = new object();
        private static readonly object _probeLock = new object();
        private static readonly Dictionary<uint, AcctRecord> _accts = new Dictionary<uint, AcctRecord>();
        private static double _lookedAt = 0.0;

        // ---- Instance cache structures ----
        private sealed class CacheEntry
        {
            public readonly Dictionary<string, double> At = new Dictionary<string, double>(StringComparer.Ordinal);
            public string Ori;
            public readonly List<string> Thumbs = new List<string>();
        }

        private sealed class TimelineItem : IComparable<TimelineItem>
        {
            public double Time;
            public string Md5;
            public string Acct;

            public TimelineItem(double time, string md5, string acct)
            {
                Time = time;
                Md5 = md5 ?? "";
                Acct = acct ?? "";
            }

            public int CompareTo(TimelineItem other)
            {
                if (other == null) return 1;
                int c = Time.CompareTo(other.Time);
                if (c != 0) return c;
                c = string.CompareOrdinal(Md5, other.Md5);
                if (c != 0) return c;
                return string.CompareOrdinal(Acct, other.Acct);
            }
        }

        private sealed class DirStamp
        {
            public long MtimeTicks;
            public double ScannedAt;
        }

        private readonly AppSettings _settings;
        private readonly object _lock = new object();
        private List<string> _picDirs = new List<string>();
        private readonly Dictionary<string, CacheEntry> _files = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        private readonly List<TimelineItem> _timeline = new List<TimelineItem>();
        private readonly HashSet<string> _known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Tuple<int, int>> _dims = new Dictionary<string, Tuple<int, int>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DirStamp> _dirMtimes = new Dictionary<string, DirStamp>(StringComparer.OrdinalIgnoreCase);

        private string _statusPicDir = "";
        private string _statusHow = "";
        private int _statusFiles = 0;
        private double _statusLastScan = 0.0;
        private string _statusError = "";
        private double _detectAt = 0.0;
        private string _manual = null;

        public QqCache(AppSettings settings)
        {
            _settings = settings;
        }

        // ================================================================ Image header utilities
        public static Tuple<int, int> ImageDims(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] head = new byte[32];
                    int n = fs.Read(head, 0, head.Length);
                    if (n < 10) return null;

                    // PNG
                    if (n >= 24 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47
                        && head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A)
                    {
                        int w = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
                        int h = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
                        return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                    }

                    // GIF
                    if (head[0] == 'G' && head[1] == 'I' && head[2] == 'F' && head[3] == '8'
                        && (head[4] == '7' || head[4] == '9') && head[5] == 'a')
                    {
                        int w = head[6] | (head[7] << 8);
                        int h = head[8] | (head[9] << 8);
                        return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                    }

                    // WEBP
                    if (n >= 30 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                        && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
                    {
                        if (head[12] == 'V' && head[13] == 'P' && head[14] == '8' && head[15] == ' ')
                        {
                            int w = (head[26] | (head[27] << 8)) & 0x3FFF;
                            int h = (head[28] | (head[29] << 8)) & 0x3FFF;
                            return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                        }
                        if (head[12] == 'V' && head[13] == 'P' && head[14] == '8' && head[15] == 'L')
                        {
                            uint v = (uint)(head[21] | (head[22] << 8) | (head[23] << 16) | (head[24] << 24));
                            int w = (int)(v & 0x3FFF) + 1;
                            int h = (int)((v >> 14) & 0x3FFF) + 1;
                            return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                        }
                        if (head[12] == 'V' && head[13] == 'P' && head[14] == '8' && head[15] == 'X')
                        {
                            int w = (head[24] | (head[25] << 8) | (head[26] << 16)) + 1;
                            int h = (head[27] | (head[28] << 8) | (head[29] << 16)) + 1;
                            return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                        }
                        return null;
                    }

                    // BMP
                    if (n >= 26 && head[0] == 'B' && head[1] == 'M')
                    {
                        int w = BitConverter.ToInt32(head, 18);
                        int h = Math.Abs(BitConverter.ToInt32(head, 22));
                        return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                    }

                    // JPEG
                    if (head[0] == 0xFF && head[1] == 0xD8)
                    {
                        fs.Seek(2, SeekOrigin.Begin);
                        byte[] buf = new byte[8];
                        while (true)
                        {
                            int b = fs.ReadByte();
                            while (b >= 0 && b != 0xFF) b = fs.ReadByte();
                            while (b == 0xFF) b = fs.ReadByte();
                            if (b < 0) return null;
                            if (b == 0xD9 || b == 0xDA) return null; // EOI / SOS
                            if (b == 0x01 || (b >= 0xD0 && b <= 0xD7)) continue; // standalone markers
                            if (b == 0xC0 || b == 0xC1 || b == 0xC2 || b == 0xC3 ||
                                b == 0xC5 || b == 0xC6 || b == 0xC7 || b == 0xC9 ||
                                b == 0xCA || b == 0xCB || b == 0xCD || b == 0xCE || b == 0xCF)
                            {
                                if (fs.Read(buf, 0, 7) < 7) return null;
                                int h = (buf[3] << 8) | buf[4];
                                int w = (buf[5] << 8) | buf[6];
                                return w > 0 && h > 0 ? Tuple.Create(w, h) : null;
                            }
                            if (fs.Read(buf, 0, 2) < 2) return null;
                            int segLen = (buf[0] << 8) | buf[1];
                            if (segLen < 2) return null;
                            fs.Seek(segLen - 2, SeekOrigin.Current);
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static byte[] InflateZlib(byte[] data, int offset, int count)
        {
            if (count <= 2) return null;
            try
            {
                using (var src = new MemoryStream(data, offset + 2, count - 2, false))
                using (var def = new DeflateStream(src, CompressionMode.Decompress))
                using (var dst = new MemoryStream())
                {
                    def.CopyTo(dst);
                    return dst.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        public static string PngTextPrompt(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            const int limit = 8000000;
            var chunks = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    byte[] sig = new byte[8];
                    if (fs.Read(sig, 0, 8) < 8) return "";
                    if (sig[0] != 0x89 || sig[1] != 0x50 || sig[2] != 0x4E || sig[3] != 0x47 ||
                        sig[4] != 0x0D || sig[5] != 0x0A || sig[6] != 0x1A || sig[7] != 0x0A)
                        return "";

                    byte[] hdr = new byte[8];
                    while (fs.Read(hdr, 0, 8) == 8)
                    {
                        uint len = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
                        string type = Encoding.ASCII.GetString(hdr, 4, 4);
                        if (type == "IDAT" || type == "IEND") break;
                        if ((type == "tEXt" || type == "zTXt" || type == "iTXt") && len < limit)
                        {
                            byte[] d = new byte[len];
                            int got = ReadExact(fs, d, 0, (int)len);
                            fs.Seek(4, SeekOrigin.Current); // CRC
                            if (got < (int)len) break;
                            int z0 = Array.IndexOf(d, (byte)0);
                            if (z0 <= 0 || z0 >= d.Length - 1) continue;
                            string key = Encoding.GetEncoding(28591).GetString(d, 0, z0);
                            byte[] valBytes = null;
                            if (type == "tEXt")
                            {
                                valBytes = new byte[d.Length - z0 - 1];
                                Buffer.BlockCopy(d, z0 + 1, valBytes, 0, valBytes.Length);
                            }
                            else if (type == "zTXt")
                            {
                                if (z0 + 2 < d.Length)
                                    valBytes = InflateZlib(d, z0 + 2, d.Length - z0 - 2);
                            }
                            else // iTXt
                            {
                                if (z0 + 3 < d.Length)
                                {
                                    byte comp = d[z0 + 1];
                                    int z1 = Array.IndexOf(d, (byte)0, z0 + 3);
                                    if (z1 >= 0 && z1 + 1 < d.Length)
                                    {
                                        int z2 = Array.IndexOf(d, (byte)0, z1 + 1);
                                        if (z2 >= 0 && z2 + 1 <= d.Length)
                                        {
                                            int vStart = z2 + 1;
                                            int vLen = d.Length - vStart;
                                            if (comp != 0) valBytes = InflateZlib(d, vStart, vLen);
                                            else
                                            {
                                                valBytes = new byte[vLen];
                                                Buffer.BlockCopy(d, vStart, valBytes, 0, vLen);
                                            }
                                        }
                                    }
                                }
                            }
                            if (valBytes != null)
                                chunks[key] = Encoding.UTF8.GetString(valBytes);
                        }
                        else
                        {
                            fs.Seek((long)len + 4, SeekOrigin.Current);
                        }
                    }
                }
            }
            catch { return ""; }

            string comment;
            if (chunks.TryGetValue("Comment", out comment) && !string.IsNullOrEmpty(comment))
            {
                var j = JsonUtil.ParseDict(comment);
                if (j != null)
                    return JsonUtil.GetStr(j, "prompt", "") + "\n" + JsonUtil.GetStr(j, "uc", "");
                return comment;
            }
            string v;
            if (chunks.TryGetValue("parameters", out v) && !string.IsNullOrEmpty(v)) return v;
            if (chunks.TryGetValue("Description", out v) && !string.IsNullOrEmpty(v)) return v;
            if (chunks.TryGetValue("prompt", out v) && !string.IsNullOrEmpty(v)) return v;
            return "";
        }

        private static int ReadExact(Stream s, byte[] buf, int off, int count)
        {
            int total = 0;
            while (total < count)
            {
                int r = s.Read(buf, off + total, count - total);
                if (r <= 0) break;
                total += r;
            }
            return total;
        }

        public static double TextSimilarity(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return 0.0;
            var ta = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in SIM_TOK_RE.Matches(a.ToLowerInvariant())) ta.Add(m.Value);
            if (ta.Count == 0) return 0.0;
            var tb = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in SIM_TOK_RE.Matches(b.ToLowerInvariant())) tb.Add(m.Value);
            if (tb.Count == 0) return 0.0;
            int inter = 0;
            foreach (string t in ta) if (tb.Contains(t)) inter++;
            return (double)inter / Math.Min(ta.Count, tb.Count);
        }

        // ================================================================ QQ directory & account detection
        private static string NormRoot(string p)
        {
            p = (p ?? "").Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
            int i = p.IndexOf("\\tencent files", StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return p.Substring(0, i + "\\tencent files".Length);
            try
            {
                string sub = Path.Combine(p, "Tencent Files");
                if (Directory.Exists(sub)) return sub;
            }
            catch { }
            return p;
        }

        private static string PicDirOf(string root, string acct)
        {
            return Path.Combine(root, acct, "nt_qq", "nt_data", "Pic");
        }

        private static List<string> AccountsIn(string root)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return res;
            try
            {
                foreach (string d in Directory.GetDirectories(root))
                {
                    string name = Path.GetFileName(d);
                    if (ACCOUNT_RE.IsMatch(name) && Directory.Exists(PicDirOf(root, name)))
                        res.Add(name);
                }
            }
            catch { }
            return res;
        }

        private static List<string> UniqDirs(IEnumerable<string> dirs)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var res = new List<string>();
            if (dirs == null) return res;
            foreach (string raw in dirs)
            {
                if (string.IsNullOrEmpty(raw)) continue;
                string norm;
                try { norm = Path.GetFullPath(raw).TrimEnd('\\'); }
                catch { norm = raw.TrimEnd('\\'); }
                if (seen.Add(norm)) res.Add(norm);
            }
            return res;
        }

        private static string NewestAccountPicDir(string root, List<string> accts)
        {
            string bestAcct = accts[0];
            long bestTick = -1;
            for (int i = 0; i < accts.Count; i++)
            {
                string pd = PicDirOf(root, accts[i]);
                long maxT = 0;
                try
                {
                    foreach (string m in Directory.GetDirectories(pd))
                    {
                        long t = Directory.GetLastWriteTimeUtc(m).Ticks;
                        if (t > maxT) maxT = t;
                    }
                    if (maxT == 0) maxT = Directory.GetLastWriteTimeUtc(pd).Ticks;
                }
                catch { }
                if (maxT > bestTick)
                {
                    bestTick = maxT;
                    bestAcct = accts[i];
                }
            }
            return PicDirOf(root, bestAcct);
        }

        public static string DirAcct(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            Match m = ACCT_PATH_RE.Match(path);
            if (m.Success) return m.Groups[2].Value;
            m = ACCT_ALT_RE.Match(path);
            if (m.Success) return m.Groups[2].Value;
            return "";
        }

        private static string StripDevicePrefix(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + p.Substring(8);
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal))
                return p.Substring(4);
            return p;
        }

        private static long GetProcCreateTime(uint pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return 0;
            try
            {
                long c, e, k, u;
                return GetProcessTimes(h, out c, out e, out k, out u) ? c : 0;
            }
            finally { CloseHandle(h); }
        }

        private static Dictionary<uint, Tuple<string, List<string>>> ExtractQqFilesByPid(Dictionary<uint, List<string>> pathsByPid)
        {
            var res = new Dictionary<uint, Tuple<string, List<string>>>();
            foreach (var kv in pathsByPid)
            {
                var dbCount = new Dictionary<string, int>(StringComparer.Ordinal);
                var dirs = new List<string>();
                List<string> paths = kv.Value;
                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i] ?? "";
                    Match m = ACCT_PATH_RE.Match(path);
                    if (!m.Success) m = ACCT_ALT_RE.Match(path);
                    if (m.Success)
                    {
                        string root = m.Groups[1].Value;
                        string acct = m.Groups[2].Value;
                        if (m.Groups[3].Success)
                        {
                            int cnt;
                            dbCount.TryGetValue(acct, out cnt);
                            dbCount[acct] = cnt + 1;
                        }
                        string pic = PicDirOf(root, acct);
                        if (Directory.Exists(pic)) dirs.Add(pic);
                    }
                    else
                    {
                        Match dm = NTQQ_DIRECT_RE.Match(path);
                        if (dm.Success)
                        {
                            string pic = Path.Combine(dm.Groups[1].Value, "nt_data", "Pic");
                            if (Directory.Exists(pic)) dirs.Add(pic);
                        }
                        else if (path.EndsWith("\\Tencent Files", StringComparison.OrdinalIgnoreCase) && Directory.Exists(path))
                        {
                            var accts = AccountsIn(path);
                            if (accts.Count > 0) dirs.Add(NewestAccountPicDir(path, accts));
                        }
                    }
                }
                var top = new List<KeyValuePair<string, int>>(dbCount);
                top.Sort(delegate(KeyValuePair<string, int> a, KeyValuePair<string, int> b) { return b.Value.CompareTo(a.Value); });
                bool sure = top.Count > 0 && (top.Count == 1 || top[0].Value > top[1].Value * 2);
                res[kv.Key] = Tuple.Create(sure ? top[0].Key : "", UniqDirs(dirs));
            }
            return res;
        }

        private static Dictionary<uint, Tuple<string, List<string>>> ProbePids(List<uint> pids)
        {
            if (pids == null || pids.Count == 0) return new Dictionary<uint, Tuple<string, List<string>>>();
            Dictionary<uint, Tuple<string, List<string>>> result = null;
            var worker = new Thread(delegate()
            {
                try { result = ProbePidsSync(pids); }
                catch { result = null; }
            });
            worker.IsBackground = true;
            worker.Name = "qqcache-probe";
            worker.Start();
            if (!worker.Join(PROBE_TIMEOUT_MS))
            {
                Logger.Warn("qqcache", "探测 QQ 登录账号超时（已跳过，不影响收集）");
                return null;
            }
            return result;
        }

        private static Dictionary<uint, Tuple<string, List<string>>> ProbePidsSync(List<uint> pids)
        {
            var targetSet = new HashSet<uint>(pids);
            var pathsByPid = new Dictionary<uint, List<string>>();
            for (int i = 0; i < pids.Count; i++)
            {
                var list = new List<string>();
                // Also inspect command line for explicit Tencent Files / nt_qq paths
                string cmd = Collector.ReadProcessCommandLine(pids[i]);
                if (!string.IsNullOrEmpty(cmd))
                {
                    foreach (Match m in TF_RE.Matches(cmd))
                        list.Add(m.Groups[1].Value.Replace("\\\\", "\\").Replace('/', '\\'));
                }
                pathsByPid[pids[i]] = list;
            }

            // Open a read-only handle to our own assembly to determine the exact kernel ObjectTypeIndex for File objects
            uint myPid = (uint)Process.GetCurrentProcess().Id;
            string probeFile = Assembly.GetExecutingAssembly().Location;
            if (string.IsNullOrEmpty(probeFile) || !File.Exists(probeFile))
                probeFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "kernel32.dll");

            using (var markerFs = new FileStream(probeFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                ulong markerHandle = (ulong)markerFs.SafeFileHandle.DangerousGetHandle().ToInt64();
                IntPtr buf = IntPtr.Zero;
                int bufLen = 2 * 1024 * 1024;
                try
                {
                    int retLen;
                    int status = STATUS_INFO_LENGTH_MISMATCH;
                    for (int attempt = 0; attempt < 6; attempt++)
                    {
                        if (buf != IntPtr.Zero) { Marshal.FreeHGlobal(buf); buf = IntPtr.Zero; }
                        buf = Marshal.AllocHGlobal(bufLen);
                        status = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, bufLen, out retLen);
                        if (status == 0) break;
                        if (status != STATUS_INFO_LENGTH_MISMATCH) return ExtractQqFilesByPid(pathsByPid);
                        int nextLen = retLen > bufLen ? retLen + 262144 : bufLen * 2;
                        if (nextLen > 128 * 1024 * 1024) return ExtractQqFilesByPid(pathsByPid);
                        bufLen = nextLen;
                    }
                    if (status != 0) return ExtractQqFilesByPid(pathsByPid);

                    long handleCount = Marshal.ReadIntPtr(buf, 0).ToInt64();
                    int entryOffset = IntPtr.Size * 2;
                    int entrySize = Marshal.SizeOf(typeof(SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX));
                    int fileTypeIndex = -1;

                    // First pass: find ObjectTypeIndex of our disk file handle + collect candidate handles per QQ PID
                    var qqHandles = new Dictionary<uint, List<Tuple<ulong, ushort>>>();
                    for (long i = 0; i < handleCount; i++)
                    {
                        IntPtr ep = new IntPtr(buf.ToInt64() + entryOffset + i * entrySize);
                        // UniqueProcessId is at offset IntPtr.Size; HandleValue at 2*IntPtr.Size; ObjectTypeIndex at 3*IntPtr.Size + 6
                        ulong pidVal = (ulong)Marshal.ReadIntPtr(ep, IntPtr.Size).ToInt64();
                        uint upid = (uint)pidVal;
                        if (upid == myPid && fileTypeIndex < 0)
                        {
                            ulong hval = (ulong)Marshal.ReadIntPtr(ep, IntPtr.Size * 2).ToInt64();
                            if (hval == markerHandle)
                                fileTypeIndex = (ushort)Marshal.ReadInt16(ep, IntPtr.Size * 3 + 6);
                        }
                        else if (targetSet.Contains(upid))
                        {
                            ulong hval = (ulong)Marshal.ReadIntPtr(ep, IntPtr.Size * 2).ToInt64();
                            ushort typeIdx = (ushort)Marshal.ReadInt16(ep, IntPtr.Size * 3 + 6);
                            List<Tuple<ulong, ushort>> hl;
                            if (!qqHandles.TryGetValue(upid, out hl))
                            {
                                hl = new List<Tuple<ulong, ushort>>();
                                qqHandles[upid] = hl;
                            }
                            hl.Add(Tuple.Create(hval, typeIdx));
                        }
                    }

                    if (fileTypeIndex < 0) return ExtractQqFilesByPid(pathsByPid);

                    IntPtr curProc = GetCurrentProcess();
                    var sb = new StringBuilder(1024);
                    foreach (var kv in qqHandles)
                    {
                        IntPtr hProc = OpenProcess(PROCESS_DUP_HANDLE, false, kv.Key);
                        if (hProc == IntPtr.Zero) continue;
                        try
                        {
                            List<string> outPaths = pathsByPid[kv.Key];
                            List<Tuple<ulong, ushort>> hl = kv.Value;
                            for (int i = 0; i < hl.Count; i++)
                            {
                                if (hl[i].Item2 != fileTypeIndex) continue;
                                IntPtr hDup;
                                if (!DuplicateHandle(hProc, new IntPtr(unchecked((long)hl[i].Item1)), curProc, out hDup, 0, false, DUPLICATE_SAME_ACCESS))
                                    continue;
                                try
                                {
                                    // ONLY query path for genuine disk files — never touch named pipes!
                                    if (GetFileType(hDup) != FILE_TYPE_DISK) continue;
                                    sb.Length = 0;
                                    uint len = GetFinalPathNameByHandleW(hDup, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                                    if (len > 0 && len < sb.Capacity)
                                    {
                                        string clean = StripDevicePrefix(sb.ToString());
                                        if (clean.IndexOf("nt_qq", StringComparison.OrdinalIgnoreCase) >= 0)
                                            outPaths.Add(clean);
                                    }
                                }
                                finally
                                {
                                    CloseHandle(hDup);
                                }
                            }
                        }
                        finally
                        {
                            CloseHandle(hProc);
                        }
                    }
                }
                finally
                {
                    if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                }
            }
            return ExtractQqFilesByPid(pathsByPid);
        }

        public static void LookAccounts()
        {
            lock (_probeLock)
            {
                double began = JsonUtil.UnixNowDouble();
                Dictionary<uint, uint> ps;
                try { ps = Collector.GetQqProcs(); }
                catch { return; }

                var mains = new Dictionary<uint, long>();
                foreach (var kv in ps)
                {
                    if (ps.ContainsKey(kv.Value)) continue; // child process
                    long ct = GetProcCreateTime(kv.Key);
                    mains[kv.Key] = ct;
                }

                Dictionary<uint, AcctRecord> prev;
                lock (_acctsLock)
                {
                    prev = new Dictionary<uint, AcctRecord>(_accts);
                }

                var need = new List<uint>();
                foreach (var kv in mains)
                {
                    AcctRecord old;
                    if (!prev.TryGetValue(kv.Key, out old) || old.CreateTime != kv.Value)
                    {
                        need.Add(kv.Key);
                    }
                    else
                    {
                        double ttl = !string.IsNullOrEmpty(old.Acct) ? ACCT_TTL_KNOWN : ACCT_TTL_UNKNOWN;
                        if (began - old.At >= ttl) need.Add(kv.Key);
                    }
                }

                Dictionary<uint, Tuple<string, List<string>>> probed = need.Count > 0 ? ProbePids(need) : new Dictionary<uint, Tuple<string, List<string>>>();
                double now = JsonUtil.UnixNowDouble();
                var got = new Dictionary<uint, AcctRecord>();
                var needSet = new HashSet<uint>(need);

                foreach (var kv in mains)
                {
                    uint pid = kv.Key;
                    long ct = kv.Value;
                    AcctRecord old = null;
                    AcctRecord tmp;
                    if (prev.TryGetValue(pid, out tmp) && tmp.CreateTime == ct) old = tmp;

                    if (needSet.Contains(pid))
                    {
                        Tuple<string, List<string>> res;
                        if (probed != null && probed.TryGetValue(pid, out res))
                        {
                            got[pid] = new AcctRecord { Acct = res.Item1, Dirs = res.Item2, CreateTime = ct, At = now };
                        }
                        else if (old != null)
                        {
                            double cool = now - (!string.IsNullOrEmpty(old.Acct) ? (ACCT_TTL_KNOWN - ACCT_TTL_TIMEOUT) : 0.0);
                            got[pid] = new AcctRecord { Acct = old.Acct, Dirs = old.Dirs, CreateTime = ct, At = cool };
                        }
                        else
                        {
                            got[pid] = new AcctRecord { Acct = "", Dirs = new List<string>(), CreateTime = ct, At = now };
                        }
                    }
                    else if (old != null)
                    {
                        got[pid] = old;
                    }
                }

                lock (_acctsLock)
                {
                    _accts.Clear();
                    foreach (var kv in got) _accts[kv.Key] = kv.Value;
                    _lookedAt = began;
                }
            }
        }

        public static string CachedAccount(uint pid)
        {
            lock (_acctsLock)
            {
                AcctRecord a;
                return _accts.TryGetValue(pid, out a) ? (a.Acct ?? "") : "";
            }
        }

        public static string QqAccount(uint pid, double since)
        {
            if (_lookedAt <= 0.0 || _lookedAt < since)
                LookAccounts();
            lock (_acctsLock)
            {
                AcctRecord a;
                return _accts.TryGetValue(pid, out a) ? (a.Acct ?? "") : "";
            }
        }

        public static List<string> SeenPicDirs()
        {
            var all = new List<string>();
            lock (_acctsLock)
            {
                foreach (var a in _accts.Values)
                    if (a.Dirs != null) all.AddRange(a.Dirs);
            }
            return UniqDirs(all);
        }

        public static List<string> RunningPicDirs()
        {
            LookAccounts();
            return SeenPicDirs();
        }

        private static Encoding GetGbkEncoding()
        {
            try { return Encoding.GetEncoding(936); }
            catch { return Encoding.Default; }
        }

        public static List<string> DetectPicDirs(string manual, out string how)
        {
            // 0. Manual setting
            if (!string.IsNullOrEmpty(manual))
            {
                var outDirs = new List<string>();
                string[] parts = MANUAL_SPLIT_RE.Split(manual);
                for (int i = 0; i < parts.Length; i++)
                {
                    string m = parts[i].Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
                    if (string.IsNullOrEmpty(m)) continue;
                    if (string.Equals(Path.GetFileName(m), "Pic", StringComparison.OrdinalIgnoreCase) && Directory.Exists(m))
                    {
                        outDirs.Add(m);
                        continue;
                    }
                    string directPic = Path.Combine(m, "nt_qq", "nt_data", "Pic");
                    if (Directory.Exists(directPic))
                    {
                        outDirs.Add(directPic);
                        continue;
                    }
                    string root = NormRoot(m);
                    var accts = AccountsIn(root);
                    if (accts.Count > 0)
                        outDirs.Add(NewestAccountPicDir(root, accts));
                }
                if (outDirs.Count > 0)
                {
                    how = "设置里填的";
                    return UniqDirs(outDirs);
                }
            }

            // 1. Running QQ processes
            var run = RunningPicDirs();
            if (run.Count > 0)
            {
                how = "从正在运行的 QQ 找到";
                return run;
            }

            var roots = new List<string>();
            string appdata = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) ?? "";

            // 2. QQ log files
            string[] logDirs = new string[]
            {
                Path.Combine(appdata, "QQ", "log"),
                Path.Combine(appdata, "Tencent", "QQ", "log")
            };
            for (int li = 0; li < logDirs.Length; li++)
            {
                if (!Directory.Exists(logDirs[li])) continue;
                try
                {
                    var logFiles = new List<FileInfo>();
                    foreach (string f in Directory.GetFiles(logDirs[li], "*.log"))
                    {
                        try { logFiles.Add(new FileInfo(f)); } catch { }
                    }
                    logFiles.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });
                    int take = Math.Min(6, logFiles.Count);
                    for (int k = 0; k < take; k++)
                    {
                        try
                        {
                            using (var fs = new FileStream(logFiles[k].FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            {
                                int toRead = (int)Math.Min(4000000L, fs.Length);
                                if (toRead <= 0) continue;
                                byte[] buf = new byte[toRead];
                                int got = ReadExact(fs, buf, 0, toRead);
                                string txt = Encoding.UTF8.GetString(buf, 0, got);
                                foreach (Match m in TF_RE.Matches(txt))
                                    roots.Add(NormRoot(m.Groups[1].Value.Replace("\\\\", "\\")));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            // 3. Default Documents folder
            string myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) ?? "";
            if (!string.IsNullOrEmpty(myDocs))
                roots.Add(Path.Combine(myDocs, "Tencent Files"));
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "";
            if (!string.IsNullOrEmpty(userProfile))
                roots.Add(Path.Combine(userProfile, "Documents", "Tencent Files"));

            // 4. Legacy UserDataInfo.ini
            string[] iniPaths = new string[]
            {
                Path.Combine(appdata, "Tencent", "QQ", "UserDataInfo.ini"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments) ?? "", "Tencent", "QQ", "UserDataInfo.ini")
            };
            Encoding gbk = GetGbkEncoding();
            for (int ii = 0; ii < iniPaths.Length; ii++)
            {
                if (!File.Exists(iniPaths[ii])) continue;
                try
                {
                    using (var fs = new FileStream(iniPaths[ii], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, gbk))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (line.StartsWith("UserDataSavePath=", StringComparison.OrdinalIgnoreCase))
                            {
                                string val = line.Substring("UserDataSavePath=".Length).Trim();
                                if (!string.IsNullOrEmpty(val)) roots.Add(NormRoot(val));
                            }
                        }
                    }
                }
                catch { }
            }

            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < roots.Count; i++)
            {
                string r = roots[i];
                if (string.IsNullOrEmpty(r) || !seenRoots.Add(r)) continue;
                var accts = AccountsIn(r);
                if (accts.Count > 0)
                {
                    how = "从 QQ 的记录里找到";
                    return new List<string> { NewestAccountPicDir(r, accts) };
                }
            }

            // Also check direct QQ/nt_qq/nt_data/Pic under Documents / UserProfile
            string[] directCands = new string[]
            {
                Path.Combine(myDocs, "QQ", "nt_qq", "nt_data", "Pic"),
                Path.Combine(userProfile, "Documents", "QQ", "nt_qq", "nt_data", "Pic")
            };
            for (int i = 0; i < directCands.Length; i++)
            {
                if (!string.IsNullOrEmpty(directCands[i]) && Directory.Exists(directCands[i]))
                {
                    how = "从 QQ 的记录里找到";
                    return new List<string> { directCands[i] };
                }
            }

            // 5. Shallow drive search (max depth 3 levels, 5-second deadline)
            double deadline = JsonUtil.UnixNowDouble() + 5.0;
            DriveInfo[] drives;
            try { drives = DriveInfo.GetDrives(); }
            catch { drives = new DriveInfo[0]; }

            for (int di = 0; di < drives.Length && JsonUtil.UnixNowDouble() < deadline; di++)
            {
                DriveInfo drv = drives[di];
                try
                {
                    if (!drv.IsReady || drv.DriveType == DriveType.CDRom || drv.DriveType == DriveType.Network)
                        continue;
                }
                catch { continue; }

                var stack = new Stack<Tuple<string, int>>();
                stack.Push(Tuple.Create(drv.RootDirectory.FullName, 0));
                while (stack.Count > 0 && JsonUtil.UnixNowDouble() < deadline)
                {
                    var cur = stack.Pop();
                    string d = cur.Item1;
                    int depth = cur.Item2;
                    string[] subdirs;
                    try { subdirs = Directory.GetDirectories(d); }
                    catch { continue; }

                    for (int si = 0; si < subdirs.Length; si++)
                    {
                        string sub = subdirs[si];
                        string name = Path.GetFileName(sub);
                        if (string.IsNullOrEmpty(name)) continue;
                        if (string.Equals(name, "Tencent Files", StringComparison.OrdinalIgnoreCase))
                        {
                            var accts = AccountsIn(sub);
                            if (accts.Count > 0)
                            {
                                how = "在磁盘上找到";
                                return new List<string> { NewestAccountPicDir(sub, accts) };
                            }
                        }
                        else if (string.Equals(name, "QQ", StringComparison.OrdinalIgnoreCase))
                        {
                            string directPic = Path.Combine(sub, "nt_qq", "nt_data", "Pic");
                            if (Directory.Exists(directPic))
                            {
                                how = "在磁盘上找到";
                                return new List<string> { directPic };
                            }
                        }
                        if (depth < 2 && name[0] != '$' && name[0] != '.')
                        {
                            string low = name.ToLowerInvariant();
                            if (low != "windows" && low != "program files" && low != "program files (x86)" && low != "programdata")
                                stack.Push(Tuple.Create(sub, depth + 1));
                        }
                    }
                }
            }

            how = "没找到 QQ 的图片缓存文件夹";
            return new List<string>();
        }

        // ================================================================ Cache directory refresh & scanning
        public bool EnsureDir()
        {
            return EnsureDir(false);
        }

        public bool EnsureDir(bool force)
        {
            string manual = (_settings != null ? _settings.GetStr("qq_pic_dir", "") : "").Trim();
            double now = JsonUtil.UnixNowDouble();
            bool fresh = false;
            if (string.IsNullOrEmpty(manual))
            {
                var seen = SeenPicDirs();
                lock (_lock)
                {
                    var curSet = new HashSet<string>(_picDirs, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < seen.Count; i++)
                        if (!curSet.Contains(seen[i])) { fresh = true; break; }
                }
            }

            if (!force && manual == _manual && now - _detectAt < 60.0 && !fresh)
            {
                lock (_lock) { return _picDirs.Count > 0; }
            }

            bool changed = manual != _manual;
            _manual = manual;
            _detectAt = now;

            var have = new List<string>();
            string curHow;
            lock (_lock)
            {
                for (int i = 0; i < _picDirs.Count; i++)
                    if (Directory.Exists(_picDirs[i])) have.Add(_picDirs[i]);
                curHow = _statusHow;
            }

            List<string> dirs;
            string how;
            if (have.Count > 0 && !changed && !force && string.IsNullOrEmpty(manual))
            {
                var running = RunningPicDirs();
                if (running.Count > 0)
                {
                    dirs = running;
                    bool same = SameSet(dirs, have);
                    how = same ? curHow : "从正在运行的 QQ 找到";
                }
                else
                {
                    dirs = have;
                    how = curHow;
                }
            }
            else
            {
                dirs = DetectPicDirs(manual, out how);
            }

            bool updated;
            lock (_lock)
            {
                updated = !SameSet(dirs, _picDirs);
                if (updated)
                {
                    _picDirs = dirs;
                    _dirMtimes.Clear();
                }
                _statusPicDir = string.Join("；", dirs.ToArray());
                _statusHow = how ?? "";
                _statusError = dirs.Count > 0 ? "" : (how ?? "");
            }

            if (updated)
            {
                for (int i = 0; i < dirs.Count; i++)
                    Logger.Info("qqcache", string.Format("QQ 图片缓存：{0}（{1}）", dirs[i], how));
            }
            return dirs.Count > 0;
        }

        private static bool SameSet(List<string> a, List<string> b)
        {
            if (a.Count != b.Count) return false;
            var sa = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < b.Count; i++)
                if (!sa.Contains(b[i])) return false;
            return true;
        }

        public int Refresh(bool force)
        {
            if (force)
            {
                lock (_lock) { _dirMtimes.Clear(); }
            }
            return ScanInternal(force);
        }

        public int Scan()
        {
            return ScanInternal(false);
        }

        private int ScanInternal(bool forceDir)
        {
            if (!EnsureDir(forceDir)) return 0;

            double now = JsonUtil.UnixNowDouble();
            DateTime localNow = DateTime.Now;
            var months = new List<string>();
            string m0 = localNow.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            months.Add(m0);
            string m1 = localNow.AddDays(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            if (m1 != m0) months.Add(m1);

            List<string> roots;
            lock (_lock) { roots = new List<string>(_picDirs); }

            string[] subs = new string[] { "Ori", "Thumb" };
            var newItems = new List<Tuple<string, double, string, string, string>>();
            double cutoff = now - KEEP;

            for (int ri = 0; ri < roots.Count; ri++)
            {
                string root = roots[ri];
                string acct = DirAcct(root);
                for (int mi = 0; mi < months.Count; mi++)
                {
                    string month = months[mi];
                    for (int si = 0; si < subs.Length; si++)
                    {
                        string sub = subs[si];
                        string d = Path.Combine(root, month, sub);
                        if (!Directory.Exists(d)) continue;

                        long dirMtime;
                        try { dirMtime = Directory.GetLastWriteTimeUtc(d).Ticks; }
                        catch { continue; }

                        if (!forceDir)
                        {
                            double dirMtimeUnix = (new DateTime(dirMtime, DateTimeKind.Utc) - EPOCH_UTC).TotalSeconds;
                            if (now - dirMtimeUnix >= 5.0)
                            {
                                lock (_lock)
                                {
                                    DirStamp prev;
                                    if (_dirMtimes.TryGetValue(d, out prev) && prev.MtimeTicks == dirMtime && (now - prev.ScannedAt) < 30.0)
                                        continue;
                                }
                            }
                        }

                        IEnumerable<string> files;
                        try { files = Directory.EnumerateFiles(d); }
                        catch { continue; }

                        foreach (string fp in files)
                        {
                            bool alreadyKnown;
                            lock (_lock)
                            {
                                alreadyKnown = _known.Contains(fp);
                                if (!alreadyKnown) _known.Add(fp);
                            }
                            if (alreadyKnown) continue;

                            string fname = Path.GetFileName(fp);
                            Match m = MD5_RE.Match(fname);
                            if (!m.Success) continue;

                            double t;
                            try
                            {
                                var fi = new FileInfo(fp);
                                DateTime cUtc = fi.CreationTimeUtc;
                                if (cUtc.Year < 2000) cUtc = fi.LastWriteTimeUtc;
                                t = (cUtc - EPOCH_UTC).TotalSeconds;
                            }
                            catch { continue; }

                            if (t < cutoff) continue;
                            newItems.Add(Tuple.Create(m.Groups[1].Value.ToLowerInvariant(), t, sub, fp, acct));
                        }

                        lock (_lock)
                        {
                            _dirMtimes[d] = new DirStamp { MtimeTicks = dirMtime, ScannedAt = now };
                        }
                    }
                }
            }

            int added = 0;
            lock (_lock)
            {
                for (int i = 0; i < newItems.Count; i++)
                {
                    var it = newItems[i];
                    string md5 = it.Item1;
                    double t = it.Item2;
                    string sub = it.Item3;
                    string path = it.Item4;
                    string acct = it.Item5;

                    CacheEntry f;
                    if (!_files.TryGetValue(md5, out f))
                    {
                        f = new CacheEntry();
                        _files[md5] = f;
                        added++;
                    }
                    double oldT;
                    bool hadOld = f.At.TryGetValue(acct, out oldT);
                    if (!hadOld || t < oldT)
                    {
                        if (hadOld) RemoveTimelineItem(oldT, md5, acct);
                        f.At[acct] = t;
                        InsertTimelineSorted(new TimelineItem(t, md5, acct));
                    }
                    if (sub == "Ori")
                    {
                        if (string.IsNullOrEmpty(f.Ori)) f.Ori = path;
                    }
                    else
                    {
                        f.Thumbs.Add(path);
                    }
                }

                // Prune items older than KEEP (24h)
                int cut = BisectLeft(cutoff, "");
                if (cut > 0)
                {
                    for (int i = 0; i < cut; i++)
                    {
                        TimelineItem ti = _timeline[i];
                        CacheEntry f;
                        if (_files.TryGetValue(ti.Md5, out f))
                        {
                            f.At.Remove(ti.Acct);
                            if (f.At.Count == 0)
                            {
                                _files.Remove(ti.Md5);
                                _dims.Remove(ti.Md5);
                            }
                        }
                    }
                    _timeline.RemoveRange(0, cut);
                }

                // Prune old months from _known to prevent unbounded memory growth
                if (_known.Count > 25000)
                {
                    var keepKnown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string p in _known)
                    {
                        bool inMonth = false;
                        for (int mi = 0; mi < months.Count; mi++)
                        {
                            if (p.IndexOf("\\" + months[mi] + "\\", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                inMonth = true;
                                break;
                            }
                        }
                        if (inMonth) keepKnown.Add(p);
                    }
                    _known.Clear();
                    foreach (string p in keepKnown) _known.Add(p);
                }

                _statusFiles = _files.Count;
                _statusLastScan = now;
            }
            return added;
        }

        private int BisectLeft(double t, string md5)
        {
            int lo = 0, hi = _timeline.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                TimelineItem cur = _timeline[mid];
                int cmp = cur.Time.CompareTo(t);
                if (cmp == 0) cmp = string.CompareOrdinal(cur.Md5, md5);
                if (cmp < 0) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        private int BisectRight(double t, string md5)
        {
            int lo = 0, hi = _timeline.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                TimelineItem cur = _timeline[mid];
                int cmp = cur.Time.CompareTo(t);
                if (cmp == 0) cmp = string.CompareOrdinal(cur.Md5, md5);
                if (cmp <= 0) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        private void InsertTimelineSorted(TimelineItem item)
        {
            int lo = 0, hi = _timeline.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_timeline[mid].CompareTo(item) < 0) lo = mid + 1;
                else hi = mid;
            }
            _timeline.Insert(lo, item);
        }

        private void RemoveTimelineItem(double t, string md5, string acct)
        {
            int idx = BisectLeft(t, md5);
            while (idx < _timeline.Count && _timeline[idx].Time == t && _timeline[idx].Md5 == md5)
            {
                if (_timeline[idx].Acct == acct)
                {
                    _timeline.RemoveAt(idx);
                    return;
                }
                idx++;
            }
        }

        // ================================================================ Public query APIs
        public List<Tuple<double, string>> Candidates(double t0, double t1)
        {
            return Candidates(t0, t1, "");
        }

        public List<Tuple<double, string>> Candidates(double t0, double t1, string acct)
        {
            acct = acct ?? "";
            var got = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            lock (_lock)
            {
                int lo = BisectLeft(t0, "");
                int hi = BisectRight(t1, "~");
                for (int i = lo; i < hi; i++)
                {
                    TimelineItem it = _timeline[i];
                    if (acct.Length == 0 || it.Acct.Length == 0 || it.Acct == acct)
                    {
                        if (!got.ContainsKey(it.Md5))
                        {
                            got[it.Md5] = it.Time;
                            order.Add(it.Md5);
                        }
                    }
                }
            }
            var res = new List<Tuple<double, string>>(order.Count);
            for (int i = 0; i < order.Count; i++)
                res.Add(Tuple.Create(got[order[i]], order[i]));
            return res;
        }

        public string OriPath(string md5)
        {
            if (string.IsNullOrEmpty(md5)) return null;
            string ori;
            lock (_lock)
            {
                CacheEntry f;
                if (!_files.TryGetValue(md5, out f)) return null;
                ori = f.Ori;
            }
            return !string.IsNullOrEmpty(ori) && File.Exists(ori) ? ori : null;
        }

        public string BestPath(string md5)
        {
            if (string.IsNullOrEmpty(md5)) return null;
            string ori;
            List<string> thumbsCopy;
            lock (_lock)
            {
                CacheEntry f;
                if (!_files.TryGetValue(md5, out f)) return null;
                ori = f.Ori;
                thumbsCopy = new List<string>(f.Thumbs);
            }
            if (!string.IsNullOrEmpty(ori) && File.Exists(ori))
                return ori;

            var existing = new List<Tuple<bool, long, string>>();
            for (int i = 0; i < thumbsCopy.Count; i++)
            {
                string p = thumbsCopy[i];
                try
                {
                    if (!File.Exists(p)) continue;
                    long sz = new FileInfo(p).Length;
                    bool is720 = p.IndexOf("_720", StringComparison.OrdinalIgnoreCase) >= 0;
                    existing.Add(Tuple.Create(is720, sz, p));
                }
                catch { }
            }
            if (existing.Count == 0) return null;
            existing.Sort(delegate(Tuple<bool, long, string> a, Tuple<bool, long, string> b)
            {
                int c = b.Item1.CompareTo(a.Item1);
                return c != 0 ? c : b.Item2.CompareTo(a.Item2);
            });
            return existing[0].Item3;
        }

        public List<string> AllPaths(string md5)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(md5)) return res;
            lock (_lock)
            {
                CacheEntry f;
                if (!_files.TryGetValue(md5, out f)) return res;
                if (!string.IsNullOrEmpty(f.Ori)) res.Add(f.Ori);
                for (int i = 0; i < f.Thumbs.Count; i++)
                    if (!string.IsNullOrEmpty(f.Thumbs[i])) res.Add(f.Thumbs[i]);
            }
            return res;
        }

        public Tuple<int, int> SizeOf(string md5)
        {
            if (string.IsNullOrEmpty(md5)) return null;
            lock (_lock)
            {
                Tuple<int, int> cached;
                if (_dims.TryGetValue(md5, out cached)) return cached;
            }
            string p = BestPath(md5);
            if (string.IsNullOrEmpty(p)) return null;
            Tuple<int, int> s = ImageDims(p);
            if (s != null && s.Item1 > 0 && s.Item2 > 0)
            {
                lock (_lock) { _dims[md5] = s; }
            }
            return s;
        }

        public Dictionary<string, object> GetStatus()
        {
            lock (_lock)
            {
                return new Dictionary<string, object>
                {
                    { "pic_dir", _statusPicDir },
                    { "how", _statusHow },
                    { "files", _statusFiles },
                    { "last_scan", _statusLastScan },
                    { "error", _statusError }
                };
            }
        }
    }
}
