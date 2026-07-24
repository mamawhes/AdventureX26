using UnityEngine;
using Unity.XR.PXR;
using Unity.XR.PXR.SecureMR;
using System.Collections.Generic;
using System.Reflection;

/// <summary>
/// 自动连接 SecureMR 视觉 Pipeline 全链路。
///
/// 在 Provider.Awake() 之前运行（ExecutionOrder = -200），
/// 通过代码完成所有运行时连接，包括 GlobalTensor 读取通路。
/// </summary>
[DefaultExecutionOrder(-200)]
public class SecureMRPipelineAutoWire : MonoBehaviour
{
    // 可视化用：暴露 GlobalTensor 引用给 YoloResultVisualizer
    public PXR_SecureMRGlobalTensor GlobalTensorScores { get; private set; }
    public PXR_SecureMRGlobalTensor GlobalTensorBoxes { get; private set; }

    private PXR_SecureMRProvider provider;
    private PXR_SecureMRPipelineTensor nmsScoresOutLocal;
    private PXR_SecureMRPipelineTensor nmsBoxesOutLocal;
    private PXR_SecureMRPipeline pipelineNms;

    void Awake()
    {
        provider = FindObjectOfType<PXR_SecureMRProvider>();
        if (provider == null)
        {
            Debug.LogError("[AutoWire] 未找到 PXR_SecureMRProvider");
            return;
        }

        var root = provider.transform;

        // 1. 清理重复的 Tensor_VSTImage（场景可能有 2 个）
        CleanupDuplicateTensors(root);

        // 2. 连接 3 个 Pipeline
        var pipelineInference = WirePipeline(root, "Pipeline_Inference");
        pipelineNms = WirePipeline(root, "Pipeline_NMS");
        var pipelineRender = WirePipeline(root, "Pipeline_Render");

        // 3. 设置 Provider.pipelines（必须！否则 Provider.Awake 不会初始化它们）
        provider.pipelines = new PXR_SecureMRPipeline[]
        {
            pipelineInference, pipelineNms, pipelineRender
        };

        // 4. 记录 NMS 输出局部 Tensor（后续 Start 中用反射读取 tensor 句柄）
        CacheNmsOutputTensors(pipelineNms);

        // 5. 创建 GlobalTensor 用于 NMS 结果回读（必须在 Provider.Awake 之前加入 globalTensors）
        SetupGlobalTensors(root);

        // 6. 设置 PipelineExecute 和 PipelineRunner
        SetupPipelineRunner(root, pipelineInference, pipelineNms, pipelineRender);

        Debug.Log("[AutoWire] 全部初始化完成");
    }

    void CacheNmsOutputTensors(PXR_SecureMRPipeline pipeline)
    {
        if (pipeline == null || pipeline.tensors == null) return;
        foreach (var t in pipeline.tensors)
        {
            if (t == null) continue;
            if (t.gameObject.name == "Tensor_NMS_ScoresOut")
                nmsScoresOutLocal = t;
            else if (t.gameObject.name == "Tensor_NMS_BoxesOut")
                nmsBoxesOutLocal = t;
        }
    }

    void SetupGlobalTensors(Transform root)
    {
        // Scores: shape [100], channel 1, Float, Scalar
        GlobalTensorScores = CreateGlobalTensor(root, "GT_NMS_ScoresOut",
            new int[] { 100 }, 1, SecureMRTensorDataType.Float, SecureMRTensorUsage.Scalar);

        // Boxes: shape [1, 100], channel 4, Float, Matrix
        GlobalTensorBoxes = CreateGlobalTensor(root, "GT_NMS_BoxesOut",
            new int[] { 1, 100 }, 4, SecureMRTensorDataType.Float, SecureMRTensorUsage.Matrix);

        // 加入 Provider.globalTensors（Provider.Awake 会调用 Initialize）
        var gtList = new List<PXR_SecureMRGlobalTensor>();
        if (provider.globalTensors != null)
            gtList.AddRange(provider.globalTensors);
        gtList.Add(GlobalTensorScores);
        gtList.Add(GlobalTensorBoxes);
        provider.globalTensors = gtList.ToArray();

        Debug.Log("[AutoWire] GlobalTensor 已创建并注册到 Provider");
    }

    PXR_SecureMRGlobalTensor CreateGlobalTensor(Transform root, string name,
        int[] shape, int channel, SecureMRTensorDataType dataType, SecureMRTensorUsage usage)
    {
        var go = new GameObject(name);
        go.transform.SetParent(root, false);

        var metadata = go.AddComponent<PXR_SecureMRTensorMetadata>();
        metadata.shape = shape;
        metadata.channel = channel;
        metadata.dataType = dataType;
        metadata.usage = usage;

        int totalElements = 1;
        foreach (var s in shape) totalElements *= s;
        totalElements *= channel;

        var tensorData = go.AddComponent<PXR_SecureMRFloatTensorData>();
        tensorData.data = new float[totalElements];

        var gt = go.AddComponent<PXR_SecureMRGlobalTensor>();
        gt.metadata = metadata;
        gt.tensorData = tensorData;

        return gt;
    }

    void Start()
    {
        // Provider.Awake 已完成 → 局部 Tensor 和 GlobalTensor 的 tensor 句柄均已初始化
        SetupTensorMappings();
    }

    void SetupTensorMappings()
    {
        if (pipelineNms == null) return;

        var execNms = pipelineNms.GetComponent<PXR_SecureMRPipelineExecute>();
        if (execNms == null)
        {
            Debug.LogError("[AutoWire] 未找到 NMS PipelineExecute");
            return;
        }

        var tensorField = typeof(PXR_SecureMRTensor).GetField("tensor",
            BindingFlags.NonPublic | BindingFlags.Instance);

        var mappings = new List<PXR_SecureMRTensorMapping>();

        // Scores 映射
        if (nmsScoresOutLocal != null && GlobalTensorScores != null)
        {
            var map = CreateTensorMapping("Mapping_Scores", nmsScoresOutLocal, GlobalTensorScores, tensorField);
            if (map != null) mappings.Add(map);
        }

        // Boxes 映射
        if (nmsBoxesOutLocal != null && GlobalTensorBoxes != null)
        {
            var map = CreateTensorMapping("Mapping_Boxes", nmsBoxesOutLocal, GlobalTensorBoxes, tensorField);
            if (map != null) mappings.Add(map);
        }

        execNms.TensorMappings = mappings.ToArray();
        Debug.Log($"[AutoWire] TensorMappings: {mappings.Count} 个映射已就绪");
    }

    PXR_SecureMRTensorMapping CreateTensorMapping(string name,
        PXR_SecureMRPipelineTensor localTensor, PXR_SecureMRGlobalTensor globalTensor,
        FieldInfo tensorField)
    {
        var mappingGO = new GameObject(name);
        mappingGO.transform.SetParent(transform, false);

        var localRefGO = new GameObject("LocalRef");
        localRefGO.transform.SetParent(mappingGO.transform, false);
        var localRef = localRefGO.AddComponent<PXR_SecureMRLocalTensorReference>();

        // 用反射将局部 Tensor 的句柄复制到 LocalTensorReference
        var localCoreTensor = tensorField.GetValue(localTensor);
        tensorField.SetValue(localRef, localCoreTensor);

        var mapping = mappingGO.AddComponent<PXR_SecureMRTensorMapping>();
        mapping.localTensorReference = localRef;
        mapping.globalTensor = globalTensor;

        return mapping;
    }

    void CleanupDuplicateTensors(Transform root)
    {
        var pipelineGO = FindChildByName(root, "Pipeline_Inference");
        if (pipelineGO == null) return;

        var allTensors = pipelineGO.GetComponentsInChildren<PXR_SecureMRPipelineTensor>(true);
        var seenParents = new System.Collections.Generic.HashSet<Transform>();
        var toDelete = new System.Collections.Generic.List<GameObject>();

        foreach (var t in allTensors)
        {
            if (seenParents.Contains(t.transform))
                toDelete.Add(t.gameObject);
            else
                seenParents.Add(t.transform);
        }

        // 用名称去重：同名 Tensor 只保留第一个
        var seenNames = new System.Collections.Generic.HashSet<string>();
        foreach (var t in allTensors)
        {
            if (seenNames.Contains(t.gameObject.name))
                toDelete.Add(t.gameObject);
            else
                seenNames.Add(t.gameObject.name);
        }

        // 只保留一个 Tensor_VSTImage
        var vstTensors = System.Array.FindAll(allTensors, t => t.gameObject.name == "Tensor_VSTImage");
        if (vstTensors.Length > 1)
        {
            for (int i = 1; i < vstTensors.Length; i++)
            {
                if (!toDelete.Contains(vstTensors[i].gameObject))
                    toDelete.Add(vstTensors[i].gameObject);
            }
        }

        foreach (var go in toDelete)
        {
            if (go != null)
            {
                Debug.Log($"[AutoWire] 删除重复 tensor: {go.name}");
                DestroyImmediate(go);
            }
        }
    }

    PXR_SecureMRPipeline WirePipeline(Transform root, string pipelineName)
    {
        var pipelineGO = FindChildByName(root, pipelineName);
        if (pipelineGO == null)
        {
            Debug.LogError($"[AutoWire] 未找到 {pipelineName}");
            return null;
        }

        var pipeline = pipelineGO.GetComponent<PXR_SecureMRPipeline>();
        if (pipeline == null)
        {
            Debug.LogError($"[AutoWire] {pipelineName} 缺少 PXR_SecureMRPipeline 组件");
            return null;
        }

        // 收集子 Tensor 和 Operator
        var tensors = pipelineGO.GetComponentsInChildren<PXR_SecureMRPipelineTensor>(true);
        var operators = pipelineGO.GetComponentsInChildren<PXR_SecureMROperator>(true);

        pipeline.tensors = tensors;
        pipeline.operators = operators;

        Debug.Log($"[AutoWire] {pipelineName}: {tensors.Length} tensors, {operators.Length} operators");

        // 为每个 Operator 创建 operands/results
        foreach (var op in operators)
        {
            WireOperator(op, tensors);
        }

        return pipeline;
    }

    void WireOperator(PXR_SecureMROperator op, PXR_SecureMRPipelineTensor[] allTensors)
    {
        const int OpRectifiedVstAccess = 23;
        const int OpNormalize = 21;
        const int OpRunModelInference = 19;
        const int OpSortMatrix = 29;
        const int OpNms = 8;
        const int OpUpdateGltf = 31;

        const int UsageColor = 4;
        const int UsageScalar = 2;
        const int UsageMatrix = 6;

        switch ((int)op.operatorType)
        {
            case OpRectifiedVstAccess:
            {
                var colorTensor = FindTensorByUsage(allTensors, UsageColor);
                if (colorTensor != null)
                    AddResult(op, "left image", colorTensor);
                break;
            }

            case OpNormalize:
            {
                var matrixTensors = FindAllTensorsByUsage(allTensors, UsageMatrix);
                if (matrixTensors.Length >= 2)
                {
                    AddOperand(op, "operand0", matrixTensors[0]);
                    AddResult(op, "result0", matrixTensors[1]);
                }
                break;
            }

            case OpRunModelInference:
            {
                var matrixTensors = FindAllTensorsByUsage(allTensors, UsageMatrix);
                if (matrixTensors.Length >= 2)
                {
                    AddOperand(op, "operand0", matrixTensors[0]);
                    AddResult(op, "result0", matrixTensors[1]);
                }
                break;
            }

            case OpSortMatrix:
            {
                var matrixTensors = FindAllTensorsByUsage(allTensors, UsageMatrix);
                if (matrixTensors.Length > 0)
                {
                    var last = matrixTensors[matrixTensors.Length - 1];
                    AddOperand(op, "operand0", last);
                    AddResult(op, "result0", last);
                }
                break;
            }

            case OpNms:
            {
                var scalarTensors = FindAllTensorsByUsage(allTensors, UsageScalar);
                var nmsMatrixTensors = FindAllTensorsByUsage(allTensors, UsageMatrix);
                if (scalarTensors.Length >= 2)
                {
                    AddOperand(op, "scores", scalarTensors[0]);
                    AddResult(op, "scores", scalarTensors[1]);
                }
                if (nmsMatrixTensors.Length >= 2)
                {
                    AddOperand(op, "boxes", nmsMatrixTensors[0]);
                    AddResult(op, "boxes", nmsMatrixTensors[1]);
                }
                break;
            }

            case OpUpdateGltf:
            {
                foreach (var t in allTensors)
                {
                    if (t.metadata != null && t.metadata.GetType().Name == "PXR_SecureMRGltfMetadata")
                    {
                        AddOperand(op, "operand0", t);
                        AddResult(op, "result0", t);
                        break;
                    }
                }
                break;
            }
        }
    }

    void AddOperand(PXR_SecureMROperator op, string name, PXR_SecureMRPipelineTensor tensor)
    {
        var operandGO = new GameObject($"Operand_{name}");
        operandGO.transform.SetParent(op.transform, false);

        var operand = operandGO.AddComponent<PXR_SecureMROperand>();
        operand.name = name;
        operand.tensor = tensor;

        var current = op.operands;
        System.Array.Resize(ref current, current.Length + 1);
        current[current.Length - 1] = operand;
        op.operands = current;
    }

    void AddResult(PXR_SecureMROperator op, string name, PXR_SecureMRPipelineTensor tensor)
    {
        var resultGO = new GameObject($"Result_{name}");
        resultGO.transform.SetParent(op.transform, false);

        var result = resultGO.AddComponent<PXR_SecureMRResult>();
        result.name = name;
        result.tensor = tensor;

        var current = op.results;
        System.Array.Resize(ref current, current.Length + 1);
        current[current.Length - 1] = result;
        op.results = current;
    }

    void SetupPipelineRunner(Transform root,
        PXR_SecureMRPipeline pipelineInference,
        PXR_SecureMRPipeline pipelineNms,
        PXR_SecureMRPipeline pipelineRender)
    {
        var runnerGO = FindChildByName(root, "PipelineRunner");
        if (runnerGO == null)
        {
            Debug.LogError("[AutoWire] 未找到 PipelineRunner");
            return;
        }

        // 为每个 Pipeline GameObject 添加 PipelineExecute
        var execInference = AddPipelineExecute(pipelineInference, 0.1);
        var execNms = AddPipelineExecute(pipelineNms, 0.02);
        var execRender = AddPipelineExecute(pipelineRender);

        // 直接赋值 runners（不用 GetComponentsInChildren，因为 Pipeline 不在 PipelineRunner 子树下）
        var runner = runnerGO.GetComponent<PXR_SecureMRPipelineRunner>();
        if (runner == null)
        {
            runner = runnerGO.AddComponent<PXR_SecureMRPipelineRunner>();
        }

        var execList = new System.Collections.Generic.List<PXR_SecureMRPipelineExecute>();
        if (execInference != null) execList.Add(execInference);
        if (execNms != null) execList.Add(execNms);
        if (execRender != null) execList.Add(execRender);
        runner.runners = execList.ToArray();

        Debug.Log($"[AutoWire] PipelineRunner: {runner.runners.Length} executes");
    }

    PXR_SecureMRPipelineExecute AddPipelineExecute(PXR_SecureMRPipeline pipeline, double period = 0.0)
    {
        if (pipeline == null) return null;

        var exec = pipeline.GetComponent<PXR_SecureMRPipelineExecute>();
        if (exec == null)
            exec = pipeline.gameObject.AddComponent<PXR_SecureMRPipelineExecute>();

        exec.Pipeline = pipeline;
        exec.periodInSeconds = period;
        return exec;
    }

    static PXR_SecureMRPipelineTensor FindTensorByUsage(PXR_SecureMRPipelineTensor[] tensors, int usage)
    {
        foreach (var t in tensors)
        {
            var md = t.metadata;
            if (md != null && md.GetType().Name == "PXR_SecureMRTensorMetadata")
            {
                var field = md.GetType().GetField("usage");
                if (field != null && (int)field.GetValue(md) == usage)
                    return t;
            }
        }
        return null;
    }

    static PXR_SecureMRPipelineTensor[] FindAllTensorsByUsage(PXR_SecureMRPipelineTensor[] tensors, int usage)
    {
        var list = new System.Collections.Generic.List<PXR_SecureMRPipelineTensor>();
        foreach (var t in tensors)
        {
            var md = t.metadata;
            if (md != null && md.GetType().Name == "PXR_SecureMRTensorMetadata")
            {
                var field = md.GetType().GetField("usage");
                if (field != null && (int)field.GetValue(md) == usage)
                    list.Add(t);
            }
        }
        return list.ToArray();
    }

    static GameObject FindChildByName(Transform parent, string name)
    {
        foreach (Transform child in parent)
        {
            if (child.name == name) return child.gameObject;
            var found = FindChildByName(child, name);
            if (found != null) return found;
        }
        return null;
    }
}
