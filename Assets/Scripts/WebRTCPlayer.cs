using System;
using System.Text;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Networking;
using Unity.WebRTC;

/// <summary>
/// WebRTC WHEP 播放器 - 只需配置 WHEP URL 即可播放
/// </summary>
public class WebRTCPlayer : MonoBehaviour
{
    [Header("WHEP Settings")]
    [SerializeField] private string whepUrl = "http://127.0.0.1:8889/obs/whep";

    [Header("UI References")]
    [SerializeField] private RawImage displayImage;

    private RTCPeerConnection peerConnection;
    private string sessionUrl;
    private string localIceUfrag;
    private string localIcePwd;

    private async void Start()
    {
        StartCoroutine(WebRTC.Update());
        await PlayAsync();
    }

    void OnDestroy()
    {
        peerConnection?.Close();
        peerConnection?.Dispose();
    }

    private async UniTask PlayAsync()
    {
        // 创建 PeerConnection
        peerConnection = new RTCPeerConnection();

        // 添加 recvonly transceiver（WHEP 要求）
        RTCRtpTransceiverInit init = new RTCRtpTransceiverInit();
        init.direction = RTCRtpTransceiverDirection.RecvOnly;
        peerConnection.AddTransceiver(TrackKind.Video, init);

        peerConnection.OnTrack = OnTrackReceived;
        peerConnection.OnIceCandidate = OnLocalIceCandidate;

        // 创建 Offer
        var offerOp = peerConnection.CreateOffer();
        await UniTask.WaitUntil(() => offerOp.IsDone);

        var desc = offerOp.Desc;
        var setLocalOp = peerConnection.SetLocalDescription(ref desc);
        await UniTask.WaitUntil(() => setLocalOp.IsDone);

        // 解析本地 ICE 信息
        ParseLocalIceInfo();

        // 发送到 WHEP 服务器
        await SendOfferAsync();
    }

    private void ParseLocalIceInfo()
    {
        string sdp = peerConnection.LocalDescription.sdp;
        foreach (string line in sdp.Split('\n'))
        {
            if (line.StartsWith("a=ice-ufrag:"))
                localIceUfrag = line.Substring(12).Trim();
            else if (line.StartsWith("a=ice-pwd:"))
                localIcePwd = line.Substring(10).Trim();
        }
    }

    private async UniTask SendOfferAsync()
    {
        string sdp = peerConnection.LocalDescription.sdp;
        Debug.Log($"[WebRTCPlayer] 发送 Offer 到: {whepUrl}");
        Debug.Log($"[WebRTCPlayer] Offer SDP:\n{sdp}");

        using var request = new UnityWebRequest(whepUrl, "POST");
        byte[] bodyRaw = Encoding.UTF8.GetBytes(sdp);
        request.uploadHandler = new UploadHandlerRaw(bodyRaw);
        request.downloadHandler = new DownloadHandlerBuffer();
        request.SetRequestHeader("Content-Type", "application/sdp");

        await request.SendWebRequest();

        Debug.Log($"[WebRTCPlayer] HTTP 状态码: {request.responseCode}");
        Debug.Log($"[WebRTCPlayer] Result: {request.result}");

        if (request.result != UnityWebRequest.Result.Success)
        {
            Debug.LogError($"[WebRTCPlayer] WHEP 请求失败: {request.error}");
            Debug.LogError($"[WebRTCPlayer] 服务器响应: {request.downloadHandler.text}");
            return;
        }

        // 获取 Session URL
        sessionUrl = request.GetResponseHeader("Location");
        Debug.Log($"[WebRTCPlayer] Session URL: {sessionUrl}");

        // 获取 Answer SDP
        string answerSdp = request.downloadHandler.text;
        Debug.Log($"[WebRTCPlayer] 收到 Answer SDP:\n{answerSdp}");

        // 设置远端描述
        var answer = new RTCSessionDescription
        {
            type = RTCSdpType.Answer,
            sdp = answerSdp
        };
        var setRemoteOp = peerConnection.SetRemoteDescription(ref answer);
        await UniTask.WaitUntil(() => setRemoteOp.IsDone);

        // 解析远端 ICE candidates
        ParseRemoteIceCandidates(answerSdp);

        // 等待 ICE 收集完成
        await UniTask.Delay(2000);

        // 发送本地 ICE candidates 到服务器
        await SendLocalIceCandidatesAsync();

        Debug.Log("[WebRTCPlayer] ICE 交换完成，等待视频流...");
    }

    private void ParseRemoteIceCandidates(string sdp)
    {
        foreach (string line in sdp.Split('\n'))
        {
            if (line.Trim().StartsWith("a=candidate:"))
            {
                Debug.Log($"[WebRTCPlayer] 添加远端 ICE candidate: {line.Trim()}");
                peerConnection.AddIceCandidate(new RTCIceCandidate(new RTCIceCandidateInit
                {
                    candidate = line.Trim()
                }));
            }
        }
    }

    private void OnLocalIceCandidate(RTCIceCandidate candidate)
    {
        Debug.Log($"[WebRTCPlayer] 本地 ICE candidate: {candidate.Candidate}");
    }

    private async UniTask SendLocalIceCandidatesAsync()
    {
        if (string.IsNullOrEmpty(sessionUrl))
        {
            Debug.LogWarning("[WebRTCPlayer] 没有 Session URL，跳过 ICE candidate 发送");
            return;
        }

        // 构建 trickle ICE 请求
        string iceFrag = $"a=ice-ufrag:{localIceUfrag}\r\na=ice-pwd:{localIcePwd}\r\n";

        using var request = new UnityWebRequest(sessionUrl, "PATCH");
        byte[] bodyRaw = Encoding.UTF8.GetBytes(iceFrag);
        request.uploadHandler = new UploadHandlerRaw(bodyRaw);
        request.downloadHandler = new DownloadHandlerBuffer();
        request.SetRequestHeader("Content-Type", "application/trickle-ice-sdpfrag");
        request.SetRequestHeader("If-Match", "*");

        await request.SendWebRequest();

        if (request.result == UnityWebRequest.Result.Success)
        {
            Debug.Log("[WebRTCPlayer] ICE candidates 已发送");

            // 检查响应中的 candidates
            string response = request.downloadHandler.text;
            if (!string.IsNullOrEmpty(response))
            {
                ParseRemoteIceCandidates(response);
            }
        }
        else
        {
            Debug.LogWarning($"[WebRTCPlayer] ICE candidates 发送失败: {request.error}");
        }
    }

    private void OnTrackReceived(RTCTrackEvent e)
    {
        if (e.Track is VideoStreamTrack videoTrack)
        {
            Debug.Log("[WebRTCPlayer] 收到视频流!");
            videoTrack.OnVideoReceived += OnVideoReceived;
        }
    }

    private void OnVideoReceived(Texture texture)
    {
        Debug.Log($"[WebRTCPlayer] 视频帧: {texture.width}x{texture.height}");
        if (displayImage != null)
        {
            displayImage.texture = texture;
        }
    }
}
