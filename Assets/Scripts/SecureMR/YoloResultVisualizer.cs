using UnityEngine;
using Unity.XR.PXR;
using Unity.XR.PXR.SecureMR;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;

/// <summary>
/// YOLO 检测结果可视化：从 NMS GlobalTensor 读取检测结果，在 VR 场景中绘制边界框。
///
/// 依赖 SecureMRPipelineAutoWire 提供的 GlobalTensor 引用。
/// </summary>
public class YoloResultVisualizer : MonoBehaviour
{
    [Header("检测参数")]
    [Range(0f, 1f)]
    public float confidenceThreshold = 0.5f;

    [Header("可视化")]
    public float displayDistance = 3f;       // 框的显示距离（米）
    public float boxScaleMultiplier = 1.5f;  // 框尺寸缩放
    public float readInterval = 0.1f;         // 读取检测结果的间隔（秒）
    public Material boxMaterial;              // 框的材质（可选，不设置则用默认）

    [Header("调试")]
    public bool logDetections = true;

    private SecureMRPipelineAutoWire autoWire;
    private PXR_SecureMRGlobalTensor gtScores;
    private PXR_SecureMRGlobalTensor gtBoxes;
    private FieldInfo tensorField;
    private Transform camTransform;
    private Camera mainCamera;

    private List<GameObject> activeMarkers = new List<GameObject>();
    private List<GameObject> markerPool = new List<GameObject>();
    private Material defaultMaterial;
    private float lastReadTime;

    void Start()
    {
        mainCamera = Camera.main;
        if (mainCamera != null)
            camTransform = mainCamera.transform;

        autoWire = FindObjectOfType<SecureMRPipelineAutoWire>();
        if (autoWire == null)
        {
            Debug.LogError("[YoloVisualizer] 未找到 SecureMRPipelineAutoWire");
            return;
        }

        gtScores = autoWire.GlobalTensorScores;
        gtBoxes = autoWire.GlobalTensorBoxes;

        if (gtScores == null || gtBoxes == null)
        {
            Debug.LogError("[YoloVisualizer] GlobalTensor 引用为空，请检查 AutoWire 配置");
            return;
        }

        // 反射获取 internal tensor 字段
        tensorField = typeof(PXR_SecureMRTensor).GetField("tensor",
            BindingFlags.NonPublic | BindingFlags.Instance);

        // 创建默认材质
        if (boxMaterial == null)
        {
            var shader = Shader.Find("Unlit/Color");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            defaultMaterial = new Material(shader);
        }

        Debug.Log("[YoloVisualizer] 初始化完成");
    }

    void Update()
    {
        if (gtScores == null || gtBoxes == null) return;

        if (Time.time - lastReadTime >= readInterval)
        {
            lastReadTime = Time.time;
            _ = ReadAndVisualizeAsync();
        }
    }

    async Task ReadAndVisualizeAsync()
    {
        try
        {
            var coreScoreTensor = tensorField.GetValue(gtScores) as Tensor;
            var coreBoxTensor = tensorField.GetValue(gtBoxes) as Tensor;

            if (coreScoreTensor == null || coreBoxTensor == null) return;

            // 并行读取两个 Tensor
            var scoresTask = Readback.ReadbackBufferAsync<float>(coreScoreTensor);
            var boxesTask = Readback.ReadbackBufferAsync<float>(coreBoxTensor);

            await Task.WhenAll(scoresTask, boxesTask);

            var scores = scoresTask.Result;
            var boxes = boxesTask.Result;

            if (scores == null || boxes == null || scores.Length == 0 || boxes.Length == 0)
                return;

            // 在主线程更新标记
            UnityMainThreadDispatcher.Enqueue(() => UpdateMarkers(scores, boxes));
        }
        catch (System.Exception ex)
        {
            Debug.LogWarning($"[YoloVisualizer] 读取检测结果异常: {ex.Message}");
        }
    }

    void UpdateMarkers(float[] scores, float[] boxes)
    {
        if (camTransform == null) return;

        int numDetections = Mathf.Min(scores.Length, 100); // 最多 100 个检测
        int boxesPerDetection = 4; // [cx, cy, w, h] or [x1, y1, x2, y2]

        // 确保 marker 对象池足够
        while (markerPool.Count < numDetections)
        {
            var marker = CreateMarker();
            marker.SetActive(false);
            markerPool.Add(marker);
        }

        activeMarkers.Clear();
        int activeIdx = 0;

        for (int i = 0; i < numDetections; i++)
        {
            float score = scores[i];
            if (score < confidenceThreshold) continue;

            int boxOffset = i * boxesPerDetection;
            if (boxOffset + 3 >= boxes.Length) break;

            float b0 = boxes[boxOffset];
            float b1 = boxes[boxOffset + 1];
            float b2 = boxes[boxOffset + 2];
            float b3 = boxes[boxOffset + 3];

            // YOLO 格式 [cx, cy, w, h] 归一化坐标
            float cx = b0;
            float cy = b1;
            float w = b2;
            float h = b3;

            // 如果值超出 [0,1] 范围，可能是像素坐标，归一化
            if (cx > 1f || cy > 1f || w > 1f || h > 1f)
            {
                // 假设输入分辨率 640x640
                cx /= 640f;
                cy /= 640f;
                w /= 640f;
                h /= 640f;
            }

            // 计算世界空间位置
            Vector3 worldPos = NormalizedToWorld(cx, cy, displayDistance);

            // 计算框的世界空间尺寸
            float boxWorldW = w * GetVisibleWidth(displayDistance) * boxScaleMultiplier;
            float boxWorldH = h * GetVisibleHeight(displayDistance) * boxScaleMultiplier;

            // 获取或创建 marker
            if (activeIdx >= markerPool.Count)
            {
                var extra = CreateMarker();
                markerPool.Add(extra);
            }

            var marker = markerPool[activeIdx];
            marker.SetActive(true);

            // 设置位置（让 quad 面朝相机）
            marker.transform.position = worldPos;
            if (camTransform != null)
                marker.transform.rotation = camTransform.rotation;

            // 设置缩放
            marker.transform.localScale = new Vector3(boxWorldW, boxWorldH, 0.01f);

            // 颜色：根据置信度从红→黄→绿
            var mat = marker.GetComponent<MeshRenderer>().material;
            mat.color = ScoreToColor(score);

            activeMarkers.Add(marker);
            activeIdx++;

            if (logDetections && activeIdx <= 3)
            {
                Debug.Log($"[YoloVisualizer] 检测 #{i}: score={score:F3}, box=[{cx:F3},{cy:F3},{w:F3},{h:F3}], world={worldPos}");
            }
        }

        // 隐藏多余的 marker
        for (int i = activeIdx; i < markerPool.Count; i++)
        {
            if (markerPool[i] != null)
                markerPool[i].SetActive(false);
        }
    }

    GameObject CreateMarker()
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
        go.name = "DetectionMarker";

        // 设置材质
        var renderer = go.GetComponent<MeshRenderer>();
        var mat = new Material(boxMaterial != null ? boxMaterial : defaultMaterial);
        mat.color = UnityEngine.Color.green;

        // 透明 + 线框效果（用标准不透明 quad + 颜色代替）
        // 将渲染模式设为 Fade 以支持透明度
        SetMaterialTransparent(mat);
        renderer.material = mat;

        // 去掉碰撞体
        var collider = go.GetComponent<MeshCollider>();
        if (collider != null) Destroy(collider);

        return go;
    }

    void SetMaterialTransparent(Material mat)
    {
        mat.SetFloat("_Mode", 2); // Fade
        mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        mat.SetInt("_ZWrite", 0);
        mat.DisableKeyword("_ALPHATEST_ON");
        mat.EnableKeyword("_ALPHABLEND_ON");
        mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        mat.renderQueue = 3000;
    }

    /// <summary>
    /// 将归一化图像坐标转换为世界空间位置（面朝相机，固定距离）
    /// </summary>
    Vector3 NormalizedToWorld(float cx, float cy, float distance)
    {
        float visibleW = GetVisibleWidth(distance);
        float visibleH = GetVisibleHeight(distance);

        // 将归一化坐标 [0,1] 映射到 [-visibleW/2, visibleW/2]
        float worldX = (cx - 0.5f) * visibleW;
        float worldY = (0.5f - cy) * visibleH; // Y 轴翻转

        // 基于相机朝向计算位置
        Vector3 pos = camTransform.position
            + camTransform.forward * distance
            + camTransform.right * worldX
            + camTransform.up * worldY;

        return pos;
    }

    float GetVisibleWidth(float distance)
    {
        if (mainCamera == null) return distance;
        float fovRad = mainCamera.fieldOfView * Mathf.Deg2Rad;
        float visibleH = 2f * distance * Mathf.Tan(fovRad * 0.5f);
        return visibleH * mainCamera.aspect;
    }

    float GetVisibleHeight(float distance)
    {
        if (mainCamera == null) return distance;
        float fovRad = mainCamera.fieldOfView * Mathf.Deg2Rad;
        return 2f * distance * Mathf.Tan(fovRad * 0.5f);
    }

    UnityEngine.Color ScoreToColor(float score)
    {
        if (score > 0.7f) return new UnityEngine.Color(0, 1, 0, 0.4f);       // 绿色 高置信
        if (score > 0.4f) return new UnityEngine.Color(1, 1, 0, 0.4f);       // 黄色 中等
        return new UnityEngine.Color(1, 0, 0, 0.4f);                          // 红色 低置信
    }

    void OnDestroy()
    {
        // 清理对象池
        foreach (var m in markerPool)
        {
            if (m != null) Destroy(m);
        }
        markerPool.Clear();
        activeMarkers.Clear();

        if (defaultMaterial != null)
            Destroy(defaultMaterial);
    }
}

/// <summary>
/// 简易主线程调度器，用于将异步回调的结果调度回主线程执行。
/// </summary>
public class UnityMainThreadDispatcher : MonoBehaviour
{
    private static UnityMainThreadDispatcher instance;
    private static readonly Queue<System.Action> executionQueue = new Queue<System.Action>();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Initialize()
    {
        if (instance == null)
        {
            var go = new GameObject("UnityMainThreadDispatcher");
            go.hideFlags = HideFlags.HideAndDontSave;
            instance = go.AddComponent<UnityMainThreadDispatcher>();
            DontDestroyOnLoad(go);
        }
    }

    void Update()
    {
        lock (executionQueue)
        {
            while (executionQueue.Count > 0)
            {
                executionQueue.Dequeue()?.Invoke();
            }
        }
    }

    public static void Enqueue(System.Action action)
    {
        lock (executionQueue)
        {
            executionQueue.Enqueue(action);
        }
    }
}
