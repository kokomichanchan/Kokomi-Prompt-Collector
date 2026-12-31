"""导出（TXT / 带图 Excel / 卡片迁移包）与跨版本导入（增量合并 / 全量覆盖）单元测试。"""
import io
import json
import os
import sys
import tempfile
import threading
import time
import unittest
import urllib.request
import zipfile
from types import SimpleNamespace

from PIL import Image

APP_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if APP_DIR not in sys.path:
    sys.path.insert(0, APP_DIR)

import nai as nai_mod
import paths
import server
import transfer
from imagelink import ImageLinker
from store import Store, text_hash


def _make_png(color=(120, 180, 240), size=(64, 48)):
    buf = io.BytesIO()
    Image.new("RGB", size, color).save(buf, format="PNG")
    return buf.getvalue()


class _FakeCache:
    files = {}


class TestTransfer(unittest.TestCase):
    def _setup_env(self, root):
        os.makedirs(root, exist_ok=True)
        store = Store(os.path.join(root, "prompts.db"))
        nai = nai_mod.NovelAI({}, root)
        linker = ImageLinker(store, _FakeCache(), root)
        return store, nai, linker

    def _seed_sample(self, root, store, nai, linker):
        t1 = 1798350000
        t2 = 1798350500
        md5_a = "a" * 32
        md5_b = "b" * 32

        # 写生成图（手动 + 自动）
        p1_rel = nai_mod.preview_relpath(nai.dir, text_hash("1girl, blue sky\nsolo"), auto=False, title="蓝天少女", at=t1)
        p1_abs = os.path.join(nai.dir, *p1_rel.split("/"))
        os.makedirs(os.path.dirname(p1_abs), exist_ok=True)
        with open(p1_abs, "wb") as f:
            f.write(_make_png((20, 140, 220), (120, 90)))
        os.utime(p1_abs, (t1, t1))

        p2_rel = nai_mod.preview_relpath(nai.dir, text_hash("=equal_prefix_tag, forest"), auto=True, title="森林风景", at=t2)
        p2_abs = os.path.join(nai.dir, *p2_rel.split("/"))
        os.makedirs(os.path.dirname(p2_abs), exist_ok=True)
        with open(p2_abs, "wb") as f:
            f.write(_make_png((40, 180, 80), (90, 120)))
        os.utime(p2_abs, (t2, t2))

        # 写群友原图 + 混淆还原图
        with open(os.path.join(linker.img_dir, md5_a + ".jpg"), "wb") as f:
            Image.new("RGB", (100, 80), (220, 80, 80)).save(f, format="JPEG")
        os.makedirs(linker.plain_dir, exist_ok=True)
        with open(os.path.join(linker.plain_dir, md5_a + ".png"), "wb") as f:
            f.write(_make_png((250, 200, 40), (100, 80)))
        store.set_img_meta(md5_a, "sig1", "novelai", 1)

        with open(os.path.join(linker.img_dir, md5_b + ".png"), "wb") as f:
            f.write(_make_png((160, 90, 210), (80, 80)))

        # 插入两条提示词 + 一条普通聊天
        txt1 = "1girl, blue sky\nsolo, smile"
        txt2 = "=equal_prefix_tag, forest, sunlight"
        with store.lock:
            store.db.execute(
                """INSERT INTO messages (chat, msg_id, sender, ts, captured_at, kind, text, text_hash,
                   score, rule_cat, is_prompt, judged_by, ai_state, category, title, summary, tags,
                   fav, fav_at, note, src, src_state, nai_preview, nai_state)
                   VALUES (?,?,?,?,?,'text',?,?,?,?,1,'ai','done','绘画',?,?,?,?,?,?,?,?,?,?)""",
                (
                    "测试群A", "m1", "群友甲", t1, t1, txt1, text_hash(txt1), 90, "绘画",
                    "蓝天少女", "蓝天下的微笑少女", json.dumps(["少女", "蓝天"], ensure_ascii=False),
                    1, t1 + 10, "很喜欢的构图",
                    json.dumps({"md5s": [md5_a], "how": "reply"}), "linked",
                    json.dumps(nai_mod.pack_previews([{"file": p1_rel, "seed": 111, "at": t1, "auto": False, "width": 832, "height": 1216}]), ensure_ascii=False),
                    "done",
                ),
            )
            store.db.execute(
                """INSERT INTO messages (chat, msg_id, sender, ts, captured_at, kind, text, text_hash,
                   score, rule_cat, is_prompt, judged_by, ai_state, category, title, summary, tags,
                   fav, fav_at, note, src, src_state, nai_preview, nai_state)
                   VALUES (?,?,?,?,?,'text',?,?,?,?,1,'rule','done','绘画',?,?,?,?,?,?,?,?,?,?)""",
                (
                    "测试群B", "m2", "群友乙", t2, t2, txt2, text_hash(txt2), 75, "绘画",
                    "森林风景", "", json.dumps(["森林"], ensure_ascii=False),
                    0, None, "",
                    json.dumps({"md5s": [md5_b], "how": "near"}), "linked",
                    json.dumps(nai_mod.pack_previews([{"file": p2_rel, "seed": 222, "at": t2, "auto": True, "width": 1024, "height": 1024}]), ensure_ascii=False),
                    "done",
                ),
            )
            store.db.execute(
                """INSERT INTO messages (chat, msg_id, sender, ts, captured_at, kind, text, text_hash,
                   score, is_prompt, judged_by) VALUES (?,?,?,?,?,'text',?,?,0,0,'rule')""",
                ("测试群A", "m_chat", "群友丙", t2 + 5, t2 + 5, "今天吃什么", text_hash("今天吃什么")),
            )
            store.db.commit()
        return {"p1_rel": p1_rel, "p2_rel": p2_rel, "md5_a": md5_a, "md5_b": md5_b, "txt1": txt1, "txt2": txt2}

    def test_export_txt_one_line_per_prompt(self):
        with tempfile.TemporaryDirectory() as td:
            store, nai, linker = self._setup_env(td)
            try:
                self._seed_sample(td, store, nai, linker)
                body, name = transfer.export_txt(store, fav_only=False)
                self.assertTrue(name.endswith(".txt"))
                lines = body.decode("utf-8").splitlines()
                self.assertEqual(len(lines), 2)
                self.assertIn("1girl, blue sky solo, smile", lines)
                self.assertIn("=equal_prefix_tag, forest, sunlight", lines)

                body_fav, name_fav = transfer.export_txt(store, fav_only=True)
                self.assertIn("仅收藏", name_fav)
                self.assertEqual(body_fav.decode("utf-8").splitlines(), ["1girl, blue sky solo, smile"])
            finally:
                store.db.close()

    def test_export_excel_with_images_and_formula_safety(self):
        import openpyxl
        with tempfile.TemporaryDirectory() as td:
            store, nai, linker = self._setup_env(td)
            try:
                self._seed_sample(td, store, nai, linker)
                tmp_xlsx, name = transfer.export_excel(store, td, nai, linker, fav_only=False)
                self.assertTrue(name.endswith(".xlsx"))
                self.assertTrue(os.path.isfile(tmp_xlsx))
                wb = openpyxl.load_workbook(tmp_xlsx)
                ws = wb.active
                self.assertEqual(ws.cell(1, 1).value, "提示词")
                self.assertEqual(ws.cell(1, 2).value, "生成图")
                self.assertEqual(ws.cell(1, 3).value, "群友图")
                # 最新那条（=开头）必须按纯文本保存，避免旧版 Excel 报错
                c_formula = ws.cell(2, 1)
                self.assertEqual(c_formula.value, "=equal_prefix_tag, forest, sunlight")
                self.assertEqual(c_formula.data_type, "s")
                # 2 行各有 1 张生成图 + 1 张群友图 = 4 张标准绘图对象
                self.assertEqual(len(ws._images), 4)
                self.assertGreaterEqual(ws.row_dimensions[2].height, 164)
                wb.close()
                os.remove(tmp_xlsx)
            finally:
                store.db.close()

    def test_cards_package_merge_and_overwrite(self):
        with tempfile.TemporaryDirectory() as td_src, tempfile.TemporaryDirectory() as td_dst:
            s1, n1, l1 = self._setup_env(td_src)
            s2, n2, l2 = self._setup_env(td_dst)
            try:
                seed = self._seed_sample(td_src, s1, n1, l1)
                pkg_path, pkg_name, manifest = transfer.export_cards_package(s1, td_src, n1, l1, fav_only=False)
                self.assertTrue(pkg_name.endswith(".kokomi.zip"))
                self.assertEqual(manifest["counts"]["cards"], 2)
                self.assertEqual(manifest["counts"]["favs"], 1)
                self.assertEqual(manifest["counts"]["previews"], 2)
                self.assertEqual(manifest["counts"]["src_images"], 2)
                self.assertEqual(manifest["counts"]["restored_images"], 1)

                # 在目标库先放一条与 txt1 相同但未收藏、无图、无备注的卡片 + 一条本地独有卡片 + 一条普通聊天
                with s2.lock:
                    s2.db.execute(
                        """INSERT INTO messages (chat, msg_id, sender, ts, captured_at, kind, text, text_hash,
                           score, is_prompt, judged_by, fav, note) VALUES (?,?,?,?,?,'text',?,?,80,1,'rule',0,'')""",
                        ("本地群", "loc1", "本地人", 1798300000, 1798300000, seed["txt1"], text_hash(seed["txt1"])),
                    )
                    s2.db.execute(
                        """INSERT INTO messages (chat, msg_id, sender, ts, captured_at, kind, text, text_hash,
                           score, is_prompt, judged_by, fav, note) VALUES (?,?,?,?,?,'text',?,?,80,1,'user',1,'本地独有')""",
                        ("本地群", "loc2", "本地人", 1798300100, 1798300100, "masterpiece, local_only_card", text_hash("masterpiece, local_only_card")),
                    )
                    s2.db.execute(
                        """INSERT INTO messages (chat, msg_id, sender, ts, captured_at, kind, text, text_hash,
                           score, is_prompt, judged_by) VALUES (?,?,?,?,?,'text',?,?,0,0,'rule')""",
                        ("本地群", "loc_chat", "路人", 1798300200, 1798300200, "普通聊天保留", text_hash("普通聊天保留")),
                    )
                    s2.db.commit()

                # 先检查预览信息
                info = transfer.inspect_card_package(pkg_path, s2, pkg_name)
                self.assertEqual(info["cards"], 2)
                self.assertEqual(info["existing_overlap"], 1)
                self.assertEqual(info["new_cards"], 1)
                self.assertEqual(info["previews"], 2)

                # 1) 增量合并
                res1 = transfer.import_card_package(pkg_path, s2, td_dst, mode="merge")
                self.assertTrue(res1["ok"])
                self.assertEqual(res1["added"], 1)
                self.assertEqual(res1["merged"], 1)
                self.assertEqual(res1["previews_copied"], 2)
                self.assertEqual(res1["src_copied"], 2)
                self.assertEqual(res1["restored_copied"], 1)
                self.assertTrue(res1["backup"])

                # 检查合并结果：3 条提示词都在，且 loc1 已补全收藏、备注、生成图、群友图和 imgmeta
                q = s2.query_prompts(view="yes", limit=20)
                self.assertEqual(q["total"], 3)
                by_hash = {r["text_hash"]: r for r in q["rows"]}
                r1 = by_hash[text_hash(seed["txt1"])]
                self.assertEqual(r1["fav"], 1)
                self.assertEqual(r1["note"], "很喜欢的构图")
                self.assertIsNotNone(n2.path_of(r1["nai_preview"]["file"]))
                self.assertIsNotNone(l2.saved_path(seed["md5_a"]))
                self.assertIsNotNone(l2.plain_path(seed["md5_a"]))
                self.assertEqual(s2.img_meta[seed["md5_a"]][2], 1)

                # 再次增量导入同一份包：应幂等跳过，不重复产生预览图
                res_again = transfer.import_card_package(pkg_path, s2, td_dst, mode="merge")
                self.assertEqual(res_again["added"], 0)
                self.assertEqual(res_again["merged"], 0)
                self.assertEqual(res_again["skipped"], 2)

                # 2) 全量覆盖：本地独有提示词卡片被清除，恢复为包内 2 条；普通聊天仍保留
                res2 = transfer.import_card_package(pkg_path, s2, td_dst, mode="overwrite")
                self.assertTrue(res2["ok"])
                self.assertEqual(res2["added"], 2)
                self.assertEqual(s2.query_prompts(view="yes", limit=20)["total"], 2)
                with s2.lock:
                    raw_cnt = s2.db.execute("SELECT COUNT(*) FROM messages WHERE is_prompt=0").fetchone()[0]
                self.assertEqual(raw_cnt, 1)
            finally:
                s1.db.close()
                s2.db.close()

    def test_cross_version_legacy_zip_future_schema_and_legacy_json(self):
        with tempfile.TemporaryDirectory() as td:
            store, nai, linker = self._setup_env(td)
            try:
                # A) 模拟旧版英文目录结构 + 平铺预览图 + 未来版本号 schema_version=99 + 未知字段
                legacy_zip = os.path.join(td, "legacy_and_future.zip")
                md5_x = "c" * 32
                flat_pv = "d" * 32 + ".png"
                with zipfile.ZipFile(legacy_zip, "w") as zf:
                    zf.writestr("manifest.json", json.dumps({
                        "format": "kokomi-cards",
                        "schema_version": 99,
                        "app_version": "9.99",
                        "future_flag": True,
                    }))
                    zf.writestr("cards.json", json.dumps([{
                        "text": "1girl, kimono, lantern",
                        "title": "和服灯笼",
                        "fav": 1,
                        "ts": 1798340000,
                        "nai_preview": {"file": flat_pv, "seed": 999, "at": 1798340000, "auto": False},
                        "src": {"md5s": [md5_x]},
                        "unknown_future_col": {"x": 1},
                    }], ensure_ascii=False))
                    zf.writestr(f"previews/{flat_pv}", _make_png((200, 120, 80)))
                    zf.writestr(f"images/{md5_x}.png", _make_png((80, 120, 200)))

                info = transfer.inspect_card_package(legacy_zip, store)
                self.assertIn("v99", info["warning"])
                res = transfer.import_card_package(legacy_zip, store, td, mode="merge")
                self.assertEqual(res["added"], 1)
                self.assertEqual(res["previews_copied"], 1)
                self.assertEqual(res["src_copied"], 1)
                row = store.query_prompts(view="yes", limit=10)["rows"][0]
                # 平铺旧预览图应已自动归入 手动生成/<10位倒序>_YYMMDD_HHMMSS_...png
                rel = row["nai_preview"]["file"]
                self.assertTrue(rel.startswith("手动生成/"))
                self.assertRegex(os.path.basename(rel), r"^\d{10}_\d{6}_\d{6}_")
                self.assertIsNotNone(nai.path_of(rel))
                self.assertIsNotNone(linker.saved_path(md5_x))

                # B) 模拟旧版导出的纯 JSON 文件（提示词_*.json）
                legacy_json = os.path.join(td, "提示词_20261220.json")
                with open(legacy_json, "w", encoding="utf-8") as f:
                    json.dump([{"text": "cyberpunk city, rain, neon", "title": "赛博雨夜", "fav": 1, "note": "旧备份"}], f, ensure_ascii=False)
                info_j = transfer.inspect_card_package(legacy_json, store)
                self.assertEqual(info_j["format"], "legacy-json")
                res_j = transfer.import_card_package(legacy_json, store, td, mode="merge")
                self.assertEqual(res_j["added"], 1)
                self.assertEqual(store.query_prompts(view="yes", limit=10)["total"], 2)
            finally:
                store.db.close()

    def test_http_export_and_upload_import_endpoints(self):
        with tempfile.TemporaryDirectory() as td1, tempfile.TemporaryDirectory() as td2:
            s1, n1, l1 = self._setup_env(td1)
            s2, n2, l2 = self._setup_env(td2)
            self._seed_sample(td1, s1, n1, l1)

            app1 = SimpleNamespace(store=s1, nai=n1, linker=l1, data_dir=td1)
            app2 = SimpleNamespace(store=s2, nai=n2, linker=l2, data_dir=td2)
            httpd1, _, _ = server.create_server(app1, 0)
            httpd2, _, _ = server.create_server(app2, 0)
            p1 = httpd1.server_address[1]
            p2 = httpd2.server_address[1]
            t1 = threading.Thread(target=httpd1.serve_forever, daemon=True)
            t2 = threading.Thread(target=httpd2.serve_forever, daemon=True)
            t1.start()
            t2.start()
            opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
            try:
                # 导出 TXT / XLSX / CARDS
                with opener.open(f"http://127.0.0.1:{p1}/api/export?fmt=txt", timeout=10) as r:
                    self.assertEqual(r.status, 200)
                    self.assertEqual(len(r.read().decode("utf-8").splitlines()), 2)
                with opener.open(f"http://127.0.0.1:{p1}/api/export?fmt=xlsx", timeout=15) as r:
                    self.assertEqual(r.status, 200)
                    self.assertEqual(r.read()[:2], b"PK")
                with opener.open(f"http://127.0.0.1:{p1}/api/export?fmt=cards", timeout=15) as r:
                    self.assertEqual(r.status, 200)
                    pkg_bytes = r.read()
                    self.assertEqual(pkg_bytes[:2], b"PK")

                # 上传到第二个实例并执行增量导入
                req = urllib.request.Request(
                    f"http://127.0.0.1:{p2}/api/cards/upload?name=backup.kokomi.zip",
                    data=pkg_bytes,
                    headers={"Content-Type": "application/octet-stream"},
                    method="POST",
                )
                with opener.open(req, timeout=15) as r:
                    up = json.loads(r.read().decode("utf-8"))
                self.assertTrue(up["ok"])
                self.assertEqual(up["summary"]["cards"], 2)

                req2 = urllib.request.Request(
                    f"http://127.0.0.1:{p2}/api/cards/import",
                    data=json.dumps({"token": up["token"], "mode": "merge"}).encode("utf-8"),
                    headers={"Content-Type": "application/json"},
                    method="POST",
                )
                with opener.open(req2, timeout=15) as r:
                    imp = json.loads(r.read().decode("utf-8"))
                self.assertTrue(imp["ok"])
                self.assertEqual(imp["added"], 2)
                self.assertEqual(s2.query_prompts(view="yes", limit=10)["total"], 2)
            finally:
                httpd1.shutdown()
                httpd2.shutdown()
                httpd1.server_close()
                httpd2.server_close()
                s1.db.close()
                s2.db.close()


if __name__ == "__main__":
    unittest.main()
