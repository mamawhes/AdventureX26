using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Android;
using Unity.XR.PXR;

/// <summary>
/// PICO 4 Ultra 透视相机截图
/// 策略：Enterprise API → PXR_CameraImage → Unity 相机回退
/// </summary>
public class PicoCameraCapture : MonoBehaviour
{
    [Header("Settings")]
    [Tooltip("截图分辨率（宽）")]
    public int captureWidth = 640;

    [Tooltip("JPEG 质量 1-100")]
    [Range(1, 100)]
    public int jpegQuality = 60;

    [Header("Status (Read-only)")]
    public bool isAvailable;
    public string statusMessage = "未初始化";
    public string activeMode = "-";

    private Camera _fallbackCamera;
    private bool _initializing;
    private bool _ready;

    // ─── 策略：当前使用的截图方法 ───
    private enum CaptureMode { None, Enterprise, PXR_CameraImage, Fallback }
    private CaptureMode _currentMode = CaptureMode.None;

    // ─── Enterprise API 状态 ───
    private byte[] _entFrameBuffer;
    private int _entWidth, _entHeight;
    private volatile bool _entFrameUpdated;
    private readonly object _entLock = new object();

    // ─── PXR_CameraImage API 状态 ───
    private bool _pxrSessionReady;
    private XrCameraIdPICO _pxrCameraId;        // 保存相机 ID，用于资源清理
    private long _pxrLastCaptureTime;

    // ─── 工作纹理 ───
    private Texture2D _workTex;

    // ─── 初始化诊断信息 ───
    private string _entFailReason = "";
    private string _pxrFailReason = "";

    private void Start()
    {
        _fallbackCamera = Camera.main;

        // 立即以 Fallback 模式就绪（异步初始化过程中也能用）
        _currentMode = CaptureMode.Fallback;
        isAvailable = true;
        _ready = true;
        activeMode = "Fallback(Unity)";
        statusMessage = "Fallback 模式（初始化中...）";
        Debug.Log("[PicoCameraCapture] 以 Fallback 模式启动，后台尝试 Enterprise/PXR...");

        // 请求相机权限（Android 6.0+ 需要运行时权限）
        StartCoroutine(RequestCameraPermissionThenUpgrade());
    }

    private System.Collections.IEnumerator RequestCameraPermissionThenUpgrade()
    {
#if UNITY_ANDROID
        if (!Permission.HasUserAuthorizedPermission(Permission.Camera))
        {
            Debug.Log("[PicoCameraCapture] 请求相机权限...");
            Permission.RequestUserPermission(Permission.Camera);
            // 等待用户授权（权限对话框是模态的，等待几帧让权限生效）
            yield return new WaitForSeconds(1f);
        }

        if (Permission.HasUserAuthorizedPermission(Permission.Camera))
        {
            Debug.Log("[PicoCameraCapture] 相机权限已授予");
        }
        else
        {
            Debug.LogWarning("[PicoCameraCapture] 相机权限被拒绝，将使用 Fallback 模式");
        }
#else
        yield return null;
#endif

        // 后台异步尝试更好的模式
        _ = TryUpgradeModeAsync();
    }

    private async System.Threading.Tasks.Task TryUpgradeModeAsync()
    {
        if (_initializing) return;
        _initializing = true;

        // 尝试 Enterprise API（PICO 4 Ultra 最可能工作的方式）
        bool entOk = await TryInitEnterprise();
        if (entOk)
        {
            _currentMode = CaptureMode.Enterprise;
            activeMode = "Enterprise";
            statusMessage = $"Enterprise 就绪 ({_entWidth}x{_entHeight})";
            Debug.Log($"[PicoCameraCapture] Enterprise 模式就绪: {_entWidth}x{_entHeight}");
            _initializing = false;
            return;
        }

        // 尝试 PXR_CameraImage
        bool pxrOk = await TryInitPXR();
        if (pxrOk)
        {
            _currentMode = CaptureMode.PXR_CameraImage;
            activeMode = "PXR_CameraImage";
            statusMessage = "PXR_CameraImage 就绪";
            Debug.Log("[PicoCameraCapture] PXR_CameraImage 模式就绪");
            _initializing = false;
            return;
        }

        // 都失败 → 保持 Fallback
        statusMessage = $"Fallback (Enterprise:{_entFailReason} PXR:{_pxrFailReason})";
        Debug.LogWarning($"[PicoCameraCapture] Enterprise: {_entFailReason}, PXR: {_pxrFailReason}");
        Debug.LogWarning("[PicoCameraCapture] 所有 PXR 相机方案均失败，保持 Unity 相机回退");
        _initializing = false;
    }

    // ============================================================
    // Enterprise API 初始化
    // ============================================================
    private async System.Threading.Tasks.Task<bool> TryInitEnterprise()
    {
        try
        {
            Debug.Log("[PicoCameraCapture] 尝试 Enterprise API...");

            // 需要 TOBSupport 命名空间, 用反射检查是否存在
            var entType = System.Type.GetType("Unity.XR.PICO.TOBSupport.PXR_Enterprise, PICO.TobSupport");
            if (entType == null)
            {
                _entFailReason = "无TobSupport程序集";
                Debug.LogWarning("[PicoCameraCapture] PICO.TobSupport 程序集不存在，跳过 Enterprise");
                return false;
            }

            PXR_Manager.EnableVideoSeeThrough = true;

            var initMethod = entType.GetMethod("InitEnterpriseService", new[] { typeof(bool) });
            var result = initMethod.Invoke(null, new object[] { true });
            if (result is bool b && !b)
            {
                _entFailReason = "InitEnterpriseService返回false";
                Debug.LogWarning("[PicoCameraCapture] InitEnterpriseService 返回 false");
                return false;
            }
            Debug.Log("[PicoCameraCapture] Enterprise: InitEnterpriseService OK");

            // BindEnterpriseService
            bool bound = false;
            string bindErr = null;
            var bindMethod = entType.GetMethod("BindEnterpriseService", new[] { typeof(Action<bool>) });
            Action<bool> bindCb = success => { bound = true; if (!success) bindErr = "failed"; };
            bindMethod.Invoke(null, new object[] { bindCb });

            float timeout = 5f;
            while (!bound && timeout > 0f)
            {
                await System.Threading.Tasks.Task.Delay(100);
                timeout -= 0.1f;
            }
            if (!bound || bindErr != null)
            {
                _entFailReason = $"BindEnterpriseService失败:{bindErr ?? "超时"}";
                Debug.LogWarning($"[PicoCameraCapture] BindEnterpriseService 失败: {bindErr ?? "超时"}");
                return false;
            }
            Debug.Log("[PicoCameraCapture] Enterprise: BindEnterpriseService OK");

            // 配置
            _entWidth = captureWidth;
            _entHeight = Mathf.RoundToInt(captureWidth * 0.75f);

            var configType = System.Type.GetType("Unity.XR.PICO.TOBSupport.PXRCapture, PICO.TobSupport");
            var valueTrue = configType.GetField("VALUE_TRUE").GetValue(null);
            var valueFalse = configType.GetField("VALUE_FALSE").GetValue(null);

            var cfg = new Dictionary<string, string>
            {
                { (string)configType.GetField("KEY_OUTPUT_CAMERA_RAW_DATA").GetValue(null), (string)valueTrue },
                { (string)configType.GetField("KEY_MCTF").GetValue(null), (string)valueTrue },
                { (string)configType.GetField("KEY_MFNR").GetValue(null), (string)valueTrue },
                { (string)configType.GetField("KEY_EIS").GetValue(null), (string)valueFalse },
            };

            var configureMethod = entType.GetMethod("Configurefor4U", new[] { typeof(Dictionary<string, string>) });
            configureMethod.Invoke(null, new object[] { cfg });
            Debug.Log("[PicoCameraCapture] Enterprise: Configurefor4U OK");

            // OpenCameraAsync
            bool opened = false;
            string openErr = null;
            var openMethod = entType.GetMethod("OpenCameraAsyncfor4U", new[] { typeof(Action<bool>), typeof(Dictionary<string, string>) });
            Action<bool> openCb = success => { opened = true; if (!success) openErr = "failed"; };
            openMethod.Invoke(null, new object[] { openCb, null });

            timeout = 10f;
            while (!opened && timeout > 0f)
            {
                await System.Threading.Tasks.Task.Delay(200);
                timeout -= 0.2f;
            }
            if (!opened || openErr != null)
            {
                _entFailReason = $"OpenCameraAsync失败:{openErr ?? "超时"}";
                Debug.LogWarning($"[PicoCameraCapture] OpenCameraAsync 失败: {openErr ?? "超时"}");
                return false;
            }
            Debug.Log("[PicoCameraCapture] Enterprise: OpenCameraAsync OK");

            // 分配缓冲 & 设置帧回调
            int bufSize = _entWidth * _entHeight * 4;
            _entFrameBuffer = new byte[bufSize];
            var handle = GCHandle.Alloc(_entFrameBuffer, GCHandleType.Pinned);
            var ptr = handle.AddrOfPinnedObject();

            var frameType = System.Type.GetType("Unity.XR.PICO.TOBSupport.Frame, PICO.TobSupport");
            if (frameType == null)
            {
                _entFailReason = "Frame类型反射失败";
                handle.Free();
                return false;
            }

            // 注意：必须用构造好的 Action<Frame> 类型，不能用 typeof(Action<>)
            var actionType = typeof(Action<>).MakeGenericType(frameType);
            var setBufMethod = entType.GetMethod("SetCameraFrameBufferfor4U",
                new[] { typeof(int), typeof(int), typeof(IntPtr).MakeByRefType(), actionType });

            if (setBufMethod == null)
            {
                _entFailReason = "SetCameraFrameBuffer反射失败";
                handle.Free();
                return false;
            }

            var onFrame = Delegate.CreateDelegate(actionType, this,
                GetType().GetMethod("OnEnterpriseFrame",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance));
            setBufMethod.Invoke(null, new object[] { _entWidth, _entHeight, ptr, onFrame });

            // StartGetImageData
            var modeType = System.Type.GetType("Unity.XR.PICO.TOBSupport.PXRCaptureRenderMode, PICO.TobSupport");
            if (modeType == null)
            {
                _entFailReason = "PXRCaptureRenderMode反射失败";
                handle.Free();
                return false;
            }
            var leftMode = Enum.Parse(modeType, "PXRCapture_RenderMode_LEFT");
            var startMethod = entType.GetMethod("StartGetImageDatafor4U", new[] { modeType, typeof(int), typeof(int) });
            if (startMethod == null)
            {
                _entFailReason = "StartGetImageData反射失败";
                handle.Free();
                return false;
            }
            var started = (bool)startMethod.Invoke(null, new object[] { leftMode, _entWidth, _entHeight });

            if (!started)
            {
                _entFailReason = "StartGetImageData返回false";
                handle.Free();
                return false;
            }

            _workTex = new Texture2D(_entWidth, _entHeight, TextureFormat.RGBA32, false);

            // 等待几帧
            await System.Threading.Tasks.Task.Delay(2000);
            if (!_entFrameUpdated)
            {
                Debug.LogWarning("[PicoCameraCapture] Enterprise 启动后未收到帧");
                // 继续返回 true，也许后续会收到帧
            }

            return true;
        }
        catch (Exception e)
        {
            _entFailReason = $"异常:{e.GetType().Name}:{e.Message}";
            Debug.LogError($"[PicoCameraCapture] Enterprise 初始化异常: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Enterprise 帧回调（可能非主线程）
    /// </summary>
    private void OnEnterpriseFrame(object frameObj)
    {
        // 通过反射读取 Frame 字段
        try
        {
            var frameType = frameObj.GetType();
            var dataField = frameType.GetField("data");
            var datasizeField = frameType.GetField("datasize");
            var wField = frameType.GetField("width");
            var hField = frameType.GetField("height");

            var data = (IntPtr)dataField.GetValue(frameObj);
            var datasize = (uint)datasizeField.GetValue(frameObj);
            var w = (uint)wField.GetValue(frameObj);
            var h = (uint)hField.GetValue(frameObj);

            if (data == IntPtr.Zero || datasize == 0) return;

            lock (_entLock)
            {
                int copySize = Math.Min((int)datasize, _entFrameBuffer.Length);
                Marshal.Copy(data, _entFrameBuffer, 0, copySize);
                _entFrameUpdated = true;
            }
        }
        catch { /* 忽略反射错误 */ }
    }

    // ============================================================
    // PXR_CameraImage 初始化
    // ============================================================
    private async System.Threading.Tasks.Task<bool> TryInitPXR()
    {
        try
        {
            Debug.Log("[PicoCameraCapture] 尝试 PXR_CameraImage...");

            // 确保透视已开启（PXR_CameraImage 需要 VST 激活）
            PXR_Manager.EnableVideoSeeThrough = true;
            await System.Threading.Tasks.Task.Delay(500); // 等待 VST 激活

            var ret = PXR_CameraImage.GetAvailableCameras(out var cameraIds);
            if (ret != PxrResult.SUCCESS || cameraIds == null || cameraIds.Length == 0)
            {
                _pxrFailReason = $"GetAvailableCameras:{ret}";
                Debug.LogWarning("[PicoCameraCapture] PXR 无可用相机");
                return false;
            }

            var camId = cameraIds[0];
            _pxrCameraId = camId; // 保存 ID 以便清理时使用
            Debug.Log($"[PicoCameraCapture] PXR 相机: {camId}");

            var resRet = PXR_CameraImage.GetCameraImageResolutionCapability(camId, out var resolutions);
            if (resRet != PxrResult.SUCCESS || resolutions == null || resolutions.Length == 0)
            {
                _pxrFailReason = $"Get分辨率:{resRet}";
                Debug.LogWarning("[PicoCameraCapture] PXR 无分辨率");
                return false;
            }

            int w = resolutions[0].width, h = resolutions[0].height;
            foreach (var res in resolutions)
            {
                if (res.width <= captureWidth || captureWidth <= 0)
                { w = res.width; h = res.height; break; }
            }

            Debug.Log($"[PicoCameraCapture] PXR 使用分辨率: {w}x{h}");

            var devRet = await PXR_CameraImage.CreateCameraDeviceAsync(camId);
            if (devRet != PxrResult.SUCCESS)
            {
                _pxrFailReason = $"CreateDevice:{devRet}";
                Debug.LogWarning($"[PicoCameraCapture] CreateCameraDeviceAsync 失败: {devRet}");
                return false;
            }

            var sesRet = await PXR_CameraImage.CreateCameraCaptureSessionAsync(
                camId, w, h,
                XrCameraImageFpsPICO.XR_CAMERA_IMAGE_FPS_30_PICO,
                XrCameraImageFormatPICO.XR_CAMERA_IMAGE_FORMAT_RGBA_8888_PICO,
                XrCameraDataTransferTypePICO.XR_CAMERA_DATA_TRANSFER_TYPE_RAW_BUFFER_PICO,
                XrCameraModelPICO.XR_CAMERA_MODEL_PINHOLE_PICO);

            if (sesRet != PxrResult.SUCCESS)
            {
                _pxrFailReason = $"CreateSession:{sesRet}";
                Debug.LogWarning($"[PicoCameraCapture] CreateCameraCaptureSessionAsync 失败: {sesRet}");
                PXR_CameraImage.DestroyCameraDevice(camId);
                return false;
            }

            var beginRet = PXR_CameraImage.BeginCameraCapture(camId);
            if (beginRet != PxrResult.SUCCESS)
            {
                _pxrFailReason = $"BeginCapture:{beginRet}";
                Debug.LogWarning($"[PicoCameraCapture] BeginCameraCapture 失败: {beginRet}");
                PXR_CameraImage.DestroyCameraCaptureSession(camId);
                PXR_CameraImage.DestroyCameraDevice(camId);
                return false;
            }

            _pxrSessionReady = true;
            _workTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            Debug.Log("[PicoCameraCapture] PXR_CameraImage 启动成功");

            await System.Threading.Tasks.Task.Delay(1000);
            return true;
        }
        catch (Exception e)
        {
            _pxrFailReason = $"异常:{e.GetType().Name}:{e.Message}";
            Debug.LogError($"[PicoCameraCapture] PXR_CameraImage 初始化异常: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// 获取最新一帧相机纹理（Enterprise/PXR 模式为原始相机帧，可能为 null）
    /// 供实时推理（如 YOLO）使用，不做 JPEG 编码
    /// </summary>
    public Texture2D GetLatestFrameTexture()
    {
        return _workTex;
    }

    // ============================================================
    // CaptureOnce - 公开入口
    // ============================================================
    public void CaptureOnce(System.Action<string> onComplete)
    {
        if (!_ready)
        {
            onComplete?.Invoke(CaptureFallback());
            return;
        }

        switch (_currentMode)
        {
            case CaptureMode.Enterprise:
                StartCoroutine(CaptureEnterprise(onComplete));
                break;
            case CaptureMode.PXR_CameraImage:
                StartCoroutine(CapturePXR(onComplete));
                break;
            default:
                onComplete?.Invoke(CaptureFallback());
                break;
        }
    }

    private IEnumerator CaptureEnterprise(System.Action<string> onComplete)
    {
        // 等待帧数据到达
        float waitTime = 2f;
        while (!_entFrameUpdated && waitTime > 0f)
        {
            yield return new WaitForSeconds(0.1f);
            waitTime -= 0.1f;
        }

        byte[] frameCopy = null;
        int w = 0, h = 0;

        lock (_entLock)
        {
            if (_entFrameUpdated && _entFrameBuffer != null)
            {
                frameCopy = new byte[_entFrameBuffer.Length];
                Buffer.BlockCopy(_entFrameBuffer, 0, frameCopy, 0, _entFrameBuffer.Length);
                w = _entWidth;
                h = _entHeight;
            }
        }

        if (frameCopy == null)
        {
            Debug.LogWarning("[PicoCameraCapture] Enterprise 无帧数据，回退");
            onComplete?.Invoke(CaptureFallback());
            yield break;
        }

        yield return ImageFromBytes(frameCopy, w, h, onComplete);
    }

    private IEnumerator CapturePXR(System.Action<string> onComplete)
    {
        if (!_pxrSessionReady)
        {
            onComplete?.Invoke(CaptureFallback());
            yield break;
        }

        // 多次重试 AcquireCameraImage
        ulong imageId = 0;
        long captureTime = 0;
        PxrResult ar;
        int retries = 10;
        do
        {
            ar = PXR_CameraImage.AcquireCameraImage(
                _pxrCameraId, _pxrLastCaptureTime, out imageId, out captureTime);
            if (ar == PxrResult.SUCCESS && imageId > 0) break;
            yield return new WaitForSeconds(0.1f);
            retries--;
        } while (retries > 0);

        if (ar != PxrResult.SUCCESS || imageId == 0)
        {
            Debug.LogWarning($"[PicoCameraCapture] PXR AcquireCameraImage 失败: {ar} imageId={imageId}，回退");
            onComplete?.Invoke(CaptureFallback());
            yield break;
        }

        _pxrLastCaptureTime = captureTime;

        var dr = PXR_CameraImage.GetCameraImageData(
            _pxrCameraId, imageId, out var rawData);
        if (dr != PxrResult.SUCCESS)
        {
            PXR_CameraImage.ReleaseCameraImage(
                _pxrCameraId, imageId);
            Debug.LogWarning("[PicoCameraCapture] PXR GetCameraImageData 失败，回退");
            onComplete?.Invoke(CaptureFallback());
            yield break;
        }

        int w = (int)rawData.width;
        int h = (int)rawData.height;
        int bufSize = (int)rawData.bufferSize;

        if (bufSize <= 0 || rawData.buffer == IntPtr.Zero)
        {
            PXR_CameraImage.ReleaseCameraImage(
                _pxrCameraId, imageId);
            Debug.LogWarning("[PicoCameraCapture] PXR 无效 buffer，回退");
            onComplete?.Invoke(CaptureFallback());
            yield break;
        }

        var rawBytes = new byte[bufSize];
        Marshal.Copy(rawData.buffer, rawBytes, 0, bufSize);
        PXR_CameraImage.ReleaseCameraImage(
            _pxrCameraId, imageId);

        yield return ImageFromBytes(rawBytes, w, h, onComplete);
    }

    // ============================================================
    // 图像处理
    // ============================================================
    private IEnumerator ImageFromBytes(byte[] data, int w, int h, System.Action<string> onComplete)
    {
        yield return null; // 主线程安全

        try
        {
            // 检查全零
            bool allZero = true;
            int checkLen = Math.Min(data.Length, 64 * 1024);
            for (int i = 0; i < checkLen && allZero; i++)
            {
                if (data[i] != 0) allZero = false;
            }
            if (allZero)
            {
                Debug.LogError("[PicoCameraCapture] 帧数据全为0，回退");
                onComplete?.Invoke(CaptureFallback());
                yield break;
            }

            // 重建 Texture2D（尺寸可能变化）
            if (_workTex == null || _workTex.width != w || _workTex.height != h)
            {
                if (_workTex != null) Destroy(_workTex);
                _workTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            }

            _workTex.LoadRawTextureData(data);
            _workTex.Apply();

            var jpg = _workTex.EncodeToJPG(jpegQuality);
            if (jpg == null || jpg.Length == 0)
            {
                Debug.LogWarning("[PicoCameraCapture] JPEG 编码失败，回退");
                onComplete?.Invoke(CaptureFallback());
                yield break;
            }

            var b64 = Convert.ToBase64String(jpg);
            Debug.Log($"[PicoCameraCapture] 成功: {w}x{h} jpg={jpg.Length / 1024}KB");
            onComplete?.Invoke(b64);
        }
        catch (Exception e)
        {
            Debug.LogError($"[PicoCameraCapture] 图像处理异常: {e.Message}");
            onComplete?.Invoke(CaptureFallback());
        }
    }

    // ============================================================
    // Unity 相机回退
    // ============================================================
    private string CaptureFallback()
    {
        if (_fallbackCamera == null)
        {
            _fallbackCamera = Camera.main;
            if (_fallbackCamera == null) return null;
        }

        try
        {
            var w = captureWidth > 0 ? captureWidth : 512;
            var h = Mathf.RoundToInt(w * (Screen.height / (float)Screen.width));

            var rt = RenderTexture.GetTemporary(w, h, 24, RenderTextureFormat.ARGB32);
            var prevRT = _fallbackCamera.targetTexture;
            var prevActive = RenderTexture.active;

            _fallbackCamera.targetTexture = rt;
            _fallbackCamera.Render();
            RenderTexture.active = rt;

            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            tex.Apply();

            _fallbackCamera.targetTexture = prevRT;
            RenderTexture.active = prevActive;
            RenderTexture.ReleaseTemporary(rt);

            var bytes = tex.EncodeToJPG(jpegQuality);
            Destroy(tex);
            return Convert.ToBase64String(bytes);
        }
        catch
        {
            return null;
        }
    }

    // ============================================================
    // 清理
    // ============================================================
    private void OnDestroy()
    {
        _ready = false;
        isAvailable = false;

        // 停止 PXR 相机捕获并释放资源（文档步骤 10-11）
        if (_currentMode == CaptureMode.PXR_CameraImage && _pxrSessionReady)
        {
            Debug.Log("[PicoCameraCapture] 清理 PXR 相机资源...");
            PXR_CameraImage.EndCameraCapture(_pxrCameraId);
            PXR_CameraImage.DestroyCameraCaptureSession(_pxrCameraId);
            PXR_CameraImage.DestroyCameraDevice(_pxrCameraId);
            _pxrSessionReady = false;
        }

        if (_workTex != null)
        {
            Destroy(_workTex);
            _workTex = null;
        }
    }
}
