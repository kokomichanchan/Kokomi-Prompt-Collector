"""离线测试 AI 与 NAI 每日上限：达限后 AI 退回离线规则、自动生图停止但手动生图照常放行。"""
import logging
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import nai
from store import Store


class DailyLimits(unittest.TestCase):
    def make_app(self, tmp):
        with patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
        app = main.App.__new__(main.App)
        app.settings = {**main.DEFAULTS, "nai_mode": "auto", "nai_token": "mock", "ai_daily_limit": 2, "nai_auto_per_day": 2}
        app.store = Store(":memory:")
        self.addCleanup(app.store.db.close)
        app.nai = nai.NovelAI(app.settings, tmp)
        app.ai = Mock()
        app.ai.available.return_value = True
        app.ai_flush = False
        app._auto_times = []
        return app, main

    def test_ai_daily_limit_falls_back_to_rules(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            app, main = self.make_app(tmp)
            now = int(time.time())
            yesterday = app.store._today_start() - 3600
            # 昨天的调用与测试调用不计入今日上限
            app.store.record_ai_call({"ts": yesterday, "kind": "judge", "backend": "claude_code", "n": 1, "ok": 1, "secs": 1})
            app.store.record_ai_call({"ts": now, "kind": "test", "backend": "claude_code", "n": 2, "ok": 1, "secs": 1})
            app.store.record_ai_call({"ts": now, "kind": "judge", "backend": "claude_code", "n": 1, "ok": 1, "secs": 1})
            self.assertEqual(app.store.ai_today_count(), 1)
            self.assertFalse(app.ai_daily_reached())

            app.store.record_ai_call({"ts": now, "kind": "edit", "backend": "claude_code", "n": 1, "ok": 1, "secs": 1})
            self.assertEqual(app.store.ai_today_count(), 2)
            self.assertTrue(app.ai_daily_reached())

            # 超过上限后，新进来的候选中等分数消息直接走离线规则，不进 AI pending
            cand_hi = "1girl, solo, silver hair, red eyes, school uniform, cherry blossoms, looking at viewer, depth of field"
            with patch.object(main, "analyze", return_value=(52, main.CAT, ["规则"])):
                app.on_message({"chat": "群", "msg_id": "m1", "sender": "A", "kind": "text", "text": cand_hi})
            r1 = app.store.get(1)
            self.assertEqual((r1["is_prompt"], r1["judged_by"], r1["ai_state"]), (1, "rule", "none"))

            with patch.object(main, "analyze", return_value=(30, main.CAT, ["低分"])):
                app.on_message({"chat": "群", "msg_id": "m2", "sender": "A", "kind": "text", "text": "普通长消息" * 20})
            r2 = app.store.get(2)
            self.assertEqual((r2["is_prompt"], r2["judged_by"], r2["ai_state"]), (0, "rule", "none"))

            # 填 0 表示不限制
            app.settings["ai_daily_limit"] = 0
            self.assertFalse(app.ai_daily_reached())

    def test_nai_daily_limit_stops_auto_only_not_manual(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            app, main = self.make_app(tmp)
            now = int(time.time())
            yesterday = app.store._today_start() - 3600
            rid = app.store.insert_message(dict(chat="群", kind="text", msg_id="p1", text="1girl, lake, sunset",
                                                is_prompt=1, category=main.CAT, ai_state="done", judged_by="ai"))
            # 昨日记录、手动记录、失败记录均不占今日自动上限
            app.store.record_nai_call({"ts": yesterday, "provider": "nai", "model": "v5", "auto": 1, "ok": 1, "secs": 5})
            app.store.record_nai_call({"ts": now, "provider": "nai", "model": "v5", "auto": 0, "ok": 1, "secs": 5})
            app.store.record_nai_call({"ts": now, "provider": "nai", "model": "v5", "auto": 1, "ok": 0, "secs": 5})
            self.assertEqual(app.store.nai_auto_today_count(), 0)
            self.assertEqual(app._auto_pick(), rid)

            app.store.record_nai_call({"ts": now, "provider": "nai", "model": "v5", "auto": 1, "ok": 1, "secs": 5})
            app.store.record_nai_call({"ts": now, "provider": "nai", "model": "v5", "auto": 1, "ok": 1, "secs": 5})
            self.assertTrue(app.nai_daily_reached())
            self.assertIsNone(app._auto_pick())

            # 手动入队照常放行
            res = app.queue_preview(rid)
            self.assertTrue(res["ok"])
            task = app._next_preview()
            self.assertIsNotNone(task)
            self.assertEqual(task[0], rid)
            self.assertFalse(task[-1])  # auto=False

            # 需要 AI 换角色时，若 AI 达到上限也会暂停自动生图
            app.settings.update(nai_auto_per_day=0, nai_edit_mode="character", nai_edit_character="hero", ai_daily_limit=1)
            rid2 = app.store.insert_message(dict(chat="群", kind="text", msg_id="p2", text="1girl, moon, river",
                                                 is_prompt=1, category=main.CAT, ai_state="done", judged_by="ai"))
            self.assertEqual(app._auto_pick(), rid2)
            app.store.record_ai_call({"ts": now, "kind": "judge", "backend": "claude_code", "n": 1, "ok": 1, "secs": 1})
            self.assertIsNone(app._auto_pick())

    def test_same_user_burst_skips_auto_gen_but_keeps_prompts_and_manual(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            app, main = self.make_app(tmp)
            app.settings.update(nai_auto_per_day=100, nai_auto_user_window=120, nai_auto_user_limit=3)
            t0 = int(time.time()) - 300
            # 同一个人在 2 分钟内连发 5 条不同提示词（全部正常收录）
            ids = []
            for k in range(5):
                rid = app.store.insert_message(dict(
                    chat="群A", kind="text", msg_id=f"u{k}", sender="刷屏侠", ts=t0 + k * 10,
                    text=f"1girl, solo, prompt_{k}, masterpiece", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
                ids.append(rid)
            # 另一位群友在同期发的一条不受影响
            bob = app.store.insert_message(dict(
                chat="群A", kind="text", msg_id="b1", sender="路人甲", ts=t0 + 25,
                text="1girl, solo, bob_prompt, masterpiece", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))

            picked = []
            while True:
                p = app._auto_pick()
                if not p:
                    break
                picked.append(p)
                app.store.update(p, nai_state="done")
            # 路人甲 + 刷屏侠的前 3 条自动生图；刷屏侠第 4、5 条标记 skipped
            self.assertEqual(set(picked), {bob, ids[0], ids[1], ids[2]})
            self.assertEqual(app.store.get(ids[3])["nai_state"], "skipped")
            self.assertEqual(app.store.get(ids[4])["nai_state"], "skipped")
            self.assertEqual(app.store.get(ids[3])["is_prompt"], 1)

            # 被跳过自动生图的条目，用户手动点生成照常放行
            res = app.queue_preview(ids[3])
            self.assertTrue(res["ok"])
            task = app._next_preview()
            self.assertEqual(task[0], ids[3])
            self.assertFalse(task[-1])
            app.store.update(ids[3], nai_state="done")

            # 超过 2 分钟后再发一条：恢复正常自动生图
            later = app.store.insert_message(dict(
                chat="群A", kind="text", msg_id="u_later", sender="刷屏侠", ts=t0 + 200,
                text="1girl, solo, prompt_later, masterpiece", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
            self.assertEqual(app._auto_pick(), later)

    def test_same_qq_uin_across_groups_shares_burst_limit(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            app, main = self.make_app(tmp)
            app.settings.update(nai_auto_per_day=100, nai_auto_user_window=120, nai_auto_user_limit=3)
            # 不同群、不同群名片，但 people 表里对应同一个 QQ 号
            app.store.set_uin("群1", "马甲A", "888888")
            app.store.set_uin("群2", "马甲B", "888888")
            t0 = int(time.time()) - 30
            app.store.insert_message(dict(chat="群1", kind="text", msg_id="g1", sender="马甲A", ts=t0,
                                          text="1girl, cross_1", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
            app.store.insert_message(dict(chat="群1", kind="text", msg_id="g2", sender="马甲A", ts=t0 + 5,
                                          text="1girl, cross_2", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
            app.store.insert_message(dict(chat="群2", kind="text", msg_id="g3", sender="马甲B", ts=t0 + 10,
                                          text="1girl, cross_3", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
            fourth = app.store.insert_message(dict(chat="群2", kind="text", msg_id="g4", sender="马甲B", ts=t0 + 15,
                                                   text="1girl, cross_4", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
            # 第 4 条跨群也被识别为同一 QQ 用户，跳过自动生图
            picked = app._auto_pick()
            self.assertNotEqual(picked, fourth)
            self.assertEqual(app.store.get(fourth)["nai_state"], "skipped")

            # 设为 0 表示不限制
            app.settings["nai_auto_user_limit"] = 0
            fifth = app.store.insert_message(dict(chat="群2", kind="text", msg_id="g5", sender="马甲B", ts=t0 + 20,
                                                  text="1girl, cross_5", is_prompt=1, category=main.CAT, ai_state="done", judged_by="rule"))
            self.assertEqual(app._auto_pick(), fifth)


if __name__ == "__main__":
    unittest.main()
