"""扣扣米提示词收集器 主程序：采集线程 + AI 判别线程 + 本地网页服务。"""
import json
import logging
from logging.handlers import RotatingFileHandler
import os
import re
import shutil
import sys
import threading
import time
import urllib.request
import webbrowser

_CUR_DIR = os.path.dirname(os.path.abspath(__file__))
if _CUR_DIR not in sys.path:
    sys.path.insert(0, _CUR_DIR)
import paths  # noqa: E402

# 独立 .exe 模式下的短命内部子进程入口（在建 data/、开日志、抢单实例锁之前立即分流）
if __name__ == "__main__" and len(sys.argv) >= 2:
    if sys.argv[1] == "--probe-qq" and len(sys.argv) >= 3:
        import qqcache
        qqcache._probe_qq_cli(sys.argv[2:])
        sys.exit(0)
    if sys.argv[1] in ("--hidewin-launch", "--hidewin-guard") and len(sys.argv) == 4:
        import hidewin
        hidewin._cli(sys.argv[1:])
        sys.exit(0)

APP_DIR = paths.res_dir()
ROOT = paths.app_root()


def _arg(name, default=None):
    """开发测试用：--data 目录、--port 端口、--no-collect 不采集、--no-guard 不开息屏守护。"""
    if name in sys.argv:
        i = sys.argv.index(name)
        return sys.argv[i + 1] if i + 1 < len(sys.argv) else default
    return default


DATA_DIR = os.path.abspath(_arg("--data") or os.path.join(ROOT, "data"))
os.makedirs(DATA_DIR, exist_ok=True)
_migrated_layout = paths.migrate_data_layout(DATA_DIR)
if sys.stderr is None:  # 开机启动直接走 pythonw.exe 时没有标准错误，落到 运行日志/错误输出.txt
    try:
        os.makedirs(paths.logs_dir(DATA_DIR), exist_ok=True)
        sys.stderr = open(paths.error_log_file(DATA_DIR), "a", encoding="utf-8")
    except OSError:
        pass

def _log_handler(path):
    """正式运行使用按 2MB 轮转的日志；单元测试打桩 logging.FileHandler 时自动走测试桩。"""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    if isinstance(logging.FileHandler, type):
        return RotatingFileHandler(path, maxBytes=2 * 1024 * 1024, backupCount=2, encoding="utf-8")
    return logging.FileHandler(path, encoding="utf-8")


logging.basicConfig(
    level=logging.INFO,
    format="%(asctime)s [%(name)s] %(levelname)s %(message)s",
    handlers=[_log_handler(paths.log_file(DATA_DIR))]
    + ([logging.StreamHandler(sys.stdout)] if sys.stdout and sys.stdout.isatty() else []),
)
log = logging.getLogger("main")
if _migrated_layout:
    log.info("已自动整理 data 目录结构：%s", "、".join(_migrated_layout))
logging.getLogger("comtypes").setLevel(logging.WARNING)

from store import Store, missing_card_fields, text_hash  # noqa: E402
from detector import CAT, analyze  # noqa: E402
from ai import AIRouter  # noqa: E402
from imagelink import ASK_RE, is_ask  # noqa: E402
from promptedit import DEFAULT_FILTERS  # noqa: E402

# 限额、登录失效、网络超时等临时错误：进入冷却等待恢复，不消耗每条消息的 3 次重试配额
_TEMP_AI_ERR = re.compile(
    r"(?:hit your .+?limit|rate.?limit|quota|too many requests|\b429\b|"
    r"failed to authenticate|unauthorized|not logged in|token.{0,12}expired|\b401\b|\b403\b|"
    r"failed to refresh oauth|another claude code process is refreshing|usually transient|retry in a minute|"
    r"timed? ?out|timeout|connection|connect|network|temporarily|unavailable|overloaded|\b50[234]\b|"
    r"额度|限额|上限|登录|认证|超时|连接失败|网络)", re.I)


# 登录失效/Token 过期：立即停止后台循环空撞，顶栏醒目提醒用户重新登录或切换模型
_AUTH_AI_ERR = re.compile(
    r"(?:failed to authenticate|oauth.{0,24}expired|token.{0,16}expired|not logged in|"
    r"unauthorized|invalid[_ ]api[_ ]key|authentication[_ ]error|login.{0,12}expired|\b401\b|"
    r"登录.{0,6}(?:过期|失效)|未登录|认证失败)", re.I)


def is_auth_ai_error(err):
    if getattr(err, "status", None) == 401:
        return True
    return bool(_AUTH_AI_ERR.search(str(err or "")))


def is_temp_ai_error(err):
    if isinstance(err, (TimeoutError, ConnectionError, OSError)):
        return True
    status = getattr(err, "status", None)
    if status in (401, 403, 408, 429, 500, 502, 503, 504):
        return True
    return bool(_TEMP_AI_ERR.search(str(err or "")))

DEFAULTS = {
    "scan_interval": 3,        # 秒
    "ai_enabled": False,       # 旧版开关，保留兼容
    "ai_backend": "none",      # none / claude_code / codex / antigravity / dsh / openai
    "ai_fallback_1": "",       # 主 AI 失败/额度用完/登录过期时自动切到第 1 补位（空 = 不启用）
    "ai_fallback_2": "",       # 第 1 补位也不可用时切到第 2 补位（空 = 不启用）
    "ai_fallback_refusal": True,  # 主 AI 触发内容安全拒答（判断/换角色）时，是否单条交给补位尝试（不冷却主 AI）
    "ai_model": "claude-opus-5-6",  # Claude Code 用的模型
    "codex_model": "",  # Codex 用的模型，空 = Codex 自己的默认
    "codex_effort": "low",
    "agy_model": "",  # Antigravity CLI 用的模型，空 = 它自己的默认
    "qq_exe": "",              # QQ 装在哪（自动记住，快捷打开时用）
    "dsh_model": "",  # dsh（DeepSeek Harness）用的模型，空 = deepseek-flash
    "dsh_effort": "low",       # off / low / high / max
    "api_preset": "",          # 以下是「OpenAI 兼容接口」的配置
    "api_base": "",
    "api_key": "",
    "api_model": "",
    "api_extra": "",
    "api_timeout": 180,
    "ai_effort": "low",
    "ai_batch": 6,
    "ai_wait": 300,            # 秒（默认 5 分钟）：第一条候选最多等这么久，就和攒着的一起问 AI（规则能确定的提示词照样马上显示）
    "ai_daily_limit": 200,     # 每天自动调用 AI 上限（次），0 = 不限；超过后退回离线规则判断，次日 0 点恢复
    "ai_vision": False,        # 让 AI 看图核对配图：明显不是这段提示词出的就不放进卡片
    "ai_vision_since": 0,      # 打开看图的时间：只管这之后收到的
    "include_self": True,      # 自己发的提示词也收
    "find_uin": True,         # 自动查发提示词的群友的 QQ 号（第一次见到的名字点一下头像看资料卡）
    "rule_accept": 60,         # 规则分 >= 这个直接认定是提示词
    "candidate": 25,           # 规则分 >= 这个交给 AI 复核
    "offline_accept": 50,      # 没有 AI 时的认定线
    "port": 8765,
    "paused": False,
    "takoma_browser": "",      # 上次找到 Takoma 的浏览器（左上角 Takoma 按钮没找到已开的页面时，用它新开）
    "keep_bottom": True,       # QQ 聊天窗口定住不动时，自动滚到最新消息
    "screen_guard": "auto",    # 息屏守护：auto 自动判断（QQ 扛得住就真的关屏，扛不住才盖黑屏）/ black 总是盖黑屏 / off 关闭
    "link_images": True,       # 给提示词关联群友前面发的图，并存下来
    "qq_pic_dir": "",          # QQ 图片缓存文件夹（留空自动找）
    "auto_purge_days": 30,     # 自动定期清理多少天前的普通聊天（0 = 关闭；只删闲聊，绝不删提示词/收藏/手动判定）
    "auto_update_mode": "silent",  # silent = 后台空闲时自动静默更新 / notify = 仅提醒 / off = 关闭自动检查
    "skip_update_version": "",     # 用户点「跳过此版本」时记录的版本号，该版本不再主动弹窗或静默覆盖
    "update_github_repo": "kokomichanchan/Kokomi-Prompt-Collector",
    "update_gitee_repo": "kokomichan/Kokomi-Prompt-Collector",
    "nai_mode": "off",         # NovelAI 预览图：off 关闭 / manual 手动点按钮 / auto 收到提示词就生成
    "nai_provider": "nai",     # 生图服务商：nai = NovelAI 官方，takoma = Takoma（NovelAI 中转）
    "nai_token": "",           # NovelAI 永久 API Token（pst-...），只存本机
    "takoma_code": "",         # Takoma 登录码（XXXX-XXXX-XXXX-XXXX），只存本机
    "nai_model": "nai-diffusion-4-5-full",
    "nai_width": 832, "nai_height": 1216, "nai_negative": "",
    "nai_steps": 23, "nai_scale": 5, "nai_sampler": "k_euler_ancestral", "nai_noise": "karras",
    "nai_uc_preset": 0, "nai_quality": True, "nai_extra": "",
    "nai_quality_preset": "standard",   # V5 质量词：standard / light / none
    "nai_uc": "heavy",                  # V5 负面预设：heavy / light / humanFocus / furryFocus / none（Turbo 固定 heavy）
    "nai_seed": "",            # 种子：空 = 每次随机；填数字 = 每次都用它
    "nai_cfg_rescale": 0,      # 提示词引导重缩放（Prompt Guidance Rescale）0～1
    "nai_variety": False,      # Variety+（V3 / V4 / V4.5）
    "nai_decrisp": False,      # Decrisper（V3 / V4 / V4.5）
    "nai_transparent": False,  # 透明背景（V5）
    "nai_prefix": "", "nai_suffix": "",   # 每次加在正向提示词前面 / 后面的词（比如画师串、风格词）
    "nai_edit_mode": "off",    # off / character / style / both，仅在生图时启用
    "nai_edit_character": "", "nai_edit_style": "",
    "nai_edit_filters": DEFAULT_FILTERS,
    "nai_edit_fallback": "stop",  # stop / keep_style / raw：换角色失败（含 AI 拒答）时的处理方式
    "nai_conv_weight": True,   # SD 权重 (tag:1.2) 换成 NovelAI 写法 1.2::tag::
    "nai_strip_lora": True,    # 去掉 <lora:...> 这类 NovelAI 用不了的标签
    "nai_auto_text": True,     # V5：引号里的文字自动补成 teXt: 文字块
    "nai_auto_interval": 120,  # 自动模式：两张之间至少隔多少秒
    "nai_auto_per_hour": 20,   # 自动模式：每小时最多几张
    "nai_auto_per_day": 100,   # 自动模式：每天最多几张（0 = 不限，超过后可手动生成，次日 0 点恢复）
    "nai_auto_user_window": 120,  # 自动模式：同一 QQ 用户防刷屏统计窗口（秒，默认 2 分钟）
    "nai_auto_user_limit": 3,     # 自动模式：同一 QQ 用户在窗口内最多自动生图几张（0 = 不限；超出仍收录，可手动生成）
    "nai_auto_since": 0,       # 打开自动模式的时间：只给这之后收到的提示词生成
}
SETTINGS_FILE = os.path.join(DATA_DIR, "设置.json")


class Settings(dict):
    def __init__(self, path=None):
        super().__init__(DEFAULTS)
        self._path = path or SETTINGS_FILE
        self._lock = threading.RLock()
        self._can_save = True
        saved = self._load_safe()
        if saved is not None:
            self.update(saved)
            from screenguard import mode_of
            self["screen_guard"] = mode_of(self.get("screen_guard"))     # 以前是开关，现在三选一
            self.pop("min_warn", None)   # 以前的「窗口被最小化时弹通知」，已经去掉了
            if "ai_backend" not in saved:  # 旧版设置文件：按原来的开关迁移
                self["ai_backend"] = "claude_code" if saved.get("ai_enabled", False) else "none"
            if self.get("nai_defaults_v") != 2:  # 步数默认值从 28 改成 23；没改过默认值的跟着改
                if self.get("nai_steps") == 28:
                    self["nai_steps"] = 23
                self.pop("nai_follow_size", None)
                self["nai_defaults_v"] = 2
        if self._can_save:
            self.save()

    def _load_safe(self):
        """依次尝试正式文件、.tmp、.bak；读不了（被占用）时本次不回写，防止空配置覆盖。"""
        p = self._path
        if os.path.exists(p):
            io_err = None
            for attempt in range(4):
                try:
                    with open(p, encoding="utf-8") as f:
                        return json.load(f)
                except OSError as e:
                    io_err = e
                    time.sleep(0.08 * (attempt + 1))
                except Exception as e:
                    log.warning("设置文件损坏，尝试从备份恢复：%s", e)
                    io_err = None
                    break
            if io_err is not None:
                self._can_save = False
                log.error("设置文件暂时读不到（可能被占用），本次运行不覆盖写入：%s", io_err)
                return None
        for cand in (p + ".tmp", p + ".bak"):
            if not os.path.exists(cand):
                continue
            try:
                with open(cand, encoding="utf-8") as f:
                    data = json.load(f)
                if isinstance(data, dict):
                    log.warning("已从 %s 恢复设置文件", os.path.basename(cand))
                    return data
            except Exception:
                continue
        return None

    def save(self):
        """先写 .tmp 刷盘 → 留 .bak → 原子替换，断电或杀软占用不会写坏设置文件。"""
        if not self._can_save:
            return
        with self._lock:
            p = self._path
            tmp = p + ".tmp"
            bak = p + ".bak"
            text = json.dumps(dict(self), ensure_ascii=False, indent=2)
            with open(tmp, "w", encoding="utf-8") as f:
                f.write(text)
                f.flush()
                os.fsync(f.fileno())
            if os.path.exists(p):
                try:
                    shutil.copy2(p, bak)
                except OSError:
                    pass
            last_err = None
            for i in range(8):
                try:
                    os.replace(tmp, p)
                    return
                except OSError as e:
                    last_err = e
                    time.sleep(0.05 + i * 0.04)
            log.error("原子保存设置文件失败（新内容保留在 .tmp）：%s", last_err)


class App:
    def __init__(self):
        self.settings = Settings()
        self.store = Store(os.path.join(DATA_DIR, "prompts.db"))
        self.ai = AIRouter(self.settings, DATA_DIR)
        self.ai.recorder = self.store.record_ai_call     # 每次调用 AI 都记下用量（设置 → AI 用量）
        self.ai_flush = False      # 待定页「现在就判断」：不等攒够，马上送
        try:
            n = self.store.backfill_nai_calls(paths.log_file(DATA_DIR))
            if n:
                log.info("补上了 %d 次以前的预览图出图记录", n)
        except Exception:
            log.exception("补出图记录失败")
        try:
            n = self.store.backfill_ai_calls(paths.log_file(DATA_DIR))
            if n:
                log.info("从运行日志里补上了 %d 次以前的 AI 调用记录（没有 token 数）", n)
        except Exception:
            log.exception("补 AI 调用记录失败")
        from collector import Collector
        self.collector = Collector(self.store, self.on_message, self.settings)
        from hidewin import Hider
        self.hider = Hider(DATA_DIR)       # 把 QQ 群窗口藏到屏幕外 / 放回来
        from flash import flash
        self.flash = flash                 # 在窗口四周闪一圈边框，好找是哪个
        self.hider.on_back = flash
        from qqopen import QQOpener
        import collector as collector_mod
        self.qq = QQOpener(self.settings, collector_mod.qq_mains)      # 用「挡住也刷新」的方式打开 QQ
        collector_mod.on_qq_exe = self.qq.remember
        from screenguard import ScreenGuard
        st = self.collector.status      # 有普通方式打开的 QQ：关屏会停，要盖黑屏
        self.guard = ScreenGuard(self.settings, lambda: bool(st["qq_running"] and not st["keeps_drawing"]))
        from whois import Whois
        self.whois = Whois(self.store, self.settings, self.guard)      # 认出发提示词的人的 QQ 号
        self.collector.after_scan = self.whois.step
        from nai import NovelAI
        self.nai = NovelAI(self.settings, DATA_DIR)
        self.store.recover_previews()
        try:
            self.migrate_previews()
        except Exception:
            log.exception("整理旧版生成图目录失败（不影响使用）")
        from qqcache import QQImageCache
        from imagelink import ImageLinker
        self.cache = QQImageCache(self.settings)
        self.linker = ImageLinker(self.store, self.cache, DATA_DIR)
        from imgcheck import ImageChecker
        self.imgcheck = ImageChecker(self.store, self.linker, self.ai, self.settings)
        if self.settings.get("link_version") != 2:
            # 配图改成了顺着引用找：已有的提示词重新配一遍
            with self.store.lock:
                self.store.db.execute("UPDATE messages SET src=NULL, src_state=NULL WHERE is_prompt=1")
                self.store.db.commit()
            self.settings["link_version"] = 2
            self.settings.save()
        self.stop_flag = False
        self.started = time.time()
        self._actual_port = int(self.settings.get("port", 8765))
        self._raw_preview_keys = set()     # 仅本次跳过「角色与画风」、直接按原提示词生图的卡片 text_hash
        from updater import Updater
        self.updater = Updater(ROOT, DATA_DIR, self.settings,
                               is_busy_fn=self._is_busy_for_update,
                               on_restart_fn=self._request_restart_for_update)

    def _is_busy_for_update(self):
        """静默更新只在 AI / NAI 都不忙且无排队手动生图时执行，绝不打断出图或判断。"""
        if self.nai.status.get("busy") or self.ai.status.get("busy"):
            return True
        try:
            with self.store.lock:
                q = self.store.db.execute("SELECT 1 FROM messages WHERE nai_state IN ('queued','running') LIMIT 1").fetchone()
                if q:
                    return True
        except Exception:
            pass
        return False

    def _request_restart_for_update(self):
        """静默更新守护进程已拉起：平滑释放端口、放回藏起的窗口、关闭数据库并退出。"""
        def _quit():
            try:
                self.shutdown()
            finally:
                os._exit(0)
        threading.Timer(0.6, _quit).start()

    def maybe_auto_purge(self, now=None):
        """按设置定期清理旧普通聊天（最多每 24 小时执行一次，只在空闲时执行，只删闲聊绝不删提示词/收藏）。"""
        days = int(self.settings.get("auto_purge_days") or 0)
        if days <= 0 or self.nai.status.get("busy") or self.ai.status.get("busy"):
            return 0
        now = int(now if now is not None else time.time())
        last = int(self.store.get_meta("last_auto_purge_at") or 0)
        if last and now - last < 86400:
            return 0
        try:
            deleted = self.store.purge_chatter(days)
            self.store.set_meta("last_auto_purge_at", str(now))
            if deleted:
                log.info("自动定期清理：%d 天前的普通聊天已删除 %d 条（当前库 %.1f MB）",
                         days, deleted, self.store.db_size() / 1048576)
            return deleted
        except Exception:
            log.exception("自动清理普通聊天失败")
            return 0

    def maintenance_loop(self):
        """后台低频维护线程：检查/静默应用新版 + 定期自动清理旧普通聊天。"""
        for _ in range(30):
            if self.stop_flag:
                return
            time.sleep(1)
        next_update_check = 0
        next_purge_check = time.time() + 90
        while not self.stop_flag:
            now = time.time()
            try:
                mode = self.updater.mode()
                if mode != "off" and now >= next_update_check and not self.updater.busy:
                    info = self.updater.check_now()
                    ok = bool(info and info.get("ok") and not info.get("check_error"))
                    next_update_check = now + (12 * 3600 if ok else 1800)
                    skip_ver = str(self.settings.get("skip_update_version") or "").strip()
                    if ok and info.get("newer") and info.get("latest") != skip_ver and mode == "silent" and not self.updater.is_dev_repo:
                        self.updater.start_install(silent=True, port=self._actual_port)
            except Exception:
                log.exception("检查更新线程出错")
                next_update_check = now + 1800
            try:
                if now >= next_purge_check:
                    self.maybe_auto_purge(now)
                    next_purge_check = now + 6 * 3600
            except Exception:
                log.exception("自动清理线程出错")
                next_purge_check = now + 3600
            for _ in range(30):
                if self.stop_flag:
                    return
                time.sleep(1)

    # ------------------------------------------------ 把 QQ 群窗口藏起来
    def hide_state(self):
        return {"items": list(self.hider.items), "can": any(w.keeps for w in list(self.collector.windows.values())),
                "qq_busy": self.qq.busy}

    def qq_state(self):
        """off = 没开 QQ；std = 标准 QQ（被挡住就读不到）；ok = 「挡住也刷新」的"""
        c = self.collector.status
        return "off" if not c.get("qq_running") else "ok" if c.get("keeps_drawing") else "std"

    def tray_warn(self):
        """托盘图标是否亮黄点：开着 QQ 且没有任何一个开了「挡住也刷新」时才显示；
        多开 QQ 时只要有一个是「挡住也刷新」的，托盘不亮黄点（网页顶栏监听按钮仍照常提示）。"""
        c = self.collector.status
        if not c.get("qq_running") or c.get("keeps_drawing"):
            return False
        if any(q.get("keeps") for q in (c.get("qqs") or [])):
            return False
        if (c.get("qq_count") or 0) > (c.get("std_qq") or 0):
            return False
        return True

    def hide_windows(self, on, hwnd=None):
        """on：藏到屏幕外；否则放回来。hwnd 填了只管这一个（QQ 主窗口也行）；不填是全部群窗口（主窗口不藏，不然不好用 QQ）；
        一个单独的群窗口都没开、只有主窗口时，就藏主窗口。"""
        if not on:
            return {"ok": True, "n": self.hider.show({hwnd} if hwnd else None)}
        chats = [w for w in list(self.collector.windows.values()) if w.last_ok]
        wins = [w for w in chats if w.hwnd == hwnd] if hwnd else ([w for w in chats if w.title != "QQ"] or chats)
        if not wins:
            return {"ok": False, "message": "没有能藏的 QQ 聊天窗口"}
        if wins and not any(w.keeps for w in wins):
            return {"ok": False, "message": "这是标准 QQ，藏起来就读不到了。先换成「挡住也刷新」的 QQ"}
        wins = [(w.hwnd, w.chat_name) for w in wins if w.keeps]
        if hwnd and wins and hwnd not in self.hider.items:
            self.flash(hwnd, times=2, on=0.28, off=0.12, wait=True)      # 只藏一个时先闪两下，看清是哪个（一次全藏不闪）
        return {"ok": True, "n": self.hider.hide(wins)}

    # ------------------------------------------------ 疑似群改名
    def renames(self):
        now = time.time()
        paused = bool(self.settings.get("paused"))
        reading = {w.chat_name for w in list(self.collector.windows.values())
                   if w.last_ok and (paused or now - w.last_ok < 30)}   # 挡住的、暂停时也算开着
        return self.store.rename_suggestions(reading)

    def decide_rename(self, old, new, merge):
        """用户在监听列表里选的：并过来，或者不是同一个群。只处理提示过的那几对。"""
        if not any(x["old"] == old and x["new"] == new for x in self.store.rename_suggestions()):
            return {"ok": False, "message": "这条提示已经处理过了"}
        if not merge:
            self.store.rename_ignore(old, new)
            log.info("不是改名，不合并：「%s」「%s」", old, new)
            return {"ok": True}
        moved, dup = self.store.merge_chats(old, new)
        for c in (old, new):      # 采集那边记的“见过哪些消息”重新从数据库读
            self.collector.seen.pop(c, None)
        log.info("群改名，已合并：「%s」→「%s」，并过来 %d 条，去掉重复 %d 条", old, new, moved, dup)
        return {"ok": True, "moved": moved, "dup": dup}

    def ai_daily_reached(self):
        lim = int(self.settings.get("ai_daily_limit") or 0)
        return lim > 0 and self.store.ai_today_count() >= lim

    def nai_daily_reached(self):
        lim = int(self.settings.get("nai_auto_per_day") or 0)
        return lim > 0 and self.store.nai_auto_today_count() >= lim

    # ------------------------------------------------ 新消息进来
    def on_message(self, m):
        score, cat, why = analyze(m.get("text", ""), m.get("kind"))
        # 上下文加分：正式引用求词（+20）＞ 纯 @ 刚求过词的群友（+12）＞ 仅 @ 群友且本身像提示词（+5）
        mentions = m.get("mentions") or []
        if score >= 10 and m.get("reply_text") and is_ask(m["reply_text"]):
            score = min(100, score + 20)
            why.append("回复了求词追问")
        elif score >= 10 and mentions and not m.get("reply_text"):
            if self.store.recent_ask_by(m["chat"], mentions, m.get("ts") or time.time(), within=900):
                score = min(100, score + 12)
                why.append("@了刚求词的群友")
            elif score >= 15:
                score = min(100, score + 5)
                why.append("@了群友")
        m["score"], m["rule_cat"] = score, cat
        s = self.settings
        if m.get("is_self") and not s.get("include_self", True):
            score = 0
        if score >= s["rule_accept"]:
            m.update(is_prompt=1, judged_by="rule", category=CAT, confidence=round(score / 100, 2))
        elif score >= s["candidate"]:
            m.update(is_prompt=None, judged_by="rule", category=CAT)
        else:
            m.update(is_prompt=0, judged_by="rule")
        if score >= s["candidate"]:
            use_ai = self.ai.available() and not self.ai_daily_reached()
            m["ai_state"] = "pending" if use_ai else "none"
            if not use_ai and score < s["rule_accept"]:
                self._offline_decide(m, score)
        rid = self.store.insert_message(m)
        if rid and (m.get("ai_state") == "pending" or (score >= s["candidate"] and self.ai_daily_reached())):
            same = self.store.find_judged_same_text(text_hash(m["text"]), rid)
            if same:  # 同一段内容之前判过了，直接复用
                self.store.update(rid, is_prompt=same["is_prompt"], judged_by=same["judged_by"], ai_state="done",
                                  category=CAT, title=same["title"], summary=same["summary"],
                                  tags=same["tags"], confidence=same["confidence"], images_local=same["images_local"])
        if rid and (m.get("is_prompt") == 1):
            log.info("捕获提示词 [%s] %s：%s", m["chat"], m.get("sender"), " ".join(m["text"].split())[:30])

    def _offline_decide(self, m, score):
        if score >= self.settings["offline_accept"]:
            m.update(is_prompt=1, category=CAT, confidence=round(score / 100, 2))
        else:
            m["is_prompt"] = 0

    # ------------------------------------------------ AI 线程
    def ai_loop(self):
        backoff_until, backoff_key = 0, None
        while not self.stop_flag:
            try:
                key = tuple(self.settings.get(k) for k in ("ai_backend", "ai_fallback_1", "ai_fallback_2", "ai_fallback_refusal",
                                                          "ai_model", "api_base", "api_model", "api_key", "api_extra",
                                                          "codex_model", "agy_model", "ai_effort", "codex_effort", "dsh_model", "dsh_effort"))
                if key != backoff_key:  # 换了模型/配置：不用再等上一次失败的冷却，也清除旧登录失效暂停
                    backoff_until, backoff_key = 0, key
                    self.ai.clear_auth_error()
                if self.ai.status.get("auth_error"):
                    if self.ai_flush:
                        self.ai.clear_auth_error()   # 用户手动点「现在就判断」：尝试恢复一次
                    else:
                        time.sleep(2)                # 登录已过期：不再每 15 分钟空撞 401，也不调看图核对
                        continue
                if time.time() < backoff_until:
                    time.sleep(1)
                    continue
                batch = max(1, min(50, int(self.settings.get("ai_batch") or 6)))
                pending = self.store.ai_pending(batch)
                if not pending:
                    if self.ai_daily_reached() or not self.imgcheck.step():     # 没有要判断的：没超日上限时看看有没有图要核对
                        time.sleep(2)
                    continue
                if self.ai_daily_reached() and not self.ai_flush:
                    for m in pending:  # 超过今日 AI 上限：退回离线规则判断，明日 0 点恢复
                        self._fallback(m, daily_limit=True)
                    continue
                # 攒够一批就马上送；不满一批时，最早那条等满 ai_wait 秒再一起送（省调用次数）。
                # 手动“重新判断”的老消息早就超过等待时间了，不用等。
                if len(pending) < batch and self.ai.available() and not self.ai_flush:
                    oldest = min(p.get("captured_at") or 0 for p in pending)
                    if time.time() - oldest < float(self.settings.get("ai_wait", 300) or 0):
                        if self.ai_daily_reached() or not self.imgcheck.step():
                            time.sleep(1)
                        continue
                if not self.ai.available():
                    for m in pending:  # AI 关了：按离线规则定
                        self._fallback(m)
                    continue
                self.ai.status["busy"] = len(pending)
                temp_err = False
                auth_err = False
                err_msg = ""
                try:
                    res = self.ai.classify(pending)
                    self.ai.status["last_ok"] = time.time()
                    self.ai.status["fails_in_row"] = 0
                    self.ai.status["last_error"] = ""
                    self.ai.status["auth_error"] = ""
                except Exception as e:
                    err_msg = str(e)[:240]
                    self.ai.status["last_error"] = str(e)[:300]
                    self.ai.status["fails_in_row"] += 1
                    auth_err = is_auth_ai_error(e)
                    temp_err = auth_err or is_temp_ai_error(e)
                    res = {}
                    if auth_err:
                        self.ai.status["auth_error"] = err_msg
                        log.warning("AI 登录已失效，暂停自动调用（请重新登录或切换模型）：%s", e)
                    else:
                        log.warning("AI 调用失败：%s", e)
                        backoff_until = time.time() + min(900, 20 * 2 ** self.ai.status["fails_in_row"])
                self.ai.status["busy"] = 0
                if self.ai_flush and (temp_err or self.store.ai_pending_count() <= len(pending)):
                    self.ai_flush = False      # “现在就判断”：排队的都送出去了（遇临时/登录错误先停下）
                if auth_err:
                    for m in pending:
                        self.store.update(m["id"], ai_error=f"AI 登录已过期，已暂停调用（请重新登录或切换模型）：{err_msg}")
                    continue
                if temp_err:
                    for m in pending:          # 记录临时原因，等恢复后自动重试并清除
                        self.store.update(m["id"], ai_error=f"暂时失败（将自动重试）：{err_msg}")
                    continue                   # 限额/网络超时不扣重试次数，恢复后自动继续
                for m in pending:
                    r = res.get(m["id"])
                    if r:
                        self._apply_ai(m, r)
                    else:
                        tries = (m.get("ai_tries") or 0) + 1
                        reason = err_msg or "AI 未返回该条结果（格式异常或漏答）"
                        if tries >= 3:
                            self._fallback(m, reason=reason)
                        else:
                            self.store.update(m["id"], ai_tries=tries, ai_error=f"第 {tries} 次失败（将重试）：{reason}")
            except Exception:
                log.exception("AI 线程出错")
                time.sleep(5)

    def _apply_ai(self, m, r):
        from imgcheck import keep_local_images
        with self.store.lock:
            cur = self.store.get(m["id"])
            if not cur or cur.get("kind") == "deleted":
                return
            fields = {"ai_state": "done", "ai_error": ""}
            accepted = cur["is_prompt"] == 1
            if cur.get("judged_by") != "user":
                accepted = r["is_prompt"]
                fields.update(category=CAT, judged_by="ai", is_prompt=int(accepted), confidence=None)
            if accepted:
                # 只补空白，不覆盖已有内容和等待 AI 期间的手动编辑。
                for key in missing_card_fields(cur):
                    if r.get(key):
                        fields[key] = r[key]
                if r.get("images_local"):
                    fields["images_local"] = 1
                if r.get("refused") and not (fields.get("title") or cur.get("title")):
                    fields["ai_error"] = "AI 拒答，已保留（未生成标题和概括）"
                keep_local_images(cur, fields)
            self.store.update(m["id"], **fields)
        if accepted:
            log.info("AI 复核后保留提示词 #%s", m["id"])

    def _fallback(self, m, daily_limit=False, reason=""):
        state = "none" if (daily_limit or not self.ai.available()) else "error"
        ai_err = ("今日 AI 自动判断已达上限，改用离线规则" if daily_limit
                  else (reason or "AI 连续判断失败，已改用离线规则") if state == "error" else "")
        with self.store.lock:
            cur = self.store.get(m["id"])
            if not cur or cur.get("kind") == "deleted":
                return
            fields = {"ai_state": state, "ai_error": ai_err}
            if cur.get("judged_by") != "user":
                self._offline_decide(fields, cur.get("score") or 0)
                fields["judged_by"] = "rule"
            self.store.update(m["id"], **fields)

    # ------------------------------------------------ 图片线程：盯缓存、对图、存图
    def image_loop(self):
        while not self.stop_flag:
            try:
                if self.settings.get("link_images", True):
                    self.linker.run_once()
            except Exception:
                log.exception("图片关联出错")
            for _ in range(30):
                if self.stop_flag:
                    break
                time.sleep(0.2)

    # ------------------------------------------------ NovelAI 预览图线程（一次只生成一张）
    def queue_preview(self, row_id, raw=False):
        raw_keys = self.__dict__.setdefault("_raw_preview_keys", set())
        with self.store.lock:
            r = self.store.db.execute("SELECT text_hash FROM messages WHERE id=?", (row_id,)).fetchone()
            if r and r[0]:
                if raw:
                    raw_keys.add(r[0])
                else:
                    raw_keys.discard(r[0])
        return self.store.queue_manual(row_id)

    def _record_nai(self, meta, rid, auto, secs, error=""):
        try:
            self.store.record_nai_call({"ts": int(time.time()), "provider": meta.get("provider", ""),
                                        "model": meta.get("model") or meta.get("asked_model", ""),
                                        "asked_model": meta.get("asked_model", ""), "width": meta.get("width"),
                                        "height": meta.get("height"), "steps": meta.get("steps"), "auto": 1 if auto else 0,
                                        "ok": 0 if error else 1, "error": error, "secs": round(secs, 2),
                                        "anlas_before": meta.get("anlas_before"), "anlas_after": meta.get("anlas_after"),
                                        "msg_id": rid})
        except Exception:
            log.exception("记录出图用量失败")

    def delete_preview(self, rid, fname):
        """删掉一条提示词的其中一张预览图（同一段提示词的转发都一起改）。"""
        with self.store.lock:
            return self._delete_preview(rid, fname)

    def _delete_preview(self, rid, fname):
        from nai import preview_items, pack_previews
        row = self.store.db.execute("SELECT nai_preview, nai_state FROM messages WHERE id=?", (rid,)).fetchone()
        if not row:
            return {"ok": False, "message": "找不到这条"}
        if row[1] in ("queued", "running"):
            return {"ok": False, "message": "这条正在生成，等生成完再删"}
        items = preview_items(json.loads(row[0]) if row[0] else None)
        keep = [x for x in items if x.get("file") != fname]
        if len(keep) == len(items):
            return {"ok": False, "message": "没有这张图"}
        manual = {} if any(not x.get("auto") for x in keep) else {"nai_manual_at": None}
        for i in self.store.same_hash_ids(rid):
            # 全删光了记成 cleared：自动模式不会再给它生成
            self.store.update(i, nai_preview=json.dumps(pack_previews(keep)) if keep else None,
                              nai_state="done" if keep else "cleared", **manual)
        p = self.nai.path_of(fname)
        if p:
            try:
                os.remove(p)
            except OSError:
                pass
        return {"ok": True, "left": len(keep)}

    def _auto_pick(self):
        s = self.settings
        if s.get("nai_mode") != "auto" or self.nai.status.get("auto_paused") or not self.nai.token():
            return None
        if self.nai_daily_reached():
            return None
        if s.get("nai_edit_mode", "off") != "off":
            from promptedit import configuration_issue, needs_ai
            auth_paused = isinstance(getattr(self.ai, "status", None), dict) and bool(self.ai.status.get("auth_error"))
            if configuration_issue(s) or (needs_ai(s) and (not self.ai.available() or self.ai_daily_reached() or auth_paused)):
                return None  # 预设未填完、今日 AI 已达上限或 AI 登录过期，暂停自动生图（手动生成照常）
        now = time.time()
        if now < (self.nai.status.get("quota_wait_until") or 0):   # 额度快用完：等它恢复
            return None
        recent = [t for t in self._auto_times if now - t < 3600]
        self._auto_times = recent
        if recent and now - recent[-1] < float(s.get("nai_auto_interval") or 120):
            return None
        if len(recent) >= int(s.get("nai_auto_per_hour") or 20):
            return None
        user_win = max(0, int(round(float(s.get("nai_auto_user_window", 120) or 0))))
        user_lim = max(0, int(s.get("nai_auto_user_limit", 3) or 0))
        with self.store.lock:
            while True:
                rows = self.store.db.execute(
                    """SELECT id, chat, sender FROM messages WHERE is_prompt=1 AND kind='text' AND nai_state IS NULL
                        AND category=? AND captured_at>=?
                        AND (? OR COALESCE(ai_state,'')<>'pending' OR judged_by='user')
                        AND text_hash NOT IN (SELECT text_hash FROM messages WHERE nai_state IS NOT NULL)
                        ORDER BY id DESC LIMIT 50""", (CAT, int(s.get("nai_auto_since") or 0),
                                                      s.get("nai_edit_mode", "off") == "off")).fetchall()
                if not rows:
                    return None
                skipped_any = False
                for r in rows:
                    if user_lim > 0 and user_win > 0:
                        cnt = self.store.sender_burst_count(r[0], user_win)
                        if cnt >= user_lim:
                            for i in self.store.same_hash_ids(r[0]):
                                self.store.update(i, nai_state="skipped")
                            log.info("同用户短时间连发提示词，已收录但跳过自动生图：#%s [%s] %s（%d 秒内已有 %d 条）",
                                     r[0], r[1], r[2] or "", user_win, cnt)
                            skipped_any = True
                            continue
                    return r[0]
                if not skipped_any:
                    return None

    def migrate_previews(self):
        """把旧版生成图整理到「手动生成/」「自动生成/」，并统一改为「倒序序号_日期_标题_短号.png」且校准修改时间，
        让 Windows 默认按名称排序和按时间排序都能把最新生成的图排在最前面。"""
        from nai import PREVIEW_REV_RE, PREVIEW_SUB_AUTO, PREVIEW_SUB_MANUAL, preview_items, pack_previews, preview_relpath
        with self.store.lock:
            rows = self.store.db.execute(
                "SELECT id, text_hash, title, nai_preview FROM messages WHERE nai_preview IS NOT NULL"
            ).fetchall()
        legacy = {}   # old_file -> {"auto": bool, "at": int, "key": str, "title": str, "src": str}
        parsed = []
        for rid, key, title, raw in rows:
            try:
                pv = json.loads(raw)
            except Exception:
                continue
            items = preview_items(pv)
            if not items:
                continue
            parsed.append((rid, pv, items))
            for it in items:
                fn = str(it.get("file") or "").replace("\\", "/")
                if not fn:
                    continue
                want_sub = PREVIEW_SUB_AUTO if it.get("auto") else PREVIEW_SUB_MANUAL
                parts = fn.split("/")
                if len(parts) == 2 and parts[0] == want_sub and PREVIEW_REV_RE.match(parts[1]):
                    continue   # 已经在目标子目录且是最新倒序命名规则
                src = self.nai.path_of(fn)
                if not src or not os.path.isfile(src):
                    continue
                info = legacy.get(fn)
                if info is None:
                    at = it.get("at")
                    if not at:
                        m = re.search(r"-(\d{10,16})\.png$", fn, re.I)
                        at = int(m.group(1)) // 1000 if (m and len(m.group(1)) >= 13) else int(os.path.getmtime(src))
                    legacy[fn] = {"auto": bool(it.get("auto")), "at": int(at), "key": key or os.path.basename(fn)[:32],
                                  "title": (title or "").strip(), "src": src}
                else:
                    if not it.get("auto"):
                        info["auto"] = False   # 只要有一处记为手动，优先归入手动生成
                    if title and not info["title"]:
                        info["title"] = title.strip()
        if not legacy:
            return (0, 0)
        if self.store.path and self.store.path != ":memory:" and os.path.isfile(self.store.path):
            self.store.backup("整理生成图目录前")
        mapping = {}
        reserved = set()
        n_manual = n_auto = 0
        for fn, info in sorted(legacy.items(), key=lambda kv: (kv[1]["at"], kv[0])):
            src = info["src"]
            rel = preview_relpath(self.nai.dir, info["key"], auto=info["auto"], title=info["title"], at=info["at"], reserved=reserved)
            dst = os.path.join(self.nai.dir, *rel.split("/"))
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            try:
                if os.path.normcase(os.path.abspath(src)) != os.path.normcase(os.path.abspath(dst)):
                    os.replace(src, dst)
                try:
                    os.utime(dst, (info["at"], info["at"]))
                except OSError:
                    pass
            except OSError as e:
                log.warning("迁移生成图失败 %s -> %s：%s", fn, rel, e)
                continue
            mapping[fn] = rel
            if info["auto"]:
                n_auto += 1
            else:
                n_manual += 1
        if not mapping:
            return (0, 0)
        with self.store.lock:
            for rid, pv, items in parsed:
                changed = False
                new_items = []
                for it in items:
                    fn = it.get("file")
                    if fn in mapping:
                        it = {**it, "file": mapping[fn]}
                        changed = True
                    new_items.append(it)
                if changed:
                    err = pv.get("error") if isinstance(pv, dict) else None
                    new_pv = pack_previews(new_items, error=err)
                    if err and isinstance(pv, dict) and pv.get("error_at"):
                        new_pv["error_at"] = pv["error_at"]
                    self.store.db.execute("UPDATE messages SET nai_preview=? WHERE id=?",
                                          (json.dumps(new_pv, ensure_ascii=False), rid))
            self.store.db.commit()
            self.store.version["prompts"] += 1
            self.store.version["messages"] += 1
        log.info("已整理生成图目录：手动生成 %d 张，自动生成 %d 张", n_manual, n_auto)
        return (n_manual, n_auto)

    def _next_preview(self):
        """选择任务和切换状态共用一把锁，避免手动点击与自动选图同时取走同一张卡。"""
        with self.store.lock:
            row = self.store.db.execute("""SELECT id, text, text_hash, nai_preview, title FROM messages
                WHERE nai_state='queued' ORDER BY nai_manual_at, id LIMIT 1""").fetchone()
            auto = not row
            if auto:
                rid = self._auto_pick()
                if not rid:
                    return None
                row = self.store.db.execute("SELECT id, text, text_hash, nai_preview, title FROM messages WHERE id=?", (rid,)).fetchone()
            ids = self.store.same_hash_ids(row[0])
            for i in ids:
                self.store.update(i, nai_state="running")
            raw_keys = self.__dict__.setdefault("_raw_preview_keys", set())
            raw = False
            if not auto and row[2] in raw_keys:
                raw_keys.discard(row[2])
                raw = True
            return (*row, ids, auto, raw)

    def preview_loop(self):
        from nai import NaiError
        self._auto_times = []
        while not self.stop_flag:
            try:
                task = self._next_preview()
                if not task:
                    time.sleep(2)
                    continue
                rid, text, key, old, title, ids, auto, raw = task
                from nai import preview_items, pack_previews
                old_items = preview_items(json.loads(old) if old else None)
                self.nai.status["busy"] = True
                if auto:
                    self._auto_times.append(time.time())
                t0, meta = time.time(), {}
                try:
                    info = self.nai.generate(text, key, free_only=auto, meta=meta, rewrite=self.ai.edit_prompt,
                                             title=title or "", skip_edit=raw)
                    self._record_nai(meta, rid, auto, time.time() - t0)
                    for i in ids:   # 新的一张放最前面，以前的都留着
                        self.store.update(i, nai_preview=json.dumps(pack_previews([info] + old_items)), nai_state="done")
                    self.nai.status["done"] += 1
                    log.info("NovelAI 预览图已生成：#%s（%s）", rid, "自动" if auto else "手动")
                except Exception as e:
                    msg = str(e)[:300]
                    if not isinstance(e, NaiError):
                        log.exception("生成预览图时出错")
                        e = NaiError(msg)
                    if not e.preflight and not (auto and e.quota_wait):   # 发请求前就拦下的、放回去再试的，都不算一次
                        self._record_nai(meta, rid, auto, time.time() - t0, error=msg)
                    if e.quota_wait:      # 服务器太忙 / 后台账号没额度 / 查不到余额：先等等，到时自动继续
                        self.nai.status.update(quota_wait_until=time.time() + e.quota_wait, quota_msg=msg)
                        log.info("NovelAI 先不出图：%s", msg)
                        if auto:          # 自动挑的这条放回去，过一会儿照样会给它生成
                            for i in ids:
                                self.store.update(i, nai_state=None)
                            continue
                    # 首次失败且没有手动图时退出队列。已成功的手动图仍留在历史中。
                    manual = {} if any(not x.get("auto") for x in old_items) else {"nai_manual_at": None}
                    for i in ids:
                        self.store.update(i, nai_state="error", nai_preview=json.dumps(pack_previews(old_items, error=msg)), **manual)
                    self.nai.status.update(failed=self.nai.status["failed"] + 1, last_error=msg)
                    if (e.fatal or e.code in (401, 402, 403)) and not e.quota_wait:   # 密钥不对 / 额度用完：自动模式先停下（Takoma 后台的问题不停，到时自动再试）
                        self.nai.status["auto_paused"] = msg
                    log.warning("NovelAI 生成失败：%s", msg)
                finally:
                    self.nai.status["busy"] = False
                    self.nai.status["last_at"] = time.time()
                time.sleep(2)   # 两张之间歇一下
            except Exception:
                log.exception("预览图线程出错")
                time.sleep(5)

    # ------------------------------------------------ 启动
    def run(self, open_browser=True):
        from server import create_server
        preferred = int(_arg("--port") or self.settings.get("port", 8765))
        httpd, port, existing = create_server(self, preferred, probe_self=_probe_collector)
        if existing:
            url = f"http://127.0.0.1:{port}/"
            log.info("端口 %s 已有收集器在运行，直接打开网页", port)
            if open_browser:
                webbrowser.open(url)
            self.shutdown()
            return
        if port != preferred:
            log.warning("端口 %d 被别的程序占用，已自动改用 %d", preferred, port)
        self._actual_port = port
        self._port_file = paths.port_file(DATA_DIR)
        try:
            os.makedirs(os.path.dirname(self._port_file), exist_ok=True)
            with open(self._port_file, "w", encoding="utf-8") as f:
                f.write(str(port))
        except OSError:
            pass
        url = f"http://127.0.0.1:{port}/"
        try:
            from PIL import Image, ImageDraw, ImageOps  # noqa: F401
            Image.init()   # 在主线程预载 Pillow 编解码插件，避免后台线程与 COM/Win32 并发导入死锁
        except Exception:
            pass
        if "--no-tray" not in sys.argv:
            self.start_tray(url)
        if "--data" not in sys.argv:
            import autostart
            autostart.fix_path()
        if "--autostart" in sys.argv:
            log.info("这次是开机自动启动的")
        log.info("扣扣米提示词收集器启动：%s  AI：%s %s", url, self.ai.status["backend_name"], self.ai.status["model"])
        if "--no-collect" not in sys.argv:
            threading.Thread(target=self.collector.run, name="collector", daemon=True).start()
        threading.Thread(target=self.ai_loop, name="ai", daemon=True).start()
        threading.Thread(target=self.image_loop, name="images", daemon=True).start()
        threading.Thread(target=self.preview_loop, name="previews", daemon=True).start()
        threading.Thread(target=self.maintenance_loop, name="maintenance", daemon=True).start()
        if self.settings.get("nai_mode", "off") != "off" and self.nai.token():
            threading.Thread(target=self.nai.account, name="nai-account", daemon=True).start()   # 设置页先有额度和余额可看（查询不收费）
        threading.Thread(target=self.hider.watch, args=(lambda: self.stop_flag,), name="hidewin", daemon=True).start()
        if "--no-guard" not in sys.argv:
            self.guard.start()
        if open_browser:
            threading.Timer(1.0, lambda: webbrowser.open(url)).start()
        httpd.serve_forever()

    def start_tray(self, url):
        """任务栏右下角的托盘图标：点一下打开页面，右键可以暂停采集、退出。"""
        try:
            import autostart
            from tray import Tray

            def toggle_pause():
                self.settings["paused"] = not self.settings.get("paused")
                self.settings.save()

            def toggle_autostart():
                autostart.set_enabled(not autostart.is_enabled())

            def quit_app():
                log.info("从托盘图标退出")
                self.shutdown()
                threading.Timer(0.5, lambda: os._exit(0)).start()

            self.tray = Tray(os.path.join(APP_DIR, "icon.ico"), "扣扣米提示词收集器（点一下打开页面）",
                             on_open=lambda: webbrowser.open(url), on_quit=quit_app,
                             is_paused=lambda: bool(self.settings.get("paused")), on_toggle_pause=toggle_pause,
                             hidden_count=lambda: len(self.hider.items),
                             on_toggle_hide=lambda: self.hide_windows(not self.hider.items),
                             qq_state=self.qq_state, on_open_qq=lambda: self.qq.open(True),
                             is_autostart=autostart.is_enabled, on_toggle_autostart=toggle_autostart,
                             tray_warn=self.tray_warn)
            self.tray.start()
        except Exception:
            log.exception("托盘图标启动失败（不影响收集）")

    def shutdown(self):
        self.stop_flag = True
        self.collector.stop_flag = True
        self.guard.stop()
        try:
            self.hider.show()       # 藏着的 QQ 窗口都放回来再退出
        except Exception:
            log.exception("退出前放回 QQ 窗口时出错")
        if getattr(self, "tray", None):
            self.tray.stop()
        pf = getattr(self, "_port_file", None)
        if pf:
            try:
                os.remove(pf)
            except OSError:
                pass


def _probe_collector(port):
    """检查这个端口上是不是已经开着本收集器（而非别的无关程序）。绕开系统代理直连本机。"""
    try:
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        with opener.open(f"http://127.0.0.1:{port}/api/status", timeout=0.8) as r:
            if r.status != 200:
                return False
            d = json.loads(r.read().decode("utf-8", errors="ignore"))
            return isinstance(d, dict) and "counts" in d and "collector" in d
    except Exception:
        return False


def saved_port():
    """只读一下设置里的端口。不能用 Settings()：它会顺手把设置文件重写一遍，和已经开着的那份打架。"""
    try:
        with open(SETTINGS_FILE, encoding="utf-8") as f:
            return int(json.load(f).get("port", 8765))
    except Exception:
        return 8765


def only_one(port):
    """同一个端口只许开一份：开了两份就会有两个生图队列同时出图、同一条消息采集两遍。
    刚退出的那份可能还没关完，所以等几秒再下结论。"""
    try:
        import ctypes
        k = ctypes.WinDLL("kernel32", use_last_error=True)
        k.CreateMutexW.restype = ctypes.c_void_p
        k.CreateMutexW.argtypes = (ctypes.c_void_p, ctypes.c_int, ctypes.c_wchar_p)
        k.WaitForSingleObject.argtypes = (ctypes.c_void_p, ctypes.c_uint32)
        h = k.CreateMutexW(None, 0, f"KouKouMiPromptCollector-{port}")
        return not h or k.WaitForSingleObject(h, 8000) != 0x102   # 0x102 = 等到超时：另一份一直开着
    except Exception:
        log.exception("检查是不是已经开着时出错")
        return True


if __name__ == "__main__":
    _port = int(_arg("--port") or saved_port())
    if not only_one(_port):
        log.warning("扣扣米提示词收集器已经开着了，这一份不再启动")
        if "--no-browser" not in sys.argv:
            webbrowser.open(f"http://127.0.0.1:{_port}/")
        sys.exit(0)
    App().run(open_browser="--no-browser" not in sys.argv)
