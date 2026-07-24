using System.Collections.Generic;
using Unity.XR.PXR;
using UnityEngine;
using UnityEngine.XR;

public class FloorCollider : MonoBehaviour
{
    private GameObject floorPlane;

    void OnEnable()
    {
        PXR_MixedReality.StartSenseDataProvider(PxrSenseDataProviderType.PlaneDetection);
        PXR_Manager.PlaneDetectionDataUpdated += OnPlaneDataUpdated;
    }

    void OnDisable()
    {
        PXR_MixedReality.StopSenseDataProvider(PxrSenseDataProviderType.PlaneDetection);
        PXR_Manager.PlaneDetectionDataUpdated -= OnPlaneDataUpdated;
        if (floorPlane != null)
        {
            Destroy(floorPlane);
        }
    }

    public Color floorColor = new Color(1f, 1f, 1f, 0.3f);

    void Start()
    {
        // 创建地面碰撞盒（半透明，防止穿模）
        floorPlane = GameObject.CreatePrimitive(PrimitiveType.Cube);
        floorPlane.name = "MR_FloorCollider";
        floorPlane.transform.localScale = new Vector3(5f, 0.1f, 5f); // 10x10 米，薄片

        // 禁用 Rigidbody，静态碰撞体即可
        var rb = floorPlane.GetComponent<Rigidbody>();
        if (rb != null) Destroy(rb);

        // 设置半透明材质
        SetupTransparentMaterial();
    }

    void SetupTransparentMaterial()
    {
        var renderer = floorPlane.GetComponent<MeshRenderer>();
        // 使用 URP Lit Shader，开启透明模式
        var shader = Shader.Find("Universal Render Pipeline/Lit");
        var mat = new Material(shader);
        mat.SetFloat("_Surface", 1); // 1 = Transparent
        mat.SetFloat("_Blend", 0);   // 0 = Alpha
        mat.SetFloat("_ZWrite", 0);
        mat.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        mat.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
        mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
        mat.color = floorColor;
        renderer.material = mat;
    }

    void OnPlaneDataUpdated(List<PxrPlaneData> planeDatas)
    {
        if (floorPlane == null) return;

        foreach (var plane in planeDatas)
        {
            if (plane.label == PxrSemanticLabel.Floor
                && plane.state != MeshChangeState.Removed)
            {
                floorPlane.transform.rotation = plane.rotation;
                // Cube 中心偏移，让顶面贴合地面
                float halfHeight = floorPlane.transform.localScale.y * 0.5f+0.05f;
                floorPlane.transform.position = plane.position - plane.rotation * Vector3.up * halfHeight;
                return;
            }
        }
    }
}
