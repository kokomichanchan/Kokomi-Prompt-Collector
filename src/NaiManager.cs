using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace KokomiCollector
{
    public sealed class NaiException : Exception
    {
        public readonly int Code;
        public readonly bool Retry;
        public readonly int Wait;
        public readonly bool Fatal;
        public readonly bool Preflight;
        public readonly int QuotaWait;
        public readonly bool Upstream;

        public NaiException(string message, int code, bool retry, int wait, bool fatal, bool preflight, int quotaWait, bool upstream)
            : base(message)
        {
            Code = code;
            Retry = retry;
            Wait = wait;
            Fatal = fatal;
            Preflight = preflight;
            QuotaWait = quotaWait;
            Upstream = upstream;
        }

        public NaiException(string message)
            : this(message, 0, false, 0, false, false, 0, false) { }

        public bool Busy
        {
            get { return Upstream || (Retry && (Code == 0 || Code == 429 || Code == 503)); }
        }
    }

    public sealed class NaiFreeSize
    {
        public readonly int Width;
        public readonly int Height;
        public readonly string Ratio;
        public readonly string Group;

        public NaiFreeSize(int width, int height, string ratio, string group)
        {
            Width = width;
            Height = height;
            Ratio = ratio;
            Group = group;
        }
    }

    /// <summary>
    /// NovelAI 官方 API 与 Takoma 中转站预览生图管理器：
    /// 免费规格严守防扣 Anlas、生成前/后账户余额核查、提示词预处理与 V3/V4/V4.5/V5 协议封装、
    /// 手动 FIFO 队列 + 自动节流（间隔/每小时/每日/同用户防刷屏）、LLM 换角色与回退、目录归类与数据库记账。
    /// </summary>
    public sealed class NaiManager
    {
        static NaiManager()
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;
        }

        public const string NAI_BASE = "https://image.novelai.net";
        public const string NAI_API_DATA_URL = "https://api.novelai.net/user/data";
        public const string TAKOMA_BASE = "https://api.takoma.app";
        public const int FREE_MAX_PIXELS = 1024 * 1024;
        public const int FREE_MAX_STEPS = 28;
        public const int V5_CHAR_LIMIT = 22;
        public const int STD_CREDITS = 26;
        public const string V5_CURATED = "nai-diffusion-5-curated";
        public const string V5_TURBO = "nai-diffusion-5-full-medium";
        public const string TRANSPARENT_TAG = "transparent background";
        public const string AUTO_TEXT_PREFIX = "teXt:";

        private const int TURBO_FIXED_STEPS = 14;
        private const string TURBO_FIXED_SAMPLER = "k_euler_ancestral";
        private const string TURBO_FIXED_UC = "heavy";
        private const int LATER_MAX = 3;

        private static readonly int[] LATER_WAITS = new int[] { 60, 120, 300, 600, 1800 };
        private static readonly int[] DEFAULT_RETRY_WAITS = new int[] { 30, 60, 90 };

        public static readonly Dictionary<string, string> ModelNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "nai-diffusion-5-full", "NAI V5 Full" },
            { "nai-diffusion-5-full-medium", "NAI V5 Full Turbo" },
            { "nai-diffusion-5-curated", "NAI V5 Curated" },
            { "nai-diffusion-4-5-full", "NAI V4.5 Full" },
            { "nai-diffusion-4-5-curated", "NAI V4.5 Curated" },
            { "nai-diffusion-4-full", "NAI V4 Full" },
            { "nai-diffusion-4-curated-preview", "NAI V4 Curated" },
            { "nai-diffusion-3", "NAI V3 Anime" }
        };

        private static readonly Dictionary<string, string> PROVIDER_NAMES = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "nai", "NovelAI 官方" },
            { "takoma", "Takoma" }
        };

        private static readonly Dictionary<string, string> PROVIDER_BASES = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "nai", NAI_BASE },
            { "takoma", TAKOMA_BASE }
        };

        public static readonly NaiFreeSize[] FreeSizes = new NaiFreeSize[]
        {
            new NaiFreeSize(832, 1216, "2:3", "标准"),
            new NaiFreeSize(1216, 832, "3:2", "标准"),
            new NaiFreeSize(1024, 1024, "1:1", "标准"),
            new NaiFreeSize(640, 1536, "9:21", "Normal"),
            new NaiFreeSize(768, 1344, "9:16", "Normal"),
            new NaiFreeSize(896, 1152, "3:4", "Normal"),
            new NaiFreeSize(1152, 896, "4:3", "Normal"),
            new NaiFreeSize(1344, 768, "16:9", "Normal"),
            new NaiFreeSize(1536, 640, "21:9", "Normal"),
            new NaiFreeSize(384, 960, "9:21", "Small"),
            new NaiFreeSize(448, 832, "9:16", "Small"),
            new NaiFreeSize(512, 768, "2:3", "Small"),
            new NaiFreeSize(576, 704, "3:4", "Small"),
            new NaiFreeSize(640, 640, "1:1", "Small"),
            new NaiFreeSize(704, 576, "4:3", "Small"),
            new NaiFreeSize(768, 512, "3:2", "Small"),
            new NaiFreeSize(832, 448, "16:9", "Small"),
            new NaiFreeSize(960, 384, "21:9", "Small")
        };

        private static readonly HashSet<long> FREE_SIZE_KEYS = BuildFreeSizeSet();

        private static readonly string[] PAID_KEYS = new string[]
        {
            "image", "mask", "reference_image", "reference_image_multiple", "reference_strength_multiple",
            "reference_information_extracted_multiple", "director_reference_images", "director_reference_descriptions",
            "director_reference_strength_values", "director_reference_secondary_strength_values",
            "director_reference_information_extracted"
        };

        private static readonly string[] V5_SAMPLERS = new string[]
        {
            "k_euler_ancestral", "k_euler", "k_dpmpp_2s_ancestral", "k_dpmpp_2m_sde", "k_dpmpp_2m", "k_dpmpp_sde"
        };

        private static readonly string[] ALL_SAMPLERS = new string[]
        {
            "k_euler_ancestral", "k_euler", "k_dpmpp_2s_ancestral", "k_dpmpp_2m_sde", "k_dpmpp_2m", "k_dpmpp_sde", "ddim"
        };

        private static readonly string[] NOISE_SCHEDULES = new string[]
        {
            "native", "karras", "exponential", "polyexponential"
        };

        private static readonly string[] TAG_HINT_IDS = new string[]
        {
            "none", "standard", "heavy", "light", "humanFocus", "furryFocus",
            "lowQualityPlusBadAnatomy", "lowQuality", "badAnatomy"
        };

        private static readonly Dictionary<string, string> V5_QUALITY = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "standard", "very aesthetic, masterpiece, no text" },
            { "light", "very aesthetic, amazing quality, no text" },
            { "none", "" }
        };

        private const string UC_HEAVY =
            "lowres, artistic error, film grain, scan artifacts, worst quality, bad quality, jpeg artifacts, very displeasing, " +
            "chromatic aberration, dithering, halftone, screentone, multiple views, logo, too many watermarks, negative space, blank page";

        private static readonly Dictionary<string, string> V5_UC = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "heavy", UC_HEAVY },
            { "light", "lowres, bad hands, bad anatomy, artistic error, sepia, white haze, worst quality, very displeasing, jpeg artifacts, 0::ai-generated::" },
            { "furryFocus", "{worst quality}, distracting watermark, unfinished, bad quality, {widescreen}, upscale, {sequence}, {{grandfathered content}}, blurred foreground, chromatic aberration, sketch, everyone, [sketch background], simple, [flat colors], ych (character), outline, multiple scenes, [[horror (theme)]], comic" },
            { "humanFocus", UC_HEAVY + ", @_@, mismatched pupils, glowing eyes, bad anatomy" },
            { "none", "" }
        };

        private static readonly Dictionary<string, string> TAKOMA_CODE_TEXT = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "E_AUTH_INVALID", "登录码无效、已冻结或已吊销" },
            { "E_API_TIER_FORBIDDEN", "当前套餐不含兼容 API" },
            { "E_RATE_LIMIT", "请求太频繁" },
            { "E_RATE_LIMIT_DAILY_QUOTA", "今天的额度已用完" },
            { "E_RATE_LIMIT_LEGACY_COOLDOWN", "旧模型免费张数冷却中" },
            { "E_RATE_LIMIT_API_BURST", "连续出图太久，正在退避" },
            { "E_RATE_LIMIT_API_UPSTREAM_ERROR", "连续报错，暂停一会儿" },
            { "E_JOB_ALREADY_DELIVERED", "这张图已经生成并扣费，但结果没收到" },
            { "E_UPSTREAM_QUOTA", "Takoma 那边出图用的账号余额不够了（不是你的额度，你的 Anlas 没被扣）" }
        };

        private static readonly HashSet<string> UPSTREAM_CODES = new HashSet<string>(StringComparer.Ordinal)
        {
            "E_UPSTREAM_QUOTA"
        };

        private static readonly string[] NAI_CFG_KEYS = new string[]
        {
            "nai_mode", "nai_provider", "nai_base", "nai_token", "takoma_code",
            "nai_model", "nai_width", "nai_height", "nai_negative", "nai_steps", "nai_scale",
            "nai_sampler", "nai_noise", "nai_uc_preset", "nai_quality",
            "nai_quality_preset", "nai_uc", "nai_extra", "nai_seed", "nai_cfg_rescale",
            "nai_variety", "nai_decrisp", "nai_transparent", "nai_prefix", "nai_suffix",
            "nai_conv_weight", "nai_strip_lora", "nai_auto_text",
            "nai_edit_mode", "nai_edit_character", "nai_edit_style", "nai_edit_filters", "nai_edit_fallback",
            "nai_auto_interval", "nai_auto_per_hour", "nai_auto_per_day",
            "nai_auto_user_window", "nai_auto_user_limit", "nai_auto_since",
            "nai_retry_waits", "api_timeout"
        };

        private static readonly Regex TAKOMA_BEARER_RE = new Regex(@"^\s*(?:bearer[\s:]+)*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TAKOMA_CLEAN_RE = new Regex(@"[^A-Za-z0-9]", RegexOptions.Compiled);
        private static readonly Regex TAKOMA_CODE_RE = new Regex(@"^[A-HJ-NP-Z2-9]{16}$", RegexOptions.Compiled);

        private static readonly Regex NEG_RE = new Regex(@"(^|\n)\s*(negative prompt|neg prompt|负面提示词|反向提示词|负面词|反向词|undesired content|uc)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PARAM_RE = new Regex(@"(^|\n)\s*(steps|sampler|cfg scale|seed|size|model hash|clip skip)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SIZE_RE = new Regex(@"size\s*[:：]\s*(\d{3,4})\s*[x×*]\s*(\d{3,4})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SD_WEIGHT_RE = new Regex(@"\(([^():\n]+?):\s*(-?\d+(?:\.\d+)?)\)", RegexOptions.Compiled);
        private static readonly Regex LORA_RE = new Regex(@"<(?:lora|lyco|hypernet):[^>]+>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CHAR_RE = new Regex(@"(?:^|\n)\s*(?:char(?:acter)?\s*\d+|角色\s*\d+)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex POS_PREFIX_RE = new Regex(@"^\s*(positive prompt|正面提示词|正向提示词|prompt)\s*[:：]\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TIDY_COMMA_RE = new Regex(@"(,\s*){2,}", RegexOptions.Compiled);
        private static readonly Regex CHAR_KEY_NUM_RE = new Regex(@"^character_?\d+$", RegexOptions.Compiled);

        private static readonly Regex LOOSE_V4_RE = new Regex(@"(?:[""']?char_captions[""']?\s*:\s*\[|[""']?char_caption[""']?\s*:\s*[""'])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LOOSE_NEG_SPLIT_RE = new Regex(@"[""']?v4_negative_prompt[""']?\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LOOSE_CC_HDR_RE = new Regex(@"[""']?char_captions[""']?\s*:\s*\[", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LOOSE_CHAR_KEY_RE = new Regex(@"[""']?char_caption[""']?\s*:\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LOOSE_BASE_KEY_RE = new Regex(@"^.*?[""']?base_caption[""']?\s*:\s*", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex LOOSE_WRAPPER_PREFIX_RE = new Regex(@"^[\s\{\[]*(?:[""']?(?:v4_prompt|caption)[""']?\s*:\s*\{\s*)*", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private static readonly Regex LOOSE_CHAR_END_RE = new Regex(
            @"(?:^[ \t]*[""']?centers[""']?\s*:|" +
            @"^[ \t]*\d+\s*:\s*\{|" +
            @"^[ \t]*[\}\]]+\s*,?\s*$|" +
            @"(?:\r?\n){2,}\s*(?:nai\s*[345](?:\.\d+)?(?:\s*(?:full|curated|turbo))?|v[345](?:\.\d+)?)\s*$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);
        private static readonly Regex LOOSE_TRAIL_RE = new Regex(@"[\s,，]+$", RegexOptions.Compiled);
        private static readonly Regex LOOSE_ONLY_PUNCT_RE = new Regex(@"^[\{\}\[\],\s]*$", RegexOptions.Compiled);

        private static readonly Regex TEXT_BLOCK_RE = new Regex(@"(?:^|\s|[,.:\[\]{}、。])text:(?!:)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex CJK_RE = new Regex(@"[\u3000-\u303f\u3040-\u309f\u30a0-\u30ff\uff00-\uff9f\u4e00-\u9faf\u3400-\u4dbf]", RegexOptions.Compiled);
        private static readonly Regex TRAIL_WS_COMMA_RE = new Regex(@"[\s,]+$", RegexOptions.Compiled);
        private static readonly Regex DIGITS_ONLY_RE = new Regex(@"^\d+$", RegexOptions.Compiled);

        private static readonly uint[] CRC32_TABLE = BuildCrc32Table();
        private static readonly object _rngLock = new object();
        private static readonly Random _rng = new Random();

        private readonly Store _store;
        private readonly AppSettings _settings;
        private readonly string _previewsDir;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        private readonly object _stateLock = new object();
        private readonly HashSet<string> _rawPreviewKeys = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _putBack = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<double> _autoTimes = new List<double>();

        private volatile bool _stopFlag = false;
        private volatile bool _busy = false;
        private int _done = 0;
        private int _failed = 0;
        private string _lastError = "";
        private double _lastAt = 0;
        private string _autoPaused = "";
        private string _anlasStop = "";
        private double _quotaWaitUntil = 0;
        private string _quotaMsg = "";
        private Dictionary<string, object> _account = null;
        private int _laterFails = 0;
        private string _safeKey = null;

        private string _trackedProvider;
        private string _trackedToken;
        private string _trackedMode;

        /// <summary>
        /// 解耦的 LLM 换角色委托：入参 (prompt, system, timeoutSec, kind)，返回 Tuple(text, error)。
        /// </summary>
        public Func<string, string, int, string, Tuple<string, string>> AskLlm;
        public Func<bool> IsAiAvailable;
        public Func<bool> IsAiDailyReached;
        public Func<bool> IsAiAuthError;

        private sealed class CallMeta
        {
            public string Provider = "";
            public string Model = "";
            public string AskedModel = "";
            public int? Width;
            public int? Height;
            public int? Steps;
            public double? AnlasBefore;
            public double? AnlasAfter;
        }

        private sealed class PreviewTask
        {
            public long RowId;
            public string Text;
            public string TextHash;
            public string OldPreviewJson;
            public string Title;
            public List<long> SameIds;
            public bool Auto;
            public bool RawMode;
        }

        private sealed class HttpResp
        {
            public byte[] Body;
            public WebHeaderCollection Headers;
            public string ContentType;
        }

        public NaiManager(Store store, AppSettings settings, string dataDir)
            : this(store, settings, dataDir, null, null, null, null) { }

        public NaiManager(
            Store store,
            AppSettings settings,
            string dataDir,
            Func<string, string, int, string, Tuple<string, string>> askLlm)
            : this(store, settings, dataDir, askLlm, null, null, null) { }

        public NaiManager(
            Store store,
            AppSettings settings,
            string dataDir,
            Func<string, string, int, string, Tuple<string, string>> askLlm,
            Func<bool> isAiAvailable,
            Func<bool> isAiDailyReached,
            Func<bool> isAiAuthError)
        {
            _store = store;
            _settings = settings;
            _previewsDir = AppPaths.PreviewsDir(dataDir);
            Directory.CreateDirectory(_previewsDir);
            AskLlm = askLlm;
            IsAiAvailable = isAiAvailable;
            IsAiDailyReached = isAiDailyReached;
            IsAiAuthError = isAiAuthError;

            _trackedProvider = Provider();
            _trackedToken = Token();
            _trackedMode = _settings.GetStr("nai_mode", "off");

            RecoverPreviews();
        }

        public bool StopFlag
        {
            get { return _stopFlag; }
            set
            {
                _stopFlag = value;
                if (value) Kick();
            }
        }

        public void Kick()
        {
            try { _wake.Set(); } catch { }
        }

        public bool IsBusy()
        {
            return _busy;
        }

        // ============================================================ Static Helpers

        private static HashSet<long> BuildFreeSizeSet()
        {
            var set = new HashSet<long>();
            for (int i = 0; i < FreeSizes.Length; i++)
                set.Add(SizeKey(FreeSizes[i].Width, FreeSizes[i].Height));
            return set;
        }

        private static long SizeKey(int w, int h)
        {
            return ((long)w << 32) | (uint)h;
        }

        private static uint[] BuildCrc32Table()
        {
            uint[] tbl = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                tbl[i] = c;
            }
            return tbl;
        }

        private static uint ComputeCrc32(byte[] data)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = 0; i < data.Length; i++)
                c = CRC32_TABLE[(c ^ data[i]) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }

        public static string NormalizeTakomaCode(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            string v = value.Normalize(NormalizationForm.FormKC);
            v = TAKOMA_BEARER_RE.Replace(v, "");
            v = TAKOMA_CLEAN_RE.Replace(v, "").ToUpperInvariant();
            if (!TAKOMA_CODE_RE.IsMatch(v)) return "";
            return v.Substring(0, 4) + "-" + v.Substring(4, 4) + "-" + v.Substring(8, 4) + "-" + v.Substring(12, 4);
        }

        public static bool IsTurbo(string model)
        {
            return model == V5_TURBO;
        }

        public static Tuple<int, int> NearestFreeSize(int w, int h)
        {
            if (FREE_SIZE_KEYS.Contains(SizeKey(w, h)))
                return Tuple.Create(w, h);
            double target = Math.Log((double)Math.Max(w, 1) / Math.Max(h, 1));
            NaiFreeSize best = FreeSizes[0];
            double bestDiff = double.MaxValue;
            for (int i = 0; i < FreeSizes.Length; i++)
            {
                if (FreeSizes[i].Group == "Small") continue;
                double diff = Math.Abs(Math.Log((double)FreeSizes[i].Width / FreeSizes[i].Height) - target);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = FreeSizes[i];
                }
            }
            return Tuple.Create(best.Width, best.Height);
        }

        public static Tuple<int, int> PickSize(Dictionary<string, object> cfg)
        {
            int w = JsonUtil.GetInt(cfg, "nai_width", 832);
            int h = JsonUtil.GetInt(cfg, "nai_height", 1216);
            if (w <= 0) w = 832;
            if (h <= 0) h = 1216;
            return NearestFreeSize(w, h);
        }

        private static bool HasNonEmptyValue(object v)
        {
            if (v == null) return false;
            if (v is string) return ((string)v).Length > 0;
            if (v is int) return (int)v != 0;
            if (v is long) return (long)v != 0;
            if (v is double) return Math.Abs((double)v) > 1e-12;
            if (v is bool) return (bool)v;
            var list = JsonUtil.AsList(v);
            if (list != null) return list.Count > 0;
            return true;
        }

        public static List<string> PaidFeatures(Dictionary<string, object> body, Dictionary<string, string> extraHeaders)
        {
            var why = new List<string>();
            var p = body != null ? JsonUtil.GetDict(body, "parameters") : null;
            int w = JsonUtil.GetInt(p, "width", 0);
            int h = JsonUtil.GetInt(p, "height", 0);
            if (!FREE_SIZE_KEYS.Contains(SizeKey(w, h)) || (long)w * h > FREE_MAX_PIXELS)
                why.Add(string.Format("尺寸 {0}×{1} 不是免费档位", w, h));
            int steps = JsonUtil.GetInt(p, "steps", 0);
            if (steps > FREE_MAX_STEPS)
                why.Add(string.Format("{0} 步，超过 {1} 步", steps, FREE_MAX_STEPS));
            int samples = JsonUtil.GetInt(p, "n_samples", 1);
            if (samples != 1)
                why.Add(string.Format("一次 {0} 张", samples));
            if (p != null)
            {
                for (int i = 0; i < PAID_KEYS.Length; i++)
                {
                    object val;
                    if (p.TryGetValue(PAID_KEYS[i], out val) && HasNonEmptyValue(val))
                    {
                        why.Add("带参考图 / 底图");
                        break;
                    }
                }
            }
            string action = JsonUtil.GetStr(body, "action", "generate");
            if (action != "generate")
                why.Add(string.Format("不是普通文生图（{0}）", action));
            if (extraHeaders != null)
            {
                foreach (var kv in extraHeaders)
                {
                    if (kv.Key != null && kv.Key.IndexOf("paid", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        why.Add("带“额度用完改扣 Anlas”的请求头");
                        break;
                    }
                }
            }
            return why;
        }

        public static void EnforceFree(Dictionary<string, object> paramsDict)
        {
            if (paramsDict == null) return;
            paramsDict["n_samples"] = 1;
            int steps = JsonUtil.GetInt(paramsDict, "steps", 23);
            if (steps <= 0) steps = 23;
            paramsDict["steps"] = Math.Max(1, Math.Min(steps, FREE_MAX_STEPS));
            int w = JsonUtil.GetInt(paramsDict, "width", 832);
            int h = JsonUtil.GetInt(paramsDict, "height", 1216);
            if (w <= 0) w = 832;
            if (h <= 0) h = 1216;
            var sz = NearestFreeSize(w, h);
            paramsDict["width"] = sz.Item1;
            paramsDict["height"] = sz.Item2;
            for (int i = 0; i < PAID_KEYS.Length; i++)
                paramsDict.Remove(PAID_KEYS[i]);
        }

        // ============================================================ Prompt Parsing

        public static Tuple<string, List<string>> TryParseJsonCaption(string t)
        {
            if (string.IsNullOrEmpty(t)) return null;
            var j = JsonUtil.ParseDict(t);
            if (j == null) return null;

            object capObj = j.ContainsKey("caption") ? j["caption"] : null;
            if (capObj == null)
            {
                var v4 = JsonUtil.GetDict(j, "v4_prompt");
                if (v4 != null && v4.ContainsKey("caption")) capObj = v4["caption"];
            }
            if (capObj == null)
            {
                var sum = JsonUtil.GetDict(j, "summary");
                if (sum != null && sum.ContainsKey("caption")) capObj = sum["caption"];
            }

            string baseCap = "";
            var chars = new List<string>();
            var capDict = capObj as Dictionary<string, object>;
            if (capDict != null)
            {
                baseCap = JsonUtil.GetStr(capDict, "base_caption", "");
                var cList = capDict.ContainsKey("char_captions") ? JsonUtil.AsList(capDict["char_captions"]) : null;
                if (cList != null)
                {
                    for (int i = 0; i < cList.Count; i++)
                    {
                        var cd = cList[i] as Dictionary<string, object>;
                        if (cd != null)
                        {
                            string cc = JsonUtil.GetStr(cd, "char_caption", "");
                            if (!string.IsNullOrEmpty(cc)) chars.Add(cc);
                        }
                    }
                }
            }
            else if (capObj is string)
            {
                baseCap = (string)capObj;
            }

            if (string.IsNullOrEmpty(baseCap)) baseCap = JsonUtil.GetStr(j, "base_caption", "");
            if (string.IsNullOrEmpty(baseCap)) baseCap = JsonUtil.GetStr(j, "prompt", "");

            foreach (var kv in j)
            {
                if (CHAR_KEY_NUM_RE.IsMatch(kv.Key))
                {
                    var cd = kv.Value as Dictionary<string, object>;
                    if (cd != null)
                    {
                        string c = JsonUtil.GetStr(cd, "caption", "");
                        if (string.IsNullOrEmpty(c)) c = JsonUtil.GetStr(cd, "char_caption", "");
                        if (string.IsNullOrEmpty(c)) c = JsonUtil.GetStr(cd, "description", "");
                        if (!string.IsNullOrEmpty(c)) chars.Add(c);
                    }
                }
            }

            if (string.IsNullOrEmpty(baseCap) && chars.Count == 0) return null;
            return Tuple.Create(baseCap, chars);
        }

        private static int CountChar(string s, char ch)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++) if (s[i] == ch) n++;
            return n;
        }

        private static string StripLooseQuote(string s, char opened)
        {
            s = (s ?? "").Trim();
            if (opened != '\0' && s.Length > 0 && s[0] == opened)
                s = s.Substring(1);
            s = LOOSE_TRAIL_RE.Replace(s, "");
            if (opened != '\0')
            {
                if (s.Length > 0 && s[s.Length - 1] == opened && CountChar(s, opened) % 2 == 1)
                    s = s.Substring(0, s.Length - 1);
            }
            else
            {
                char[] qs = new char[] { '"', '\'' };
                for (int i = 0; i < qs.Length; i++)
                {
                    char q = qs[i];
                    if (s.Length >= 2 && s[0] == q && s[s.Length - 1] == q)
                    {
                        s = s.Substring(1, s.Length - 2);
                        break;
                    }
                    if (s.Length > 0 && s[s.Length - 1] == q && CountChar(s, q) % 2 == 1)
                    {
                        s = s.Substring(0, s.Length - 1);
                        break;
                    }
                    if (s.Length > 0 && s[0] == q && CountChar(s, q) % 2 == 1)
                    {
                        s = s.Substring(1);
                        break;
                    }
                }
            }
            return LOOSE_TRAIL_RE.Replace(s, "").Trim();
        }

        private static Tuple<string, List<string>> ExtractLooseBlock(string block)
        {
            Match hdr = LOOSE_CC_HDR_RE.Match(block);
            Match firstChar = LOOSE_CHAR_KEY_RE.Match(block);
            if (!hdr.Success && !firstChar.Success)
                return Tuple.Create("", new List<string>());

            int splitAt;
            if (hdr.Success && firstChar.Success) splitAt = Math.Min(hdr.Index, firstChar.Index);
            else splitAt = hdr.Success ? hdr.Index : firstChar.Index;

            string rawBase = block.Substring(0, splitAt).Trim();
            if (LOOSE_BASE_KEY_RE.IsMatch(rawBase))
                rawBase = LOOSE_BASE_KEY_RE.Replace(rawBase, "", 1);
            else
                rawBase = LOOSE_WRAPPER_PREFIX_RE.Replace(rawBase, "", 1);

            string baseText = StripLooseQuote(rawBase, '\0');
            if (LOOSE_ONLY_PUNCT_RE.IsMatch(baseText)) baseText = "";

            string rest = block.Substring(splitAt);
            MatchCollection ms = LOOSE_CHAR_KEY_RE.Matches(rest);
            var chars = new List<string>();
            for (int idx = 0; idx < ms.Count; idx++)
            {
                int start = ms[idx].Index + ms[idx].Length;
                int end = (idx + 1 < ms.Count) ? ms[idx + 1].Index : rest.Length;
                string chunk = rest.Substring(start, end - start).TrimStart();
                char opened = '\0';
                if (chunk.Length > 0 && (chunk[0] == '"' || chunk[0] == '\''))
                {
                    opened = chunk[0];
                    chunk = chunk.Substring(1);
                }
                Match em = LOOSE_CHAR_END_RE.Match(chunk);
                if (em.Success)
                    chunk = chunk.Substring(0, em.Index);
                string cleaned = StripLooseQuote(chunk, opened);
                if (!string.IsNullOrEmpty(cleaned))
                    chars.Add(cleaned);
            }
            return Tuple.Create(baseText, chars);
        }

        public static ParsedPrompt TryParseLooseV4Caption(string t)
        {
            if (string.IsNullOrEmpty(t) || !LOOSE_V4_RE.IsMatch(t)) return null;
            Match nm = LOOSE_NEG_SPLIT_RE.Match(t);
            string posBlk = nm.Success ? t.Substring(0, nm.Index) : t;
            string negBlk = nm.Success ? t.Substring(nm.Index + nm.Length) : "";
            var posRes = ExtractLooseBlock(posBlk);
            if (posRes.Item2.Count == 0) return null;

            var p = new ParsedPrompt();
            p.Positive = posRes.Item1;
            p.Chars = posRes.Item2;
            if (!string.IsNullOrEmpty(negBlk))
            {
                var negRes = ExtractLooseBlock(negBlk);
                p.Negative = negRes.Item1;
                for (int i = 0; i < negRes.Item2.Count; i++)
                {
                    if (!string.IsNullOrEmpty(negRes.Item2[i]))
                        p.CharNeg[i] = negRes.Item2[i];
                }
            }
            return p;
        }

        private static string ConvertPromptSyntax(string s, bool convWeight, bool stripLora)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (stripLora)
                s = LORA_RE.Replace(s, "");
            if (convWeight)
            {
                s = SD_WEIGHT_RE.Replace(s, delegate(Match m)
                {
                    double v;
                    if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                        return v.ToString("G", CultureInfo.InvariantCulture) + "::" + m.Groups[1].Value.Trim() + "::";
                    return m.Value;
                });
            }
            return s;
        }

        private static string TidyPrompt(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return TIDY_COMMA_RE.Replace(s, ", ").Trim(' ', ',', '\n');
        }

        public static ParsedPrompt ToNai(string text, bool convWeight, bool stripLora)
        {
            string t = (text ?? "").Trim();
            Tuple<int, int> size = null;
            Match sm = SIZE_RE.Match(t);
            if (sm.Success)
            {
                int sw, sh;
                if (int.TryParse(sm.Groups[1].Value, out sw) && int.TryParse(sm.Groups[2].Value, out sh))
                    size = Tuple.Create(sw, sh);
            }

            if (t.StartsWith("{", StringComparison.Ordinal))
            {
                var js = TryParseJsonCaption(t);
                if (js != null)
                {
                    var jp = new ParsedPrompt();
                    jp.Positive = js.Item1;
                    jp.Chars = js.Item2;
                    jp.Size = size;
                    return jp;
                }
            }

            var loose = TryParseLooseV4Caption(t);
            if (loose != null)
            {
                var lp = new ParsedPrompt();
                lp.Positive = TidyPrompt(ConvertPromptSyntax(loose.Positive, convWeight, stripLora));
                lp.Negative = TidyPrompt(ConvertPromptSyntax(loose.Negative, convWeight, stripLora));
                for (int i = 0; i < loose.Chars.Count; i++)
                {
                    string c = loose.Chars[i];
                    if (!string.IsNullOrEmpty(c.Trim()))
                        lp.Chars.Add(TidyPrompt(ConvertPromptSyntax(c, convWeight, stripLora)));
                }
                lp.Size = size;
                return lp;
            }

            string pos;
            string neg = "";
            Match nm = NEG_RE.Match(t);
            if (nm.Success)
            {
                pos = t.Substring(0, nm.Index);
                string rest = t.Substring(nm.Index + nm.Length);
                Match pm = PARAM_RE.Match(rest);
                neg = (pm.Success ? rest.Substring(0, pm.Index) : rest).Trim();
            }
            else
            {
                Match pm = PARAM_RE.Match(t);
                pos = pm.Success ? t.Substring(0, pm.Index) : t;
            }

            pos = POS_PREFIX_RE.Replace(pos.Trim(), "", 1);
            var chars = new List<string>();
            string[] parts = CHAR_RE.Split(pos);
            if (parts.Length > 1)
            {
                pos = parts[0];
                for (int i = 1; i < parts.Length; i++)
                {
                    if (!string.IsNullOrEmpty(parts[i].Trim()))
                        chars.Add(TidyPrompt(ConvertPromptSyntax(parts[i], convWeight, stripLora)));
                }
            }

            var res = new ParsedPrompt();
            res.Positive = TidyPrompt(ConvertPromptSyntax(pos, convWeight, stripLora));
            res.Negative = TidyPrompt(ConvertPromptSyntax(neg, convWeight, stripLora));
            res.Chars = chars;
            res.Size = size;
            return res;
        }

        // ============================================================ V5 & Payload Building

        public static string V5QualitySuffix(string preset, bool transparent)
        {
            string suffix;
            if (!V5_QUALITY.TryGetValue(preset ?? "", out suffix)) suffix = "";
            if (transparent)
                suffix = !string.IsNullOrEmpty(suffix) ? (TRANSPARENT_TAG + ", " + suffix) : TRANSPARENT_TAG;
            return suffix;
        }

        public static string V5InsertBeforeText(string prompt, string suffix)
        {
            if (string.IsNullOrEmpty(suffix)) return prompt ?? "";
            string p = prompt ?? "";
            int bar = p.IndexOf('|');
            string first = bar >= 0 ? p.Substring(0, bar) : p;
            Match m = TEXT_BLOCK_RE.Match(first);
            int end = m.Success ? m.Index : first.Length;
            string desc = p.Substring(0, end);
            string rest = p.Substring(end);
            bool atStart = m.Success && m.Index == 0 && string.Equals(m.Value, "text:", StringComparison.OrdinalIgnoreCase);
            string wrapped = !string.IsNullOrEmpty(desc) ? (desc + ", " + suffix) : suffix;
            return wrapped + (atStart && !string.IsNullOrEmpty(wrapped) ? ", " : "") + rest;
        }

        public static string V5ApplyQuality(string prompt, string preset, bool transparent)
        {
            return V5InsertBeforeText(prompt, V5QualitySuffix(preset, transparent));
        }

        private static char ClosingQuote(char ch)
        {
            if (ch == '"') return '"';
            if (ch == '\u201c') return '\u201d';
            if (ch == '\u300c') return '\u300d';
            if (ch == '\'') return '\'';
            if (ch == '\u2018') return '\u2019';
            return '\0';
        }

        private static List<string> QuotedSegments(string text)
        {
            var found = new List<string>();
            if (string.IsNullOrEmpty(text)) return found;
            int i = 0;
            int n = text.Length;
            while (i < n)
            {
                char closing = ClosingQuote(text[i]);
                if (closing == '\0' || (text[i] == '\'' && i > 0 && !char.IsWhiteSpace(text[i - 1]) && text[i - 1] != ',' && text[i - 1] != '.'))
                {
                    i++;
                    continue;
                }
                bool skipApos = (closing == '\'' || closing == '\u2019');
                int end = i + 1;
                while (end < n && (text[end] != closing || (skipApos && end + 1 < n && char.IsLetterOrDigit(text[end + 1]))))
                    end++;
                if (end >= n)
                {
                    i++;
                    continue;
                }
                string inner = text.Substring(i + 1, end - i - 1).Trim();
                if (!string.IsNullOrEmpty(inner))
                    found.Add(inner);
                i = end + 1;
            }
            return found;
        }

        public static string V5TextBlock(string prompt, IList<string> chars)
        {
            if (TEXT_BLOCK_RE.IsMatch(prompt ?? "")) return null;
            if (chars != null)
            {
                for (int i = 0; i < chars.Count; i++)
                    if (TEXT_BLOCK_RE.IsMatch(chars[i] ?? "")) return null;
            }
            var per = new List<List<string>>();
            per.Add(QuotedSegments(prompt));
            if (chars != null)
            {
                for (int i = 0; i < chars.Count; i++)
                    if (!string.IsNullOrEmpty(chars[i]))
                        per.Add(QuotedSegments(chars[i]));
            }
            var joinedSb = new StringBuilder();
            for (int i = 0; i < per.Count; i++)
                for (int j = 0; j < per[i].Count; j++)
                    joinedSb.Append(per[i][j]);
            string joined = joinedSb.ToString();
            if (joined.Length > 0 && (double)CJK_RE.Matches(joined).Count / joined.Length > 0.3)
            {
                for (int i = 0; i < per.Count; i++)
                    per[i].Reverse();
            }
            var segs = new List<string>();
            for (int i = 0; i < per.Count; i++)
                segs.AddRange(per[i]);
            return segs.Count > 0 ? (AUTO_TEXT_PREFIX + " " + string.Join("\n\n", segs.ToArray())) : null;
        }

        public static string V5AppendTextBlock(string prompt, IList<string> chars)
        {
            string block = V5TextBlock(prompt, chars);
            if (string.IsNullOrEmpty(block)) return prompt ?? "";
            string trimmed = TRAIL_WS_COMMA_RE.Replace(prompt ?? "", "");
            return !string.IsNullOrEmpty(trimmed) ? (trimmed + ", " + block) : block;
        }

        public static string V5Negative(string userNeg, string uc, string model, string promptWithQuality)
        {
            if (IsTurbo(model))
            {
                uc = TURBO_FIXED_UC;
                userNeg = "";
            }
            string prefix;
            if (!V5_UC.TryGetValue(uc ?? "", out prefix)) prefix = "";
            string[] segs = (userNeg ?? "").Split('|');
            if (!string.IsNullOrEmpty(prefix))
                segs[0] = string.IsNullOrEmpty(segs[0]) ? prefix : (prefix + ", " + segs[0]);
            string joined = string.Join("|", segs);
            bool addNsfw = model != V5_CURATED && uc != "none" && !string.IsNullOrEmpty(prefix)
                           && (promptWithQuality ?? "").ToLowerInvariant().IndexOf("nsfw", StringComparison.Ordinal) < 0;
            return addNsfw ? ("nsfw, " + joined) : joined;
        }

        public static double CfgRescale(Dictionary<string, object> cfg)
        {
            double v = JsonUtil.GetDouble(cfg, "nai_cfg_rescale", 0.0);
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0.0;
            return Math.Round(Math.Max(0.0, Math.Min(1.0, v)), 2);
        }

        public static long? FixedSeed(Dictionary<string, object> cfg)
        {
            string v = JsonUtil.GetStr(cfg, "nai_seed", "").Trim();
            long n;
            if (DIGITS_ONLY_RE.IsMatch(v) && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n <= 4294967295L)
                return n;
            return null;
        }

        private static long NextRandomSeed()
        {
            lock (_rngLock)
            {
                uint hi = (uint)_rng.Next(0, 65536);
                uint lo = (uint)_rng.Next(0, 65536);
                long val = (long)((hi << 16) | lo);
                return val < 1 ? 1 : val;
            }
        }

        public static string AddAffixes(string prompt, Dictionary<string, object> cfg, bool v5, bool skipStyle)
        {
            string pre = JsonUtil.GetStr(cfg, "nai_prefix", "").Trim().Trim(',').Trim();
            string suf = JsonUtil.GetStr(cfg, "nai_suffix", "").Trim().Trim(',').Trim();
            string style = skipStyle ? "" : PromptEdit.StylePrefix(cfg);
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(style)) parts.Add(style);
            if (!string.IsNullOrEmpty(pre)) parts.Add(pre);
            if (!string.IsNullOrEmpty(prompt)) parts.Add(prompt);
            string res = string.Join(", ", parts.ToArray());
            if (!string.IsNullOrEmpty(suf))
                res = v5 ? V5InsertBeforeText(res, suf) : (!string.IsNullOrEmpty(res) ? (res + ", " + suf) : suf);
            return res;
        }

        private static bool ArrayContains(string[] arr, string val)
        {
            for (int i = 0; i < arr.Length; i++)
                if (arr[i] == val) return true;
            return false;
        }

        private static Dictionary<string, object> BuildV5Payload(
            Dictionary<string, object> cfg, ParsedPrompt p, string model,
            int w, int h, int steps, long seed, string userNeg)
        {
            bool turbo = IsTurbo(model);
            string quality = JsonUtil.GetStr(cfg, "nai_quality_preset", "standard");
            if (!V5_QUALITY.ContainsKey(quality)) quality = "standard";
            string uc = JsonUtil.GetStr(cfg, "nai_uc", "heavy");
            uc = turbo ? TURBO_FIXED_UC : (V5_UC.ContainsKey(uc) ? uc : "heavy");
            bool transparent = JsonUtil.GetBool(cfg, "nai_transparent", false);

            int maxChars = Math.Min(p.Chars.Count, V5_CHAR_LIMIT);
            var limitedChars = new List<string>(maxChars);
            for (int i = 0; i < maxChars; i++) limitedChars.Add(p.Chars[i]);

            string positive = V5ApplyQuality(p.Positive, quality, transparent);
            string negative = V5Negative(userNeg, uc, model, positive);
            bool autoText = !cfg.ContainsKey("nai_auto_text") || JsonUtil.GetBool(cfg, "nai_auto_text", true);
            if (autoText)
                positive = V5AppendTextBlock(positive, limitedChars);

            string sampler = JsonUtil.GetStr(cfg, "nai_sampler", "k_euler_ancestral");
            sampler = turbo ? TURBO_FIXED_SAMPLER : (ArrayContains(V5_SAMPLERS, sampler) ? sampler : "k_euler_ancestral");

            double scale = JsonUtil.GetDouble(cfg, "nai_scale", 5.0);
            if (scale <= 0) scale = 5.0;

            var charCaps = new List<Dictionary<string, object>>(maxChars);
            var charNegCaps = new List<Dictionary<string, object>>(maxChars);
            var charPrompts = new List<Dictionary<string, object>>(maxChars);
            for (int i = 0; i < maxChars; i++)
            {
                string cn;
                if (p.CharNeg == null || !p.CharNeg.TryGetValue(i, out cn) || cn == null) cn = "";
                var center = new Dictionary<string, object> { { "x", 0.5 }, { "y", 0.5 } };
                var centers = new List<object> { center };
                charCaps.Add(new Dictionary<string, object> { { "char_caption", limitedChars[i] }, { "centers", centers } });
                charNegCaps.Add(new Dictionary<string, object> { { "char_caption", cn }, { "centers", centers } });
                charPrompts.Add(new Dictionary<string, object>
                {
                    { "prompt", limitedChars[i] },
                    { "uc", cn },
                    { "center", center },
                    { "enabled", true }
                });
            }

            var parameters = new Dictionary<string, object>
            {
                { "params_version", 4 },
                { "width", w },
                { "height", h },
                { "scale", scale },
                { "sampler", sampler },
                { "steps", turbo ? TURBO_FIXED_STEPS : steps },
                { "seed", seed },
                { "n_samples", 1 }
            };
            if (!turbo)
                parameters["cfg_rescale"] = CfgRescale(cfg);

            parameters["noise_schedule"] = "karras";
            parameters["negative_prompt"] = negative;
            parameters["qualityPresetId"] = quality;
            parameters["ucPresetId"] = uc;
            parameters["tag_hint_qt"] = Array.IndexOf(TAG_HINT_IDS, quality);
            parameters["tag_hint_uc_preset"] = Array.IndexOf(TAG_HINT_IDS, uc);
            parameters["straight_alpha"] = true;
            parameters["autoSmea"] = false;
            parameters["dynamic_thresholding"] = false;
            parameters["controlnet_strength"] = 1;
            parameters["legacy"] = false;
            parameters["add_original_image"] = true;
            parameters["legacy_v3_extend"] = false;
            parameters["legacy_uc"] = false;
            parameters["use_coords"] = false;
            parameters["normalize_reference_strength_multiple"] = true;
            parameters["inpaintImg2ImgStrength"] = 1;
            parameters["image_format"] = "png";
            parameters["v4_prompt"] = new Dictionary<string, object>
            {
                { "caption", new Dictionary<string, object> { { "base_caption", positive }, { "char_captions", charCaps } } },
                { "use_coords", false },
                { "use_order", true }
            };
            parameters["v4_negative_prompt"] = new Dictionary<string, object>
            {
                { "caption", new Dictionary<string, object> { { "base_caption", negative }, { "char_captions", charNegCaps } } },
                { "legacy_uc", false }
            };

            if (transparent)
                parameters["tag_hint_transparent_background"] = true;
            if (sampler == "k_euler_ancestral")
            {
                parameters["deliberate_euler_ancestral_bug"] = false;
                parameters["prefer_brownian"] = true;
            }
            if (charPrompts.Count > 0)
                parameters["characterPrompts"] = charPrompts;

            return new Dictionary<string, object>
            {
                { "input", positive },
                { "model", model },
                { "action", "generate" },
                { "parameters", parameters },
                { "recaptcha_token", "" },
                { "use_new_shared_trial", true }
            };
        }

        private static void MergeExtra(Dictionary<string, object> cfg, Dictionary<string, object> parameters)
        {
            if (cfg == null || !cfg.ContainsKey("nai_extra") || cfg["nai_extra"] == null) return;
            object extra = cfg["nai_extra"];
            var extraDict = extra as Dictionary<string, object>;
            if (extraDict == null && extra is string)
            {
                string s = ((string)extra).Trim();
                if (!string.IsNullOrEmpty(s))
                    extraDict = JsonUtil.ParseDict(s);
            }
            if (extraDict != null)
            {
                foreach (var kv in extraDict)
                    parameters[kv.Key] = kv.Value;
            }
        }

        public static Dictionary<string, object> BuildPayload(
            Dictionary<string, object> cfg, string text, bool freeOnly, long? seed, ParsedPrompt edited)
        {
            ParsedPrompt p;
            if (edited != null)
            {
                p = edited.Clone();
            }
            else
            {
                bool cw = !cfg.ContainsKey("nai_conv_weight") || JsonUtil.GetBool(cfg, "nai_conv_weight", true);
                bool sl = !cfg.ContainsKey("nai_strip_lora") || JsonUtil.GetBool(cfg, "nai_strip_lora", true);
                p = ToNai(text, cw, sl);
            }

            string model = JsonUtil.GetStr(cfg, "nai_model", "");
            if (string.IsNullOrEmpty(model)) model = "nai-diffusion-4-5-full";
            bool v5 = model.StartsWith("nai-diffusion-5", StringComparison.Ordinal);

            p.Positive = AddAffixes(p.Positive, cfg, v5, p.SkipStyle);
            if (string.IsNullOrEmpty(p.Positive) && p.Chars.Count == 0)
                throw new NaiException("这条内容整理不出能用的正向提示词");

            var sz = PickSize(cfg);
            int w = sz.Item1, h = sz.Item2;
            int rawSteps = JsonUtil.GetInt(cfg, "nai_steps", 23);
            if (rawSteps <= 0) rawSteps = 23;
            int steps = Math.Min(rawSteps, FREE_MAX_STEPS);

            long finalSeed;
            if (seed.HasValue) finalSeed = seed.Value;
            else
            {
                long? fs = FixedSeed(cfg);
                finalSeed = fs.HasValue ? fs.Value : NextRandomSeed();
            }

            string neg1 = (p.Negative ?? "").Trim();
            string neg2 = JsonUtil.GetStr(cfg, "nai_negative", "").Trim();
            string userNeg;
            if (!string.IsNullOrEmpty(neg1) && !string.IsNullOrEmpty(neg2)) userNeg = neg1 + ", " + neg2;
            else userNeg = !string.IsNullOrEmpty(neg1) ? neg1 : neg2;

            if (v5)
            {
                var body5 = BuildV5Payload(cfg, p, model, w, h, steps, finalSeed, userNeg);
                var pr5 = JsonUtil.GetDict(body5, "parameters");
                MergeExtra(cfg, pr5);
                EnforceFree(pr5);
                return body5;
            }

            bool v3 = (model == "nai-diffusion-3");
            string sampler = JsonUtil.GetStr(cfg, "nai_sampler", "k_euler_ancestral");
            if (!ArrayContains(ALL_SAMPLERS, sampler) || (sampler == "ddim" && !v3))
                sampler = "k_euler_ancestral";
            string noise = JsonUtil.GetStr(cfg, "nai_noise", "karras");
            if (!ArrayContains(NOISE_SCHEDULES, noise)) noise = "karras";
            double scale = JsonUtil.GetDouble(cfg, "nai_scale", 5.0);
            if (scale <= 0) scale = 5.0;

            int maxChars = Math.Min(p.Chars.Count, 6);
            var v4Chars = new List<Dictionary<string, object>>(maxChars);
            var v4NegChars = new List<Dictionary<string, object>>(maxChars);
            for (int i = 0; i < maxChars; i++)
            {
                var centers = new List<object> { new Dictionary<string, object> { { "x", 0.5 }, { "y", 0.5 } } };
                v4Chars.Add(new Dictionary<string, object> { { "char_caption", p.Chars[i] }, { "centers", centers } });
                string cn;
                if (p.CharNeg == null || !p.CharNeg.TryGetValue(i, out cn) || cn == null) cn = "";
                v4NegChars.Add(new Dictionary<string, object> { { "char_caption", cn }, { "centers", centers } });
            }

            var parameters = new Dictionary<string, object>
            {
                { "params_version", v3 ? 1 : 3 },
                { "width", w },
                { "height", h },
                { "scale", scale },
                { "sampler", sampler },
                { "steps", steps },
                { "n_samples", 1 },
                { "seed", finalSeed },
                { "ucPreset", 0 },
                { "qualityToggle", false },
                { "cfg_rescale", CfgRescale(cfg) },
                { "sm", false },
                { "sm_dyn", false },
                { "autoSmea", false },
                { "dynamic_thresholding", JsonUtil.GetBool(cfg, "nai_decrisp", false) },
                { "legacy", false },
                { "legacy_v3_extend", false },
                { "add_original_image", true },
                { "negative_prompt", userNeg }
            };
            if (!v3)
            {
                parameters["v4_prompt"] = new Dictionary<string, object>
                {
                    { "caption", new Dictionary<string, object> { { "base_caption", p.Positive }, { "char_captions", v4Chars } } },
                    { "use_coords", false },
                    { "use_order", true }
                };
                parameters["v4_negative_prompt"] = new Dictionary<string, object>
                {
                    { "caption", new Dictionary<string, object> { { "base_caption", userNeg }, { "char_captions", v4NegChars } } },
                    { "legacy_uc", false }
                };
            }
            else
            {
                parameters["uc"] = userNeg;
            }
            if (noise != "native")
                parameters["noise_schedule"] = noise;
            if (JsonUtil.GetBool(cfg, "nai_variety", false))
                parameters["skip_cfg_above_sigma"] = Math.Round(Math.Sqrt((double)(w * h) / 1011712.0) * 19.0, 4);
            if (sampler == "k_euler_ancestral" && noise != "native")
                parameters["prefer_brownian"] = true;

            MergeExtra(cfg, parameters);
            EnforceFree(parameters);

            return new Dictionary<string, object>
            {
                { "input", p.Positive },
                { "model", model },
                { "action", "generate" },
                { "parameters", parameters }
            };
        }

        public static Dictionary<string, object> Preview(Dictionary<string, object> cfg, string text)
        {
            string model = JsonUtil.GetStr(cfg, "nai_model", "");
            if (string.IsNullOrEmpty(model)) model = "nai-diffusion-4-5-full";
            ParsedPrompt local = null;
            string editMode = JsonUtil.GetStr(cfg, "nai_edit_mode", "off");
            if (editMode != "off" && !string.IsNullOrEmpty(editMode))
                local = PromptEdit.EditForGeneration(cfg, text, null, true);

            long? fs = FixedSeed(cfg);
            var body = BuildPayload(cfg, text, false, fs.HasValue ? fs.Value : 0L, local);
            var pr = JsonUtil.GetDict(body, "parameters");

            var v4 = JsonUtil.GetDict(JsonUtil.GetDict(pr, "v4_prompt"), "caption");
            var v4n = JsonUtil.GetDict(JsonUtil.GetDict(pr, "v4_negative_prompt"), "caption");
            var v4Chars = v4 != null && v4.ContainsKey("char_captions") ? JsonUtil.AsList(v4["char_captions"]) : null;
            var v4nChars = v4n != null && v4n.ContainsKey("char_captions") ? JsonUtil.AsList(v4n["char_captions"]) : null;
            var chars = new List<Dictionary<string, object>>();
            if (v4Chars != null)
            {
                for (int i = 0; i < v4Chars.Count; i++)
                {
                    var cd = v4Chars[i] as Dictionary<string, object>;
                    var nd = (v4nChars != null && i < v4nChars.Count) ? (v4nChars[i] as Dictionary<string, object>) : null;
                    chars.Add(new Dictionary<string, object>
                    {
                        { "prompt", cd != null ? JsonUtil.GetStr(cd, "char_caption", "") : "" },
                        { "negative", nd != null ? JsonUtil.GetStr(nd, "char_caption", "") : "" }
                    });
                }
            }

            int wantW = JsonUtil.GetInt(cfg, "nai_width", 832);
            int wantH = JsonUtil.GetInt(cfg, "nai_height", 1216);
            if (wantW <= 0) wantW = 832;
            if (wantH <= 0) wantH = 1216;
            int gotW = JsonUtil.GetInt(pr, "width", 832);
            int gotH = JsonUtil.GetInt(pr, "height", 1216);

            var notes = new List<string>();
            if (editMode == "character" || editMode == "both")
                notes.Add("这里只预览本地整理结果。正式生图时才调用 AI 换角色，卡片保留原文。");
            if (gotW != wantW || gotH != wantH)
                notes.Add(string.Format("{0}×{1} 不是免费档位，会换成比例最接近的 {2}×{3}", wantW, wantH, gotW, gotH));
            if (IsTurbo(model))
                notes.Add("V5 Full Turbo：步数固定 14、采样器固定 Euler Ancestral、负面预设固定 Heavy，你填的负面提示词不用");
            string inputStr = JsonUtil.GetStr(body, "input", "");
            if (inputStr.IndexOf(AUTO_TEXT_PREFIX, StringComparison.Ordinal) >= 0)
                notes.Add("提示词里引号中的文字，已经在最后补成 teXt: 文字块（模型才会把它画成字）");

            string modelDisplay;
            if (!ModelNames.TryGetValue(model, out modelDisplay)) modelDisplay = model;

            string negOut = JsonUtil.GetStr(pr, "negative_prompt", "");
            if (string.IsNullOrEmpty(negOut)) negOut = JsonUtil.GetStr(pr, "uc", "");

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "model", model },
                { "model_name", modelDisplay },
                { "width", gotW },
                { "height", gotH },
                { "steps", JsonUtil.GetInt(pr, "steps", 23) },
                { "sampler", JsonUtil.GetStr(pr, "sampler", "") },
                { "scale", JsonUtil.GetDouble(pr, "scale", 5.0) },
                { "seed", fs.HasValue ? (object)fs.Value : null },
                { "positive", inputStr },
                { "negative", negOut },
                { "chars", chars },
                { "notes", notes }
            };
        }

        // ============================================================ PNG Metadata Injection

        private static bool IsPngBytes(byte[] b)
        {
            return b != null && b.Length >= 8
                && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
                && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;
        }

        private static byte[] BuildPngItxtChunk(string key, string value)
        {
            byte[] keyBytes = Encoding.ASCII.GetBytes(key);
            byte[] valBytes = new UTF8Encoding(false).GetBytes(value ?? "");
            byte[] blob = new byte[4 + keyBytes.Length + 5 + valBytes.Length];
            blob[0] = (byte)'i'; blob[1] = (byte)'T'; blob[2] = (byte)'X'; blob[3] = (byte)'t';
            Buffer.BlockCopy(keyBytes, 0, blob, 4, keyBytes.Length);
            // 5 zero bytes: key NUL, compression flag 0, compression method 0, lang NUL, translated NUL
            Buffer.BlockCopy(valBytes, 0, blob, 4 + keyBytes.Length + 5, valBytes.Length);

            uint dataLen = (uint)(blob.Length - 4);
            uint crc = ComputeCrc32(blob);
            byte[] chunk = new byte[4 + blob.Length + 4];
            chunk[0] = (byte)(dataLen >> 24);
            chunk[1] = (byte)(dataLen >> 16);
            chunk[2] = (byte)(dataLen >> 8);
            chunk[3] = (byte)(dataLen);
            Buffer.BlockCopy(blob, 0, chunk, 4, blob.Length);
            int p = 4 + blob.Length;
            chunk[p] = (byte)(crc >> 24);
            chunk[p + 1] = (byte)(crc >> 16);
            chunk[p + 2] = (byte)(crc >> 8);
            chunk[p + 3] = (byte)(crc);
            return chunk;
        }

        public static byte[] WithPrompt(byte[] png, Dictionary<string, object> body)
        {
            var data = ImgMeta.ReadMeta(png);
            var parameters = JsonUtil.GetDict(body, "parameters") ?? new Dictionary<string, object>();
            var caption = JsonUtil.GetDict(JsonUtil.GetDict(parameters, "v4_prompt"), "caption");
            var charCapList = caption != null && caption.ContainsKey("char_captions") ? JsonUtil.AsList(caption["char_captions"]) : null;
            var wantChars = new List<string>();
            if (charCapList != null)
            {
                for (int i = 0; i < charCapList.Count; i++)
                {
                    var cd = charCapList[i] as Dictionary<string, object>;
                    wantChars.Add(cd != null ? JsonUtil.GetStr(cd, "char_caption", "") : "");
                }
            }

            string inputStr = JsonUtil.GetStr(body, "input", "");
            if (data != null && JsonUtil.GetStr(data, "positive", "") == inputStr)
            {
                var gotChars = data.ContainsKey("characters") ? JsonUtil.AsList(data["characters"]) : null;
                int gotCount = gotChars != null ? gotChars.Count : 0;
                if (gotCount == wantChars.Count)
                {
                    bool allSame = true;
                    for (int i = 0; i < wantChars.Count; i++)
                    {
                        var gd = gotChars[i] as Dictionary<string, object>;
                        if ((gd != null ? JsonUtil.GetStr(gd, "prompt", "") : "") != wantChars[i])
                        {
                            allSame = false;
                            break;
                        }
                    }
                    if (allSame) return png;
                }
            }

            if (!IsPngBytes(png))
            {
                using (var inMs = new MemoryStream(png))
                using (var img = Image.FromStream(inMs))
                using (var outMs = new MemoryStream())
                {
                    img.Save(outMs, ImageFormat.Png);
                    png = outMs.ToArray();
                }
            }

            if (png.Length < 12 || png[png.Length - 8] != (byte)'I' || png[png.Length - 7] != (byte)'E'
                || png[png.Length - 6] != (byte)'N' || png[png.Length - 5] != (byte)'D')
            {
                throw new NaiException("生成图片缺少 PNG 结束标记");
            }

            string[] copyKeys = new string[]
            {
                "v4_prompt", "v4_negative_prompt", "width", "height", "seed", "scale", "steps", "sampler", "noise_schedule"
            };
            var comment = new Dictionary<string, object>();
            for (int i = 0; i < copyKeys.Length; i++)
            {
                object val;
                if (parameters.TryGetValue(copyKeys[i], out val))
                    comment[copyKeys[i]] = val;
            }
            string ucVal = JsonUtil.GetStr(parameters, "negative_prompt", "");
            if (string.IsNullOrEmpty(ucVal)) ucVal = JsonUtil.GetStr(parameters, "uc", "");
            comment["prompt"] = inputStr;
            comment["uc"] = ucVal;
            comment["model_name"] = JsonUtil.GetStr(body, "model", "");

            byte[] descChunk = BuildPngItxtChunk("Description", inputStr);
            byte[] commentChunk = BuildPngItxtChunk("Comment", JsonUtil.Serialize(comment));

            byte[] result = new byte[png.Length + descChunk.Length + commentChunk.Length];
            int headLen = png.Length - 12;
            Buffer.BlockCopy(png, 0, result, 0, headLen);
            Buffer.BlockCopy(descChunk, 0, result, headLen, descChunk.Length);
            Buffer.BlockCopy(commentChunk, 0, result, headLen + descChunk.Length, commentChunk.Length);
            Buffer.BlockCopy(png, headLen, result, headLen + descChunk.Length + commentChunk.Length, 12);
            return result;
        }

        // ============================================================ HTTP Client

        private static string HttpStatusText(int code)
        {
            switch (code)
            {
                case 400: return "参数不对（模型、尺寸或采样器不认）";
                case 401: return "密钥无效、过期、冻结或吊销";
                case 402: return "额度或 Anlas 不够了";
                case 403: return "没有权限（订阅或套餐不含 API）";
                case 404: return "这个服务不支持这个接口";
                case 409: return "这张图已经生成过了";
                case 413: return "请求太大";
                case 422: return "参数和上一次请求对不上";
                case 429: return "请求太频繁（同时只能生成一张）";
                case 500: return "服务器出错";
                case 503: return "暂时没有空闲的生图名额";
                default: return "请求失败";
            }
        }

        private static HttpResp HttpRequest(string url, string token, Dictionary<string, object> body, int timeoutSec, Dictionary<string, string> extraHeaders)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = body != null ? "POST" : "GET";
            req.Timeout = timeoutSec * 1000;
            req.ReadWriteTimeout = timeoutSec * 1000;
            req.UserAgent = "PromptCatcher/1.0";
            req.Headers["Authorization"] = "Bearer " + token;

            if (extraHeaders != null)
            {
                foreach (var kv in extraHeaders)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    // 名字里带 paid 的请求头（如 X-Takoma-N5-Paid）一律不发
                    if (kv.Key.IndexOf("paid", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    req.Headers[kv.Key] = kv.Value ?? "";
                }
            }

            try
            {
                if (body != null)
                {
                    byte[] payload = new UTF8Encoding(false).GetBytes(JsonUtil.Serialize(body));
                    req.ContentType = "application/json";
                    req.ContentLength = payload.Length;
                    using (Stream rs = req.GetRequestStream())
                        rs.Write(payload, 0, payload.Length);
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var ms = new MemoryStream())
                {
                    Stream s = resp.GetResponseStream();
                    if (s != null) s.CopyTo(ms);
                    return new HttpResp
                    {
                        Body = ms.ToArray(),
                        Headers = resp.Headers,
                        ContentType = resp.ContentType ?? ""
                    };
                }
            }
            catch (WebException ex)
            {
                var errResp = ex.Response as HttpWebResponse;
                if (errResp != null)
                {
                    using (errResp)
                    {
                        int statusCode = (int)errResp.StatusCode;
                        string raw = "";
                        try
                        {
                            Stream es = errResp.GetResponseStream();
                            if (es != null)
                            {
                                using (var sr = new StreamReader(es, Encoding.UTF8))
                                    raw = sr.ReadToEnd();
                            }
                        }
                        catch { }

                        var j = JsonUtil.ParseDict(raw);
                        string errCode = j != null ? JsonUtil.GetStr(j, "error_code", "") : "";
                        string serverMsg = "";
                        if (j != null && j.ContainsKey("message") && j["message"] is string)
                        {
                            string sm = (string)j["message"];
                            if (sm != errCode) serverMsg = sm;
                        }

                        string text;
                        if (string.IsNullOrEmpty(errCode) || !TAKOMA_CODE_TEXT.TryGetValue(errCode, out text))
                            text = HttpStatusText(statusCode);

                        int wait = 0;
                        string ra = errResp.Headers != null ? errResp.Headers["Retry-After"] : null;
                        double raVal;
                        if (!string.IsNullOrEmpty(ra) && double.TryParse(ra, NumberStyles.Float, CultureInfo.InvariantCulture, out raVal))
                            wait = (int)raVal;

                        string rid = j != null ? JsonUtil.GetStr(j, "request_id", "") : "";
                        string tag = "";
                        if (!string.IsNullOrEmpty(errCode) || !string.IsNullOrEmpty(rid))
                            tag = ("（" + errCode + " " + rid + "）").Replace(" ）", "）").Replace("（ ", "（");

                        if (!string.IsNullOrEmpty(errCode) && UPSTREAM_CODES.Contains(errCode))
                        {
                            throw new NaiException(
                                string.Format("HTTP {0} {1}{2}", statusCode, text, tag),
                                statusCode, false, wait, false, false, 0, true);
                        }

                        string smPart = "";
                        if (!string.IsNullOrEmpty(serverMsg) && text.IndexOf(serverMsg, StringComparison.Ordinal) < 0)
                            smPart = "：" + (serverMsg.Length > 160 ? serverMsg.Substring(0, 160) : serverMsg);
                        string msg = string.Format("HTTP {0} {1}{2}{3}", statusCode, text, smPart, tag);

                        bool fatal = (statusCode == 401 || statusCode == 402 || statusCode == 403 || errCode == "E_RATE_LIMIT_DAILY_QUOTA");
                        bool retry = !fatal && (statusCode == 429 || statusCode == 500 || statusCode == 502 || statusCode == 503 || statusCode == 504);
                        throw new NaiException(msg, statusCode, retry, wait, fatal, false, 0, false);
                    }
                }

                if (ex.Status == WebExceptionStatus.Timeout)
                    throw new NaiException(string.Format("等了 {0} 秒服务器还没有回应", timeoutSec), 504, true, 0, false, false, 0, false);
                if (ex.Status == WebExceptionStatus.ConnectFailure || ex.Status == WebExceptionStatus.NameResolutionFailure
                    || ex.Status == WebExceptionStatus.ProxyNameResolutionFailure || ex.Status == WebExceptionStatus.TrustFailure
                    || ex.Status == WebExceptionStatus.SecureChannelFailure)
                {
                    throw new NaiException("连不上服务器：" + ex.Message + "（需要代理的话，请设置系统代理）", 0, true, 0, false, false, 0, false);
                }
                throw new NaiException("和服务器的连接中途断开了", 502, true, 0, false, false, 0, false);
            }
            catch (IOException)
            {
                throw new NaiException("和服务器的连接中途断开了", 502, true, 0, false, false, 0, false);
            }
        }

        // ============================================================ Provider / Account / Check

        public string Provider()
        {
            string p = _settings.GetStr("nai_provider", "nai");
            return PROVIDER_BASES.ContainsKey(p) ? p : "nai";
        }

        public string BaseUrl(string provider)
        {
            string custom = _settings.GetStr("nai_base", "").Trim();
            if (!string.IsNullOrEmpty(custom)) return custom.TrimEnd('/');
            string defBase;
            if (!PROVIDER_BASES.TryGetValue(provider ?? "nai", out defBase)) defBase = NAI_BASE;
            return defBase;
        }

        public string BaseUrl()
        {
            return BaseUrl(Provider());
        }

        public string Token()
        {
            return Token(null, null);
        }

        public string Token(string provider, string rawOverride)
        {
            string p = string.IsNullOrEmpty(provider) ? Provider() : provider;
            if (p == "takoma")
            {
                string src = rawOverride != null ? rawOverride : _settings.GetStr("takoma_code", "");
                return NormalizeTakomaCode(src);
            }
            string tk = rawOverride != null ? rawOverride : _settings.GetStr("nai_token", "");
            return (tk ?? "").Trim();
        }

        private long GetSettingLong(string key, long defVal)
        {
            object v = _settings.Get(key);
            if (v == null) return defVal;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is double) return (long)(double)v;
            if (v is decimal) return (long)(decimal)v;
            long r;
            if (long.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out r)) return r;
            double dr;
            if (double.TryParse(v.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out dr)) return (long)dr;
            return defVal;
        }

        private void CheckSettingsDrift()
        {
            string curProv = Provider();
            string curTok = Token();
            string curMode = _settings.GetStr("nai_mode", "off");
            lock (_stateLock)
            {
                if (curProv != _trackedProvider || curTok != _trackedToken)
                {
                    _trackedProvider = curProv;
                    _trackedToken = curTok;
                    _trackedMode = curMode;
                    _laterFails = 0;
                    _safeKey = null;
                    _anlasStop = "";
                    _autoPaused = "";
                    _quotaWaitUntil = 0;
                    _quotaMsg = "";
                    _account = null;
                    return;
                }
                if (curMode != _trackedMode)
                {
                    if (curMode == "auto" && GetSettingLong("nai_auto_since", 0) <= 0)
                    {
                        _settings.Set("nai_auto_since", JsonUtil.UnixNow());
                        _settings.Save();
                    }
                    _trackedMode = curMode;
                    _autoPaused = "";
                }
            }
        }

        private Dictionary<string, object> FetchSubscriptionJson(string prov, string baseUrl, string tk)
        {
            try
            {
                HttpResp r = HttpRequest(baseUrl + "/user/subscription", tk, null, 20, null);
                string txt = Encoding.UTF8.GetString(r.Body);
                return JsonUtil.ParseDict(txt);
            }
            catch (NaiException ex)
            {
                // 若 NovelAI 官方 /user/subscription 返回 404，兼容尝试 /user/data 并取 subscription 节点
                if (prov == "nai" && ex.Code == 404 && string.Equals(baseUrl, NAI_BASE, StringComparison.OrdinalIgnoreCase))
                {
                    HttpResp r2 = HttpRequest(NAI_API_DATA_URL, tk, null, 20, null);
                    var d2 = JsonUtil.ParseDict(Encoding.UTF8.GetString(r2.Body));
                    var sub = JsonUtil.GetDict(d2, "subscription");
                    return sub ?? d2;
                }
                throw;
            }
        }

        private static double? TryNum(object v)
        {
            if (v == null || v is bool) return null;
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            if (v is double) return (double)v;
            if (v is float) return (float)v;
            if (v is decimal) return (double)(decimal)v;
            return null;
        }

        private static string FormatNum(double v)
        {
            if (Math.Abs(v - Math.Truncate(v)) < 1e-9 && Math.Abs(v) < 1e15)
                return ((long)Math.Truncate(v)).ToString(CultureInfo.InvariantCulture);
            return v.ToString("G", CultureInfo.InvariantCulture);
        }

        private static string ChargesReason(Dictionary<string, object> acc)
        {
            if (acc == null) return "查不到账号情况";
            string prov = JsonUtil.GetStr(acc, "provider", "nai");
            if (prov == "nai")
            {
                object tierObj = acc.ContainsKey("tier") ? acc["tier"] : null;
                double? tier = TryNum(tierObj);
                if (!tier.HasValue || (int)tier.Value != 3)
                    return "这个 NovelAI 账号不是 Opus（或者查不到订阅档位），出图会扣 Anlas，所以没有发出请求";
            }
            if (prov == "takoma")
            {
                object contObj = acc.ContainsKey("continuation") ? acc["continuation"] : null;
                if (!(contObj is bool) || (bool)contObj)
                {
                    return "这个 Takoma 登录码开着「额度用完后自动扣 Anlas」（或者查不到这个开关），为了不扣 Anlas，不出图。" +
                           "请找 Takoma 客服关掉，关掉后在「设置 → NAI 生成」点「恢复出图」";
                }
            }
            return "";
        }

        public Dictionary<string, object> FetchAccount()
        {
            string prov = Provider();
            string tk = Token(prov, null);
            if (string.IsNullOrEmpty(tk)) return null;
            Dictionary<string, object> info;
            try
            {
                info = FetchSubscriptionJson(prov, BaseUrl(prov), tk);
            }
            catch
            {
                return null;
            }
            if (info == null) return null;

            var tsl = JsonUtil.GetDict(info, "trainingStepsLeft");
            double anlasSum = 0;
            bool hasAnlas = false;
            if (tsl != null)
            {
                foreach (var kv in tsl)
                {
                    double? n = TryNum(kv.Value);
                    if (n.HasValue)
                    {
                        anlasSum += n.Value;
                        hasAnlas = true;
                    }
                }
            }

            object tierVal = info.ContainsKey("tier") ? info["tier"] : null;
            var acc = new Dictionary<string, object>
            {
                { "provider", prov },
                { "tier", tierVal },
                { "anlas", hasAnlas ? (object)anlasSum : null },
                { "at", JsonUtil.UnixNow() }
            };

            var tkObj = JsonUtil.GetDict(info, "takoma");
            if (tkObj != null)
            {
                var n5 = JsonUtil.GetDict(tkObj, "n5_balance");
                double? daily = null;
                var buckets = n5 != null && n5.ContainsKey("buckets") ? JsonUtil.AsList(n5["buckets"]) : null;
                if (buckets != null)
                {
                    for (int i = 0; i < buckets.Count; i++)
                    {
                        var b = buckets[i] as Dictionary<string, object>;
                        double? dr = b != null && b.ContainsKey("daily_recovery_credits") ? TryNum(b["daily_recovery_credits"]) : null;
                        if (dr.HasValue) daily = (daily ?? 0.0) + dr.Value;
                    }
                }
                object contObj = tkObj.ContainsKey("api_anlas_continuation") ? tkObj["api_anlas_continuation"] : null;
                var usage = JsonUtil.GetDict(info, "usage");
                double? avail = n5 != null && n5.ContainsKey("available_credits") ? TryNum(n5["available_credits"]) : null;
                double? reserved = n5 != null && n5.ContainsKey("reserved_credits") ? TryNum(n5["reserved_credits"]) : null;

                acc["continuation"] = contObj is bool ? contObj : null;
                acc["n5"] = avail.HasValue ? (object)avail.Value : null;
                acc["n5_reserved"] = reserved.HasValue ? (object)reserved.Value : null;
                acc["n5_daily"] = daily.HasValue ? (object)daily.Value : null;
                acc["negative"] = usage != null && JsonUtil.GetBool(usage, "isNegative", false);
                acc["tier_name"] = tkObj.ContainsKey("tier_name") && tkObj["tier_name"] is string ? tkObj["tier_name"] : "";
            }

            lock (_stateLock)
            {
                _account = acc;
                if (!string.IsNullOrEmpty(ChargesReason(acc)))
                    _safeKey = null;
            }
            return acc;
        }

        /// <summary>
        /// 对应 POST /api/nai/check：仅检查订阅档位与余额，不出图、不消耗额度。
        /// </summary>
        public Dictionary<string, object> CheckAccount(Dictionary<string, object> body)
        {
            CheckSettingsDrift();
            string prov = JsonUtil.GetStr(body, "provider", "").Trim();
            if (!PROVIDER_BASES.ContainsKey(prov)) prov = Provider();
            string rawKey = JsonUtil.GetStr(body, "key", "").Trim();
            string tk = Token(prov, string.IsNullOrEmpty(rawKey) ? null : rawKey);

            if (string.IsNullOrEmpty(tk))
            {
                bool hasRawOrSaved = !string.IsNullOrEmpty(rawKey) || !string.IsNullOrEmpty(_settings.GetStr("takoma_code", ""));
                string msg;
                if (prov == "takoma" && hasRawOrSaved)
                    msg = "Takoma 登录码格式不对（应该是 XXXX-XXXX-XXXX-XXXX）";
                else if (prov == "takoma")
                    msg = "还没填 Takoma 登录码";
                else
                    msg = "还没填 NovelAI 的 API Token";
                return new Dictionary<string, object> { { "ok", false }, { "message", msg } };
            }

            string baseUrl = BaseUrl(prov);
            if (string.IsNullOrEmpty(rawKey) && prov == Provider())
                FetchAccount();

            Dictionary<string, object> info;
            try
            {
                info = FetchSubscriptionJson(prov, baseUrl, tk);
            }
            catch (NaiException ex)
            {
                if (ex.Code == 404 || ex.Code == 405)
                    return new Dictionary<string, object> { { "ok", true }, { "message", "没法预先检查密钥（接口不同），可以直接点「生成」试试" } };
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }

            if (info == null)
                return new Dictionary<string, object> { { "ok", true }, { "message", "密钥可以用（订阅信息格式没看懂，不影响生成）" } };

            var tsl = JsonUtil.GetDict(info, "trainingStepsLeft");
            if (prov == "takoma")
            {
                var tko = JsonUtil.GetDict(info, "takoma");
                var parts = new List<string>();
                parts.Add("登录码可以用");
                string tn = tko != null ? JsonUtil.GetStr(tko, "tier_name", "").Trim() : "";
                parts.Add(("Takoma " + tn).Trim());

                long exp = JsonUtil.GetLong(info, "expiresAt", 0);
                if (exp >= 4102444800L)
                    parts.Add("长期有效");
                else if (exp > 0)
                    parts.Add("到期 " + JsonUtil.UnixToLocal(exp).ToString("yyyy-MM-dd"));

                var n5Dict = tko != null ? JsonUtil.GetDict(tko, "n5_balance") : null;
                double? n5 = n5Dict != null && n5Dict.ContainsKey("available_credits") ? TryNum(n5Dict["available_credits"]) : null;
                var usage = JsonUtil.GetDict(info, "usage");
                double? pct = usage != null && usage.ContainsKey("percent") ? TryNum(usage["percent"]) : null;
                if (n5.HasValue)
                    parts.Add(string.Format("V5 约 {0} 张标准图", (int)Math.Floor(n5.Value / STD_CREDITS)));
                else if (pct.HasValue)
                    parts.Add(string.Format("V5 约 {0} 张", (int)Math.Round(17.3 * pct.Value)));

                object contObj = tko != null && tko.ContainsKey("api_anlas_continuation") ? tko["api_anlas_continuation"] : null;
                if (contObj is bool && !(bool)contObj)
                    parts.Add("额度用完自动扣 Anlas：关（安全）");
                else if (contObj is bool && (bool)contObj)
                    parts.Add("⚠ 额度用完自动扣 Anlas：开着！不会用它出图，请找 Takoma 客服关掉");
                else
                    parts.Add("⚠ 查不到「额度用完自动扣 Anlas」开关，为了安全不会出图");

                double? fixedTsl = tsl != null && tsl.ContainsKey("fixedTrainingStepsLeft") ? TryNum(tsl["fixedTrainingStepsLeft"]) : null;
                if (fixedTsl.HasValue)
                    parts.Add(FormatNum(fixedTsl.Value) + " Anlas");

                var cleanParts = new List<string>();
                for (int i = 0; i < parts.Count; i++)
                    if (!string.IsNullOrEmpty(parts[i].Trim())) cleanParts.Add(parts[i].Trim());
                return new Dictionary<string, object> { { "ok", true }, { "message", string.Join(" · ", cleanParts.ToArray()) } };
            }

            object tierRaw = info.ContainsKey("tier") ? info["tier"] : null;
            double? tierNum = TryNum(tierRaw);
            var sb = new StringBuilder("Token 可以用。");
            if (tierNum.HasValue)
            {
                int ti = (int)tierNum.Value;
                string tName = ti == 0 ? "免费账号" : ti == 1 ? "Tablet" : ti == 2 ? "Scroll" : ti == 3 ? "Opus" : ti.ToString(CultureInfo.InvariantCulture);
                sb.Append("订阅：").Append(tName).Append("。");
                if (ti != 3)
                    sb.Append("不是 Opus，出图会扣 Anlas，所以不会用这个账号出图。");
            }
            if (tsl != null && tsl.Count > 0)
            {
                double total = 0;
                foreach (var kv in tsl)
                {
                    double? n = TryNum(kv.Value);
                    if (n.HasValue) total += n.Value;
                }
                sb.Append("剩余 Anlas：").Append(FormatNum(total)).Append("。");
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "message", sb.ToString() },
                { "tier", tierRaw }
            };
        }

        /// <summary>
        /// 对应 POST /api/nai/preview-prompt：不生图、不联网，预览当前表单整理后的提示词。
        /// </summary>
        public Dictionary<string, object> PreviewPrompt(Dictionary<string, object> body)
        {
            var cfg = SnapshotNaiSettings();
            var form = JsonUtil.GetDict(body, "form");
            if (form != null)
            {
                foreach (var kv in form)
                {
                    if (kv.Key != null && kv.Key.StartsWith("nai_", StringComparison.Ordinal)
                        && kv.Key != "nai_token" && kv.Key != "nai_mode")
                    {
                        cfg[kv.Key] = kv.Value;
                    }
                }
            }
            try
            {
                return Preview(cfg, JsonUtil.GetStr(body, "text", ""));
            }
            catch (NaiException ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
            catch (Exception ex)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } };
            }
        }

        /// <summary>
        /// 对应 POST /api/nai/resume：清除暂停与余额保护拦截状态并立即唤醒队列。
        /// </summary>
        public Dictionary<string, object> ResumeAuto()
        {
            lock (_stateLock)
            {
                _laterFails = 0;
                _safeKey = null;
                _anlasStop = "";
                _autoPaused = "";
                _quotaWaitUntil = 0;
                _quotaMsg = "";
            }
            Kick();
            return new Dictionary<string, object> { { "ok", true } };
        }

        public bool DailyReached()
        {
            int lim = _settings.GetInt("nai_auto_per_day", 100);
            return lim > 0 && _store.NaiAutoTodayCount() >= lim;
        }

        public Dictionary<string, object> GetStatus()
        {
            CheckSettingsDrift();
            lock (_stateLock)
            {
                return new Dictionary<string, object>
                {
                    { "busy", _busy },
                    { "done", _done },
                    { "failed", _failed },
                    { "last_error", _lastError },
                    { "last_at", _lastAt },
                    { "auto_paused", _autoPaused },
                    { "anlas_stop", _anlasStop },
                    { "quota_wait_until", _quotaWaitUntil },
                    { "quota_msg", _quotaMsg },
                    { "account", _account != null ? new Dictionary<string, object>(_account) : null },
                    { "mode", _settings.GetStr("nai_mode", "off") },
                    { "ready", !string.IsNullOrEmpty(Token()) },
                    { "provider", Provider() },
                    { "auto_today", _store.NaiAutoTodayCount() },
                    { "daily_limit", _settings.GetInt("nai_auto_per_day", 100) },
                    { "daily_reached", DailyReached() }
                };
            }
        }

        // ============================================================ Settings Snapshot & AI Callbacks

        private Dictionary<string, object> SnapshotNaiSettings()
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            for (int i = 0; i < NAI_CFG_KEYS.Length; i++)
            {
                string k = NAI_CFG_KEYS[i];
                object v = _settings.Get(k);
                if (v != null)
                {
                    var list = JsonUtil.AsList(v);
                    if (list != null)
                    {
                        var copy = new List<object>(list.Count);
                        for (int j = 0; j < list.Count; j++) copy.Add(list[j]);
                        d[k] = copy;
                    }
                    else
                    {
                        d[k] = v;
                    }
                }
            }
            return d;
        }

        private static bool ValuesEqual(object a, object b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            var la = JsonUtil.AsList(a);
            var lb = JsonUtil.AsList(b);
            if (la != null && lb != null)
            {
                if (la.Count != lb.Count) return false;
                for (int i = 0; i < la.Count; i++)
                    if (!ValuesEqual(la[i], lb[i])) return false;
                return true;
            }
            return string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal);
        }

        private bool HasNaiSettingsChanged(Dictionary<string, object> snapshot)
        {
            var now = SnapshotNaiSettings();
            for (int i = 0; i < NAI_CFG_KEYS.Length; i++)
            {
                string k = NAI_CFG_KEYS[i];
                if (!k.StartsWith("nai_", StringComparison.Ordinal) && k != "takoma_code") continue;
                object oldVal = snapshot.ContainsKey(k) ? snapshot[k] : null;
                object newVal = now.ContainsKey(k) ? now[k] : null;
                if (!ValuesEqual(oldVal, newVal)) return true;
            }
            return false;
        }

        private bool CheckAiAvailable()
        {
            if (IsAiAvailable != null)
            {
                try { return IsAiAvailable(); } catch { return false; }
            }
            return AskLlm != null && _settings.GetStr("ai_backend", "none") != "none";
        }

        private bool CheckAiDailyReached()
        {
            if (IsAiDailyReached != null)
            {
                try { return IsAiDailyReached(); } catch { return false; }
            }
            int lim = _settings.GetInt("ai_daily_limit", 200);
            return lim > 0 && _store.AiTodayCount() >= lim;
        }

        private bool CheckAiAuthError()
        {
            if (IsAiAuthError != null)
            {
                try { return IsAiAuthError(); } catch { return false; }
            }
            return false;
        }

        // ============================================================ Queueing / DB Operations

        public void RecoverPreviews()
        {
            lock (_store.SyncRoot)
            {
                _store.Db.ExecuteNonQuery(
                    "UPDATE messages SET nai_state=CASE WHEN nai_manual_at IS NOT NULL THEN 'queued' ELSE NULL END WHERE nai_state='running'");
            }
        }

        public Dictionary<string, object> QueueManual(long rowId)
        {
            return QueueManual(rowId, false);
        }

        public Dictionary<string, object> QueueManual(Dictionary<string, object> body)
        {
            long rid = JsonUtil.GetLong(body, "id", 0);
            bool raw = JsonUtil.GetBool(body, "raw", false);
            return QueueManual(rid, raw);
        }

        /// <summary>
        /// 对应 POST /api/preview：手动排队生图，支持 rawMode=true 单次「原词生图」。
        /// </summary>
        public Dictionary<string, object> QueueManual(long rowId, bool rawMode)
        {
            CheckSettingsDrift();
            if (_settings.GetStr("nai_mode", "off") == "off")
                return new Dictionary<string, object> { { "ok", false }, { "message", "先在设置 → NAI 生成里打开" } };

            string prov = Provider();
            if (string.IsNullOrEmpty(Token(prov, null)))
            {
                string need = prov == "takoma" ? "Takoma 登录码" : "NovelAI 的 API Token";
                return new Dictionary<string, object> { { "ok", false }, { "message", "先在设置里填 " + need } };
            }

            string stopMsg;
            lock (_stateLock) { stopMsg = _anlasStop; }
            if (!string.IsNullOrEmpty(stopMsg))
                return new Dictionary<string, object> { { "ok", false }, { "message", stopMsg } };

            string editMode = _settings.GetStr("nai_edit_mode", "off");
            if (!rawMode && editMode != "off" && !string.IsNullOrEmpty(editMode))
            {
                string issue = PromptEdit.ConfigurationIssue(_settings);
                if (!string.IsNullOrEmpty(issue))
                    return new Dictionary<string, object> { { "ok", false }, { "message", issue } };
                if (PromptEdit.NeedsAi(_settings) && !CheckAiAvailable())
                    return new Dictionary<string, object> { { "ok", false }, { "message", "请先在「AI 判断」里接入可用的模型" } };
            }

            Dictionary<string, object> result;
            lock (_store.SyncRoot)
            {
                object thObj = _store.Db.QueryScalar(
                    "SELECT text_hash FROM messages WHERE id=? AND is_prompt=1 AND kind<>'deleted'", rowId);
                if (thObj == null)
                    return new Dictionary<string, object> { { "ok", false }, { "message", "这条提示词已不存在或已被排除" } };
                string key = thObj.ToString();

                lock (_stateLock)
                {
                    if (rawMode) _rawPreviewKeys.Add(key);
                    else _rawPreviewKeys.Remove(key);
                }

                string busyState = _store.Db.QueryString(
                    "SELECT nai_state FROM messages WHERE text_hash=? AND nai_state IN ('running','queued') LIMIT 1", key);
                if (!string.IsNullOrEmpty(busyState))
                {
                    result = new Dictionary<string, object> { { "ok", true }, { "state", busyState }, { "already", true } };
                }
                else
                {
                    object maxObj = _store.Db.QueryScalar("SELECT MAX(nai_manual_at) FROM messages WHERE nai_manual_at IS NOT NULL");
                    double maxAt = 0;
                    if (maxObj is double) maxAt = (double)maxObj;
                    else if (maxObj is long) maxAt = (long)maxObj;
                    double stamp = Math.Max(JsonUtil.UnixNowDouble(), maxAt + 0.000001);

                    _store.Db.ExecuteNonQuery(
                        "UPDATE messages SET nai_state='queued', nai_manual_at=? WHERE text_hash=? AND kind<>'deleted'",
                        stamp, key);
                    _store.VersionPrompts++;
                    _store.VersionMessages++;
                    result = new Dictionary<string, object> { { "ok", true }, { "state", "queued" }, { "at", stamp } };
                }
            }

            Kick();
            return result;
        }

        /// <summary>
        /// 统计同一 QQ 用户在这条提示词之前 windowSec 秒内已经发过几条不同的提示词（跨群按 UIN 聚合）。
        /// </summary>
        public long SenderBurstCount(long rowId, int windowSec)
        {
            if (windowSec <= 0) return 0;
            lock (_store.SyncRoot)
            {
                var row = _store.Db.QuerySingleRow(
                    "SELECT id, chat, sender, is_self, acct, ts, captured_at, text_hash FROM messages WHERE id=?", rowId);
                if (row == null) return 0;

                long t = row["ts"] != null ? JsonUtil.GetLong(row, "ts", 0) : JsonUtil.GetLong(row, "captured_at", 0);
                if (t <= 0) return 0;
                long lo = t - windowSec;

                bool isSelf = JsonUtil.GetInt(row, "is_self", 0) != 0;
                string chat = JsonUtil.GetStr(row, "chat", "");
                string sender = JsonUtil.GetStr(row, "sender", "");
                string textHash = JsonUtil.GetStr(row, "text_hash", "");

                string uin = "";
                if (isSelf)
                {
                    uin = JsonUtil.GetStr(row, "acct", "").Trim();
                }
                else if (!string.IsNullOrEmpty(sender))
                {
                    string qUin = _store.Db.QueryString(
                        "SELECT uin FROM people WHERE chat=? AND name=? AND uin IS NOT NULL AND uin<>''", chat, sender);
                    if (!string.IsNullOrEmpty(qUin)) uin = qUin;
                }

                string ucond;
                var args = new List<object> { textHash, lo, t, t, rowId };
                if (!string.IsNullOrEmpty(uin))
                {
                    ucond = "((is_self=0 AND (chat, sender) IN (SELECT chat, name FROM people WHERE uin=?)) OR (is_self=1 AND acct=?))";
                    args.Add(uin);
                    args.Add(uin);
                }
                else if (isSelf)
                {
                    ucond = "(is_self=1 AND chat=?)";
                    args.Add(chat);
                }
                else if (!string.IsNullOrEmpty(sender))
                {
                    ucond = "(is_self=0 AND chat=? AND sender=?)";
                    args.Add(chat);
                    args.Add(sender);
                }
                else
                {
                    return 0;
                }

                string sql =
                    "SELECT COUNT(DISTINCT text_hash) FROM messages " +
                    "WHERE is_prompt=1 AND kind='text' AND text_hash<>? " +
                    "AND COALESCE(ts, captured_at)>=? " +
                    "AND (COALESCE(ts, captured_at)<? OR (COALESCE(ts, captured_at)=? AND id<?)) " +
                    "AND " + ucond;
                return _store.Db.QueryLong(sql, args.ToArray());
            }
        }

        private void RecordNaiCall(CallMeta meta, long rowId, bool auto, double secs, string error)
        {
            try
            {
                string model = !string.IsNullOrEmpty(meta.Model) ? meta.Model : meta.AskedModel;
                lock (_store.SyncRoot)
                {
                    _store.Db.ExecuteNonQuery(
                        "INSERT INTO nai_calls (ts, provider, model, asked_model, width, height, steps, auto, ok, error, secs, anlas_before, anlas_after, msg_id, source) " +
                        "VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                        JsonUtil.UnixNow(),
                        meta.Provider ?? "",
                        model ?? "",
                        meta.AskedModel ?? "",
                        meta.Width.HasValue ? (object)meta.Width.Value : null,
                        meta.Height.HasValue ? (object)meta.Height.Value : null,
                        meta.Steps.HasValue ? (object)meta.Steps.Value : null,
                        auto ? 1 : 0,
                        string.IsNullOrEmpty(error) ? 1 : 0,
                        error ?? "",
                        Math.Round(secs, 2),
                        meta.AnlasBefore.HasValue ? (object)meta.AnlasBefore.Value : null,
                        meta.AnlasAfter.HasValue ? (object)meta.AnlasAfter.Value : null,
                        rowId,
                        "live");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("nai", "记录出图用量失败：" + ex.Message);
            }
        }

        private long? AutoPick()
        {
            if (_settings.GetStr("nai_mode", "off") != "auto") return null;
            lock (_stateLock)
            {
                if (!string.IsNullOrEmpty(_autoPaused) || !string.IsNullOrEmpty(_anlasStop)) return null;
            }
            if (string.IsNullOrEmpty(Token())) return null;
            if (DailyReached()) return null;

            string editMode = _settings.GetStr("nai_edit_mode", "off");
            if (editMode != "off" && !string.IsNullOrEmpty(editMode))
            {
                if (!string.IsNullOrEmpty(PromptEdit.ConfigurationIssue(_settings))) return null;
                if (PromptEdit.NeedsAi(_settings) && (!CheckAiAvailable() || CheckAiDailyReached() || CheckAiAuthError()))
                    return null;
            }

            double now = JsonUtil.UnixNowDouble();
            lock (_stateLock)
            {
                if (now < _quotaWaitUntil) return null;
                for (int i = _autoTimes.Count - 1; i >= 0; i--)
                {
                    if (now - _autoTimes[i] >= 3600.0) _autoTimes.RemoveAt(i);
                }
                double interval = _settings.GetDouble("nai_auto_interval", 120.0);
                if (interval <= 0) interval = 120.0;
                if (_autoTimes.Count > 0 && now - _autoTimes[_autoTimes.Count - 1] < interval)
                    return null;
                int perHour = _settings.GetInt("nai_auto_per_hour", 20);
                if (perHour <= 0) perHour = 20;
                if (_autoTimes.Count >= perHour)
                    return null;
            }

            int userWin = Math.Max(0, (int)Math.Round(_settings.GetDouble("nai_auto_user_window", 120.0)));
            int userLim = Math.Max(0, _settings.GetInt("nai_auto_user_limit", 3));
            long since = GetSettingLong("nai_auto_since", 0);
            int editIsOff = (editMode == "off" || string.IsNullOrEmpty(editMode)) ? 1 : 0;

            lock (_store.SyncRoot)
            {
                while (true)
                {
                    var rows = _store.Db.QueryArrays(
                        "SELECT id, chat, sender FROM messages " +
                        "WHERE is_prompt=1 AND kind='text' AND nai_state IS NULL " +
                        "AND category=? AND captured_at>=? " +
                        "AND (? OR COALESCE(ai_state,'')<>'pending' OR judged_by='user') " +
                        "AND text_hash NOT IN (SELECT text_hash FROM messages WHERE nai_state IS NOT NULL) " +
                        "ORDER BY id DESC LIMIT 50",
                        Detector.CAT, since, editIsOff);
                    if (rows.Count == 0) return null;

                    bool skippedAny = false;
                    for (int idx = 0; idx < rows.Count; idx++)
                    {
                        long candId = Convert.ToInt64(rows[idx][0]);
                        string candChat = rows[idx][1] != null ? rows[idx][1].ToString() : "";
                        string candSender = rows[idx][2] != null ? rows[idx][2].ToString() : "";
                        if (userLim > 0 && userWin > 0)
                        {
                            long cnt = SenderBurstCount(candId, userWin);
                            if (cnt >= userLim)
                            {
                                var sameIds = _store.SameHashIds(candId);
                                for (int s = 0; s < sameIds.Count; s++)
                                    _store.Update(sameIds[s], new Dictionary<string, object> { { "nai_state", "skipped" } });
                                Logger.Info("nai", string.Format("同用户短时间连发提示词，已收录但跳过自动生图：#{0} [{1}] {2}（{3} 秒内已有 {4} 条）",
                                    candId, candChat, candSender, userWin, cnt));
                                skippedAny = true;
                                continue;
                            }
                        }
                        return candId;
                    }
                    if (!skippedAny) return null;
                }
            }
        }

        private PreviewTask NextPreview()
        {
            lock (_store.SyncRoot)
            {
                var row = _store.Db.QuerySingleRow(
                    "SELECT id, text, text_hash, nai_preview, title FROM messages WHERE nai_state='queued' ORDER BY nai_manual_at, id LIMIT 1");
                bool auto = (row == null);
                if (auto)
                {
                    long? rid = AutoPick();
                    if (!rid.HasValue) return null;
                    row = _store.Db.QuerySingleRow(
                        "SELECT id, text, text_hash, nai_preview, title FROM messages WHERE id=?", rid.Value);
                    if (row == null) return null;
                }

                long id = JsonUtil.GetLong(row, "id", 0);
                string key = JsonUtil.GetStr(row, "text_hash", "");
                var sameIds = _store.SameHashIds(id);
                if (sameIds.Count == 0) sameIds.Add(id);
                for (int i = 0; i < sameIds.Count; i++)
                    _store.Update(sameIds[i], new Dictionary<string, object> { { "nai_state", "running" } });

                bool raw = false;
                if (!auto)
                {
                    lock (_stateLock)
                    {
                        if (_rawPreviewKeys.Remove(key)) raw = true;
                    }
                }

                return new PreviewTask
                {
                    RowId = id,
                    Text = JsonUtil.GetStr(row, "text", ""),
                    TextHash = key,
                    OldPreviewJson = row["nai_preview"] != null ? row["nai_preview"].ToString() : null,
                    Title = JsonUtil.GetStr(row, "title", ""),
                    SameIds = sameIds,
                    Auto = auto,
                    RawMode = raw
                };
            }
        }

        // ============================================================ Preflight & Generation

        private Dictionary<string, object> Preflight(Dictionary<string, object> body, Dictionary<string, string> extraHeaders, bool auto)
        {
            var whyList = PaidFeatures(body, extraHeaders);
            if (whyList.Count > 0)
            {
                string msg = "这张图有付费的特征（" + string.Join("、", whyList.ToArray()) + "），会扣 Anlas，所以没有发出请求";
                lock (_stateLock)
                {
                    _anlasStop = msg;
                    _autoPaused = msg;
                    _safeKey = null;
                }
                throw new NaiException(msg, 402, false, 0, true, true, 0, false);
            }

            string prov = Provider();
            string baseUrl = BaseUrl(prov);
            string tk = Token(prov, null);
            string who = prov + "|" + baseUrl + "|" + tk;

            bool alreadySafe;
            lock (_stateLock) { alreadySafe = (_safeKey == who); }

            // 自动模式每次出图前刷新一次账户余额以便生成后对比 Anlas 变化；手动模式确认过同一密钥后不再重复查
            if (alreadySafe && !auto)
                return new Dictionary<string, object>();

            var acc = FetchAccount();
            if (acc == null)
            {
                if (alreadySafe) return new Dictionary<string, object>();
                throw new NaiException("查不到账号情况，没法确认会不会扣 Anlas，这次没有发出请求（过几分钟自动再试）",
                    0, false, 0, false, true, 300, false);
            }

            string chargeWhy = ChargesReason(acc);
            if (!string.IsNullOrEmpty(chargeWhy))
            {
                lock (_stateLock)
                {
                    _anlasStop = chargeWhy;
                    _autoPaused = chargeWhy;
                    _safeKey = null;
                }
                throw new NaiException(chargeWhy, 402, false, 0, true, true, 0, false);
            }

            lock (_stateLock) { _safeKey = who; }
            return acc;
        }

        private int ComputeLaterWait(int serverWait, bool auto)
        {
            lock (_stateLock)
            {
                int left = (int)(_quotaWaitUntil - JsonUtil.UnixNowDouble());
                if (!auto && left > 0) return left;

                int idx = Math.Min(_laterFails, LATER_WAITS.Length - 1);
                int step = LATER_WAITS[idx];
                if (auto)
                {
                    _laterFails++;
                    int interval = (int)_settings.GetDouble("nai_auto_interval", 120.0);
                    if (interval <= 0) interval = 120;
                    if (interval > step) step = interval;
                }
                if (serverWait >= 60 && serverWait <= 6 * 3600)
                    return serverWait;
                return step;
            }
        }

        private static byte[] ExtractImageFromResponse(byte[] raw, string contentType)
        {
            if (raw == null || raw.Length == 0)
                throw new NaiException("NovelAI 返回了空内容");

            if (raw.Length >= 2 && raw[0] == (byte)'P' && raw[1] == (byte)'K')
            {
                using (var ms = new MemoryStream(raw))
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
                {
                    for (int i = 0; i < zip.Entries.Count; i++)
                    {
                        var entry = zip.Entries[i];
                        string lower = entry.FullName.ToLowerInvariant();
                        if (lower.EndsWith(".png", StringComparison.Ordinal) || lower.EndsWith(".webp", StringComparison.Ordinal)
                            || lower.EndsWith(".jpg", StringComparison.Ordinal) || lower.EndsWith(".jpeg", StringComparison.Ordinal))
                        {
                            using (Stream es = entry.Open())
                            using (var outMs = new MemoryStream())
                            {
                                es.CopyTo(outMs);
                                return outMs.ToArray();
                            }
                        }
                    }
                }
            }
            else if (IsPngBytes(raw))
            {
                return raw;
            }

            string preview = Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, 120));
            throw new NaiException(string.Format("NovelAI 返回的不是图片（{0}）：{1}", contentType, preview));
        }

        private Dictionary<string, object> Generate(string text, string key, bool freeOnly, CallMeta meta, string title, bool skipEdit)
        {
            string prov = Provider();
            string defaultModel = _settings.GetStr("nai_model", "");
            if (string.IsNullOrEmpty(defaultModel)) defaultModel = "nai-diffusion-4-5-full";
            meta.Provider = prov;
            meta.AskedModel = defaultModel;

            string tk = Token(prov, null);
            if (string.IsNullOrEmpty(tk))
            {
                string msg = prov == "takoma"
                    ? "还没填 Takoma 登录码（设置 → NAI 生成）"
                    : "还没填 NovelAI 的 API Token（设置 → NAI 生成）";
                throw new NaiException(msg, 401, false, 0, true, false, 0, false);
            }

            string stopMsg;
            lock (_stateLock) { stopMsg = _anlasStop; }
            if (!string.IsNullOrEmpty(stopMsg))
                throw new NaiException(stopMsg, 402, false, 0, true, true, 0, false);

            var cfg = SnapshotNaiSettings();
            if (skipEdit)
                cfg["nai_edit_mode"] = "off";

            string editMode = JsonUtil.GetStr(cfg, "nai_edit_mode", "off");
            bool edit = editMode != "off" && !string.IsNullOrEmpty(editMode);
            ParsedPrompt edited = edit ? PromptEdit.EditForGeneration(cfg, text, AskLlm, false) : null;
            if (edit && HasNaiSettingsChanged(cfg))
                throw new NaiException("替换期间生图设置有变动，请重新生成", 0, false, 0, false, true, 0, false);

            var body = BuildPayload(cfg, text, freeOnly, null, edited);
            var bp = JsonUtil.GetDict(body, "parameters");
            meta.AskedModel = JsonUtil.GetStr(body, "model", defaultModel);
            meta.Width = JsonUtil.GetInt(bp, "width", 832);
            meta.Height = JsonUtil.GetInt(bp, "height", 1216);
            meta.Steps = JsonUtil.GetInt(bp, "steps", 23);

            var extra = new Dictionary<string, string>(StringComparer.Ordinal);
            if (prov == "takoma")
                extra["Idempotency-Key"] = Guid.NewGuid().ToString("N");

            var before = Preflight(body, extra, freeOnly);
            if (before != null && before.ContainsKey("anlas"))
                meta.AnlasBefore = TryNum(before["anlas"]);

            int[] waits = freeOnly ? new int[0] : DEFAULT_RETRY_WAITS;
            HttpResp resp = null;
            string provName;
            if (!PROVIDER_NAMES.TryGetValue(prov, out provName)) provName = prov;

            for (int attempt = 0; attempt <= waits.Length; attempt++)
            {
                try
                {
                    resp = HttpRequest(BaseUrl(prov) + "/ai/generate-image", tk, body, 180, extra);
                    break;
                }
                catch (NaiException ex)
                {
                    if (ex.Retry && attempt < waits.Length)
                    {
                        int w = ex.Wait > 0 ? Math.Min(Math.Max(ex.Wait, 1), 180) : waits[attempt];
                        Logger.Info("nai", string.Format("{0} 暂时不可用（{1}），{2} 秒后重试", provName, ex.Message, w));
                        if (_wake.WaitOne(w * 1000) && _stopFlag)
                            throw new NaiException("程序正在退出，已取消重试", 0, false, 0, false, true, 0, false);
                        Preflight(body, extra, freeOnly);
                        continue;
                    }

                    bool later = freeOnly ? ex.Busy : ex.Upstream;
                    if (freeOnly && ex.Retry && !ex.Busy)
                    {
                        lock (_stateLock)
                        {
                            int cnt;
                            _putBack.TryGetValue(key, out cnt);
                            if (cnt < LATER_MAX)
                            {
                                _putBack[key] = cnt + 1;
                                later = true;
                            }
                        }
                    }

                    if (later)
                    {
                        int qw = ComputeLaterWait(ex.Wait, freeOnly);
                        string tail = _settings.GetStr("nai_mode", "off") == "auto"
                            ? string.Format("自动生成 {0} 分钟后再试", Math.Max(1, (int)Math.Round(qw / 60.0)))
                            : "过一会儿再点一次试试";
                        throw new NaiException(ex.Message + "，" + tail, ex.Code, false, 0, false, false, qw, false);
                    }
                    throw;
                }
            }

            string effective = (resp.Headers != null ? resp.Headers["X-Takoma-Effective-Model"] : null);
            if (string.IsNullOrEmpty(effective)) effective = JsonUtil.GetStr(body, "model", defaultModel);

            byte[] png = ExtractImageFromResponse(resp.Body, resp.ContentType);
            if (edit)
                png = WithPrompt(png, body);

            // 生成后核查 Anlas 余额：自动模式若发生 Anlas 扣减则立即拦截后续自动出图
            var afterAcc = FetchAccount();
            if (afterAcc != null && afterAcc.ContainsKey("anlas"))
                meta.AnlasAfter = TryNum(afterAcc["anlas"]);

            if (freeOnly && meta.AnlasBefore.HasValue && meta.AnlasAfter.HasValue && meta.AnlasAfter.Value < meta.AnlasBefore.Value)
            {
                double drop = Math.Round(meta.AnlasBefore.Value - meta.AnlasAfter.Value, 2);
                string anlasMsg = string.Format(
                    "检测到自动生成后 Anlas 减少了 {0}（{1} → {2}），已立即暂停出图保护余额；确认无误后在「设置 → NAI 生成」点「恢复出图」",
                    FormatNum(drop), FormatNum(meta.AnlasBefore.Value), FormatNum(meta.AnlasAfter.Value));
                Logger.Warn("nai", anlasMsg);
                lock (_stateLock)
                {
                    _anlasStop = anlasMsg;
                    _autoPaused = anlasMsg;
                    _safeKey = null;
                }
            }

            lock (_stateLock)
            {
                _laterFails = 0;
                _putBack.Remove(key);
                _quotaWaitUntil = 0;
                _quotaMsg = "";
            }

            long now = JsonUtil.UnixNow();
            string rel = ImageService.PreviewRelPath(_previewsDir, key, freeOnly, title, now, null);
            string fullPath = Path.Combine(_previewsDir, rel.Replace('/', Path.DirectorySeparatorChar));
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(fullPath, png);
            try
            {
                DateTime utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(now);
                File.SetLastWriteTimeUtc(fullPath, utc);
            }
            catch { }

            meta.Model = effective;
            var info = new Dictionary<string, object>
            {
                { "file", rel },
                { "seed", JsonUtil.GetLong(bp, "seed", 0) },
                { "model", effective },
                { "asked_model", JsonUtil.GetStr(body, "model", defaultModel) },
                { "provider", prov },
                { "width", JsonUtil.GetInt(bp, "width", 832) },
                { "height", JsonUtil.GetInt(bp, "height", 1216) },
                { "steps", JsonUtil.GetInt(bp, "steps", 23) },
                { "at", now },
                { "auto", freeOnly }
            };
            if (skipEdit)
                info["raw_once"] = true;
            if (edited != null && !string.IsNullOrEmpty(edited.FallbackReason))
            {
                info["edit_fallback"] = edited.FallbackReason;
                info["edit_fallback_style"] = (edited.FallbackMode == "keep_style" && JsonUtil.GetStr(cfg, "nai_edit_mode", "off") == "both");
            }
            return info;
        }

        // ============================================================ Worker Loop

        public void RunLoop()
        {
            while (!_stopFlag)
            {
                try
                {
                    CheckSettingsDrift();
                    PreviewTask task = NextPreview();
                    if (task == null)
                    {
                        _wake.WaitOne(2000);
                        continue;
                    }

                    var oldDict = string.IsNullOrEmpty(task.OldPreviewJson) ? null : JsonUtil.ParseDict(task.OldPreviewJson);
                    var oldItems = ImageService.PreviewItems(oldDict);

                    _busy = true;
                    if (task.Auto)
                    {
                        lock (_stateLock) { _autoTimes.Add(JsonUtil.UnixNowDouble()); }
                    }

                    double t0 = JsonUtil.UnixNowDouble();
                    var meta = new CallMeta();
                    try
                    {
                        var info = Generate(task.Text, task.TextHash, task.Auto, meta, task.Title, task.RawMode);
                        RecordNaiCall(meta, task.RowId, task.Auto, JsonUtil.UnixNowDouble() - t0, "");

                        var newItems = new List<Dictionary<string, object>>(oldItems.Count + 1);
                        newItems.Add(info);
                        newItems.AddRange(oldItems);
                        string packed = JsonUtil.Serialize(ImageService.PackPreviews(newItems, null));

                        lock (_store.SyncRoot)
                        {
                            for (int i = 0; i < task.SameIds.Count; i++)
                            {
                                _store.Update(task.SameIds[i], new Dictionary<string, object>
                                {
                                    { "nai_preview", packed },
                                    { "nai_state", "done" }
                                });
                            }
                        }
                        lock (_stateLock) { _done++; }
                        Logger.Info("nai", string.Format("NovelAI 预览图已生成：#{0}（{1}）", task.RowId, task.Auto ? "自动" : "手动"));
                    }
                    catch (Exception ex)
                    {
                        string msg = ex.Message ?? "未知错误";
                        if (msg.Length > 300) msg = msg.Substring(0, 300);
                        NaiException ne = ex as NaiException;
                        if (ne == null)
                        {
                            Logger.Error("nai", "生成预览图时出错：" + ex.Message);
                            ne = new NaiException(msg);
                        }

                        if (!ne.Preflight && !(task.Auto && ne.QuotaWait > 0))
                            RecordNaiCall(meta, task.RowId, task.Auto, JsonUtil.UnixNowDouble() - t0, msg);

                        if (ne.QuotaWait > 0)
                        {
                            lock (_stateLock)
                            {
                                _quotaWaitUntil = JsonUtil.UnixNowDouble() + ne.QuotaWait;
                                _quotaMsg = msg;
                            }
                            Logger.Info("nai", "NovelAI 先不出图：" + msg);
                            if (task.Auto)
                            {
                                lock (_store.SyncRoot)
                                {
                                    for (int i = 0; i < task.SameIds.Count; i++)
                                        _store.Update(task.SameIds[i], new Dictionary<string, object> { { "nai_state", null } });
                                }
                                continue;
                            }
                        }

                        bool hasManual = false;
                        for (int i = 0; i < oldItems.Count; i++)
                        {
                            if (!JsonUtil.GetBool(oldItems[i], "auto", false)) { hasManual = true; break; }
                        }
                        string errPacked = JsonUtil.Serialize(ImageService.PackPreviews(oldItems, msg));
                        lock (_store.SyncRoot)
                        {
                            for (int i = 0; i < task.SameIds.Count; i++)
                            {
                                var fields = new Dictionary<string, object>
                                {
                                    { "nai_state", "error" },
                                    { "nai_preview", errPacked }
                                };
                                if (!hasManual) fields["nai_manual_at"] = null;
                                _store.Update(task.SameIds[i], fields);
                            }
                        }

                        lock (_stateLock)
                        {
                            _failed++;
                            _lastError = msg;
                            if ((ne.Fatal || ne.Code == 401 || ne.Code == 402 || ne.Code == 403) && ne.QuotaWait <= 0)
                                _autoPaused = msg;
                        }
                        Logger.Warn("nai", "NovelAI 生成失败：" + msg);
                    }
                    finally
                    {
                        _busy = false;
                        lock (_stateLock) { _lastAt = JsonUtil.UnixNowDouble(); }
                    }

                    if (!_stopFlag) _wake.WaitOne(2000);
                }
                catch (Exception ex)
                {
                    Logger.Error("nai", "预览图线程出错：" + ex.Message);
                    if (!_stopFlag) _wake.WaitOne(5000);
                }
            }
        }
    }
}
