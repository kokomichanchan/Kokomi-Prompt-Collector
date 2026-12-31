using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace KokomiCollector
{
    public static class AppPaths
    {
        public const string PREVIEWS_DIR = "生成图";
        public const string IMAGES_DIR = "群友原图";
        public const string RESTORED_DIR = "混淆还原图";
        public const string BACKUPS_DIR = "数据库备份";
        public const string LOGS_DIR = "运行日志";
        public const string CACHE_DIR = "内部缓存";
        public const string THUMBS_SUB = "缩略图";
        public const string COPY_TMP_SUB = "去参数临时";
        public const string PORT_FILE = ".port";
        public const string LOG_FILE = "运行日志.txt";

        public static string AppRoot()
        {
            return Path.GetDirectoryName(Path.GetFullPath(System.Reflection.Assembly.GetExecutingAssembly().Location));
        }

        public static string PreviewsDir(string dataDir) { return Path.Combine(dataDir, PREVIEWS_DIR); }
        public static string ImagesDir(string dataDir) { return Path.Combine(dataDir, IMAGES_DIR); }
        public static string RestoredDir(string dataDir) { return Path.Combine(dataDir, RESTORED_DIR); }
        public static string BackupsDir(string dataDir) { return Path.Combine(dataDir, BACKUPS_DIR); }
        public static string LogsDir(string dataDir) { return Path.Combine(dataDir, LOGS_DIR); }
        public static string CacheDir(string dataDir) { return Path.Combine(dataDir, CACHE_DIR); }
        public static string ThumbsDir(string dataDir) { return Path.Combine(dataDir, CACHE_DIR, THUMBS_SUB); }
        public static string CopyTmpDir(string dataDir) { return Path.Combine(dataDir, CACHE_DIR, COPY_TMP_SUB); }
        public static string PortFile(string dataDir) { return Path.Combine(dataDir, CACHE_DIR, PORT_FILE); }
        public static string LogFile(string dataDir) { return Path.Combine(dataDir, LOGS_DIR, LOG_FILE); }
        public static string DbFile(string dataDir) { return Path.Combine(dataDir, "prompts.db"); }
        public static string SettingsFile(string dataDir) { return Path.Combine(dataDir, "设置.json"); }

        public static void EnsureLayout(string dataDir)
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(LogsDir(dataDir));
            Directory.CreateDirectory(CacheDir(dataDir));
            Directory.CreateDirectory(ImagesDir(dataDir));
            Directory.CreateDirectory(PreviewsDir(dataDir));
        }
    }

    public static class Logger
    {
        private static readonly object _lock = new object();
        private static string _logPath;
        private const long MAX_BYTES = 2 * 1024 * 1024;

        public static void Init(string logPath)
        {
            _logPath = logPath;
            try
            {
                string dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch { }
        }

        public static void Info(string tag, string msg)
        {
            Write("INFO", tag, msg);
        }

        public static void Warn(string tag, string msg)
        {
            Write("WARNING", tag, msg);
        }

        public static void Error(string tag, string msg)
        {
            Write("ERROR", tag, msg);
        }

        private static void Write(string level, string tag, string msg)
        {
            string line = string.Format("{0:yyyy-MM-dd HH:mm:ss,fff} [{1}] {2} {3}", DateTime.Now, tag, level, msg);
            lock (_lock)
            {
                if (string.IsNullOrEmpty(_logPath)) return;
                try
                {
                    if (File.Exists(_logPath))
                    {
                        FileInfo fi = new FileInfo(_logPath);
                        if (fi.Length >= MAX_BYTES)
                        {
                            Rotate(_logPath);
                        }
                    }
                    File.AppendAllText(_logPath, line + Environment.NewLine, new UTF8Encoding(false));
                }
                catch { }
            }
        }

        private static void Rotate(string path)
        {
            try
            {
                string b2 = path + ".2";
                string b1 = path + ".1";
                if (File.Exists(b2)) File.Delete(b2);
                if (File.Exists(b1)) File.Move(b1, b2);
                if (File.Exists(path)) File.Move(path, b1);
            }
            catch { }
        }
    }

    public static class AutoStart
    {
        private const string RUN_KEY = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string VALUE_NAME = "扣扣米提示词收集器";

        public static string GetCommand()
        {
            string exe = Path.GetFullPath(System.Reflection.Assembly.GetExecutingAssembly().Location);
            return "\"" + exe + "\" --no-browser --autostart";
        }

        public static bool IsEnabled()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RUN_KEY, false))
                {
                    if (k == null) return false;
                    object val = k.GetValue(VALUE_NAME);
                    if (val == null) return false;
                    string s = val.ToString().Trim();
                    if (string.IsNullOrEmpty(s)) return false;
                    string exe = s.StartsWith("\"") ? s.Substring(1, Math.Max(0, s.IndexOf('"', 1) - 1)) : s.Split(' ')[0];
                    return !string.IsNullOrEmpty(exe) && File.Exists(exe);
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool SetEnabled(bool on, out string error)
        {
            error = "";
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RUN_KEY))
                {
                    if (on)
                        k.SetValue(VALUE_NAME, GetCommand(), RegistryValueKind.String);
                    else
                        k.DeleteValue(VALUE_NAME, false);
                }
                Logger.Info("autostart", "开机自动启动：" + (on ? "已打开" : "已关闭"));
                return true;
            }
            catch (Exception ex)
            {
                error = "设置开机启动失败：" + ex.Message;
                Logger.Warn("autostart", error);
                return false;
            }
        }
    }

    public sealed class AppSettings
    {
        public const int DEFAULT_PORT = 8765;
        public const string APP_VERSION = "1.00";

        public static readonly HashSet<string> EditableKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "scan_interval", "ai_enabled", "ai_model", "ai_effort", "include_self", "paused", "rule_accept",
            "candidate", "offline_accept", "screen_guard", "keep_bottom", "link_images", "find_uin", "qq_pic_dir",
            "ai_backend", "ai_fallback_1", "ai_fallback_2", "ai_fallback_refusal",
            "auto_purge_days", "auto_update_mode", "skip_update_version",
            "nai_mode", "nai_provider", "nai_token", "takoma_code", "nai_model", "nai_width", "nai_height",
            "nai_negative", "nai_steps", "nai_scale", "nai_sampler", "nai_noise", "nai_uc_preset", "nai_quality",
            "nai_quality_preset", "nai_uc", "nai_extra", "nai_seed", "nai_cfg_rescale", "nai_variety", "nai_decrisp",
            "nai_transparent", "nai_prefix", "nai_suffix", "nai_conv_weight", "nai_strip_lora", "nai_auto_text",
            "nai_edit_mode", "nai_edit_character", "nai_edit_style", "nai_edit_filters", "nai_edit_fallback",
            "nai_auto_interval", "nai_auto_per_hour", "nai_auto_per_day", "nai_auto_user_window", "nai_auto_user_limit",
            "api_preset", "api_base", "api_key", "api_model", "api_extra", "api_timeout",
            "ai_batch", "ai_wait", "ai_daily_limit", "ai_vision", "codex_model", "codex_effort", "agy_model", "dsh_model", "dsh_effort"
        };

        private static readonly List<Dictionary<string, object>> EditCategories = BuildEditCategories();

        private static List<Dictionary<string, object>> BuildEditCategories()
        {
            var defs = new HashSet<string>(new string[] { "identity", "hair", "eyes", "face", "body", "skin", "traits", "outfit", "accessory", "exposure" });
            string[][] items = new string[][] {
                new string[] { "identity", "角色特征", "原角色名、作品、别名、身份、角色扮演设定、变体" },
                new string[] { "hair", "发型发色", "头发长度、发色、发型、刘海、额发、挑染、发辫" },
                new string[] { "eyes", "瞳色眼型", "瞳色、虹膜瞳孔形状、异色瞳、眼型、睫毛，不含睁闭眼和视线" },
                new string[] { "face", "面部妆容", "脸型五官、眉毛、妆容、痣雀斑和脸部标记" },
                new string[] { "body", "身材与体型", "身高、年龄外观、体型、身材比例" },
                new string[] { "traits", "种族特征", "种族、特殊耳朵、角、尾巴、翅膀等非人特征" },
                new string[] { "outfit", "服装", "所穿衣裤鞋袜、制服套装、材质款式、配色、手套、盔甲" },
                new string[] { "accessory", "配饰", "眼镜、帽子、首饰、发饰和其他穿戴物" },
                new string[] { "framing", "构图", "构图、镜头、视角、景别" },
                new string[] { "expression", "表情", "表情、睁闭眼、眼泪、视线方向" },
                new string[] { "action", "动作", "主角动作和姿势，不包括同伴联动标签" },
                new string[] { "state", "身体状态", "身体的临时状态，例如汗水、淋湿、受伤" },
                new string[] { "skin", "肤色与标记", "肤色、晒痕、身体纹身、伤疤、胎记" },
                new string[] { "exposure", "穿着状态", "衣着开合、露肤、破损、穿着方式" },
                new string[] { "lighting", "光影与色调", "光源方向、光照、色调、阴影、明暗和滤镜" }
            };
            var list = new List<Dictionary<string, object>>();
            for (int i = 0; i < items.Length; i++)
            {
                var d = new Dictionary<string, object>();
                d["key"] = items[i][0];
                d["name"] = items[i][1];
                d["hint"] = items[i][2];
                d["default"] = defs.Contains(items[i][0]);
                list.Add(d);
            }
            return list;
        }

        private readonly object _lock = new object();
        private readonly string _path;
        private readonly Dictionary<string, object> _data;
        private bool _canSave = true;

        public AppSettings(string path)
        {
            _path = path;
            _data = CreateDefaults();
            var loaded = LoadSafe();
            bool needSave = (loaded == null);
            if (loaded != null)
            {
                foreach (var kv in loaded)
                    _data[kv.Key] = kv.Value;
                if (!loaded.ContainsKey("ai_backend"))
                {
                    _data["ai_backend"] = JsonUtil.GetBool(loaded, "ai_enabled", false) ? "claude_code" : "none";
                    needSave = true;
                }
            }
            if (_canSave && needSave) Save();
        }

        private static Dictionary<string, object> CreateDefaults()
        {
            var d = new Dictionary<string, object>(StringComparer.Ordinal);
            d["scan_interval"] = 3;
            d["ai_enabled"] = false;
            d["ai_backend"] = "none";
            d["ai_fallback_1"] = "";
            d["ai_fallback_2"] = "";
            d["ai_fallback_refusal"] = true;
            d["ai_model"] = "claude-opus-5-6";
            d["codex_model"] = "";
            d["codex_effort"] = "low";
            d["agy_model"] = "";
            d["qq_exe"] = "";
            d["dsh_model"] = "";
            d["dsh_effort"] = "low";
            d["api_preset"] = "";
            d["api_base"] = "";
            d["api_key"] = "";
            d["api_model"] = "";
            d["api_extra"] = "";
            d["api_timeout"] = 180;
            d["ai_effort"] = "low";
            d["ai_batch"] = 6;
            d["ai_wait"] = 300;
            d["ai_daily_limit"] = 200;
            d["ai_vision"] = false;
            d["ai_vision_since"] = 0;
            d["include_self"] = true;
            d["find_uin"] = true;
            d["rule_accept"] = 60;
            d["candidate"] = 25;
            d["offline_accept"] = 50;
            d["port"] = DEFAULT_PORT;
            d["paused"] = false;
            d["takoma_browser"] = "";
            d["keep_bottom"] = true;
            d["screen_guard"] = "auto";
            d["link_images"] = true;
            d["qq_pic_dir"] = "";
            d["auto_purge_days"] = 30;
            d["auto_update_mode"] = "silent";
            d["skip_update_version"] = "";
            d["update_github_repo"] = "kokomichanchan/Kokomi-Prompt-Collector";
            d["update_gitee_repo"] = "kokomichan/Kokomi-Prompt-Collector";
            d["nai_mode"] = "off";
            d["nai_provider"] = "nai";
            d["nai_token"] = "";
            d["takoma_code"] = "";
            d["nai_model"] = "nai-diffusion-4-5-full";
            d["nai_width"] = 832;
            d["nai_height"] = 1216;
            d["nai_negative"] = "";
            d["nai_steps"] = 23;
            d["nai_scale"] = 5;
            d["nai_sampler"] = "k_euler_ancestral";
            d["nai_noise"] = "karras";
            d["nai_uc_preset"] = 0;
            d["nai_quality"] = true;
            d["nai_extra"] = "";
            d["nai_quality_preset"] = "standard";
            d["nai_uc"] = "heavy";
            d["nai_seed"] = "";
            d["nai_cfg_rescale"] = 0;
            d["nai_variety"] = false;
            d["nai_decrisp"] = false;
            d["nai_transparent"] = false;
            d["nai_prefix"] = "";
            d["nai_suffix"] = "";
            d["nai_edit_mode"] = "off";
            d["nai_edit_character"] = "";
            d["nai_edit_style"] = "";
            d["nai_edit_filters"] = new List<string> { "identity", "hair", "eyes", "face", "body", "skin", "traits", "outfit", "accessory", "exposure" };
            d["nai_edit_fallback"] = "stop";
            d["nai_conv_weight"] = true;
            d["nai_strip_lora"] = true;
            d["nai_auto_text"] = true;
            d["nai_auto_interval"] = 120;
            d["nai_auto_per_hour"] = 20;
            d["nai_auto_per_day"] = 100;
            d["nai_auto_user_window"] = 120;
            d["nai_auto_user_limit"] = 3;
            d["nai_auto_since"] = 0;
            d["nai_defaults_v"] = 2;
            d["link_version"] = 2;
            return d;
        }

        private Dictionary<string, object> LoadSafe()
        {
            if (File.Exists(_path))
            {
                Exception ioErr = null;
                for (int i = 0; i < 4; i++)
                {
                    try
                    {
                        string text = File.ReadAllText(_path, Encoding.UTF8);
                        var parsed = JsonUtil.ParseDict(text);
                        if (parsed != null) return parsed;
                        ioErr = null;
                        break;
                    }
                    catch (IOException ex)
                    {
                        ioErr = ex;
                        Thread.Sleep(80 * (i + 1));
                    }
                    catch
                    {
                        ioErr = null;
                        break;
                    }
                }
                if (ioErr != null)
                {
                    _canSave = false;
                    Logger.Error("settings", "设置文件暂时读不到，本次不回写：" + ioErr.Message);
                    return null;
                }
            }
            string[] cands = new string[] { _path + ".tmp", _path + ".bak" };
            for (int i = 0; i < cands.Length; i++)
            {
                if (!File.Exists(cands[i])) continue;
                try
                {
                    var parsed = JsonUtil.ParseDict(File.ReadAllText(cands[i], Encoding.UTF8));
                    if (parsed != null) return parsed;
                }
                catch { }
            }
            return null;
        }

        public static int ReadSavedPort(string path)
        {
            try
            {
                if (!File.Exists(path)) return DEFAULT_PORT;
                var d = JsonUtil.ParseDict(File.ReadAllText(path, Encoding.UTF8));
                int p = JsonUtil.GetInt(d, "port", DEFAULT_PORT);
                return p > 0 && p < 65536 ? p : DEFAULT_PORT;
            }
            catch
            {
                return DEFAULT_PORT;
            }
        }

        public void Save()
        {
            if (!_canSave) return;
            lock (_lock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string tmp = _path + ".tmp";
                    string bak = _path + ".bak";
                    string json = JsonUtil.Serialize(_data);
                    File.WriteAllText(tmp, json, new UTF8Encoding(false));
                    if (File.Exists(_path))
                    {
                        try { File.Copy(_path, bak, true); } catch { }
                    }
                    for (int i = 0; i < 8; i++)
                    {
                        try
                        {
                            if (File.Exists(_path)) File.Delete(_path);
                            File.Move(tmp, _path);
                            return;
                        }
                        catch
                        {
                            Thread.Sleep(50 + i * 40);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("settings", "保存设置失败：" + ex.Message);
                }
            }
        }

        public object Get(string key)
        {
            lock (_lock)
            {
                object v;
                return _data.TryGetValue(key, out v) ? v : null;
            }
        }

        public string GetStr(string key, string defVal) { lock (_lock) { return JsonUtil.GetStr(_data, key, defVal); } }
        public int GetInt(string key, int defVal) { lock (_lock) { return JsonUtil.GetInt(_data, key, defVal); } }
        public double GetDouble(string key, double defVal) { lock (_lock) { return JsonUtil.GetDouble(_data, key, defVal); } }
        public bool GetBool(string key, bool defVal) { lock (_lock) { return JsonUtil.GetBool(_data, key, defVal); } }

        public void Set(string key, object value)
        {
            lock (_lock)
            {
                _data[key] = value;
            }
        }

        public Dictionary<string, object> PublicCopy()
        {
            lock (_lock)
            {
                var d = new Dictionary<string, object>(_data, StringComparer.Ordinal);
                d["edit_categories"] = EditCategories;
                string key = JsonUtil.GetStr(d, "api_key", "");
                d.Remove("api_key");
                d["api_key_set"] = !string.IsNullOrEmpty(key);
                d["api_key_hint"] = key.Length > 10 ? (key.Substring(0, 3) + "…" + key.Substring(key.Length - 4)) : (!string.IsNullOrEmpty(key) ? "已保存" : "");
                string nk = JsonUtil.GetStr(d, "nai_token", "");
                d.Remove("nai_token");
                d["nai_token_set"] = !string.IsNullOrEmpty(nk);
                d["nai_token_hint"] = nk.Length > 12 ? (nk.Substring(0, 4) + "…" + nk.Substring(nk.Length - 4)) : (!string.IsNullOrEmpty(nk) ? "已保存" : "");
                string tc = JsonUtil.GetStr(d, "takoma_code", "");
                d.Remove("takoma_code");
                d["takoma_code_set"] = !string.IsNullOrEmpty(tc);
                d["takoma_code_hint"] = tc.Length >= 16 ? (tc.Substring(0, 4) + "-…-" + tc.Substring(tc.Length - 4)) : (!string.IsNullOrEmpty(tc) ? "已保存" : "");
                return d;
            }
        }

        public string ApplyUpdate(Dictionary<string, object> patch)
        {
            if (patch == null) return null;
            lock (_lock)
            {
                if (JsonUtil.GetBool(patch, "api_key_clear", false)) _data["api_key"] = "";
                if (JsonUtil.GetBool(patch, "nai_token_clear", false)) _data["nai_token"] = "";
                if (JsonUtil.GetBool(patch, "takoma_code_clear", false)) _data["takoma_code"] = "";

                foreach (var kv in patch)
                {
                    string k = kv.Key;
                    if (!EditableKeys.Contains(k)) continue;
                    object v = kv.Value;
                    if (k == "api_key" || k == "nai_token" || k == "takoma_code")
                    {
                        string sv = v == null ? "" : v.ToString().Trim();
                        if (string.IsNullOrEmpty(sv)) continue;
                        if (k == "takoma_code")
                        {
                            string norm = NormalizeTakomaCode(sv);
                            if (string.IsNullOrEmpty(norm))
                                return "Takoma 登录码格式不对，应该是 XXXX-XXXX-XXXX-XXXX（16 位字母数字）";
                            v = norm;
                        }
                    }
                    else if (k == "screen_guard")
                    {
                        string sv = v == null ? "auto" : v.ToString();
                        if (v is bool) v = ((bool)v) ? "auto" : "off";
                        else if (sv != "auto" && sv != "black" && sv != "off") v = "auto";
                    }
                    else if (k == "ai_batch")
                    {
                        int n = JsonUtil.GetInt(patch, k, 6);
                        v = Math.Max(1, Math.Min(50, n));
                    }
                    else if (k == "ai_wait")
                    {
                        int n = (int)Math.Round(JsonUtil.GetDouble(patch, k, 300));
                        v = Math.Max(0, Math.Min(7200, n));
                    }
                    else if (k == "ai_daily_limit" || k == "nai_auto_per_day")
                    {
                        int n = JsonUtil.GetInt(patch, k, 0);
                        v = Math.Max(0, Math.Min(10000, n));
                    }
                    else if (k == "auto_purge_days")
                    {
                        int n = JsonUtil.GetInt(patch, k, 30);
                        v = Math.Max(0, Math.Min(365, n));
                    }
                    else if (k == "auto_update_mode")
                    {
                        string sv = v == null ? "notify" : v.ToString();
                        v = (sv == "silent" || sv == "notify" || sv == "off") ? sv : "notify";
                    }
                    else if (k == "skip_update_version")
                    {
                        string sv = v == null ? "" : v.ToString().Trim();
                        v = sv.Length > 32 ? sv.Substring(0, 32) : sv;
                    }
                    else if (k.StartsWith("api_") && v is string)
                    {
                        v = ((string)v).Trim();
                    }
                    _data[k] = v;
                }
                if (patch.ContainsKey("ai_backend"))
                    _data["ai_enabled"] = JsonUtil.GetStr(_data, "ai_backend", "none") != "none";
            }
            Save();
            return null;
        }

        private static readonly Regex TakomaCleanRe = new Regex(@"[^A-Za-z0-9]", RegexOptions.Compiled);
        private static readonly Regex TakomaValidRe = new Regex(@"^[A-HJ-NP-Z2-9]{16}$", RegexOptions.Compiled);

        public static string NormalizeTakomaCode(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            string v = value.Trim();
            if (v.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                v = v.Substring(7).Trim();
            v = TakomaCleanRe.Replace(v, "").ToUpperInvariant();
            if (!TakomaValidRe.IsMatch(v)) return "";
            return v.Substring(0, 4) + "-" + v.Substring(4, 4) + "-" + v.Substring(8, 4) + "-" + v.Substring(12, 4);
        }
    }
}
