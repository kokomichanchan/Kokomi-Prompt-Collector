"""whois.py 资料卡关闭确认与延迟弹出兜底清理的单元测试。"""
import sys
import time
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import whois


class WhoisCloseTests(unittest.TestCase):
    def test_close_cards_retries_until_card_disappears_and_respects_keep(self):
        # 第一次 WM_CLOSE 被 QQ 忽略，第二次才真正关闭；原本就开着的 999 绝不碰
        open_cards = [999, 1001]
        closed_calls = []

        def fake_close(hwnd, try_uia=False):
            closed_calls.append((hwnd, try_uia))
            if len([c for c in closed_calls if c[0] == 1001]) >= 2 and 1001 in open_cards:
                open_cards.remove(1001)

        with patch.object(whois, "cards", side_effect=lambda: list(open_cards)), \
                patch.object(whois, "_close_one", side_effect=fake_close), \
                patch.object(whois.time, "sleep"):
            ok = whois.close_cards(keep={999}, retries=5, wait=0.01)

        self.assertTrue(ok)
        self.assertEqual(open_cards, [999])
        self.assertEqual([h for h, _ in closed_calls], [1001, 1001])

    def test_delayed_popup_is_read_and_closed_on_next_step(self):
        store = Mock()
        store.uin_todo.return_value = {}
        guard = Mock()
        guard.status = {}
        w = whois.Whois(store, {"find_uin": True}, guard)
        # 模拟上一次 press 超时时资料卡还没弹出来，已挂起延迟清理
        w._clean_until = time.time() + 10
        w._clean_keep = {888}
        w._clean_target = ("测试群", "群友A")
        w.next_at = time.time() + 30  # 即使在 30 秒冷却期内，也必须先清掉延迟弹出的卡片

        open_cards = [888, 2002]

        def fake_close(hwnd, try_uia=False):
            if hwnd in open_cards:
                open_cards.remove(hwnd)

        with patch.object(whois, "using_qq", return_value=False), \
                patch.object(whois, "cards", side_effect=lambda: list(open_cards)), \
                patch.object(whois, "read_card", side_effect=lambda h: "123456789" if h == 2002 else ""), \
                patch.object(whois, "_close_one", side_effect=fake_close), \
                patch.object(whois.time, "sleep"):
            w.step([])

        store.set_uin.assert_called_once_with("测试群", "群友A", "123456789")
        self.assertEqual(open_cards, [888])
        self.assertEqual(w._clean_until, 0)

    def test_delayed_sweep_backs_off_when_user_starts_using_qq(self):
        store = Mock()
        store.uin_todo.return_value = {}
        guard = Mock()
        guard.status = {}
        w = whois.Whois(store, {"find_uin": True}, guard)
        w._clean_until = time.time() + 10
        w._clean_keep = set()
        w._clean_target = ("测试群", "群友A")

        with patch.object(whois, "using_qq", return_value=True), \
                patch.object(whois, "close_cards") as mock_close:
            w.step([])

        mock_close.assert_not_called()
        self.assertEqual(w._clean_until, 0)


if __name__ == "__main__":
    unittest.main()
