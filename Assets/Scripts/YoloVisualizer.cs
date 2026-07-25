using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// YOLO 检测结果的 VR 可视化（World Space Canvas，符合 PICO UI 规范）
/// 用法：
///   1. 挂载到任意物体，把 YoloDetector 拖到 detector 字段
///   2. 可选：拖入自己摆好位置的 World Space Canvas；
///      不指定则自动在正前方 1.5m 创建一个
///   3. 画布包含：相机预览 RawImage + 检测框（UI 边框 + 文字标签）
/// </summary>
public class YoloVisualizer : MonoBehaviour
{
    [Header("Refs")]
    public YoloDetector detector;

    [Tooltip("可选：已摆好位置的 World Space Canvas。留空则自动创建")]
    public Canvas canvas;

    [Header("Layout")]
    [Tooltip("预览面板宽度（米）")]
    public float panelWidth = 1.0f;

    [Tooltip("自动创建画布时与相机的距离（米）")]
    public float distanceFromCamera = 1.5f;

    [Tooltip("检测框颜色")]
    public Color boxColor = new Color(0.2f, 1f, 0.2f, 1f);

    [Tooltip("检测框线宽（画布像素）")]
    public float boxThickness = 3f;

    [Tooltip("是否显示相机预览画面")]
    public bool showPreview = true;

    // ─── 内部 ───
    private RectTransform _panel;      // 与预览图同比例的容器
    private RawImage _preview;
    private int _activeBoxes;

    private class BoxUI
    {
        public RectTransform root;
        public RectTransform top, bottom, left, right;
        public Text label;
    }
    private readonly List<BoxUI> _boxes = new List<BoxUI>();

    private void Start()
    {
        if (detector == null) detector = FindObjectOfType<YoloDetector>();
        if (detector == null)
        {
            Debug.LogError("[YoloVisualizer] 未找到 YoloDetector");
            enabled = false;
            return;
        }

        BuildCanvas();
        detector.OnDetections += OnDetections;
    }

    private void OnDestroy()
    {
        if (detector != null) detector.OnDetections -= OnDetections;
    }

    // ============================================================
    // 画布构建
    // ============================================================
    private void BuildCanvas()
    {
        if (canvas == null)
        {
            var go = new GameObject("YoloCanvas");
            canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            go.AddComponent<CanvasScaler>();
            go.AddComponent<GraphicRaycaster>();

            // 放到主相机正前方
            var cam = Camera.main;
            Vector3 fwd = cam != null ? cam.transform.forward : Vector3.forward;
            fwd.y = 0;
            fwd.Normalize();
            Vector3 pos = (cam != null ? cam.transform.position : Vector3.zero) + fwd * distanceFromCamera;
            pos.y = cam != null ? cam.transform.position.y : 1.5f;
            go.transform.position = pos;
            go.transform.rotation = Quaternion.LookRotation(fwd);
        }

        var canvasRect = canvas.GetComponent<RectTransform>();
        // 画布像素尺寸：1米 = 1000 像素
        float canvasH = panelWidth * 0.75f; // 4:3 默认，收到帧后按实际比例调整
        canvasRect.sizeDelta = new Vector2(panelWidth * 1000f, canvasH * 1000f);
        canvasRect.localScale = Vector3.one * 0.001f; // 1000 px = 1 m

        // 预览 RawImage
        var previewGo = new GameObject("Preview", typeof(RectTransform), typeof(RawImage));
        previewGo.transform.SetParent(canvas.transform, false);
        _preview = previewGo.GetComponent<RawImage>();
        _preview.color = showPreview ? Color.white : new Color(0, 0, 0, 0.3f);
        _preview.raycastTarget = false;
        _panel = previewGo.GetComponent<RectTransform>();
        _panel.anchorMin = Vector2.zero;
        _panel.anchorMax = Vector2.one;
        _panel.offsetMin = Vector2.zero;
        _panel.offsetMax = Vector2.zero;
    }

    // ============================================================
    // 检测结果更新
    // ============================================================
    private void OnDetections(List<YoloDetector.Detection> detections, Texture2D frame)
    {
        if (frame == null) return;

        // 更新预览
        if (_preview != null) _preview.texture = frame;

        // 按帧实际比例调整画布
        float aspect = frame.height / (float)frame.width;
        var canvasRect = canvas.GetComponent<RectTransform>();
        canvasRect.sizeDelta = new Vector2(panelWidth * 1000f, panelWidth * aspect * 1000f);

        // 面板像素尺寸（用于坐标映射）
        float pw = canvasRect.sizeDelta.x;
        float ph = canvasRect.sizeDelta.y;

        // 隐藏上次的框
        for (int i = 0; i < _activeBoxes; i++)
            _boxes[i].root.gameObject.SetActive(false);
        _activeBoxes = 0;

        foreach (var d in detections)
        {
            var box = GetBox(_activeBoxes);
            _activeBoxes++;

            // 原图像素坐标 (y 向下) → UI 局部坐标 (y 向上)
            float x = d.box.x / frame.width * pw;
            float yTop = d.box.y / frame.height * ph;
            float w = d.box.width / frame.width * pw;
            float h = d.box.height / frame.height * ph;

            var rt = box.root;
            rt.anchoredPosition = new Vector2(x, -yTop); // 以面板左上角为原点（下方用 anchor 处理）
            rt.sizeDelta = new Vector2(w, h);

            // 边框
            SetEdge(box.top,    0, 0,     w, boxThickness);
            SetEdge(box.bottom, 0, -h + boxThickness, w, boxThickness);
            SetEdge(box.left,   0, 0,     boxThickness, h);
            SetEdge(box.right,  w - boxThickness, 0, boxThickness, h);

            box.label.text = $"{d.label} {d.confidence:F2}";

            rt.gameObject.SetActive(true);
        }
    }

    private void SetEdge(RectTransform edge, float x, float y, float w, float h)
    {
        edge.anchoredPosition = new Vector2(x, y);
        edge.sizeDelta = new Vector2(w, h);
    }

    // ============================================================
    // 检测框对象池
    // ============================================================
    private BoxUI GetBox(int index)
    {
        while (_boxes.Count <= index)
            _boxes.Add(CreateBox());
        return _boxes[index];
    }

    private BoxUI CreateBox()
    {
        var box = new BoxUI();

        var rootGo = new GameObject($"Box{_boxes.Count}", typeof(RectTransform));
        rootGo.transform.SetParent(_panel, false);
        box.root = rootGo.GetComponent<RectTransform>();
        // 锚点：面板左上角
        box.root.anchorMin = new Vector2(0, 1);
        box.root.anchorMax = new Vector2(0, 1);
        box.root.pivot = new Vector2(0, 1);

        box.top    = CreateEdge(box.root, "top");
        box.bottom = CreateEdge(box.root, "bottom");
        box.left   = CreateEdge(box.root, "left");
        box.right  = CreateEdge(box.root, "right");

        // 标签
        var labelGo = new GameObject("Label", typeof(RectTransform), typeof(Text));
        labelGo.transform.SetParent(box.root, false);
        box.label = labelGo.GetComponent<Text>();
        box.label.font = GetBuiltinFont();
        box.label.fontSize = 24;
        box.label.color = boxColor;
        box.label.raycastTarget = false;
        var lrt = labelGo.GetComponent<RectTransform>();
        lrt.anchorMin = new Vector2(0, 1);
        lrt.anchorMax = new Vector2(0, 1);
        lrt.pivot = new Vector2(0, 1);
        lrt.anchoredPosition = new Vector2(0, boxThickness + 2);
        lrt.sizeDelta = new Vector2(400, 32);

        rootGo.SetActive(false);
        return box;
    }

    private RectTransform CreateEdge(RectTransform parent, string name)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var img = go.GetComponent<Image>();
        img.color = boxColor;
        img.raycastTarget = false;
        var rt = go.GetComponent<RectTransform>();
        rt.anchorMin = new Vector2(0, 1);
        rt.anchorMax = new Vector2(0, 1);
        rt.pivot = new Vector2(0, 0);
        return rt;
    }

    private static Font GetBuiltinFont()
    {
        // Unity 2022+ 用 LegacyRuntime.ttf，旧版用 Arial.ttf
        var f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (f == null) f = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return f;
    }
}
