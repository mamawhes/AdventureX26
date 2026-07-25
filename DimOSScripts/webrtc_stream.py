"""
DimOS → WebRTC stream via FFmpeg WHIP.

Reads color_image from the DimOS stream and pushes it to a WHIP endpoint
(direct WebRTC). Requires ffmpeg >= 7.0 compiled with --enable-libwhip.

Global variables at the top control the streaming destination.
"""

from __future__ import annotations

import os
import subprocess
import time
import dotenv
import cv2
import numpy as np
from dimos import Dimos
from dimos.msgs.sensor_msgs.Image import ImageFormat
from ultralytics import YOLO
dotenv.load_dotenv()

# ---------------------------------------------------------------------------
# Stream configuration — edit these to match your setup
# ---------------------------------------------------------------------------

# WHIP 推流地址（WebRTC over HTTP）
# SRS 示例: http://localhost:1985/rtc/v1/whip/?app=live&stream=stream1
STREAM_URL = "http://localhost:8889/obs/whip"

# 编码分辨率
STREAM_WIDTH = 320
STREAM_HEIGHT = 240
STREAM_FPS = 24

# YOLO 模型路径
YOLO_MODEL_PATH = os.path.join(os.path.dirname(__file__), "yolo11s.pt")

# ffmpeg 可执行文件路径
FFMPEG_PATH = "ffmpeg"


def _build_ffmpeg_cmd() -> list[str]:
    """构建 ffmpeg 命令行。"""
    return [
        FFMPEG_PATH,
        "-y",
        # 从 stdin 读取原始视频数据
        "-f", "rawvideo",
        "-pixel_format", "rgb24",
        "-video_size", f"{STREAM_WIDTH}x{STREAM_HEIGHT}",
        "-framerate", str(STREAM_FPS),
        "-i", "-",
        # 编码器设置
        "-c:v", "libx264",
        "-preset", "ultrafast",
        "-tune", "zerolatency",
        "-pix_fmt", "yuv420p",
        "-f", "whip",
        STREAM_URL,
    ]


def main() -> None:
    print("正在连接到 DimOS 实例...")
    app = Dimos.connect()
    print(f"已连接: {app}")
    print(f"WHIP 推流地址: {STREAM_URL}")

    cmd = _build_ffmpeg_cmd()
    print(f"FFmpeg 命令: {' '.join(cmd)}")

    process = subprocess.Popen(cmd, stdin=subprocess.PIPE)

    print(f"正在加载 YOLO 模型: {YOLO_MODEL_PATH}")
    model = YOLO(YOLO_MODEL_PATH)
    model.to("mps")
    print("YOLO 模型加载完成（使用 MPS）")

    try:
        while True:
            msg = app.peek_stream("color_image", 1.0)
            if msg is None or msg.data is None:
                time.sleep(0.01)
                continue

            # 根据实际格式转为 RGB（不同相机源可能是 BGR/RGB/...）
            if msg.format != ImageFormat.RGB:
                msg = msg.to_rgb()

            frame: np.ndarray = msg.data

            # YOLO 推理（输入是 RGB，results.plot 直接在原图上绘制）
            results = model(frame, verbose=False)[0]

            # 在帧上绘制检测结果（plot 输出保持输入的 RGB 通道顺序）
            frame = results.plot()

            # 打印检测到的物体（仅当有检测结果时）
            if results.boxes:
                names = [results.names[int(b.cls[0])] for b in results.boxes]
                print(f"检测到: {', '.join(set(names))}")

            # 缩放至目标分辨率
            if frame.shape[1] != STREAM_WIDTH or frame.shape[0] != STREAM_HEIGHT:
                frame = cv2.resize(frame, (STREAM_WIDTH, STREAM_HEIGHT))

            process.stdin.write(frame.tobytes())  # type: ignore[union-attr]

    except KeyboardInterrupt:
        print("\n收到退出信号，正在停止推流...")
    except BrokenPipeError:
        print("FFmpeg 进程已退出，请检查日志。")
    except Exception as exc:
        print(f"推流出错: {exc}")
    finally:
        if process.stdin:
            process.stdin.close()
        process.wait()
        print("推流已停止。")


if __name__ == "__main__":
    main()
