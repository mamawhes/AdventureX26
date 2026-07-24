using System.IO;
using System.Xml;
using UnityEditor;
using UnityEditor.Android;
using UnityEngine;

/// <summary>
/// 构建后处理：在最终 AndroidManifest.xml 中添加 CAMERA 权限
/// PXR_CameraImage 需要此权限才能获取透视相机画面
/// </summary>
public class AddCameraPermission : IPostGenerateGradleAndroidProject
{
    public int callbackOrder => 0;

    public void OnPostGenerateGradleAndroidProject(string basePath)
    {
        // 目标：unityLibrary/src/main/AndroidManifest.xml
        var manifestPath = Path.Combine(basePath, "src", "main", "AndroidManifest.xml");
        if (!File.Exists(manifestPath))
        {
            Debug.LogWarning($"[AddCameraPermission] 未找到 AndroidManifest: {manifestPath}");
            return;
        }

        var doc = new XmlDocument();
        doc.Load(manifestPath);

        var manifestNode = doc.SelectSingleNode("/manifest");
        if (manifestNode == null)
        {
            Debug.LogWarning("[AddCameraPermission] AndroidManifest 缺少 /manifest 节点");
            return;
        }

        // 检查是否已存在 CAMERA 权限
        var existing = doc.SelectSingleNode(
            "/manifest/uses-permission[@android:name='android.permission.CAMERA']",
            CreateNsMgr(doc));
        if (existing != null)
        {
            Debug.Log("[AddCameraPermission] CAMERA 权限已存在，跳过");
            return;
        }

        // 添加 <uses-permission android:name="android.permission.CAMERA" />
        var permElement = doc.CreateElement("uses-permission");
        permElement.SetAttribute("name", "http://schemas.android.com/apk/res/android",
            "android.permission.CAMERA");

        // 插入到第一个子节点前（保持与 Unity 生成风格一致）
        var firstChild = manifestNode.FirstChild;
        if (firstChild != null)
            manifestNode.InsertBefore(permElement, firstChild);
        else
            manifestNode.AppendChild(permElement);

        // 保存
        doc.Save(manifestPath);
        Debug.Log("[AddCameraPermission] 已添加 android.permission.CAMERA 到 AndroidManifest");
    }

    private static XmlNamespaceManager CreateNsMgr(XmlDocument doc)
    {
        var mgr = new XmlNamespaceManager(doc.NameTable);
        mgr.AddNamespace("android", "http://schemas.android.com/apk/res/android");
        return mgr;
    }
}
