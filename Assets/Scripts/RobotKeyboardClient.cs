using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

/// <summary>
/// Go2 机器人 Socket 键盘控制客户端 (Unity 版本)
/// 
/// 通过 TCP Socket 连接到 robot_socket_server.py，将键盘输入转为命令发送。
/// 
/// 用法:
///     1. 在 Python 端启动服务器: uv run python robot_socket_server.py
///     2. 将此脚本挂载到 Unity 场景中任意 GameObject
///     3. 在 Inspector 中设置 Server Host 和 Server Port
///     4. 运行场景，按键盘控制机器人
/// 
/// 键盘控制:
///     W/S      - 前进/后退
///     A/D      - 左转/右转
///     Q/E      - 左移/右移 (strafe)
///     [ ]      - 减速/加速 (5 档)
///     Space    - 紧急停止
///     1        - 站立
///     2        - 趴下
///     ESC      - 断开并退出
/// </summary>
public class RobotKeyboardClient : MonoBehaviour
{
    [Header("服务器连接")]
    public string serverHost = "127.0.0.1";
    public int serverPort = 9876;
    public float reconnectDelay = 3f;

    [Header("速度等级")]
    private readonly float[] speedLevelsLinear = { 0.2f, 0.4f, 0.6f, 0.9f, 1.2f };
    private readonly float[] speedLevelsAngular = { 0.3f, 0.6f, 0.9f, 1.3f, 1.8f };
    private const int DefaultLevel = 2;
    private const float IdleTimeout = 0.3f;

    // 连接状态
    private TcpClient tcpClient;
    private NetworkStream networkStream;
    private Thread receiveThread;
    private readonly Queue<string> responseQueue = new Queue<string>();
    private readonly object responseLock = new object();
    private volatile bool isConnected;
    private volatile bool running;
    private string statusText = "未连接";
    private string lastResponse = "";

    // 控制状态
    private int speedLevel = DefaultLevel;
    private float currentVx, currentVy, currentWz;
    private float lastMoveTime;
    private string activeKeysDisplay = "";

    // UI 滚动位置
    private Vector2 scrollPos;

    // 窗口
    private Rect windowRect = new Rect(20, 20, 420, 420);
    private bool showWindow = true;

    void Start()
    {
        running = true;
        ConnectToServer();
    }

    void OnDestroy()
    {
        running = false;
        Disconnect();
    }

    void Update()
    {
        // 处理收到的响应
        lock (responseLock)
        {
            while (responseQueue.Count > 0)
            {
                lastResponse = responseQueue.Dequeue();
            }
        }

        if (!isConnected)
        {
            statusText = "未连接";
            return;
        }

        // 读取键盘
        float linearMax = speedLevelsLinear[speedLevel];
        float angularMax = speedLevelsAngular[speedLevel];

        float lx = 0, ly = 0, az = 0;
        List<string> keysPressed = new List<string>();

        if (Input.GetKey(KeyCode.W)) { lx += linearMax; keysPressed.Add("W"); }
        if (Input.GetKey(KeyCode.S)) { lx -= linearMax; keysPressed.Add("S"); }
        if (Input.GetKey(KeyCode.A)) { az += angularMax; keysPressed.Add("A"); }
        if (Input.GetKey(KeyCode.D)) { az -= angularMax; keysPressed.Add("D"); }
        if (Input.GetKey(KeyCode.Q)) { ly += linearMax; keysPressed.Add("Q"); }
        if (Input.GetKey(KeyCode.E)) { ly -= linearMax; keysPressed.Add("E"); }

        // 归一化
        float maxLinear = Mathf.Max(Mathf.Abs(lx), Mathf.Abs(ly));
        if (maxLinear > linearMax)
        {
            float scale = linearMax / maxLinear;
            lx *= scale;
            ly *= scale;
        }

        activeKeysDisplay = string.Join(" + ", keysPressed);

        bool isMoving = Mathf.Abs(lx) > 0.001f || Mathf.Abs(ly) > 0.001f || Mathf.Abs(az) > 0.001f;
        bool isStop = Input.GetKey(KeyCode.Space);
        float now = Time.time;

        // 发送命令
        if (isMoving)
        {
            currentVx = lx; currentVy = ly; currentWz = az;
            lastMoveTime = now;
            SendCommandAsync($"MOVE {lx:F3} {ly:F3} {az:F3}");
            statusText = $"运动中 ({lx:F2}, {ly:F2}, {az:F2})";
        }
        else if (isStop)
        {
            currentVx = currentVy = currentWz = 0;
            lastMoveTime = 0;
            SendCommandAsync("STOP");
            statusText = "紧急停止!";
        }
        else
        {
            if (lastMoveTime > 0 && (now - lastMoveTime) < IdleTimeout)
            {
                SendCommandAsync($"MOVE {currentVx:F3} {currentVy:F3} {currentWz:F3}");
                statusText = $"续传中 ({currentVx:F2}, {currentVy:F2}, {currentWz:F2})";
            }
            else
            {
                currentVx = currentVy = currentWz = 0;
                SendCommandAsync("MOVE 0 0 0");
                statusText = "待命";
            }
        }

        // 功能键（按下时触发一次）
        if (Input.GetKeyDown(KeyCode.LeftBracket))
        {
            speedLevel = Mathf.Max(0, speedLevel - 1);
            SendCommandAsync($"SPEED {speedLevel}");
            statusText = $"减速 -> 等级 {speedLevel + 1}";
        }
        if (Input.GetKeyDown(KeyCode.RightBracket))
        {
            speedLevel = Mathf.Min(speedLevelsLinear.Length - 1, speedLevel + 1);
            SendCommandAsync($"SPEED {speedLevel}");
            statusText = $"加速 -> 等级 {speedLevel + 1}";
        }
        if (Input.GetKeyDown(KeyCode.Alpha1))
        {
            SendCommandAsync("STANDUP");
            statusText = "站立中...";
        }
        if (Input.GetKeyDown(KeyCode.Alpha2))
        {
            SendCommandAsync("LIEDOWN");
            statusText = "趴下中...";
        }
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            SendCommandAsync("QUIT");
            Disconnect();
            statusText = "已断开";
        }
    }

    void OnGUI()
    {
        if (!showWindow) return;

        windowRect = GUI.Window(0, windowRect, DrawWindow, "Go2 机器人键盘控制");
    }

    private void DrawWindow(int windowId)
    {
        GUI.DragWindow(new Rect(0, 0, windowRect.width, 20));

        GUILayout.Space(10);

        // 连接状态
        GUILayout.BeginHorizontal();
        GUILayout.Label("状态:", GUILayout.Width(60));
        if (isConnected)
            GUI.contentColor = Color.green;
        else
            GUI.contentColor = Color.red;
        GUILayout.Label(isConnected ? "已连接" : "断开");
        GUI.contentColor = Color.white;
        GUILayout.EndHorizontal();

        // 速度信息
        float lm = speedLevelsLinear[speedLevel];
        float am = speedLevelsAngular[speedLevel];
        GUILayout.Label($"速度等级: {speedLevel + 1} / {speedLevelsLinear.Length}  ({lm:F1} m/s, {am:F1} rad/s)");

        // 服务器
        GUILayout.Label($"服务器: {serverHost}:{serverPort}");

        GUILayout.Space(8);

        // 状态文本
        GUILayout.Label($"状态: {statusText}");
        GUILayout.Label($"当前值: Vx={currentVx:F2}  Vy={currentVy:F2}  Wz={currentWz:F2}");

        GUILayout.Space(4);

        // 按键显示
        GUILayout.Label($"按键: {activeKeysDisplay}");

        GUILayout.Space(4);

        // 摇杆可视化
        DrawJoypad(currentWz, currentVx, 80, "移动");

        GUILayout.Space(10);

        // 控制说明
        GUILayout.Label("--- 控制说明 ---");
        GUILayout.Label("W/S 前进/后退  A/D 左转/右转");
        GUILayout.Label("Q/E 左移/右移  [ ] 减速/加速");
        GUILayout.Label("Space 急停  1 站立  2 趴下  ESC 退出");

        GUILayout.Space(6);

        // 服务器响应
        if (!string.IsNullOrEmpty(lastResponse))
        {
            GUILayout.Label($"响应: {lastResponse}");
        }

        // 断开/重连按钮
        GUILayout.Space(8);
        GUILayout.BeginHorizontal();
        if (isConnected)
        {
            if (GUILayout.Button("断开"))
            {
                Disconnect();
            }
        }
        else
        {
            if (GUILayout.Button("重连"))
            {
                ConnectToServer();
            }
        }
        if (GUILayout.Button("隐藏"))
        {
            showWindow = false;
        }
        GUILayout.EndHorizontal();
    }

    private void DrawJoypad(float x, float y, float size, string label)
    {
        Rect rect = GUILayoutUtility.GetRect(size + 20, size + 20);
        float cx = rect.x + rect.width / 2;
        float cy = rect.y + rect.height / 2;
        float radius = size / 2;

        // 外圈
        DrawCircle(cx, cy, radius, Color.gray);
        // 内圈（死区）
        DrawCircle(cx, cy, radius * 0.15f, Color.gray);
        // 摇杆位置
        float px = cx + x * radius * 0.8f;
        float py = cy - y * radius * 0.8f;
        DrawCircle(px, py, 6, Color.cyan);
        // 标签
        GUI.Label(new Rect(cx - 15, cy + radius + 2, 50, 20), label);
    }

    private void DrawCircle(float cx, float cy, float radius, Color color)
    {
        Color old = GUI.color;
        GUI.color = color;
        DrawCircleInternal(cx, cy, radius);
        GUI.color = old;
    }

    private void DrawCircleInternal(float cx, float cy, float radius)
    {
        // 用线段近似绘制圆
        int segments = 24;
        Vector2 prev = new Vector2(cx + radius, cy);
        for (int i = 1; i <= segments; i++)
        {
            float angle = i * 2 * Mathf.PI / segments;
            Vector2 next = new Vector2(cx + radius * Mathf.Cos(angle), cy + radius * Mathf.Sin(angle));
            DrawLine(prev, next);
            prev = next;
        }
    }

    private void DrawLine(Vector2 from, Vector2 to)
    {
        // Unity IMGUI 没有直接画线的方法，用颜色块近似
        // 对于简单的 GUI 显示，画圆点即可
        GUI.Box(new Rect(to.x - 1, to.y - 1, 3, 3), "");
    }

    // ─── Socket 通信 ───────────────────────────────────

    public void ConnectToServer()
    {
        if (isConnected) return;

        try
        {
            tcpClient = new TcpClient();
            tcpClient.Connect(serverHost, serverPort);
            networkStream = tcpClient.GetStream();
            isConnected = true;
            statusText = "已连接";
            lastMoveTime = 0;
            currentVx = currentVy = currentWz = 0;

            // 启动接收线程
            receiveThread = new Thread(ReceiveLoop);
            receiveThread.IsBackground = true;
            receiveThread.Start();
        }
        catch (Exception e)
        {
            Debug.LogError($"连接失败: {e.Message}");
            statusText = $"连接失败: {e.Message}";
            isConnected = false;
        }
    }

    public void Disconnect()
    {
        isConnected = false;

        if (receiveThread != null && receiveThread.IsAlive)
        {
            receiveThread.Join(1000);
            receiveThread = null;
        }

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

        statusText = "已断开";
    }

    private void ReceiveLoop()
    {
        byte[] buffer = new byte[4096];
        StringBuilder sb = new StringBuilder();

        while (running && isConnected && networkStream != null && networkStream.CanRead)
        {
            try
            {
                int bytesRead = networkStream.Read(buffer, 0, buffer.Length);
                if (bytesRead > 0)
                {
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, bytesRead));

                    // 按行提取响应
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
                    // 连接关闭
                    isConnected = false;
                    break;
                }
            }
            catch (ThreadAbortException)
            {
                break;
            }
            catch (Exception)
            {
                isConnected = false;
                break;
            }
        }
    }

    private void SendCommandAsync(string command)
    {
        if (!isConnected || networkStream == null) return;

        try
        {
            byte[] data = Encoding.UTF8.GetBytes(command + "\n");
            networkStream.Write(data, 0, data.Length);
            networkStream.Flush();
        }
        catch (Exception e)
        {
            Debug.LogError($"发送失败: {e.Message}");
            isConnected = false;
        }
    }

    // ─── 公开方法（可供其他脚本调用） ─────────────────

    public void Move(float vx, float vy, float wz)
    {
        SendCommandAsync($"MOVE {vx:F3} {vy:F3} {wz:F3}");
    }

    public void Stop()
    {
        SendCommandAsync("STOP");
    }

    public void StandUp()
    {
        SendCommandAsync("STANDUP");
    }

    public void LieDown()
    {
        SendCommandAsync("LIEDOWN");
    }

    public void SetSpeed(int level)
    {
        speedLevel = Mathf.Clamp(level, 0, speedLevelsLinear.Length - 1);
        SendCommandAsync($"SPEED {speedLevel}");
    }
}
