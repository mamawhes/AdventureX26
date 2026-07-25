"""机器狗 (Unitree Go2) 控制接口层

封装与 DimOS 通信的控制逻辑，提供简洁的 API 供上层（键盘/脚本/API）使用。

用法:
    controller = RobotController()
    controller.connect()
    controller.standup()
    controller.move(linear_x=0.5, angular_z=0.3)
    controller.stop()
    controller.disconnect()
"""

from __future__ import annotations

import time
from typing import Any

from dimos import Dimos

from dimos.msgs.geometry_msgs.Twist import Twist
from dimos.msgs.geometry_msgs.Vector3 import Vector3


class RobotController:
    """Unitree Go2 机器人控制接口。

    封装 DimOS 连接和 GO2Connection 的 RPC 调用，
    提供统一的移动、姿态控制方法。
    """

    def __init__(self, duration: float = 0.3) -> None:
        self._app: Dimos | None = None
        self._connected = False
        self._default_duration = duration  # 命令持续时间(秒)，越长越能容忍 RPC 抖动

    # ─── 连接管理 ─────────────────────────────────────────

    def connect(self, timeout: float = 5.0) -> bool:
        """连接到正在运行的 DimOS 守护进程。

        Args:
            timeout: 连接超时时间（秒）。

        Returns:
            True 表示连接成功，False 表示失败。
        """
        try:
            self._app = Dimos.connect(timeout=timeout)
            self._connected = True
            return True
        except RuntimeError as e:
            raise RuntimeError(
                f"无法连接到 DimOS: {e}\n"
                "请确保已启动包含 GO2Connection 的蓝图，例如:\n"
                "  dimos run unitree-go2-agentic --daemon"
            ) from e

    def disconnect(self) -> None:
        """断开与 DimOS 的连接并发送停止命令。"""
        if not self._connected or self._app is None:
            return
        try:
            self.stop()
            self._app.stop()
        except Exception:
            pass
        finally:
            self._connected = False
            self._app = None

    @property
    def is_connected(self) -> bool:
        """是否已连接。"""
        return self._connected and self._app is not None

    # ─── 移动控制 ─────────────────────────────────────────

    def move(
        self,
        linear_x: float = 0.0,
        linear_y: float = 0.0,
        angular_z: float = 0.0,
        duration: float | None = None,
    ) -> None:
        """发送速度命令。

        Args:
            linear_x: 前进速度 (m/s)，正数前进，负数后退。
            linear_y: 横向速度 (m/s)，正数左移，负数右移。
            angular_z: 旋转速度 (rad/s)，正数左转，负数右转。
            duration: 命令持续时间（秒），None 使用默认值。
        """
        self._check_connected()
        twist = Twist(
            linear=Vector3(linear_x, linear_y, 0),
            angular=Vector3(0, 0, angular_z),
        )
        self._app.GO2Connection.move(twist, duration=duration or self._default_duration)

    def move_forward(self, speed: float = 0.5, duration: float | None = None) -> None:
        """向前移动。"""
        self.move(linear_x=speed, duration=duration)

    def move_backward(self, speed: float = 0.5, duration: float | None = None) -> None:
        """向后移动。"""
        self.move(linear_x=-speed, duration=duration)

    def turn_left(self, speed: float = 0.8, duration: float | None = None) -> None:
        """向左旋转。"""
        self.move(angular_z=speed, duration=duration)

    def turn_right(self, speed: float = 0.8, duration: float | None = None) -> None:
        """向右旋转。"""
        self.move(angular_z=-speed, duration=duration)

    def strafe_left(self, speed: float = 0.5, duration: float | None = None) -> None:
        """向左平移。"""
        self.move(linear_y=speed, duration=duration)

    def strafe_right(self, speed: float = 0.5, duration: float | None = None) -> None:
        """向右平移。"""
        self.move(linear_y=-speed, duration=duration)

    def stop(self) -> None:
        """紧急停止 — 发送零速度命令。"""
        self._check_connected()
        twist = Twist(
            linear=Vector3(0, 0, 0),
            angular=Vector3(0, 0, 0),
        )
        self._app.GO2Connection.move(twist, duration=self._default_duration)

    # ─── 姿态控制 ─────────────────────────────────────────

    # Unitree Go2 sport commands (api_id 参数)
    _SPORT_CMD = {
        "BalanceStand": 1002,
        "StandUp": 1004,
        "StandDown": 1005,
        "RecoveryStand": 1006,
        "Sit": 1009,
        "RiseSit": 1010,
        "Hello": 1016,
        "Stretch": 1017,
        "Dance1": 1022,
        "Dance2": 1023,
        "FrontFlip": 1030,
        "FrontJump": 1031,
        "Handstand": 1301,
        "Wallow": 1021,
    }

    def standup(self) -> None:
        """机器人站立。"""
        self._check_connected()
        self._app.GO2Connection.standup()

    def liedown(self) -> None:
        """机器人趴下。"""
        self._check_connected()
        self._app.GO2Connection.liedown()

    def balance_stand(self) -> None:
        """平衡站立模式（保持稳定，适合切换运动模式前的中间态）。"""
        self._check_connected()
        self._app.GO2Connection.balance_stand()

    def sit(self) -> None:
        """机器人坐下。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["Sit"])

    def rise_sit(self) -> None:
        """从坐姿站起。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["RiseSit"])

    def recovery_stand(self) -> None:
        """恢复站立（在执行跳跃/空翻等动态动作后恢复稳定状态）。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["RecoveryStand"])

    def hello(self) -> None:
        """打招呼。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["Hello"])

    def stretch(self) -> None:
        """伸展动作。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["Stretch"])

    def dance(self, style: int = 1) -> None:
        """跳舞。

        Args:
            style: 1 或 2，两种不同的舞蹈。
        """
        self._check_connected()
        cmd = "Dance1" if style == 1 else "Dance2"
        self._app.GO2Connection.sport_command(self._SPORT_CMD[cmd])

    def handstand(self) -> None:
        """倒立。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["Handstand"])

    def front_flip(self) -> None:
        """前空翻。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["FrontFlip"])

    def wallow(self) -> None:
        """倒地翻滚。"""
        self._check_connected()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["Wallow"])

    def cancel_action(self) -> None:
        """中断当前动作，让机器人回到稳定站立状态。

        先停止移动，再恢复站立、进入平衡态。
        """
        self._check_connected()
        self._app.GO2Connection.stop_movement()
        self._app.GO2Connection.sport_command(self._SPORT_CMD["RecoveryStand"])
        self._app.GO2Connection.balance_stand()

    # ─── 内部方法 ─────────────────────────────────────────

    def _check_connected(self) -> None:
        """检查连接状态，未连接时抛出异常。"""
        if not self.is_connected:
            raise RuntimeError("机器人未连接，请先调用 connect()")

    def __enter__(self) -> RobotController:
        """上下文管理器支持。"""
        return self

    def __exit__(self, *args: Any) -> None:
        """退出上下文时自动断开连接。"""
        self.disconnect()
