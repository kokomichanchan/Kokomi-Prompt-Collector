"""AI 额度按需查询与磁盘持久化缓存（30 分钟冷却、重启不重复查、保留真实更新时间）单元测试。"""
import os
import sys
import tempfile
import time
import unittest

APP_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if APP_DIR not in sys.path:
    sys.path.insert(0, APP_DIR)

import ai


class TestAIQuotaCache(unittest.TestCase):
    def setUp(self):
        ai._acct_seen.clear()

    def tearDown(self):
        ai._acct_seen.clear()

    def test_memory_and_disk_cache_survive_restart_until_fresh(self):
        with tempfile.TemporaryDirectory() as td:
            calls = []
            future_reset = int(time.time()) + 7200

            def fake_look():
                calls.append(1)
                return {
                    "email": "user@example.com",
                    "plan": "Pro",
                    "windows": [{"group": "", "name": "5 小时", "left": 85, "reset": future_reset}],
                    "login_until": 0,
                    "notes": [],
                }

            # 首次查询调用一次
            a1 = ai.look_account("claude_code", "user@example.com", fake_look, td, fresh=False)
            self.assertEqual(len(calls), 1)
            self.assertEqual(a1["windows"][0]["left"], 85)
            self.assertGreater(a1["ts"], 0)

            # 30 分钟内再次查询命中内存缓存，不重复调 CLI
            a2 = ai.look_account("claude_code", "user@example.com", fake_look, td, fresh=False)
            self.assertEqual(len(calls), 1)
            self.assertEqual(a2["ts"], a1["ts"])

            # 模拟重启（清空内存缓存）：应直接复用磁盘 quota.json，不调 CLI
            ai._acct_seen.clear()
            a3 = ai.look_account("claude_code", "user@example.com", fake_look, td, fresh=False)
            self.assertEqual(len(calls), 1)
            self.assertEqual(a3["email"], "user@example.com")
            self.assertEqual(a3["plan"], "Pro")
            self.assertEqual(a3["windows"][0]["left"], 85)
            self.assertEqual(a3["ts"], a1["ts"])

            # 手动点「重新检查」(fresh=True)：绕过缓存立即重查
            a4 = ai.look_account("claude_code", "user@example.com", fake_look, td, fresh=True)
            self.assertEqual(len(calls), 2)
            self.assertEqual(a4["windows"][0]["left"], 85)

    def test_rate_limited_empty_refresh_preserves_old_timestamp(self):
        with tempfile.TemporaryDirectory() as td:
            old_ts = int(time.time()) - 900
            future_reset = int(time.time()) + 7200
            ai._quota_write(td, {
                "claude_code": {
                    "email": "user@example.com",
                    "who": "user@example.com",
                    "plan": "Pro",
                    "windows": [{"group": "", "name": "5 小时", "left": 60, "reset": future_reset, "at": old_ts}],
                    "checked_at": old_ts,
                }
            })

            def rate_limited_look():
                return {"email": "user@example.com", "plan": "Pro", "windows": [], "login_until": 0, "notes": []}

            res = ai.look_account("claude_code", "user@example.com", rate_limited_look, td, fresh=True)
            self.assertEqual(res["windows"][0]["left"], 60)
            self.assertEqual(res["ts"], old_ts)

    def test_frontend_no_longer_bulk_queries_all_agents(self):
        html_path = os.path.join(APP_DIR, "web", "index.html")
        with open(html_path, encoding="utf-8") as f:
            html = f.read()
        self.assertNotIn("loadAgentStatuses", html)
        self.assertIn("上次更新：", html)
        self.assertIn("点此查看", html)


if __name__ == "__main__":
    unittest.main()
