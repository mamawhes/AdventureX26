using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Networking;
using Cysharp.Threading.Tasks;

/// <summary>
/// 小米 MiMo 大语言模型对话管理器
/// 维护上下文历史，支持多轮对话 + Function Calling（调用 RobotSocketClient 控制机器狗）
/// 使用 Newtonsoft.Json 处理所有 JSON 序列化/反序列化。
/// API 参考: https://mimo.mi.com/docs/zh-CN/quick-start/usage-guide
/// </summary>
public class MiMoChatManager : MonoBehaviour
{
    [Header("MiMo Config")]
    [Tooltip("共享的 MiMo API 配置 (apiKey / apiBase)")]
    public MiMoConfig config;

    [Tooltip("对话模型: mimo-v2.5-pro / mimo-v2.5")]
    public string model = "mimo-v2.5-pro";

    [Tooltip("AI 角色设定 (System Prompt)")]
    [TextArea(3, 10)]
    public string systemPrompt = "你是一个有用的 AI 助手，请用中文简洁地回答问题。";

    [Header("Function Calling")]
    [Tooltip("启用 function calling，允许大模型调用 RobotSocketClient 控制机器狗")]
    public bool enableFunctionCalling = true;

    [Tooltip("单轮对话中最多允许几轮 tool call（防止无限循环）")]
    public int maxToolCallRounds = 5;

    [Header("Context")]
    [Tooltip("最多保留多少轮对话历史（超过时移除最旧的）")]
    public int maxHistoryTurns = 10;

    [Header("Events")]
    public UnityEvent<string> onChatResult;
    public UnityEvent<string> onChatError;
    public UnityEvent onChatStart;
    public UnityEvent onChatComplete;

    private readonly List<ChatMessage> _messageHistory = new List<ChatMessage>();
    private bool _isRunning;
    private string _currentResponse = "";
    private int _toolCallRounds;

    [Header("Move Control")]
    [Tooltip("机器狗移动持续时长（秒），模拟持续按住摇杆的效果")]
    public float moveDuration = 2f;

    [Header("Vision")]
    [Tooltip("截取当前视野画面发送给大模型（分辨率，0=不开启）")]
    public int visionCaptureSize = 512;

    private List<(string label, string base64)> _pendingImages;

    public bool IsRunning => _isRunning;
    public string CurrentResponse => _currentResponse;
    public int HistoryTurns => _messageHistory.Count / 2;

    private string ApiKey => config != null ? config.apiKey : "";
    private string ApiBase => config != null ? config.apiBase : "";

    public void ClearHistory()
    {
        _messageHistory.Clear();
        Debug.Log("[MiMo Chat] 对话历史已清空");
    }

    public void Chat(string userMessage, List<(string label, string base64)> images = null, bool useSystemPrompt = true)
    {
        if (_isRunning)
        {
            Debug.LogWarning("[MiMo Chat] 正在请求中，请等待完成");
            return;
        }
        if (string.IsNullOrEmpty(ApiKey))
        {
            var err = "API Key 未设置，请在 MiMoConfig 中配置";
            Debug.LogError($"[MiMo Chat] {err}");
            onChatError?.Invoke(err);
            return;
        }
        if (string.IsNullOrEmpty(userMessage))
        {
            var err = "输入消息不能为空";
            Debug.LogError($"[MiMo Chat] {err}");
            onChatError?.Invoke(err);
            return;
        }

        _currentResponse = "";
        _isRunning = true;
        _pendingImages = images;
        _toolCallRounds = 0;

        _messageHistory.Add(new ChatMessage { role = "user", content = userMessage });

        onChatStart?.Invoke();
        var imgDesc = "";
        if (images != null && images.Count > 0)
        {
            var labels = new List<string>();
            foreach (var img in images) labels.Add(img.label);
            imgDesc = $" + 图片({string.Join(", ", labels)})";
        }
        Debug.Log($"[MiMo Chat] 发送消息（历史 {_messageHistory.Count / 2} 轮）: {(userMessage.Length > 100 ? userMessage.Substring(0, 100) + "..." : userMessage)}{imgDesc}");

        StartCoroutine(SendChatRequest(useSystemPrompt));
    }

    // ═══════════════════════════════════════════════════════
    //  Tool Definitions (Newtonsoft)
    // ═══════════════════════════════════════════════════════

    private JArray BuildTools()
    {
        return new JArray(
            ToolDef("stand_up", "让机器狗站立起来"),
            ToolDef("lie_down", "让机器狗趴下"),
            ToolDef("balance_stand", "让机器狗平衡站立"),
            ToolDef("sit", "让机器狗坐下"),
            ToolDef("rise_sit", "让机器狗从坐姿站起"),
            ToolDef("recovery_stand", "让机器狗恢复站立"),
            ToolDef("hello", "让机器狗打招呼"),
            ToolDef("stretch", "让机器狗伸展身体"),
            ToolDef("dance", "让机器狗跳舞", new JObject { ["style"] = Prop("integer", "舞蹈风格，1 或 2，默认 1") }),
            ToolDef("handstand", "让机器狗倒立"),
            ToolDef("front_flip", "让机器狗前空翻"),
            ToolDef("wallow", "让机器狗倒地翻滚"),
            ToolDef("move", "让机器狗移动。vx: 前后 m/s, vy: 左右 m/s, wz: 旋转 rad/s",
                new JObject {
                    ["vx"] = Prop("number", "前后方向速度，正值前进"),
                    ["vy"] = Prop("number", "左右方向速度，正值左移"),
                    ["wz"] = Prop("number", "旋转角速度 rad/s")
                },
                new JArray("vx", "vy", "wz")),
            ToolDef("stop", "让机器狗紧急停止所有运动"),
            ToolDef("set_speed", "设置机器狗速度等级",
                new JObject { ["level"] = Prop("integer", "速度等级 0-4") },
                new JArray("level")),
            ToolDef("query_status", "查询机器狗当前状态"),
            ToolDef("pose", "让机器狗执行任意姿态",
                new JObject { ["name"] = Prop("string", "姿态名称") },
                new JArray("name"))
        );
    }

    private static JObject ToolDef(string name, string desc, JObject properties = null, JArray required = null)
    {
        var param = new JObject
        {
            ["type"] = "object",
            ["properties"] = properties ?? new JObject()
        };
        if (required != null)
            param["required"] = required;

        return new JObject
        {
            ["type"] = "function",
            ["function"] = new JObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = param
            }
        };
    }

    private static JObject Prop(string type, string desc) =>
        new JObject { ["type"] = type, ["description"] = desc };

    // ═══════════════════════════════════════════════════════
    //  Function Execution
    // ═══════════════════════════════════════════════════════

    private string ExecuteFunction(string name, string argumentsJson)
    {
        var result = "";
        try
        {
            switch (name)
            {
                case "stand_up":    RobotSocketClient.Instance.StandUp();          result = "机器狗已站立"; break;
                case "lie_down":    RobotSocketClient.Instance.LieDown();          result = "机器狗已趴下"; break;
                case "balance_stand": RobotSocketClient.Instance.BalanceStand();   result = "机器狗已平衡站立"; break;
                case "sit":         RobotSocketClient.Instance.Sit();              result = "机器狗已坐下"; break;
                case "rise_sit":    RobotSocketClient.Instance.RiseSit();          result = "机器狗已从坐姿站起"; break;
                case "recovery_stand": RobotSocketClient.Instance.RecoveryStand();  result = "机器狗已恢复站立"; break;
                case "hello":       RobotSocketClient.Instance.Hello();            result = "机器狗正在打招呼"; break;
                case "stretch":     RobotSocketClient.Instance.Stretch();          result = "机器狗正在伸展"; break;
                case "handstand":   RobotSocketClient.Instance.Handstand();        result = "机器狗正在倒立"; break;
                case "front_flip":  RobotSocketClient.Instance.FrontFlip();        result = "机器狗正在前空翻"; break;
                case "wallow":      RobotSocketClient.Instance.Wallow();           result = "机器狗正在倒地翻滚"; break;
                case "stop":        RobotSocketClient.Instance.Stop();             result = "机器狗已紧急停止"; break;
                case "query_status": RobotSocketClient.Instance.Status();          result = "正在查询机器狗状态"; break;
                case "set_speed":
                    var sp = ParseArgs(argumentsJson);
                    int lv = 2;
                    if (sp.TryGetValue("level", out var lvs) && int.TryParse(lvs, out var pl))
                        lv = Mathf.Clamp(pl, 0, 4);
                    RobotSocketClient.Instance.SetSpeed(lv);
                    result = $"机器狗速度等级已设为 {lv}";
                    break;
                case "dance":
                    var da = ParseArgs(argumentsJson);
                    int st = 1;
                    if (da.TryGetValue("style", out var ss) && int.TryParse(ss, out var ps))
                        st = Mathf.Clamp(ps, 1, 2);
                    RobotSocketClient.Instance.Dance(st);
                    result = $"机器狗正在跳舞（风格 {st}）";
                    break;
                case "move":
                    var ma = ParseArgs(argumentsJson);
                    float vx = 0, vy = 0, wz = 0;
                    if (ma.TryGetValue("vx", out var vs)) float.TryParse(vs, out vx);
                    if (ma.TryGetValue("vy", out var vyS)) float.TryParse(vyS, out vy);
                    if (ma.TryGetValue("wz", out var wzS)) float.TryParse(wzS, out wz);
                    MoveLoopAsync(vx, vy, wz).Forget();
                    result = $"机器狗正在移动 (vx={vx:F2}, vy={vy:F2}, wz={wz:F2})，持续 {moveDuration:F1} 秒";
                    break;
                case "pose":
                    var pa = ParseArgs(argumentsJson);
                    var pn = pa.TryGetValue("name", out var n) ? n : "";
                    if (!string.IsNullOrEmpty(pn))
                    {
                        RobotSocketClient.Instance.Pose(pn);
                        result = $"机器狗正在执行姿态: {pn}";
                    }
                    else result = "姿态名称不能为空";
                    break;
                default:
                    result = $"未知动作: {name}";
                    break;
            }
            Debug.Log($"[MiMo Chat] Function Call: {name} -> {result}");
        }
        catch (Exception e)
        {
            result = $"执行 {name} 失败: {e.Message}";
            Debug.LogError($"[MiMo Chat] Function Call 错误: {result}");
        }
        return result;
    }

    /// <summary>模拟摇杆持续控制：每帧发送 Move 指令，到达时长后自动 Stop</summary>
    private async UniTaskVoid MoveLoopAsync(float vx, float vy, float wz)
    {
        var elapsed = 0f;
        while (elapsed < moveDuration)
        {
            RobotSocketClient.Instance.Move(vx, vy, wz);
            await UniTask.Yield();
            elapsed += Time.deltaTime;
        }
        RobotSocketClient.Instance.RecoveryStand();
        Debug.Log($"[MiMo Chat] 移动结束，已恢复站立 (vx={vx:F2}, vy={vy:F2}, wz={wz:F2}, 持续 {moveDuration:F1}s)");
    }

    /// <summary>用 Newtonsoft 解析 arguments（兼容 string 和 object 两种格式）</summary>
    private static Dictionary<string, string> ParseArgs(string argumentsJson)
    {
        var dict = new Dictionary<string, string>();
        if (string.IsNullOrEmpty(argumentsJson) || argumentsJson == "{}") return dict;

        try
        {
            var token = JToken.Parse(argumentsJson);
            foreach (var prop in token.Children<JProperty>())
            {
                dict[prop.Name] = prop.Value.ToString();
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[MiMo Chat] 解析 arguments 失败: {e.Message}");
        }
        return dict;
    }

    // ═══════════════════════════════════════════════════════
    //  API Request (Newtonsoft)
    // ═══════════════════════════════════════════════════════

    private System.Collections.IEnumerator SendChatRequest(bool useSystemPrompt)
    {
        var messages = new JArray();

        // 1. System prompt
        if (useSystemPrompt && !string.IsNullOrEmpty(systemPrompt))
        {
            messages.Add(new JObject
            {
                ["role"] = "system",
                ["content"] = systemPrompt
            });
        }

        // 2. 历史上下文
        var startIdx = Math.Max(0, _messageHistory.Count - maxHistoryTurns * 2);
        var lastIdx = _messageHistory.Count - 1;

        for (var i = startIdx; i < lastIdx; i++)
        {
            var msg = _messageHistory[i];
            if (msg.role == "tool")
            {
                messages.Add(new JObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = msg.tool_call_id,
                    ["content"] = msg.content ?? ""
                });
            }
            else if (msg.tool_calls != null && msg.tool_calls.Count > 0)
            {
                var tcArr = new JArray();
                foreach (var tc in msg.tool_calls)
                {
                    tcArr.Add(new JObject
                    {
                        ["id"] = tc.id,
                        ["type"] = "function",
                        ["function"] = new JObject
                        {
                            ["name"] = tc.function.name,
                            ["arguments"] = tc.function.arguments ?? "{}"
                        }
                    });
                }
                messages.Add(new JObject
                {
                    ["role"] = "assistant",
                    ["content"] = null,
                    ["tool_calls"] = tcArr
                });
            }
            else
            {
                messages.Add(new JObject
                {
                    ["role"] = msg.role,
                    ["content"] = msg.content ?? ""
                });
            }
        }

        // 3. 当前用户消息（可能有图片）
        var currentMsg = _messageHistory[lastIdx];
        if (_pendingImages != null && _pendingImages.Count > 0)
        {
            var contentArr = new JArray();
            contentArr.Add(new JObject
            {
                ["type"] = "text",
                ["text"] = currentMsg.content
            });
            foreach (var img in _pendingImages)
            {
                contentArr.Add(new JObject
                {
                    ["type"] = "text",
                    ["text"] = $"[{img.label}]"
                });
                contentArr.Add(new JObject
                {
                    ["type"] = "image_url",
                    ["image_url"] = new JObject
                    {
                        ["url"] = $"data:image/jpeg;base64,{img.base64}"
                    }
                });
            }
            messages.Add(new JObject
            {
                ["role"] = "user",
                ["content"] = contentArr
            });
            _pendingImages = null;
        }
        else
        {
            messages.Add(new JObject
            {
                ["role"] = currentMsg.role,
                ["content"] = currentMsg.content ?? ""
            });
        }

        // 构建请求体
        var requestBody = new JObject
        {
            ["model"] = model,
            ["messages"] = messages
        };

        if (enableFunctionCalling)
        {
            requestBody["tools"] = BuildTools();
            requestBody["tool_choice"] = "auto";
        }

        var bodyJson = requestBody.ToString(Formatting.None);

        using (var request = new UnityWebRequest($"{ApiBase}/chat/completions", "POST"))
        {
            var bodyRaw = Encoding.UTF8.GetBytes(bodyJson);
            request.uploadHandler = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = new DownloadHandlerBuffer();
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Authorization", $"Bearer {ApiKey}");
            request.timeout = 60;

            yield return request.SendWebRequest();

            if (request.result != UnityWebRequest.Result.Success)
            {
                var errorMsg = $"HTTP 错误: {request.responseCode} - {request.error}";
                Debug.LogError($"[MiMo Chat] {errorMsg}");
                if (request.downloadHandler != null)
                    Debug.LogError($"[MiMo Chat] 响应: {request.downloadHandler.text}");
                onChatError?.Invoke(errorMsg);
                if (_messageHistory.Count > 0 && _messageHistory[_messageHistory.Count - 1].role == "user")
                    _messageHistory.RemoveAt(_messageHistory.Count - 1);
                _isRunning = false;
                yield break;
            }

            var responseText = request.downloadHandler.text;
            Debug.Log($"[MiMo Chat] 收到响应: {(responseText.Length > 200 ? responseText.Substring(0, 200) + "..." : responseText)}");

            yield return StartCoroutine(ParseResponse(responseText));
        }
    }

    // ═══════════════════════════════════════════════════════
    //  Response Parsing (Newtonsoft)
    // ═══════════════════════════════════════════════════════

    /// <summary>
    /// 解析响应。
    /// 注意：MiMo 不支持多轮 tool calling（github.com/XiaomiMiMo/MiMo/issues/44），
    /// 因此 tool_calls 后本地执行工具直接结束，不继续请求 LLM。
    /// </summary>
    private System.Collections.IEnumerator ParseResponse(string json)
    {
        JObject root;
        try
        {
            root = JObject.Parse(json);
        }
        catch (Exception e)
        {
            Debug.LogError($"[MiMo Chat] 无法解析响应 JSON: {e.Message}");
            onChatError?.Invoke($"无法解析响应: {e.Message}");
            _isRunning = false;
            yield break;
        }

        // 尝试获取 tool_calls
        var firstChoice = root["choices"]?[0];
        var message = firstChoice?["message"];
        var toolCalls = message?["tool_calls"] as JArray;

        if (toolCalls != null && toolCalls.Count > 0)
        {
            // ── 有 tool_calls：本地执行 ──
            _toolCallRounds++;
            if (_toolCallRounds > maxToolCallRounds)
            {
                Debug.LogWarning($"[MiMo Chat] tool call 轮数超过上限 {maxToolCallRounds}");
                onChatError?.Invoke($"工具调用次数超过限制（{maxToolCallRounds}）");
                _isRunning = false;
                yield break;
            }

            var results = new List<string>();
            foreach (var tc in toolCalls)
            {
                var func = tc["function"];
                if (func == null)
                {
                    Debug.LogWarning($"[MiMo Chat] tool_call 缺少 function: {tc}");
                    continue;
                }

                var funcName = func["name"]?.Value<string>();
                if (string.IsNullOrEmpty(funcName)) continue;

                // arguments 可能是 string 或 object，统一转为 JSON 字符串
                var argsToken = func["arguments"];
                var argsJson = "{}";
                if (argsToken != null)
                {
                    argsJson = argsToken.Type == JTokenType.String
                        ? argsToken.Value<string>()
                        : argsToken.ToString(Formatting.None);
                }

                var funcResult = ExecuteFunction(funcName, argsJson);
                results.Add(funcResult);
                Debug.Log($"[MiMo Chat] Tool Call: {tc["id"]} -> {funcName}({argsJson}) => {funcResult}");
            }

            if (results.Count == 0)
            {
                onChatError?.Invoke("tool_calls 中没有可执行的有效函数");
                _isRunning = false;
                yield break;
            }

            _currentResponse = results.Count == 1 ? results[0] : "已执行以下操作：\n" + string.Join("\n", results);
            _messageHistory.Add(new ChatMessage { role = "assistant", content = _currentResponse });
            TrimHistory();

            Debug.Log($"[MiMo Chat] Tool 执行完成: {_currentResponse}");
            onChatResult?.Invoke(_currentResponse);
            onChatComplete?.Invoke();
            _isRunning = false;
        }
        else
        {
            // ── 普通文本回复 ──
            var content = message?["content"]?.Value<string>();
            if (string.IsNullOrEmpty(content))
            {
                onChatError?.Invoke("无法解析响应: content 为空");
                _isRunning = false;
                yield break;
            }

            _currentResponse = content;
            Debug.Log($"[MiMo Chat] 回复: {(_currentResponse.Length > 200 ? _currentResponse.Substring(0, 200) + "..." : _currentResponse)}");

            _messageHistory.Add(new ChatMessage { role = "assistant", content = _currentResponse });
            TrimHistory();

            onChatResult?.Invoke(_currentResponse);
            onChatComplete?.Invoke();
            _isRunning = false;
        }
    }

    private void TrimHistory()
    {
        while (_messageHistory.Count > maxHistoryTurns * 2 + 4)
        {
            _messageHistory.RemoveAt(0);
            _messageHistory.RemoveAt(0);
        }
    }

    // ═══════════════════════════════════════════════════════
    //  数据结构（仅本地使用，无需 [Serializable]）
    // ═══════════════════════════════════════════════════════

    private class ChatMessage
    {
        public string role;
        public string content;
        public string tool_call_id;
        public List<ToolCallItem> tool_calls;
    }

    private class ToolCallItem
    {
        public string id;
        public string type;
        public FunctionCallItem function;
    }

    private class FunctionCallItem
    {
        public string name;
        public string arguments;
    }
}
