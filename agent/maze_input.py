"""迷宫单轮输入。只持有窗口租约，不跨截图保存宿主的控制器代理。"""

from contextlib import contextmanager, nullcontext

from window_geometry import WindowLease, controller_hwnd


@contextmanager
def bind_input(context, log):
    hwnd = controller_hwnd(context.tasker.controller)
    # 内存控制器只使用自身的输入接口，绝不从桌面查找替代窗口。
    with (WindowLease(hwnd, adapt=False) if hwnd else nullcontext()) as lease:
        keys = MazeInput(context, lease, log)
        try:
            if lease:
                keys.check()
                log("绑定窗口 0x%X，进程 %d，%s，客户区 %d×%d" %
                    (hwnd, lease.identity["pid"], keys.window_state(), *lease.client_size))
            else:
                log("控制器未提供窗口，仅用宿主按键，不点击激活或切换通道")
            yield keys
        finally:
            try:
                keys.release()
            finally:
                # 独立输入控制器归本轮所有。先释放按键，再销毁控制器并归还租约。
                keys.alternate = None


class MazeInput:
    def __init__(self, context, lease, log):
        self.context = context
        self.lease = lease
        self.log = log
        self.alternate = None
        self.held = None

    @property
    def channel(self):
        return "SendMessage" if self.alternate is not None else "宿主"

    def window_state(self):
        if self.lease is None:
            return "非窗口控制器"
        return "前台" if self.lease.api.windows.is_foreground(self.lease.hwnd) else "后台"

    def check(self):
        if self.context.tasker.stopping:
            raise InterruptedError("任务已停止")
        if self.lease:
            current = self.lease.ensure()
            if not self.lease.api.style(self.lease.hwnd) & 0x10000000:  # WS_VISIBLE
                raise RuntimeError("绑定的迷宫窗口已隐藏，停止输入")
            if (current["width"], current["height"]) != self.lease.client_size:
                raise RuntimeError("迷宫运行中窗口尺寸已变化，请重新进入活动")

    def _host(self):
        ctrl = self.context.tasker.controller
        if self.lease and controller_hwnd(ctrl) != self.lease.hwnd:
            raise RuntimeError("控制器绑定窗口已变化，停止迷宫输入")
        return ctrl

    def activate(self, point):
        """只在重新确认的角色位置后台点击一次，不改变系统前台窗口。"""
        self.check()
        if not self.lease or self.held is not None:
            raise RuntimeError("无法确认迷宫点击目标或按键尚未释放")
        ctrl = self._host()
        if not ctrl.post_click(*point).wait().succeeded:
            raise RuntimeError("迷宫区域点击未成功")
        self.log("已后台点击迷宫角色区域 %s，重新核对画面" % (point,))

    def switch_channel(self):
        """同一窗口的纯输入连接，不改变宿主的截图、鼠标或键盘配置。"""
        from script_playback import native_controller

        self.check()
        if not self.lease or self.held is not None:
            raise RuntimeError("无法切换迷宫输入通道")
        self._host()
        self.alternate = native_controller(self.lease.hwnd, "SendMessage", "SendMessage")
        self.check()
        self.log("本轮改用同一窗口的 SendMessage 后台键盘")

    def _send(self, code, down):
        # 即使已取消或最小化也需要松键，但绝不投给复用原句柄的其他进程。
        if self.lease:
            self.lease.require_identity()
        ctrl = self.alternate if self.alternate is not None else self._host()
        send = ctrl.post_key_down if down else ctrl.post_key_up
        if not send(code).wait().succeeded:
            raise RuntimeError("%s 方向键 %d %s失败" %
                               (self.channel, code, "按下" if down else "松开"))

    @contextmanager
    def hold(self, code):
        self.check()
        if self.held is not None:
            raise RuntimeError("上一方向键尚未释放")
        if self.alternate is not None:
            self._host()
        # 等待结果时也可能抛错，此时消息可能已送达。
        self.held = code
        try:
            self._send(code, True)
            yield
        finally:
            self.release()

    def release(self):
        if self.held is not None:
            self._send(self.held, False)
            self.held = None
