"""判断规则升级回归测试：求词简写、@ 分级联动与配图追踪、NAI 新语法、换角色容错、AI 临时错误保护。"""
import json
import logging
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ai
import detector
import imagelink
import promptedit as edit
from store import Store


class AskAndDetectorTests(unittest.TestCase):
    def test_is_ask_slang_and_boundaries(self):
        for yes in ("k", "K", "k [表情]", "kk", "kkk", "kt", "kkt", "kktag", "kko", "kkoc", "kky",
                    "看看", "康康~", "看下", "求原图", "求画风", "求画师", "原图", "@群友 k"):
            with self.subTest(yes=yes):
                self.assertTrue(imagelink.is_ask(yes))
        for no in ("", "4k wallpaper", "ok", "10k resolution", "我明天再看看这个方案到底怎么改会更好用一些",
                   "a lighthouse by the ocean at sunset"):
            with self.subTest(no=no):
                self.assertFalse(imagelink.is_ask(no))

    def test_nai_v45_v5_syntax_and_year_2026(self):
        samples = [
            "1girl, year 2026, cinematic lighting | girl, silver hair, source#hug | girl, gold eyes, target#hug",
            '[主提示词]\n1girl, starry sky, soft lighting, detailed background, teXt: "HELLO"\n[角色1]\ngirl, short hair, smile\n[UC]\nworst quality, lowres',
            "masterpiece, best quality, night street, neon lights, rain reflections\nchar1: girl, white hair, red eyes, black coat",
        ]
        for s in samples:
            with self.subTest(s=s[:30]):
                sc, cat, _ = detector.analyze(s)
                self.assertEqual(cat, detector.CAT)
                self.assertGreaterEqual(sc, 60)

    def test_video_regex_does_not_hit_years(self):
        self.assertIsNone(detector.RE_VIDEO.search("1990s anime style, 2019s retro illustration"))
        self.assertIsNotNone(detector.RE_VIDEO.search("5s slow motion camera zooms"))

    def test_dead_code_penalties_now_active(self):
        ask_long = "请问各位大佬能不能发一下提示词啊，刚刚上面那张光影和画风真的太好看了，我找了半天都没找到原图和咒语，谁有的话可以发一下吗非常感谢各位大佬！"
        self.assertGreaterEqual(len(ask_long), 60)
        self.assertLess(len(ask_long), 120)
        sc_ask, _, why_ask = detector.analyze(ask_long)
        self.assertIn("像是在求提示词", why_ask)
        self.assertLess(sc_ask, 25)

        url_long = "https://example.com/share/abcdef1234567890 这是一个普通的网页分享链接，里面有工具介绍和说明文档大家可以点进去看看"
        sc_url, _, _ = detector.analyze(url_long)
        self.assertLess(sc_url, 25)


class GradedMentionAndImageLinkTests(unittest.TestCase):
    def setUp(self):
        self.store = Store(":memory:")
        self.addCleanup(self.store.db.close)

    def make_app(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
            app = main.App.__new__(main.App)
            app.store = self.store
            app.settings = {**main.DEFAULTS, "ai_backend": "none"}
            app.ai = Mock()
            app.ai.available.return_value = False
            app.ai.status = {"busy": 0, "last_ok": 0, "fails_in_row": 0, "last_error": ""}
            app.ai_flush = False
            app.stop_flag = False
            return main, app

    def test_graded_reply_and_mention_bonuses(self):
        main, app = self.make_app()
        now = int(time.time())
        # 构造一条基础分固定在 20 的消息，用来精确观察 +20 / +12 / +5 梯度
        base_text = "x" * 70
        with patch.object(main, "analyze", return_value=(20, detector.CAT, [])):
            # 1) 正式引用求词（k） -> +20 = 40
            m1 = dict(chat="群A", msg_id="m1", sender="发图人", kind="text", ts=now,
                      text=base_text + "1", reply_text="k", mentions=["求词人"])
            app.on_message(m1)
            self.assertEqual(m1["score"], 40)

            # 2) 先由“求词人”发一条极简求词“看看”
            self.store.insert_message(dict(chat="群A", msg_id="ask1", sender="求词人", kind="text", ts=now + 1, text="看看"))
            # 无正式引用，但 @ 了刚求词的“求词人” -> +12 = 32
            m2 = dict(chat="群A", msg_id="m2", sender="发图人", kind="text", ts=now + 60,
                      text=base_text + "2", mentions=["求词人"])
            app.on_message(m2)
            self.assertEqual(m2["score"], 32)

            # 3) 无正式引用，@ 了没求过词的路人，且基础分 >= 15 -> +5 = 25
            m3 = dict(chat="群A", msg_id="m3", sender="发图人", kind="text", ts=now + 70,
                      text=base_text + "3", mentions=["路人"])
            app.on_message(m3)
            self.assertEqual(m3["score"], 25)

        # 4) 基础分 0 的纯聊天即使 @ 了求词人也不加分
        with patch.object(main, "analyze", return_value=(0, None, [])):
            m4 = dict(chat="群A", msg_id="m4", sender="发图人", kind="text", ts=now + 80,
                      text=base_text + "4", mentions=["求词人"])
            app.on_message(m4)
            self.assertEqual(m4["score"], 0)

    def test_mention_based_image_linking(self):
        tmp = tempfile.TemporaryDirectory(dir=Path.cwd())
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        cache = Mock(files={})
        cache.candidates.return_value = []
        cache.best_path.side_effect = lambda name: cache.files.get(name, {}).get("ori")
        linker = imagelink.ImageLinker(self.store, cache, tmp.name)

        def add_img(sender, md5, ts):
            rid = self.store.insert_message(dict(chat="群B", sender=sender, kind="image", msg_id=f"i_{md5}",
                                                 ts=ts, text="[图片]", imgs=[[100, 100]]))
            self.store.update(rid, img_md5=json.dumps([md5]))
            path = root / (md5 + ".jpg")
            Image.new("RGB", (32, 32), "white").save(path)
            cache.files[md5] = {"ori": str(path)}
            return rid

        # 场景 1: at_chain（发图人发图 -> 求词人引用图发 "k" -> 发词人只 @ 求词人发提示词）
        img1 = add_img("画师A", "pic1", 1000)
        self.store.insert_message(dict(chat="群B", sender="求词B", kind="text", msg_id="q1", ts=1010,
                                       text="k", reply_sender="画师A", reply_imgs=[[100, 100]]))
        p1 = self.store.insert_message(dict(chat="群B", sender="搬运C", kind="text", msg_id="p1", ts=1020,
                                            text="a lighthouse prompt 1", is_prompt=1, mentions=["求词B"]))
        linker.link()
        src1 = self.store.detail(p1)["src"]
        self.assertEqual((src1["from"], src1["via"], src1["md5s"]), (img1, "at_chain", ["pic1"]))

        # 场景 2: at_mention（发图人发图 -> 求词人 @ 发图人发 "kko" -> 发词人只 @ 求词人发提示词）
        img2 = add_img("画师D", "pic2", 2000)
        self.store.insert_message(dict(chat="群B", sender="求词E", kind="text", msg_id="q2", ts=2010,
                                       text="kko", mentions=["画师D"]))
        p2 = self.store.insert_message(dict(chat="群B", sender="搬运F", kind="text", msg_id="p2", ts=2020,
                                            text="a lighthouse prompt 2", is_prompt=1, mentions=["求词E"]))
        linker.link()
        src2 = self.store.detail(p2)["src"]
        self.assertEqual((src2["from"], src2["via"], src2["md5s"]), (img2, "at_mention", ["pic2"]))


class PromptEditToleranceTests(unittest.TestCase):
    def plan(self, *sections, filters=None):
        sel = filters or list(edit.DEFAULT_FILTERS)
        return {
            "sections": [{"id": i, "text": s} for i, s in enumerate(sections)],
            "filters": {k: edit.CATEGORIES[k][1] for k in sel},
        }

    def test_whitespace_and_trailing_comma_tolerance(self):
        plan = self.plan("1girl, old   hero,\nblue\neyes, sunset")
        res = {"ok": True, "main": 0, "cuts": [
            {"section": 0, "kind": "identity", "text": "old hero,"},
            {"section": 0, "kind": "eyes", "text": "blue eyes"},
        ]}
        _, edited = edit.apply(plan, res)
        self.assertEqual(edited[0], "1girl, sunset")

    def test_duplicate_tag_in_single_owner_section_ok_but_multi_shared_rejected(self):
        # 单人提示词里同一个标签写了两次 -> 同步清理
        plan_single = self.plan("1girl, old hero, sunset, old hero")
        _, edited = edit.apply(plan_single, {"ok": True, "main": 0, "cuts": [{"section": 0, "kind": "identity", "text": "old hero"}]})
        self.assertEqual(edited[0], "1girl, sunset")

        # 多人共用主提示词里同词出现两次 -> 仍然保守拒绝，不误删配角
        plan_multi = self.plan("2girls, red ribbon, red ribbon", "girl, wink", "girl, smile")
        with self.assertRaises(edit.EditError):
            edit.apply(plan_multi, {"ok": True, "main": 1, "cuts": [{"section": 0, "kind": "accessory", "text": "red ribbon"}]})

    def test_mixed_weight_edge_trim(self):
        plan = self.plan("1girl, 1.2::old hero, smile::, sunset", filters=["identity"])
        _, edited = edit.apply(plan, {"ok": True, "main": 0, "cuts": [{"section": 0, "kind": "identity", "text": "1.2::old hero"}]})
        self.assertEqual(edited[0], "1girl, 1.2::smile::, sunset")

        plan2 = self.plan("1girl, 1.2::smile, old hero::, sunset", filters=["identity"])
        _, edited2 = edit.apply(plan2, {"ok": True, "main": 0, "cuts": [{"section": 0, "kind": "identity", "text": "old hero::"}]})
        self.assertEqual(edited2[0], "1girl, 1.2::smile::, sunset")


class TempAIErrorTests(unittest.TestCase):
    def test_temp_error_classifier(self):
        for err in (
            RuntimeError("claude 返回错误：You've hit your 5-hour limit"),
            RuntimeError("claude 返回错误：Failed to authenticate. API Error: 401"),
            ai.ApiError(429, "rate limit exceeded"),
            TimeoutError("timed out"),
            ConnectionError("connection reset"),
        ):
            with self.subTest(err=str(err)):
                with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                        patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
                    import main
                    self.assertTrue(main.is_temp_ai_error(err))

    def test_temp_error_does_not_burn_ai_tries(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
            app = main.App.__new__(main.App)
            app.store = Store(":memory:")
            self.addCleanup(app.store.db.close)
            app.settings = {**main.DEFAULTS, "ai_wait": 0, "ai_batch": 1, "ai_daily_limit": 0}
            app.ai = Mock()
            app.ai.available.return_value = True
            app.ai.status = {"busy": 0, "last_ok": 0, "fails_in_row": 0, "last_error": ""}
            app.ai_flush = False
            app.imgcheck = Mock()
            app.imgcheck.step.return_value = False
            rid = app.store.insert_message(dict(chat="测试", kind="text", msg_id="1", text="a" * 70,
                                                score=40, is_prompt=None, judged_by="rule", ai_state="pending"))
            calls = [0]

            def fail_temp(pending):
                calls[0] += 1
                app.stop_flag = True
                raise RuntimeError("claude 返回错误：You've hit your 5-hour limit")

            app.ai.classify.side_effect = fail_temp
            app.stop_flag = False
            app.ai_loop()
            row = app.store.get(rid)
            self.assertEqual(calls[0], 1)
            self.assertEqual(row["ai_state"], "pending")
            self.assertEqual(row["ai_tries"], 0)


if __name__ == "__main__":
    unittest.main()
