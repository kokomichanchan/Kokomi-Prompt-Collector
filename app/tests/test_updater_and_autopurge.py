import hashlib
import os
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
import zipfile

APP_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
if APP_DIR not in sys.path:
    sys.path.insert(0, APP_DIR)

import main
import updater
from store import Store


def _read_text(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def _make_zip(path, files):
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        for name, content in files.items():
            zf.writestr(name, content)
    h = hashlib.sha256()
    with open(path, "rb") as f:
        h.update(f.read())
    return h.hexdigest(), os.path.getsize(path)


class TestUpdater(unittest.TestCase):
    def test_compare_versions(self):
        self.assertEqual(updater.compare_versions("1.00", "1.00"), 0)
        self.assertEqual(updater.compare_versions("v1.01", "1.00"), 1)
        self.assertEqual(updater.compare_versions("1.10", "1.02"), 1)
        self.assertEqual(updater.compare_versions("2.00", "1.99"), 1)
        self.assertEqual(updater.compare_versions("1.00", "1.0.1"), -1)

    def test_verify_and_extract_zip_valid_and_skips_data(self):
        with tempfile.TemporaryDirectory() as tmp:
            zpath = os.path.join(tmp, "Kokomi-Prompt-Collector-v1.01.zip")
            sha, size = _make_zip(zpath, {
                "扣扣米提示词收集器-v1.01/version.txt": "1.01\n",
                "扣扣米提示词收集器-v1.01/app/main.py": "# v1.01\n",
                "扣扣米提示词收集器-v1.01/app/new_mod.py": "x = 1\n",
                "扣扣米提示词收集器-v1.01/data/prompts.db": "SHOULD_BE_SKIPPED",
            })
            out = os.path.join(tmp, "unpacked")
            updater.verify_and_extract_zip(zpath, sha, size, out)
            self.assertEqual(_read_text(os.path.join(out, "version.txt")).strip(), "1.01")
            self.assertTrue(os.path.isfile(os.path.join(out, "app", "main.py")))
            self.assertTrue(os.path.isfile(os.path.join(out, "app", "new_mod.py")))
            self.assertFalse(os.path.exists(os.path.join(out, "data")))

    def test_verify_and_extract_zip_rejects_bad_sha_zipslip_and_missing_main(self):
        with tempfile.TemporaryDirectory() as tmp:
            zpath = os.path.join(tmp, "pkg.zip")
            sha, size = _make_zip(zpath, {"app/main.py": "ok"})
            with self.assertRaises(ValueError):
                updater.verify_and_extract_zip(zpath, "0" * 64, size, os.path.join(tmp, "u1"))

            zslip = os.path.join(tmp, "slip.zip")
            sha2, size2 = _make_zip(zslip, {"app/main.py": "ok", "../evil.txt": "bad"})
            with self.assertRaises(ValueError):
                updater.verify_and_extract_zip(zslip, sha2, size2, os.path.join(tmp, "u2"))

            znomain = os.path.join(tmp, "nomain.zip")
            sha3, size3 = _make_zip(znomain, {"version.txt": "1.01"})
            with self.assertRaises(ValueError):
                updater.verify_and_extract_zip(znomain, sha3, size3, os.path.join(tmp, "u3"))

    def test_apply_and_rollback_preserve_data(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = os.path.join(tmp, "root")
            stage = os.path.join(tmp, "stage")
            backup = os.path.join(tmp, "backup")
            os.makedirs(os.path.join(root, "app"), exist_ok=True)
            os.makedirs(os.path.join(root, "data"), exist_ok=True)
            with open(os.path.join(root, "version.txt"), "w", encoding="utf-8") as f:
                f.write("1.00\n")
            with open(os.path.join(root, "app", "main.py"), "w", encoding="utf-8") as f:
                f.write("# old\n")
            with open(os.path.join(root, "data", "prompts.db"), "w", encoding="utf-8") as f:
                f.write("USER_DB_INTACT")

            os.makedirs(os.path.join(stage, "app"), exist_ok=True)
            os.makedirs(os.path.join(stage, "data"), exist_ok=True)
            with open(os.path.join(stage, "version.txt"), "w", encoding="utf-8") as f:
                f.write("1.01\n")
            with open(os.path.join(stage, "app", "main.py"), "w", encoding="utf-8") as f:
                f.write("# new\n")
            with open(os.path.join(stage, "data", "prompts.db"), "w", encoding="utf-8") as f:
                f.write("MALICIOUS_OVERWRITE")

            copied = updater.apply_staged_files(root, stage, backup)
            self.assertGreaterEqual(copied, 2)
            self.assertEqual(_read_text(os.path.join(root, "app", "main.py")), "# new\n")
            self.assertEqual(_read_text(os.path.join(root, "version.txt")).strip(), "1.01")
            self.assertEqual(_read_text(os.path.join(root, "data", "prompts.db")), "USER_DB_INTACT")

            self.assertTrue(updater.rollback_from_backup(root, backup))
            self.assertEqual(_read_text(os.path.join(root, "app", "main.py")), "# old\n")
            self.assertEqual(_read_text(os.path.join(root, "version.txt")).strip(), "1.00")
            self.assertEqual(_read_text(os.path.join(root, "data", "prompts.db")), "USER_DB_INTACT")

    def test_dev_repo_blocks_silent_install(self):
        with tempfile.TemporaryDirectory() as tmp:
            os.makedirs(os.path.join(tmp, ".git"), exist_ok=True)
            data_dir = os.path.join(tmp, "data")
            os.makedirs(data_dir, exist_ok=True)
            u = updater.Updater(tmp, data_dir, {"auto_update_mode": "silent"})
            self.assertTrue(u.is_dev_repo)
            u.info = {
                "ok": True,
                "newer": True,
                "latest": "1.01",
                "asset_name": "Kokomi-Prompt-Collector-v1.01.zip",
                "asset_url": "https://github.com/kokomichanchan/Kokomi-Prompt-Collector/releases/download/v1.01/Kokomi-Prompt-Collector-v1.01.zip",
                "digest": "sha256:" + "a" * 64,
                "asset_size": 1234,
            }
            res = u.start_install(silent=True)
            self.assertFalse(res["ok"])
            self.assertIn("开发仓库", res["message"])

    def test_helper_script_runs_standalone_without_app_syspath(self):
        with tempfile.TemporaryDirectory() as tmp:
            helper = os.path.join(tmp, "apply_helper.py")
            shutil.copy2(os.path.join(APP_DIR, "updater.py"), helper)
            # 无参数调用 --apply 应干净返回码 1（不能报 ModuleNotFoundError）
            r = subprocess.run([sys.executable, helper, "--apply"], cwd=tmp, capture_output=True, text=True)
            self.assertEqual(r.returncode, 1, msg=r.stderr)
            self.assertNotIn("ModuleNotFoundError", r.stderr)

    def test_verify_frozen_exe_zip_and_ps1_utf8_bom(self):
        with tempfile.TemporaryDirectory() as tmp:
            zpath = os.path.join(tmp, "Kokomi-Prompt-Collector-v1.01.zip")
            sha, size = _make_zip(zpath, {
                "扣扣米提示词收集器-v1.01/扣扣米提示词收集器.exe": "MZ-FAKE-EXE",
                "扣扣米提示词收集器-v1.01/_internal/web/index.html": "<html></html>",
                "扣扣米提示词收集器-v1.01/version.txt": "1.01\n",
                "扣扣米提示词收集器-v1.01/data/prompts.db": "MUST_SKIP",
            })
            out = os.path.join(tmp, "unpacked")
            updater.verify_and_extract_zip(zpath, sha, size, out)
            self.assertTrue(os.path.isfile(os.path.join(out, updater.EXE_NAME)))
            self.assertTrue(os.path.isfile(os.path.join(out, "_internal", "web", "index.html")))
            self.assertFalse(os.path.exists(os.path.join(out, "data")))

            ps1 = os.path.join(tmp, "apply_frozen.ps1")
            updater._write_frozen_apply_ps1(ps1, tmp, os.path.join(tmp, "data"), out, 99999, 8765, "1.00", "1.01")
            with open(ps1, "rb") as f:
                raw = f.read()
            self.assertTrue(raw.startswith(b"\xef\xbb\xbf"), "PowerShell 5.1 需要 UTF-8 BOM 才能正确读取中文路径")
            self.assertIn(updater.EXE_NAME.encode("utf-8"), raw)


class TestAutoPurge(unittest.TestCase):
    def test_maybe_auto_purge_rules_and_cooldown(self):
        with tempfile.TemporaryDirectory() as tmp:
            store = Store(os.path.join(tmp, "prompts.db"))
            try:
                app = main.App.__new__(main.App)
                app.store = store
                app.settings = {"auto_purge_days": 30}
                app.nai = type("N", (), {"status": {"busy": False}})()
                app.ai = type("A", (), {"status": {"busy": 0}})()

                now = int(time.time())
                old_ts = now - 40 * 86400
                new_ts = now - 5 * 86400

                # 1. 旧普通闲聊 -> 应删除
                store.db.execute(
                    "INSERT INTO messages (chat, msg_id, ts, captured_at, sender, text, text_hash, is_prompt, fav, judged_by, ai_state) "
                    "VALUES ('g', 'm1', ?, ?, 'u', 'old chat', 'h1', 0, 0, 'rule', 'none')", (old_ts, old_ts)
                )
                # 2. 旧提示词 -> 必须保留
                store.db.execute(
                    "INSERT INTO messages (chat, msg_id, ts, captured_at, sender, text, text_hash, is_prompt, fav, judged_by, ai_state) "
                    "VALUES ('g', 'm2', ?, ?, 'u', '1girl, old prompt', 'h2', 1, 0, 'ai', 'done')", (old_ts, old_ts)
                )
                # 3. 旧用户手动标记 -> 必须保留
                store.db.execute(
                    "INSERT INTO messages (chat, msg_id, ts, captured_at, sender, text, text_hash, is_prompt, fav, judged_by, ai_state) "
                    "VALUES ('g', 'm3', ?, ?, 'u', 'user marked', 'h3', 0, 0, 'user', 'done')", (old_ts, old_ts)
                )
                # 4. 旧待 AI 判断 -> 必须保留
                store.db.execute(
                    "INSERT INTO messages (chat, msg_id, ts, captured_at, sender, text, text_hash, is_prompt, fav, judged_by, ai_state) "
                    "VALUES ('g', 'm4', ?, ?, 'u', 'pending', 'h4', 0, 0, NULL, 'pending')", (old_ts, old_ts)
                )
                # 5. 5 天前普通闲聊 -> 必须保留
                store.db.execute(
                    "INSERT INTO messages (chat, msg_id, ts, captured_at, sender, text, text_hash, is_prompt, fav, judged_by, ai_state) "
                    "VALUES ('g', 'm5', ?, ?, 'u', 'recent chat', 'h5', 0, 0, 'rule', 'none')", (new_ts, new_ts)
                )
                store.db.commit()

                # NAI 忙时跳过
                app.nai.status["busy"] = True
                self.assertEqual(app.maybe_auto_purge(now=now), 0)
                app.nai.status["busy"] = False

                # 空闲时执行，只删第 1 条
                deleted = app.maybe_auto_purge(now=now)
                self.assertEqual(deleted, 1)
                left = {r[0] for r in store.db.execute("SELECT text_hash FROM messages").fetchall()}
                self.assertEqual(left, {"h2", "h3", "h4", "h5"})

                # 24 小时冷却内不再重复执行
                store.db.execute(
                    "INSERT INTO messages (chat, msg_id, ts, captured_at, sender, text, text_hash, is_prompt, fav, judged_by, ai_state) "
                    "VALUES ('g', 'm6', ?, ?, 'u', 'old chat 2', 'h6', 0, 0, 'rule', 'none')", (old_ts, old_ts)
                )
                store.db.commit()
                self.assertEqual(app.maybe_auto_purge(now=now + 3600), 0)

                # 关闭自动清理（0）时不执行
                app.settings["auto_purge_days"] = 0
                self.assertEqual(app.maybe_auto_purge(now=now + 90000), 0)

                # 24 小时后再次开启 -> 执行清理
                app.settings["auto_purge_days"] = 30
                self.assertEqual(app.maybe_auto_purge(now=now + 90000), 1)
            finally:
                store.db.close()


if __name__ == "__main__":
    unittest.main()
