using System;
using Cysharp.Threading.Tasks;
using Pico.Platform;
using Pico.Platform.Models;
using UnityEngine;
using UnityEngine.Events;

/// <summary>
/// PICO 语音转文字（ASR）管理器
/// 封装了 PICO Platform SDK 的语音识别功能
/// </summary>
public class SpeechToTextManager : MonoBehaviour
{
    [Header("ASR Settings")]
    [Tooltip("语音识别结束后是否自动停止")]
    public bool autoStop = true;

    [Tooltip("是否在结果中添加标点符号")]
    public bool showPunctuation = true;

    [Tooltip("单次语音输入最长时间（秒）")]
    public int vadMaxDuration = 15000;

    [Header("Events")]
    public UnityEvent<string> onAsrResult;
    public UnityEvent<string> onAsrFinalResult;
    public UnityEvent<string> onError;

    private bool _isInitialized;
    private bool _isRunning;
    private string _currentResult = "";

    /// <summary>是否正在录音识别中</summary>
    public bool IsRunning => _isRunning;

    /// <summary>当前识别的文本</summary>
    public string CurrentResult => _currentResult;

    private void Start()
    {
        Initialize();
    }

    private void OnDestroy()
    {
        StopAsr();
    }

    /// <summary>
    /// 初始化 Platform SDK 和 ASR 引擎
    /// </summary>
    public void Initialize()
    {
        if (_isInitialized) return;

        // 初始化 PICO Platform SDK
        if (!CoreService.IsInitialized())
        {
            Debug.Log("[STT] Initializing PICO Platform SDK...");
            CoreService.Initialize();
            if (!CoreService.IsInitialized())
            {
                var errorMsg = "Platform SDK init failed! Check App ID in PICO > Platform > Config.";
                Debug.LogError($"[STT] {errorMsg}");
                onError?.Invoke(errorMsg);
                return;
            }
            Debug.Log("[STT] Platform SDK initialized.");
        }

        // 初始化 ASR 引擎
        var initResult = SpeechService.InitAsrEngine();
        if (initResult == AsrEngineInitResult.Success ||
            initResult == AsrEngineInitResult.AlreadyInitialized)
        {
            _isInitialized = true;
            Debug.Log($"[STT] ASR engine initialized: {initResult}");

            // 注册回调
            RegisterCallbacks();
        }
        else
        {
            var errorMsg = $"ASR engine init failed: {initResult}";
            Debug.LogError($"[STT] {errorMsg}");
            onError?.Invoke(errorMsg);
        }
    }

    private void RegisterCallbacks()
    {
        SpeechService.SetOnAsrResultCallback(OnAsrResultCallback);
        SpeechService.SetOnSpeechErrorCallback(OnSpeechErrorCallback);
    }

    private void OnAsrResultCallback(Message<AsrResult> message)
    {
        if (message.IsError)
        {
            Debug.LogError($"[STT] ASR result error: {message.Error}");
            return;
        }

        var result = message.Data;
        _currentResult = result.Text;

        Debug.Log($"[STT] Result: {result.Text} (isFinal: {result.IsFinalResult})");

        // 触发中间结果事件
        onAsrResult?.Invoke(result.Text);

        // 如果是最终结果，触发最终结果事件
        if (result.IsFinalResult)
        {
            onAsrFinalResult?.Invoke(result.Text);
            _isRunning = false;
        }
    }

    private void OnSpeechErrorCallback(Message<SpeechError> message)
    {
        var error = message.Data;
        var errorMsg = $"ASR error (code={error.Code}): {error.Message}";
        Debug.LogError($"[STT] {errorMsg}");
        onError?.Invoke(errorMsg);
        _isRunning = false;
    }

    /// <summary>
    /// 开始语音识别
    /// </summary>
    public void StartAsr()
    {
        if (!_isInitialized)
        {
            Debug.LogWarning("[STT] Not initialized yet. Call Initialize() first.");
            Initialize();
            return;
        }

        if (_isRunning)
        {
            Debug.LogWarning("[STT] ASR is already running.");
            return;
        }

        _currentResult = "";
        var code = SpeechService.StartAsr(autoStop, showPunctuation, vadMaxDuration);
        if (code == 0)
        {
            _isRunning = true;
            Debug.Log("[STT] ASR started successfully.");
        }
        else
        {
            var errorMsg = $"Failed to start ASR, error code: {code}";
            Debug.LogError($"[STT] {errorMsg}");
            onError?.Invoke(errorMsg);
        }
    }

    /// <summary>
    /// 停止语音识别
    /// </summary>
    public void StopAsr()
    {
        if (!_isRunning) return;

        SpeechService.StopAsr();
        _isRunning = false;
        Debug.Log("[STT] ASR stopped.");
    }

    /// <summary>
    /// 开始语音识别并等待最终结果
    /// </summary>
    public async UniTask<string> StartAsrAndWaitForResult()
    {
        if (!_isInitialized)
        {
            Initialize();
        }

        if (!_isInitialized)
        {
            throw new InvalidOperationException("Failed to initialize ASR engine.");
        }

        var tcs = new UniTaskCompletionSource<string>();

        // 临时回调，等待最终结果
        Message<AsrResult>.Handler handler = null;
        handler = (msg) =>
        {
            if (msg.IsError) return;
            var asrResult = msg.Data;
            if (asrResult.IsFinalResult)
            {
                // 恢复原有回调
                SpeechService.SetOnAsrResultCallback(OnAsrResultCallback);
                tcs.TrySetResult(asrResult.Text);
            }
        };

        SpeechService.SetOnAsrResultCallback(handler);
        StartAsr();

        return await tcs.Task;
    }
}
