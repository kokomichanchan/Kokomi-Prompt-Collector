"""AI 401 登录过期暂停与恢复、以及「仅本次用原词生图」快捷路径单元测试（纯沙箱临时目录）。"""
import io
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from PIL import Image

APP_DIR = Path(__file__).resolve().parents[1]
if str(APP_DIR) not in sys.path:
    sys.path.insert(0, str(APP_DIR))

import main
import nai
from store import Store


class TestAuthPauseAndRawGen(unittest.TestCase):
    def test_is_auth_ai_error_distinguishes_auth_from_rate_limit(self):
        self.assertTrue(main.is_auth_ai_error("claude 返回错误：Failed to authenticate. API Error: 401 OAuth access token has expired."))
        self.assertTrue(main.is_auth_ai_error("HTTP 401 Unauthorized"))
        self.assertTrue(main.is_auth_ai_error("AI 登录已过期"))
        self.assertFalse(main.is_auth_ai_error("429 Too Many Requests / rate limit"))
        self.assertFalse(main.is_auth_ai_error("Read timed out"))
        transient_refresh = (
            "claude 返回错误：Failed to refresh OAuth token: another Claude Code process is refreshing it "
            "or exited mid-refresh. This is usually transient; retry in a minute"
        )
        self.assertFalse(main.is_auth_ai_error(transient_refresh))
        self.assertTrue(main.is_temp_ai_error(transient_refresh))

    def test_ai_router_clear_auth_error(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            router = main.AIRouter({"ai_backend": "none"}, tmp)
            router.status.update(auth_error="401 expired", fails_in_row=3, last_error="401 expired")
            router.clear_auth_error()
            self.assertEqual(router.status["auth_error"], "")
            self.assertEqual(router.status["fails_in_row"], 0)
            self.assertEqual(router.status["last_error"], "")

    def test_one_shot_raw_preview_skips_edit_without_changing_global_setting(self):
        raw_png = io.BytesIO()
        Image.new("RGB", (48, 48), "white").save(raw_png, "PNG")
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            app = main.App.__new__(main.App)
            app.store = Store(os.path.join(tmp, "prompts.db"))
            try:
                app.settings = dict(main.DEFAULTS, **{
                    "nai_mode": "manual",
                    "nai_provider": "nai",
                    "nai_token": "pst-test",
                    "nai_edit_mode": "both",
                    "nai_edit_character": "my_char",
                    "nai_edit_style": "my_style",
                    "ai_backend": "claude_code",
                })
                app.nai = nai.NovelAI(app.settings, tmp)
                app.ai = Mock()
                app.ai.edit_prompt = Mock(side_effect=AssertionError("原词直出不应调用换角色 AI"))
                rid = app.store.insert_message(dict(
                    chat="测试群", msg_id="m_raw_1", sender="群友", kind="text",
                    text="1girl, blue eyes, sunset", is_prompt=1, category=main.CAT,
                    ai_state="done", judged_by="rule",
                ))
                q = app.queue_preview(rid, raw=True)
                self.assertTrue(q["ok"])
                task = app._next_preview()
                self.assertIsNotNone(task)
                _rid, text, key, _old, title, _ids, auto, raw = task
                self.assertFalse(auto)
                self.assertTrue(raw)

                with patch.object(app.nai, "preflight", return_value={"anlas": 0}), \
                     patch.object(nai, "_request", return_value=(raw_png.getvalue(), {"Content-Type": "image/png"})) as req:
                    info = app.nai.generate(text, key, free_only=False, rewrite=app.ai.edit_prompt, title=title or "", skip_edit=raw)
                self.assertTrue(info.get("raw_once"))
                sent_body = req.call_args.args[2]
                self.assertNotIn("my_char", json.dumps(sent_body))
                self.assertNotIn("my_style", json.dumps(sent_body))
                # 全局设置保持不变
                self.assertEqual(app.settings["nai_edit_mode"], "both")
            finally:
                app.store.db.close()


if __name__ == "__main__":
    unittest.main()
