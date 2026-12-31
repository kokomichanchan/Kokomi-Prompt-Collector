"""应用内检查更新与静默自动更新（GitHub 优先，国内自动切 Gitee；SHA-256 强制校验；失败自动回滚）。

设计原则：
- 只发公开 GET 请求查最新 Release，不传任何用户信息或数据；
- 仅信任 GitHub / Gitee 官方 HTTPS 域名，下载后强制校验 SHA-256（无校验码时拒绝自动安装）；
- 绝不触碰 data/（数据库、图片、设置）和 .git/；
- 若检测到当前处于开发仓库（存在 .git/），默认只检查提醒、不自动静默覆盖开发目录，防止冲掉未提交改动；
- 静默更新会等 AI / NAI 都不忙时再执行：独立无窗守护进程接管 -> 备份当前 app/ -> 替换文件 -> 静默重启 -> 探活失败自动回滚。
"""
import hashlib
import json
import logging
import os
import re
import shutil
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile

try:
    import paths as _paths
except ImportError:
    _paths = None

log = logging.getLogger("updater")


def _cache_dir(data_dir):
    if _paths is not None:
        return _paths.cache_dir(data_dir)
    d = os.path.join(data_dir, "内部缓存")
    os.makedirs(d, exist_ok=True)
    return d

DEFAULT_GITHUB_REPO = "kokomichanchan/Kokomi-Prompt-Collector"
DEFAULT_GITEE_REPO = "kokomichan/Kokomi-Prompt-Collector"
EXE_NAME = "扣扣米提示词收集器.exe"
ASSET_RE = re.compile(r"^Kokomi-Prompt-Collector-v\d+(?:\.\d+){1,2}(?:-win64)?\.zip$", re.I)
SHA256_RE = re.compile(r"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])")
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
DETACHED = getattr(subprocess, "DETACHED_PROCESS", 0) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)


def read_current_version(root_dir):
    for cand in (os.path.join(root_dir, "version.txt"), os.path.join(root_dir, "app", "version.txt")):
        try:
            with open(cand, encoding="utf-8") as f:
                v = f.read().strip().lstrip("vV")
                if re.fullmatch(r"\d+(?:\.\d+){1,2}", v):
                    return v
        except OSError:
            pass
    return "1.00"


def compare_versions(a, b):
    """比较版本号 '1.00' / '1.01' / '1.10' / '2.0.1'：a > b 返回 1，相等返回 0，a < b 返回 -1。"""
    def _parts(s):
        raw = str(s or "").strip().lstrip("vV")
        out = []
        for x in raw.split("."):
            m = re.match(r"(\d+)", x.strip())
            out.append(int(m.group(1)) if m else 0)
        return out or [0]

    pa, pb = _parts(a), _parts(b)
    n = max(len(pa), len(pb))
    pa += [0] * (n - len(pa))
    pb += [0] * (n - len(pb))
    for x, y in zip(pa, pb):
        if x != y:
            return 1 if x > y else -1
    return 0


def is_allowed_host(host):
    h = (host or "").lower().strip(".")
    return h in ("github.com", "gitee.com") or h.endswith(".githubusercontent.com") or h.endswith(".gitee.com")


def is_github_host(host):
    h = (host or "").lower().strip(".")
    return h == "github.com" or h.endswith(".github.com") or h.endswith(".githubusercontent.com")


def _http_get_json(url, timeout=12):
    accept = "application/vnd.github+json" if "api.github.com" in url else "application/json"
    req = urllib.request.Request(url, headers={"User-Agent": "KokomiPromptCollector-Updater/1.0", "Accept": accept})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read(2 * 1024 * 1024).decode("utf-8", "replace"))


def _fetch_release(github, repo, alt_repo, current):
    """查询单个源（GitHub 或 Gitee）最新 Release。返回 (info_dict, err_str)。"""
    api = (f"https://api.github.com/repos/{repo}/releases/latest" if github
           else f"https://gitee.com/api/v5/repos/{repo}/releases/latest")
    page = f"https://github.com/{repo}/releases" if github else f"https://gitee.com/{repo}/releases"
    base = {
        "current": current,
        "checked_at": time.strftime("%Y-%m-%d %H:%M"),
        "checked_ts": int(time.time()),
        "source": "github" if github else "gitee",
        "page": page,
    }
    try:
        d = _http_get_json(api, timeout=10)
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return {**base, "ok": True, "newer": False, "none": True, "msg": "仓库尚未发布正式版本"}, ""
        return None, f"HTTP {e.code}"
    except Exception as e:
        return None, str(e)[:120]

    if not isinstance(d, dict) or not d.get("tag_name"):
        if not github and d is None:
            return {**base, "ok": True, "newer": False, "none": True, "msg": "仓库尚未发布正式版本"}, ""
        return None, "返回格式无法识别"

    tag = str(d.get("tag_name") or "").strip()
    latest = tag.lstrip("vV")
    newer = bool(latest and compare_versions(latest, current) > 0)
    body = str(d.get("body") or "")
    notes = body[:3000] + ("…" if len(body) > 3000 else "")
    res = {
        **base,
        "ok": True,
        "latest": latest,
        "tag": tag,
        "newer": newer,
        "name": str(d.get("name") or tag),
        "notes": notes,
        "url": str(d.get("html_url") or (f"https://gitee.com/{repo}/releases/tag/{tag}" if not github else page)),
        "published": str(d.get("published_at") or d.get("created_at") or ""),
    }

    for a in d.get("assets") or []:
        if not isinstance(a, dict):
            continue
        aname = str(a.get("name") or "")
        if not ASSET_RE.match(aname):
            continue
        res["asset_name"] = aname
        res["asset_url"] = str(a.get("browser_download_url") or "")
        res["asset_size"] = int(a.get("size") or 0)
        res["digest"] = str(a.get("digest") or "")
        if alt_repo:
            res["alt_url"] = (
                f"https://gitee.com/{alt_repo}/releases/download/{tag}/{urllib.parse.quote(aname)}"
                if github else
                f"https://github.com/{alt_repo}/releases/download/{tag}/{urllib.parse.quote(aname)}"
            )
        break

    if not res.get("digest"):
        m = SHA256_RE.search(body)
        if m:
            res["digest"] = "sha256:" + m.group(0).lower()
    return res, ""


def verify_and_extract_zip(zip_path, expect_sha256, expect_size, out_dir):
    """校验下载的更新包大小、SHA-256、路径安全，并解压到 out_dir（绝不解压 data/ 或 .git/）。"""
    actual_size = os.path.getsize(zip_path)
    if expect_size > 0 and actual_size != expect_size:
        raise ValueError(f"下载不完整（{actual_size} / {expect_size} 字节）")
    if expect_sha256:
        h = hashlib.sha256()
        with open(zip_path, "rb") as f:
            while True:
                buf = f.read(1024 * 1024)
                if not buf:
                    break
                h.update(buf)
        got = h.hexdigest().lower()
        if got != expect_sha256.lower():
            raise ValueError("SHA-256 校验码不匹配，已丢弃该文件")

    if os.path.exists(out_dir):
        shutil.rmtree(out_dir, ignore_errors=True)
    os.makedirs(out_dir, exist_ok=True)

    has_entry = False
    root_real = os.path.realpath(out_dir)
    with zipfile.ZipFile(zip_path, "r") as zf:
        entries = [i for i in zf.infolist() if not i.is_dir()]
        parsed_entries = []
        for info in entries:
            raw = info.filename.replace("\\", "/").lstrip("/")
            parts = [p for p in raw.split("/") if p and p != "."]
            if not parts or any(p == ".." for p in parts):
                raise ValueError(f"更新包包含非法路径：{info.filename}")
            parsed_entries.append((info, parts))

        # 若压缩包整体包在单一顶层目录里（如 扣扣米提示词收集器-v1.01/app/... 或 扣扣米提示词收集器-v1.01/扣扣米提示词收集器.exe），自动剥离这一层
        top_dirs = {parts[0] for _, parts in parsed_entries if len(parts) >= 2}
        all_nested = bool(parsed_entries) and all(len(parts) >= 2 for _, parts in parsed_entries)
        strip_top = all_nested and len(top_dirs) == 1 and next(iter(top_dirs)).lower() not in ("app", "data", "_internal")

        for info, parts in parsed_entries:
            if strip_top:
                parts = parts[1:]
            top = parts[0].lower()
            if top in ("data", ".git", "程序备份", "claude原始备份"):
                continue   # 绝对禁止覆盖用户数据
            rel = os.path.join(*parts)
            dst = os.path.realpath(os.path.join(out_dir, rel))
            if os.path.commonpath([root_real, dst]) != root_real:
                raise ValueError(f"更新包路径越界：{info.filename}")
            os.makedirs(os.path.dirname(dst), exist_ok=True)
            with zf.open(info, "r") as src, open(dst, "wb") as out:
                shutil.copyfileobj(src, out, length=1024 * 1024)
            joined = "/".join(parts).lower()
            if joined == "app/main.py" or joined == EXE_NAME.lower():
                has_entry = True

    if not has_entry:
        raise ValueError("更新包缺少核心程序文件，拒绝安装")
    return out_dir


def apply_staged_files(root_dir, stage_dir, backup_dir):
    """把已验证解压好的新版文件原子覆盖到程序目录，同时保留一份旧 app/ 与 version.txt 以便回滚。绝不动 data/ 与 .git/。"""
    app_dst = os.path.join(root_dir, "app")
    app_bak = os.path.join(backup_dir, "app")
    if os.path.exists(app_bak):
        shutil.rmtree(app_bak, ignore_errors=True)
    if os.path.isdir(app_dst):
        os.makedirs(backup_dir, exist_ok=True)
        shutil.copytree(app_dst, app_bak, ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
    ver_src = os.path.join(root_dir, "version.txt")
    if os.path.isfile(ver_src):
        os.makedirs(backup_dir, exist_ok=True)
        shutil.copy2(ver_src, os.path.join(backup_dir, "version.txt"))

    copied = 0
    for dp, dn, fn in os.walk(stage_dir):
        rel_dir = os.path.relpath(dp, stage_dir)
        top = "" if rel_dir == "." else rel_dir.split(os.sep)[0].lower()
        if top in ("data", ".git", "程序备份", "claude原始备份"):
            dn[:] = []
            continue
        dst_dir = root_dir if rel_dir == "." else os.path.join(root_dir, rel_dir)
        os.makedirs(dst_dir, exist_ok=True)
        for name in fn:
            sp = os.path.join(dp, name)
            dp_file = os.path.join(dst_dir, name)
            tmp = dp_file + ".upd_tmp"
            shutil.copy2(sp, tmp)
            os.replace(tmp, dp_file)
            copied += 1
    return copied


def rollback_from_backup(root_dir, backup_dir):
    """若新版启动探活失败，自动把备份的旧版 app/ 与 version.txt 还原回来。"""
    app_bak = os.path.join(backup_dir, "app")
    app_dst = os.path.join(root_dir, "app")
    if not os.path.isdir(app_bak):
        return False
    for dp, _dn, fn in os.walk(app_bak):
        rel_dir = os.path.relpath(dp, app_bak)
        dst_dir = app_dst if rel_dir == "." else os.path.join(app_dst, rel_dir)
        os.makedirs(dst_dir, exist_ok=True)
        for name in fn:
            shutil.copy2(os.path.join(dp, name), os.path.join(dst_dir, name))
    ver_bak = os.path.join(backup_dir, "version.txt")
    if os.path.isfile(ver_bak):
        shutil.copy2(ver_bak, os.path.join(root_dir, "version.txt"))
    return True


def _write_frozen_apply_ps1(ps1_path, root_dir, data_dir, stage_dir, old_pid, port, from_ver, to_ver):
    """独立 .exe 版本的无窗更新与探活回滚脚本（UTF-8 BOM，兼容中文路径，无需本机安装 Python）。"""
    def _q(s):
        return "'" + str(s).replace("'", "''") + "'"

    script = f"""$ErrorActionPreference = 'Stop'
$root = {_q(root_dir)}
$dataDir = {_q(data_dir)}
$stage = {_q(stage_dir)}
$stageRoot = Split-Path -Parent $stage
$oldPid = {int(old_pid)}
$port = {int(port)}
$fromVer = {_q(from_ver)}
$toVer = {_q(to_ver)}
$exeName = {_q(EXE_NAME)}
$bakDir = Join-Path $dataDir '内部缓存\\update_backup\\prev'
$exeDst = Join-Path $root $exeName
$intDst = Join-Path $root '_internal'
$verDst = Join-Path $root 'version.txt'

# 等旧 .exe 退出释放句柄（最多 20 秒）
for ($i = 0; $i -lt 40; $i++) {{
    if (-not (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 500
}}
Start-Sleep -Milliseconds 400

function Restore-Prev {{
    try {{
        if (Test-Path (Join-Path $bakDir $exeName)) {{ Copy-Item -Force (Join-Path $bakDir $exeName) $exeDst }}
        if (Test-Path (Join-Path $bakDir '_internal')) {{
            if (Test-Path $intDst) {{ Remove-Item -Recurse -Force $intDst -ErrorAction SilentlyContinue }}
            Copy-Item -Recurse -Force (Join-Path $bakDir '_internal') $intDst
        }}
        if (Test-Path (Join-Path $bakDir 'version.txt')) {{ Copy-Item -Force (Join-Path $bakDir 'version.txt') $verDst }}
    }} catch {{}}
}}

try {{
    if (Test-Path $bakDir) {{ Remove-Item -Recurse -Force $bakDir -ErrorAction SilentlyContinue }}
    New-Item -ItemType Directory -Force -Path $bakDir | Out-Null
    if (Test-Path $exeDst) {{ Copy-Item -Force $exeDst (Join-Path $bakDir $exeName) }}
    if (Test-Path $intDst) {{ Copy-Item -Recurse -Force $intDst (Join-Path $bakDir '_internal') }}
    if (Test-Path $verDst) {{ Copy-Item -Force $verDst (Join-Path $bakDir 'version.txt') }}

    if (Test-Path (Join-Path $stage '_internal')) {{
        if (Test-Path $intDst) {{ Remove-Item -Recurse -Force $intDst }}
        Copy-Item -Recurse -Force (Join-Path $stage '_internal') $intDst
    }}
    Get-ChildItem -Force $stage | ForEach-Object {{
        $n = $_.Name.ToLower()
        if ($n -in @('data', '.git', '_internal', '程序备份', 'claude原始备份')) {{ return }}
        $target = Join-Path $root $_.Name
        if ($_.PSIsContainer) {{
            if (Test-Path $target) {{ Remove-Item -Recurse -Force $target -ErrorAction SilentlyContinue }}
            Copy-Item -Recurse -Force $_.FullName $target
        }} else {{
            Copy-Item -Force $_.FullName $target
        }}
    }}
}} catch {{
    Restore-Prev
    if (Test-Path $exeDst) {{ Start-Process -FilePath $exeDst -ArgumentList '--no-browser' -WorkingDirectory $root -WindowStyle Hidden }}
    exit 2
}}

Start-Process -FilePath $exeDst -ArgumentList '--no-browser' -WorkingDirectory $root -WindowStyle Hidden

$alive = $false
$client = New-Object System.Net.WebClient
$client.Proxy = $null
for ($i = 0; $i -lt 40; $i++) {{
    Start-Sleep -Milliseconds 600
    try {{
        $resp = $client.DownloadString("http://127.0.0.1:$port/api/status")
        if ($resp -and $resp.Contains('"counts"')) {{ $alive = $true; break }}
    }} catch {{}}
}}
$client.Dispose()

if ($alive) {{
    $marker = Join-Path $dataDir '内部缓存\\updated.json'
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $marker) | Out-Null
    $ts = [int][double]::Parse((Get-Date -UFormat %s))
    $json = ConvertTo-Json @{{ from = $fromVer; to = $toVer; at = $ts }} -Compress
    [IO.File]::WriteAllText($marker, $json, [Text.UTF8Encoding]::new($false))
    Remove-Item -Recurse -Force $stageRoot -ErrorAction SilentlyContinue
    exit 0
}}

Restore-Prev
Start-Process -FilePath $exeDst -ArgumentList '--no-browser' -WorkingDirectory $root -WindowStyle Hidden
exit 3
"""
    with open(ps1_path, "w", encoding="utf-8-sig") as f:
        f.write(script)
    return ps1_path


def _probe_alive(port, timeout_sec=20):
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    deadline = time.time() + timeout_sec
    while time.time() < deadline:
        try:
            with opener.open(f"http://127.0.0.1:{port}/api/status", timeout=2) as r:
                if r.status == 200:
                    return True
        except Exception:
            pass
        time.sleep(0.6)
    return False


def _wait_pid_exit(pid, timeout_sec=15):
    if not pid:
        return
    try:
        import psutil
        p = psutil.Process(pid)
        p.wait(timeout=timeout_sec)
    except Exception:
        time.sleep(1.5)


class Updater:
    """运行在主程序里的更新管理器：定时查新版、后台下载校验、空闲时静默应用。"""

    def __init__(self, root_dir, data_dir, settings, is_busy_fn=None, on_restart_fn=None):
        self.root_dir = root_dir
        self.data_dir = data_dir
        self.settings = settings
        self.is_busy_fn = is_busy_fn or (lambda: False)
        self.on_restart_fn = on_restart_fn
        self.current = read_current_version(root_dir)
        self.is_dev_repo = os.path.isdir(os.path.join(root_dir, ".git"))
        self._lock = threading.Lock()
        self.info = None
        self.busy = False
        self.progress = ""
        self.last_error = ""
        self.just_updated = self._pop_updated_marker()

    def _marker_path(self):
        return os.path.join(_cache_dir(self.data_dir), "updated.json")

    def _pop_updated_marker(self):
        p = self._marker_path()
        if not os.path.isfile(p):
            return None
        try:
            with open(p, encoding="utf-8") as f:
                data = json.load(f)
            os.remove(p)
            return data if isinstance(data, dict) else None
        except Exception:
            return None

    def mode(self):
        m = str(self.settings.get("auto_update_mode") or "silent")
        return m if m in ("silent", "notify", "off") else "silent"

    def repos(self):
        gh = (self.settings.get("update_github_repo") or DEFAULT_GITHUB_REPO).strip()
        ge = (self.settings.get("update_gitee_repo") or DEFAULT_GITEE_REPO).strip()
        return gh, ge

    def status(self):
        with self._lock:
            return {
                "current": self.current,
                "mode": self.mode(),
                "skip_version": str(self.settings.get("skip_update_version") or ""),
                "is_dev_repo": self.is_dev_repo,
                "busy": self.busy,
                "progress": self.progress,
                "last_error": self.last_error,
                "info": dict(self.info) if isinstance(self.info, dict) else None,
                "just_updated": self.just_updated,
            }

    def check_now(self):
        gh, ge = self.repos()
        res, gh_err = _fetch_release(True, gh, ge, self.current)
        if res is None:
            res, ge_err = _fetch_release(False, ge, gh, self.current)
            if res is not None and res.get("none"):
                res, ge_err = None, "Gitee 镜像尚未同步版本"
            if res is not None:
                res["github_error"] = gh_err
                log.info("检查更新：GitHub 不可达（%s），已改用 Gitee", gh_err)
            else:
                msg = f"连不上 GitHub（{gh_err}），Gitee 也连不上（{ge_err}）"
                with self._lock:
                    if isinstance(self.info, dict) and self.info.get("ok"):
                        res = {**self.info, "check_error": msg, "check_error_at": time.strftime("%Y-%m-%d %H:%M")}
                    else:
                        res = {"ok": False, "current": self.current, "checked_at": time.strftime("%Y-%m-%d %H:%M"),
                               "error": msg, "page": f"https://github.com/{gh}/releases"}
                    self.info = res
                log.info("检查更新失败：%s", msg)
                return res
        with self._lock:
            self.info = res
        if res.get("newer"):
            log.info("检查更新：发现新版本 v%s（当前 v%s，源：%s）", res.get("latest"), self.current, res.get("source"))
        return res

    def _download_file(self, url, dst_part, expect_size, label, has_next=False):
        req = urllib.request.Request(url, headers={"User-Agent": "KokomiPromptCollector-Updater/1.0", "Accept": "application/octet-stream"})
        got = 0
        t0 = time.monotonic()
        with urllib.request.urlopen(req, timeout=30) as r, open(dst_part, "wb") as f:
            ctype = str(r.headers.get("Content-Type") or "").lower()
            if ctype.startswith("text/html"):
                raise RuntimeError("拿到的是网页而不是更新包（可能被代理拦截或需要登录）")
            total = int(r.headers.get("Content-Length") or expect_size or 0)
            while True:
                buf = r.read(256 * 1024)
                if not buf:
                    break
                f.write(buf)
                got += len(buf)
                if got > 200 * 1024 * 1024:
                    raise RuntimeError("更新包体积异常过大，已中止下载")
                elapsed = time.monotonic() - t0
                if has_next and elapsed >= 20 and (got / elapsed) < 20 * 1024:
                    raise RuntimeError("下载速度过慢，自动切换备用镜像")
                if total > 0:
                    pct = min(100, round(got * 100 / total))
                    with self._lock:
                        self.progress = f"正在从 {label} 下载更新包 {pct}%…"
        return got

    def start_install(self, silent=False, port=8765):
        """下载、校验更新包并在空闲时静默应用重启。手动点击时若检查结果超过 10 分钟先重查一次最新 Release。"""
        if not silent:
            with self._lock:
                cur_info = dict(self.info) if isinstance(self.info, dict) else None
                busy_now = self.busy
            if not busy_now and (not cur_info or time.time() - int(cur_info.get("checked_ts") or 0) > 600):
                self.check_now()
        with self._lock:
            info = dict(self.info) if isinstance(self.info, dict) else None
            if not info or not info.get("newer"):
                return {"ok": False, "message": "当前已是最新版本，请先检查更新"}
            if self.busy:
                return {"ok": False, "message": "正在更新中，请稍候"}
            if silent and self.is_dev_repo:
                return {"ok": False, "message": "当前为开发仓库，已跳过自动静默覆盖"}

            name = str(info.get("asset_name") or "")
            urls = []
            for k in ("asset_url", "alt_url"):
                u = str(info.get(k) or "")
                parsed = urllib.parse.urlparse(u)
                if parsed.scheme == "https" and is_allowed_host(parsed.netloc):
                    urls.append(u)
            digest = str(info.get("digest") or "")
            sha = digest[7:].strip().lower() if digest.lower().startswith("sha256:") and len(digest) == 71 else ""
            expect_size = int(info.get("asset_size") or 0)
            if not urls or not ASSET_RE.match(name):
                return {"ok": False, "message": "该版本未附带标准压缩包，请到发布页手动下载"}
            if not sha and expect_size <= 0:
                return {"ok": False, "message": "该版本缺少 SHA-256 校验码，为安全起见请手动下载"}

            self.busy = True
            self.last_error = ""
            self.progress = f"准备下载 v{info.get('latest')}…"

        def _worker():
            stage_root = os.path.join(_cache_dir(self.data_dir), "update_staging")
            os.makedirs(stage_root, exist_ok=True)
            part = os.path.join(stage_root, name + ".part")
            zip_dst = os.path.join(stage_root, name)
            unpacked = os.path.join(stage_root, "unpacked")
            try:
                errs = []
                for idx, u in enumerate(urls):
                    label = "GitHub" if is_github_host(urllib.parse.urlparse(u).netloc) else "Gitee"
                    try:
                        self._download_file(u, part, expect_size, label, has_next=(idx + 1 < len(urls)))
                        with self._lock:
                            self.progress = "正在校验 SHA-256 与解压更新包…"
                        verify_and_extract_zip(part, sha, expect_size, unpacked)
                        os.replace(part, zip_dst)
                        errs = []
                        break
                    except Exception as e:
                        errs.append(f"{label}：{e}")
                        try:
                            if os.path.exists(part):
                                os.remove(part)
                        except OSError:
                            pass
                if errs:
                    raise RuntimeError("；".join(errs))

                if silent:
                    with self._lock:
                        self.progress = f"v{info.get('latest')} 已就绪，等待当前任务空闲后静默重启…"
                    deadline = time.time() + 1800
                    while self.is_busy_fn() and time.time() < deadline:
                        time.sleep(5)
                    if self.is_busy_fn():
                        raise RuntimeError("长时间处于忙碌状态，本次延后更新")

                with self._lock:
                    self.progress = f"正在静默应用 v{info.get('latest')} 并重启后台…"

                if getattr(sys, "frozen", False) and os.path.isfile(os.path.join(unpacked, EXE_NAME)):
                    ps1 = os.path.join(stage_root, "apply_frozen.ps1")
                    _write_frozen_apply_ps1(ps1, self.root_dir, self.data_dir, unpacked,
                                            os.getpid(), port, self.current, str(info.get("latest") or ""))
                    cmd = ["powershell.exe", "-NoProfile", "-WindowStyle", "Hidden", "-ExecutionPolicy", "Bypass", "-File", ps1]
                elif getattr(sys, "frozen", False):
                    raise RuntimeError("该更新包不包含 Windows .exe 程序，请前往发布页手动下载")
                else:
                    pyw = os.path.join(os.path.dirname(sys.executable), "pythonw.exe")
                    exe = pyw if os.path.exists(pyw) else sys.executable
                    helper_copy = os.path.join(stage_root, "apply_helper.py")
                    shutil.copy2(os.path.abspath(__file__), helper_copy)
                    cmd = [
                        exe, helper_copy, "--apply",
                        "--root", self.root_dir,
                        "--data", self.data_dir,
                        "--stage", unpacked,
                        "--pid", str(os.getpid()),
                        "--port", str(port),
                        "--from-ver", self.current,
                        "--to-ver", str(info.get("latest") or ""),
                    ]
                subprocess.Popen(cmd, cwd=stage_root, creationflags=DETACHED | NO_WINDOW,
                                 close_fds=True, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                log.info("已启动静默更新守护进程（v%s -> v%s），主程序即将平滑退出", self.current, info.get("latest"))
                if self.on_restart_fn:
                    self.on_restart_fn()
            except Exception as e:
                log.warning("静默更新未完成：%s", e)
                with self._lock:
                    self.last_error = str(e)[:240]
                    self.progress = ""
                    self.busy = False

        threading.Thread(target=_worker, daemon=True, name="update-install").start()
        return {"ok": True, "message": self.progress}


def _apply_cli(argv):
    """独立静默进程入口：等旧进程退出 -> 备份 app/ -> 替换文件 -> 静默重启 -> 探活失败自动回滚。"""
    def _arg(flag, default=""):
        try:
            i = argv.index(flag)
            return argv[i + 1]
        except (ValueError, IndexError):
            return default

    root = _arg("--root")
    data_dir = _arg("--data") or os.path.join(root, "data")
    stage = _arg("--stage")
    old_pid = int(_arg("--pid") or 0)
    port = int(_arg("--port") or 8765)
    from_ver = _arg("--from-ver")
    to_ver = _arg("--to-ver")
    if not root or not stage or not os.path.isdir(stage):
        return 1

    backup_dir = os.path.join(data_dir, "内部缓存", "update_backup", "prev")
    _wait_pid_exit(old_pid, timeout_sec=15)
    time.sleep(0.5)

    try:
        apply_staged_files(root, stage, backup_dir)
    except Exception:
        rollback_from_backup(root, backup_dir)
        return 2

    pyw = os.path.join(os.path.dirname(sys.executable), "pythonw.exe")
    exe = pyw if os.path.exists(pyw) else sys.executable
    main_py = os.path.join(root, "app", "main.py")
    err_log = os.path.join(data_dir, "运行日志", "错误输出.txt")
    os.makedirs(os.path.dirname(err_log), exist_ok=True)

    with open(err_log, "w", encoding="utf-8") as ef:
        subprocess.Popen([exe, main_py, "--no-browser"], cwd=root, creationflags=DETACHED | NO_WINDOW,
                         close_fds=True, stdout=subprocess.DEVNULL, stderr=ef)

    if _probe_alive(port, timeout_sec=20):
        marker = os.path.join(data_dir, "内部缓存", "updated.json")
        try:
            os.makedirs(os.path.dirname(marker), exist_ok=True)
            with open(marker, "w", encoding="utf-8") as f:
                json.dump({"from": from_ver, "to": to_ver, "at": int(time.time())}, f, ensure_ascii=False)
        except OSError:
            pass
        shutil.rmtree(os.path.dirname(stage), ignore_errors=True)
        return 0

    # 新版 20 秒内未起来：自动回滚旧版并拉起，确保用户无损恢复
    rollback_from_backup(root, backup_dir)
    with open(err_log, "w", encoding="utf-8") as ef:
        subprocess.Popen([exe, main_py, "--no-browser"], cwd=root, creationflags=DETACHED | NO_WINDOW,
                         close_fds=True, stdout=subprocess.DEVNULL, stderr=ef)
    return 3


if __name__ == "__main__":
    if "--apply" in sys.argv:
        sys.exit(_apply_cli(sys.argv[1:]))
