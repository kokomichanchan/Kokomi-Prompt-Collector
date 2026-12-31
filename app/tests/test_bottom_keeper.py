"""QQ 聊天窗口自动滚到底（bottom.py）的离线单元测试，不触碰真实 QQ 窗口。"""
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import bottom


class FakeRect:
    def __init__(self, bottom_y, h=554, left=100, right=600):
        self.left = left
        self.right = right
        self.top = bottom_y - h
        self.bottom = bottom_y
        self._h = h

    def height(self):
        return self._h


class FakePattern:
    def __init__(self, pct=100.0, vsize=0.18, seq=None):
        self.VerticallyScrollable = True
        self.VerticalScrollPercent = pct
        self.VerticalViewSize = vsize
        self.calls = []
        self.scrolls = []
        self._seq = list(seq or [])

    def SetScrollPercent(self, h, v, waitTime=0):
        self.calls.append((h, v, waitTime))
        if self._seq:
            self.VerticalScrollPercent = self._seq.pop(0)
        else:
            self.VerticalScrollPercent = v

    def Scroll(self, h, v, waitTime=0):
        self.scrolls.append((h, v, waitTime))
        return True


class FakePane:
    def __init__(self, pct=100.0, gap=0):
        self.pct, self.gap = pct, gap
        self.pushes = []

    def ok(self):
        return True

    def where(self):
        return self.pct, self.gap

    def push(self, off):
        self.pushes.append(off)
        self.pct, self.gap = 100.0, 0


class BottomTests(unittest.TestCase):
    def test_push_at_false_bottom_moves_up_then_overshoots_down(self):
        pat = FakePattern(pct=100.0, vsize=0.18)
        pane = bottom.Pane.__new__(bottom.Pane)
        pane.pat = pat
        pane.hwnd = 12345
        pane.box = SimpleNamespace(BoundingRectangle=FakeRect(600, 554))
        pane.last = SimpleNamespace(BoundingRectangle=FakeRect(600, 40))
        waits, wheels = [], []
        orig = bottom._wheel_down
        bottom._wheel_down = lambda h, r, n=3: wheels.append((h, n)) or True
        try:
            pane.push(off=False, sleep=waits.append)
        finally:
            bottom._wheel_down = orig
        self.assertEqual(len(pat.calls), 2)
        self.assertLessEqual(pat.calls[0][1], 100.0 - bottom.MIN_PUSH_PCT)
        self.assertEqual(pat.calls[1][1], 100.0)
        self.assertEqual(len(pat.scrolls), 1)
        self.assertEqual(len(wheels), 2)
        self.assertEqual(wheels[0], (12345, bottom.OVERSHOOT_NOTCHES))
        self.assertEqual(waits, [bottom.PUSH_WAIT, bottom.PUSH_WAIT, bottom.PUSH_WAIT])

    def test_push_when_off_bottom_repulls_virtual_list_and_overshoots(self):
        # 模拟 QQ 虚拟列表第一次拉到 100% 后列表变长又停在 99.4%，第二次才真正到底，然后向下拉过头
        pat = FakePattern(pct=98.0, vsize=0.18, seq=[99.4, 100.0])
        pane = bottom.Pane.__new__(bottom.Pane)
        pane.pat = pat
        pane.hwnd = 12345
        pane.box = SimpleNamespace(BoundingRectangle=FakeRect(600, 554))
        pane.last = SimpleNamespace(BoundingRectangle=FakeRect(600, 40))
        waits, wheels = [], []
        orig = bottom._wheel_down
        bottom._wheel_down = lambda h, r, n=3: wheels.append((h, n)) or True
        try:
            pane.push(off=True, sleep=waits.append)
        finally:
            bottom._wheel_down = orig
        self.assertEqual([c[1] for c in pat.calls], [100.0, 100.0])
        self.assertEqual(len(pat.scrolls), 1)
        self.assertEqual(len(wheels), 2)

    def test_peeking_at_already_stuck_window_waits_ten_minutes(self):
        now = [1000.0]
        win_active = [False]
        pc_active = [False]
        k = bottom.Keeper({"keep_bottom": True}, in_use=lambda h: win_active[0], clock=lambda: now[0], user_active=lambda: pc_active[0])
        k.can = True
        p = FakePane(pct=98.5, gap=400)
        # 无人操作时 QQ 自己卡在了 98.5%
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        now[0] += 4
        # 用户切进去看了一眼
        win_active[0] = True
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        # 用户离开窗口（即使人也离开了电脑）：5 分钟内不拉，满 10 分钟（600 秒）才拉回
        win_active[0] = False
        now[0] += bottom.QUIET + 60
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        self.assertEqual(p.pushes, [])
        now[0] += bottom.ACTIVE - (bottom.QUIET + 60)
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        self.assertEqual(p.pushes, [True])

    def test_user_operating_pc_waits_ten_minutes_and_resets_on_new_message(self):
        now = [1000.0]
        pc_active = [True]
        k = bottom.Keeper({"keep_bottom": True}, in_use=lambda h: False, clock=lambda: now[0], user_active=lambda: pc_active[0])
        k.can = True
        p = FakePane(pct=100.0, gap=0)
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        # 用户正在操作电脑：5 分钟时不推，9 分半时也不推
        now[0] += 300
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        self.assertEqual(p.pushes, [])
        now[0] += 270
        k.look(1, "测试群", ["1", "2"], lambda _: 990, lambda: p)
        self.assertEqual(p.pushes, [])
        # 第 9 分半来了新消息：重新从这条消息开始算 10 分钟
        k.look(1, "测试群", ["1", "2", "3"], lambda _: 1570, lambda: p)
        now[0] += 599
        k.look(1, "测试群", ["1", "2", "3"], lambda _: 1570, lambda: p)
        self.assertEqual(p.pushes, [])
        now[0] += 1
        k.look(1, "测试群", ["1", "2", "3"], lambda _: 1570, lambda: p)
        self.assertEqual(p.pushes, [False])

    def test_idle_five_minute_interval_and_scan_budget(self):
        now = [1000.0]
        k = bottom.Keeper({"keep_bottom": True}, in_use=lambda h: False, clock=lambda: now[0], user_active=lambda: False)
        k.can = True
        panes = {h: FakePane(pct=100.0, gap=0) for h in (1, 2, 3)}
        for h, p in panes.items():
            k.look(h, f"群{h}", ["1"], lambda _: 990, lambda p=p: p)
        # 不满 5 分钟不推
        now[0] += 299
        k.begin_scan()
        for h, p in panes.items():
            k.look(h, f"群{h}", ["1"], lambda _: 990, lambda p=p: p)
        self.assertEqual(sum(len(p.pushes) for p in panes.values()), 0)
        # 满 5 分钟（300s）后 3 个窗口都到期，单轮最多推 MAX_PUSH_PER_SCAN(2) 个
        now[0] += 1
        k.begin_scan()
        for h, p in panes.items():
            k.look(h, f"群{h}", ["1"], lambda _: 990, lambda p=p: p)
        self.assertEqual(sum(len(p.pushes) for p in panes.values()), bottom.MAX_PUSH_PER_SCAN)
        # 下一轮扫描补推第 3 个
        now[0] += 3
        k.begin_scan()
        for h, p in panes.items():
            k.look(h, f"群{h}", ["1"], lambda _: 990, lambda p=p: p)
        self.assertEqual(sum(len(p.pushes) for p in panes.values()), 3)
        # 之后继续每 5 分钟推一次（panes[1] 在 t=1300 推过，当前 t=1303，再过 296s 为 t=1599 还不满 300s）
        now[0] += 296
        k.begin_scan()
        k.look(1, "群1", ["1"], lambda _: 990, lambda: panes[1])
        self.assertEqual(len(panes[1].pushes), 1)
        now[0] += 1
        k.begin_scan()
        k.look(1, "群1", ["1"], lambda _: 990, lambda: panes[1])
        self.assertEqual(len(panes[1].pushes), 2)
        # 第 2 次推后过了 200 秒来了新消息，计时清零重新算 300 秒
        now[0] += 200
        k.begin_scan()
        k.look(1, "群1", ["1", "2"], lambda _: now[0], lambda: panes[1])
        now[0] += 299
        k.begin_scan()
        k.look(1, "群1", ["1", "2"], lambda _: now[0] - 299, lambda: panes[1])
        self.assertEqual(len(panes[1].pushes), 2)
        now[0] += 1
        k.begin_scan()
        k.look(1, "群1", ["1", "2"], lambda _: now[0] - 300, lambda: panes[1])
        self.assertEqual(len(panes[1].pushes), 3)

    def test_safe_wheel_point_skips_covered_window_and_picks_uncovered_spot(self):
        rect = FakeRect(600, 500, left=100, right=600)
        # 被其他窗口（例如图片查看器 hwnd=99999）完全盖住：必须返回 None，绝不投递 WM_MOUSEWHEEL
        self.assertIsNone(bottom._safe_wheel_point(12345, rect, root_at=lambda x, y: 99999))
        # 中心被图片查看器盖住，但下方裸露：只选真正属于 12345 的坐标
        pt = bottom._safe_wheel_point(12345, rect, root_at=lambda x, y: 12345 if y > 400 else 99999)
        self.assertEqual(pt, (350, 475))

    def test_overshoot_falls_back_to_uia_when_covered_or_modifier_held(self):
        pat = FakePattern(pct=100.0, vsize=0.18)
        pane = bottom.Pane.__new__(bottom.Pane)
        pane.pat = pat
        pane.hwnd = 12345
        pane.box = SimpleNamespace(BoundingRectangle=FakeRect(600, 554))
        pane.last = SimpleNamespace(BoundingRectangle=FakeRect(600, 40))
        orig_wheel = bottom._wheel_down
        bottom._wheel_down = lambda h, r, n=3: False
        try:
            waits = []
            pane.push(off=False, sleep=waits.append)
        finally:
            bottom._wheel_down = orig_wheel
        # 未发 WM_MOUSEWHEEL，但仍用纯无障碍 LargeIncrement 补推了 2 次
        self.assertEqual(len(pat.scrolls), 2)


if __name__ == "__main__":
    unittest.main()
