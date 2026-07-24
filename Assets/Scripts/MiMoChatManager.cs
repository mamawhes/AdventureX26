using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Networking;

/// <summary>
/// 小米 MiMo 大语言模型对话管理器
/// 维护上下文历史，支持多轮对话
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

    [Header("Context")]
    [Tooltip("最多保留多少轮对话历史（超过时移除最旧的）")]
    public int maxHistoryTurns = 10;

    [Header("Events")]
    public UnityEvent<string> onChatResult;
    public UnityEvent<string> onChatError;
    public UnityEvent onChatStart;
    public UnityEvent onChatComplete;

    /// <summary>消息记录: 每轮两条 (user + assistant)</summary>
    private readonly List<ChatMessage> _messageHistory = new List<ChatMessage>();

    private bool _isRunning;
    private string _currentResponse = "";

    [Header("Vision")]
    [Tooltip("截取当前视野画面发送给大模型（分辨率，0=不开启）")]
    public int visionCaptureSize = 512;

    /// <summary>当前对话要附加的图像（label: 图片标记, base64: JPEG数据）</summary>
    private List<(string label, string base64)> _pendingImages;

    public bool IsRunning => _isRunning;
    public string CurrentResponse => _currentResponse;

    /// <summary>当前历史轮数</summary>
    public int HistoryTurns => _messageHistory.Count / 2;

    private string ApiKey => config != null ? config.apiKey : "";
    private string ApiBase => config != null ? config.apiBase : "";

    /// <summary>
    /// 清空对话历史
    /// </summary>
    public void ClearHistory()
    {
        _messageHistory.Clear();
        Debug.Log("[MiMo Chat] 对话历史已清空");
    }

    /// <summary>
    /// 发送对话请求（自动带入历史上下文）
    /// </summary>
    /// <param name="userMessage">用户消息文本</param>
    /// <param name="images">要附加的图片列表，每项 (标签, base64 JPEG数据)，为 null 或空时不发图片</param>
    public void Chat(string userMessage, List<(string label, string base64)> images = null, bool useSystemPrompt = true)
    {
        if (_isRunning)
        {
            Debug.LogWarning("[MiMo Chat] 正在请求中，请等待完成");
            return;
        }

        if (string.IsNullOrEmpty(ApiKey))
        {
            var errorMsg = "API Key 未设置，请在 MiMoConfig 中配置";
            Debug.LogError($"[MiMo Chat] {errorMsg}");
            onChatError?.Invoke(errorMsg);
            return;
        }

        if (string.IsNullOrEmpty(userMessage))
        {
            var errorMsg = "输入消息不能为空";
            Debug.LogError($"[MiMo Chat] {errorMsg}");
            onChatError?.Invoke(errorMsg);
            return;
        }

        _currentResponse = "";
        _isRunning = true;
        _pendingImages = images;

        // 记录用户消息到历史（仅文本）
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

    private System.Collections.IEnumerator SendChatRequest(bool useSystemPrompt)
    {
        var messagesBuilder = new StringBuilder();
        messagesBuilder.Append("[");

        // 1. System prompt
        if (useSystemPrompt && !string.IsNullOrEmpty(systemPrompt))
        {
            messagesBuilder.Append($@"
                {{
                    ""role"": ""system"",
                    ""content"": ""{EscapeJson(systemPrompt)}""
                }},");
        }

        // 2. 历史上下文（限制轮数）
        var startIdx = Math.Max(0, _messageHistory.Count - maxHistoryTurns * 2);
        var lastIdx = _messageHistory.Count - 1; // 最后一条是当前用户消息

        for (var i = startIdx; i < lastIdx; i++)
        {
            var msg = _messageHistory[i];
            messagesBuilder.Append($@"
                {{
                    ""role"": ""{msg.role}"",
                    ""content"": ""{EscapeJson(msg.content)}""
                }},");
        }

        // 3. 当前用户消息（可能有图片）
        var currentMsg = _messageHistory[lastIdx];
        if (_pendingImages != null && _pendingImages.Count > 0)
        {
            // 带图片的内容数组：文本 → 每张图前加标签文本 → 图片
            messagesBuilder.Append($@"
                {{
                    ""role"": ""user"",
                    ""content"": [
                        {{""type"": ""text"", ""text"": ""{EscapeJson(currentMsg.content)}""}}");

            foreach (var img in _pendingImages)
            {
                messagesBuilder.Append($@",
                        {{""type"": ""text"", ""text"": ""[{img.label}]""}},
                        {{""type"": ""image_url"", ""image_url"": {{""url"": ""data:image/jpeg;base64,{img.base64}""}}}}");
            }

            messagesBuilder.Append(@"
                    ]
                },");
            _pendingImages = null; // 使用后清除
        }
        else
        {
            messagesBuilder.Append($@"
                {{
                    ""role"": ""{currentMsg.role}"",
                    ""content"": ""{EscapeJson(currentMsg.content)}""
                }},");
        }

        // 去掉末尾的逗号并闭合数组
        if (messagesBuilder[messagesBuilder.Length - 1] == ',')
            messagesBuilder.Length--;
        messagesBuilder.Append("]");

        var requestBody = $@"{{
            ""model"": ""{model}"",
            ""messages"": {messagesBuilder}
        }}";

        using (var request = new UnityWebRequest($"{ApiBase}/chat/completions", "POST"))
        {
            var bodyRaw = Encoding.UTF8.GetBytes(requestBody);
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
                // 出错了，移除刚添加的用户消息
                if (_messageHistory.Count > 0 && _messageHistory[_messageHistory.Count - 1].role == "user")
                    _messageHistory.RemoveAt(_messageHistory.Count - 1);
                _isRunning = false;
                yield break;
            }

            var responseText = request.downloadHandler.text;
            Debug.Log($"[MiMo Chat] 收到响应: {(responseText.Length > 200 ? responseText.Substring(0, 200) + "..." : responseText)}");

            ParseResponse(responseText);
        }
    }

    private void ParseResponse(string json)
    {
        try
        {
            // 从 choices 中找 message.content
            var choicesIdx = json.IndexOf("\"choices\"", StringComparison.Ordinal);
            if (choicesIdx < 0)
            {
                onChatError?.Invoke("无法解析响应: 未找到 choices");
                _isRunning = false;
                return;
            }

            var msgIdx = json.IndexOf("\"message\"", choicesIdx, StringComparison.Ordinal);
            if (msgIdx < 0)
            {
                onChatError?.Invoke("无法解析响应: 未找到 message");
                _isRunning = false;
                return;
            }

            var contentKey = "\"content\":\"";
            var contentIdx = json.IndexOf(contentKey, msgIdx, StringComparison.Ordinal);
            if (contentIdx < 0)
            {
                onChatError?.Invoke("无法解析响应: 未找到 content");
                _isRunning = false;
                return;
            }

            // 正确处理转义引号: 从 content 开头找到第一个未转义的引号
            contentIdx += contentKey.Length;
            var endIdx = contentIdx;
            while (endIdx < json.Length)
            {
                endIdx = json.IndexOf('"', endIdx + 1);
                if (endIdx < 0) break;
                // 检查这个引号是否被转义
                if (endIdx > 0 && json[endIdx - 1] == '\\')
                {
                    // 检查是否是 \\"（转义的反斜杠 + 真实引号）
                    if (endIdx > 1 && json[endIdx - 2] == '\\')
                    {
                        // \\" 表示一个文字反斜杠后跟一个真实引号，这是 content 的结束
                        break;
                    }
                    // \" 是内容中的转义引号，继续找
                    continue;
                }
                break; // 未转义的引号 = content 结束
            }

            if (endIdx < 0 || endIdx <= contentIdx)
            {
                onChatError?.Invoke("无法解析响应: content 为空");
                _isRunning = false;
                return;
            }

            var rawContent = json.Substring(contentIdx, endIdx - contentIdx);
            _currentResponse = rawContent.Replace("\\n", "\n")
                                         .Replace("\\\"", "\"")
                                         .Replace("\\\\", "\\");

            Debug.Log($"[MiMo Chat] 回复: {(_currentResponse.Length > 200 ? _currentResponse.Substring(0, 200) + "..." : _currentResponse)}");

            // 记录助手回复到历史
            _messageHistory.Add(new ChatMessage { role = "assistant", content = _currentResponse });

            // 限制历史长度
            while (_messageHistory.Count > maxHistoryTurns * 2 + 2) // +2 保留至少完整一轮
            {
                _messageHistory.RemoveAt(0);
                _messageHistory.RemoveAt(0);
            }

            onChatResult?.Invoke(_currentResponse);
            onChatComplete?.Invoke();
        }
        catch (Exception e)
        {
            Debug.LogError($"[MiMo Chat] 解析响应失败: {e.Message}");
            onChatError?.Invoke($"解析响应失败: {e.Message}");
        }

        _isRunning = false;
    }

    private static string EscapeJson(string s)
    {
        return s.Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
    }

    /// <summary>
    /// 消息记录结构
    /// </summary>
    [Serializable]
    private class ChatMessage
    {
        public string role;
        public string content;
    }
}
