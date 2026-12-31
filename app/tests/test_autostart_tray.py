"""离线测试开机启动注册表读写逻辑（全程模拟 winreg，不碰本机注册表）及托盘黄灯图标生成。"""
import os
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import autostart
import tray


class FakeWinreg:
    HKEY_CURRENT_USER = 1
    KEY_READ = 1
    REG_SZ = 1

    def __init__(self):
        self.values = {}

    class _Key:
        def __init__(self, store):
            self.store = store

        def __enter__(self):
            return self

        def __exit__(self, *a):
            return False

    def OpenKey(self, hive, path, reserved=0, access=0):
        return self._Key(self.values)

    def CreateKey(self, hive, path):
        return self._Key(self.values)

    def QueryValueEx(self, key, name):
        if name not in key.store:
            raise FileNotFoundError(name)
        return key.store[name], self.REG_SZ

    def SetValueEx(self, key, name, reserved, typ, val):
        key.store[name] = val

    def DeleteValue(self, key, name):
        if name not in key.store:
            raise FileNotFoundError(name)
        del key.store[name]


class AutoStartAndTray(unittest.TestCase):
    def test_autostart_toggle_and_fix_path(self):
        fake = FakeWinreg()
        with patch.dict(sys.modules, {"winreg": fake}):
            self.assertFalse(autostart.is_enabled())
            ok, err = autostart.set_enabled(True)
            self.assertTrue(ok)
            self.assertEqual(err, "")
            self.assertTrue(autostart.is_enabled())
            val = fake.values[autostart.VALUE_NAME]
            self.assertIn("--no-browser", val)
            self.assertIn("--autostart", val)
            self.assertIn("main.py", val)

            # 同目录旧参数应自动修正
            fake.values[autostart.VALUE_NAME] = f'"{sys.executable}" "{autostart.MAIN_PY}"'
            autostart.fix_path()
            self.assertEqual(fake.values[autostart.VALUE_NAME], autostart.command())

            # 关闭后删除键值
            ok, err = autostart.set_enabled(False)
            self.assertTrue(ok)
            self.assertFalse(autostart.is_enabled())
            self.assertNotIn(autostart.VALUE_NAME, fake.values)

    def test_tray_warn_icon_creation(self):
        ico = Path(__file__).resolve().parents[1] / "icon.ico"
        self.assertTrue(ico.exists())
        t = tray.Tray(str(ico), "tip", lambda: None, lambda: None, qq_state=lambda: "std")
        h = t._make_warn_icon(32, 32)
        self.assertTrue(h)
        tray.user32.DestroyIcon(h)

    def test_tray_warn_multi_qq_clears_when_any_keeps_drawing(self):
        import logging
        import tempfile
        from types import SimpleNamespace
        with tempfile.TemporaryDirectory() as tmp:
            with patch.object(sys, "argv", ["test", "--data", tmp]), \
                 patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
                import main
            app = main.App.__new__(main.App)
            app.collector = SimpleNamespace(status={"qq_running": False, "keeps_drawing": False, "qq_count": 0, "std_qq": 0, "qqs": []})
            self.assertFalse(app.tray_warn())
            # 单开标准 QQ：亮黄点
            app.collector.status = {"qq_running": True, "keeps_drawing": False, "qq_count": 1, "std_qq": 1,
                                    "qqs": [{"pid": 1, "acct": "111", "keeps": False}]}
            self.assertTrue(app.tray_warn())
            # 多开 QQ 且全是标准 QQ：亮黄点
            app.collector.status = {"qq_running": True, "keeps_drawing": False, "qq_count": 2, "std_qq": 2,
                                    "qqs": [{"pid": 1, "acct": "111", "keeps": False}, {"pid": 2, "acct": "222", "keeps": False}]}
            self.assertTrue(app.tray_warn())
            # 多开 QQ 只要有一个开了「挡住也刷新」：托盘不亮黄点（qq_state 仍为 std 供网页/菜单用）
            app.collector.status = {"qq_running": True, "keeps_drawing": False, "qq_count": 2, "std_qq": 1,
                                    "qqs": [{"pid": 1, "acct": "111", "keeps": True}, {"pid": 2, "acct": "222", "keeps": False}]}
            self.assertFalse(app.tray_warn())
            self.assertEqual(app.qq_state(), "std")
            t = tray.Tray("x.ico", "tip", lambda: None, lambda: None, qq_state=app.qq_state, tray_warn=app.tray_warn)
            self.assertFalse(t._want_warn())


if __name__ == "__main__":
    unittest.main()
