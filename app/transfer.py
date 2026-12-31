"""导出与卡片数据迁移：
1. 导出提示词为 TXT（严格每一行一段提示词）
2. 导出元数据和图片为 Excel（.xlsx，每行提示词 + 生成图 + 群友图 + 元数据；标准绘图嵌图，兼容各版本 Excel / WPS / LibreOffice）
3. 导出 / 导入卡片迁移包（.kokomi.zip，兼容各版本迁移包及旧版 .json 导出文件；支持增量合并与全量覆盖）
"""
import hashlib
import io
import json
import logging
import os
import re
import shutil
import time
import uuid
import zipfile

import nai as nai_mod
import paths

log = logging.getLogger("transfer")

CARD_FORMAT = "kokomi-cards"
SCHEMA_VERSION = 1
APP_VERSION = "1.00"
CHUNK_SIZE = 1024 * 1024   # 1 MB 流式分块读写，支持 GB 级迁移包不撑爆内存

_ILLEGAL_XML_RE = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\ufffe\uffff]")
_MD5_RE = re.compile(r"^[0-9a-f]{32}$")
_IMG_EXTS = {".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp", ".jfif"}


def _clean_xml(s):
    return _ILLEGAL_XML_RE.sub("", str(s or ""))


def _one_line_prompt(text):
    """把一条提示词规整为单行（去除内部换行并压缩多余空白）。"""
    s = str(text or "").replace("\r\n", "\n").replace("\r", "\n")
    parts = [line.strip() for line in s.split("\n") if line.strip()]
    return " ".join(parts)


def _json_load(val, default):
    if isinstance(val, (dict, list)):
        return val
    if not val:
        return default
    try:
        v = json.loads(val)
        return v if (default is None or isinstance(v, type(default))) else default
    except (TypeError, ValueError):
        return default


def _merge_preview_items(*item_lists):
    """合并多份生成图列表，按文件或 (seed, at, width, height) 去重，新的在前。"""
    merged = []
    seen_files = set()
    seen_sigs = set()
    for lst in item_lists:
        for it in lst or ():
            if not isinstance(it, dict) or not it.get("file"):
                continue
            f = str(it["file"]).replace("\\", "/")
            fl = f.lower()
            sig = (it.get("seed"), it.get("at"), it.get("width"), it.get("height"), bool(it.get("auto")))
            if fl in seen_files:
                continue
            if it.get("seed") is not None and it.get("at") and sig in seen_sigs:
                continue
            seen_files.add(fl)
            if it.get("seed") is not None and it.get("at"):
                seen_sigs.add(sig)
            item = dict(it)
            item["file"] = f
            merged.append(item)
    merged.sort(key=lambda x: (int(x.get("at") or 0), x.get("file") or ""), reverse=True)
    return merged


def _merge_src_dicts(*srcs):
    """合并多份群友图关联记录（保留顺序去重）。"""
    md5s, seen = [], set()
    off, seen_off = [], set()
    base = None
    for s in srcs:
        if not isinstance(s, dict):
            continue
        if base is None:
            base = dict(s)
        for m in s.get("md5s") or ():
            ml = str(m or "").lower()
            if _MD5_RE.match(ml) and ml not in seen:
                seen.add(ml)
                md5s.append(ml)
        for o in s.get("off") or ():
            if isinstance(o, dict):
                ml = str(o.get("m") or "").lower()
                if _MD5_RE.match(ml) and ml not in seen_off and ml not in seen:
                    seen_off.add(ml)
                    off.append(dict(o, m=ml))
    if not md5s and not off:
        return None
    out = dict(base or {})
    out.pop("meta", None)
    out.pop("plain", None)
    out["md5s"] = md5s
    if off:
        out["off"] = off
    elif "off" in out:
        out.pop("off", None)
    return out


def collect_export_cards(store, fav_only=False):
    """汇总全部去重后的提示词卡片（跨同内容重复记录合并收藏、备注、生成图与群友图，零丢失）。"""
    from store import text_hash as calc_hash

    with store.lock:
        raw_rows = [dict(r) for r in store.db.execute(
            "SELECT * FROM messages WHERE is_prompt=1 AND kind<>'deleted' ORDER BY id ASC"
        ).fetchall()]
        img_meta_map = dict(store.img_meta)

    groups = {}
    order_keys = []
    for r in raw_rows:
        txt = r.get("text") or ""
        th = (r.get("text_hash") or "").strip() or calc_hash(txt)
        if th not in groups:
            groups[th] = []
            order_keys.append(th)
        groups[th].append(r)

    cards = []
    for th in order_keys:
        grp = groups[th]
        base = grp[0]
        fav = 1 if any(x.get("fav") for x in grp) else 0
        if fav_only and not fav:
            continue
        fav_at = max((int(x.get("fav_at") or 0) for x in grp if x.get("fav")), default=0) or None
        last_t = max((int(x.get("ts") or x.get("captured_at") or 0) for x in grp), default=0)

        def _pick(field):
            for x in grp:
                v = x.get(field)
                if v:
                    return v
            return base.get(field)

        tags = []
        for x in grp:
            t = _json_load(x.get("tags"), [])
            if t:
                tags = [str(k) for k in t if k]
                break

        notes = []
        for x in grp:
            n = (x.get("note") or "").strip()
            if n and n not in notes:
                notes.append(n)
        note = "\n".join(notes)

        pv_lists = [nai_mod.preview_items(_json_load(x.get("nai_preview"), None)) for x in grp]
        pv_items = _merge_preview_items(*pv_lists)
        nai_preview = nai_mod.pack_previews(pv_items) if pv_items else None
        nai_state = "done" if pv_items else (_pick("nai_state") or "")
        nai_manual_at = max((int(x.get("nai_manual_at") or 0) for x in grp), default=0) or None

        src_merged = _merge_src_dicts(*(_json_load(x.get("src"), None) for x in grp))
        src_state = "linked" if (src_merged and src_merged.get("md5s")) else (_pick("src_state") or "")

        card_meta = {}
        if src_merged:
            all_md5s = list(src_merged.get("md5s") or []) + [o["m"] for o in src_merged.get("off") or [] if o.get("m")]
            for m in all_md5s:
                if m in img_meta_map:
                    _, source, mix = img_meta_map[m]
                    if source or mix:
                        card_meta[m] = {"source": source or "", "mix": int(mix or 0)}

        dup_chats = []
        for x in grp:
            c = x.get("chat") or ""
            if c and c not in dup_chats:
                dup_chats.append(c)

        cards.append({
            "id": base["id"],
            "text_hash": th,
            "text": base.get("text") or "",
            "chat": base.get("chat") or "",
            "msg_id": base.get("msg_id") or "",
            "sender": base.get("sender") or "",
            "is_self": int(base.get("is_self") or 0),
            "ts": int(base.get("ts") or 0) or None,
            "ts_label": base.get("ts_label") or "",
            "captured_at": int(base.get("captured_at") or last_t or time.time()),
            "last_t": last_t,
            "reply": base.get("reply") or "",
            "score": int(base.get("score") or 0),
            "rule_cat": base.get("rule_cat") or "",
            "is_prompt": 1,
            "judged_by": _pick("judged_by") or "rule",
            "ai_state": _pick("ai_state") or "done",
            "category": _pick("category") or "",
            "title": _pick("title") or "",
            "summary": _pick("summary") or "",
            "tags": tags,
            "confidence": base.get("confidence"),
            "fav": fav,
            "fav_at": fav_at,
            "note": note,
            "dup_count": len(grp),
            "dup_chats": dup_chats,
            "nai_state": nai_state,
            "nai_manual_at": nai_manual_at,
            "nai_preview": nai_preview,
            "src_state": src_state,
            "src": src_merged,
            "img_meta": card_meta,
        })

    if fav_only:
        cards.sort(key=lambda c: (c["fav_at"] or c["last_t"] or 0, c["id"]), reverse=True)
    else:
        cards.sort(key=lambda c: (c["last_t"] or 0, c["id"]), reverse=True)
    return cards


# ---------------------------------------------------------------------------
# 1. 导出 TXT（每一行一段提示词）
# ---------------------------------------------------------------------------
def export_txt(store, fav_only=False):
    cards = collect_export_cards(store, fav_only=fav_only)
    lines = []
    for c in cards:
        line = _one_line_prompt(c.get("text"))
        if line:
            lines.append(line)
    body = ("\r\n".join(lines) + ("\r\n" if lines else "")).encode("utf-8")
    stamp = time.strftime("%y%m%d_%H%M")
    tag = "_仅收藏" if fav_only else ""
    return body, f"提示词{tag}_{stamp}.txt"


# ---------------------------------------------------------------------------
# 2. 导出 Excel（.xlsx：每行一段提示词 + 生成图 + 群友图 + 元数据）
# ---------------------------------------------------------------------------
def _make_excel_thumb(src_path, max_px=210):
    """生成高兼容性基准 JPEG 缩略图，兼容 Excel 2007~365 / WPS / LibreOffice。"""
    if not src_path or not os.path.isfile(src_path):
        return None
    from PIL import Image, ImageOps
    try:
        with Image.open(src_path) as im:
            im = ImageOps.exif_transpose(im)
            if im.mode not in ("RGB", "L"):
                bg = Image.new("RGB", im.size, (255, 255, 255))
                rgba = im.convert("RGBA")
                bg.paste(rgba, mask=rgba.split()[-1])
                im = bg
            elif im.mode == "L":
                im = im.convert("RGB")
            im.thumbnail((max_px, max_px), Image.LANCZOS)
            w, h = im.size
            bio = io.BytesIO()
            im.save(bio, format="JPEG", quality=86, optimize=False, progressive=False)
            bio.seek(0)
            return bio, w, h
    except Exception as e:
        log.info("Excel 缩略图制作失败 %s：%s", src_path, e)
        return None


def _resolve_card_src_path(card, linker, store):
    """取卡片第 1 张群友图路径（混淆图优先取还原后的清晰图）。"""
    src = card.get("src")
    if not isinstance(src, dict):
        return None
    for md5 in src.get("md5s") or ():
        ml = str(md5 or "").lower()
        if not _MD5_RE.match(ml):
            continue
        meta = store.img_meta.get(ml, ("", "", 0))
        want_plain = (meta[2] == 1)
        p = linker.shown_path(ml, plain=want_plain) if linker else None
        if not p and linker:
            p = linker.saved_path(ml)
        if p and os.path.isfile(p):
            return p
    return None


def _resolve_card_preview_path(card, nai):
    """取卡片最新 1 张生成图路径。"""
    items = nai_mod.preview_items(card.get("nai_preview"))
    for it in items:
        p = nai.path_of(it.get("file")) if nai else None
        if p and os.path.isfile(p):
            return p
    return None


def _set_safe_cell(cell, value):
    s = _clean_xml(value)
    cell.value = s
    if s.startswith(("=", "+", "-", "@")) and len(s) > 1:
        cell.data_type = "s"


def export_excel(store, data_dir, nai, linker, fav_only=False):
    """生成带嵌入缩略图的 .xlsx 临时文件，返回 (tmp_path, download_filename)。"""
    try:
        from openpyxl import Workbook
        from openpyxl.drawing.image import Image as XLImage
        from openpyxl.styles import Alignment, Font, PatternFill
        from openpyxl.utils import get_column_letter
    except ImportError as e:
        raise RuntimeError("缺少 openpyxl 组件，无法导出 Excel（请双击「启动.bat」自动安装，或运行 pip install openpyxl）") from e

    cards = collect_export_cards(store, fav_only=fav_only)
    wb = Workbook()
    ws = wb.active
    ws.title = "提示词与图片"

    headers = ["提示词", "生成图", "群友图", "标题", "收藏", "概括", "关键词", "备注", "群", "发送者", "时间"]
    widths = [58, 32, 32, 22, 7, 34, 22, 22, 20, 16, 18]
    ws.append(headers)
    head_fill = PatternFill(fill_type="solid", start_color="1E293B", end_color="1E293B")
    head_font = Font(name="Microsoft YaHei", size=10, bold=True, color="FFFFFF")
    body_font = Font(name="Microsoft YaHei", size=10)
    align_wrap = Alignment(horizontal="left", vertical="top", wrap_text=True)
    align_center = Alignment(horizontal="center", vertical="center", wrap_text=True)

    ws.row_dimensions[1].height = 24
    for col_idx, width in enumerate(widths, start=1):
        c = ws.cell(row=1, column=col_idx)
        c.fill = head_fill
        c.font = head_font
        c.alignment = align_center
        ws.column_dimensions[get_column_letter(col_idx)].width = width

    open_streams = []
    try:
        for idx, card in enumerate(cards, start=2):
            ts = card.get("last_t") or card.get("ts") or card.get("captured_at") or 0
            tstr = time.strftime("%Y-%m-%d %H:%M", time.localtime(ts)) if ts else ""
            row_vals = [
                card.get("text") or "",
                "",
                "",
                card.get("title") or "",
                "★" if card.get("fav") else "",
                card.get("summary") or "",
                "、".join(card.get("tags") or []),
                card.get("note") or "",
                card.get("chat") or "",
                card.get("sender") or "",
                tstr,
            ]
            for col_idx, val in enumerate(row_vals, start=1):
                cell = ws.cell(row=idx, column=col_idx)
                _set_safe_cell(cell, val)
                cell.font = body_font
                cell.alignment = align_center if col_idx in (2, 3, 5, 11) else align_wrap

            max_img_h = 0
            pv_path = _resolve_card_preview_path(card, nai)
            if pv_path:
                th = _make_excel_thumb(pv_path, max_px=210)
                if th:
                    bio, w, h = th
                    open_streams.append(bio)
                    xl_img = XLImage(bio)
                    xl_img.width = w
                    xl_img.height = h
                    ws.add_image(xl_img, f"B{idx}")
                    max_img_h = max(max_img_h, h)

            src_path = _resolve_card_src_path(card, linker, store)
            if src_path:
                th = _make_excel_thumb(src_path, max_px=210)
                if th:
                    bio, w, h = th
                    open_streams.append(bio)
                    xl_img = XLImage(bio)
                    xl_img.width = w
                    xl_img.height = h
                    ws.add_image(xl_img, f"C{idx}")
                    max_img_h = max(max_img_h, h)

            if max_img_h > 0:
                ws.row_dimensions[idx].height = max(164, int(max_img_h * 0.78) + 12)
            else:
                txt_len = len(card.get("text") or "")
                est_lines = max(2, (card.get("text") or "").count("\n") + 1, txt_len // 52 + 1)
                ws.row_dimensions[idx].height = min(140, max(32, est_lines * 16))

        ws.freeze_panes = "A2"
        ws.auto_filter.ref = f"A1:{get_column_letter(len(headers))}{max(1, len(cards) + 1)}"

        tmp_dir = os.path.join(paths.cache_dir(data_dir), "export_tmp")
        os.makedirs(tmp_dir, exist_ok=True)
        tmp_path = os.path.join(tmp_dir, f"excel_{uuid.uuid4().hex[:10]}.xlsx")
        wb.save(tmp_path)
    finally:
        for s in open_streams:
            try:
                s.close()
            except Exception:
                pass

    stamp = time.strftime("%y%m%d_%H%M")
    tag = "_仅收藏" if fav_only else ""
    return tmp_path, f"提示词与图片{tag}_{stamp}.xlsx"


# ---------------------------------------------------------------------------
# 3. 导出卡片数据迁移包（.kokomi.zip）
# ---------------------------------------------------------------------------
def _zip_mtime_tuple(disk_path):
    try:
        t = time.localtime(os.path.getmtime(disk_path))
        if t.tm_year >= 1980:
            return (t.tm_year, t.tm_mon, t.tm_mday, t.tm_hour, t.tm_min, t.tm_sec)
    except OSError:
        pass
    return (2026, 1, 1, 0, 0, 0)


def _zip_write_file_stream(zf, disk_path, arcname):
    """流式写入 ZIP（不把大文件读进内存），图片使用 ZIP_STORED 极速写入。"""
    zi = zipfile.ZipInfo(arcname, date_time=_zip_mtime_tuple(disk_path))
    zi.compress_type = zipfile.ZIP_STORED
    with open(disk_path, "rb") as src, zf.open(zi, "w", force_zip64=True) as dst:
        while True:
            buf = src.read(CHUNK_SIZE)
            if not buf:
                break
            dst.write(buf)


def export_cards_package(store, data_dir, nai, linker, fav_only=False):
    """打包提示词、收藏、群友图、混淆还原图、生成图为单文件 .kokomi.zip。返回 (tmp_path, filename, manifest)。"""
    cards = collect_export_cards(store, fav_only=fav_only)
    tmp_dir = os.path.join(paths.cache_dir(data_dir), "export_tmp")
    os.makedirs(tmp_dir, exist_ok=True)
    tmp_path = os.path.join(tmp_dir, f"cards_{uuid.uuid4().hex[:10]}.kokomi.zip")

    seen_arc = set()
    n_previews = 0
    n_src = 0
    n_restored = 0
    n_favs = sum(1 for c in cards if c.get("fav"))

    try:
        with zipfile.ZipFile(tmp_path, "w", allowZip64=True) as zf:
            export_cards = []
            for card in cards:
                c = dict(card)
                archived_files = []

                # 1) 生成图（保留全部历史版本与手动/自动子目录）
                pv_items = nai_mod.preview_items(c.get("nai_preview"))
                clean_pv_items = []
                for it in pv_items:
                    rel = str(it.get("file") or "").replace("\\", "/")
                    p = nai.path_of(rel) if nai else None
                    item_copy = dict(it)
                    if p and os.path.isfile(p):
                        arc = f"{paths.PREVIEWS_DIR}/{rel}"
                        if arc.lower() not in seen_arc:
                            _zip_write_file_stream(zf, p, arc)
                            seen_arc.add(arc.lower())
                            n_previews += 1
                        archived_files.append(arc)
                        try:
                            item_copy["mtime"] = int(os.path.getmtime(p))
                        except OSError:
                            pass
                    clean_pv_items.append(item_copy)
                if clean_pv_items:
                    c["nai_preview"] = nai_mod.pack_previews(clean_pv_items)

                # 2) 群友图 + 混淆还原图
                src = c.get("src")
                if isinstance(src, dict):
                    all_md5s = list(src.get("md5s") or []) + [o["m"] for o in src.get("off") or [] if o.get("m")]
                    for md5 in all_md5s:
                        ml = str(md5 or "").lower()
                        if not _MD5_RE.match(ml):
                            continue
                        sp = linker.saved_path(ml) if linker else None
                        if sp and os.path.isfile(sp):
                            ext = os.path.splitext(sp)[1].lower() or ".jpg"
                            arc = f"{paths.IMAGES_DIR}/{ml}{ext}"
                            if arc.lower() not in seen_arc:
                                _zip_write_file_stream(zf, sp, arc)
                                seen_arc.add(arc.lower())
                                n_src += 1
                            archived_files.append(arc)
                        rp = linker.plain_path(ml) if linker else None
                        if rp and os.path.isfile(rp):
                            arc = f"{paths.RESTORED_DIR}/{ml}.png"
                            if arc.lower() not in seen_arc:
                                _zip_write_file_stream(zf, rp, arc)
                                seen_arc.add(arc.lower())
                                n_restored += 1
                            archived_files.append(arc)

                c["files"] = archived_files
                export_cards.append(c)

            manifest = {
                "format": CARD_FORMAT,
                "schema_version": SCHEMA_VERSION,
                "app_version": APP_VERSION,
                "exported_at": int(time.time()),
                "fav_only": bool(fav_only),
                "counts": {
                    "cards": len(export_cards),
                    "favs": n_favs,
                    "previews": n_previews,
                    "src_images": n_src,
                    "restored_images": n_restored,
                },
            }
            zf.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False, indent=2).encode("utf-8"),
                        compress_type=zipfile.ZIP_DEFLATED)
            zf.writestr("cards.json", json.dumps(export_cards, ensure_ascii=False).encode("utf-8"),
                        compress_type=zipfile.ZIP_DEFLATED)
    except Exception:
        try:
            if os.path.exists(tmp_path):
                os.remove(tmp_path)
        except OSError:
            pass
        raise

    stamp = time.strftime("%y%m%d_%H%M")
    tag = "_仅收藏" if fav_only else ""
    return tmp_path, f"扣扣米卡片数据{tag}_{stamp}.kokomi.zip", manifest


# ---------------------------------------------------------------------------
# 4. 导入卡片迁移包（兼容各版本 .kokomi.zip / .zip / 旧版 .json）
# ---------------------------------------------------------------------------
def staging_dir(data_dir):
    d = os.path.join(paths.cache_dir(data_dir), "import_staging")
    os.makedirs(d, exist_ok=True)
    return d


def cleanup_stale_staging(data_dir, max_age=1800):
    d = staging_dir(data_dir)
    now = time.time()
    try:
        for name in os.listdir(d):
            p = os.path.join(d, name)
            try:
                if os.path.isfile(p) and now - os.path.getmtime(p) > max_age:
                    os.remove(p)
            except OSError:
                pass
    except OSError:
        pass


def _safe_arc_parts(name):
    raw = str(name or "").replace("\\", "/").lstrip("/")
    parts = [p for p in raw.split("/") if p and p != "."]
    if not parts or any(p == ".." for p in parts):
        return []
    return parts


def _normalize_incoming_card(raw):
    """把任意版本的卡片字典规整成统一结构（向后兼容旧版导出，向前宽容未来字段）。"""
    from store import text_hash as calc_hash

    if not isinstance(raw, dict):
        return None
    text = str(raw.get("text") or "").strip()
    if not text:
        return None
    th = str(raw.get("text_hash") or "").strip().lower() or calc_hash(text)
    tags = _json_load(raw.get("tags"), [])
    if isinstance(tags, str):
        tags = [x.strip() for x in re.split(r"[,，、\n]+", tags) if x.strip()]
    tags = [str(x).strip() for x in tags if str(x).strip()]

    pv_raw = _json_load(raw.get("nai_preview"), None)
    pv_items = nai_mod.preview_items(pv_raw)
    src_raw = _json_load(raw.get("src"), None)
    src = _merge_src_dicts(src_raw) if isinstance(src_raw, dict) else None

    ts = int(raw.get("ts") or 0) or None
    cap = int(raw.get("captured_at") or ts or raw.get("last_t") or time.time())
    fav = 1 if raw.get("fav") else 0
    fav_at = int(raw.get("fav_at") or 0) or (cap if fav else None)

    img_meta = {}
    if isinstance(raw.get("img_meta"), dict):
        for k, v in raw["img_meta"].items():
            kl = str(k or "").lower()
            if _MD5_RE.match(kl) and isinstance(v, dict):
                img_meta[kl] = {"source": str(v.get("source") or ""), "mix": int(v.get("mix") or 0)}

    return {
        "text_hash": th,
        "text": text,
        "chat": str(raw.get("chat") or "导入的卡片"),
        "msg_id": str(raw.get("msg_id") or f"imp_{th[:12]}_{cap}"),
        "sender": str(raw.get("sender") or ""),
        "is_self": 1 if raw.get("is_self") else 0,
        "ts": ts,
        "ts_label": str(raw.get("ts_label") or ""),
        "captured_at": cap,
        "reply": str(raw.get("reply") or ""),
        "score": int(raw.get("score") or 80),
        "rule_cat": str(raw.get("rule_cat") or raw.get("category") or "绘画"),
        "judged_by": str(raw.get("judged_by") or "user"),
        "ai_state": str(raw.get("ai_state") or "done"),
        "category": str(raw.get("category") or raw.get("rule_cat") or "绘画"),
        "title": str(raw.get("title") or ""),
        "summary": str(raw.get("summary") or ""),
        "tags": tags,
        "confidence": raw.get("confidence"),
        "fav": fav,
        "fav_at": fav_at,
        "note": str(raw.get("note") or ""),
        "nai_state": str(raw.get("nai_state") or ("done" if pv_items else "")),
        "nai_manual_at": int(raw.get("nai_manual_at") or 0) or None,
        "nai_items": pv_items,
        "src_state": str(raw.get("src_state") or ("linked" if src and src.get("md5s") else "")),
        "src": src,
        "img_meta": img_meta,
    }


def _build_zip_index(zf):
    """兼容中/英文目录结构与任意嵌套层级，建立 预览图 / 群友图 / 混淆还原图 索引。"""
    previews_by_rel = {}
    previews_by_base = {}
    src_by_md5 = {}
    restored_by_md5 = {}
    manifest_arc = None
    cards_arc = None
    fallback_json = None

    for info in zf.infolist():
        if info.is_dir():
            continue
        parts = _safe_arc_parts(info.filename)
        if not parts:
            continue
        low_parts = [p.lower() for p in parts]
        fname = parts[-1]
        fl = fname.lower()
        ext = os.path.splitext(fl)[1]

        if fl == "manifest.json" and len(parts) <= 2:
            manifest_arc = info.filename
            continue
        if fl in ("cards.json", "prompts.json") and len(parts) <= 2:
            cards_arc = info.filename
            continue
        if ext == ".json" and len(parts) == 1 and not fallback_json:
            fallback_json = info.filename
            continue

        if ext not in _IMG_EXTS:
            continue

        # 识别目录归属（兼容 生成图 / previews / 群友原图 / images / 混淆还原图 / restored）
        if any(p in ("混淆还原图", "restored") for p in low_parts[:-1]):
            stem = os.path.splitext(fl)[0]
            if _MD5_RE.match(stem):
                restored_by_md5[stem] = info
        elif any(p in ("群友原图", "images") for p in low_parts[:-1]):
            stem = os.path.splitext(fl)[0]
            if _MD5_RE.match(stem):
                old = src_by_md5.get(stem)
                if not old or info.file_size > old.file_size:
                    src_by_md5[stem] = info
        elif any(p in ("生成图", "previews", "手动生成", "自动生成") for p in low_parts[:-1]):
            # 提取相对路径：手动生成/xxx.png、自动生成/xxx.png 或 平铺 xxx.png
            for i, seg in enumerate(parts[:-1]):
                if seg in (paths.PREVIEWS_DIR, "previews"):
                    rel = "/".join(parts[i + 1:])
                    previews_by_rel[rel.lower()] = info
                    break
                if seg in nai_mod.PREVIEW_SUBS:
                    rel = "/".join(parts[i:])
                    previews_by_rel[rel.lower()] = info
                    break
            previews_by_base.setdefault(fl, info)

    return {
        "manifest": manifest_arc,
        "cards": cards_arc or fallback_json,
        "previews_by_rel": previews_by_rel,
        "previews_by_base": previews_by_base,
        "src_by_md5": src_by_md5,
        "restored_by_md5": restored_by_md5,
    }


def _read_package_cards(pkg_path):
    """读取任意版本卡片包（ZIP 或旧版 JSON），返回 (manifest, cards, zip_index_or_None)。"""
    if zipfile.is_zipfile(pkg_path):
        with zipfile.ZipFile(pkg_path, "r") as zf:
            idx = _build_zip_index(zf)
            manifest = {}
            if idx["manifest"]:
                try:
                    manifest = json.loads(zf.read(idx["manifest"]).decode("utf-8-sig"))
                except Exception:
                    manifest = {}
            if not idx["cards"]:
                raise ValueError("压缩包里找不到卡片数据（cards.json），请确认这是收集器导出的迁移包")
            raw = json.loads(zf.read(idx["cards"]).decode("utf-8-sig"))
            items = raw if isinstance(raw, list) else (raw.get("cards") or raw.get("rows") or [])
            cards = [c for c in (_normalize_incoming_card(x) for x in items) if c]
            return manifest, cards, idx

    # 兼容旧版导出的纯 JSON 文件（提示词_*.json）
    try:
        with open(pkg_path, "rb") as f:
            raw = json.loads(f.read().decode("utf-8-sig"))
    except Exception as e:
        raise ValueError("无法识别这个文件，请拖入收集器导出的 .kokomi.zip 迁移包或旧版 .json 文件") from e

    items = raw if isinstance(raw, list) else (raw.get("cards") or raw.get("rows") or [] if isinstance(raw, dict) else [])
    if not isinstance(items, list):
        raise ValueError("JSON 格式不对，里面没有提示词卡片列表")
    cards = [c for c in (_normalize_incoming_card(x) for x in items) if c]
    if not cards:
        raise ValueError("文件里没有找到可导入的提示词卡片")
    manifest = {
        "format": "legacy-json",
        "schema_version": 0,
        "app_version": "旧版 JSON",
        "exported_at": int(os.path.getmtime(pkg_path)),
        "fav_only": False,
    }
    return manifest, cards, None


def inspect_card_package(pkg_path, store, filename=""):
    """校验并预览卡片迁移包内容（不改动数据库）。"""
    manifest, cards, idx = _read_package_cards(pkg_path)
    if not cards:
        raise ValueError("迁移包里没有提示词卡片")

    with store.lock:
        existing = {r[0] for r in store.db.execute(
            "SELECT DISTINCT text_hash FROM messages WHERE is_prompt=1 AND kind<>'deleted'"
        ).fetchall() if r[0]}

    inc_hashes = {c["text_hash"] for c in cards}
    overlap = len(inc_hashes & existing)
    new_cards = len(inc_hashes - existing)
    favs = sum(1 for c in cards if c["fav"])

    if idx is not None:
        n_previews = len(idx["previews_by_rel"]) or len(idx["previews_by_base"])
        n_src = len(idx["src_by_md5"])
        n_restored = len(idx["restored_by_md5"])
    else:
        n_previews = 0
        n_src = 0
        n_restored = 0

    schema_ver = manifest.get("schema_version", 1)
    warning = ""
    if isinstance(schema_ver, int) and schema_ver > SCHEMA_VERSION:
        warning = f"这个迁移包来自更新的格式版本（v{schema_ver}），将以兼容模式导入核心字段和图片。"
    elif manifest.get("format") == "legacy-json":
        warning = "检测到旧版纯 JSON 导出文件（不含图片文件），将只导入提示词和文字元数据。"

    return {
        "filename": filename or os.path.basename(pkg_path),
        "size": os.path.getsize(pkg_path),
        "format": manifest.get("format") or CARD_FORMAT,
        "schema_version": schema_ver,
        "app_version": str(manifest.get("app_version") or ""),
        "exported_at": int(manifest.get("exported_at") or 0),
        "fav_only": bool(manifest.get("fav_only")),
        "cards": len(cards),
        "favs": favs,
        "previews": n_previews,
        "src_images": n_src,
        "restored_images": n_restored,
        "existing_overlap": overlap,
        "new_cards": new_cards,
        "local_total": len(existing),
        "warning": warning,
    }


def _extract_zip_entry(zf, info, dst_path, mtime=None):
    """流式解压单个文件，并恢复原修改时间。"""
    os.makedirs(os.path.dirname(dst_path), exist_ok=True)
    tmp = dst_path + ".imp_tmp"
    with zf.open(info, "r") as src, open(tmp, "wb") as dst:
        while True:
            buf = src.read(CHUNK_SIZE)
            if not buf:
                break
            dst.write(buf)
    os.replace(tmp, dst_path)
    ts = mtime
    if not ts and info.date_time and info.date_time[0] >= 1980:
        try:
            ts = int(time.mktime((*info.date_time, 0, 0, -1)))
        except (OverflowError, ValueError):
            ts = None
    if ts:
        try:
            os.utime(dst_path, (ts, ts))
        except OSError:
            pass


def _same_file_size(zf, info, dst_path):
    try:
        return os.path.isfile(dst_path) and os.path.getsize(dst_path) == info.file_size
    except OSError:
        return False


def _resolve_target_preview_rel(previews_root, rel, item, card, zf, info, reserved):
    """把迁移包里的预览图路径落盘到规范目录，兼容新旧各版本命名且不误覆盖不同图片。"""
    norm = str(rel or "").replace("\\", "/").strip("/")
    parts = norm.split("/")
    valid_new = (
        len(parts) == 2
        and parts[0] in nai_mod.PREVIEW_SUBS
        and parts[1].lower().endswith(".png")
        and bool(nai_mod.PREVIEW_REV_RE.match(parts[1]))
        and not any(c in parts[1] for c in '<>:"/\\|?*')
    )
    if valid_new:
        dst = os.path.join(previews_root, parts[0], parts[1])
        if _same_file_size(zf, info, dst):
            reserved.add(norm.lower())
            return norm, False   # 本地已有同文件，无需重写
        if not os.path.exists(dst) and norm.lower() not in reserved:
            reserved.add(norm.lower())
            return norm, True

    # 旧版平铺命名、旧 YYYYMMDD 命名、或本地有不同文件重名：按当前规范生成不重名路径
    at = int(item.get("at") or item.get("mtime") or card.get("ts") or card.get("captured_at") or time.time())
    auto = bool(item.get("auto")) if "auto" in item else (parts[0] == nai_mod.PREVIEW_SUB_AUTO if len(parts) == 2 else False)
    new_rel = nai_mod.preview_relpath(previews_root, card["text_hash"], auto=auto, title=card.get("title") or "", at=at, reserved=reserved)
    return new_rel, True


def _unique_msg_id(db, chat, msg_id):
    cur = msg_id or f"imp_{uuid.uuid4().hex[:12]}"
    if not db.execute("SELECT 1 FROM messages WHERE chat=? AND msg_id=?", (chat, cur)).fetchone():
        return cur
    for i in range(1, 1000):
        cand = f"{cur}_imp{i}"
        if not db.execute("SELECT 1 FROM messages WHERE chat=? AND msg_id=?", (chat, cand)).fetchone():
            return cand
    return f"{cur}_{uuid.uuid4().hex[:8]}"


def import_card_package(pkg_path, store, data_dir, mode="merge"):
    """执行卡片数据导入：mode='merge'（增量合并）或 'overwrite'（全量覆盖）。"""
    if mode not in ("merge", "overwrite"):
        raise ValueError("导入模式只能是 merge 或 overwrite")

    manifest, cards, idx = _read_package_cards(pkg_path)
    if not cards:
        raise ValueError("迁移包里没有提示词卡片")

    backup_path = ""
    if store.path and store.path != ":memory:" and os.path.isfile(store.path):
        backup_path = store.backup("覆盖导入前" if mode == "overwrite" else "导入卡片前")

    previews_root = paths.previews_dir(data_dir)
    images_root = paths.images_dir(data_dir)
    restored_root = paths.restored_dir(data_dir)
    os.makedirs(previews_root, exist_ok=True)
    os.makedirs(images_root, exist_ok=True)
    os.makedirs(restored_root, exist_ok=True)

    previews_copied = 0
    src_copied = 0
    restored_copied = 0
    reserved_pv = set()
    extracted_pv_map = {}   # zip filename -> target relpath

    # 1) 提取图片文件到规范目录（全量覆盖也不删磁盘旧图，确保回滚数据库备份时原图仍在）
    if idx is not None:
        with zipfile.ZipFile(pkg_path, "r") as zf:
            # 1a. 提取每张卡片关联的生成图并规范相对路径
            for card in cards:
                new_items = []
                for it in card["nai_items"]:
                    rel = str(it.get("file") or "").replace("\\", "/")
                    info = idx["previews_by_rel"].get(rel.lower()) or idx["previews_by_base"].get(os.path.basename(rel).lower())
                    if info is not None:
                        if info.filename in extracted_pv_map:
                            target_rel = extracted_pv_map[info.filename]
                        else:
                            target_rel, need_write = _resolve_target_preview_rel(
                                previews_root, rel, it, card, zf, info, reserved_pv
                            )
                            if need_write:
                                dst = os.path.join(previews_root, *target_rel.split("/"))
                                _extract_zip_entry(zf, info, dst, mtime=it.get("mtime") or it.get("at"))
                                previews_copied += 1
                            extracted_pv_map[info.filename] = target_rel
                        item2 = dict(it)
                        item2["file"] = target_rel
                        item2.pop("mtime", None)
                        new_items.append(item2)
                    else:
                        # 压缩包里没附带该图，如果本地刚好已有则保留引用
                        local_candidate = os.path.join(previews_root, *rel.split("/")) if rel else ""
                        if local_candidate and os.path.isfile(local_candidate):
                            item2 = dict(it)
                            item2.pop("mtime", None)
                            new_items.append(item2)
                card["nai_items"] = new_items

            # 1b. 提取群友原图
            existing_imgs = {}
            try:
                for fn in os.listdir(images_root):
                    stem = os.path.splitext(fn)[0].lower()
                    if _MD5_RE.match(stem):
                        existing_imgs[stem] = os.path.join(images_root, fn)
            except OSError:
                pass

            for md5, info in idx["src_by_md5"].items():
                ext = os.path.splitext(info.filename)[1].lower() or ".jpg"
                if ext not in _IMG_EXTS:
                    ext = ".jpg"
                cur = existing_imgs.get(md5)
                if cur and os.path.isfile(cur) and os.path.getsize(cur) >= info.file_size:
                    continue
                dst = os.path.join(images_root, md5 + ext)
                _extract_zip_entry(zf, info, dst)
                if cur and os.path.abspath(cur) != os.path.abspath(dst):
                    try:
                        os.remove(cur)
                    except OSError:
                        pass
                existing_imgs[md5] = dst
                src_copied += 1

            # 1c. 提取混淆还原图
            for md5, info in idx["restored_by_md5"].items():
                dst = os.path.join(restored_root, md5 + ".png")
                if _same_file_size(zf, info, dst):
                    continue
                _extract_zip_entry(zf, info, dst)
                restored_copied += 1
    else:
        # 纯 JSON（无图片）：仅保留本地磁盘已存在的预览图引用，不制造坏链接
        for card in cards:
            kept = []
            for it in card["nai_items"]:
                rel = str(it.get("file") or "").replace("\\", "/")
                if rel and os.path.isfile(os.path.join(previews_root, *rel.split("/"))):
                    kept.append(dict(it))
            card["nai_items"] = kept

    # 2) 写入数据库
    added = 0
    merged = 0
    skipped = 0
    removed = 0

    with store.lock:
        db = store.db
        try:
            if mode == "overwrite":
                cur = db.execute("DELETE FROM messages WHERE is_prompt=1")
                removed = cur.rowcount

            existing_by_hash = {}
            if mode == "merge":
                for r in db.execute("SELECT * FROM messages WHERE is_prompt=1 AND kind<>'deleted' ORDER BY id ASC"):
                    d = dict(r)
                    existing_by_hash.setdefault(d["text_hash"], []).append(d)

            for card in cards:
                # 合并 imgmeta（元数据与混淆还原标记）
                for md5, mval in (card.get("img_meta") or {}).items():
                    old_m = store.img_meta.get(md5)
                    if not old_m or (not old_m[1] and mval.get("source")) or (not old_m[2] and mval.get("mix")):
                        sig = old_m[0] if old_m else "imported"
                        src_label = (old_m[1] if old_m and old_m[1] else "") or mval.get("source") or ""
                        mix_val = (old_m[2] if old_m and old_m[2] else 0) or int(mval.get("mix") or 0)
                        db.execute("INSERT OR REPLACE INTO imgmeta (md5, sig, source, mix) VALUES (?,?,?,?)",
                                   (md5, sig, src_label, mix_val))
                        store.img_meta[md5] = (sig, src_label, mix_val)

                th = card["text_hash"]
                pv_packed = nai_mod.pack_previews(card["nai_items"]) if card["nai_items"] else None
                pv_json = json.dumps(pv_packed, ensure_ascii=False) if pv_packed else None
                pv_state = "done" if pv_packed else (card["nai_state"] if card["nai_state"] != "done" else "")
                src_json = json.dumps(card["src"], ensure_ascii=False) if card["src"] else None
                src_state = "linked" if (card["src"] and card["src"].get("md5s")) else ""

                if mode == "merge" and th in existing_by_hash:
                    rows = existing_by_hash[th]
                    primary = rows[0]
                    up = {}

                    if card["fav"] and not any(x.get("fav") for x in rows):
                        up["fav"] = 1
                        up["fav_at"] = card["fav_at"] or int(time.time())

                    if card["note"]:
                        local_note = (primary.get("note") or "").strip()
                        if not local_note:
                            up["note"] = card["note"]
                        elif card["note"] not in local_note:
                            up["note"] = local_note + "\n" + card["note"]

                    for fld in ("title", "summary", "category"):
                        if card[fld] and not (primary.get(fld) or "").strip():
                            up[fld] = card[fld]

                    local_tags = _json_load(primary.get("tags"), [])
                    if card["tags"] and not local_tags:
                        up["tags"] = json.dumps(card["tags"], ensure_ascii=False)

                    # 合并生成图
                    local_pv_items = nai_mod.preview_items(_json_load(primary.get("nai_preview"), None))
                    if card["nai_items"]:
                        comb_pv = _merge_preview_items(local_pv_items, card["nai_items"])
                        if len(comb_pv) > len(local_pv_items):
                            up["nai_preview"] = json.dumps(nai_mod.pack_previews(comb_pv), ensure_ascii=False)
                            up["nai_state"] = "done"

                    # 合并群友图
                    local_src = _json_load(primary.get("src"), None)
                    if card["src"]:
                        comb_src = _merge_src_dicts(local_src, card["src"])
                        local_md5s = set((local_src or {}).get("md5s") or [])
                        new_md5s = set((comb_src or {}).get("md5s") or [])
                        if new_md5s - local_md5s or (not local_src and comb_src):
                            up["src"] = json.dumps(comb_src, ensure_ascii=False)
                            up["src_state"] = "linked"

                    if up:
                        cols = ", ".join(f"{k}=?" for k in up)
                        db.execute(f"UPDATE messages SET {cols} WHERE id=?", (*up.values(), primary["id"]))
                        primary.update(up)
                        merged += 1
                    else:
                        skipped += 1
                else:
                    mid = _unique_msg_id(db, card["chat"], card["msg_id"])
                    db.execute(
                        """INSERT INTO messages
                           (chat, msg_id, sender, is_self, ts, ts_label, captured_at, kind, text, reply, text_hash,
                            score, rule_cat, is_prompt, judged_by, ai_state, category, title, summary, tags,
                            confidence, fav, fav_at, note, src, src_state, nai_preview, nai_state, nai_manual_at)
                           VALUES (?,?,?,?,?,?,?,'text',?,?,?,?,?,1,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)""",
                        (
                            card["chat"], mid, card["sender"], card["is_self"],
                            card["ts"], card["ts_label"], card["captured_at"],
                            card["text"], card["reply"], th,
                            card["score"], card["rule_cat"], card["judged_by"], card["ai_state"],
                            card["category"], card["title"], card["summary"],
                            json.dumps(card["tags"], ensure_ascii=False),
                            card["confidence"], card["fav"], card["fav_at"], card["note"],
                            src_json, src_state, pv_json, pv_state, card["nai_manual_at"],
                        ),
                    )
                    if mode == "merge":
                        new_id = db.execute("SELECT last_insert_rowid()").fetchone()[0]
                        existing_by_hash.setdefault(th, []).append({
                            "id": new_id, "text_hash": th, "fav": card["fav"], "note": card["note"],
                            "title": card["title"], "summary": card["summary"], "category": card["category"],
                            "tags": json.dumps(card["tags"], ensure_ascii=False),
                            "nai_preview": pv_json, "src": src_json,
                        })
                    added += 1

            db.commit()
            store.version["prompts"] += 1
            store.version["messages"] += 1
            store.msg_count = db.execute("SELECT COUNT(*) FROM messages WHERE kind<>'deleted'").fetchone()[0]
        except Exception:
            db.rollback()
            raise

    return {
        "ok": True,
        "mode": mode,
        "added": added,
        "merged": merged,
        "skipped": skipped,
        "removed": removed,
        "previews_copied": previews_copied,
        "src_copied": src_copied,
        "restored_copied": restored_copied,
        "backup": os.path.basename(backup_path) if backup_path else "",
    }
