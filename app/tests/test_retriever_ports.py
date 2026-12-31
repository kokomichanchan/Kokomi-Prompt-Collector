"""合入检索器特性的单元测试：原子配置恢复、端口顺延、高级搜索、图片状态筛选、去参数图片。"""
import io
import json
import logging
import os
import socket
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from PIL import Image, PngImagePlugin

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import imgmeta
import searchterms
import server
import stripmeta
from store import Store


class SearchAndPicFilterTests(unittest.TestCase):
    def setUp(self):
        self.store = Store(":memory:")
        self.addCleanup(self.store.db.close)

    def add(self, mid, text, **kw):
        return self.store.insert_message(dict(chat="测试群", sender="群友", kind="text", msg_id=mid, ts=1000 + int(mid),
                                              text=text, is_prompt=1, category="绘画", **kw))

    def test_advanced_search_syntax(self):
        self.add("1", "1girl, silver_hair, moonlight, sfw", title="月下少女")
        self.add("2", "girl, silver hair, sunset, nsfw", title="黄昏女孩")
        self.add("3", "1boy, black_hair, rain", title="雨中少年")

        # 空格与下划线互通
        r1 = self.store.query_prompts("yes", q="silver hair")
        self.assertEqual(r1["total"], 2)

        # 逗号多词 AND + 减号排除（有无逗号都支持）
        r2 = self.store.query_prompts("yes", q="silver hair, -nsfw")
        self.assertEqual(r2["total"], 1)
        self.assertEqual(r2["rows"][0]["title"], "月下少女")
        r2b = self.store.query_prompts("yes", q="silver hair -nsfw")
        self.assertEqual(r2b["total"], 1)
        self.assertEqual(r2b["rows"][0]["title"], "月下少女")

        # 双引号精确标签边界："girl" 匹配 girl，不匹配 1girl
        r3 = self.store.query_prompts("yes", q='"girl"')
        self.assertEqual(r3["total"], 1)
        self.assertEqual(r3["rows"][0]["title"], "黄昏女孩")

    def test_pic_status_filter(self):
        id1 = self.add("1", "prompt preview done")
        self.store.update(id1, nai_preview=json.dumps({"file": "a.png"}), nai_state="done", src_state="linked",
                          src=json.dumps({"md5s": ["1" * 32]}))
        id2 = self.add("2", "prompt failed")
        self.store.update(id2, nai_preview=json.dumps({"error": "拒答"}), nai_state="error", src_state="none")
        id3 = self.add("3", "prompt no preview")
        self.store.update(id3, src_state="linked", src=json.dumps({"md5s": ["2" * 32]}))

        self.assertEqual(self.store.query_prompts("yes", pic="preview")["total"], 1)
        self.assertEqual(self.store.query_prompts("yes", pic="failed")["total"], 1)
        self.assertEqual(self.store.query_prompts("yes", pic="no_preview")["total"], 1)
        self.assertEqual(self.store.query_prompts("yes", pic="has_src")["total"], 2)
        self.assertEqual(self.store.query_prompts("yes", pic="no_src")["total"], 1)


class StripMetaTests(unittest.TestCase):
    def test_strip_png_text_metadata_and_verify_clean(self):
        im = Image.new("RGB", (64, 64), (123, 45, 201))
        info = PngImagePlugin.PngInfo()
        info.add_text("parameters", "1girl, secret_character, secret_artist\nNegative prompt: lowres\nSteps: 23, Sampler: Euler a, CFG scale: 5, Seed: 42, Size: 64x64")
        raw = io.BytesIO()
        im.save(raw, format="PNG", pnginfo=info)
        before = imgmeta.read_meta(raw.getvalue())
        self.assertNotEqual(before["source"], "none")

        cleaned = stripmeta.strip_bytes(raw.getvalue())
        after = imgmeta.read_meta(cleaned)
        self.assertEqual(after["source"], "none")
        with Image.open(io.BytesIO(cleaned)) as out_im:
            self.assertEqual(out_im.size, (64, 64))


class SafeSettingsAndPortFallbackTests(unittest.TestCase):
    def test_settings_atomic_save_and_bak_recovery(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
            p = os.path.join(tmp, "设置.json")
            s = main.Settings(path=p)
            s["ai_daily_limit"] = 188
            s.save()
            s["ai_daily_limit"] = 199
            s.save()
            self.assertTrue(os.path.exists(p + ".bak"))
            # 模拟主配置文件写坏：启动时应自动从 .bak 恢复而不是退回空默认值
            with open(p, "w", encoding="utf-8") as f:
                f.write("{broken json")
            s2 = main.Settings(path=p)
            self.assertEqual(s2["ai_daily_limit"], 188)

    def test_port_fallback_and_non_inheritable(self):
        sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        sock.bind(("127.0.0.1", 0))
        sock.listen(1)
        busy_port = sock.getsockname()[1]
        self.addCleanup(sock.close)

        dummy_app = Mock()
        dummy_app.store = Store(":memory:")
        self.addCleanup(dummy_app.store.db.close)

        # 占用端口的是无关进程（probe_self=False）：应自动顺延绑定空闲端口，并禁继承
        httpd, port, existing = server.create_server(dummy_app, busy_port, probe_self=lambda _: False, max_alt=10)
        self.addCleanup(httpd.server_close)
        self.assertFalse(existing)
        self.assertGreater(port, busy_port)
        self.assertFalse(httpd.socket.get_inheritable())

        # 占用端口的是本收集器（probe_self=True）：应返回 already_running=True
        httpd2, port2, existing2 = server.create_server(dummy_app, busy_port, probe_self=lambda p: p == busy_port, max_alt=10)
        self.assertIsNone(httpd2)
        self.assertEqual(port2, busy_port)
        self.assertTrue(existing2)


if __name__ == "__main__":
    unittest.main()
