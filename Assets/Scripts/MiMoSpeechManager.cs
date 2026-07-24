using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.Networking;

/// <summary>
/// 小米 MiMo ASR 语音识别管理器
/// 使用 mimo-v2.5-asr 模型，通过 REST API 进行语音识别
/// API 文档: https://mimo.mi.com/docs/zh-CN/quick-start/usage-guide/audio/Speech-Recognition
/// </summary>
public class MiMoSpeechManager : MonoBehaviour
{
    [Header("MiMo Config")]
    [Tooltip("共享的 MiMo API 配置 (apiKey / apiBase)")]
    public MiMoConfig config;

    [Tooltip("识别模型")]
    public string model = "mimo-v2.5-asr";

    [Header("ASR Settings")]
    [Tooltip("语种: auto / zh / en")]
    public string language = "zh";

    [Header("Audio Settings")]
    [Tooltip("录音采样率")]
    public int sampleRate = 16000;

    [Tooltip("音频通道数")]
    public int channels = 1;

    [Header("VAD (Voice Activity Detection)")]
    [Tooltip("启用语音活动检测，说话完毕后自动停止录音")]
    public bool enableVAD = true;

    [Tooltip("静音阈值（RMS 能量），值越小越敏感")]
    public float vadSilenceThreshold = 0.005f;

    [Tooltip("检测到静音后等待多久停止录音（秒）")]
    public float vadSilenceTimeout = 1.2f;

    [Tooltip("最长录音时间（秒），超时自动停止")]
    public int vadMaxDuration = 30;

    [Header("Events")]
    public UnityEvent<string> onAsrResult;
    public UnityEvent<string> onAsrFinalResult;
    public UnityEvent<string> onError;

    private bool _isRunning;
    private string _currentResult = "";
    private AudioClip _recordingClip;
    private Coroutine _vadCoroutine;
    private int _recordingStartSample;
    private const int HEADER_SIZE = 44;

    /// <summary>是否正在录音识别中</summary>
    public bool IsRunning => _isRunning;

    /// <summary>当前识别的文本</summary>
    public string CurrentResult => _currentResult;

    private string ApiKey => config != null ? config.apiKey : "";
    private string ApiBase => config != null ? config.apiBase : "";

    private void Start()
    {
        if (config == null || string.IsNullOrEmpty(config.apiKey))
        {
            Debug.LogWarning("[MiMo ASR] 请在 Inspector 中设置 MiMoConfig");
        }

        if (Microphone.devices.Length == 0)
        {
            Debug.LogError("[MiMo ASR] 未检测到麦克风设备");
        }
    }

    private void OnDestroy()
    {
        if (_vadCoroutine != null)
            StopCoroutine(_vadCoroutine);
        if (_isRunning)
        {
            Microphone.End(null);
            _isRunning = false;
        }
    }

    /// <summary>
    /// 开始语音识别（录音）
    /// </summary>
    public void StartAsr()
    {
        if (_isRunning)
        {
            Debug.LogWarning("[MiMo ASR] 已在录音中");
            return;
        }

        if (string.IsNullOrEmpty(ApiKey))
        {
            var errorMsg = "API Key 未设置，请在 MiMoConfig 中配置";
            Debug.LogError($"[MiMo ASR] {errorMsg}");
            onError?.Invoke(errorMsg);
            return;
        }

        if (Microphone.devices.Length == 0)
        {
            var errorMsg = "未检测到麦克风设备";
            Debug.LogError($"[MiMo ASR] {errorMsg}");
            onError?.Invoke(errorMsg);
            return;
        }

        _currentResult = "";
        _isRunning = true;

        // 开始录音，recordLengthSec 设为较长值，通过 VAD 或 StopAsr 停止
        _recordingClip = Microphone.Start(null, false, 300, sampleRate);
        if (_recordingClip == null)
        {
            _isRunning = false;
            var errorMsg = "录音启动失败";
            Debug.LogError($"[MiMo ASR] {errorMsg}");
            onError?.Invoke(errorMsg);
            return;
        }

        _recordingStartSample = Microphone.GetPosition(null);

        if (enableVAD)
        {
            _vadCoroutine = StartCoroutine(VadMonitor());
            Debug.Log("[MiMo ASR] 录音已开始（VAD 模式），请说话...");
        }
        else
        {
            Debug.Log("[MiMo ASR] 录音已开始，点击停止按钮结束录音并发送识别请求");
        }
    }

    /// <summary>
    /// 停止语音识别，录制的音频将发送到 MiMo API 进行识别
    /// </summary>
    public void StopAsr()
    {
        if (!_isRunning) return;
        _isRunning = false;

        var position = Microphone.GetPosition(null);
        Microphone.End(null);

        if (position <= 0)
        {
            Debug.LogWarning("[MiMo ASR] 未录制到音频数据");
            onError?.Invoke("未录制到音频数据");
            return;
        }

        Debug.Log($"[MiMo ASR] 录音停止，录制了 {position} 个采样点，开始识别...");

        // 停止 VAD 协程
        if (_vadCoroutine != null)
        {
            StopCoroutine(_vadCoroutine);
            _vadCoroutine = null;
        }

        StartCoroutine(SendAudioForRecognition(_recordingClip, position));
    }

    /// <summary>
    /// VAD 语音活动检测协程 - 检测到静音后自动停止录音
    /// </summary>
    private System.Collections.IEnumerator VadMonitor()
    {
        var silenceDuration = 0f;
        var checkInterval = 0.15f;          // 每 150ms 检测一次
        var sampleWindow = sampleRate / 10;  // 每次读取 100ms 的音频

        // 等待一小段时间让麦克风缓冲区有数据
        yield return new WaitForSeconds(0.2f);

        while (_isRunning)
        {
            yield return new WaitForSeconds(checkInterval);

            if (!_isRunning || _recordingClip == null) yield break;

            var currentPos = Microphone.GetPosition(null);
            var totalSamples = currentPos - _recordingStartSample;

            // 检查最大录音时长
            if (totalSamples >= sampleRate * vadMaxDuration)
            {
                Debug.Log($"[MiMo ASR] 达到最大录音时长 {vadMaxDuration}s，自动停止");
                StopAsr();
                yield break;
            }

            // 采样数不足时跳过
            if (currentPos < sampleWindow) continue;

            // 读取最近的音频窗口
            var windowSamples = new float[sampleWindow];
            _recordingClip.GetData(windowSamples, currentPos - sampleWindow);

            // 计算 RMS 能量
            var sum = 0f;
            for (var i = 0; i < windowSamples.Length; i++)
                sum += windowSamples[i] * windowSamples[i];
            var rms = Mathf.Sqrt(sum / windowSamples.Length);

            if (rms < vadSilenceThreshold)
            {
                silenceDuration += checkInterval;
                if (silenceDuration >= vadSilenceTimeout)
                {
                    Debug.Log($"[MiMo ASR] 检测到静音 {vadSilenceTimeout}s，自动停止");
                    StopAsr();
                    yield break;
                }
            }
            else
            {
                silenceDuration = 0f;
            }
        }
    }

    private IEnumerator SendAudioForRecognition(AudioClip clip, int sampleCount)
    {
        // 获取录音数据
        var samples = new float[sampleCount * channels];
        clip.GetData(samples, 0);

        // 转换为 WAV 并 Base64 编码
        var wavBytes = EncodeToWav(samples, sampleRate, channels);
        var base64Audio = Convert.ToBase64String(wavBytes);
        var dataUrl = $"data:audio/wav;base64,{base64Audio}";

        Debug.Log($"[MiMo ASR] 音频大小: {wavBytes.Length / 1024f:F1} KB，发送到 MiMo API...");

        // 发送请求
        yield return SendRequest(dataUrl);
    }

    private IEnumerator SendRequest(string dataUrl)
    {
        // 使用 OpenAI 兼容的消息格式
        var requestBody = $@"{{
            ""model"": ""{model}"",
            ""messages"": [
                {{
                    ""role"": ""user"",
                    ""content"": [
                        {{
                            ""type"": ""input_audio"",
                            ""input_audio"": {{
                                ""data"": ""{dataUrl}""
                            }}
                        }}
                    ]
                }}
            ],
            ""asr_options"": {{
                ""language"": ""{language}""
            }}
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
                Debug.LogError($"[MiMo ASR] {errorMsg}");
                onError?.Invoke(errorMsg);
            }
            else
            {
                ParseResponse(request.downloadHandler.text);
            }
        }
    }

    private void ParseResponse(string responseText)
    {
        try
        {
            var response = JsonUtility.FromJson<MiMoResponse>(responseText);
            if (response != null && response.choices != null && response.choices.Length > 0)
            {
                var text = response.choices[0].message.content;
                _currentResult = text;

                Debug.Log($"[MiMo ASR] 识别结果: {text}");

                onAsrResult?.Invoke(text);
                onAsrFinalResult?.Invoke(text);
            }
            else
            {
                Debug.LogWarning($"[MiMo ASR] 未获取到识别结果: {responseText}");
                onError?.Invoke("未获取到识别结果");
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[MiMo ASR] 解析响应失败: {e.Message}\n原始响应: {responseText}");
            onError?.Invoke($"解析响应失败: {e.Message}");
        }
    }

    /// <summary>
    /// 将浮点音频数据编码为 WAV 格式字节数组
    /// </summary>
    private static byte[] EncodeToWav(float[] samples, int sampleRate, int channels)
    {
        var numSamples = samples.Length;
        var dataSize = numSamples * 2; // 16-bit = 2 bytes per sample
        var fileSize = HEADER_SIZE + dataSize;
        var buffer = new byte[fileSize];

        // RIFF header
        WriteString(buffer, 0, "RIFF");
        WriteInt(buffer, 4, fileSize - 8);
        WriteString(buffer, 8, "WAVE");

        // fmt chunk
        WriteString(buffer, 12, "fmt ");
        WriteInt(buffer, 16, 16);           // chunk size
        WriteShort(buffer, 20, 1);          // PCM format
        WriteShort(buffer, 22, (short)channels);
        WriteInt(buffer, 24, sampleRate);
        WriteInt(buffer, 28, sampleRate * channels * 2); // byte rate
        WriteShort(buffer, 32, (short)(channels * 2));   // block align
        WriteShort(buffer, 34, 16);          // bits per sample

        // data chunk
        WriteString(buffer, 36, "data");
        WriteInt(buffer, 40, dataSize);

        // write audio samples
        var offset = HEADER_SIZE;
        for (var i = 0; i < numSamples; i++)
        {
            var sample = Mathf.Clamp(samples[i], -1f, 1f);
            var intSample = (short)(sample * short.MaxValue);
            buffer[offset++] = (byte)(intSample & 0xFF);
            buffer[offset++] = (byte)((intSample >> 8) & 0xFF);
        }

        return buffer;
    }

    private static void WriteString(byte[] buffer, int offset, string str)
    {
        for (var i = 0; i < str.Length; i++)
            buffer[offset + i] = (byte)str[i];
    }

    private static void WriteInt(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    private static void WriteShort(byte[] buffer, int offset, short value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    #region API Data Structures

    [Serializable]
    private class MiMoResponse
    {
        public Choice[] choices;
    }

    [Serializable]
    private class Choice
    {
        public Message message;
    }

    [Serializable]
    private class Message
    {
        public string content;
    }

    #endregion
}
