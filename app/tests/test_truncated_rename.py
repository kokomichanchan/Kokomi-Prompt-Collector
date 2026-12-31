import os
import sys
import unittest

APP_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if APP_DIR not in sys.path:
    sys.path.insert(0, APP_DIR)

from store import Store, is_truncated_title


class TestTruncatedRename(unittest.TestCase):
    def test_is_truncated_title(self):
        self.assertTrue(is_truncated_title("绘画交流游…", "绘画交流游乐场 (◍ ´꒳` ◍)"))
        self.assertTrue(is_truncated_title("绘画交流游...", "绘画交流游乐场 (◍ ´꒳` ◍)"))
        self.assertFalse(is_truncated_title("绘画交流游乐场 (◍ ´꒳` ◍)", "绘画交流游…"))
        self.assertFalse(is_truncated_title("旧测试群甲", "新测试群乙"))
        self.assertFalse(is_truncated_title("…", "绘画交流"))

    def test_auto_merges_existing_truncated_rename_hits_into_full_name(self):
        s = Store(":memory:")
        self.addCleanup(s.db.close)
        full = "绘画交流游乐场 (◍ ´꒳` ◍)"
        short = "绘画交流游…"
        for i in range(5):
            s.insert_message({"chat": full, "msg_id": f"m{i}", "sender": "A", "kind": "text", "text": f"msg {i}"})
        s.insert_message({"chat": short, "msg_id": "m_only_short", "sender": "B", "kind": "text", "text": "only in short"})
        # 模拟历史上遗留的反向 rename_hits（完整名 -> 截断名）
        for i in range(5):
            s.db.execute("INSERT OR IGNORE INTO rename_hits VALUES (?,?,?)", (full, short, f"m{i}"))
        s.db.commit()

        # rename_suggestions 会自动把截断名并回完整名，绝不提示「全名 -> 截断名」
        self.assertEqual(s.rename_suggestions(), [])
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM messages WHERE chat=?", (short,)).fetchone()[0], 0)
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM messages WHERE chat=?", (full,)).fetchone()[0], 6)
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM rename_hits").fetchone()[0], 0)

    def test_insert_message_never_records_truncated_as_rename_and_heals_reverse(self):
        s = Store(":memory:")
        self.addCleanup(s.db.close)
        full = "测试群聊-一号分区"
        short = "测试群聊-一…"
        # 先在完整名下存一条，之后又从截断标题读到同一条：绝不产生 rename_hits
        s.insert_message({"chat": full, "msg_id": "1001", "sender": "A", "kind": "text", "text": "hello"})
        s.insert_message({"chat": short, "msg_id": "1001", "sender": "A", "kind": "text", "text": "hello"})
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM rename_hits").fetchone()[0], 0)

        # 若先误存在截断名下，随后完整名读到同一条：自动把截断名并回完整名
        s.insert_message({"chat": "星野交流…", "msg_id": "2001", "sender": "A", "kind": "text", "text": "hi"})
        s.insert_message({"chat": "星野交流…", "msg_id": "2002", "sender": "B", "kind": "text", "text": "hi2"})
        s.insert_message({"chat": "星野交流大群", "msg_id": "2001", "sender": "A", "kind": "text", "text": "hi"})
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM messages WHERE chat='星野交流…'").fetchone()[0], 0)
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM messages WHERE chat='星野交流大群'").fetchone()[0], 2)
        self.assertEqual(s.db.execute("SELECT COUNT(*) FROM rename_hits").fetchone()[0], 0)


if __name__ == "__main__":
    unittest.main()
