using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

/// <summary>
/// 机器人 TCP Socket 客户端单例
///
/// 管理与 robot_socket_server.py 的连接，提供异步命令发送和响应接收。
/// 使用 Unity 单例模式 + DontDestroyOnLoad，全局唯一实例。
///
/// 用法:
///     RobotSocketClient.Instance.StandUp();
///     RobotSocketClient.Instance.Move(0.5f, 0, 0);
///     RobotSocketClient.Instance.Disconnect();
/// </summary>
public class RobotSocketClient : MonoBehaviour
{
    // ─── 单例 ─────────────────────────────────────────────
    private static RobotSocketClient _instance;

    public static RobotSocketClient Instance
    {
        get
        {
            if (_instance == null)
            {
                var go = new GameObject(nameof(RobotSocketClient));
                _instance = go.AddComponent<RobotSocketClient>();
                DontDestroyOnLoad(go);
            }
            return _instance;
        }
    }

    [Header("服务器连接")]
    public string serverHost = "127.0.0.1";
    public int serverPort = 9876;

    [Header("重连")]
    [Tooltip("连接失败后自动重试间隔（秒），0 表示不重试")]
    public float reconnectInterval = 3f;

    // ─── TCP 连接 ────────────────────────────────────────
    private TcpClient tcpClient;
    private NetworkStream networkStream;
    private CancellationTokenSource cts;
    private readonly Queue<string> responseQueue = new Queue<string>();
    private readonly object responseLock = new object();
    private volatile bool isConnected;

    public bool IsConnected => isConnected;

    // ─── 生命周期 ─────────────────────────────────────────

    void Awake()
    {
        if (_instance != null && _instance != this)
        {
            Destroy(gameObject);
            return;
        }

        _instance = this;
        DontDestroyOnLoad(gameObject);
    }

    void Start()
    {
        cts = new CancellationTokenSource();
        Debug.Log($"[RobotSocketClient] 启动，目标服务器 {serverHost}:{serverPort}");
        ConnectLoopAsync(cts.Token).Forget();
    }

    void OnDestroy()
    {
        DisconnectInternal();
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
    }

    void Update()
    {
        // 主线程上输出接收到的响应
        lock (responseLock)
        {
            while (responseQueue.Count > 0)
            {
                string resp = responseQueue.Dequeue();
                Debug.Log($"[RobotSocketClient] 服务器响应: {resp}");
            }
        }
    }

    // ═══════════════════════════════════════════════════════
    //  连接管理
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// 循环尝试连接（启动时调用），连接断开后自动重试。
    /// </summary>
    private async UniTask ConnectLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await ConnectToServerAsync(ct);

            if (isConnected)
            {
                // 连接成功后进入接收循环，断开后自动重试
                await ReceiveLoopAsync(ct);
            }

            if (ct.IsCancellationRequested)
                break;

            if (reconnectInterval > 0f)
            {
                Debug.Log($"[RobotSocketClient] {reconnectInterval} 秒后重试...");
                await UniTask.Delay(TimeSpan.FromSeconds(reconnectInterval), cancellationToken: ct);
            }
            else
            {
                break;
            }
        }
    }

    private async UniTask ConnectToServerAsync(CancellationToken ct)
    {
        if (isConnected) return;

        try
        {
            tcpClient = new TcpClient(AddressFamily.InterNetwork);
            await tcpClient.ConnectAsync(serverHost, serverPort);
            networkStream = tcpClient.GetStream();
            isConnected = true;

            Debug.Log($"[RobotSocketClient] 已连接到 {serverHost}:{serverPort}");
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[RobotSocketClient] 连接失败: {e.Message}");
            isConnected = false;
        }
    }

    /// <summary>
    /// 断开当前连接（供外部调用，如手柄断开按钮）。
    /// </summary>
    public void Disconnect()
    {
        DisconnectInternal();
    }

    private void DisconnectInternal()
    {
        if (!isConnected && tcpClient == null) return;

        Debug.Log("[RobotSocketClient] 正在断开连接...");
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

        Debug.Log("[RobotSocketClient] 连接已断开");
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
                    Debug.Log("[RobotSocketClient] 服务器连接关闭");
                    isConnected = false;
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                Debug.Log("[RobotSocketClient] 接收循环已取消");
                break;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[RobotSocketClient] 接收异常: {e.Message}");
                isConnected = false;
                break;
            }
        }
    }

    // ═══════════════════════════════════════════════════════
    //  发送命令
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// 发送命令到服务器。
    /// </summary>
    public async UniTask SendCommandAsync(string command)
    {
        if (!isConnected || networkStream == null)
        {
            Debug.LogWarning($"[RobotSocketClient] 未连接，丢弃命令: {command}");
            return;
        }

        try
        {
            byte[] data = Encoding.UTF8.GetBytes(command + "\n");
            await networkStream.WriteAsync(data, 0, data.Length);
            await networkStream.FlushAsync();
            Debug.Log($"[RobotSocketClient] >>> {command}");
        }
        catch (Exception e)
        {
            Debug.LogError($"[RobotSocketClient] 发送失败: {command} -> {e.Message}");
            isConnected = false;
        }
    }

    // ═══════════════════════════════════════════════════════
    //  机器人动作封装
    // ═══════════════════════════════════════════════════════

    /// <summary>站立</summary>
    public void StandUp() { SendCommandAsync("STANDUP").Forget(); }

    /// <summary>趴下</summary>
    public void LieDown() { SendCommandAsync("LIEDOWN").Forget(); }

    /// <summary>平衡站立</summary>
    public void BalanceStand() { SendCommandAsync("BALANCE_STAND").Forget(); }

    /// <summary>坐下</summary>
    public void Sit() { SendCommandAsync("SIT").Forget(); }

    /// <summary>从坐姿站起</summary>
    public void RiseSit() { SendCommandAsync("RISE_SIT").Forget(); }

    /// <summary>恢复站立</summary>
    public void RecoveryStand() { SendCommandAsync("RECOVERY_STAND").Forget(); }

    /// <summary>打招呼</summary>
    public void Hello() { SendCommandAsync("HELLO").Forget(); }

    /// <summary>伸展</summary>
    public void Stretch() { SendCommandAsync("STRETCH").Forget(); }

    /// <summary>跳舞</summary>
    /// <param name="style">风格 1 或 2</param>
    public void Dance(int style = 1) { SendCommandAsync($"DANCE {style}").Forget(); }

    /// <summary>倒立</summary>
    public void Handstand() { SendCommandAsync("HANDSTAND").Forget(); }

    /// <summary>前空翻</summary>
    public void FrontFlip() { SendCommandAsync("FRONT_FLIP").Forget(); }

    /// <summary>倒地翻滚</summary>
    public void Wallow() { SendCommandAsync("WALLOW").Forget(); }

    /// <summary>移动 (vx: 前后 m/s, vy: 左右 m/s, wz: 旋转 rad/s)</summary>
    public void Move(float vx, float vy, float wz) { SendCommandAsync($"MOVE {vx:F3} {vy:F3} {wz:F3}").Forget(); }

    /// <summary>紧急停止</summary>
    public void Stop() { SendCommandAsync("STOP").Forget(); }

    /// <summary>设置速度等级 (0-4)</summary>
    public void SetSpeed(int level) { SendCommandAsync($"SPEED {level}").Forget(); }

    /// <summary>查询状态</summary>
    public void Status() { SendCommandAsync("STATUS").Forget(); }

    /// <summary>执行任意姿态（名称见服务端 HELP）</summary>
    public void Pose(string name) { SendCommandAsync($"POSE {name}").Forget(); }
}
