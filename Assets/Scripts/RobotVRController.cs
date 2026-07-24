using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.XR;

/// <summary>
/// Go2 机器狗 Pico 手柄 VR 控制器（UniTask 异步版本）
/// 
/// 直接通过 TCP Socket 连接到 robot_socket_server.py，使用 Pico 手柄摇杆/按钮控制机器人。
/// TCP 通信全部使用 UniTask 异步处理，无阻塞线程。
/// 
/// 按键映射:
///     左摇杆      - 前进/后退/左右平移
///     右摇杆 X    - 左转/右转
///     右手扳机    - 紧急停止
///     X / A 键    - 站立
///     Y / B 键    - 趴下
///     左抓握      - 减速
///     右抓握      - 加速
///     菜单键      - 断开并退出
/// 
/// 用法:
///     挂载到任意 GameObject，在 Inspector 中设置 Server Host 和 Server Port 即可使用。
/// </summary>
public class RobotVRController : MonoBehaviour
{
    [Header("服务器连接")]
    public string serverHost = "127.0.0.1";
    public int serverPort = 9876;

    [Header("灵敏度")]
    [Tooltip("线性速度缩放系数")]
    public float linearScale = 1.0f;
    [Tooltip("角速度缩放系数")]
    public float angularScale = 1.5f;

    [Header("死区")]
    [Range(0f, 0.5f)]
    public float deadZone = 0.15f;

    [Header("速度档位")]
    public float[] speedLevelsLinear = { 0.2f, 0.4f, 0.6f, 0.9f, 1.2f };
    public float[] speedLevelsAngular = { 0.3f, 0.6f, 0.9f, 1.3f, 1.8f };
    public int defaultSpeedLevel = 2;

    [Header("发送")]
    [Tooltip("移动命令发送间隔（秒）")]
    public float sendInterval = 0.1f;

    // ─── TCP 连接 ───────────────────────────────────────
    private TcpClient tcpClient;
    private NetworkStream networkStream;
    private CancellationTokenSource cts;
    private readonly Queue<string> responseQueue = new Queue<string>();
    private readonly object responseLock = new object();
    private volatile bool isConnected;

    // ─── 手柄设备 ───────────────────────────────────────
    private InputDevice leftHand;
    private InputDevice rightHand;
    private bool leftHandValid;
    private bool rightHandValid;

    // ─── 控制状态 ───────────────────────────────────────
    private int speedLevel;
    private float lastSendTime;
    private Vector2 leftStick;
    private Vector2 rightStick;

    // 按钮当前帧状态
    private bool rightTriggerPressed;
    private bool xButtonPressed;
    private bool yButtonPressed;
    private bool menuPressed;
    private bool leftGripPressed;
    private bool rightGripPressed;

    // 边沿检测（上一帧状态）
    private bool prevXButton;
    private bool prevYButton;
    private bool prevLeftGrip;
    private bool prevRightGrip;
    private bool prevMenu;
    private bool prevLeftHandValid;
    private bool prevRightHandValid;
    private string lastDebugCommand = "";

    void Start()
    {
        speedLevel = defaultSpeedLevel;
        cts = new CancellationTokenSource();
        Debug.Log($"[RobotVRController] 启动，初始速度等级 {speedLevel + 1}/{speedLevelsLinear.Length}，目标服务器 {serverHost}:{serverPort}");
        ConnectToServerAsync(cts.Token).Forget();
        TryGetDevices();
    }

    void OnDestroy()
    {
        Disconnect();
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
    }

    void Update()
    {
        // 处理收到的响应（主线程）
        lock (responseLock)
        {
            while (responseQueue.Count > 0)
            {
                string resp = responseQueue.Dequeue();
                Debug.Log($"[RobotVRController] 服务器响应: {resp}");
            }
        }

        // 持续尝试获取手柄
        if (!leftHandValid || !rightHandValid)
            TryGetDevices();

        if (!leftHandValid && !rightHandValid)
            return;

        ReadSticks();
        ReadButtons();
        HandleEdgeTriggers();
        SendMovement();
    }

    // ═══════════════════════════════════════════════════════
    //  手柄输入
    // ═══════════════════════════════════════════════════════

    private void TryGetDevices()
    {
        leftHand = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
        rightHand = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
        leftHandValid = leftHand.isValid;
        rightHandValid = rightHand.isValid;

        if (leftHandValid != prevLeftHandValid)
            Debug.Log($"[RobotVRController] 左手柄 {(leftHandValid ? "已连接" : "断开")} (设备: {leftHand.name})");
        if (rightHandValid != prevRightHandValid)
            Debug.Log($"[RobotVRController] 右手柄 {(rightHandValid ? "已连接" : "断开")} (设备: {rightHand.name})");
        prevLeftHandValid = leftHandValid;
        prevRightHandValid = rightHandValid;
    }

    private void ReadSticks()
    {
        if (leftHandValid)
        {
            Vector2 axis;
            if (leftHand.TryGetFeatureValue(CommonUsages.primary2DAxis, out axis))
                leftStick = ApplyDeadZone(axis);
        }
        if (rightHandValid)
        {
            Vector2 axis;
            if (rightHand.TryGetFeatureValue(CommonUsages.primary2DAxis, out axis))
                rightStick = ApplyDeadZone(axis);
        }
    }

    private void ReadButtons()
    {
        if (rightHandValid)
        {
            rightHand.TryGetFeatureValue(CommonUsages.triggerButton, out rightTriggerPressed);
            rightHand.TryGetFeatureValue(CommonUsages.primaryButton, out xButtonPressed);
            rightHand.TryGetFeatureValue(CommonUsages.secondaryButton, out yButtonPressed);
            rightHand.TryGetFeatureValue(CommonUsages.menuButton, out menuPressed);
            rightHand.TryGetFeatureValue(CommonUsages.gripButton, out rightGripPressed);
        }
        if (leftHandValid)
        {
            leftHand.TryGetFeatureValue(CommonUsages.gripButton, out leftGripPressed);
        }
    }

    private void HandleEdgeTriggers()
    {
        if (xButtonPressed && !prevXButton)
        {
            Debug.Log("[RobotVRController] X 键按下 -> 站立");
            SendCommandAsync("STANDUP").Forget();
        }
        if (yButtonPressed && !prevYButton)
        {
            Debug.Log("[RobotVRController] Y 键按下 -> 趴下");
            SendCommandAsync("LIEDOWN").Forget();
        }
        if (leftGripPressed && !prevLeftGrip)
        {
            speedLevel = Mathf.Max(0, speedLevel - 1);
            Debug.Log($"[RobotVRController] 左抓握 -> 减速到等级 {speedLevel + 1}");
            SendCommandAsync($"SPEED {speedLevel}").Forget();
        }
        if (rightGripPressed && !prevRightGrip)
        {
            speedLevel = Mathf.Min(speedLevelsLinear.Length - 1, speedLevel + 1);
            Debug.Log($"[RobotVRController] 右抓握 -> 加速到等级 {speedLevel + 1}");
            SendCommandAsync($"SPEED {speedLevel}").Forget();
        }
        if (menuPressed && !prevMenu)
        {
            Debug.Log("[RobotVRController] 菜单键按下 -> 停止并断开");
            SendCommandAsync("STOP").Forget();
            Disconnect();
        }

        prevXButton = xButtonPressed;
        prevYButton = yButtonPressed;
        prevLeftGrip = leftGripPressed;
        prevRightGrip = rightGripPressed;
        prevMenu = menuPressed;
    }

    private void SendMovement()
    {
        float now = Time.time;
        if (now - lastSendTime < sendInterval)
            return;
        lastSendTime = now;

        if (rightTriggerPressed)
        {
            Debug.Log("[RobotVRController] 右扳机按下 -> 紧急停止");
            SendCommandAsync("STOP").Forget();
            return;
        }

        float lm = speedLevelsLinear[speedLevel] * linearScale;
        float vx = leftStick.y * lm;

        float am = speedLevelsAngular[speedLevel] * angularScale;
        float wz = -leftStick.x * am;
        float vy = -rightStick.x * lm;

        bool isMoving = Mathf.Abs(vx) > 0.001f || Mathf.Abs(vy) > 0.001f || Mathf.Abs(wz) > 0.001f;

        if (isMoving)
        {
            string cmd = $"MOVE {vx:F3} {vy:F3} {wz:F3}";
            if (cmd != lastDebugCommand)
            {
                Debug.Log($"[RobotVRController] 发送移动命令: ({vx:F2}, {vy:F2}, {wz:F2})  摇杆左({leftStick.x:F2},{leftStick.y:F2}) 右({rightStick.x:F2},{rightStick.y:F2})");
                lastDebugCommand = cmd;
            }
            SendCommandAsync(cmd).Forget();
        }
        else
        {
            if (lastDebugCommand != "")
            {
                Debug.Log("[RobotVRController] 摇杆归零 -> 停止");
                lastDebugCommand = "";
            }
            SendCommandAsync("MOVE 0 0 0").Forget();
        }
    }

    private Vector2 ApplyDeadZone(Vector2 input)
    {
        float mag = input.magnitude;
        if (mag < deadZone)
            return Vector2.zero;
        float normalized = (mag - deadZone) / (1f - deadZone);
        return input.normalized * Mathf.Min(normalized, 1f);
    }

    // ═══════════════════════════════════════════════════════
    //  UniTask 异步 TCP 通信
    // ═══════════════════════════════════════════════════════

    private async UniTask ConnectToServerAsync(CancellationToken ct)
    {
        if (isConnected) return;

        try
        {
            tcpClient = new TcpClient(AddressFamily.InterNetwork);
            await tcpClient.ConnectAsync(serverHost, serverPort);
            networkStream = tcpClient.GetStream();
            isConnected = true;

            Debug.Log($"[RobotVRController] 已连接到 {serverHost}:{serverPort}");

            // 启动接收循环（异步 IO，不占线程）
            await ReceiveLoopAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception e)
        {
            Debug.LogError($"[RobotVRController] 连接失败: {e.Message}");
            isConnected = false;
        }
    }

    public void Disconnect()
    {
        if (!isConnected && tcpClient == null) return;

        Debug.Log("[RobotVRController] 正在断开连接...");
        isConnected = false;

        if (networkStream != null)
        {
            networkStream.Close();
            networkStream = null;
        }
        if (tcpClient != null)
        {
            tcpClient.Close();
            tcpClient = null;
        }

        Debug.Log("[RobotVRController] 连接已断开");
    }

    private async UniTask ReceiveLoopAsync(CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        StringBuilder sb = new StringBuilder();

        while (!ct.IsCancellationRequested && isConnected && networkStream != null && networkStream.CanRead)
        {
            try
            {
                int bytesRead = await networkStream.ReadAsync(buffer, 0, buffer.Length, ct);
                if (bytesRead > 0)
                {
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, bytesRead));
                    string s = sb.ToString();
                    int idx;
                    while ((idx = s.IndexOf('\n')) >= 0)
                    {
                        string line = s.Substring(0, idx).Trim();
                        s = s.Substring(idx + 1);
                        if (!string.IsNullOrEmpty(line))
                        {
                            lock (responseLock)
                            {
                                responseQueue.Enqueue(line);
                            }
                        }
                    }
                    sb.Clear();
                    sb.Append(s);
                }
                else
                {
                    Debug.Log("[RobotVRController] 服务器连接关闭");
                    isConnected = false;
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                Debug.Log("[RobotVRController] 接收循环已取消");
                break;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[RobotVRController] 接收异常: {e.Message}");
                isConnected = false;
                break;
            }
        }
    }

    private async UniTask SendCommandAsync(string command)
    {
        if (!isConnected || networkStream == null)
        {
            Debug.LogWarning($"[RobotVRController] 未连接，丢弃命令: {command}");
            return;
        }

        try
        {
            byte[] data = Encoding.UTF8.GetBytes(command + "\n");
            await networkStream.WriteAsync(data, 0, data.Length);
            await networkStream.FlushAsync();
            Debug.Log($"[RobotVRController] >>> {command}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[RobotVRController] 发送失败: {command} -> {e.Message}");
            isConnected = false;
        }
    }
}
