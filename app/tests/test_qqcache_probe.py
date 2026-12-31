import os
import sys
import time
import unittest
from unittest import mock

APP_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if APP_DIR not in sys.path:
    sys.path.insert(0, APP_DIR)

import qqcache


class FakeProc:
    def __init__(self, pid, ct=100.0):
        self.pid = pid
        self._ct = ct

    def create_time(self):
        return self._ct

    def open_files(self):
        raise AssertionError("主进程不应直接调用 psutil.Process.open_files()")


class TestQQCacheProbe(unittest.TestCase):
    def setUp(self):
        with qqcache._accts_lock:
            qqcache._accts.clear()
            qqcache._looked_at = 0

    def test_caches_known_account_and_never_calls_open_files_in_process(self):
        p = FakeProc(1234, ct=1000.0)
        with mock.patch.object(qqcache, "qq_procs", return_value={1234: (p, 1)}), \
             mock.patch.object(qqcache, "_probe_pids", return_value={1234: {"acct": "123456", "dirs": [r"D:\Pic"]}}) as probe:
            qqcache.look_accounts()
            self.assertEqual(qqcache.qq_account(1234), "123456")
            self.assertEqual(qqcache.seen_pic_dirs(), [r"D:\Pic"])
            self.assertEqual(probe.call_count, 1)

            # 已认出账号的同一进程短期内不应重复探测
            qqcache.look_accounts()
            self.assertEqual(probe.call_count, 1)

        # 同 PID 重启（create_time 变了）时立即重新探测
        p2 = FakeProc(1234, ct=2000.0)
        with mock.patch.object(qqcache, "qq_procs", return_value={1234: (p2, 1)}), \
             mock.patch.object(qqcache, "_probe_pids", return_value={1234: {"acct": "654321", "dirs": [r"E:\Pic"]}}) as probe2:
            qqcache.look_accounts()
            self.assertEqual(probe2.call_count, 1)
            self.assertEqual(qqcache.qq_account(1234), "654321")

    def test_timeout_preserves_previous_account(self):
        p = FakeProc(2222, ct=500.0)
        with qqcache._accts_lock:
            qqcache._accts[2222] = {
                "acct": "998877",
                "dirs": [r"F:\Pic"],
                "ct": 500.0,
                "at": time.time() - qqcache.ACCT_TTL_KNOWN - 10,
            }
        with mock.patch.object(qqcache, "qq_procs", return_value={2222: (p, 1)}), \
             mock.patch.object(qqcache, "_probe_pids", return_value=None) as probe:
            qqcache.look_accounts()
            self.assertEqual(probe.call_count, 1)
            self.assertEqual(qqcache.qq_account(2222), "998877")
            self.assertEqual(qqcache.seen_pic_dirs(), [r"F:\Pic"])

    def test_subprocess_probe_cli_runs_cleanly(self):
        res = qqcache._probe_pids([os.getpid()], timeout=6.0)
        self.assertIsInstance(res, dict)
        self.assertIn(os.getpid(), res)
        self.assertIn("acct", res[os.getpid()])
        self.assertIn("dirs", res[os.getpid()])


if __name__ == "__main__":
    unittest.main()
