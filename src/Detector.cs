using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace KokomiCollector
{
    public sealed class DetectResult
    {
        public int Score { get; private set; }
        public string Category { get; private set; }
        public List<string> Reasons { get; private set; }

        public DetectResult(int score, string category, List<string> reasons)
        {
            Score = score;
            Category = category;
            Reasons = reasons;
        }
    }

    public static class Detector
    {
        public const int MIN_LEN = 60;
        public const string CAT = "绘画";
        private const double EN_AT = 0.4;
        private const double CHAT_AT = -0.7;

        private static readonly object _lexLock = new object();
        private static volatile bool _lexLoaded = false;
        private static HashSet<string> _tags2 = new HashSet<string>(StringComparer.Ordinal);
        private static Dictionary<int, float> _zw = new Dictionary<int, float>();
        private static Dictionary<string, float> _ew = new Dictionary<string, float>(StringComparer.Ordinal);
        private static double _zu = 0.0;

        public static void EnsureLexiconLoaded()
        {
            if (_lexLoaded) return;
            lock (_lexLock)
            {
                if (_lexLoaded) return;
                try
                {
                    Assembly asm = Assembly.GetExecutingAssembly();
                    using (Stream raw = asm.GetManifestResourceStream("lexicon.json.gz"))
                    {
                        if (raw != null)
                        {
                            using (var gz = new GZipStream(raw, CompressionMode.Decompress))
                            using (var sr = new StreamReader(gz, Encoding.UTF8, false, 65536))
                            {
                                ParseLexiconFast(sr.ReadToEnd());
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("detector", "加载内置词表失败：" + ex.Message);
                }
                _lexLoaded = true;
            }
        }

        private static void ParseLexiconFast(string s)
        {
            int n = s.Length;
            int i = 0;
            SkipWs(s, ref i, n);
            if (i >= n || s[i] != '{') return;
            i++;
            while (i < n)
            {
                SkipWs(s, ref i, n);
                if (i >= n || s[i] == '}') break;
                if (s[i] == ',') { i++; continue; }
                string key = ReadJsonString(s, ref i, n);
                SkipWs(s, ref i, n);
                if (i < n && s[i] == ':') i++;
                SkipWs(s, ref i, n);
                if (key == "tags" && i < n && s[i] == '[')
                {
                    i++;
                    var set = new HashSet<string>(StringComparer.Ordinal);
                    while (i < n)
                    {
                        SkipWs(s, ref i, n);
                        if (i >= n || s[i] == ']') { i++; break; }
                        if (s[i] == ',') { i++; continue; }
                        set.Add(ReadJsonString(s, ref i, n));
                    }
                    _tags2 = set;
                }
                else if (key == "zh_w" && i < n && s[i] == '{')
                {
                    i++;
                    var dict = new Dictionary<int, float>(95000);
                    while (i < n)
                    {
                        SkipWs(s, ref i, n);
                        if (i >= n || s[i] == '}') { i++; break; }
                        if (s[i] == ',') { i++; continue; }
                        string k = ReadJsonString(s, ref i, n);
                        SkipWs(s, ref i, n);
                        if (i < n && s[i] == ':') i++;
                        SkipWs(s, ref i, n);
                        float v = ReadJsonFloat(s, ref i, n);
                        if (k.Length == 2)
                            dict[((int)k[0] << 16) | (int)k[1]] = v;
                    }
                    _zw = dict;
                }
                else if (key == "en_w" && i < n && s[i] == '{')
                {
                    i++;
                    var dict = new Dictionary<string, float>(25000, StringComparer.Ordinal);
                    while (i < n)
                    {
                        SkipWs(s, ref i, n);
                        if (i >= n || s[i] == '}') { i++; break; }
                        if (s[i] == ',') { i++; continue; }
                        string k = ReadJsonString(s, ref i, n);
                        SkipWs(s, ref i, n);
                        if (i < n && s[i] == ':') i++;
                        SkipWs(s, ref i, n);
                        float v = ReadJsonFloat(s, ref i, n);
                        dict[k] = v;
                    }
                    _ew = dict;
                }
                else if (key == "zh_unknown")
                {
                    _zu = ReadJsonFloat(s, ref i, n);
                }
                else
                {
                    SkipJsonValue(s, ref i, n);
                }
            }
        }

        private static void SkipWs(string s, ref int i, int n)
        {
            while (i < n)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') i++;
                else break;
            }
        }

        private static string ReadJsonString(string s, ref int i, int n)
        {
            if (i >= n || s[i] != '"') return "";
            i++;
            int start = i;
            bool hasEsc = false;
            while (i < n)
            {
                char c = s[i];
                if (c == '"')
                {
                    string res = hasEsc ? UnescapeJson(s, start, i) : s.Substring(start, i - start);
                    i++;
                    return res;
                }
                if (c == '\\')
                {
                    hasEsc = true;
                    i += 2;
                    continue;
                }
                i++;
            }
            return "";
        }

        private static string UnescapeJson(string s, int start, int end)
        {
            var sb = new StringBuilder(end - start);
            for (int i = start; i < end; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < end)
                {
                    char nx = s[++i];
                    switch (nx)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            if (i + 4 < end)
                            {
                                int code;
                                if (int.TryParse(s.Substring(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                    sb.Append((char)code);
                                i += 4;
                            }
                            break;
                        default: sb.Append(nx); break;
                    }
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static float ReadJsonFloat(string s, ref int i, int n)
        {
            int start = i;
            while (i < n)
            {
                char c = s[i];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') i++;
                else break;
            }
            float f;
            return float.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out f) ? f : 0f;
        }

        private static void SkipJsonValue(string s, ref int i, int n)
        {
            SkipWs(s, ref i, n);
            if (i >= n) return;
            char c = s[i];
            if (c == '"') { ReadJsonString(s, ref i, n); return; }
            if (c == '{' || c == '[')
            {
                int depth = 0;
                while (i < n)
                {
                    char ch = s[i];
                    if (ch == '"') { ReadJsonString(s, ref i, n); continue; }
                    if (ch == '{' || ch == '[') depth++;
                    else if (ch == '}' || ch == ']') { depth--; i++; if (depth == 0) return; continue; }
                    i++;
                }
                return;
            }
            while (i < n && s[i] != ',' && s[i] != '}' && s[i] != ']') i++;
        }

        // Built-in tagdict (from tagdict.py)
        private static readonly HashSet<string> TAGS = new HashSet<string>(StringComparer.Ordinal)
        {
            "masterpiece", "best quality", "high quality", "amazing quality", "very aesthetic", "aesthetic",
            "absurdres", "highres", "ultra detailed", "extremely detailed", "detailed", "8k", "4k", "hdr", "uhd",
            "newest", "year 2024", "year 2025", "year 2026", "score_9", "score_8_up", "score_7_up",
            "worst quality", "low quality", "lowres", "bad anatomy", "bad hands", "jpeg artifacts", "watermark", "signature",
            "1girl", "2girls", "3girls", "multiple girls", "1boy", "2boys", "solo", "solo focus", "girl", "boy",
            "woman", "man", "loli", "shota", "mature female", "furry", "kemonomimi", "animal ears", "cat ears", "fox ears",
            "elf", "pointy ears", "angel", "demon girl", "robot", "mecha", "android", "maid", "nun", "witch", "knight",
            "long hair", "short hair", "medium hair", "very long hair", "twintails", "ponytail", "side ponytail", "braid", "bob cut",
            "ahoge", "bangs", "blunt bangs", "hair between eyes", "silver hair", "white hair", "black hair", "blonde hair", "brown hair",
            "pink hair", "red hair", "blue hair", "purple hair", "green hair", "grey hair", "multicolored hair", "gradient hair", "streaked hair",
            "blue eyes", "red eyes", "green eyes", "yellow eyes", "purple eyes", "golden eyes", "heterochromia", "glowing eyes", "bright pupils",
            "smile", "blush", "open mouth", "closed mouth", "closed eyes", "tears", "crying", "angry", "expressionless", "smug",
            "looking at viewer", "looking back", "looking away", "wink",
            "school uniform", "serafuku", "sailor collar", "dress", "white dress", "skirt", "pleated skirt", "miniskirt", "shirt",
            "white shirt", "dress shirt", "jacket", "open jacket", "cropped jacket", "hoodie", "coat", "sweater", "kimono",
            "yukata", "china dress", "qipao", "hanfu", "swimsuit", "bikini", "highleg bikini", "micro bikini", "one-piece swimsuit",
            "school swimsuit", "bodysuit", "leotard", "armor", "military uniform", "maid headdress", "apron", "gloves",
            "thighhighs", "pantyhose", "black pantyhose", "white thighhighs", "stockings", "socks", "boots", "high heels", "barefoot",
            "hat", "witch hat", "glasses", "choker", "ribbon", "hair ribbon", "hair ornament", "earrings", "necklace", "jewelry",
            "see-through", "see-through clothes", "highleg", "underwear", "lingerie", "panties", "bra", "naked", "nude",
            "towel", "pajamas", "sportswear", "gym uniform", "cheerleader", "bunny girl", "playboy bunny", "rabbit ears", "wings", "tail",
            "halo", "horns",
            "large breasts", "medium breasts", "small breasts", "huge breasts", "navel", "midriff", "thighs", "thick thighs", "legs", "feet",
            "cleavage", "collarbone", "underboob", "sideboob", "groin", "skindentation", "abs", "muscular", "curvy", "slim",
            "standing", "sitting", "lying", "on back", "on stomach", "kneeling", "squatting", "walking", "running", "jumping",
            "arms up", "arms behind head", "hand on hip", "peace sign", "head tilt", "spread legs", "crossed legs", "all fours",
            "from behind", "from below", "from above", "from side", "dutch angle", "close-up", "close up", "upper body",
            "cowboy shot", "full body", "portrait", "head out of frame", "foreshortening", "pov", "wide shot", "selfie",
            "groin focus", "ass focus", "foot focus",
            "outdoors", "indoors", "night", "day", "sunset", "sky", "cloud", "starry sky", "moon", "rain", "snow", "beach",
            "ocean", "water", "pool", "forest", "flower", "flowers", "cherry blossoms", "petals", "city", "cityscape", "street",
            "classroom", "bedroom", "bed", "bathroom", "onsen", "hotel", "cafe", "library", "church", "castle", "ruins",
            "cyberpunk", "neon lights", "fantasy", "sci-fi", "steampunk", "simple background", "white background", "gradient background",
            "blurry background", "depth of field", "bokeh", "backlighting", "rim light", "rim lighting", "cinematic lighting", "soft lighting",
            "dramatic lighting", "volumetric lighting", "light rays", "sunlight", "lens flare", "chromatic aberration", "film grain", "wind",
            "anime", "anime style", "anime coloring", "realistic", "photorealistic", "photo", "3d", "2.5d", "chibi",
            "watercolor", "oil painting", "sketch", "lineart", "monochrome", "greyscale", "pixel art", "flat color", "cel shading",
            "illustration", "concept art", "comic", "manga", "official art", "game cg", "ukiyo-e", "chinese style", "ink painting",
            "vaporwave", "retro", "minimalism", "poster", "wallpaper", "nsfw", "sfw", "uncensored", "censored"
        };

        private static readonly Regex RE_HOLD = new Regex(@"\[(图片|表情|动画表情|视频|语音|文件|链接|卡片|回复|位置|红包)[^\[\]\n]{0,30}\]", RegexOptions.Compiled);
        private static readonly Regex RE_AT_REMOVE = new Regex(@"@\S+", RegexOptions.Compiled);
        private static readonly Regex[] RE_PROOF = new Regex[]
        {
            new Regex(@"(?<![\w:.])-?\d+(\.\d+)?::\s*[^\s:]", RegexOptions.Compiled),
            new Regex(@"\([^()\n]*[^\d\s:(]\s*:\s*\d\.\d+\)", RegexOptions.Compiled),
            new Regex(@"<(lora|lyco|hypernet):", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\w ?\\\([^()\n]+\\\)", RegexOptions.Compiled),
            new Regex(@"\bartist:\s?\w", RegexOptions.Compiled),
            new Regex(@"\bscore_\d\b", RegexOptions.Compiled),
            new Regex(@"(^|[,，\n|])\s*year[ _]?20\d\d\s*($|[,，\n|])", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\b(?:source|target|mutual)#[a-z0-9_]+", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"(?:^|[\s,，\n|])text:\s*\S", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"(?:^|\n)\s*\[(?:主提示词|角色\d+(?:\s*负向)?|UC)\]", RegexOptions.Compiled),
            new Regex(@"(?:^|\n)\s*(?:char\d+|角色\d+|主提示词|v4_prompt)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline),
            new Regex("\"(caption|scene_type|gen_brief|bbox_\\w+)\"\\s*:|\"(summary|canvas)\"\\s*:\\s*(\\{\\s*\"(meta|width|canvas)\"|\"single\")", RegexOptions.Compiled)
        };
        private static readonly Regex[] RE_HINT = new Regex[]
        {
            new Regex(@"\b(masterpiece|best[ _]quality|amazing quality|very aesthetic|absurdres|worst[ _]quality|bad anatomy)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\b\d\+?(girl|boy)s?\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\b\w+[ _](hair|eyes)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"looking at viewer|\bfrom (above|below|side|behind)\b|cowboy shot|full body|upper body", RegexOptions.Compiled | RegexOptions.IgnoreCase)
        };
        private static readonly Regex RE_CARD = new Regex(@"(UP主|播放|弹幕|点赞|投币|收藏)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_ROLE = new Regex(@"^\s*(你是一[个位名]|你现在是一|请?你?扮演)", RegexOptions.Compiled);
        private static readonly Regex RE_TALK = new Regex(@"格式|写法|语法|什么意思|还有|是不是|有没有|吗|呢|吧|啊|我觉得|感觉|为什么|怎么|那你|话说|你加|你用", RegexOptions.Compiled);
        private static readonly Regex RE_HOWTO = new Regex(@"(格式|写法|语法|权重)\s*(是|为|就是|怎么|用)", RegexOptions.Compiled);
        private static readonly Regex RE_COMMA = new Regex(@"[A-Za-z0-9_)\]}:.]\s*,|,\s*[A-Za-z(\[{@<]", RegexOptions.Compiled);
        private static readonly Regex RE_NOCOMMA = new Regex(@"https?://\S+|\d,\d{3}\b", RegexOptions.Compiled);
        private static readonly Regex RE_DRAW = new Regex(@"(画|生成|来)(一|两|几)?(张|幅|个).{12,}", RegexOptions.Compiled);
        private static readonly Regex RE_JSON_KEYS = new Regex("\"(caption|base_caption|char_captions|bbox|canvas|scene_type|summary|negative_prompt|prompt|style|composition|lighting|character_\\d+|subject|background|pose|outfit|camera|mood|scene)\"\\s*:", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_EDIT = new Regex(@"(把(图|图片|画面|人物|角色|她|他)|将.{0,12}(替换|换成|改成|改为)|保持.{0,12}不变|其[他余]不变|参考图|图[一二三四1-4]|输出为|生成一张|turn (it|this|her|him) into|keep the|replace the|change the|maintain the|transform (the|this)|convert (the|this)|make (her|him|it|the) )", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_AT_STYLE = new Regex(@"(?:^|[\s,，(（])@[\w\-]{2,}", RegexOptions.Compiled);
        private static readonly Regex RE_SPLIT = new Regex(@"[,，\n|]+", RegexOptions.Compiled);
        private static readonly Regex RE_SD_WEIGHT = new Regex(@"\([^()\n]{1,80}:\s*-?\d+(\.\d+)?\)", RegexOptions.Compiled);
        private static readonly Regex RE_NAI_WEIGHT = new Regex(@"-?\d+(\.\d+)?::", RegexOptions.Compiled);
        private static readonly Regex RE_BRACES = new Regex(@"\{\{?[^{}\n]{1,80}\}\}?|\[\[?[^\[\]\n]{1,80}\]\]?", RegexOptions.Compiled);
        private static readonly Regex RE_LORA = new Regex(@"<(lora|lyco|hypernet):[^>]+>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_MJ = new Regex(@"(^|\s)--(ar|v|niji|style|s|stylize|chaos|c|q|no|seed|sref|cref|p|w|weird|tile)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_PARAMS = new Regex(@"(negative prompt|neg prompt|v4_prompt|char\d+|uc|steps|sampler|cfg scale|cfg|seed|size|model hash|denoising strength|clip skip|主提示词|角色\d+|负面提示词|反向提示词|正向提示词|正面提示词|负面词|正面词|反向词|负向|画质词)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_ARTIST = new Regex(@"(artist\s*:|\(artist\)|\bby [a-z][a-z_\-]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_SHARE = new Regex(@"(提示词|咒语|prompt|tag|tags|词条|关键词|魔咒|元素法典|预设|角色卡)\s*(如下|在这|在下面|分享|[:：](?!:)|是[:：]?\s*\n)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_ASK = new Regex(@"(求|有没有|谁有|要|发下|发一下|分享下|什么|啥|哪来的|怎么写|能给|给个|给一下).{0,6}(提示词|咒语|prompt|tag|词条)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_URL = new Regex(@"https?://\S+", RegexOptions.Compiled);
        private static readonly Regex RE_CODE = new Regex(@"(^|\n)\s*(def |class |import |from \S+ import|function |const |let |var |#include|public |private )|Traceback|Exception|Error:|\bat line\b|=>|\);\s*$", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex RE_EN_WORD = new Regex(@"[a-z]{2,}", RegexOptions.Compiled);
        private static readonly Regex RE_STRIP_URL_PATH = new Regex(@"https?://\S+|[a-z]:\\\S+", RegexOptions.Compiled);
        private static readonly Regex RE_CLEAN_TAIL_W = new Regex(@":\s*-?\d+(\.\d+)?$", RegexOptions.Compiled);
        private static readonly Regex RE_CLEAN_HEAD_W = new Regex(@"^-?\d+(\.\d+)?::", RegexOptions.Compiled);
        private static readonly Regex RE_COMMA_SPLIT = new Regex(@"[,\n]+", RegexOptions.Compiled);

        private static readonly string[] EN_IMG_WORDS = new string[]
        {
            "illustration", "lighting", "composition", "style", "rendered", "render", "close-up", "closeup", "depicting",
            "featuring", "cinematic", "photorealistic", "anime", "background", "wearing", "detailed", "texture", "shadow",
            "highlight", "palette", "hues", "glow", "atmosphere", "aesthetic", "portrait", "shot", "camera", "lens",
            "bokeh", "depth of field", "soft", "vibrant", "illuminated", "silhouette", "pose", "posture", "hair", "eyes",
            "skin", "skirt", "dress", "jacket", "realistic", "painterly", "digital painting", "artwork", "scene",
            "foreground", "framing", "angle", "lit ", "light", "color", "colour", "tones", "gradient", "sharp focus",
            "masterpiece", "best quality", "highly detailed", "ultra", "8k", "4k", "octane", "unreal engine", "concept art",
            "she ", "her ", "he ", "his ", "vertical", "horizontal", "aspect ratio", "photograph", "film", "studio"
        };

        private static readonly string[] ZH_IMG_WORDS = new string[]
        {
            "画面", "镜头", "构图", "光影", "光线", "色调", "风格", "高清", "细节", "景深", "特写", "全身", "半身", "二次元",
            "写实", "插画", "背景", "服装", "发型", "穿着", "身穿", "手持", "姿势", "表情", "氛围", "质感", "渲染", "8K", "4K",
            "超高清", "大师", "杰作", "主体", "视角", "俯视", "仰视", "侧脸", "摄影", "电影感", "胶片", "比例", "竖版", "横版",
            "画风", "线条", "上色", "厚涂", "赛璐璐", "光泽", "皮肤", "眼睛", "头发", "长发", "短发", "少女", "女孩", "人物",
            "场景", "前景", "远景", "近景", "柔光", "逆光", "霓虹", "梦幻", "唯美", "国风", "水墨", "海报", "壁纸", "图一", "图二",
            "参考图", "保持", "替换", "生成", "一张", "一幅"
        };

        private static readonly Regex[] RE_LLM = new Regex[]
        {
            new Regex(@"你(是|现在是|将|要|需要)(扮演|成为)?(一个|一位|一名|一只)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"(请|现在|你将|你要|让你|由你)你?来?扮演|扮演(一[个位名]|以下|如下)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"#+\s*(role|角色|profile|skills?|技能|rules?|规则|constraints?|约束|workflow|工作流|initialization|初始化|goals?|目标|background|背景|output|输出|examples?|示例)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"(system|系统)\s*(prompt|提示词)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\{\{\s*(char|user)\s*\}\}", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"</?(system|instruction|rules?|example|context|output)>", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"你的任务是", RegexOptions.Compiled),
            new Regex(@"输出格式", RegexOptions.Compiled),
            new Regex(@"回复格式", RegexOptions.Compiled),
            new Regex(@"注意事项", RegexOptions.Compiled),
            new Regex(@"(要求|规则|限制|步骤|约束)\s*[:：]", RegexOptions.Compiled),
            new Regex(@"\bstep\s*1\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\byou are (a|an|the)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\bact as\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\byour task is\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\brespond (in|with)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"\bdo not\b.*\b(mention|reveal)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"以下是.{0,10}(设定|规则|要求)", RegexOptions.Compiled),
            new Regex(@"(角色|人物)设定", RegexOptions.Compiled),
            new Regex(@"世界观", RegexOptions.Compiled),
            new Regex(@"开场白", RegexOptions.Compiled),
            new Regex(@"(破限|越狱|jailbreak)", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"不要(输出|解释|重复|提及)", RegexOptions.Compiled),
            new Regex(@"(用户|user)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"(助手|assistant)\s*[:：]", RegexOptions.Compiled | RegexOptions.IgnoreCase)
        };

        private static readonly Regex RE_LLM_HEAD = new Regex(@"(^|\n)\s*#{1,4}\s*(role|角色|profile|skills?|技能|rules?|规则|constraints?|约束|workflow|工作流|initialization|初始化|goals?|目标|background|背景|output|输出|examples?|示例|format|格式)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_VIDEO = new Regex(@"(运镜|镜头(推进|拉远|跟随|环绕|摇|缓慢|快速)|推镜|拉镜|慢动作|延时摄影|tracking shot|dolly|camera (pans|zooms|moves|follows|orbits|slowly)|slow motion|time-lapse|\bsora\b|可灵|\bkling\b|veo\s*\d|runway|即梦|海螺|hailuo|vidu|wan\s*2|视频提示词|秒(钟)?内|(?<!\d)(?:[1-5]?\d)\s*s\b|\d+\s*秒|画面(缓缓|慢慢|逐渐)|first frame|last frame|首帧|尾帧)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex RE_MUSIC = new Regex(@"(\[(verse|chorus|bridge|intro|outro|pre-chorus|hook|主歌|副歌)[^\]]*\]|\bsuno\b|\budio\b|\bbpm\b|歌词|作曲|编曲|曲风|音乐风格)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static readonly Regex ASK_RE = new Regex(
            @"(?<![a-z])(kkt\w*|kko\w*|kky\w*|kkc|kkh\w*|kkp|kksk|kk+|tag|tags|prompt)(?![a-z])|" +
            @"有词|求词|球词|求tag|求提示词|球提示词|求原图|求画风|求画师|" +
            @"看看提示词|看看原图|看看词|提示词呢|词呢|咒语|参数|跑跑|分享下|发下词",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ASK_SHORT_RE = new Regex(
            @"(?<![a-z0-9])(k|kt)(?![a-z0-9])|" +
            @"^(?:看看|康康|看下|看一下|瞅瞅|求一个|求个|求下|发下|发一下|原图|画风|画师)[!！?？~～.。啊呀嘛呢吧啦]*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ASK_STRIP_RE = new Regex(@"\[[^\[\]\n]{1,30}\]|@\S+", RegexOptions.Compiled);

        public static bool IsAsk(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (ASK_RE.IsMatch(text)) return true;
            string s = ASK_STRIP_RE.Replace(text, " ").Trim();
            return s.Length > 0 && s.Length <= 20 && ASK_SHORT_RE.IsMatch(s);
        }

        private static bool IsCjk(char c) { return c >= '\u4e00' && c <= '\u9fff'; }

        private static int CountCjk(string s)
        {
            int c = 0;
            for (int i = 0; i < s.Length; i++) if (IsCjk(s[i])) c++;
            return c;
        }

        private static double AsciiRatio(string t)
        {
            int total = 0, ascii = 0;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (!char.IsWhiteSpace(c))
                {
                    total++;
                    if (c < 128) ascii++;
                }
            }
            return total == 0 ? 0.0 : (double)ascii / total;
        }

        private static string CleanTag(string tok)
        {
            tok = tok.Trim().Trim('(', ')', '[', ']', '{', '}', '<', '>').Trim();
            tok = RE_CLEAN_TAIL_W.Replace(tok, "");
            tok = RE_CLEAN_HEAD_W.Replace(tok, "");
            tok = tok.Trim(':').Trim().Trim('(', ')', '[', ']', '{', '}').Trim();
            return tok.ToLowerInvariant().Replace('_', ' ');
        }

        private static void EnDensity(string t, out double density, out int count)
        {
            string cleaned = RE_STRIP_URL_PATH.Replace(t.ToLowerInvariant(), " ");
            var ws = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in RE_EN_WORD.Matches(cleaned))
                ws.Add(m.Value);
            count = ws.Count;
            if (count == 0) { density = 0.0; return; }
            double sum = 0.0;
            foreach (string w in ws)
            {
                float fw;
                if (_ew.TryGetValue(w, out fw)) sum += fw;
            }
            density = sum / count;
        }

        private static void ZhDensity(string t, out double density, out int count)
        {
            var seen = new HashSet<int>();
            for (int i = 0; i + 1 < t.Length; i++)
            {
                if (IsCjk(t[i]) && IsCjk(t[i + 1]))
                    seen.Add(((int)t[i] << 16) | (int)t[i + 1]);
            }
            count = seen.Count;
            if (count == 0) { density = 0.0; return; }
            double sum = 0.0;
            foreach (int key in seen)
            {
                float fw;
                sum += _zw.TryGetValue(key, out fw) ? (double)fw : _zu;
            }
            density = sum / count;
        }

        public static DetectResult Analyze(string text, string kind)
        {
            if (kind != "text" || string.IsNullOrEmpty(text))
                return new DetectResult(0, null, new List<string>());
            EnsureLexiconLoaded();

            string t = text.Trim();
            int atStyle = RE_AT_STYLE.Matches(t).Count;
            string tNoAt = RE_HOLD.Replace(RE_AT_REMOVE.Replace(t, ""), " ").Trim();
            int L = tNoAt.Length;
            if (L < MIN_LEN)
                return new DetectResult(0, null, new List<string>());

            string low = tNoAt.ToLowerInvariant();
            var why = new List<string>();
            double ar = AsciiRatio(tNoAt);

            // 1. Tag style
            string[] rawToks = RE_SPLIT.Split(tNoAt);
            var toks = new List<string>(rawToks.Length);
            int shortCnt = 0, vocab = 0;
            for (int i = 0; i < rawToks.Length; i++)
            {
                string x = rawToks[i].Trim();
                if (x.Length == 0) continue;
                toks.Add(x);
                if (x.Length <= 50) shortCnt++;
                string ct = CleanTag(x);
                if (TAGS.Contains(ct) || _tags2.Contains(ct)) vocab++;
            }
            int weights = RE_SD_WEIGHT.Matches(tNoAt).Count + RE_NAI_WEIGHT.Matches(tNoAt).Count + RE_LORA.Matches(tNoAt).Count
                        + Math.Min(RE_BRACES.Matches(tNoAt).Count, 5);
            int mj = RE_MJ.Matches(tNoAt).Count;
            int paramsCnt = RE_PARAMS.Matches(tNoAt).Count;
            int artist = RE_ARTIST.Matches(tNoAt).Count;
            double tagScore = 0;
            bool strong = vocab >= 2 || weights > 0 || mj > 0 || paramsCnt > 0 || artist > 0;
            if ((toks.Count >= 4 || vocab >= 3) && ar > 0.5 && (double)shortCnt / Math.Max(toks.Count, 1) > 0.6)
            {
                tagScore = (strong ? Math.Min(35, shortCnt * 3) : Math.Min(8, shortCnt))
                         + Math.Min(40, vocab * 7) + Math.Min(25, weights * 8) + Math.Min(36, mj * 12)
                         + Math.Min(30, paramsCnt * 15) + Math.Min(15, artist * 8);
                if (vocab > 0) why.Add(string.Format("命中{0}个常见绘画标签", vocab));
                if (weights > 0) why.Add("含权重语法");
            }
            else if (paramsCnt > 0 || mj >= 2 || weights >= 3)
            {
                tagScore = Math.Min(30, paramsCnt * 15) + Math.Min(20, mj * 10) + Math.Min(25, weights * 8);
            }

            // 2. EN NL
            int enHits = 0;
            for (int i = 0; i < EN_IMG_WORDS.Length; i++)
                if (low.IndexOf(EN_IMG_WORDS[i], StringComparison.Ordinal) >= 0) enHits++;
            double nlScore = 0;
            if (ar > 0.6 && L >= 80)
            {
                nlScore = Math.Min(70, enHits * 6) + (L > 300 ? 10 : 0);
                if (enHits >= 4) why.Add(string.Format("英文画面描述（{0}个画面词）", enHits));
            }

            // 3. ZH NL
            int zhHits = 0;
            for (int i = 0; i < ZH_IMG_WORDS.Length; i++)
                if (tNoAt.IndexOf(ZH_IMG_WORDS[i], StringComparison.Ordinal) >= 0) zhHits++;
            double zhScore = 0;
            if (zhHits >= 3)
            {
                zhScore = Math.Min(55, zhHits * 7) + (L > 120 ? 10 : 0);
                why.Add(string.Format("中文画面描述（{0}个画面词）", zhHits));
            }

            // 4. LLM instruction penalty
            int llmHits = 0;
            for (int i = 0; i < RE_LLM.Length; i++)
                if (RE_LLM[i].IsMatch(tNoAt)) llmHits++;
            llmHits += Math.Min(3, Math.Max(0, RE_LLM_HEAD.Matches(tNoAt).Count - 1));

            // 5. Learned lexicon
            double learnedEn = 0, learnedZh = 0;
            double ed; int enN;
            EnDensity(tNoAt, out ed, out enN);
            if (enN >= 6 && ed >= EN_AT && ar > 0.5)
            {
                learnedEn = Math.Min(70.0, (enN >= 11 ? 50.0 : enN >= 8 ? 40.0 : 30.0) + (ed - EN_AT) * 12.0);
                why.Add("英文用词像画面描述");
            }
            else if (enN >= 8 && ed > EN_AT - 0.5)
            {
                learnedEn = 30.0;
                why.Add("英文用词有点像画面描述");
            }
            if (enN >= 8 && ed < EN_AT - 0.9 && ar > 0.7)
                nlScore = Math.Min(nlScore, 20.0);

            double dens; int nb;
            ZhDensity(tNoAt, out dens, out nb);
            int nonWs = 0;
            for (int i = 0; i < tNoAt.Length; i++) if (!char.IsWhiteSpace(tNoAt[i])) nonWs++;
            int cjkCnt = CountCjk(tNoAt);
            double zhShare = (double)cjkCnt / Math.Max(1, nonWs);
            if (nb >= 8 && dens > -0.4)
            {
                learnedZh = (dens >= 0 ? 50.0 + Math.Min(20.0, dens * 12.0) : 50.0 + dens * 50.0) - (nb < 12 ? 10.0 : 0.0);
                why.Add("中文用词像提示词");
            }
            bool chatty = nb >= 10 && dens < CHAT_AT && zhShare > 0.5;
            if (RE_DRAW.IsMatch(tNoAt) && dens > -0.9 && nb >= 15)
            {
                learnedZh = Math.Max(learnedZh, 50.0);
                why.Add("让 AI 画图的说法");
            }

            // 6. JSON & Edit
            var jkSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in RE_JSON_KEYS.Matches(t)) jkSet.Add(m.Groups[1].Value.ToLowerInvariant());
            int jsonKeys = jkSet.Count;
            double jsonScore = jsonKeys >= 2 ? 70 : (jsonKeys == 1 && t.IndexOf('{') >= 0 ? 40 : 0);
            if (jsonScore > 0) why.Add("JSON 结构的提示词");

            int editHits = RE_EDIT.Matches(tNoAt).Count;
            double editScore = 0;
            if (editHits >= 2) editScore = Math.Min(55, editHits * 20);
            else if (editHits == 1 && (cjkCnt >= 12 || tNoAt.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length >= 6))
                editScore = 26;
            if (editScore > 0) why.Add("改图指令");

            int vid = RE_VIDEO.Matches(tNoAt).Count;
            int mus = RE_MUSIC.Matches(tNoAt).Count;

            double draw = Math.Max(tagScore, Math.Max(nlScore, Math.Max(zhScore, Math.Max(learnedEn, Math.Max(learnedZh, Math.Max(jsonScore, editScore))))));

            string tC = RE_NOCOMMA.Replace(tNoAt, " ");
            int commas = 0;
            for (int i = 0; i < tC.Length; i++) if (tC[i] == ',') commas++;
            int commasEn = RE_COMMA.Matches(tC).Count;
            if (commas >= 2)
            {
                var segs = new List<int>();
                string[] parts = RE_COMMA_SPLIT.Split(tNoAt);
                for (int i = 0; i < parts.Length; i++)
                {
                    string px = parts[i].Trim();
                    if (px.Length == 0) continue;
                    int wc = px.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Length;
                    int cc = CountCjk(px) / 2;
                    segs.Add(Math.Max(wc, cc));
                }
                segs.Sort();
                int pts = commas == 2 ? 25 : commas == 3 ? 40 : commas == 4 ? 50 : Math.Min(65, 50 + (commas - 4) * 3);
                if ((segs.Count > 0 && segs[segs.Count / 2] > 5) || (enN >= 8 && ed < 0))
                    pts /= 2;
                if ((enN >= 5 && ed >= EN_AT) || (nb >= 5 && dens >= 0) || vocab >= 2)
                    pts = Math.Max(pts, 50);
                draw = Math.Max(draw, pts) + (draw >= 20 ? Math.Min(10, commas * 2) : 0);
                why.Add(string.Format("{0} 个半角逗号", commas));
            }

            if (chatty && commasEn < 4 && !(weights >= 2 || paramsCnt > 0 || vocab >= 3 || jsonKeys >= 2 || (editHits >= 2 && L < 400)))
            {
                draw = Math.Min(draw, 20.0);
                why.Add("中文用词像聊天");
            }
            if (atStyle >= 2 && (draw > 0 || atStyle >= 3))
            {
                draw += Math.Min(20, atStyle * 6);
                why.Add("带 @画风/画师");
            }

            int proof = 0;
            for (int i = 0; i < RE_PROOF.Length; i++) if (RE_PROOF[i].IsMatch(t)) proof++;
            int hint = 0;
            if (ar > 0.5 && !(enN >= 5 && ed < 0))
            {
                for (int i = 0; i < RE_HINT.Length; i++) if (RE_HINT[i].IsMatch(tNoAt)) hint++;
            }
            if (proof > 0)
            {
                draw = Math.Max(draw, 50 + Math.Min(20, (proof - 1) * 10 + hint * 5));
                why.Add("有提示词专用的写法");
            }
            else if (hint > 0)
            {
                draw = Math.Max(draw, hint >= 2 ? 50 : 35);
                why.Add("有质量词、人数、外貌或镜头词");
            }

            bool solid = proof > 0 || weights > 0 || paramsCnt > 0 || mj > 0 || vocab >= 3;
            if ((llmHits > 0 || RE_ROLE.IsMatch(tNoAt)) && !(solid || vocab > 0 || hint > 0 || jsonScore > 0 || editScore > 0 || zhHits >= 3 || enHits >= 4 || commas >= 2))
            {
                draw = Math.Min(draw, 20.0);
                why.Add("写给聊天 AI 的指令");
            }
            else if (llmHits >= 3 && !(solid || jsonScore > 0))
            {
                draw = Math.Min(draw, 45.0);
                why.Add("像写给聊天 AI 的指令");
            }
            if (mus >= 2 && !(proof > 0 || paramsCnt > 0 || vocab >= 3))
            {
                draw = Math.Min(draw, 20.0);
                why.Add("像歌词或音乐提示词");
            }
            if (vid >= 2 && !solid)
            {
                draw = Math.Min(draw, 45.0);
                why.Add("像视频提示词");
            }

            double score = draw;
            if (RE_SHARE.IsMatch(tNoAt)) { score += 20; why.Add("有分享提示词的说法"); }
            if (RE_ASK.IsMatch(tNoAt) && L < 120 && !solid) { score -= 40; why.Add("像是在求提示词"); }
            Match urlM = RE_URL.Match(tNoAt);
            if ((urlM.Success && urlM.Length == tNoAt.Length) || (urlM.Success && L < 150 && !solid))
                score -= 30;
            if (RE_CODE.IsMatch(tNoAt)) { score -= 25; why.Add("像代码/报错"); }

            var cardMatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in RE_CARD.Matches(tNoAt)) cardMatches.Add(m.Groups[1].Value);
            if (cardMatches.Count >= 2) { score -= 40; why.Add("B 站分享卡片"); }

            if (L < 150 && zhShare > 0.1 && RE_HOWTO.IsMatch(tNoAt))
            {
                score -= 30;
                why.Add("在讲写法");
            }
            else if (L < 150 && zhShare > 0.1 && weights < 2 && paramsCnt == 0 && RE_TALK.IsMatch(tNoAt) && (commas >= 2 || proof > 0 || hint > 0))
            {
                score -= 15;
                why.Add("夹着聊天的话");
            }
            int qMarks = 0;
            for (int i = 0; i < tNoAt.Length; i++) if (tNoAt[i] == '?' || tNoAt[i] == '？') qMarks++;
            if (qMarks >= 2 && L < 120) score -= 15;

            int finalScore = Math.Max(0, Math.Min(100, (int)score));
            return new DetectResult(finalScore, finalScore > 0 ? CAT : null, why);
        }
    }
}
