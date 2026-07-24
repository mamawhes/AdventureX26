using Unity.XR.PXR;
using UnityEngine;

public class Init : MonoBehaviour
{
    void Start()
    {
        // 开启 Video SeeThrough（MR 透视）
        PXR_Manager.EnableVideoSeeThrough = true;
    }
}
