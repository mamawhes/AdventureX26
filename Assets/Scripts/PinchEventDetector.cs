using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;

public class PinchEventDetector : MonoBehaviour
{
    [System.Serializable]
    public class HandPinchEvent : UnityEvent<bool> { }

    [Header("事件")]
    public UnityEvent onLeftPinchStarted;
    public UnityEvent onLeftPinchEnded;
    public UnityEvent onRightPinchStarted;
    public UnityEvent onRightPinchEnded;

    public bool IsLeftPinching { get; private set; }
    public bool IsRightPinching { get; private set; }

    private InputAction leftPinchAction;
    private InputAction rightPinchAction;

    void Awake()
    {
        leftPinchAction = new InputAction(
            "LeftHandPinch",
            binding: "<PicoAimHand>{LeftHand}/indexPressed"
        );

        rightPinchAction = new InputAction(
            "RightHandPinch",
            binding: "<PicoAimHand>{RightHand}/indexPressed"
        );

        leftPinchAction.performed += _ => OnLeftPinchChanged(true);
        leftPinchAction.canceled += _ => OnLeftPinchChanged(false);

        rightPinchAction.performed += _ => OnRightPinchChanged(true);
        rightPinchAction.canceled += _ => OnRightPinchChanged(false);
    }

    void OnEnable()
    {
        leftPinchAction?.Enable();
        rightPinchAction?.Enable();
    }

    void OnDisable()
    {
        leftPinchAction?.Disable();
        rightPinchAction?.Disable();
    }

    private void OnLeftPinchChanged(bool isPinching)
    {
        if (IsLeftPinching == isPinching) return;
        IsLeftPinching = isPinching;

        if (isPinching)
        {
            Debug.Log("[PinchEventDetector] 左手捏合开始");
            onLeftPinchStarted?.Invoke();
        }
        else
        {
            Debug.Log("[PinchEventDetector] 左手捏合结束");
            onLeftPinchEnded?.Invoke();
        }
    }

    private void OnRightPinchChanged(bool isPinching)
    {
        if (IsRightPinching == isPinching) return;
        IsRightPinching = isPinching;

        if (isPinching)
        {
            Debug.Log("[PinchEventDetector] 右手捏合开始");
            onRightPinchStarted?.Invoke();
        }
        else
        {
            Debug.Log("[PinchEventDetector] 右手捏合结束");
            onRightPinchEnded?.Invoke();
        }
    }

    void OnDestroy()
    {
        if (leftPinchAction != null)
        {
            leftPinchAction.performed -= _ => OnLeftPinchChanged(true);
            leftPinchAction.canceled -= _ => OnLeftPinchChanged(false);
            leftPinchAction.Dispose();
            leftPinchAction = null;
        }

        if (rightPinchAction != null)
        {
            rightPinchAction.performed -= _ => OnRightPinchChanged(true);
            rightPinchAction.canceled -= _ => OnRightPinchChanged(false);
            rightPinchAction.Dispose();
            rightPinchAction = null;
        }
    }
}
