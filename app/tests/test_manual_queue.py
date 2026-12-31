"""手动生图队列，使用临时库和模拟出图服务。"""
import json
import logging
import sqlite3
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import nai
from store import Store, SCHEMA, text_hash


class ManualQueue(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(dir=Path.cwd())
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        with patch.object(sys, "argv", ["test", "--data", tmp.name]), \
                patch.object(logging, "FileHandler", return_value=logging.NullHandler()):
            import main
        self.app = main.App.__new__(main.App)
        self.app.settings = {"nai_mode": "manual", "nai_token": "mock"}
        self.app.nai = nai.NovelAI(self.app.settings, tmp.name)
        self.app.ai = Mock()
        self.db = self.app.store = Store(str(self.root / "queue.db"))
        self.addCleanup(self.db.db.close)

    def card(self, name, num):
        return self.db.insert_message(dict(chat="测试", sender="示例", kind="text", msg_id=str(num),
                                           ts=100+num, text=name, is_prompt=1, title=name))

    def queue(self, **kw):
        return [r["id"] for r in self.db.query_prompts("queue", **kw)["rows"]]

    def test_fifo_newest_first_and_duplicates(self):
        a, b, copy = self.card("lake", 1), self.card("moon", 2), self.card("lake", 3)
        with patch("store.time.time", return_value=2000):
            self.app.queue_preview(b)
            self.app.queue_preview(a)
            self.assertTrue(self.app.queue_preview(copy)["already"])
        self.assertEqual(self.queue(), [a, b])
        self.assertEqual(self.queue(sort="old"), [b, a])
        self.assertEqual(self.queue(since=1500, limit=1, offset=1), [b])
        self.assertEqual(self.queue(q="moon"), [b])
        self.assertEqual(self.db.counts()["queue"], 2)
        self.assertEqual(self.db.counts()["queue_active"], 2)
        self.assertEqual(self.app._next_preview()[0], b)
        self.assertEqual(self.app.queue_preview(b)["state"], "running")
        self.assertEqual(self.db.get(b)["nai_state"], "running")
        self.assertEqual(self.db.counts()["queue_active"], 2)
        self.db.update(b, nai_state="done")
        self.assertEqual(self.db.counts()["queue_active"], 1)
        self.assertEqual(self.app._next_preview()[0], a)
        self.assertEqual(self.db.get(copy)["nai_state"], "running")
        self.assertEqual(self.db.counts()["queue_active"], 1)
        self.db.update(a, nai_state="done")
        self.db.update(copy, nai_state="done")
        self.assertEqual(self.db.counts()["queue_active"], 0)
        self.assertEqual(self.db.counts()["queue"], 2)
        self.assertEqual(self.queue(), [a, b])
        self.app.queue_preview(b)
        self.assertEqual(self.db.counts()["queue_active"], 1)
        self.assertEqual(self.queue(), [b, a])

    def test_auto_excluded_and_delete_last_manual(self):
        auto, manual = self.card("auto", 1), self.card("manual", 2)
        old = {"file": "a.png", "auto": True, "at": 500}
        for rid in (auto, manual):
            self.db.update(rid, nai_state="done", nai_preview=json.dumps(nai.pack_previews([old])))
        self.assertEqual(self.queue(), [])
        self.app.queue_preview(manual)
        self.app.nai.generate = Mock(return_value={"file": "m.png", "at": 600, "auto": False})
        self.app.nai.path_of = Mock(return_value=None)
        import main
        self.app.stop_flag = False
        with patch.object(main.time, "sleep", side_effect=lambda n: setattr(self.app, "stop_flag", True)):
            self.app.preview_loop()
        self.assertEqual(self.queue(), [manual])
        self.assertEqual(self.db.get(manual)["nai_state"], "done")
        self.assertTrue(self.app.delete_preview(manual, "m.png")["ok"])
        self.assertEqual(self.queue(), [])
        self.assertEqual(json.loads(self.db.get(manual)["nai_preview"])["file"], "a.png")

    def test_interrupted_manual_is_restored_and_auto_is_not_manual(self):
        first, second, auto = self.card("night", 1), self.card("day", 2), self.card("winter", 3)
        self.app.queue_preview(first)
        self.app.queue_preview(second)
        self.app._next_preview()
        self.db.update(auto, nai_state="running")
        self.assertEqual(self.db.counts()["queue_active"], 2)
        self.db.recover_previews()
        self.assertIsNone(self.db.get(auto)["nai_state"])
        self.assertEqual(self.queue(), [second, first])
        self.assertEqual(self.app._next_preview()[0], first)
        self.assertEqual(self.db.get(first)["nai_state"], "running")

    def test_old_database_migration_and_reopen(self):
        path = str(self.root / "old.db")
        con = sqlite3.connect(path)
        con.executescript(SCHEMA + "ALTER TABLE messages ADD COLUMN nai_state TEXT; ALTER TABLE messages ADD COLUMN nai_preview TEXT;")
        for name, items in [("A", [(True, 800)]), ("B", [(False, 400), (True, 300)]),
                            ("C", [(False, 500)]), ("D", [])]:
            raw = nai.pack_previews([dict(file=f"{t}.png", auto=a, at=t) for a,t in items])
            con.execute("""INSERT INTO messages(chat,msg_id,text,text_hash,kind,is_prompt,nai_state,nai_preview)
                           VALUES('群',?,?,?,'text',1,?,?)""",
                        (name, name, text_hash(name), "done" if items else "queued", json.dumps(raw)))
        con.commit()
        con.close()
        for _ in range(2):
            migrated = Store(path)
            try:
                self.assertEqual([r["preview"] for r in migrated.query_prompts("queue")["rows"]], ["D","C","B"])
                self.assertEqual(migrated.counts()["queue"], 3)
            finally:
                migrated.db.close()
        self.assertEqual(len(list((self.root / "数据库备份").glob("生成队列升级前-*.db"))), 1)
