"""补位 LLM 调度、分级熔断冷却、安全拒答补救与视觉能力过滤单元测试（纯离线）。"""
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import Mock

APP_DIR = Path(__file__).resolve().parents[1]
if str(APP_DIR) not in sys.path:
    sys.path.insert(0, str(APP_DIR))

import ai
import promptedit


def _fake_backend(ready=True, can_see=True):
    b = Mock()
    b.exe = ""
    b.ready.return_value = (ready, "" if ready else "未就绪")
    b.can_see.return_value = can_see
    b.model.return_value = "mock-model"
    return b


class TestAIFallback(unittest.TestCase):
    def _make_router(self, tmp, settings, backends):
        router = ai.AIRouter({"ai_backend": "none"}, tmp)
        router.backends = backends
        router.settings = settings
        router.refresh()
        return router

    def test_quota_failover_cooldown_and_auto_recovery(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            b1 = _fake_backend()
            b2 = _fake_backend()
            b1.classify.side_effect = RuntimeError("Codex 额度暂时用完了，429 quota exceeded")
            b2.classify.return_value = {1: {"id": 1, "is_prompt": True, "title": "补位标题"}}
            router = self._make_router(tmp, {
                "ai_backend": "codex", "ai_fallback_1": "dsh", "ai_fallback_2": "",
            }, {"codex": b1, "dsh": b2})

            # 第 1 次：主 AI 额度耗尽 -> 立刻切到 dsh 补位成功
            r1 = router.classify([{"id": 1, "text": "1girl"}])
            self.assertEqual(r1[1]["title"], "补位标题")
            self.assertEqual(b1.classify.call_count, 1)
            self.assertEqual(b2.classify.call_count, 1)
            self.assertTrue(router.status["fallback_active"])
            self.assertEqual(router.status["active_backend"], "dsh")
            self.assertEqual(router.status["primary_cooldown"]["kind"], "quota")

            # 第 2 次（冷却期内）：直接走 dsh，不再撞墙主 AI
            r2 = router.classify([{"id": 1, "text": "1girl"}])
            self.assertEqual(r2[1]["title"], "补位标题")
            self.assertEqual(b1.classify.call_count, 1)
            self.assertEqual(b2.classify.call_count, 2)

            # 冷却到期后：自动试切回主 AI，成功后恢复主 AI 状态
            router._cooldowns["codex"]["until"] = time.time() - 1
            b1.classify.side_effect = None
            b1.classify.return_value = {1: {"id": 1, "is_prompt": True, "title": "主AI恢复"}}
            r3 = router.classify([{"id": 1, "text": "1girl"}])
            self.assertEqual(r3[1]["title"], "主AI恢复")
            self.assertEqual(b1.classify.call_count, 2)
            self.assertFalse(router.status["fallback_active"])
            self.assertEqual(router.status["active_backend"], "codex")
            self.assertIsNone(router.status["primary_cooldown"])

    def test_auth_error_failover_and_all_auth_paused(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            b1 = _fake_backend()
            b2 = _fake_backend()
            b1.classify.side_effect = RuntimeError("401 OAuth access token has expired")
            b2.classify.return_value = {1: {"id": 1, "is_prompt": True, "title": "补位成功"}}
            router = self._make_router(tmp, {
                "ai_backend": "claude_code", "ai_fallback_1": "codex",
            }, {"claude_code": b1, "codex": b2})

            res = router.classify([{"id": 1, "text": "1girl"}])
            self.assertEqual(res[1]["title"], "补位成功")
            self.assertTrue(router.status["fallback_active"])
            self.assertEqual(router.status["primary_cooldown"]["kind"], "auth")
            self.assertEqual(router.status["primary_cooldown"]["until"], 0)

            # 若补位也登录过期，下一次调用直接抛出认证错误，不空转
            b2.classify.side_effect = RuntimeError("HTTP 401 Unauthorized")
            with self.assertRaises(RuntimeError) as ctx:
                router.classify([{"id": 1, "text": "1girl"}])
            self.assertIn("401", str(ctx.exception))
            with self.assertRaises(RuntimeError) as ctx2:
                router.classify([{"id": 1, "text": "1girl"}])
            self.assertIn("401", str(ctx2.exception))
            # 确认全认证暂停时没有再次发请求
            self.assertEqual(b1.classify.call_count, 1)
            self.assertEqual(b2.classify.call_count, 2)

    def test_three_tier_chain_temp_cooldown(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            b1, b2, b3 = _fake_backend(), _fake_backend(), _fake_backend()
            b1.classify.side_effect = RuntimeError("connection timed out")
            b2.classify.side_effect = RuntimeError("HTTP 503 service unavailable")
            b3.classify.return_value = {1: {"id": 1, "is_prompt": True, "title": "第三补位"}}
            router = self._make_router(tmp, {
                "ai_backend": "antigravity", "ai_fallback_1": "codex", "ai_fallback_2": "dsh",
            }, {"antigravity": b1, "codex": b2, "dsh": b3})

            res = router.classify([{"id": 1, "text": "1girl"}])
            self.assertEqual(res[1]["title"], "第三补位")
            self.assertEqual(router.status["active_backend"], "dsh")
            self.assertEqual(router._cooldowns["antigravity"]["kind"], "temp")
            self.assertEqual(router._cooldowns["codex"]["kind"], "temp")

    def test_safety_refusal_and_edit_fallback_do_not_cooldown_primary(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            b1, b2 = _fake_backend(), _fake_backend()
            b1.classify.return_value = {1: {"id": 1, "is_prompt": True, "refused": True}}
            b2.classify.return_value = {1: {"id": 1, "is_prompt": True, "title": "补位救回标题", "summary": "画面"}}
            router = self._make_router(tmp, {
                "ai_backend": "antigravity", "ai_fallback_1": "dsh", "ai_fallback_refusal": True,
            }, {"antigravity": b1, "dsh": b2})

            res = router.classify([{"id": 1, "text": "nsfw prompt"}])
            self.assertEqual(res[1]["title"], "补位救回标题")
            # 主 AI 只是单条安全拒答，不能进入冷却
            self.assertNotIn("antigravity", router._cooldowns)

            # edit_prompt：主 AI 拒答 -> 补位救回，且不冷却主 AI
            plan = {"sections": [{"id": 0, "text": "1girl, blue hair, sunset"}], "filters": {"hair": "头发"}}
            b1.ask.return_value = {"refusal": True}
            b2.ask.return_value = {"ok": True, "main": 0, "cuts": [{"section": 0, "kind": "hair", "text": "blue hair"}]}
            main_idx, edited = router.edit_prompt(plan)
            self.assertEqual(main_idx, 0)
            self.assertEqual(edited[0], "1girl, sunset")
            self.assertNotIn("antigravity", router._cooldowns)

            # 关闭安全拒答补位时，直接返回主 AI 的拒答保留结果，不调补位
            b2.classify.reset_mock()
            router.settings["ai_fallback_refusal"] = False
            res_no = router.classify([{"id": 1, "text": "nsfw prompt"}])
            self.assertTrue(res_no[1]["refused"])
            b2.classify.assert_not_called()

    def test_vision_skips_non_vision_fallback(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            b1 = _fake_backend(can_see=True)
            b2 = _fake_backend(can_see=False)
            b3 = _fake_backend(can_see=True)
            b1.check_images.side_effect = RuntimeError("timeout")
            b3.check_images.return_value = {1: {"id": 1, "related": True}}
            router = self._make_router(tmp, {
                "ai_backend": "antigravity", "ai_fallback_1": "dsh", "ai_fallback_2": "codex",
            }, {"antigravity": b1, "dsh": b2, "codex": b3})

            res = router.check_images([{"id": 1, "text": "cat", "image": b"jpg"}])
            self.assertTrue(res[1]["related"])
            b2.check_images.assert_not_called()
            self.assertEqual(b3.check_images.call_count, 1)


if __name__ == "__main__":
    unittest.main()
