using UnityEngine;

/// <summary>
/// 小米 MiMo API 全局配置
/// 在 Project 窗口中右键 -> Create -> MiMo Config 创建配置资产
/// </summary>
[CreateAssetMenu(fileName = "MiMoConfig", menuName = "MiMo/Config", order = 1)]
public class MiMoConfig : ScriptableObject
{
    [Tooltip("小米 MiMo API Key (从 platform.xiaomimimo.com 获取)")]
    public string apiKey = "";

    [Tooltip("API 地址")]
    public string apiBase = "https://token-plan-cn.xiaomimimo.com/v1";
}
