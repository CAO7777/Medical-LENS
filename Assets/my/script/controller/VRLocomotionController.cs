using UnityEngine;
using UnityEngine.XR;

public class VRLocomotionController : MonoBehaviour
{
    [Header("Configuration")]
    [Tooltip("勾选此项以启用左手移动功能")]
    public bool enableLocomotion = true;

    [Header("References")]
    [Tooltip("请拖入 XR Origin 或 XR Rig 的根物体 (包含 Camera Offset 的父物体)")]
    public Transform xrOrigin;

    [Header("Speed Settings")]
    [Range(1.0f, 500.0f)] public float moveSpeed = 5.0f;
    [Range(1.0f, 500.0f)] public float verticalSpeed = 3.0f;

    void Start()
    {
        // 自动尝试寻找 XR Origin，省去拖拽的麻烦
        if (xrOrigin == null)
        {
            var originObj = GameObject.Find("XR Origin");
            if (originObj != null) xrOrigin = originObj.transform;
            else
            {
                var rigObj = GameObject.Find("XR Rig");
                if (rigObj != null) xrOrigin = rigObj.transform;
            }

            if (xrOrigin != null) Debug.Log($"[VRLocomotion] 自动绑定了 XR Origin: {xrOrigin.name}");
            else Debug.LogWarning("[VRLocomotion] 未找到 XR Origin，移动功能将无法工作，请手动在 Inspector 中赋值。");
        }
    }

    void Update()
    {
        if (!enableLocomotion || xrOrigin == null) return;

        HandleLeftHandMovement();
    }

    void HandleLeftHandMovement()
    {
        // 获取左手设备
        InputDevice leftDevice = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
        if (!leftDevice.isValid) return;

        // 1. 获取摇杆数据 (前后左右平移)
        Vector2 joystickVal;
        if (leftDevice.TryGetFeatureValue(CommonUsages.primary2DAxis, out joystickVal))
        {
            // 死区检测，防止摇杆漂移导致轻微移动
            if (joystickVal.magnitude > 0.1f)
            {
                // 获取摄像机朝向，确保移动是相对于用户视角的
                Transform camTransform = Camera.main.transform;

                // 获取水平面的前方向和右方向 (抹平 Y 轴，防止飞天入地)
                Vector3 forward = camTransform.forward;
                Vector3 right = camTransform.right;
                forward.y = 0;
                right.y = 0;
                forward.Normalize();
                right.Normalize();

                // 计算移动方向：(前/后 * 摇杆Y) + (左/右 * 摇杆X)
                Vector3 moveDir = (forward * joystickVal.y + right * joystickVal.x).normalized;

                // 应用移动
                xrOrigin.position += moveDir * moveSpeed * Time.deltaTime;
            }
        }

        // 2. 获取按键数据 (上下升降)
        // 通常 Quest/Rift 左手手柄：PrimaryButton 是 X 键，SecondaryButton 是 Y 键
        bool isDownButton; // X键
        bool isUpButton;   // Y键

        leftDevice.TryGetFeatureValue(CommonUsages.primaryButton, out isDownButton);
        leftDevice.TryGetFeatureValue(CommonUsages.secondaryButton, out isUpButton);

        // X键下降
        if (isDownButton)
        {
            xrOrigin.position -= Vector3.up * verticalSpeed * Time.deltaTime;
        }

        // Y键上升
        if (isUpButton)
        {
            xrOrigin.position += Vector3.up * verticalSpeed * Time.deltaTime;
        }
    }
}