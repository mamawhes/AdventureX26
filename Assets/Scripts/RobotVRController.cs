using UnityEngine;
using UnityEngine.XR;

/// <summary>
/// Go2 机器狗 Pico 手柄 VR 控制器
///
/// 通过 RobotSocketClient 单例发送命令，使用 Pico 手柄摇杆/按钮控制机器人。
///
/// 按键映射:
///     左摇杆      - 前进/后退/左右平移
///     右摇杆 X    - 左转/右转
///     右手扳机    - 跳舞
///     X / A 键    - 站立
///     Y / B 键    - 坐下
///     左抓握      - 减速
///     右抓握      - 加速
///     左扳机      - 打招呼
///     右摇杆按下  - 恢复站立
///     菜单键      - 断开并退出
/// </summary>
public class RobotVRController : MonoBehaviour
{
    [Header("灵敏度")]
    [Tooltip("线性速度缩放系数")]
    public float linearScale = 1.0f;
    [Tooltip("角速度缩放系数")]
    public float angularScale = 1.5f;

    [Header("死区")]
    [Range(0f, 0.5f)]
    public float deadZone = 0.15f;

    [Header("速度档位")]
    public float[] speedLevelsLinear = { 0.2f, 0.4f, 0.6f, 0.9f, 1.2f };
    public float[] speedLevelsAngular = { 0.3f, 0.6f, 0.9f, 1.3f, 1.8f };
    public int defaultSpeedLevel = 2;

    [Header("发送")]
    [Tooltip("移动命令发送间隔（秒）")]
    public float sendInterval = 0.1f;

    // ─── 手柄设备 ───────────────────────────────────────
    private InputDevice leftHand;
    private InputDevice rightHand;
    private bool leftHandValid;
    private bool rightHandValid;

    // ─── 控制状态 ───────────────────────────────────────
    private int speedLevel;
    private float lastSendTime;
    private Vector2 leftStick;
    private Vector2 rightStick;

    // 按钮当前帧状态
    private bool rightTriggerPressed;
    private bool xButtonPressed;
    private bool yButtonPressed;
    private bool menuPressed;
    private bool leftGripPressed;
    private bool rightGripPressed;
    private bool leftTriggerPressed;
    private bool rightStickClick;

    // 边沿检测（上一帧状态）
    private bool prevXButton;
    private bool prevYButton;
    private bool prevLeftGrip;
    private bool prevRightGrip;
    private bool prevMenu;
    private bool prevRightTrigger;
    private bool prevLeftTrigger;
    private bool prevRightStickClick;
    private bool prevLeftHandValid;
    private bool prevRightHandValid;
    private string lastDebugCommand = "";

    void Start()
    {
        speedLevel = defaultSpeedLevel;
        Debug.Log($"[RobotVRController] 启动，初始速度等级 {speedLevel + 1}/{speedLevelsLinear.Length}");
        TryGetDevices();
    }

    void OnDestroy()
    {
    }

    void Update()
    {
        // 持续尝试获取手柄
        if (!leftHandValid || !rightHandValid)
            TryGetDevices();

        if (!leftHandValid && !rightHandValid)
            return;

        ReadSticks();
        ReadButtons();
        HandleEdgeTriggers();
        SendMovement();
    }

    // ═══════════════════════════════════════════════════════
    //  手柄输入
    // ═══════════════════════════════════════════════════════

    private void TryGetDevices()
    {
        leftHand = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
        rightHand = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
        leftHandValid = leftHand.isValid;
        rightHandValid = rightHand.isValid;

        if (leftHandValid != prevLeftHandValid)
            Debug.Log($"[RobotVRController] 左手柄 {(leftHandValid ? "已连接" : "断开")} (设备: {leftHand.name})");
        if (rightHandValid != prevRightHandValid)
            Debug.Log($"[RobotVRController] 右手柄 {(rightHandValid ? "已连接" : "断开")} (设备: {rightHand.name})");
        prevLeftHandValid = leftHandValid;
        prevRightHandValid = rightHandValid;
    }

    private void ReadSticks()
    {
        if (leftHandValid)
        {
            Vector2 axis;
            if (leftHand.TryGetFeatureValue(CommonUsages.primary2DAxis, out axis))
                leftStick = ApplyDeadZone(axis);
        }
        if (rightHandValid)
        {
            Vector2 axis;
            if (rightHand.TryGetFeatureValue(CommonUsages.primary2DAxis, out axis))
                rightStick = ApplyDeadZone(axis);
        }
    }

    private void ReadButtons()
    {
        if (rightHandValid)
        {
            rightHand.TryGetFeatureValue(CommonUsages.triggerButton, out rightTriggerPressed);
            rightHand.TryGetFeatureValue(CommonUsages.primaryButton, out xButtonPressed);
            rightHand.TryGetFeatureValue(CommonUsages.secondaryButton, out yButtonPressed);
            rightHand.TryGetFeatureValue(CommonUsages.menuButton, out menuPressed);
            rightHand.TryGetFeatureValue(CommonUsages.gripButton, out rightGripPressed);
            rightHand.TryGetFeatureValue(CommonUsages.primary2DAxisClick, out rightStickClick);
        }
        if (leftHandValid)
        {
            leftHand.TryGetFeatureValue(CommonUsages.gripButton, out leftGripPressed);
            leftHand.TryGetFeatureValue(CommonUsages.triggerButton, out leftTriggerPressed);
        }
    }

    private void HandleEdgeTriggers()
    {
        if (xButtonPressed && !prevXButton)
        {
            Debug.Log("[RobotVRController] X 键按下 -> 站立");
            RobotSocketClient.Instance.StandUp();
        }
        if (yButtonPressed && !prevYButton)
        {
            Debug.Log("[RobotVRController] Y 键按下 -> 坐下");
            RobotSocketClient.Instance.Sit();
        }
        if (leftGripPressed && !prevLeftGrip)
        {
            speedLevel = Mathf.Max(0, speedLevel - 1);
            Debug.Log($"[RobotVRController] 左抓握 -> 减速到等级 {speedLevel + 1}");
            RobotSocketClient.Instance.SetSpeed(speedLevel);
        }
        if (rightGripPressed && !prevRightGrip)
        {
            speedLevel = Mathf.Min(speedLevelsLinear.Length - 1, speedLevel + 1);
            Debug.Log($"[RobotVRController] 右抓握 -> 加速到等级 {speedLevel + 1}");
            RobotSocketClient.Instance.SetSpeed(speedLevel);
        }
        if (menuPressed && !prevMenu)
        {
            Debug.Log("[RobotVRController] 菜单键按下 -> 停止并断开");
            RobotSocketClient.Instance.Stop();
            RobotSocketClient.Instance.Disconnect();
        }
        if (rightTriggerPressed && !prevRightTrigger)
        {
            Debug.Log("[RobotVRController] 右扳机按下 -> 跳舞");
            RobotSocketClient.Instance.Dance();
        }
        if (leftTriggerPressed && !prevLeftTrigger)
        {
            Debug.Log("[RobotVRController] 左扳机按下 -> 打招呼");
            RobotSocketClient.Instance.Hello();
        }
        if (rightStickClick && !prevRightStickClick)
        {
            Debug.Log("[RobotVRController] 右摇杆按下 -> 恢复站立");
            RobotSocketClient.Instance.RecoveryStand();
        }

        prevXButton = xButtonPressed;
        prevYButton = yButtonPressed;
        prevLeftGrip = leftGripPressed;
        prevRightGrip = rightGripPressed;
        prevMenu = menuPressed;
        prevRightTrigger = rightTriggerPressed;
        prevLeftTrigger = leftTriggerPressed;
        prevRightStickClick = rightStickClick;
    }

    private void SendMovement()
    {
        float now = Time.time;
        if (now - lastSendTime < sendInterval)
            return;
        lastSendTime = now;

        float lm = speedLevelsLinear[speedLevel] * linearScale;
        float vx = leftStick.y * lm;

        float am = speedLevelsAngular[speedLevel] * angularScale;
        float wz = -leftStick.x * am;
        float vy = -rightStick.x * lm;

        bool isMoving = Mathf.Abs(vx) > 0.001f || Mathf.Abs(vy) > 0.001f || Mathf.Abs(wz) > 0.001f;

        if (isMoving)
        {
            string cmd = $"MOVE {vx:F3} {vy:F3} {wz:F3}";
            if (cmd != lastDebugCommand)
            {
                Debug.Log($"[RobotVRController] 发送移动命令: ({vx:F2}, {vy:F2}, {wz:F2})  摇杆左({leftStick.x:F2},{leftStick.y:F2}) 右({rightStick.x:F2},{rightStick.y:F2})");
                lastDebugCommand = cmd;
            }
            RobotSocketClient.Instance.Move(vx, vy, wz);
        }
        else
        {
            if (lastDebugCommand != "")
            {
                Debug.Log("[RobotVRController] 摇杆归零 -> 停止");
                lastDebugCommand = "";
            }
            RobotSocketClient.Instance.Move(0, 0, 0);
        }
    }

    /// <summary>
    /// 紧急停止 - 由 YOLO 检测等外部模块调用
    /// </summary>
    public void EmergencyStop()
    {
        Debug.Log("[RobotVRController] 紧急停止（YOLO 触发）");
        RobotSocketClient.Instance.Move(0, 0, 0);
    }

    private Vector2 ApplyDeadZone(Vector2 input)
    {
        float mag = input.magnitude;
        if (mag < deadZone)
            return Vector2.zero;
        float normalized = (mag - deadZone) / (1f - deadZone);
        return input.normalized * Mathf.Min(normalized, 1f);
    }

}
