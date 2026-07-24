using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Networking;

/// <summary>
/// 小米 MiMo TTS 语音合成管理器
/// 支持流式播放：边接收音频边播放，大幅降低首音延迟
/// </summary>
public class MiMoTTSManager : MonoBehaviour
{
    [Header("MiMo Config")]
    [Tooltip("共享的 MiMo API 配置")]
    public MiMoConfig config;

    [Tooltip("合成模型: mimo-v2.5-tts")]
    public string model = "mimo-v2.5-tts";

    [Header("Voice Settings")]
    [Tooltip("预置音色: 冰糖/茉莉/苏打/白桦/Mia/Chloe/Milo/Dean")]
    public string voice = "冰糖";

    [Header("Streaming")]
    [Tooltip("启用流式播放，边接收边播放")]
    public bool useStreaming = true;

    [Tooltip("缓冲多少秒后开始播放（越大越流畅，但首音延迟增加）")]
    public float bufferSeconds = 1.0f;

    [Header("Audio Output")]
    [Tooltip("播放合成音频的 AudioSource")]
    public AudioSource audioSource;

    [Header("Events")]
    public UnityEvent<AudioClip> onTtsResult;
    public UnityEvent<string> onTtsError;
    public UnityEvent onTtsStart;
    public UnityEvent onTtsComplete;

    private bool _isRunning;
    private int _pcmSampleRate = 24000;
    private const int PCM_CHANNELS = 1;
    private const int MAX_STREAM_SECONDS = 120;

    // 流式数据缓冲
    private List<float> _sampleBuffer;
    private int _totalStreamedSamples;
    private int _readPosition;              // PCMReaderCallback 读取位置
    private AudioClip _streamClip;
    private readonly object _bufferLock = new object();

    /// <summary>是否正在合成中</summary>
    public bool IsRunning => _isRunning;

    private string ApiKey => config != null ? config.apiKey : "";
    private string ApiBase => config != null ? config.apiBase : "";

    private void Start()
    {
        if (config == null || string.IsNullOrEmpty(config.apiKey))
            Debug.LogWarning("[MiMo TTS] 请在 Inspector 中设置 MiMoConfig");

        if (audioSource == null)
        {
            audioSource = GetComponent<AudioSource>();
            if (audioSource == null)
            {
                audioSource = gameObject.AddComponent<AudioSource>();
            }
        }
    }

    public void StartTts(string text, string styleInstruction = "")
    {
        if (_isRunning)
        {
            Debug.LogWarning("[MiMo TTS] 正在合成中");
            return;
        }

        if (string.IsNullOrEmpty(ApiKey))
        {
            onTtsError?.Invoke("API Key 未设置，请在 MiMoConfig 中配置");
            return;
        }

        if (string.IsNullOrEmpty(text))
        {
            onTtsError?.Invoke("合成文本不能为空");
            return;
        }

        // 停止当前播放
        if (audioSource != null && audioSource.isPlaying)
            audioSource.Stop();

        _sampleBuffer = new List<float>(_pcmSampleRate * 30); // 预分配 30s
        _totalStreamedSamples = 0;
        _isRunning = true;

        onTtsStart?.Invoke();
        Debug.Log($"[MiMo TTS] 开始合成{(useStreaming ? "（流式）" : "")}...");

        StartCoroutine(SendTtsRequest(text, styleInstruction));
    }

    private IEnumerator SendTtsRequest(string text, string styleInstruction)
    {
        var messagesBuilder = new StringBuilder();
        messagesBuilder.Append("[");

        if (!string.IsNullOrEmpty(styleInstruction))
        {
            messagesBuilder.Append($@"
                {{
                    ""role"": ""user"",
                    ""content"": ""{EscapeJson(styleInstruction)}""
                }},");
        }

        messagesBuilder.Append($@"
                {{
                    ""role"": ""assistant"",
                    ""content"": ""{EscapeJson(text)}""
                }}
            ]");

        string requestBody;
        if (useStreaming)
        {
            requestBody = $@"{{
                ""model"": ""{model}"",
                ""messages"": {messagesBuilder},
                ""audio"": {{
                    ""format"": ""pcm16"",
                    ""voice"": ""{voice}""
                }},
                ""stream"": true
            }}";

            yield return SendStreamingRequest(requestBody);
        }
        else
        {
            requestBody = $@"{{
                ""model"": ""{model}"",
                ""messages"": {messagesBuilder},
                ""audio"": {{
                    ""format"": ""wav"",
                    ""voice"": ""{voice}""
                }}
            }}";

            yield return SendNonStreamingRequest(requestBody);
        }
    }

    #region 非流式（原有逻辑）

    private IEnumerator SendNonStreamingRequest(string requestBody)
    {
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
                onTtsError?.Invoke($"HTTP 错误: {request.responseCode} - {request.error}");
                _isRunning = false;
                yield break;
            }

            yield return ParseNonStreamingResponse(request.downloadHandler.text);
        }
    }

    private IEnumerator ParseNonStreamingResponse(string json)
    {
        try
        {
            var audioData = ExtractAudioData(json);
            if (string.IsNullOrEmpty(audioData))
            {
                onTtsError?.Invoke("未从响应中解析到音频数据");
                _isRunning = false;
                yield break;
            }

            var audioBytes = Convert.FromBase64String(audioData);
            var clip = LoadWavToAudioClip(audioBytes);

            if (clip == null)
            {
                onTtsError?.Invoke("音频数据转换失败");
                _isRunning = false;
                yield break;
            }

            if (audioSource != null)
            {
                audioSource.clip = clip;
                audioSource.Play();
            }

            onTtsResult?.Invoke(clip);
            onTtsComplete?.Invoke();
            Debug.Log($"[MiMo TTS] 合成完成，音频长度: {clip.length:F2}s");
        }
        catch (Exception e)
        {
            Debug.LogError($"[MiMo TTS] 解析音频失败: {e.Message}");
            onTtsError?.Invoke("解析音频失败");
        }

        _isRunning = false;
    }

    #endregion

    #region 流式 (DownloadHandlerScript)

    /// <summary>
    /// 自定义 DownloadHandler 实时解析 SSE 数据
    /// </summary>
    private class TtsStreamHandler : DownloadHandlerScript
    {
        private string _sseBuffer = "";

        public List<string> audioChunks = new List<string>();
        public bool receivedDone;

        public TtsStreamHandler() : base(new byte[32768]) { }

        protected override bool ReceiveData(byte[] data, int dataLength)
        {
            var chunk = Encoding.UTF8.GetString(data, 0, dataLength);
            _sseBuffer += chunk;

            // 解析所有完整的 SSE 事件 (\n\n 分隔)
            while (true)
            {
                var sepIdx = _sseBuffer.IndexOf("\n\n", StringComparison.Ordinal);
                if (sepIdx < 0) break;

                var eventBlock = _sseBuffer.Substring(0, sepIdx);
                _sseBuffer = _sseBuffer.Substring(sepIdx + 2);

                foreach (var line in eventBlock.Split('\n'))
                {
                    var trimmed = line.TrimStart();
                    if (!trimmed.StartsWith("data: ", StringComparison.Ordinal)) continue;

                    var content = trimmed.Substring(6).Trim();
                    if (content == "[DONE]")
                        receivedDone = true;
                    else
                        lock (audioChunks) { audioChunks.Add(content); }
                }
            }

            return true;
        }

        protected override void CompleteContent()
        {
            // 处理尾部数据（没有 \n\n 结尾的情况）
            if (!string.IsNullOrEmpty(_sseBuffer.Trim()))
            {
                foreach (var line in _sseBuffer.Split('\n'))
                {
                    var trimmed = line.TrimStart();
                    if (!trimmed.StartsWith("data: ", StringComparison.Ordinal)) continue;

                    var content = trimmed.Substring(6).Trim();
                    if (content == "[DONE]")
                        receivedDone = true;
                    else
                        lock (audioChunks) { audioChunks.Add(content); }
                }
            }
            receivedDone = true;
        }

        public List<string> DrainAudioChunks()
        {
            lock (audioChunks)
            {
                if (audioChunks.Count == 0) return null;
                var result = new List<string>(audioChunks);
                audioChunks.Clear();
                return result;
            }
        }
    }

    private IEnumerator SendStreamingRequest(string requestBody)
    {
        var handler = new TtsStreamHandler();

        using (var request = new UnityWebRequest($"{ApiBase}/chat/completions", "POST"))
        {
            var bodyRaw = Encoding.UTF8.GetBytes(requestBody);
            request.uploadHandler = new UploadHandlerRaw(bodyRaw);
            request.downloadHandler = handler;
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Accept", "text/event-stream");
            request.SetRequestHeader("Authorization", $"Bearer {ApiKey}");
            request.timeout = 60;

            var asyncOp = request.SendWebRequest();
            var hasStartedPlayback = false;

            // 每帧轮询：处理已到达的音频块，等待更多数据
            while (!asyncOp.isDone)
            {
                ProcessStreamingChunks(handler, ref hasStartedPlayback);
                yield return null;
            }

            // 下载完成，处理剩余数据
            ProcessStreamingChunks(handler, ref hasStartedPlayback);

            if (request.result != UnityWebRequest.Result.Success)
            {
                var errorMsg = $"HTTP 错误: {request.responseCode} - {request.error}";
                Debug.LogError($"[MiMo TTS] {errorMsg}");
                onTtsError?.Invoke(errorMsg);
                _isRunning = false;
                yield break;
            }

            // 完成流式播放
            FinishStreamingPlayback();
        }
    }

    private void ProcessStreamingChunks(TtsStreamHandler handler, ref bool hasStartedPlayback)
    {
        var chunks = handler.DrainAudioChunks();
        if (chunks == null) return;

        foreach (var json in chunks)
        {
            try
            {
                var audioData = ExtractStreamingAudioData(json);
                if (string.IsNullOrEmpty(audioData)) continue;

                var pcmBytes = Convert.FromBase64String(audioData);
                AppendPcm16Samples(pcmBytes);

                // 缓冲足够后开始播放
                if (!hasStartedPlayback && _totalStreamedSamples >= _pcmSampleRate * bufferSeconds)
                {
                    hasStartedPlayback = true;
                    StartStreamingPlayback();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[MiMo TTS] 跳过解析失败的音频块: {e.Message}");
            }
        }
    }

    /// <summary>从流式 JSON 中提取 audio.data (base64 PCM16)</summary>
    /// <remarks>响应格式: "audio":{"id":"xxx","data":"BASE64..."}</remarks>
    private static string ExtractStreamingAudioData(string json)
    {
        // 先找到 "audio" 字段位置
        var audioIdx = json.IndexOf("\"audio\"", StringComparison.Ordinal);
        if (audioIdx < 0) return null;

        // 从 audio 对象内找 "data":"（前面可能有 id 字段）
        var dataKey = "\"data\":\"";
        var dataIdx = json.IndexOf(dataKey, audioIdx, StringComparison.Ordinal);
        if (dataIdx < 0) return null;

        dataIdx += dataKey.Length;
        var endIdx = json.IndexOf('"', dataIdx);
        if (endIdx < 0 || endIdx <= dataIdx) return null;

        return json.Substring(dataIdx, endIdx - dataIdx);
    }

    /// <summary>开始流式播放（PCMReaderCallback，永不切换 clip）</summary>
    private void StartStreamingPlayback()
    {
        _readPosition = 0;
        var totalCapacity = _pcmSampleRate * MAX_STREAM_SECONDS; // 最大 120s

        lock (_bufferLock)
        {
            _streamClip = AudioClip.Create("TTS_Stream", totalCapacity, PCM_CHANNELS, _pcmSampleRate, true, OnTtsPcmRead);
        }

        if (audioSource != null)
        {
            audioSource.clip = _streamClip;
            audioSource.Play();
            Debug.Log($"[MiMo TTS] 开始流式播放，已缓冲 {_totalStreamedSamples / (float)_pcmSampleRate:F2}s");
        }
    }

    /// <summary>PCMReaderCallback — 音频线程回调，实时从缓冲读取数据</summary>
    private void OnTtsPcmRead(float[] data)
    {
        lock (_bufferLock)
        {
            for (var i = 0; i < data.Length; i++)
            {
                if (_readPosition < _sampleBuffer.Count)
                    data[i] = _sampleBuffer[_readPosition++];
                else
                    data[i] = 0f; // 缓冲还没到，填静音
            }
        }
    }

    /// <summary>追加 PCM16 数据到缓冲（主线程调用）</summary>
    private void AppendPcm16Samples(byte[] pcmBytes)
    {
        var sampleCount = pcmBytes.Length / 2;
        lock (_bufferLock)
        {
            for (var i = 0; i < sampleCount; i++)
            {
                var sample = BitConverter.ToInt16(pcmBytes, i * 2);
                _sampleBuffer.Add(sample / 32768f);
            }
        }
        _totalStreamedSamples += sampleCount;
    }

    /// <summary>流式接收完成</summary>
    private void FinishStreamingPlayback()
    {
        if (_sampleBuffer == null || _sampleBuffer.Count == 0)
        {
            if (!_isRunning) return;
            onTtsError?.Invoke("未接收到音频数据");
            _isRunning = false;
            return;
        }

        // 不需要切换 clip，PCMReaderCallback 会持续从缓冲读取
        onTtsResult?.Invoke(_streamClip);
        onTtsComplete?.Invoke();

        lock (_bufferLock)
        {
            Debug.Log($"[MiMo TTS] 流式接收完成，总音频: {_sampleBuffer.Count / (float)_pcmSampleRate:F2}s");
        }
        _isRunning = false;
    }

    #endregion

    #region 工具方法

    private static string ExtractAudioData(string json)
    {
        var audioIdx = json.IndexOf("\"audio\"", StringComparison.Ordinal);
        if (audioIdx < 0) return null;

        var dataKey = "\"data\":\"";
        var dataIdx = json.IndexOf(dataKey, audioIdx, StringComparison.Ordinal);
        if (dataIdx < 0) return null;

        dataIdx += dataKey.Length;
        var endIdx = json.IndexOf('"', dataIdx);
        if (endIdx < 0 || endIdx <= dataIdx) return null;

        return json.Substring(dataIdx, endIdx - dataIdx);
    }

    private static AudioClip LoadWavToAudioClip(byte[] wavBytes)
    {
        using (var stream = new MemoryStream(wavBytes))
        using (var reader = new BinaryReader(stream))
        {
            var riff = new string(reader.ReadChars(4));
            if (riff != "RIFF") return null;

            reader.ReadInt32();
            var wave = new string(reader.ReadChars(4));
            if (wave != "WAVE") return null;

            var fmtId = new string(reader.ReadChars(4));
            if (fmtId != "fmt ") return null;

            var fmtSize = reader.ReadInt32();
            var audioFmt = reader.ReadInt16();
            var channels = reader.ReadInt16();
            var sampleRate = reader.ReadInt32();
            reader.ReadInt32();
            reader.ReadInt16();
            var bitsPerSample = reader.ReadInt16();

            if (fmtSize > 16)
                reader.ReadBytes(fmtSize - 16);

            var dataId = new string(reader.ReadChars(4));
            var dataSize = reader.ReadInt32();
            if (dataId != "data")
            {
                while (dataId != "data" && stream.Position < stream.Length)
                {
                    reader.ReadBytes(dataSize);
                    if (stream.Position >= stream.Length) break;
                    dataId = new string(reader.ReadChars(4));
                    if (stream.Position >= stream.Length) break;
                    dataSize = reader.ReadInt32();
                }
            }

            var dataBytes = reader.ReadBytes(dataSize);
            var sampleCount = dataSize / (bitsPerSample / 8);
            var samples = new float[sampleCount];

            if (bitsPerSample == 16)
            {
                for (var i = 0; i < sampleCount; i++)
                {
                    var sample = BitConverter.ToInt16(dataBytes, i * 2);
                    samples[i] = sample / 32768f;
                }
            }
            else if (bitsPerSample == 8)
            {
                for (var i = 0; i < sampleCount; i++)
                    samples[i] = (dataBytes[i] - 128) / 128f;
            }
            else
            {
                return null;
            }

            var clip = AudioClip.Create("TTS_Audio", samples.Length, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }
    }

    private static string EscapeJson(string s)
    {
        return s.Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t");
    }

    #endregion
}
