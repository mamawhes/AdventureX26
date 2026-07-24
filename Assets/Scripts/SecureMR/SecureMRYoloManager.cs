using System.Collections.Generic;
using Unity.XR.PXR;
using Unity.XR.PXR.SecureMR;
using UnityEngine;

/// <summary>
/// SecureMR YOLO 检测结果
/// </summary>
[System.Serializable]
public class DetectionResult
{
    public string label;
    public float confidence;
    public Rect rect;
    public Vector3 worldPosition;
}

/// <summary>
/// SecureMR YOLO 检测事件
/// </summary>
[System.Serializable]
public class DetectResultEvent : UnityEngine.Events.UnityEvent<List<DetectionResult>> { }

/// <summary>
/// SecureMR YOLO 检测管理器
///
/// 依赖场景中已配置好的 SecureMRProvider 预制件（含 Pipeline_Inference、Pipeline_NMS、Pipeline_Render），
/// 这些 Pipeline 通过 PXR_SecureMRProvider.Awake() 自动初始化。
/// 本管理器负责启用 Video SeeThrough，并在需要时处理检测结果事件。
/// </summary>
public class SecureMRYoloManager : MonoBehaviour
{
    [Header("SecureMR 配置")]
    public PXR_SecureMRProvider provider;

    [Header("检测结果事件")]
    public DetectResultEvent onDetectResult;

    void Start()
    {
        PXR_Manager.EnableVideoSeeThrough = true;

        if (provider == null)
            provider = FindObjectOfType<PXR_SecureMRProvider>();

        if (provider == null)
        {
            Debug.LogError("[SecureMRYoloManager] 场景中未找到 PXR_SecureMRProvider");
            return;
        }

        Debug.Log("[SecureMRYoloManager] SecureMR 已就绪");
    }
}
