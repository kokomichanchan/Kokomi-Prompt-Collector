"""合成数据，模拟模型和 NAI 接口，不使用账号或真实图片。"""
import io
import json
import logging
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

from PIL import Image

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ai
import imgmeta
import nai
import promptedit as edit
from store import Store


def answer(main=0, *cuts):
    return {"ok": True, "main": main, "cuts": [{"section": i, "kind": k, "text": t} for i, k, t in cuts]}


class Replacement(unittest.TestCase):
    def setUp(self):
        self.cfg = dict(nai_edit_mode="character", nai_edit_character="1.25::my hero::, gold eyes, short hair",
                        nai_edit_style="1.3::my watercolor::", nai_edit_filters=list(edit.DEFAULT_FILTERS),
                        nai_model="nai-diffusion-5-full", nai_quality_preset="none", nai_uc="none",
                        nai_mode="manual", nai_token="mock-key", ai_backend="openai", api_base="http://unused",
                        api_model="mock")

    def change(self, text, response):
        def fake(plan):
            payload = json.dumps(plan, ensure_ascii=False)
            self.assertNotIn("style", plan["filters"])
            for word in ("my hero", "my watercolor", "mock-key", "avoid noise"):
                self.assertNotIn(word, payload)
            return edit.apply(plan, response)
        return nai.edit_for_generation(self.cfg, text, fake)

    def test_create_slot_and_keep_actions_and_negative(self):
        text = ("1girl, old name, blue_eyes, ponytail, 1.4::red hair::, dress, closed eyes, holding a hat, "
                "looking away, moonlight, artist:old, teXt: blue eyes\nNegative prompt: avoid noise\nSteps: 23")
        out = self.change(text, answer(0, (0, "identity", "old name")))
        self.assertEqual(out["chars"], [self.cfg["nai_edit_character"]])
        self.assertEqual(out["positive"], "1girl, closed eyes, holding a hat, looking away, moonlight, artist:old, teXt: blue eyes")
        self.assertEqual(out["negative"], "avoid noise")

    def test_main_not_first_and_character_negatives(self):
        self.cfg["nai_edit_mode"] = "both"
        text = ("[隐写识别]\n2girls, lake, 1.4::artist:old::\n[角色1] girl, red eyes, source#hug\n"
                "[角色2] girl, old hero, blue eyes, white shirt, target#hug, smile\n"
                "[UC] avoid noise\n[角色1 负向] fog\n[角色2 负向] wind")
        out = self.change(text, answer(2, (2, "identity", "old hero")))
        self.assertEqual(out["positive"], "2girls, lake, 1.4::artist:old::")
        self.assertEqual(out["chars"][0], "girl, red eyes, source#hug")
        self.assertEqual(out["chars"][1], self.cfg["nai_edit_character"] + ", girl, target#hug, smile")
        body = nai.build_payload(self.cfg, text, edited=out)
        self.assertEqual(body["input"], self.cfg["nai_edit_style"] + ", " + out["positive"])
        preview = nai.preview(self.cfg, text)
        self.assertEqual(preview["positive"], body["input"])
        self.assertIn("old hero", preview["chars"][1]["prompt"])
        params = body["parameters"]
        self.assertEqual([x["uc"] for x in params["characterPrompts"]], ["fog", "wind"])
        self.assertEqual([x["prompt"] for x in params["characterPrompts"]], out["chars"])
        self.assertEqual(params["v4_prompt"]["caption"]["base_caption"], body["input"])
        self.assertEqual(params["negative_prompt"], "avoid noise")

    def test_category_selection_and_user_tags_untouched(self):
        self.cfg.update(nai_edit_filters=["eyes"], nai_edit_character="any:TAG, 2::red eyes::, blue hair, red dress")
        out = self.change("1girl | girl, silver hair, blue eyes, red dress, wink", answer(1))
        self.assertEqual(out["chars"][0], self.cfg["nai_edit_character"] + ", girl, silver hair, red dress, wink")
        self.cfg["nai_edit_filters"] = []
        self.assertIn("blue eyes", self.change("1girl, blue eyes", answer())["positive"])

    def test_mixed_weights(self):
        self.cfg["nai_edit_filters"] = ["eyes"]
        for s in ("1.2::blue eyes, smile::", "1.2::smile, blue eyes::"):
            self.assertEqual(self.change("1girl, "+s, answer())["positive"], "1girl, 1.2::smile::")

    def test_style_only(self):
        self.cfg.update(nai_edit_mode="style", nai_prefix="fixed", nai_suffix="last")
        original = "1girl, oil painting, 1.1::artist:old::, autumn"
        text = original + "\nchar1: girl, black hair, blue eyes, blue hat\nUC: avoid noise"
        rewrite = Mock(side_effect=AssertionError("画风前置不应调用 AI"))
        out = nai.edit_for_generation(self.cfg, text, rewrite)
        rewrite.assert_not_called()
        self.assertEqual(out["positive"], original)
        self.assertEqual(out["chars"], ["girl, black hair, blue eyes, blue hat"])
        body = nai.build_payload(self.cfg, text, edited=out)
        self.assertEqual(body["input"], self.cfg["nai_edit_style"] + ", fixed, " + original + ", last")
        self.assertEqual(body["parameters"]["negative_prompt"], "avoid noise")
        self.assertEqual(nai.preview(self.cfg, text)["positive"], body["input"])

    def test_style_only_without_llm(self):
        style = "1.2::artist:one, artist:two::,\n0.8::artist:three::"
        self.cfg.update(nai_edit_mode="style", ai_backend="none", nai_edit_style=style + ", ",
                        nai_prefix="fixed", nai_suffix="last")
        raw = io.BytesIO()
        Image.new("RGB", (48, 48), "white").save(raw, "PNG")
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, \
                patch.object(nai, "_request", return_value=(raw.getvalue(), {})) as draw:
            gen = nai.NovelAI(self.cfg, tmp)
            gen.preflight = Mock(return_value={})
            for auto in (False, True):
                info = gen.generate("1girl, lake", "a"*32, free_only=auto)
                expected = style + ", fixed, 1girl, lake, last"
                body = draw.call_args.args[2]
                self.assertEqual(body["input"], expected)
                self.assertEqual(body["parameters"]["v4_prompt"]["caption"]["base_caption"], expected)
                image = Path(tmp, "生成图", info["file"]).read_bytes()
                self.assertEqual(imgmeta.read_meta(image)["positive"], expected)
            self.cfg["nai_edit_style"] = ", ，\n"
            with self.assertRaises(nai.NaiError):
                gen.generate("1girl, lake", "a"*32)
            self.assertEqual(draw.call_count, 2)

    def test_role_edits_cannot_remove_artist(self):
        self.cfg["nai_edit_mode"] = "both"
        for kind, token in (("style", "oil painting"), ("identity", "artist:old"), ("identity", "old")):
            with self.subTest(token=token), self.assertRaises(nai.NaiError):
                self.change("1girl, artist:old, oil painting", answer(0, (0, kind, token)))

    def test_pipe_with_uc_and_quoted_bar(self):
        out = self.change('1girl, "A|B", street | girl, blue eyes, wink\n[UC] avoid noise', answer(1))
        self.assertEqual(out["positive"], '1girl, "A|B", street')
        self.assertEqual(out["chars"], [self.cfg["nai_edit_character"] + ", girl, wink"])
        self.assertEqual(out["negative"], "avoid noise")

    def test_keep_supporting_character_and_mixed_shared_prompt(self):
        text = "2girls, blue eyes on the left, red eyes on the right | girl, blue eyes | girl, red eyes, wave"
        out = self.change(text, answer(2, (0, "eyes", "red eyes on the right")))
        self.assertEqual(out["positive"], "2girls, blue eyes on the left")
        self.assertEqual(out["chars"][0], "girl, blue eyes")
        self.assertNotIn("red eyes", out["chars"][1])

    def test_queue_keeps_original_and_previous_preview(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
            app = main.App.__new__(main.App)
            app.settings = {**self.cfg, "nai_mode": "auto"}
            app.store = Store(":memory:")
            self.addCleanup(app.store.db.close)
            app.nai = nai.NovelAI(app.settings, tmp)
            app.nai.preflight = Mock(return_value={})
            app.ai = Mock()
            app.ai.edit_prompt.side_effect = lambda plan: edit.apply(plan, answer())
            text = "1girl, blue eyes, smile, street"
            rid = app.store.insert_message(dict(chat="测试", kind="text", msg_id="1", text=text, title="原标题",
                                                is_prompt=1, category=main.CAT, ai_state="pending", judged_by="rule"))
            app._auto_times = []
            self.assertIsNone(app._auto_pick())
            app.store.update(rid, ai_state="done")
            app.ai.available.return_value = False
            app.settings["nai_edit_mode"] = "style"
            self.assertEqual(app._auto_pick(), rid)
            app.settings["nai_edit_mode"] = "character"
            self.assertIsNone(app._auto_pick())
            app.ai.available.return_value = True
            self.assertEqual(app._auto_pick(), rid)
            data = io.BytesIO()
            Image.new("RGB", (36, 36), "white").save(data, "PNG")
            with patch.object(main.time, "sleep", side_effect=lambda n: setattr(app, "stop_flag", True)), \
                    patch.object(nai, "_request", return_value=(data.getvalue(), {})) as draw:
                app.stop_flag = False
                app.preview_loop()
                before = app.store.get(rid)
                self.assertEqual(before["nai_state"], "done")
                self.assertNotIn("gold eyes", before["nai_preview"])
                self.assertNotIn("blue eyes", draw.call_args.args[2]["input"])
                app.queue_preview(rid)
                app.ai.edit_prompt.side_effect = edit.EditError("拒答")
                app.stop_flag = False
                app.preview_loop()
                after = app.store.get(rid)
                self.assertEqual(after["nai_state"], "error")
                self.assertEqual(nai.preview_items(json.loads(before["nai_preview"])), nai.preview_items(json.loads(after["nai_preview"])))
                self.assertEqual((after["text"], after["title"], after["is_prompt"]), (text, "原标题", 1))
                draw.assert_called_once()

    def test_json_and_v5_character_limit(self):
        chars = [{"char_caption": f"girl, character {i}, red eyes"} for i in range(13)]
        text = json.dumps({"v4_prompt": {"caption": {"base_caption": "group", "char_captions": chars}},
                           "v4_negative_prompt": {"caption": {"base_caption": "avoid noise"}}})
        out = self.change(text, answer(12, (12, "identity", "character 11")))
        body = nai.build_payload(self.cfg, text, edited=out)
        sent = body["parameters"]["v4_prompt"]["caption"]["char_captions"]
        self.assertEqual(len(sent), 13)
        self.assertIn("my hero", sent[11]["char_caption"])
        self.assertEqual(sent[12]["char_caption"], chars[12]["char_caption"])

    def test_fail_closed(self):
        for bad in ({"refusal": True}, {"ok": False}, answer(9), answer(1, (2, "eyes", "blue eyes")),
                    answer(1, (1, "identity", "missing")), answer(1, (1, "hair", "smile"))):
            with self.subTest(bad=bad), self.assertRaises(nai.NaiError) as fail:
                self.change("2girls | girl, blue eyes, smile | girl, blue eyes", bad)
            self.assertTrue(fail.exception.preflight)

    def test_overlapping_and_underscore_spans_and_dynamic_schema(self):
        # 1. 重叠/重复/包含片段（如长短语 + 子词、或同一词报两遍）应自动合并删除，不再误报回退
        out = self.change(
            "1girl, pale icy-blue hair, light blue hair, double-ring halo, smile, beneath her floating halo",
            answer(0,
                   (0, "hair", "pale icy-blue hair, light blue hair"),
                   (0, "hair", "light blue hair"),
                   (0, "accessory", "double-ring halo"),
                   (0, "accessory", "halo")),
        )
        self.assertNotIn("light blue hair", out["positive"])
        self.assertNotIn("halo", out["positive"])
        self.assertIn("smile", out["positive"])

        # 2. 模型把下划线改写成空格时仍能准确匹配并删除原文
        out2 = self.change("1girl, long_hair, blue_eyes, smile", answer(0, (0, "hair", "long hair"), (0, "eyes", "blue eyes")))
        self.assertNotIn("long_hair", out2["positive"])
        self.assertNotIn("blue_eyes", out2["positive"])
        self.assertIn("smile", out2["positive"])

        # 3. 动态 Schema 只暴露已勾选分类
        sch = edit.schema_for(["hair", "eyes"])
        self.assertEqual(sch["properties"]["cuts"]["items"]["properties"]["kind"]["enum"], ["hair", "eyes"])

    def test_no_generation_on_refusal_or_missing_role(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            gen = nai.NovelAI(self.cfg, tmp)
            with patch.object(nai, "_request") as send:
                for role in ("", "new"):
                    self.cfg["nai_edit_character"] = role
                    with self.assertRaises(nai.NaiError):
                        gen.generate("1girl, blue eyes", "a"*32, rewrite=lambda p: edit.apply(p, {"refusal": True}))
                send.assert_not_called()

    def test_real_request_assembly_and_metadata(self):
        raw = io.BytesIO()
        Image.new("RGB", (48, 48), "white").save(raw, "PNG")
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            router = ai.AIRouter(self.cfg, tmp)
            router.recorder = Mock()
            gen = nai.NovelAI(self.cfg, tmp)
            gen.preflight = Mock(return_value={})
            original = "1girl, blue eyes, old hero, holding umbrella, street"
            self.cfg["nai_edit_character"] += ", 星形发饰"
            response = {"choices": [{"message": {"content": json.dumps(answer(0, (0, "identity", "old hero")))}}]}
            with patch.object(ai, "http_json", return_value=response) as llm, \
                    patch.object(nai, "_request", return_value=(raw.getvalue(), {})) as draw:
                for auto in (False, True):
                    info = gen.generate(original, "a"*32, free_only=auto, rewrite=router.edit_prompt)
                    self.assertNotIn("my hero", str(info))
                    self.assertNotIn("my hero", str(llm.call_args))
                    self.assertEqual(router.recorder.call_args.args[0]["kind"], "edit")
                    body = draw.call_args.args[2]
                    self.assertFalse(nai.paid_features(body))
                    self.assertEqual(body["input"], "1girl, holding umbrella, street")
                    image = Path(tmp, "生成图", info["file"]).read_bytes()
                    self.assertNotIn(b"mock-key", image)
                    self.assertEqual(imgmeta.read_meta(image)["characters"][0]["prompt"], self.cfg["nai_edit_character"])
                    self.assertEqual(nai._with_prompt(image, body), image)
                self.cfg["nai_edit_mode"] = "off"
                gen.generate(original, "a"*32, rewrite=router.edit_prompt)
                self.assertEqual(llm.call_count, 2)
                self.assertEqual(draw.call_args.args[2]["input"], original)
                self.assertEqual(gen.preflight.call_count, 3)

    def test_fallback_keep_style_and_raw_for_auto_and_manual(self):
        raw_png = io.BytesIO()
        Image.new("RGB", (48, 48), "white").save(raw_png, "PNG")
        text = "1girl, old hero, blue eyes, sunset\n[角色1] girl, old hero, red eyes\n[UC] avoid noise"
        failures = [
            ("refusal", lambda p: edit.apply(p, {"refusal": True})),
            ("no_main", lambda p: edit.apply(p, {"ok": False, "main": 0, "cuts": []})),
            ("bad_cut", lambda p: edit.apply(p, answer(1, (1, "identity", "not-in-text")))),
            ("runtime", Mock(side_effect=RuntimeError("连接超时"))),
        ]
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, \
                patch.object(nai, "_request", return_value=(raw_png.getvalue(), {})) as draw:
            for fb, expect_style in (("keep_style", True), ("raw", False)):
                cfg = {**self.cfg, "nai_edit_mode": "both", "nai_edit_fallback": fb,
                       "nai_prefix": "fixed", "nai_suffix": "tail"}
                gen = nai.NovelAI(cfg, tmp)
                gen.preflight = Mock(return_value={})
                for name, fn in failures:
                    for auto in (True, False):
                        with self.subTest(fallback=fb, failure=name, auto=auto):
                            info = gen.generate(text, "b"*32, free_only=auto, rewrite=fn)
                            body = draw.call_args.args[2]
                            expected = ("1.3::my watercolor::, " if expect_style else "") + "fixed, 1girl, old hero, blue eyes, sunset, tail"
                            self.assertEqual(body["input"], expected)
                            self.assertEqual(body["parameters"]["characterPrompts"][0]["prompt"], "girl, old hero, red eyes")
                            self.assertEqual(body["parameters"]["negative_prompt"], "avoid noise")
                            self.assertFalse(nai.paid_features(body))
                            self.assertTrue(info.get("edit_fallback"))
                            self.assertIs(info.get("edit_fallback_style"), expect_style)
                            self.assertNotIn("my hero", str(info))
                            img = Path(tmp, "生成图", info["file"]).read_bytes()
                            self.assertEqual(imgmeta.read_meta(img)["positive"], expected)
            # 配置不完整时即使开启回退也不应绕过校验直接生图
            bad_cfg = {**self.cfg, "nai_edit_mode": "both", "nai_edit_fallback": "keep_style", "nai_edit_character": ""}
            gen = nai.NovelAI(bad_cfg, tmp)
            gen.preflight = Mock(return_value={})
            calls_before = draw.call_count
            with self.assertRaises(nai.NaiError):
                gen.generate(text, "b"*32, rewrite=lambda p: edit.apply(p, {"refusal": True}))
            self.assertEqual(draw.call_count, calls_before)

    def test_fallback_auto_preview_loop_after_classify_refusal(self):
        raw_png = io.BytesIO()
        Image.new("RGB", (36, 36), "white").save(raw_png, "PNG")
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
            app = main.App.__new__(main.App)
            app.settings = {**self.cfg, "nai_mode": "auto", "nai_edit_mode": "both", "nai_edit_fallback": "keep_style"}
            app.store = Store(":memory:")
            self.addCleanup(app.store.db.close)
            app.nai = nai.NovelAI(app.settings, tmp)
            app.nai.preflight = Mock(return_value={})
            app.ai = Mock()
            app.ai.available.return_value = True
            app.ai.edit_prompt.side_effect = edit.EditError("AI 拒答或未按要求返回替换结果")
            text = "1girl, old hero, blue eyes, night street"
            # 模拟文字阶段也被 AI 拒答（无标题概括，已收录，ai_state='done'）
            rid = app.store.insert_message(dict(chat="测试", kind="text", msg_id="1", text=text,
                                                is_prompt=1, category=main.CAT, ai_state="done", judged_by="ai"))
            app._auto_times = []
            with patch.object(main.time, "sleep", side_effect=lambda n: setattr(app, "stop_flag", True)), \
                    patch.object(nai, "_request", return_value=(raw_png.getvalue(), {})) as draw:
                app.stop_flag = False
                app.preview_loop()
            row = app.store.get(rid)
            self.assertEqual(row["nai_state"], "done")
            self.assertEqual(draw.call_count, 1)
            self.assertEqual(draw.call_args.args[2]["input"], "1.3::my watercolor::, " + text)
            pv = json.loads(row["nai_preview"])
            self.assertEqual(pv["edit_fallback"], "AI 拒答或未按要求返回替换结果")
            self.assertTrue(pv["edit_fallback_style"])

    def test_loose_devtools_char_captions_split_and_edit(self):
        # 1. 半截控制台格式：base 末尾带半边引号 + 0:{ char_caption:"..." centers:[] } + 1:{ 未闭合引号 + 末尾 nai5
        raw1 = (
            'scenery, christmas, winter, snow, masterpiece"\n'
            'char_captions:[\n0:{\n'
            'char_caption:"girl, blonde_hair, blue_eyes, hero_a, winter_clothes,"\n'
            'centers:[]\n}\n1:{\n'
            'char_caption:"2::partner::, santa_costume, smiling,\n\nnai5'
        )
        p1 = nai._edit_columns(raw1, self.cfg)
        self.assertEqual(p1["positive"], "scenery, christmas, winter, snow, masterpiece")
        self.assertEqual(len(p1["chars"]), 2)
        self.assertEqual(p1["chars"][0], "girl, blonde_hair, blue_eyes, hero_a, winter_clothes")
        self.assertEqual(p1["chars"][1], "2::partner::, santa_costume, smiling")

        # 确认换角色可定位到角色1并保留角色2
        plan = edit.request(p1, self.cfg)
        self.assertEqual([s["id"] for s in plan["sections"]], [0, 1, 2])
        out = edit.finish(p1, edit.apply(plan, {
            "ok": True, "main": 1,
            "cuts": [
                {"section": 1, "kind": "hair", "text": "blonde_hair"},
                {"section": 1, "kind": "eyes", "text": "blue_eyes"},
                {"section": 1, "kind": "identity", "text": "hero_a"},
                {"section": 1, "kind": "outfit", "text": "winter_clothes"},
            ],
        }), self.cfg)
        self.assertIn("my hero", out["chars"][0])
        self.assertNotIn("hero_a", out["chars"][0])
        self.assertEqual(out["chars"][1], "2::partner::, santa_costume, smiling")

        # 2. 无主提示词 + 无闭合引号 + 无 centers
        raw2 = 'char_captions:[\n0:{\nchar_caption:"girl, red_hair, knight,\nchar_caption:"companion, cape,'
        p2 = nai._edit_columns(raw2, self.cfg)
        self.assertEqual(p2["positive"], "")
        self.assertEqual(p2["chars"], ["girl, red_hair, knight", "companion, cape"])

        # 3. 带 v4_negative_prompt 时不把负向角色混入正向角色栏
        raw3 = (
            'base_caption:"sunset beach"\nchar_captions:[\n0:{\nchar_caption:"1girl, smile"\n}\n]\n'
            'v4_negative_prompt:{\ncaption:{\nbase_caption:"lowres"\nchar_captions:[\n0:{\nchar_caption:"bad hands"\n}\n]\n}\n}'
        )
        p3 = nai._edit_columns(raw3, self.cfg)
        self.assertEqual(p3["positive"], "sunset beach")
        self.assertEqual(p3["chars"], ["1girl, smile"])
        self.assertEqual(p3["negative"], "lowres")
        self.assertEqual(p3["char_neg"], {0: "bad hands"})


if __name__ == "__main__":
    unittest.main()
