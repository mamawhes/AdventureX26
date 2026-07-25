using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR;

/// <summary>
/// 语音识别控制面板 - 使用小米 MiMo ASR 进行语音识别
/// 右扳机按下开始录音，松开结束录音 → LLM → TTS
/// </summary>
public class ASRUIController : MonoBehaviour
{
    [Header("References")]
    public MiMoSpeechManager speechToTextManager;

    [Header("LLM (Auto-chat)")]
    [Tooltip("识别后自动调用大语言模型进行对话")]
    public MiMoChatManager chatManager;

    [Header("TTS (Auto-play)")]
    [Tooltip("LLM 回复后自动语音合成并播放")]
    public MiMoTTSManager ttsManager;

    [Header("Camera Capture")]
    [Tooltip("PICO 透视相机截图（可选，不设置则回退到 Unity 截图）")]
    public PicoCameraCapture cameraCapture;

    [Header("Robot Dog Stream")]
    [Tooltip("WebRTC 播放器，用于获取机器狗画面")]
    public WebRTCPlayer robotDogStream;

    [Header("Canvas (Scene)")]
    [Tooltip("场景中预置的 Canvas")]
    public Canvas sceneCanvas;

    [Header("UI Elements (Scene)")]
    [Tooltip("显示对话历史/识别结果的文本")]
    public Text resultText;

    [Tooltip("显示状态的文本")]
    public Text statusText;

    [Header("Conversation History")]
    [Tooltip("对话历史最大保留字符数")]
    public int maxHistoryChars = 8000;

    private Transform _cameraTransform;
    private bool _isInitialized;
    private readonly StringBuilder _conversationHistory = new StringBuilder();
    private UnityEngine.UI.ScrollRect _scrollRect;

    [Header("Scroll (Right Joystick)")]
    [Tooltip("右摇杆控制滚动速度")]
    public float scrollSpeed = 0.5f;

    // ─── XR 扳机输入 ───
    private InputDevice _rightHand;
    private bool _rightHandValid;
    private bool _triggerPrev;

    // ─── 右手手势捏合（PICO 原生 API）───
    private bool _rightPinchPrev;

    /// <summary>清空对话历史</summary>
    public void ClearConversation()
    {
        _conversationHistory.Clear();
        if (resultText != null)
            resultText.text = "";
        Debug.Log("[ASR UI] 对话历史已清空");
    }

    private void Start()
    {
        SetupCamera();

        if (!ValidateReferences())
        {
            enabled = false;
            return;
        }

        // 运行时清除残留在 Canvas 中的按钮（防止 prefab 重置后重新出现）
        CleanupButtons();

        if (speechToTextManager == null)
        {
            speechToTextManager = FindObjectOfType<MiMoSpeechManager>();
            if (speechToTextManager == null)
            {
                Debug.LogError("[ASR UI] 请在场景中放置 MiMoSpeechManager 组件");
                enabled = false;
                return;
            }
        }

        if (chatManager == null)
        {
            chatManager = FindObjectOfType<MiMoChatManager>();
            if (chatManager == null)
                Debug.LogWarning("[ASR UI] 未找到 MiMoChatManager，将直接播报识别文本");
        }

        if (ttsManager == null)
        {
            ttsManager = FindObjectOfType<MiMoTTSManager>();
            if (ttsManager == null)
                Debug.LogWarning("[ASR UI] 未找到 MiMoTTSManager，识别结果将不会自动播报");
        }

        if (cameraCapture == null)
        {
            cameraCapture = FindObjectOfType<PicoCameraCapture>();
            if (cameraCapture == null)
                Debug.LogWarning("[ASR UI] 未找到 PicoCameraCapture，将使用 Unity 相机截图");
        }

        // 初始化 UI
        if (statusText != null)
            SetStatus("就绪", Color.gray);

        // 配置对话文本区域：移除 ContentSizeFitter（不可靠），直接给大高度用 ScrollRect 滚动
        if (resultText != null)
        {
            resultText.verticalOverflow = VerticalWrapMode.Overflow;
            resultText.alignment = TextAnchor.UpperLeft;
            var rt = resultText.rectTransform;
            var csf = resultText.GetComponent<UnityEngine.UI.ContentSizeFitter>();
            if (csf != null) Destroy(csf);
            rt.anchorMin = new Vector2(0, 1);
            rt.anchorMax = new Vector2(1, 1);
            rt.pivot = new Vector2(0.5f, 1);
            rt.sizeDelta = new Vector2(0, 2000);
            rt.anchoredPosition = Vector2.zero;
        }

        // 缓存 ScrollRect，禁用射线拖动，改用右摇杆控制
        _scrollRect = sceneCanvas.GetComponentInChildren<UnityEngine.UI.ScrollRect>();
        if (_scrollRect != null)
        {
            _scrollRect.enabled = false; // 禁用射线/触摸拖动
        }

        // 绑定 ASR 回调
        speechToTextManager.onAsrResult.AddListener(OnAsrResult);
        speechToTextManager.onAsrFinalResult.AddListener(OnAsrFinalResult);
        speechToTextManager.onError.AddListener(OnAsrError);

        // 绑定 TTS 回调
        if (ttsManager != null)
        {
            ttsManager.onTtsComplete.AddListener(OnTtsComplete);
            ttsManager.onTtsError.AddListener(OnTtsError);
        }

        // 绑定 Chat 回调
        if (chatManager != null)
        {
            chatManager.onChatResult.AddListener(OnChatResult);
            chatManager.onChatError.AddListener(OnChatError);
        }

        _isInitialized = true;
        TryGetDevice();

        // 延迟显示相机诊断信息（等待 PicoCameraCapture 异步初始化完成）
        StartCoroutine(ShowCameraDiagnosticLater());
    }

    private System.Collections.IEnumerator ShowCameraDiagnosticLater()
    {
        // 等待最多 15 秒，让 PicoCameraCapture 完成异步初始化
        float timeout = 15f;
        while (timeout > 0f)
        {
            if (cameraCapture != null && cameraCapture.isAvailable)
                break;
            yield return new WaitForSeconds(1f);
            timeout -= 1f;
        }

        if (cameraCapture != null)
        {
            var msg = $"相机截图: {cameraCapture.activeMode}";
            if (!string.IsNullOrEmpty(cameraCapture.statusMessage))
                msg += $"  [{cameraCapture.statusMessage}]";
            AppendHistory("系统", msg, "#888888");
        }
        else
        {
            AppendHistory("系统", "未找到 PicoCameraCapture 组件", "#ff5252");
        }
    }

    private void TryGetDevice()
    {
        _rightHand = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
        _rightHandValid = _rightHand.isValid;
        if (!_rightHandValid)
            Debug.LogWarning("[ASR UI] 未检测到右手柄，将尝试持续获取...");
    }

    private void Update()
    {
        if (!_isInitialized) return;

        // ── 手柄扳机输入 ──
        if (_rightHandValid)
        {
            bool triggerCur;
            if (_rightHand.TryGetFeatureValue(CommonUsages.triggerButton, out triggerCur))
            {
                if (triggerCur && !_triggerPrev)
                    OnRightTriggerPress();
                else if (!triggerCur && _triggerPrev)
                    OnRightTriggerRelease();

                _triggerPrev = triggerCur;
            }
            else
            {
                // 手柄断开
                _rightHandValid = false;
            }
        }
        else
        {
            TryGetDevice();
        }

        // ── 右手手势捏合（PICO 原生 API）───
        // 不管手柄是否连接，始终检测手势
        {
            var activeDevice = Unity.XR.PXR.PXR_HandTracking.GetActiveInputDevice();

            var aimState = new Unity.XR.PXR.HandAimState();
            bool gotAim = Unity.XR.PXR.PXR_HandTracking.GetAimState(Unity.XR.PXR.HandType.HandRight, ref aimState);
            bool computed = gotAim && (aimState.aimStatus & Unity.XR.PXR.HandAimStatus.AimComputed) != 0;
            bool pinchCur = computed && (aimState.aimStatus & Unity.XR.PXR.HandAimStatus.AimIndexPinching) != 0;

            // 诊断：每 60 帧打印全部状态
            if (Time.frameCount % 60 == 0)
            {
                Debug.Log($"[ASR UI] 手势诊断 — ActiveDevice: {activeDevice}, " +
                          $"GetAimState: {gotAim}, Computed: {computed}, Pinch: {pinchCur}, " +
                          $"Strength: {(gotAim ? aimState.touchStrengthRay : 0f):F3}");
            }

            if (computed)
            {
                if (pinchCur && !_rightPinchPrev)
                {
                    Debug.Log($"[ASR UI] 右手捏合开始");
                    OnRightTriggerPress();
                }
                else if (!pinchCur && _rightPinchPrev)
                {
                    Debug.Log($"[ASR UI] 右手捏合结束");
                    OnRightTriggerRelease();
                }
            }

            _rightPinchPrev = pinchCur;
        }

        // ── 右摇杆控制对话框滚动 ──
        if (_scrollRect != null && _rightHandValid)
        {
            Vector2 joystick;
            if (_rightHand.TryGetFeatureValue(CommonUsages.primary2DAxis, out joystick))
            {
                if (Mathf.Abs(joystick.y) > 0.1f)
                {
                    _scrollRect.verticalNormalizedPosition += joystick.y * scrollSpeed * Time.deltaTime;
                    _scrollRect.verticalNormalizedPosition = Mathf.Clamp01(_scrollRect.verticalNormalizedPosition);
                }
            }
        }
    }

    private void OnRightTriggerPress()
    {
        if (speechToTextManager.IsRunning)
        {
            Debug.LogWarning("[ASR UI] 正在录音中，不重复触发");
            return;
        }

        speechToTextManager.StartAsr();
        SetStatus("正在录音中...", Color.green);
    }

    private void OnRightTriggerRelease()
    {
        if (!speechToTextManager.IsRunning)
            return;

        SetStatus("识别中...", new Color(1f, 0.8f, 0f));
        speechToTextManager.StopAsr();
    }

    private void SetupCamera()
    {
        var mainCamera = Camera.main;
        if (mainCamera != null)
        {
            _cameraTransform = mainCamera.transform;
        }
        else
        {
            var xrOrigin = FindObjectOfType<Unity.XR.CoreUtils.XROrigin>();
            if (xrOrigin != null)
            {
                _cameraTransform = xrOrigin.Camera.transform;
            }
            else
            {
                Debug.LogError("[ASR UI] 找不到相机！请在场景中放置 Main Camera 或 XROrigin。");
            }
        }
    }

    private bool ValidateReferences()
    {
        if (sceneCanvas == null)
        {
            Debug.LogError("[ASR UI] 请在 Inspector 中拖入 sceneCanvas");
            return false;
        }
        if (resultText == null)
        {
            Debug.LogError("[ASR UI] 请在 Inspector 中拖入 resultText");
            return false;
        }
        if (statusText == null)
        {
            Debug.LogError("[ASR UI] 请在 Inspector 中拖入 statusText");
            return false;
        }
        return true;
    }

    private void LateUpdate()
    {
        if (!_isInitialized || _cameraTransform == null || sceneCanvas == null) return;

        var targetPos = _cameraTransform.position
                        + _cameraTransform.forward * 3.0f
                        + _cameraTransform.up * 0.6f
                        + _cameraTransform.right * (-0.9f);
        var canvasTransform = sceneCanvas.transform;

        canvasTransform.position = Vector3.Lerp(canvasTransform.position, targetPos, Time.deltaTime * 8f);
        canvasTransform.rotation = Quaternion.Lerp(canvasTransform.rotation,
            Quaternion.LookRotation(canvasTransform.position - _cameraTransform.position),
            Time.deltaTime * 8f);
    }

    private void OnDestroy()
    {
        if (speechToTextManager != null)
        {
            speechToTextManager.onAsrResult.RemoveListener(OnAsrResult);
            speechToTextManager.onAsrFinalResult.RemoveListener(OnAsrFinalResult);
            speechToTextManager.onError.RemoveListener(OnAsrError);
        }
        if (ttsManager != null)
        {
            ttsManager.onTtsComplete.RemoveListener(OnTtsComplete);
            ttsManager.onTtsError.RemoveListener(OnTtsError);
        }
        if (chatManager != null)
        {
            chatManager.onChatResult.RemoveListener(OnChatResult);
            chatManager.onChatError.RemoveListener(OnChatError);
        }
    }

    #region 运行时清理

    /// <summary>
    /// 清除 Canvas 中残留的按钮和开关，防止 prefab 重置后重新出现
    /// </summary>
    private void CleanupButtons()
    {
        if (sceneCanvas == null) return;
        var buttons = sceneCanvas.GetComponentsInChildren<Button>(true);
        foreach (var btn in buttons)
        {
            if (btn != null)
                Destroy(btn.gameObject);
        }
        // 也清除 Toggle
        var toggles = sceneCanvas.GetComponentsInChildren<Toggle>(true);
        foreach (var t in toggles)
        {
            if (t != null)
                Destroy(t.gameObject);
        }
    }

    #endregion

    #region ASR 回调

    private void OnAsrResult(string text)
    {
        // 不覆盖对话历史，只在底部显示实时识别结果
        if (_conversationHistory.Length > 0)
        {
            resultText.text = _conversationHistory.ToString() +
                $"<color=#888888>识别中... {text}</color>";
        }
        else
        {
            resultText.text = $"<color=#888888>识别中... {text}</color>";
        }
        Canvas.ForceUpdateCanvases();
    }

    private void OnAsrFinalResult(string text)
    {
        AppendHistory("你", text, "#4fc3f7");

        if (chatManager != null)
        {
            SetStatus("正在思考...", new Color(1f, 0.8f, 0f));

            // 采集两张图片后发送：VR透视画面 + 机器狗画面
            StartCoroutine(CaptureBothAndChat(text));
        }
        else if (ttsManager != null)
        {
            SetStatus("正在合成语音...", new Color(1f, 0.8f, 0f));
            ttsManager.StartTts(text, "自然流畅地朗读，语速适中");
        }
        else
        {
            SetStatus("识别完成", new Color(0.3f, 0.8f, 1f));
        }
    }

    private System.Collections.IEnumerator CaptureBothAndChat(string text)
    {
        var images = new List<(string label, string base64)>();

        // 1. VR 透视画面
        string vrBase64 = null;
        if (cameraCapture != null && cameraCapture.isAvailable)
        {
            // PicoCameraCapture 是异步回调的，等待完成
            bool vrDone = false;
            cameraCapture.CaptureOnce(base64 =>
            {
                vrBase64 = base64;
                vrDone = true;
            });

            float timeout = 3f;
            while (!vrDone && timeout > 0f)
            {
                yield return null;
                timeout -= Time.deltaTime;
            }
        }

        if (!string.IsNullOrEmpty(vrBase64))
            images.Add(("用户VR透视画面", vrBase64));
        else
            images.Add(("用户VR透视画面", CaptureViewBase64(chatManager.visionCaptureSize)));

        // 2. 机器狗画面
        string robotBase64 = CaptureRobotDogImage();
        if (!string.IsNullOrEmpty(robotBase64))
            images.Add(("机器狗画面", robotBase64));

        chatManager.Chat(text, images);
    }

    /// <summary>从 WebRTC 播放器的显示纹理中截取机器狗画面</summary>
    private string CaptureRobotDogImage()
    {
        if (robotDogStream == null) return null;

        // 通过反射获取 displayImage（避免修改 WebRTCPlayer）
        var displayImageField = typeof(WebRTCPlayer).GetField("displayImage",
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance);
        if (displayImageField == null) return null;

        var displayImage = displayImageField.GetValue(robotDogStream) as UnityEngine.UI.RawImage;
        if (displayImage == null || displayImage.texture == null) return null;

        try
        {
            var srcTex = displayImage.texture;
            var w = Mathf.Min(srcTex.width, 512);
            var h = Mathf.RoundToInt(w * (srcTex.height / (float)srcTex.width));

            var rt = RenderTexture.GetTemporary(w, h, 0);
            Graphics.Blit(srcTex, rt);

            var prevActive = RenderTexture.active;
            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();

            RenderTexture.active = prevActive;
            RenderTexture.ReleaseTemporary(rt);

            var bytes = tex.EncodeToJPG(60);
            Destroy(tex);

            Debug.Log($"[ASR UI] 机器狗截图: {w}x{h}, {bytes.Length / 1024}KB");
            return System.Convert.ToBase64String(bytes);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[ASR UI] 机器狗截图失败: {e.Message}");
            return null;
        }
    }

    private void OnAsrError(string error)
    {
        AppendHistory("系统", $"识别失败: {error}", "#ff5252");
        resultText.text = _conversationHistory.ToString();
        SetStatus("出错", Color.red);
    }

    #endregion

    #region Chat 回调

    private void OnChatResult(string response)
    {
        AppendHistory("AI", response, "#81c784");

        if (ttsManager != null)
        {
            SetStatus("正在合成语音...", new Color(1f, 0.8f, 0f));
            ttsManager.StartTts(response, "自然流畅地朗读，语速适中");
        }
        else
        {
            SetStatus("对话完成", new Color(0.3f, 0.8f, 1f));
        }
    }

    private void OnChatError(string error)
    {
        AppendHistory("系统", $"对话失败: {error}", "#ff5252");
        resultText.text = _conversationHistory.ToString();
        SetStatus("对话出错", Color.red);
    }

    #endregion

    #region TTS 回调

    private void OnTtsComplete()
    {
        SetStatus("播报完成", new Color(0.3f, 0.8f, 1f));
    }

    private void OnTtsError(string error)
    {
        AppendHistory("系统", $"语音合成失败: {error}", "#ff5252");
        resultText.text = _conversationHistory.ToString();
        SetStatus("合成出错", Color.red);
    }

    #endregion

    #region 历史管理

    private void AppendHistory(string speaker, string message, string colorHex = "#ffffff")
    {
        var entry = $"<color={colorHex}>{speaker}:</color> {message}\n\n";
        if (_conversationHistory.Length + entry.Length > maxHistoryChars)
        {
            // 从开头移除足够的内容来容纳新条目
            var needRemove = (_conversationHistory.Length + entry.Length) - maxHistoryChars;
            var fullText = _conversationHistory.ToString();
            var cutPos = fullText.IndexOf('\n', needRemove);
            if (cutPos > 0)
                _conversationHistory.Remove(0, cutPos + 1);
            else
                _conversationHistory.Clear();
        }
        _conversationHistory.Append(entry);
        resultText.text = _conversationHistory.ToString();

        // 当内容高度超过视口时才自动滚动到底部
        if (_scrollRect != null)
        {
            var lineCount = 0;
            for (int i = 0; i < _conversationHistory.Length; i++)
            {
                if (_conversationHistory[i] == '\n') lineCount++;
            }

            if (lineCount >= 20)
                _scrollRect.verticalNormalizedPosition = 0f; // 底部 → 显示最新
            else
                _scrollRect.verticalNormalizedPosition = 1f; // 顶部 → 从头开始
        }
    }

    private void SetStatus(string text, Color color)
    {
        if (statusText != null)
        {
            // 在状态中附加截图模式信息
            if (cameraCapture != null && !string.IsNullOrEmpty(cameraCapture.activeMode) && cameraCapture.activeMode != "-")
            {
                statusText.text = $"{text}  [截图:{cameraCapture.activeMode}]";
            }
            else
            {
                statusText.text = text;
            }
            statusText.color = color;
        }
    }

    #endregion

    #region 相机截图

    /// <summary>
    /// 截取主相机视野画面，返回 JPEG base64 字符串
    /// </summary>
    private string CaptureViewBase64(int maxSize)
    {
        if (maxSize <= 0 || _cameraTransform == null) return null;

        var cam = _cameraTransform.GetComponent<Camera>();
        if (cam == null) return null;

        try
        {
            var w = maxSize;
            var h = Mathf.RoundToInt(maxSize * (Screen.height / (float)Screen.width));

            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
            var prevRT = cam.targetTexture;
            var prevActive = RenderTexture.active;

            cam.targetTexture = rt;
            cam.Render();

            RenderTexture.active = rt;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();

            cam.targetTexture = prevRT;
            RenderTexture.active = prevActive;
            RenderTexture.ReleaseTemporary(rt);

            var bytes = tex.EncodeToJPG(60);
            Destroy(tex);

            Debug.Log($"[ASR UI] 视野截图: {w}x{h}, {bytes.Length / 1024}KB");
            return Convert.ToBase64String(bytes);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning($"[ASR UI] 截图失败: {e.Message}");
            return null;
        }
    }

    #endregion
}
