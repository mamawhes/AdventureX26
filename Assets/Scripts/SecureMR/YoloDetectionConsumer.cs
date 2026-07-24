using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// YOLO 检测结果消费者
///
/// 将 SecureMR YOLO 检测结果连接到 RobotVRController 等游戏逻辑。
/// 例如：检测到"人"时停止机器狗，检测到"车"时跟踪等。
/// </summary>
public class YoloDetectionConsumer : MonoBehaviour
{
    [Header("检测过滤")]
    public float minConfidence = 0.5f;
    public string[] trackLabels = { "person", "car" }; // 关注的类别

    [Header("动作响应")]
    public RobotVRController robotController;

    private void Awake()
    {
        // 自动查找 RobotVRController
        if (robotController == null)
            robotController = FindObjectOfType<RobotVRController>();
    }

    /// <summary>
    /// 由 SecureMRYoloManager 调用的检测结果回调
    /// </summary>
    public void OnDetectionResult(List<SecureMRYoloManager.DetectionResult> results)
    {
        if (results == null || results.Count == 0)
            return;

        foreach (var det in results)
        {
            if (det.confidence < minConfidence)
                continue;

            // 过滤关注的类别
            foreach (var label in trackLabels)
            {
                if (det.label.Equals(label, System.StringComparison.OrdinalIgnoreCase))
                {
                    OnTargetDetected(det);
                    break;
                }
            }
        }
    }

    void OnTargetDetected(SecureMRYoloManager.DetectionResult det)
    {
        Debug.Log($"[YOLO] 检测到 {det.label}，置信度: {det.confidence:F2}");

        switch (det.label.ToLower())
        {
            case "person":
                // 检测到人 → 停止机器狗
                robotController?.EmergencyStop();
                break;

            case "car":
                // 检测到车 → 转向跟踪
                // TODO: 实现转向逻辑
                break;

            default:
                break;
        }
    }
}
