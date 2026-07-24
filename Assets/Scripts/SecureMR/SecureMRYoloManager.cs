using System.Collections.Generic;
using Unity.XR.PXR;
using Unity.XR.PXR.SecureMR;
using UnityEngine;

/// <summary>
/// SecureMR YOLO 检测管理器
///
/// 使用场景中已配置好的 SecureMRProvider + Pipeline 可视化配置。
/// 负责启动 Pipeline Runner 并将检测结果分发给消费者。
/// </summary>
public class SecureMRYoloManager : MonoBehaviour
{
    [Header("SecureMR 配置")]
    public PXR_SecureMRProvider provider;

    [Header("Pipeline 执行频率")]
    public double inferencePeriod = 0.1; // 每 0.1 秒推理一次（~10 FPS）

    [Header("检测结果")]
    public DetectResultEvent onDetectResult;

    // ─── Pipeline 运行器 ───
    private PXR_SecureMRPipelineRunner runner;

    [System.Serializable]
    public class DetectionResult
    {
        public string label; // 类别名称
        public float confidence;
        public Rect rect; // 2D 检测框（归一化坐标）
        public Vector3 worldPosition; // 3D 世界坐标（如可用）
    }

    [System.Serializable]
    public class DetectResultEvent : UnityEngine.Events.UnityEvent<List<DetectionResult>> { }

    void Start()
    {
        // 1. 确保 Video SeeThrough 已开启
        PXR_Manager.EnableVideoSeeThrough = true;

        // 2. 查找场景中已有的 SecureMRProvider
        if (provider == null)
            provider = FindObjectOfType<PXR_SecureMRProvider>();

        if (provider == null)
        {
            Debug.LogError("[SecureMRYoloManager] 场景中未找到 PXR_SecureMRProvider，请确保 SecureMRProvider prefab 已添加到场景");
            return;
        }

        // 3. 启动 Pipeline Runner
        StartRunner();
    }

    void StartRunner()
    {
        var runnerGO = new GameObject("PipelineRunner");
        runnerGO.transform.SetParent(transform);
        runner = runnerGO.AddComponent<PXR_SecureMRPipelineRunner>();
    }

    void OnDestroy()
    {
        if (runner != null)
            Destroy(runner.gameObject);
    }
}
