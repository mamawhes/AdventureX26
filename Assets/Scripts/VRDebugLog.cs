using UnityEngine;
using UnityEngine.UI;
using System.Collections.Generic;

public class VRDebugLog : MonoBehaviour
{
    [Header("UI References")]
    public Text logText;
    public ScrollRect scrollRect;

    [Header("Settings")]
    public int maxLines = 100;
    public bool showInfo = true;
    public bool showWarning = true;
    public bool showError = true;

    private List<string> logEntries = new List<string>();

    void OnEnable()
    {
        Application.logMessageReceived += HandleLog;
    }

    void OnDisable()
    {
        Application.logMessageReceived -= HandleLog;
    }

    void HandleLog(string logString, string stackTrace, LogType type)
    {
        if (type == LogType.Log && !showInfo) return;
        if (type == LogType.Warning && !showWarning) return;
        if (type == LogType.Error && !showError) return;
        if (type == LogType.Exception && !showError) return;
        if (type == LogType.Assert && !showError) return;

        string color = "white";
        if (type == LogType.Warning) color = "yellow";
        if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert) color = "red";

        string entry = $"<color={color}>[{type}] {logString}</color>";
        logEntries.Add(entry);

        if (logEntries.Count > maxLines)
        {
            logEntries.RemoveAt(0);
        }

        if (logText != null)
        {
            logText.text = string.Join("\n", logEntries);
        }

        if (scrollRect != null)
        {
            Canvas.ForceUpdateCanvases();
            scrollRect.verticalNormalizedPosition = 0f;
        }
    }

    public void ClearLogs()
    {
        logEntries.Clear();
        if (logText != null)
        {
            logText.text = "";
        }
    }
}
