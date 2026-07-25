#!/usr/bin/env python3
"""机器人控制 Socket 服务 — 通过网络接口控制 Unitree Go2

将低延迟控制（直接 Zenoh/LCM Twist 发布）+ RobotController 姿态控制
封装成 TCP Socket 服务。任何语言/进程都可发送文本命令控制机器人。

用法:
    1. 先启动蓝图:
         dimos run unitree-go2 --daemon

    2. 启动此服务:
         uv run python robot_socket_server.py --port 9876

    3. 客户端连接:
         echo "MOVE 0.5 0 0" | nc localhost 9876
         # 或 telnet localhost 9876 交互式输入

命令列表:
    MOVE <vx> <vy> <wz>    发送速度命令 (m/s, rad/s)
    STOP                    紧急停止
    STANDUP                 站立
    LIEDOWN                 趴下
    BALANCE_STAND           平衡站立
    SIT                     坐下
    RISE_SIT                从坐姿站起
    RECOVERY_STAND          恢复站立
    HELLO                   打招呼
    STRETCH                 伸展
    DANCE <1|2>             跳舞 (1 或 2)
    HANDSTAND               倒立
    FRONT_FLIP              前空翻
    WALLOW                  倒地翻滚
    CANCEL                  中断当前动作，回到稳定站立
    POSE <name>             执行任意姿态（见 HELP）
    SPEED <level>           设置速度等级 (0-4)
    STATUS                  查询状态
    QUIT                    关闭服务
    HELP                    显示帮助
"""

from __future__ import annotations

import argparse
import socket
import sys
import threading
import time
import traceback
from typing import Any

from dimos.core.global_config import global_config
from dimos.core.transport_factory import transport_topic
from dimos.msgs.geometry_msgs.Twist import Twist
from dimos.msgs.geometry_msgs.Vector3 import Vector3

from robot_controller import RobotController


# ─── 速度等级 ────────────────────────────────────────────
SPEED_LEVELS = [
    (0.2, 0.3),
    (0.4, 0.6),
    (0.6, 0.9),
    (0.9, 1.3),
    (1.2, 1.8),
]
DEFAULT_LEVEL = 2

# ─── 默认端口 ────────────────────────────────────────────
DEFAULT_PORT = 9876

# ─── 协议分隔符 ──────────────────────────────────────────
DELIM = b"\n"


class RobotSocketServer:
    """基于 Socket 的机器人控制服务。

    每个客户端连接在独立线程中处理。Twist 命令直接通过 Zenoh/LCM
    发布，姿态命令通过 RobotController 发送。
    """

    def __init__(self, host: str = "0.0.0.0", port: int = DEFAULT_PORT) -> None:
        self.host = host
        self.port = port
        self._running = False
        self._server: socket.socket | None = None
        self._threads: list[threading.Thread] = []

        # 速度状态
        self._speed_level = DEFAULT_LEVEL
        self._lock = threading.Lock()

        # 传输后端
        self._transport_name = global_config.transport
        self._zpub: Any = None
        self._zsession: Any = None
        self._lc: Any = None
        self._lcm_channel: str | None = None
        self._base_topic: str | None = None
        self._pose_ctl: RobotController | None = None

    # ─── 初始化 ───────────────────────────────────────────

    def _init_transport(self) -> None:
        """初始化 Zenoh/LCM 发布者。"""
        print(f"⏳ 初始化 {self._transport_name.upper()} 发布者...")

        if self._transport_name == "zenoh":
            import zenoh

            zconfig = zenoh.Config()
            zconfig.insert_json5("mode", '"peer"')
            self._zsession = zenoh.open(zconfig)
            self._base_topic = transport_topic("/go2/tele_cmd_vel")
            zenoh_key = f"{self._base_topic}/geometry_msgs.Twist"
            self._zpub = self._zsession.declare_publisher(zenoh_key)
        else:
            import lcm

            self._lc = lcm.LCM()
            self._base_topic = transport_topic("/go2/tele_cmd_vel")
            self._lcm_channel = f"{self._base_topic}#geometry_msgs.Twist"

        print(f"✓ {self._transport_name.upper()} 就绪 (topic: {self._base_topic})")

    def _init_pose_control(self) -> None:
        """连接 RobotController（姿态控制）。"""
        ctl = RobotController()
        try:
            ctl.connect()
            self._pose_ctl = ctl
            print("✓ 已连接到 DimOS (姿态控制)")
        except RuntimeError as e:
            print(f"⚠️  {e}")
            print("  姿态命令将不可用")

    # ─── 核心控制 ─────────────────────────────────────────

    def _send_twist(self, vx: float, vy: float, wz: float) -> None:
        """通过 Zenoh/LCM 发布 Twist 命令。"""
        twist = Twist(linear=Vector3(vx, vy, 0), angular=Vector3(0, 0, wz))
        if self._transport_name == "zenoh":
            self._zpub.put(twist.lcm_encode())
        else:
            self._lc.publish(self._lcm_channel, twist.lcm_encode())

    def move(self, vx: float, vy: float, wz: float) -> str:
        """发送速度命令。"""
        self._send_twist(vx, vy, wz)
        return f"OK MOVE ({vx:.2f}, {vy:.2f}, {wz:.2f})"

    def stop(self) -> str:
        """紧急停止。"""
        self._send_twist(0, 0, 0)
        return "OK STOP"

    def standup(self) -> str:
        """站立。"""
        if self._pose_ctl is None:
            return "ERROR 姿态控制不可用 (未连接到 DimOS)"
        self._pose_ctl.standup()
        return "OK STANDUP"

    def liedown(self) -> str:
        """趴下。"""
        return self._pose("liedown", "LIEDOWN")

    # ─── 新增姿态 ─────────────────────────────────────────

    def balance_stand(self) -> str:
        """平衡站立。"""
        return self._pose("balance_stand", "BALANCE_STAND")

    def sit(self) -> str:
        """坐下。"""
        return self._pose("sit", "SIT")

    def rise_sit(self) -> str:
        """从坐姿站起。"""
        return self._pose("rise_sit", "RISE_SIT")

    def recovery_stand(self) -> str:
        """恢复站立。"""
        return self._pose("recovery_stand", "RECOVERY_STAND")

    def hello(self) -> str:
        """打招呼。"""
        return self._pose("hello", "HELLO")

    def stretch(self) -> str:
        """伸展。"""
        return self._pose("stretch", "STRETCH")

    def dance(self, style: int = 1) -> str:
        """跳舞。"""
        return self._pose("dance", f"DANCE {style}", style=style)

    def handstand(self) -> str:
        """倒立。"""
        return self._pose("handstand", "HANDSTAND")

    def front_flip(self) -> str:
        """前空翻。"""
        return self._pose("front_flip", "FRONT_FLIP")

    def wallow(self) -> str:
        """倒地翻滚。"""
        return self._pose("wallow", "WALLOW")

    def cancel_action(self) -> str:
        """中断当前动作，回到稳定站立。"""
        return self._pose("cancel_action", "CANCEL")

    def _pose(self, method: str, label: str, **kwargs: Any) -> str:
        """通用姿态命令执行。"""
        if self._pose_ctl is None:
            return "ERROR 姿态控制不可用 (未连接到 DimOS)"
        getattr(self._pose_ctl, method)(**kwargs)
        return f"OK {label}"

    def set_speed(self, level: int) -> str:
        """设置速度等级。"""
        with self._lock:
            if level < 0:
                level = 0
            elif level >= len(SPEED_LEVELS):
                level = len(SPEED_LEVELS) - 1
            self._speed_level = level
        return f"OK SPEED {level}"

    @property
    def speed_info(self) -> str:
        """当前速度等级信息。"""
        with self._lock:
            level = self._speed_level
        lm, am = SPEED_LEVELS[level]
        return f"等级 {level + 1}/{len(SPEED_LEVELS)}  线速度 {lm:.1f} m/s  角速度 {am:.1f} rad/s  后端 {self._transport_name.upper()}"

    def status(self) -> str:
        """查询状态。"""
        pose = "已连接" if self._pose_ctl is not None else "不可用"
        return f"OK STATUS 姿态控制: {pose}  |  {self.speed_info}"

    # ─── 协议解析 ─────────────────────────────────────────

    def _parse_and_execute(self, line: str) -> str:
        """解析一行命令并执行。"""
        line = line.strip()
        if not line:
            return ""

        parts = line.split()
        cmd = parts[0].upper()

        if cmd == "MOVE":
            if len(parts) < 4:
                return "ERROR MOVE need 3 args: vx vy wz"
            try:
                vx = float(parts[1])
                vy = float(parts[2])
                wz = float(parts[3])
            except ValueError:
                return "ERROR MOVE invalid number"
            return self.move(vx, vy, wz)

        elif cmd == "STOP":
            return self.stop()

        elif cmd == "STANDUP":
            return self.standup()

        elif cmd == "LIEDOWN":
            return self.liedown()

        elif cmd == "BALANCE_STAND":
            return self.balance_stand()

        elif cmd == "SIT":
            return self.sit()

        elif cmd == "RISE_SIT":
            return self.rise_sit()

        elif cmd == "RECOVERY_STAND":
            return self.recovery_stand()

        elif cmd == "HELLO":
            return self.hello()

        elif cmd == "STRETCH":
            return self.stretch()

        elif cmd == "DANCE":
            style = int(parts[1]) if len(parts) > 1 else 1
            return self.dance(style)

        elif cmd == "HANDSTAND":
            return self.handstand()

        elif cmd == "FRONT_FLIP":
            return self.front_flip()

        elif cmd == "WALLOW":
            return self.wallow()

        elif cmd == "CANCEL":
            return self.cancel_action()

        elif cmd == "POSE":
            if len(parts) < 2:
                return "ERROR POSE need 1 arg: posture name"
            return self._pose(parts[1].lower(), parts[1].upper())

        elif cmd == "SPEED":
            if len(parts) < 2:
                return "ERROR SPEED need 1 arg: level (0-4)"
            try:
                level = int(parts[1])
            except ValueError:
                return "ERROR SPEED invalid level"
            return self.set_speed(level)

        elif cmd == "STATUS":
            return self.status()

        elif cmd == "HELP":
            return self._help_text()

        elif cmd == "QUIT":
            return "OK QUIT"

        else:
            return f"ERROR unknown command: {cmd}"

    def _help_text(self) -> str:
        lines = [
            "OK HELP",
            "  命令列表:",
            "    MOVE <vx> <vy> <wz>    发送速度命令",
            "    STOP                    紧急停止",
            "",
            "  姿态命令:",
            "    STANDUP                 站立",
            "    LIEDOWN                 趴下",
            "    BALANCE_STAND           平衡站立",
            "    SIT                     坐下",
            "    RISE_SIT                从坐姿站起",
            "    RECOVERY_STAND          恢复站立",
            "    HELLO                   打招呼",
            "    STRETCH                 伸展",
            "    DANCE <1|2>             跳舞",
            "    HANDSTAND               倒立",
            "    FRONT_FLIP              前空翻",
            "    WALLOW                  倒地翻滚",
            "    POSE <name>             执行任意姿态名",
            "",
            "  其他:",
            "    SPEED <level>           设置速度等级 (0-4)",
            "    STATUS                  查询状态",
            "    QUIT                    关闭连接",
            "    HELP                    显示此帮助",
        ]
        return "\n".join(lines)

    # ─── 客户端处理 ───────────────────────────────────────

    def _handle_client(self, conn: socket.socket, addr: tuple[str, int]) -> None:
        """在独立线程中处理一个客户端连接。"""
        print(f"  [+] 客户端已连接: {addr[0]}:{addr[1]}")
        conn.settimeout(300.0)
        buf = b""

        try:
            # 发送欢迎信息
            welcome = f"OK Go2 控制服务  {self.speed_info}\n"
            conn.sendall(welcome.encode())

            while self._running:
                data = conn.recv(4096)
                if not data:
                    break  # 客户端断开

                buf += data
                while DELIM in buf:
                    line_bytes, buf = buf.split(DELIM, 1)
                    line = line_bytes.decode("utf-8", errors="replace").strip()

                    if not line:
                        continue

                    response = self._parse_and_execute(line)

                    if response == "OK QUIT":
                        conn.sendall("OK 再见!\n".encode())
                        print(f"  [-] 客户端断开: {addr[0]}:{addr[1]}")
                        return

                    if response:
                        conn.sendall((response + "\n").encode())

        except socket.timeout:
            print(f"  [-] 客户端超时: {addr[0]}:{addr[1]}")
        except ConnectionResetError:
            print(f"  [-] 客户端连接重置: {addr[0]}:{addr[1]}")
        except Exception as e:
            print(f"  [!] 客户端处理异常 ({addr[0]}:{addr[1]}): {e}")
        finally:
            try:
                conn.close()
            except Exception:
                pass

    # ─── 服务生命周期 ─────────────────────────────────────

    def start(self) -> None:
        """启动 Socket 服务。"""
        self._init_transport()
        self._init_pose_control()

        self._server = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._server.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        self._server.bind((self.host, self.port))
        self._server.listen(5)
        self._server.settimeout(1.0)

        self._running = True
        print(f"\nSocket 控制服务已启动: {self.host}:{self.port}")
        print(f"   连接到机器人:  echo 'MOVE 0.5 0 0' | nc {self.host} {self.port}")
        print(f"   退出服务: 在服务终端按 Ctrl-C\n")

        try:
            while self._running:
                try:
                    conn, addr = self._server.accept()
                    t = threading.Thread(
                        target=self._handle_client,
                        args=(conn, addr),
                        daemon=True,
                    )
                    t.start()
                    self._threads.append(t)
                except socket.timeout:
                    continue
        except KeyboardInterrupt:
            print("\n⏹️  正在关闭服务...")
        finally:
            self.stop()

    def stop(self) -> None:
        """停止服务，清理资源。"""
        self._running = False

        # 发送停止命令
        self._send_twist(0, 0, 0)

        # 关闭服务器 socket
        if self._server is not None:
            try:
                self._server.close()
            except Exception:
                pass
            self._server = None

        # 断开姿态控制
        if self._pose_ctl is not None:
            try:
                self._pose_ctl.disconnect()
            except Exception:
                pass
            self._pose_ctl = None

        # 关闭 Zenoh session
        if self._zsession is not None:
            try:
                self._zsession.close()
            except Exception:
                pass
            self._zsession = None
            self._zpub = None

        print("✓ 服务已停止")


def main() -> None:
    parser = argparse.ArgumentParser(description="Go2 机器人控制 Socket 服务")
    parser.add_argument("--host", default="0.0.0.0", help="监听地址 (默认: 0.0.0.0)")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help=f"监听端口 (默认: {DEFAULT_PORT})")
    args = parser.parse_args()

    print("⚠️  警告: 确保机器人周围区域安全！")
    print("3 秒后开始...")
    time.sleep(3)

    server = RobotSocketServer(host=args.host, port=args.port)

    try:
        server.start()
    except Exception as e:
        print(f"\n❌ 错误: {e}")
        traceback.print_exc()
        sys.exit(1)


if __name__ == "__main__":
    main()
