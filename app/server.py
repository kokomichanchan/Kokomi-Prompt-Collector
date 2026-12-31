"""本地网页界面 + JSON 接口（只监听 127.0.0.1，外部访问不到）。"""
import csv
import hashlib
import io
import json
import logging
import os
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, quote, urlparse

import untangle
from detector import CAT
from store import missing_card_fields

log = logging.getLogger("server")
WEB_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "web")
EDITABLE = {"scan_interval", "ai_enabled", "ai_model", "ai_effort", "include_self", "paused", "rule_accept",
            "candidate", "offline_accept", "screen_guard", "keep_bottom", "link_images", "find_uin", "qq_pic_dir",
            "ai_backend", "ai_fallback_1", "ai_fallback_2", "ai_fallback_refusal",
            "auto_purge_days", "auto_update_mode", "skip_update_version",
            "nai_mode", "nai_provider", "nai_token", "takoma_code", "nai_model", "nai_width", "nai_height", "nai_negative", "nai_steps", "nai_scale",
            "nai_sampler", "nai_noise", "nai_uc_preset", "nai_quality", "nai_quality_preset", "nai_uc", "nai_extra",
            "nai_seed", "nai_cfg_rescale", "nai_variety", "nai_decrisp", "nai_transparent", "nai_prefix", "nai_suffix",
            "nai_conv_weight", "nai_strip_lora", "nai_auto_text",
            "nai_edit_mode", "nai_edit_character", "nai_edit_style", "nai_edit_filters", "nai_edit_fallback",
            "nai_auto_interval", "nai_auto_per_hour", "nai_auto_per_day", "nai_auto_user_window", "nai_auto_user_limit",
            "api_preset", "api_base", "api_key",
            "api_model", "api_extra", "api_timeout", "ai_batch", "ai_wait", "ai_daily_limit", "ai_vision", "codex_model", "codex_effort", "agy_model", "dsh_model", "dsh_effort"}
AI_FORM_KEYS = ("ai_backend", "ai_fallback_1", "ai_fallback_2", "ai_fallback_refusal", "ai_model", "ai_effort", "api_base", "api_key", "api_model", "api_extra", "api_timeout",
                "codex_model", "codex_effort", "agy_model", "dsh_model", "dsh_effort", "ai_vision")


_page = [None, ""]


def page_version():
    """网页文件的版本（内容算出来的）：开着的页面拿它和自己的比，不一样就提示刷新。只重启、网页没改的不会变。"""
    path = os.path.join(WEB_DIR, "index.html")
    st = os.stat(path)
    if _page[0] != (st.st_mtime_ns, st.st_size):
        with open(path, "rb") as f:
            _page[:] = [(st.st_mtime_ns, st.st_size), hashlib.md5(f.read()).hexdigest()[:12]]
    return _page[1]


def public_settings(settings):
    """发给网页的设置：API Key 不回传，只告诉页面“已经保存过”。"""
    from promptedit import CATEGORIES, DEFAULT_FILTERS
    d = dict(settings)
    d["edit_categories"] = [{"key": k, "name": label, "hint": hint, "default": k in DEFAULT_FILTERS}
                            for k, (label, hint) in CATEGORIES.items()]
    key = d.pop("api_key", "") or ""
    d["api_key_set"] = bool(key)
    d["api_key_hint"] = (key[:3] + "…" + key[-4:]) if len(key) > 10 else ("已保存" if key else "")
    nk = d.pop("nai_token", "") or ""
    d["nai_token_set"] = bool(nk)
    d["nai_token_hint"] = (nk[:4] + "…" + nk[-4:]) if len(nk) > 12 else ("已保存" if nk else "")
    tc = d.pop("takoma_code", "") or ""
    d["takoma_code_set"] = bool(tc)
    d["takoma_code_hint"] = (tc[:4] + "-…-" + tc[-4:]) if len(tc) >= 16 else ("已保存" if tc else "")
    return d


def merged_ai_cfg(settings, form):
    """设置页里“测试”“获取模型列表”用：表单里填的覆盖已保存的；Key 留空就用已保存的。"""
    cfg = dict(settings)
    for k in AI_FORM_KEYS:
        if k in form and form[k] is not None:
            if k == "api_key" and not str(form[k]).strip():
                continue
            cfg[k] = form[k]
    return cfg


def meta_reply(content):
    """图片内容 → 给网页的元数据。"""
    import imgmeta
    m = imgmeta.read_meta(content)
    if m is None:
        return {"ok": False, "message": "这个文件不是图片，或者是不认识的格式"}
    return {"ok": True, "bytes": len(content), **m}


_dropped = {}     # 拖进来的打乱过的图，还原后的那份只放在内存里，留最近几张


def inspect_reply(content):
    """拖进来的图：读元数据；是打乱过的就还原，元数据从还原后的图里读。"""
    m = meta_reply(content)
    if not m["ok"] or (m["source"] != "none" and content[:4] != b"\x89PNG"):
        return m
    png = untangle.restore(content)
    got = meta_reply(png) if png else None
    if not got or not got["ok"] or (m["source"] != "none" and got["source"] == "none"):
        return m
    key = hashlib.md5(content).hexdigest()
    _dropped.pop(key, None)
    _dropped[key] = png
    for k in list(_dropped)[:-4]:
        _dropped.pop(k, None)
    return {**got, "mix": 1, "plain": key, "orig": {**m, "mix": 2, "plain": key}}


def make_handler(app):
    store = app.store

    class H(BaseHTTPRequestHandler):
        def setup(self):
            super().setup()
            try:
                self.request.settimeout(30)
            except OSError:
                pass

        def log_message(self, *a):
            pass

        # ---------------- helpers
        def _send(self, code, body, ctype="application/json; charset=utf-8", extra=None):
            if isinstance(body, (dict, list)):
                body = json.dumps(body, ensure_ascii=False)
            if isinstance(body, str):
                body = body.encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(body)))
            extra = dict(extra or {})
            self.send_header("Cache-Control", extra.pop("Cache-Control", "no-store"))
            for k, v in extra.items():
                self.send_header(k, v)
            self.end_headers()
            self.wfile.write(body)

        def _send_file(self, path, ctype, download_name, cleanup=False):
            """流式发送大文件（如含图 Excel、GB 级卡片迁移包），避免占满内存。"""
            try:
                try:
                    self.request.settimeout(300)
                except OSError:
                    pass
                size = os.path.getsize(path)
                self.send_response(200)
                self.send_header("Content-Type", ctype)
                self.send_header("Content-Length", str(size))
                self.send_header("Cache-Control", "no-store")
                self.send_header("Content-Disposition", f"attachment; filename*=UTF-8''{quote(download_name)}")
                self.end_headers()
                with open(path, "rb") as f:
                    while True:
                        buf = f.read(1024 * 1024)
                        if not buf:
                            break
                        self.wfile.write(buf)
            finally:
                if cleanup:
                    try:
                        if os.path.exists(path):
                            os.remove(path)
                    except OSError:
                        pass

        def _thumb(self, q):
            """缩略图：列表、卡片、详情用小图，点开看大图才用原图。生成一次存在 data/thumbs，以后直接用。"""
            import re as _re
            size = max(64, min(1200, int(q.get("s") or 160)))
            md5, name = (q.get("md5") or "").lower(), q.get("file") or ""
            src = key = None
            if _re.fullmatch(r"[0-9a-f]{32}", md5):
                plain = q.get("p") == "1"
                src, key = app.linker.shown_path(md5, plain), md5 + ("_p" if plain else "")
            elif name:
                src = app.nai.path_of(name)
                key = "pv_" + hashlib.md5(name.encode("utf-8")).hexdigest()[:16] if src else None
            if not src:
                return self._send(404, {"error": "not found"})
            import paths
            out = os.path.join(paths.thumbs_dir(os.path.dirname(store.path)), f"{key}_{size}.jpg")
            try:
                if not os.path.exists(out) or os.path.getmtime(out) < os.path.getmtime(src):
                    from PIL import Image, ImageOps
                    with Image.open(src) as im:
                        im = ImageOps.exif_transpose(im)
                        if im.mode not in ("RGB", "L"):
                            bg = Image.new("RGB", im.size, (255, 255, 255))
                            im = im.convert("RGBA")
                            bg.paste(im, mask=im.split()[-1])
                            im = bg
                        w, h = im.size
                        # 小图（列表里裁成正方形）按短边缩，大图按长边缩
                        scale = size / (min(w, h) if size <= 240 else max(w, h))
                        if scale < 1:
                            im = im.resize((max(1, round(w * scale)), max(1, round(h * scale))), Image.LANCZOS)
                        os.makedirs(os.path.dirname(out), exist_ok=True)
                        im.convert("RGB").save(out, "JPEG", quality=85)
                with open(out, "rb") as f:
                    return self._send(200, f.read(), "image/jpeg", {"Cache-Control": "private, max-age=86400"})
            except Exception as e:
                log.info("缩略图生成失败 %s：%s", src, e)
                with open(src, "rb") as f:   # 做不了缩略图就直接给原图
                    return self._send(200, f.read(), "image/png" if src.lower().endswith(".png") else "image/jpeg")

        def _trusted(self, post):
            """只接受本机这个页面发来的请求，挡住其他网站偷偷调接口（比如把接口地址改到别人服务器）。"""
            port = self.server.server_address[1]
            ok_hosts = {f"127.0.0.1:{port}", f"localhost:{port}"}
            if (self.headers.get("Host") or "") not in ok_hosts:
                return False
            origin = self.headers.get("Origin")
            if origin and origin not in {f"http://{h}" for h in ok_hosts}:
                return False
            ctype = self.headers.get("Content-Type") or ""
            path_only = urlparse(self.path).path
            if post and path_only in ("/api/inspect", "/api/cards/upload") and ctype == "application/octet-stream":
                return True              # 拖进来的图片 / 卡片迁移包：直接发文件内容（别的网站发不了这种类型）
            if post and not ctype.startswith("application/json"):
                return False
            return True

        def _json_body(self):
            n = int(self.headers.get("Content-Length") or 0)
            if not n:
                return {}
            return json.loads(self.rfile.read(n).decode("utf-8"))

        # ---------------- GET
        def do_GET(self):
            u = urlparse(self.path)
            q = {k: v[0] for k, v in parse_qs(u.query).items()}
            if not self._trusted(post=False):
                return self._send(403, {"error": "forbidden"})
            try:
                if u.path in ("/", "/index.html"):
                    ver = page_version()      # 先记版本再读内容：正好在这一下改了，最多多提示一次，不会漏
                    with open(os.path.join(WEB_DIR, "index.html"), "rb") as f:
                        page = f.read().replace(b'<body data-ver="">', f'<body data-ver="{ver}">'.encode())
                    # 图标地址带上图标文件的修改时间：换了图标，地址就变，浏览器一定会重新下载，不会卡在旧图标上
                    try:
                        v = str(int(os.path.getmtime(os.path.join(WEB_DIR, "icon.png"))))
                        page = page.replace(b"?v=round", b"?v=" + v.encode())
                    except OSError:
                        pass
                    return self._send(200, page, "text/html; charset=utf-8")
                if u.path in ("/favicon.ico", "/icon.png"):   # 网页标签图标（用 make_icon.py 生成）
                    path = os.path.join(os.path.dirname(WEB_DIR), "icon.ico") if u.path == "/favicon.ico" else os.path.join(WEB_DIR, "icon.png")
                    if not os.path.exists(path):
                        return self._send(404, {"error": "not found"})
                    with open(path, "rb") as f:
                        return self._send(200, f.read(), "image/x-icon" if u.path == "/favicon.ico" else "image/png",
                                          {"Cache-Control": "private, max-age=3600"})
                if u.path == "/api/status":
                    c = app.collector.status
                    ver = dict(store.version)
                    if getattr(app, "_counts_ver", None) != ver["prompts"]:  # 只有提示词相关数据变了才重算
                        app._counts_cache = {"counts": store.counts(), "stats": store.stats()}
                        app._counts_ver = ver["prompts"]
                    app._counts_cache["counts"]["messages"] = store.msg_count
                    app._counts_cache["stats"]["messages"] = store.msg_count
                    import autostart
                    return self._send(200, {
                        "version": ver,
                        "page": page_version(),
                        "counts": app._counts_cache["counts"],
                        "db_size": store.db_size(),
                        "stats": app._counts_cache["stats"],
                        "renames": app.renames(),
                        "away": app.hide_state(),
                        "autostart": autostart.is_enabled(),
                        "collector": {
                            "running": c["running"], "last_scan": c["last_scan"], "scan_ms": c["scan_ms"],
                            "windows": c["windows"], "skipped": c["skipped"], "keeps_drawing": c["keeps_drawing"], "qq_count": c["qq_count"], "std_qq": c["std_qq"], "qqs": c.get("qqs", []), "qq_running": c["qq_running"], "error": c["error"],
                        },
                        "ai": {**app.ai.status, "pending": store.ai_pending_count(), "oldest_pending": store.ai_pending_oldest(),
                               "flush": bool(getattr(app, "ai_flush", False)),
                               "today": store.ai_today_count(), "daily_limit": int(app.settings.get("ai_daily_limit") or 0),
                               "daily_reached": app.ai_daily_reached()},
                        "settings": public_settings(app.settings),
                        "guard": dict(app.guard.status),
                        "images": {**app.cache.status, **app.linker.status},
                        "nai": {**app.nai.status, "mode": app.settings.get("nai_mode", "off"), "ready": bool(app.nai.token()),
                                "provider": app.nai.provider(),
                                "auto_today": store.nai_auto_today_count(),
                                "daily_limit": int(app.settings.get("nai_auto_per_day") or 0),
                                "daily_reached": app.nai_daily_reached()},
                        "update": app.updater.status() if getattr(app, "updater", None) else None,
                        "now": time.time(),
                        "started": app.started,
                    })
                if u.path == "/api/list":
                    view = q.get("view", "yes")
                    lim, off = min(int(q.get("limit", 200)), 1000), int(q.get("offset", 0))
                    if view == "all":
                        return self._send(200, store.query_messages(q.get("q", "").strip(), q.get("chat", ""), lim, off))
                    return self._send(200, store.query_prompts(
                        view, q.get("q", "").strip(), q.get("chat", ""),
                        int(q.get("since") or 0), q.get("sort", "new"), lim, off, q.get("full") == "1",
                        int(q.get("jump") or 0), int(q.get("newer") or 0), q.get("pic", "")))
                if u.path == "/api/image":
                    import re as _re
                    md5 = (q.get("md5") or "").lower()
                    if not _re.fullmatch(r"[0-9a-f]{32}", md5):
                        return self._send(400, {"error": "bad md5"})
                    path = app.linker.shown_path(md5, q.get("p") == "1")
                    if not path:
                        return self._send(404, {"error": "not found"})
                    ext = os.path.splitext(path)[1].lower()
                    ctype = {".png": "image/png", ".gif": "image/gif", ".webp": "image/webp", ".bmp": "image/bmp"}.get(ext, "image/jpeg")
                    with open(path, "rb") as f:
                        return self._send(200, f.read(), ctype, {"Cache-Control": "private, max-age=86400"})
                if u.path == "/api/thumb":
                    return self._thumb(q)
                if u.path == "/api/meta":         # 大图右边的元数据：群友的图用 md5，生成的图用文件名
                    import re as _re
                    md5 = (q.get("md5") or "").lower()
                    if md5:
                        path = app.linker.shown_path(md5, q.get("p") == "1") if _re.fullmatch(r"[0-9a-f]{32}", md5) else None
                    else:
                        path = app.nai.path_of(q.get("file") or q.get("key") or "")
                    if not path:
                        return self._send(404, {"ok": False, "message": "找不到这张图"})
                    with open(path, "rb") as f:
                        return self._send(200, {**meta_reply(f.read()), "mix": store.img_meta.get(md5, ("", "", 0))[2]})
                if u.path == "/api/inspect-image":      # 拖进来的图还原后的样子
                    png = _dropped.get(q.get("k") or "")
                    return self._send(200, png, "image/png") if png else self._send(404, {"error": "not found"})
                if u.path == "/api/preview-image":
                    path = app.nai.path_of(q.get("file") or q.get("key") or "")
                    if not path:
                        return self._send(404, {"error": "not found"})
                    with open(path, "rb") as f:
                        return self._send(200, f.read(), "image/png", {"Cache-Control": "private, max-age=86400"})
                if u.path == "/api/ai/usage":
                    return self._send(200, store.ai_usage())
                if u.path == "/api/nai/usage":
                    return self._send(200, store.nai_usage())
                if u.path == "/api/stats/collect":
                    return self._send(200, store.collect_stats())
                if u.path == "/api/detail":
                    d = store.detail(int(q.get("id", 0)))
                    return self._send(200 if d else 404, d or {"error": "not found"})
                if u.path == "/api/prompts":
                    rows = store.list_prompts(
                        q=q.get("q", "").strip(), chat=q.get("chat", ""),
                        fav=q.get("fav") == "1", show=q.get("show", "yes"), limit=int(q.get("limit", 500)))
                    return self._send(200, rows)
                if u.path == "/api/messages":
                    return self._send(200, store.recent_messages(int(q.get("limit", 300)), q.get("chat", "")))
                if u.path == "/api/filters":
                    return self._send(200, {"chats": store.chats_with_prompts()})
                if u.path == "/api/export":
                    return self._export(q.get("fmt", "md"), q.get("fav") == "1")
                return self._send(404, {"error": "not found"})
            except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError, TimeoutError):
                return
            except Exception as e:
                log.exception("GET %s", self.path)
                try:
                    return self._send(500, {"error": str(e)})
                except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError, TimeoutError):
                    return

        def _export(self, fmt, fav_only):
            import transfer
            data_dir = os.path.dirname(store.path) if store.path and store.path != ":memory:" else app.data_dir
            if fmt == "txt":
                body, name = transfer.export_txt(store, fav_only=fav_only)
                return self._send(200, body, "text/plain; charset=utf-8",
                                  {"Content-Disposition": f"attachment; filename*=UTF-8''{quote(name)}"})
            if fmt == "xlsx":
                try:
                    self.request.settimeout(300)
                except OSError:
                    pass
                tmp_path, name = transfer.export_excel(store, data_dir, app.nai, app.linker, fav_only=fav_only)
                return self._send_file(
                    tmp_path,
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                    name,
                    cleanup=True,
                )
            if fmt == "cards":
                try:
                    self.request.settimeout(300)
                except OSError:
                    pass
                tmp_path, name, _ = transfer.export_cards_package(store, data_dir, app.nai, app.linker, fav_only=fav_only)
                return self._send_file(tmp_path, "application/zip", name, cleanup=True)
            rows = store.list_prompts(show="yes", fav=fav_only, limit=100000)
            stamp = time.strftime("%Y%m%d_%H%M")
            fmt_time = lambda r: time.strftime("%Y-%m-%d %H:%M", time.localtime(r["ts"] or r["captured_at"]))
            if fmt == "csv":
                buf = io.StringIO()
                w = csv.writer(buf)
                w.writerow(["时间", "群", "发送者", "标题", "概括", "关键词", "备注", "提示词原文", "收藏", "出现次数"])
                for r in rows:
                    w.writerow([fmt_time(r), r["chat"], r["sender"], r["title"], r["summary"],
                                "、".join(r["tags"]), r.get("note") or "", r["text"], "是" if r["fav"] else "", r["dup_count"]])
                body = "\ufeff" + buf.getvalue()  # 带 BOM，Excel 直接打开不乱码
                name, ctype = f"提示词_{stamp}.csv", "text/csv; charset=utf-8"
            elif fmt == "json":
                body = json.dumps(rows, ensure_ascii=False, indent=2)
                name, ctype = f"提示词_{stamp}.json", "application/json; charset=utf-8"
            else:
                out = [f"# 群友提示词合集（{time.strftime('%Y-%m-%d %H:%M')} 导出，共 {len(rows)} 条）\n"]
                for r in rows:
                    out.append(f"## {r['title'] or '提示词'}\n")
                    out.append(f"- 群：{r['chat']}　｜　发送者：{r['sender']}　｜　时间：{fmt_time(r)}")
                    if r["tags"]:
                        out.append(f"- 关键词：{'、'.join(r['tags'])}")
                    if r["summary"]:
                        out.append(f"- 概括：{r['summary']}")
                    if r.get("note"):
                        out.append(f"- 备注：{r['note']}")
                    out.append("\n```text\n" + r["text"].replace("```", "ˋˋˋ") + "\n```\n")
                body = "\n".join(out)
                name, ctype = f"提示词_{stamp}.md", "text/markdown; charset=utf-8"
            return self._send(200, body, ctype,
                              {"Content-Disposition": f"attachment; filename*=UTF-8''{quote(name)}"})

        # ---------------- POST
        def do_POST(self):
            u = urlparse(self.path)
            if not self._trusted(post=True):
                return self._send(403, {"error": "forbidden"})
            try:
                if u.path == "/api/inspect":      # 拖图片进来看元数据：只看，不存
                    n = int(self.headers.get("Content-Length") or 0)
                    if not 0 < n <= 200 * 1024 * 1024:
                        self.close_connection = True
                        return self._send(200, {"ok": False, "message": "图片太大了（最多 200 MB）" if n else "这个文件是空的"})
                    return self._send(200, inspect_reply(self.rfile.read(n)))
                if u.path == "/api/cards/upload":  # 拖入或选择卡片迁移包：流式落盘 + 解析预览（支持 GB 级大包）
                    import transfer
                    import uuid
                    q = {k: v[0] for k, v in parse_qs(u.query).items()}
                    n = int(self.headers.get("Content-Length") or 0)
                    max_bytes = 8 * 1024 * 1024 * 1024
                    if not 0 < n <= max_bytes:
                        self.close_connection = True
                        return self._send(200, {"ok": False, "message": "文件太大了（最多 8 GB）" if n else "这个文件是空的"})
                    try:
                        self.request.settimeout(300)
                    except OSError:
                        pass
                    data_dir = os.path.dirname(store.path) if store.path and store.path != ":memory:" else app.data_dir
                    transfer.cleanup_stale_staging(data_dir)
                    tok = uuid.uuid4().hex[:24]
                    staged = os.path.join(transfer.staging_dir(data_dir), tok + ".pkg")
                    left = n
                    try:
                        with open(staged, "wb") as f:
                            while left > 0:
                                chunk = self.rfile.read(min(transfer.CHUNK_SIZE, left))
                                if not chunk:
                                    break
                                f.write(chunk)
                                left -= len(chunk)
                        if left > 0:
                            raise ValueError("上传中断，文件不完整，请再试一次")
                        summary = transfer.inspect_card_package(staged, store, filename=q.get("name") or "")
                        return self._send(200, {"ok": True, "token": tok, "summary": summary})
                    except Exception as e:
                        try:
                            if os.path.exists(staged):
                                os.remove(staged)
                        except OSError:
                            pass
                        return self._send(200, {"ok": False, "message": str(e)})
                data = self._json_body()
                if u.path == "/api/cards/import":
                    import re as _re
                    import transfer
                    tok = str(data.get("token") or "").strip().lower()
                    mode = str(data.get("mode") or "merge").strip().lower()
                    if not _re.fullmatch(r"[0-9a-f]{24}", tok):
                        return self._send(200, {"ok": False, "message": "导入会话无效，请重新选择或拖入文件"})
                    data_dir = os.path.dirname(store.path) if store.path and store.path != ":memory:" else app.data_dir
                    staged = os.path.join(transfer.staging_dir(data_dir), tok + ".pkg")
                    if not os.path.isfile(staged):
                        return self._send(200, {"ok": False, "message": "临时文件已失效，请重新选择或拖入文件"})
                    try:
                        self.request.settimeout(300)
                    except OSError:
                        pass
                    try:
                        res = transfer.import_card_package(staged, store, data_dir, mode=mode)
                        try:
                            if os.path.exists(staged):
                                os.remove(staged)
                        except OSError:
                            pass
                        return self._send(200, res)
                    except Exception as e:
                        log.exception("卡片迁移包导入失败")
                        return self._send(200, {"ok": False, "message": str(e)})
                if u.path == "/api/cards/cancel":
                    import re as _re
                    import transfer
                    tok = str(data.get("token") or "").strip().lower()
                    if _re.fullmatch(r"[0-9a-f]{24}", tok):
                        data_dir = os.path.dirname(store.path) if store.path and store.path != ":memory:" else app.data_dir
                        staged = os.path.join(transfer.staging_dir(data_dir), tok + ".pkg")
                        try:
                            if os.path.exists(staged):
                                os.remove(staged)
                        except OSError:
                            pass
                    return self._send(200, {"ok": True})
                if u.path == "/api/untangle":     # 大图里的「不还原 / 解混淆」
                    import re as _re
                    md5 = str(data.get("md5") or "").lower()
                    ok = bool(_re.fullmatch(r"[0-9a-f]{32}", md5)) and app.linker.set_plain(md5, data.get("on") is True)
                    return self._send(200, {"ok": ok, "message": "" if ok else "这张图没有还原过"})
                if u.path == "/api/image-back":     # 详情里「放回卡片」：AI 觉得不相关的图，你说要
                    from imgcheck import put_back
                    n = put_back(store, int(data.get("id") or 0), str(data.get("md5") or "").lower())
                    return self._send(200, {"ok": bool(n)})
                if u.path == "/api/nai/check":
                    prov = data.get("provider") or app.settings.get("nai_provider") or "nai"
                    return self._send(200, app.nai.check(prov, (data.get("key") or "").strip() or None))
                if u.path == "/api/preview":
                    if app.settings.get("nai_mode", "off") == "off":
                        return self._send(200, {"ok": False, "message": "先在设置 → NAI 生成里打开"})
                    if not app.nai.token():
                        need = "Takoma 登录码" if app.nai.provider() == "takoma" else "NovelAI 的 API Token"
                        return self._send(200, {"ok": False, "message": f"先在设置里填 {need}"})
                    if app.nai.status.get("anlas_stop"):
                        return self._send(200, {"ok": False, "message": app.nai.status["anlas_stop"]})
                    raw = bool(data.get("raw"))
                    if not raw and app.settings.get("nai_edit_mode", "off") != "off":
                        from promptedit import configuration_issue, needs_ai
                        error = configuration_issue(app.settings)
                        if error or (needs_ai(app.settings) and not app.ai.available()):
                            return self._send(200, {"ok": False, "message": error or "请先在「AI 判断」里接入可用的模型"})
                    return self._send(200, app.queue_preview(int(data["id"]), raw=raw))
                if u.path == "/api/ai/flush":   # 待定页「现在就判断」：排队的消息不等攒够，马上交给 AI
                    if not app.ai.available():
                        return self._send(200, {"ok": False, "message": "AI 现在用不了，到设置 → AI 判断里看看"})
                    app.ai.clear_auth_error()
                    app.ai_flush = True
                    return self._send(200, {"ok": True})
                if u.path == "/api/takoma_focus":   # 左上角 Takoma 按钮：已开着就切过去，没开再新开
                    import takoma
                    return self._send(200, takoma.focus(app.settings))
                if u.path == "/api/nai/preview-prompt":   # 设置页「试一试」：按表单里的设置整理提示词，不出图、不联网
                    from nai import preview as nai_preview, NaiError
                    s2 = dict(app.settings)
                    s2.update({k: v for k, v in (data.get("form") or {}).items()
                               if k.startswith("nai_") and k not in ("nai_token", "nai_mode")})
                    try:
                        return self._send(200, nai_preview(s2, str(data.get("text") or "")))
                    except NaiError as e:
                        return self._send(200, {"ok": False, "message": str(e)})
                if u.path == "/api/nai/resume":   # 用户确认后恢复出图（Anlas 从现在的余额重新比）
                    app.nai.resume()
                    return self._send(200, {"ok": True})
                if u.path == "/api/update/check":
                    if not getattr(app, "updater", None):
                        return self._send(200, {"ok": False, "message": "更新模块未加载"})
                    app.updater.check_now()
                    return self._send(200, {"ok": True, "update": app.updater.status()})
                if u.path == "/api/update/install":
                    if not getattr(app, "updater", None):
                        return self._send(200, {"ok": False, "message": "更新模块未加载"})
                    # 安装前再核对一次最新版本，确保装的是最新包
                    app.updater.check_now()
                    res = app.updater.start_install(silent=False, port=getattr(app, "_actual_port", 8765))
                    return self._send(200, {**res, "update": app.updater.status()})
                if u.path == "/api/ai/test":
                    return self._send(200, app.ai.test(merged_ai_cfg(app.settings, data)))
                if u.path == "/api/ai/models":
                    try:
                        r = app.ai.list_models(merged_ai_cfg(app.settings, data), fresh=bool(data.get("fresh")))
                        out = {"ok": True, **r} if isinstance(r, dict) else {"ok": True, "models": r}
                    except Exception as e:
                        out = {"ok": False, "message": str(e)[:400]}
                    out["cli"] = app.ai.cli_info()
                    return self._send(200, out)
                if u.path == "/api/ai/agent-update":   # 更新命令行版：start = 用户点了「更新」；不带 = 看进度
                    from ai import AGENT_GUIDE
                    if data.get("kind") not in AGENT_GUIDE:
                        return self._send(400, {"ok": False, "message": "未知的 AI"})
                    return self._send(200, app.ai.update_cli(data["kind"], data.get("start") is True))
                if u.path in ("/api/ai/agent-status", "/api/ai/agent-open"):
                    from ai import AGENT_GUIDE
                    kind = data.get("kind")
                    if kind not in AGENT_GUIDE:
                        return self._send(400, {"ok": False, "message": "未知的 AI"})
                    try:
                        if u.path.endswith("status"):
                            return self._send(200, {"ok": True, **app.ai.agent_status(kind, bool(data.get("fresh")))})
                        if data.get("step") not in ("install", "login"):
                            return self._send(400, {"ok": False, "message": "未知步骤"})
                        app.ai.open_agent_window(kind, data["step"])
                        return self._send(200, {"ok": True})
                    except Exception as e:
                        return self._send(200, {"ok": False, "message": str(e)[:300]})
                if u.path == "/api/preview-delete":
                    return self._send(200, app.delete_preview(int(data.get("id") or 0), str(data.get("file") or "")))
                if u.path == "/api/copy-stripped":
                    import re as _re
                    import stripmeta
                    md5, fname = (str(data.get("md5") or "")).lower(), str(data.get("file") or "")
                    src = None
                    if _re.fullmatch(r"[0-9a-f]{32}", md5):
                        src = app.linker.shown_path(md5, bool(data.get("plain")))
                    elif fname:
                        src = app.nai.path_of(fname)
                    if not src:
                        return self._send(200, {"ok": False, "message": "找不到这张图片文件"})
                    return self._send(200, stripmeta.copy_stripped_to_clipboard(src, os.path.dirname(store.path)))
                if u.path == "/api/mark":
                    return self._mark(data)
                if u.path == "/api/settings":
                    if "api_extra" in data and str(data["api_extra"] or "").strip():
                        try:
                            from ai import parse_extra
                            parse_extra(data["api_extra"])
                        except Exception as e:
                            return self._send(200, {"ok": False, "message": f"额外参数不是合法的 JSON：{e}"})
                    if data.pop("api_key_clear", False):
                        app.settings["api_key"] = ""
                    if data.pop("nai_token_clear", False):
                        app.settings["nai_token"] = ""
                    if data.pop("takoma_code_clear", False):
                        app.settings["takoma_code"] = ""
                    if str(data.get("takoma_code") or "").strip():
                        from nai import normalize_takoma_code
                        code = normalize_takoma_code(data["takoma_code"])
                        if not code:
                            return self._send(200, {"ok": False, "message": "Takoma 登录码格式不对，应该是 XXXX-XXXX-XXXX-XXXX（16 位字母数字）"})
                        data["takoma_code"] = code
                    if "nai_edit_mode" in data or "nai_edit_filters" in data or "nai_edit_fallback" in data:
                        from promptedit import CATEGORIES, FALLBACKS, MODES
                        if "nai_edit_mode" in data and data.get("nai_edit_mode", "off") not in ("off", *MODES):
                            return self._send(200, {"ok": False, "message": "请检查 NAI 生图替换方式"})
                        if "nai_edit_fallback" in data and data.get("nai_edit_fallback") not in FALLBACKS:
                            return self._send(200, {"ok": False, "message": "请检查换角色失败后的处理方式"})
                        if "nai_edit_filters" in data:
                            selected = data["nai_edit_filters"]
                            if not isinstance(selected, list) or not all(isinstance(k, str) and k in CATEGORIES for k in selected):
                                return self._send(200, {"ok": False, "message": "请检查 NAI 标签分类"})
                            data["nai_edit_filters"] = [k for k in CATEGORIES if k in selected]
                    if "ai_vision" in data:
                        data["ai_vision"] = data["ai_vision"] is True
                        if data["ai_vision"] and not app.settings.get("ai_vision"):
                            app.settings["ai_vision_since"] = int(time.time())   # 只核对打开之后收到的
                    if data.get("nai_mode") == "auto" and app.settings.get("nai_mode") != "auto":
                        app.settings["nai_auto_since"] = int(time.time())   # 只给打开自动模式之后收到的提示词生成
                    if any(k in data and str(data[k] or "").strip() and data[k] != app.settings.get(k)
                           for k in ("nai_mode", "nai_token", "takoma_code", "nai_provider")):
                        app.nai.status["auto_paused"] = ""   # 改了模式 / 密钥 / 服务商，才重新开始自动生成
                    if any(k in data and str(data[k] or "").strip() and data[k] != app.settings.get(k)
                           for k in ("nai_token", "takoma_code", "nai_provider")):
                        app.nai.resume()    # 换了账号：之前那个账号的“Anlas 变少”、余额基准都不再算数
                    for k, v in data.items():
                        if k not in EDITABLE:
                            continue
                        if k in ("api_key", "nai_token", "takoma_code") and not str(v or "").strip():
                            continue  # 留空 = 不修改已保存的 Key / Token
                        if k == "screen_guard":
                            from screenguard import mode_of
                            v = mode_of(v)
                        if k in ("ai_batch", "ai_wait"):   # 判断节奏：条数 1～50，等待 0～120 分钟（存的是秒）
                            try:
                                v = max(1, min(50, int(v))) if k == "ai_batch" else max(0, min(7200, int(round(float(v)))))
                            except (TypeError, ValueError):
                                continue
                        if k in ("ai_daily_limit", "nai_auto_per_day"):   # 每天上限：0 = 不限，最多 10000
                            try:
                                v = max(0, min(10000, int(v)))
                            except (TypeError, ValueError):
                                continue
                        if k == "nai_auto_user_window":   # 同用户防刷屏窗口（秒）：0 ~ 24 小时
                            try:
                                v = max(0, min(86400, int(round(float(v)))))
                            except (TypeError, ValueError):
                                continue
                        if k == "nai_auto_user_limit":    # 同用户窗口内最多自动生图张数：0 = 不限，最多 100
                            try:
                                v = max(0, min(100, int(v)))
                            except (TypeError, ValueError):
                                continue
                        if k == "auto_purge_days":
                            try:
                                v = max(0, min(365, int(v)))
                            except (TypeError, ValueError):
                                continue
                        if k == "auto_update_mode":
                            v = v if v in ("silent", "notify", "off") else "silent"
                        if k == "skip_update_version":
                            v = str(v or "").strip()[:32]
                        if k in ("ai_fallback_1", "ai_fallback_2"):
                            v = v if v in ("", "claude_code", "codex", "antigravity", "dsh", "openai") else ""
                        app.settings[k] = v.strip() if isinstance(v, str) and k.startswith("api_") else v
                    if "ai_backend" in data:
                        app.settings["ai_enabled"] = data["ai_backend"] != "none"
                    app.settings.save()
                    app.ai.refresh()
                    return self._send(200, {"ok": True, "settings": public_settings(app.settings)})
                if u.path == "/api/clear-excluded":
                    n = store.tombstone(store.excluded_ids())
                    return self._send(200, {"ok": True, "deleted": n})
                if u.path == "/api/purge":
                    days = max(1, int(data.get("days", 30)))
                    n = store.purge_chatter(days)
                    return self._send(200, {"ok": True, "deleted": n, "db_size": store.db_size()})
                if u.path == "/api/reveal-image":
                    import re as _re
                    import subprocess as _sp
                    md5 = str(data.get("md5") or "").lower()
                    path = None
                    if _re.fullmatch(r"[0-9a-f]{32}", md5):      # 显示的是哪份就打开哪份
                        path = (store.img_meta.get(md5, ("", "", 0))[2] == 1 and app.linker.plain_path(md5)) or app.linker.saved_path(md5)
                    if not path:
                        return self._send(404, {"ok": False})
                    _sp.Popen(["explorer", "/select,", os.path.normpath(path)])
                    return self._send(200, {"ok": True})
                if u.path == "/api/windows/restore":   # 「监听 N 个窗口」里：带 hwnd = 只把这个切到前台；不带 = 最小化的全部点开
                    h = data.get("hwnd")
                    if h and int(h) in app.collector.windows:      # 藏着的先放回来；不知怎么跑到屏幕外的也挪回来
                        app.hider.show({int(h)})
                        app.hider.rescue(int(h))
                    n = app.collector.open_windows(int(h) if h else None)
                    if h and n:
                        app.flash(int(h))       # 闪一圈边框，好找是哪个（全部点开时不闪）
                    return self._send(200, {"ok": bool(n) or not h, "restored": n})
                if u.path == "/api/qq/open":   # 用「挡住也刷新」的方式打开 QQ；replace = 确认关掉现在开着的标准 QQ
                    return self._send(200, app.qq.open(data.get("replace") is True))
                if u.path == "/api/windows/hide":   # 群窗口全部藏到屏幕外 / 全部放回来
                    h = data.get("hwnd")
                    return self._send(200, app.hide_windows(data.get("on") is True, int(h) if h else None))
                if u.path == "/api/chats/rename":   # 监听列表里的「疑似改名」：merge = 并过来；否则 = 不是同一个群
                    return self._send(200, app.decide_rename(str(data.get("old") or ""), str(data.get("new") or ""), data.get("merge") is True))
                if u.path == "/api/open-folder":
                    import paths
                    sub = str(data.get("sub") or "")
                    base = os.path.dirname(store.path)
                    if sub in ("手动生成", "自动生成"):
                        target = os.path.join(paths.previews_dir(base), sub)
                    elif sub == "群友原图":
                        target = paths.images_dir(base)
                    elif sub == "混淆还原图":
                        target = paths.restored_dir(base)
                    elif sub == "运行日志":
                        target = paths.logs_dir(base)
                    else:
                        target = base
                    os.makedirs(target, exist_ok=True)
                    os.startfile(target)
                    return self._send(200, {"ok": True})
                if u.path == "/api/autostart":
                    import autostart
                    ok, msg = autostart.set_enabled(data.get("enabled") is True)
                    return self._send(200, {"ok": ok, "enabled": autostart.is_enabled(), "message": msg})
                if u.path == "/api/quit":
                    self._send(200, {"ok": True})
                    app.shutdown()
                    threading.Timer(0.5, lambda: os._exit(0)).start()
                    return
                return self._send(404, {"error": "not found"})
            except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError, TimeoutError):
                return
            except Exception as e:
                log.exception("POST %s", self.path)
                try:
                    return self._send(500, {"error": str(e)})
                except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError, TimeoutError):
                    return

        def _mark(self, data):
            rid, action = int(data["id"]), data["action"]
            row = store.get(rid)
            if not row:
                return self._send(404, {"error": "no such message"})
            if action == "delete":
                if row.get("is_prompt") != 0:
                    return self._send(200, {"ok": False, "message": "只能删除已排除的条目"})
                ids = [i for i in store.same_hash_ids(rid) if (store.get(i) or {}).get("is_prompt") == 0]
                n = store.tombstone(ids)
                return self._send(200, {"ok": True, "deleted": n})
            if action == "edit":
                f = {}
                for k in ("title", "summary", "note"):
                    if k in data:
                        f[k] = str(data[k] or "").strip()[:2000]
                if "tags" in data:
                    tg = data["tags"]
                    if isinstance(tg, str):
                        import re as _re
                        tg = [t for t in _re.split(r"[,，、;；\s]+", tg) if t]
                    f["tags"] = [str(t)[:20] for t in tg][:12]
                from imgcheck import keep_local_images
                with store.lock:
                    for i in store.same_hash_ids(rid):
                        fields = f.copy()
                        keep_local_images(store.get(i), fields)
                        store.update(i, **fields)
                return self._send(200, {"ok": True})
            with store.lock:
                same = [r[0] for r in store.db.execute("SELECT id FROM messages WHERE text_hash=?", (row["text_hash"],))]
            for i in same or [rid]:
                if action in ("fav", "unfav"):
                    store.update(i, fav=1 if action == "fav" else 0, fav_at=int(time.time()) if action == "fav" else None)
                elif action == "yes":
                    current = store.get(i) or row
                    pending = bool(missing_card_fields(current)) and app.ai.available()
                    store.update(i, is_prompt=1, judged_by="user", category=CAT,
                                 ai_state="pending" if pending else "none", ai_tries=0, ai_error="")
                elif action == "no":
                    f = {"is_prompt": 0, "judged_by": "user", "fav": 0, "ai_error": ""}
                    if (store.get(i) or {}).get("ai_state") == "pending":
                        f["ai_state"] = "none"      # 你已经定了，不用再送去问 AI
                    store.update(i, **f)
                elif action == "reai":
                    store.update(i, ai_state="pending", ai_tries=0, ai_error="")
            return self._send(200, {"ok": True})

    return H


class _HTTPServer(ThreadingHTTPServer):
    request_queue_size = 64
    daemon_threads = True


def _bind_server(app, port):
    httpd = _HTTPServer(("127.0.0.1", port), make_handler(app))
    try:
        httpd.socket.set_inheritable(False)   # 禁止子进程继承监听句柄，防止端口变僵尸
    except OSError:
        pass
    return httpd


def create_server(app, preferred_port, probe_self=None, max_alt=35):
    """尝试绑定首选端口；若被无关程序占用则自动顺延寻找空闲端口。返回 (httpd, port, already_running)。"""
    try:
        return _bind_server(app, preferred_port), preferred_port, False
    except OSError:
        if probe_self and probe_self(preferred_port):
            return None, preferred_port, True
    for alt in range(preferred_port + 1, preferred_port + 1 + max_alt):
        if probe_self and probe_self(alt):
            return None, alt, True
        try:
            return _bind_server(app, alt), alt, False
        except OSError:
            continue
    log.error("端口 %s～%s 均被占用，无法启动服务", preferred_port, preferred_port + max_alt)
    raise OSError(f"端口 {preferred_port} 被占用")


def serve(app, port):
    httpd, _, _ = create_server(app, port)
    httpd.serve_forever()
