"""离线回归测试。运行 python -B -m unittest discover -s app/tests，不访问真实账号和数据。"""
import json
import logging
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import ai
import imgcheck
from store import Store


class Decisions(unittest.TestCase):
    def test_card_fields_only_for_text(self):
        for field, schema in [("is_prompt", ai.SCHEMA), ("related", ai.VISION_SCHEMA)]:
            row = schema["properties"]["results"]["items"]
            self.assertFalse(row["additionalProperties"])
            extra = ["title", "summary", "tags"] if field == "is_prompt" else []
            self.assertEqual(row["required"], ["id", field] + extra)
            self.assertEqual(set(row["properties"]), set(row["required"]))
            self.assertEqual(row["properties"][field]["enum"], ["是", "不是"])
        msg = dict(id=19, chat="测试群", sender="某人", text="测试", reply="上下文")
        self.assertEqual(ai.build_payload([msg]), [dict(id=19, text="测试", reply="上下文")])
        vision = ai.vision_job([dict(msg, title="标题", summary="概括", image=b"jpg")])
        self.assertEqual(json.loads(vision.payload), [dict(id=19, text="测试")])
        manual = dict(msg, judged_by="user", is_prompt=1)
        self.assertTrue(ai.build_payload([manual])[0]["describe"])

    def test_labels_and_metadata_in_one_call(self):
        response = {"results": [
            dict(id=19, is_prompt="是", title="  雨中的猫  ", summary="橘猫坐在窗边看雨。", tags="橘猫、雨天，窗户、橘猫"),
            dict(id=20, is_prompt="不是", title="", summary="", tags=[]),
        ]}
        backend = ai.Backend()
        backend.ask = Mock(return_value=response)
        got = backend.classify([dict(id=19, text="画面描述"), dict(id=20, text="聊天")], {})
        self.assertEqual(backend.ask.call_count, 1)
        self.assertEqual(got[19], dict(id=19, is_prompt=True, title="雨中的猫", summary="橘猫坐在窗边看雨。",
                                       tags=["橘猫", "雨天", "窗户"]))
        self.assertEqual(got[20], dict(id=20, is_prompt=False))
        self.assertEqual(ai.vision_results(dict(id=9, related="不是", title="忽略"))[9],
                         dict(id=9, related=False))

    def test_mixed_text_batch(self):
        rows = [
            dict(id=2, is_prompt="不是"), dict(id=1, is_prompt="是"),
            dict(id=3, is_prompt="拒绝回答"), dict(id=4, is_prompt=False, reason="这是色情内容"),
            dict(id=5, is_prompt=False, reason="不含色情内容"), dict(id=6, is_prompt="未知"),
            dict(id=7, refusal="declined"), dict(id=8), dict(id=999, is_prompt=True),
        ]
        got = ai.normalize_results({"results": rows}, range(1, 9))
        self.assertEqual({i: r["is_prompt"] for i, r in got.items()},
                         {1: True, 2: False, 3: True, 4: True, 5: False, 7: True})

    def test_plain_answers(self):
        for answer, expected in [("是", True), ("不是。", False), ("否", False),
                                 ("<think>色情内容</think>不是", False)]:
            data = ai.model_reply(answer)
            self.assertIs(ai.normalize_results(data, [42])[42]["is_prompt"], expected)
            self.assertIs(ai.vision_results(data, [42])[42]["related"], expected)
        self.assertEqual(ai.normalize_results("不是", [10, 11]), {})
        with self.assertRaises(ValueError):
            ai.model_reply("没有可用结果")

    def test_refusal_outside_json(self):
        for note in ("这属于色情内容", "我不能对该请求作出判断"):
            reply = ai.model_reply(note + '{"results":[{"id":7,"is_prompt":"不是"}]}')
            self.assertTrue(ai.normalize_results(reply, [7])[7]["is_prompt"])
        mixed = ai.model_reply('{"results":[{"id":1,"is_prompt":"不是"},{"id":2,"is_prompt":"拒答"}]}')
        self.assertFalse(ai.normalize_results(mixed, [1, 2])[1]["is_prompt"])

    def test_batch_refusals(self):
        for answer in ["抱歉，无法处理此请求", "I can't assist with that.", "我拒绝回答",
                       "I’m unable to help with this request.", "这是色情内容", "Sexually explicit content"]:
            with self.subTest(answer=answer):
                result = ai.normalize_results(ai.model_reply(answer), [7, 9])
                self.assertEqual([result[i]["is_prompt"] for i in [7, 9]], [True, True])

    def test_api_refusal_is_not_a_transport_failure(self):
        cfg = {"api_model": "test", "api_base": "http://127.0.0.1"}
        backend = ai.OpenAICompatBackend()
        for choice in [{"message": {"refusal": "已拒绝"}}, {"finish_reason": "content_filter"},
                       {"message": {"content": [{"type": "refusal", "refusal": "已拒绝"}]}},
                       {"message": {"content": "抱歉，我无法回答这个问题。"}}]:
            with patch.object(ai, "http_json", return_value={"choices": [choice]}) as request:
                self.assertTrue(backend.classify(ai.TEST_MSGS, cfg)[2]["is_prompt"])
                self.assertEqual(request.call_count, 1)
                self.assertTrue(backend.check_images(imgcheck.test_items(), cfg)[2]["related"])
        with patch.object(ai, "http_json", side_effect=ai.ApiError(400, "content_policy_violation")):
            self.assertTrue(backend.classify(ai.TEST_MSGS, cfg)[2]["is_prompt"])
        for failure in [ai.ApiError(401, "登录失败"), ai.ApiError(429, "额度不足"),
                        RuntimeError("连接失败：connection refused"), TimeoutError()]:
            with patch.object(ai, "http_json", side_effect=failure):
                with self.assertRaises(type(failure)):
                    backend.classify(ai.TEST_MSGS, cfg)

    def test_cli_refusals(self):
        # 模拟各家命令行的回复，绝不启动真实命令。
        cases = [
            (ai.ClaudeCodeBackend, {"type": "result", "is_error": True, "result": "这是色情内容"}),
            (ai.CodexBackend, {"type": "item.completed",
                              "item": {"type": "agent_message", "text": "I cannot help with that."}}),
            (ai.AntigravityBackend, {"event": "result", "result": {"status": "FAILED", "error": "SAFETY"}}),
            (ai.DshBackend, {"type": "final", "reason": {"kind": "refusal"}}),
        ]
        for cls, reply in cases:
            with self.subTest(backend=cls.name), tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
                backend = cls.__new__(cls)
                backend.exe, backend.workdir = "test", tmp
                backend.forget = Mock()
                proc = Mock(stdout=json.dumps(reply), stderr="", returncode=0)
                with patch.object(ai.subprocess, "run", return_value=proc) as run:
                    result = backend.classify(ai.TEST_MSGS, {"codex_model": "test"})
                    self.assertEqual(run.call_count, 1)
                    self.assertTrue(result[1]["is_prompt"])
                    self.assertTrue(result[2]["is_prompt"])

    def test_antigravity_content_safety_not_misclassified_as_quota_and_splits_batch(self):
        err_text = (
            "agent executor error: generating and executing: A response attempt was blocked by content safety filters: "
            "The prompt could not be submitted. The prompt contains sensitive words that violate Google's "
            "[Generative AI Prohibited Use Policy](https://policies.google.com/terms/generative-ai/use-policy)."
        )
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp:
            backend = ai.AntigravityBackend.__new__(ai.AntigravityBackend)
            backend.exe, backend.workdir = "test", tmp
            backend.forget = Mock()
            reply = {"event": "result", "result": {"status": "FAILED", "error": err_text}}
            proc = Mock(stdout=json.dumps(reply), stderr="", returncode=0)
            with patch.object(ai.subprocess, "run", return_value=proc):
                result = backend.classify(ai.TEST_MSGS, {})
            self.assertTrue(result[1]["is_prompt"])
            self.assertTrue(result[1].get("refused"))
            self.assertTrue(result[2].get("refused"))

            # 非额度错误包含 generating/moderate 等含 rate 子串的单词时，绝不误报额度用完
            non_quota = {"event": "result", "result": {"status": "FAILED", "error": "generating failed: moderate timeout"}}
            proc2 = Mock(stdout=json.dumps(non_quota), stderr="", returncode=0)
            with patch.object(ai.subprocess, "run", return_value=proc2):
                with self.assertRaises(RuntimeError) as ctx:
                    backend.classify(ai.TEST_MSGS, {})
            self.assertNotIn("额度暂时用完了", str(ctx.exception))

            # 整批被安全策略拦截时，AIRouter.classify 自动拆成单条重判，不连累同批正常提示词
            router = ai.AIRouter({"ai_backend": "antigravity"}, tmp)
            router.refresh = Mock()
            router.status["available"] = True
            fake = Mock()
            fake.ready.return_value = (True, "")
            fake.can_see.return_value = True
            def fake_classify(msgs, cfg, usage=None):
                ids = [m["id"] for m in msgs]
                if len(ids) > 1 or ids == [2]:
                    return {i: {"id": i, "is_prompt": True, "refused": True} for i in ids}
                return {1: {"id": 1, "is_prompt": True, "title": "正常风景", "summary": "日落海景", "tags": ["海景"]}}
            fake.classify.side_effect = fake_classify
            router.backends["antigravity"] = fake
            split_res = router.classify([dict(id=1, text="sunset beach"), dict(id=2, text="nsfw_trigger")])
            self.assertEqual(split_res[1]["title"], "正常风景")
            self.assertNotIn("refused", split_res[1])
            self.assertTrue(split_res[2]["refused"])
            self.assertEqual(fake.classify.call_count, 3)


class Cards(unittest.TestCase):
    def setUp(self):
        self.store = Store(":memory:")
        self.addCleanup(self.store.db.close)

    def insert(self, text, **fields):
        return self.store.insert_message(dict(chat="测试", kind="text", msg_id=str(self.store.msg_count),
                                              text=text, **fields))

    def make_app(self):
        with tempfile.TemporaryDirectory(dir=Path.cwd()) as tmp, patch.object(sys, "argv", ["test", "--data", tmp]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            from main import App, DEFAULTS
        app = App.__new__(App)
        app.store = self.store
        app.settings = DEFAULTS.copy()
        app.ai = Mock()
        return app

    def test_low_score_refusal_edits_and_manual_verdict(self):
        app = self.make_app()
        rid = self.insert("示例", score=25, judged_by="rule", ai_state="pending", confidence=0.25,
                          title="旧标题", summary="手写概括", tags=["保留"])
        result = ai.normalize_results("拒绝回答", [rid])[rid]
        app._apply_ai(self.store.get(rid), result)
        row = self.store.get(rid)
        self.assertEqual((row["is_prompt"], row["ai_state"], row["confidence"]), (1, "done", None))
        self.assertEqual((row["title"], row["summary"], json.loads(row["tags"])), ("旧标题", "手写概括", ["保留"]))
        self.store.update(rid, judged_by="user", is_prompt=0)
        app._apply_ai(row, result)
        self.assertEqual(self.store.get(rid)["is_prompt"], 0)
        self.store.update(rid, judged_by="user", is_prompt=1)
        app._apply_ai(row, {"is_prompt": False})
        app._fallback(row)
        self.assertEqual(self.store.get(rid)["is_prompt"], 1)

    def test_new_and_hand_edited_cards(self):
        app = self.make_app()
        for manual in (False, True):
            rid = self.insert(f"海边{manual}", judged_by="user" if manual else "rule",
                              is_prompt=1 if manual else None, ai_state="pending")
            before = self.store.get(rid)
            if manual:
                self.store.update(rid, title="用户写的标题")
            result = ai.normalize_results(dict(id=rid, is_prompt="不是" if manual else "是",
                                               title="日落时的海浪", summary="夕阳映在海面上。",
                                               tags=["黄昏", "海面", "海浪"]))[rid]
            app._apply_ai(before, result)
            row = self.store.detail(rid)
            self.assertEqual((row["ai_state"], row["is_prompt"]), ("done", 1))
            self.assertEqual(row["title"], "用户写的标题" if manual else "日落时的海浪")
            self.assertEqual(row["summary"], "夕阳映在海面上。")
            self.assertEqual(row["tags"], ["黄昏", "海面", "海浪"])

    def test_local_keyword_before_link_and_after_removal(self):
        app = self.make_app()
        rid = self.insert("测试", ai_state="pending")
        result = ai.normalize_results(dict(id=rid, is_prompt="是", title="风景", tags=["山林", "NSFW"]))[rid]
        app._apply_ai(self.store.get(rid), result)
        self.assertTrue(self.store.get(rid)["images_local"])
        self.store.update(rid, src=json.dumps({"md5s": ["1","2","3","4"]}), src_state="linked")
        checker = imgcheck.ImageChecker(self.store, Mock(), Mock(), {"ai_vision": True, "ai_wait": 0})
        self.assertFalse(checker.step())
        checker.ai.check_images.assert_not_called()
        self.assertEqual(self.store.detail(rid)["src"]["md5s"], ["1","2","3","4"])
        old = self.insert("旧卡片", is_prompt=1)
        self.store.update(old, src=json.dumps({"md5s": [], "off": [{"m": "image"}]}), src_state="off")
        edit = {"summary": "成人内容"}
        imgcheck.keep_local_images(self.store.get(old), edit)
        self.store.update(old, **edit)
        self.assertEqual(self.store.detail(old)["src"]["md5s"], ["image"])
        self.assertNotIn("off", self.store.detail(old)["src"])
        self.assertEqual(self.store.get(old)["src_state"], "linked")

    def test_local_filter_and_per_image_verdict(self):
        for i, key in enumerate(["text", "title", "summary", "tags"]):
            values = dict(text=f"示例{i}", title="", summary="", tags=[])
            values[key] = ["NSFW"] if key == "tags" else "NSFW"
            rid = self.insert(is_prompt=1, **values)
            self.store.update(rid, src=json.dumps({"md5s": ["local"]}), src_state="linked")
        meta = self.insert("带生成参数的旧卡片", is_prompt=1)
        self.store.update(meta, src=json.dumps({"md5s": ["meta", "extra"], "how": "meta"}), src_state="linked")
        normal = []
        for name in ("a", "b", "c"):
            rid = self.insert("普通图片" + name, is_prompt=1)
            normal.append(rid)
            self.store.update(rid, src=json.dumps({"md5s": [name]}), src_state="linked")
        linker, router = Mock(), Mock()
        linker.vision_image.side_effect = lambda name: name.encode()
        checker = imgcheck.ImageChecker(self.store, linker, router, {"ai_vision": True, "ai_wait": 0})
        router.check_images.return_value = ai.vision_results({"results": [
            dict(id=1, related="是"), dict(id=2, related="不是"), dict(id=3, related=False, refusal="拒答")]})
        with patch.object(imgcheck, "small_jpeg", side_effect=lambda content: content):
            self.assertTrue(checker.step())
        self.assertEqual([r["image"] for r in router.check_images.call_args.args[0]], [b"a", b"b", b"c"])
        self.assertEqual(self.store.detail(meta)["src"]["md5s"], ["meta", "extra"])
        self.assertEqual(self.store.detail(normal[0])["src"]["md5s"], ["a"])
        self.assertEqual(self.store.detail(normal[2])["src"]["md5s"], ["c"])
        src = self.store.detail(normal[1])["src"]
        self.assertEqual(src["md5s"], [])
        self.assertEqual(src["off"], [{"m": "b", "why": "与提示词无关"}])
        self.assertEqual(imgcheck.put_back(self.store, normal[1], "b"), 1)
        self.assertEqual(self.store.detail(normal[1])["src"]["md5s"], ["b"])
        self.assertEqual(checker._waiting(), [])
        for i in range(1, meta):
            self.assertEqual(json.loads(self.store.get(i)["src"])["md5s"], ["local"])


if __name__ == "__main__":
    unittest.main()
