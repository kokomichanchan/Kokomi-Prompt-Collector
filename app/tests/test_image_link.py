"""单张配图测试。只使用内存数据库和临时文件夹。"""
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

import numpy as np
from PIL import Image, PngImagePlugin

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import imagelink
import imgcheck
import untangle
from store import Store


class SingleImage(unittest.TestCase):
    def setUp(self):
        self.store = Store(":memory:")
        self.addCleanup(self.store.db.close)
        tmp = tempfile.TemporaryDirectory(dir=Path.cwd())
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.cache = Mock(files={})
        self.cache.candidates.return_value = []
        self.cache.best_path.side_effect = lambda name: self.cache.files.get(name, {}).get("ori")
        self.linker = imagelink.ImageLinker(self.store, self.cache, tmp.name)

    def message(self, text, **fields):
        n = self.store.msg_count
        return self.store.insert_message({**dict(chat="测试群", sender="群友", kind="text",
                                                 msg_id=str(n), ts=1000+n, text=text), **fields})

    def images(self, *names):
        rid = self.message("[图片]" * len(names), imgs=[[100*(i+1), 100] for i in range(len(names))])
        self.store.update(rid, img_md5=json.dumps(names))
        for name in names:
            path = self.root / (name + ".jpg")
            Image.new("RGB", (32, 32), "white").save(path)
            self.cache.files[name] = {"ori": str(path)}
        return rid

    def link(self, expected, **fields):
        rid = self.message("a lighthouse by the ocean", is_prompt=1, **fields)
        self.linker.link()
        src = self.store.detail(rid)["src"]
        self.assertEqual(src["md5s"], [expected])
        self.assertEqual([p.stem for p in (self.root / "群友原图").iterdir()], [expected])
        return src

    def test_latest_image_message(self):
        self.images("old")
        latest = self.images("new", "extra")
        src = self.link("new")
        self.assertEqual(src["from"], latest)
        self.assertEqual(src["via"], "sender")

    def test_quoted_image_inside_message(self):
        quoted = self.images("square", "wide")
        self.images("new")
        src = self.link("wide", reply_sender="群友", reply_imgs=[[200, 100]])
        self.assertEqual(src["from"], quoted)
        self.assertEqual(src["via"], "quote")

    def test_metadata_preferred(self):
        self.images("first", "best")
        path = self.root / "best.png"
        Image.new("RGB", (32, 32), "white").save(path)
        self.cache.files["best"]["ori"] = str(path)
        with patch.object(imagelink, "png_text_prompt", return_value="a lighthouse by the ocean"):
            self.assertEqual(self.link("best")["how"], "meta")

    def test_unavailable_first_candidate(self):
        self.images("missing", "backup", "extra")
        self.cache.files.pop("missing")
        self.link("backup")

    def test_no_source_does_not_change_preview(self):
        rid = self.message("没有群友图", is_prompt=1)
        self.store.update(rid, nai_preview=json.dumps({"file":"latest.png"}))
        self.linker.link()
        row = self.store.detail(rid)
        self.assertEqual(row["src_state"], "none")
        self.assertEqual(row["nai_preview"]["file"], "latest.png")

    def animation(self, name, fmt, meta=False):
        # 故意保留 .jpg 后缀，模拟 QQ 缓存里文件名与实际格式不一致。
        path = self.root / (name + ".jpg")
        opts = {}
        if meta:
            path = path.with_suffix(".png")
            opts["pnginfo"] = PngImagePlugin.PngInfo()
            opts["pnginfo"].add_text("parameters", "a lighthouse by the ocean")
        frames = [Image.new("RGB", (32, 32), c) for c in ("red", "blue")]
        frames[0].save(path, fmt, save_all=True, append_images=frames[1:], duration=120, loop=0, **opts)
        self.cache.files[name] = {"ori": str(path)}
        return path

    def check(self, called):
        router = Mock()
        router.check_images.return_value = {1: {"related": True}}
        checker = imgcheck.ImageChecker(self.store, self.linker, router, {"ai_vision": True, "ai_wait": 0})
        self.assertEqual(checker.step(), called)
        if not called:
            router.check_images.assert_not_called()
            return
        router.check_images.assert_called_once()
        items = router.check_images.call_args.args[0]
        self.assertEqual(len(items), 1)
        return items[0]["image"]

    def test_skip_animations_and_keep_one_static(self):
        self.images("gif", "webp", "apng", "static", "extra")
        for name, fmt in (("gif", "GIF"), ("webp", "WEBP"), ("apng", "PNG")):
            with self.subTest(fmt=fmt):
                path = self.animation(name, fmt, meta=name == "apng")
                self.assertIsNone(imgcheck.small_jpeg(path))
                self.assertFalse(self.linker.save(name))
        self.link("static")
        self.assertEqual(self.check(True), imgcheck.small_jpeg(self.root / "static.jpg"))

    def test_only_animation_leaves_text_and_preview(self):
        self.images("gif")
        self.animation("gif", "GIF")
        rid = self.message("a lighthouse", is_prompt=1)
        self.store.update(rid, images_local=1, nai_preview=json.dumps({"file": "latest.png"}))
        self.linker.link()
        row = self.store.detail(rid)
        self.assertEqual((row["is_prompt"], row["src_state"], row["src"]), (1, "none", None))
        self.assertEqual(row["nai_preview"]["file"], "latest.png")
        self.assertFalse(list((self.root / "群友原图").iterdir()))
        self.check(False)

    def test_old_animation_is_not_sent(self):
        rid = self.message("a lighthouse", is_prompt=1)
        self.animation("old", "WEBP")
        self.store.update(rid, src=json.dumps({"md5s":["old"]}), src_state="linked")
        self.check(False)

    def test_late_animated_original_does_not_replace_thumbnail(self):
        self.images("thumb", "still")
        thumb = self.cache.files["thumb"].pop("ori")
        self.cache.files["thumb"]["thumbs"] = [thumb]
        self.cache.best_path.side_effect = lambda name: thumb if name == "thumb" else self.cache.files[name]["ori"]
        self.link("thumb")
        self.cache.files["thumb"]["ori"] = str(self.animation("late", "GIF"))
        self.check(False)
        self.linker.upgrade()
        self.linker.link()
        self.assertEqual(self.store.detail(self.store.msg_count)["src"]["md5s"], ["still"])
        self.assertEqual(Path(self.linker.saved_path("thumb")).read_bytes(), Path(thumb).read_bytes())

    def scrambled(self, w=640, h=480):
        self.images("mixed")
        y, x = np.indices((h, w))
        pixels = np.stack(((x*4) % 256, (y*3) % 256, ((x+y)*2) % 256), axis=-1).astype("uint8")
        mixed = untangle._permute(pixels.reshape(-1, 3), untangle._curve(w, h), False)
        path = self.root / "mixed.png"
        Image.fromarray(mixed.reshape(h, w, 3)).save(path)
        self.cache.files["mixed"]["ori"] = str(path)
        self.link("mixed")
        original = io.BytesIO()
        Image.fromarray(pixels).save(original, "PNG")
        return imgcheck.small_jpeg(original.getvalue())

    def test_restore_before_resize_without_background_scan(self):
        expected = self.scrambled()
        self.assertNotIn("mixed", self.store.img_meta)
        self.assertNotEqual(imgcheck.small_jpeg(self.linker.saved_path("mixed")), expected)
        self.assertEqual(self.check(True), expected)

    def test_small_scrambled_image(self):
        expected = self.scrambled(160, 128)
        self.linker.scan_meta()
        self.assertEqual(self.store.img_meta["mixed"][2], 0)
        self.assertEqual(self.check(True), expected)

    def test_vision_uses_restored_even_if_display_is_original(self):
        expected = self.scrambled()
        self.linker.scan_meta()
        self.assertTrue(self.linker.set_plain("mixed", False))
        with patch.object(untangle, "restore", side_effect=AssertionError("不应重复还原")):
            self.assertEqual(self.check(True), expected)
        self.assertEqual(self.store.img_meta["mixed"][2], 2)

    def test_missing_restored_copy_never_sends_known_scrambled_pixels(self):
        self.images("known")
        self.link("known")
        self.store.set_img_meta("known", "old", "", 1)
        self.linker.scan_meta()
        self.check(False)

    def test_local_protection_precedes_vision(self):
        self.scrambled(160, 128)
        self.store.update(self.store.msg_count, tags=["NSFW"])
        with patch.object(self.linker, "vision_image") as prepare:
            self.check(False)
            prepare.assert_not_called()

    def test_vision_uses_checked_bytes_during_upgrade(self):
        self.images("still")
        self.link("still")
        saved = Path(self.linker.saved_path("still"))
        expected = imgcheck.small_jpeg(saved)
        def replace_file(content, **kwargs):
            Image.new("RGB", (64, 64), "red").save(saved)
        with patch.object(untangle, "restore", side_effect=replace_file):
            self.assertEqual(self.check(True), expected)

    def test_restoration_error_keeps_card_local(self):
        self.images("still")
        self.link("still")
        with patch.object(untangle, "_load", side_effect=OSError("读取失败")):
            self.check(False)
        self.assertEqual(self.store.detail(self.store.msg_count)["src"]["md5s"], ["still"])

    def test_metadata_check_uses_restored_pixels(self):
        expected = self.scrambled(160, 128)
        with patch.object(imagelink.imgmeta, "read_meta", return_value={"positive": "a lighthouse by the ocean"}) as read:
            self.check(False)
            self.assertEqual(imgcheck.small_jpeg(read.call_args.args[0]), expected)

    def _add_img(self, sender, md5, dims=(200, 300)):
        rid = self.message("[图片]", sender=sender, imgs=[list(dims)])
        self.store.update(rid, img_md5=json.dumps([md5]))
        path = self.root / (md5 + ".jpg")
        Image.new("RGB", (32, 48), "white").save(path)
        self.cache.files[md5] = {"ori": str(path)}
        return rid

    def test_disambiguates_multiple_kkt_by_at_target_and_sender(self):
        # 同一追问者先后向 画师甲 和 画师乙 分别发了 kkt；画师甲引用 '@画师甲 kkt' 回复提示词时，必须对上画师甲的图
        img_a = self._add_img("画师甲", "1" * 32)
        self._add_img("画师乙", "2" * 32)
        self.message("kkt", sender="追问者", reply_sender="画师甲", reply_text="[图片]",
                     reply_imgs=[[53, 80]], mentions=["画师甲"])
        self.message("kkt", sender="追问者", reply_sender="画师乙", reply_text="[图片]",
                     reply_imgs=[[53, 80]], mentions=["画师乙"])
        rid = self.message("1girl, blue sky, solo", sender="画师甲", is_prompt=1,
                           reply_sender="追问者", reply_text="@画师甲 kkt", mentions=["追问者"])
        self.linker.link()
        src = self.store.detail(rid)["src"]
        self.assertEqual(src["md5s"], ["1" * 32])
        self.assertEqual(src["from"], img_a)
        self.assertEqual(src["sender"], "画师甲")

    def test_rejects_conflicting_kkt_when_target_ask_missing(self):
        # 若追问者向画师甲发的 kkt 漏收，只收到向画师乙发的 kkt，画师甲引用 '@画师甲 kkt' 绝不能错配画师乙的图
        img_a = self._add_img("画师甲", "3" * 32)
        self._add_img("画师乙", "4" * 32)
        self.message("kkt", sender="追问者", reply_sender="画师乙", reply_text="[图片]",
                     reply_imgs=[[53, 80]], mentions=["画师乙"])
        rid = self.message("1girl, sunset, beach", sender="画师甲", is_prompt=1,
                           reply_sender="追问者", reply_text="@画师甲 kkt", mentions=["追问者"])
        self.linker.link()
        src = self.store.detail(rid)["src"]
        self.assertEqual(src["md5s"], ["3" * 32])
        self.assertEqual(src["from"], img_a)

    def test_at_only_reply_prefers_ask_targeting_prompt_sender(self):
        # 没有正式引用，只 @追问者 回复时，也优先顺着向自己求词的那条 kkt 找图
        img_a = self._add_img("画师甲", "5" * 32)
        self._add_img("画师乙", "6" * 32)
        self.message("kkt", sender="追问者", reply_sender="画师甲", reply_text="[图片]",
                     reply_imgs=[[53, 80]], mentions=["画师甲"])
        self.message("kkt", sender="追问者", reply_sender="画师乙", reply_text="[图片]",
                     reply_imgs=[[53, 80]], mentions=["画师乙"])
        rid = self.message("1girl, lantern, night", sender="画师甲", is_prompt=1, mentions=["追问者"])
        self.linker.link()
        src = self.store.detail(rid)["src"]
        self.assertEqual(src["md5s"], ["5" * 32])
        self.assertEqual(src["from"], img_a)


if __name__ == "__main__":
    unittest.main()
