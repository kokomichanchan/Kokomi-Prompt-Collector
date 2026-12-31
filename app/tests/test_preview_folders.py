import io
import json
import logging
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from PIL import Image

APP_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if APP_DIR not in sys.path:
    sys.path.insert(0, APP_DIR)

import nai
from store import Store


def _png_bytes():
    buf = io.BytesIO()
    Image.new("RGB", (32, 32), "white").save(buf, "PNG")
    return buf.getvalue()


class TestPreviewFolders(unittest.TestCase):
    def test_generate_splits_manual_and_auto_with_readable_names(self):
        raw = _png_bytes()
        cfg = {"nai_provider": "nai", "nai_token": "pst-mock", "nai_model": "nai-diffusion-4-5-full"}
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, \
             patch.object(nai, "_request", return_value=(raw, {})):
            gen = nai.NovelAI(cfg, tmp)
            gen.preflight = Mock(return_value={})
            m_info = gen.generate("1girl, moon", "a" * 32, free_only=False, title='月夜:少女/测试*图?')
            a_info = gen.generate("1girl, sun", "b" * 32, free_only=True, title="晴空下的猫")

            self.assertTrue(m_info["file"].startswith("手动生成/"))
            self.assertRegex(m_info["file"].split("/")[1], r"^\d{10}_\d{6}_\d{6}_")
            self.assertIn("月夜 少女 测试 图", m_info["file"])
            self.assertTrue(m_info["file"].endswith("_aaaaaa.png"))
            self.assertTrue(a_info["file"].startswith("自动生成/"))
            self.assertIn("晴空下的猫", a_info["file"])
            self.assertTrue(a_info["file"].endswith("_bbbbbb.png"))

            # 按名称升序（Windows 默认）与按修改时间降序，都保证新图排在最前面
            older = nai.preview_relpath(gen.dir, "c" * 32, auto=False, title="旧图", at=1798300000)
            newer = nai.preview_relpath(gen.dir, "d" * 32, auto=False, title="新图", at=1798300600)
            self.assertLess(newer.split("/")[1], older.split("/")[1])

            # path_of 能解析新路径并拦截非法穿越路径
            self.assertTrue(gen.path_of(m_info["file"]).endswith(".png"))
            self.assertTrue(gen.path_of(a_info["file"]).endswith(".png"))
            self.assertIsNone(gen.path_of("../设置.json"))
            self.assertIsNone(gen.path_of("手动生成/../../设置.json"))
            self.assertIsNone(gen.path_of("其他目录/test.png"))
            self.assertIsNone(gen.path_of("手动生成/test.txt"))

    def test_migrate_previews_moves_legacy_files_and_is_idempotent(self):
        raw = _png_bytes()
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            with patch.object(sys, "argv", ["test", "--data", tmp]), \
                 patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
                import main
            app = main.App.__new__(main.App)
            app.settings = dict(main.DEFAULTS)
            app.store = Store(":memory:")
            self.addCleanup(app.store.db.close)
            app.nai = nai.NovelAI(app.settings, tmp)

            f_man = "1" * 32 + "-1798300000000.png"
            f_aut = "2" * 32 + "-1798300060000.png"
            Path(app.nai.dir, f_man).write_bytes(raw)
            Path(app.nai.dir, f_aut).write_bytes(raw)

            pv_m = nai.pack_previews([{"file": f_man, "auto": False, "at": 1798300000}])
            pv_a = nai.pack_previews([{"file": f_aut, "auto": True, "at": 1798300060}])
            id1 = app.store.insert_message(dict(chat="群1", msg_id="m1", kind="text", text="prompt one",
                                                is_prompt=1, title="雨夜红伞"))
            id2 = app.store.insert_message(dict(chat="群2", msg_id="m2", kind="text", text="prompt one",
                                                is_prompt=1, title=""))
            id3 = app.store.insert_message(dict(chat="群1", msg_id="m3", kind="text", text="prompt two",
                                                is_prompt=1, title="海边夕阳"))
            app.store.update(id1, nai_preview=json.dumps(pv_m), nai_state="done")
            app.store.update(id2, nai_preview=json.dumps(pv_m), nai_state="done")
            app.store.update(id3, nai_preview=json.dumps(pv_a), nai_state="done")

            self.assertEqual(app.migrate_previews(), (1, 1))
            self.assertFalse(Path(app.nai.dir, f_man).exists())
            self.assertFalse(Path(app.nai.dir, f_aut).exists())

            r1 = json.loads(app.store.get(id1)["nai_preview"])
            r2 = json.loads(app.store.get(id2)["nai_preview"])
            r3 = json.loads(app.store.get(id3)["nai_preview"])
            self.assertTrue(r1["file"].startswith("手动生成/"))
            self.assertIn("雨夜红伞", r1["file"])
            self.assertEqual(r1["file"], r2["file"])  # 同文转发指向同一份迁移后的文件
            self.assertTrue(r3["file"].startswith("自动生成/"))
            self.assertIn("海边夕阳", r3["file"])
            self.assertIsNotNone(app.nai.path_of(r1["file"]))
            self.assertIsNotNone(app.nai.path_of(r3["file"]))

            # 再次执行幂等（不再搬动）
            self.assertEqual(app.migrate_previews(), (0, 0))

    def test_migrate_data_layout_reorganizes_legacy_folders_safely(self):
        import paths
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            root = Path(tmp)
            (root / "previews" / "手动生成").mkdir(parents=True)
            (root / "previews" / "手动生成" / "a.png").write_bytes(b"png1")
            (root / "images").mkdir()
            (root / "images" / "b.jpg").write_bytes(b"jpg1")
            (root / "restored").mkdir()
            (root / "restored" / "c.png").write_bytes(b"png2")
            (root / "thumbs").mkdir()
            (root / "thumbs" / "t.jpg").write_bytes(b"th1")
            (root / "备份").mkdir()
            (root / "备份" / "old.db").write_bytes(b"db1")
            (root / "ai_sandbox" / "codex").mkdir(parents=True)
            (root / "ai_sandbox" / "codex" / "s.json").write_text("{}", encoding="utf-8")
            (root / "quota.json").write_text("{}", encoding="utf-8")
            (root / ".port").write_text("8765", encoding="utf-8")
            (root / "运行日志.txt").write_text("log", encoding="utf-8")
            (root / "错误输出.txt").write_text("err", encoding="utf-8")

            moved = paths.migrate_data_layout(tmp)
            self.assertTrue(moved)
            self.assertTrue((root / "生成图" / "手动生成" / "a.png").is_file())
            self.assertTrue((root / "群友原图" / "b.jpg").is_file())
            self.assertTrue((root / "混淆还原图" / "c.png").is_file())
            self.assertTrue((root / "数据库备份" / "old.db").is_file())
            self.assertTrue((root / "运行日志" / "运行日志.txt").is_file())
            self.assertTrue((root / "运行日志" / "错误输出.txt").is_file())
            self.assertTrue((root / "内部缓存" / "缩略图" / "t.jpg").is_file())
            self.assertTrue((root / "内部缓存" / "ai_sandbox" / "codex" / "s.json").is_file())
            self.assertTrue((root / "内部缓存" / "quota.json").is_file())
            self.assertTrue((root / "内部缓存" / ".port").is_file())
            # 再次执行幂等
            self.assertEqual(paths.migrate_data_layout(tmp), [])


if __name__ == "__main__":
    unittest.main()
