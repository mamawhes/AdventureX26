using System;
using System.Collections.Generic;
using UnityEngine;
using Unity.Sentis;

/// <summary>
/// 基于 Unity Sentis 的 YOLO (ONNX) 目标检测
/// 模型放在 Assets/Resources/best.onnx
/// 用法：
///   1. 挂载到场景物体
///   2. 调用 Detect(Texture2D) 或 DetectFromCamera()
///   3. 结果通过 OnDetections 事件返回
/// </summary>
public class YoloDetector : MonoBehaviour
{
    [Header("Model")]
    [Tooltip("Resources 下的模型名（不含扩展名）")]
    public string modelName = "best";

    [Tooltip("模型输入尺寸（YOLO 通常是 640 或 320）")]
    public int inputSize = 640;

    [Header("Thresholds")]
    [Range(0.01f, 1f)] public float confidenceThreshold = 0.25f;
    [Range(0.01f, 1f)] public float iouThreshold = 0.45f;

    [Header("Labels")]
    [Tooltip("类别名，顺序需与训练时一致。数量不符时用 class_i 代替")]
    public string[] classNames = new string[0];

    [Header("Camera Source (Optional)")]
    [Tooltip("可选：从 PicoCameraCapture 取最新帧做检测")]
    public PicoCameraCapture cameraCapture;

    [Header("Status")]
    public bool isReady;
    public string statusMessage = "未初始化";
    public float lastInferenceMs;

    public struct Detection
    {
        public Rect box;          // 原图坐标系下的像素框 (x, y 为左上角)
        public int classId;
        public string label;
        public float confidence;
    }

    public event Action<List<Detection>, Texture2D> OnDetections;

    private Model _model;
    private Worker _worker;
    private TensorShape _inputShape;
    private bool _inferenceRunning;
    private readonly List<Detection> _results = new List<Detection>();

    private void Start()
    {
        try
        {
            var asset = Resources.Load<ModelAsset>(modelName);
            if (asset == null)
            {
                statusMessage = $"未找到模型 Resources/{modelName}.onnx";
                Debug.LogError($"[YoloDetector] {statusMessage}");
                return;
            }

            _model = ModelLoader.Load(asset);

            // 打印模型输入输出信息，便于确认尺寸/排布
            foreach (var input in _model.inputs)
                Debug.Log($"[YoloDetector] 输入: {input.name} shape={input.shape}");
            foreach (var output in _model.outputs)
                Debug.Log($"[YoloDetector] 输出: {output}");

            // GPU 优先，失败回退 CPU
            try
            {
                _worker = new Worker(_model, BackendType.GPUCompute);
                Debug.Log("[YoloDetector] 使用 GPUCompute 后端");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[YoloDetector] GPUCompute 失败，回退 CPU: {e.Message}");
                _worker = new Worker(_model, BackendType.CPU);
            }

            _inputShape = _model.inputs[0].shape.ToTensorShape();
            // 如果模型是动态尺寸，读取固定值
            int h = _inputShape[2];
            if (h > 0 && h != inputSize)
            {
                inputSize = h;
                Debug.Log($"[YoloDetector] 从模型读取输入尺寸: {inputSize}");
            }

            isReady = true;
            statusMessage = "就绪";
            Debug.Log($"[YoloDetector] 初始化完成 input={inputSize}x{inputSize}");
        }
        catch (Exception e)
        {
            statusMessage = $"初始化失败: {e.Message}";
            Debug.LogError($"[YoloDetector] {e}");
        }
    }

    /// <summary>
    /// 对传入纹理执行检测（主线程同步，注意帧率影响）
    /// </summary>
    public List<Detection> Detect(Texture2D source)
    {
        _results.Clear();
        if (!isReady || source == null || _inferenceRunning) return _results;

        _inferenceRunning = true;
        float t0 = Time.realtimeSinceStartup;

        try
        {
            // 预处理：缩放到 inputSize x inputSize，3 通道 RGB
            var transform = new TextureTransform().SetDimensions(inputSize, inputSize, 3);
            using var inputTensor = TextureConverter.ToTensor(source, transform);

            _worker.Schedule(inputTensor);

            using var output = _worker.PeekOutput() as Tensor<float>;
            if (output == null)
            {
                Debug.LogWarning("[YoloDetector] 输出为空");
                return _results;
            }
            using var readable = output.ReadbackAndClone() as Tensor<float>;

            ParseOutput(readable, source.width, source.height);
        }
        catch (Exception e)
        {
            Debug.LogError($"[YoloDetector] 推理异常: {e.Message}");
        }
        finally
        {
            _inferenceRunning = false;
            lastInferenceMs = (Time.realtimeSinceStartup - t0) * 1000f;
        }

        OnDetections?.Invoke(_results, source);
        return _results;
    }

    /// <summary>
    /// 便捷入口：从 PicoCameraCapture 的工作纹理取图检测
    /// 注意：PicoCameraCapture 需要暴露最新帧纹理（见下方 TryGetFrameTexture）
    /// </summary>
    public List<Detection> DetectFromCamera()
    {
        if (cameraCapture == null)
        {
            Debug.LogWarning("[YoloDetector] 未指定 cameraCapture");
            return _results;
        }
        var tex = cameraCapture.GetLatestFrameTexture();
        if (tex == null)
        {
            Debug.LogWarning("[YoloDetector] 无可用相机帧");
            return _results;
        }
        return Detect(tex);
    }

    // ============================================================
    // 输出解析：支持 YOLOv8 格式 [1, 4+numClasses, numAnchors]
    // ============================================================
    private void ParseOutput(Tensor<float> output, int srcW, int srcH)
    {
        var shape = output.shape;
        Debug.Log($"[YoloDetector] 输出 shape={shape}");

        if (shape.rank != 3)
        {
            Debug.LogWarning($"[YoloDetector] 暂不支持的输出 rank={shape.rank}");
            return;
        }

        int dim1 = shape[1];   // 通常是 4+numClasses
        int dim2 = shape[2];   // 通常是 numAnchors

        // YOLOv8: [1, channels, anchors]，通道数远小于 anchor 数
        // 如果反过来则转置处理
        bool channelsFirst = dim1 < dim2;
        int numChannels = channelsFirst ? dim1 : dim2;
        int numAnchors  = channelsFirst ? dim2 : dim1;
        int numClasses  = numChannels - 4;

        if (numClasses <= 0)
        {
            Debug.LogWarning($"[YoloDetector] 解析失败 numChannels={numChannels}");
            return;
        }

        var data = output.DownloadToArray();

        float scaleX = srcW / (float)inputSize;
        float scaleY = srcH / (float)inputSize;

        var candidates = new List<Detection>();

        for (int i = 0; i < numAnchors; i++)
        {
            // 找最高分类别
            int bestClass = -1;
            float bestScore = 0f;
            for (int c = 0; c < numClasses; c++)
            {
                float s = channelsFirst
                    ? data[(4 + c) * numAnchors + i]
                    : data[i * numChannels + 4 + c];
                if (s > bestScore) { bestScore = s; bestClass = c; }
            }

            if (bestScore < confidenceThreshold) continue;

            float cx = channelsFirst ? data[0 * numAnchors + i] : data[i * numChannels + 0];
            float cy = channelsFirst ? data[1 * numAnchors + i] : data[i * numChannels + 1];
            float w  = channelsFirst ? data[2 * numAnchors + i] : data[i * numChannels + 2];
            float h  = channelsFirst ? data[3 * numAnchors + i] : data[i * numChannels + 3];

            // 映射回原图坐标（输入是等比缩放未加 padding 的情况）
            float x1 = (cx - w / 2f) * scaleX;
            float y1 = (cy - h / 2f) * scaleY;

            candidates.Add(new Detection
            {
                box = new Rect(x1, y1, w * scaleX, h * scaleY),
                classId = bestClass,
                label = GetLabel(bestClass),
                confidence = bestScore
            });
        }

        // NMS
        NonMaxSuppression(candidates, _results);
        Debug.Log($"[YoloDetector] 检出 {_results.Count} 个目标，耗时 {lastInferenceMs:F1}ms");
    }

    private void NonMaxSuppression(List<Detection> candidates, List<Detection> output)
    {
        // 按置信度降序
        candidates.Sort((a, b) => b.confidence.CompareTo(a.confidence));
        var suppressed = new bool[candidates.Count];

        for (int i = 0; i < candidates.Count; i++)
        {
            if (suppressed[i]) continue;
            output.Add(candidates[i]);

            for (int j = i + 1; j < candidates.Count; j++)
            {
                if (suppressed[j]) continue;
                if (candidates[i].classId != candidates[j].classId) continue;
                if (IoU(candidates[i].box, candidates[j].box) > iouThreshold)
                    suppressed[j] = true;
            }
        }
    }

    private static float IoU(Rect a, Rect b)
    {
        float x1 = Mathf.Max(a.xMin, b.xMin);
        float y1 = Mathf.Max(a.yMin, b.yMin);
        float x2 = Mathf.Min(a.xMax, b.xMax);
        float y2 = Mathf.Min(a.yMax, b.yMax);
        float inter = Mathf.Max(0, x2 - x1) * Mathf.Max(0, y2 - y1);
        float union = a.width * a.height + b.width * b.height - inter;
        return union <= 0 ? 0 : inter / union;
    }

    private string GetLabel(int id)
    {
        if (classNames != null && id < classNames.Length) return classNames[id];
        return $"class_{id}";
    }

    [Header("Auto Detect")]
    [Tooltip("自动定时检测（来自 cameraCapture 的帧）")]
    public bool autoDetect = false;

    [Tooltip("自动检测间隔（秒），VR 中建议 0.1-0.3")]
    public float detectInterval = 0.15f;

    private float _nextDetectTime;

    private void Update()
    {
        if (autoDetect && isReady && Time.time >= _nextDetectTime)
        {
            _nextDetectTime = Time.time + detectInterval;
            DetectFromCamera();
        }
    }

    private void OnDestroy()
    {
        _worker?.Dispose();
    }
}
