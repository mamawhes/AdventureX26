using System;
using System.Text;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;

[Serializable]
public class DrawPointRequest
{
    public string image;
    public int x;
    public int y;
}

[Serializable]
public class DrawPointResponse
{
    public string image;
}

public class ImageUploader : MonoBehaviour
{
    [SerializeField] private string serverUrl = "http://127.0.0.1:8000";
    [SerializeField] private int pointX = 100;
    [SerializeField] private int pointY = 100;
    [SerializeField] private RawImage displayImage;

    public async UniTask CaptureAndUpload()
    {
        // 等待渲染完成
        await UniTask.WaitForEndOfFrame(this);

        // 截取屏幕
        Texture2D screenshot = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
        screenshot.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
        screenshot.Apply();

        // 转为base64
        byte[] bytes = screenshot.EncodeToPNG();
        string base64 = Convert.ToBase64String(bytes);
        Destroy(screenshot);

        // 发送请求
        DrawPointRequest req = new DrawPointRequest
        {
            image = base64,
            x = pointX,
            y = pointY
        };
        string json = JsonUtility.ToJson(req);

        using UnityWebRequest request = new UnityWebRequest($"{serverUrl}/draw-point", "POST");
        request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json));
        request.downloadHandler = new DownloadHandlerBuffer();
        request.SetRequestHeader("Content-Type", "application/json");

        await request.SendWebRequest();

        if (request.result == UnityWebRequest.Result.Success)
        {
            DrawPointResponse response = JsonUtility.FromJson<DrawPointResponse>(request.downloadHandler.text);
            byte[] resultBytes = Convert.FromBase64String(response.image);

            Texture2D texture = new Texture2D(2, 2);
            texture.LoadImage(resultBytes);
            displayImage.texture = texture;
        }
        else
        {
            Debug.LogError($"请求失败: {request.error}");
        }
    }

    private void Start()
    {
        UniTask.Create(async () =>
        {
            await UniTask.Delay(3000);
            await CaptureAndUpload();
        });
    }
}
