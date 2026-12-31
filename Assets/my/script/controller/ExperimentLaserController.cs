using UnityEngine;
using UnityEngine.XR;
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Linq;

[RequireComponent(typeof(LineRenderer))]
public class ExperimentLaserController : MonoBehaviour
{
    // 单例模式（可选）：方便其他脚本（比如AI脚本）调用这里的记录功能
    public static ExperimentLaserController Instance;

    [Header("File Save Settings")]
    public string saveDirectory = @"D:\VRprojrct\data2test";

    [Header("Laser Settings")]
    public float laserLength = 50.0f;
    [Tooltip("角度容差：在这个角度范围内的小球会被自动吸附")]
    [Range(0f, 45f)] public float rayToleranceAngle = 15.0f;
    public LayerMask targetLayer;

    // --- 内部状态 ---
    private bool experimentStarted = false;
    private float startTime;
    private float endTime;

    // 按键状态记录（防止一帧触发多次）
    private bool lastLeftTriggerState = false;
    private bool lastRightAState = false; // 右手 A 键
    private bool lastRightBState = false; // 右手 B 键 (用于关闭)

    // --- 放大镜状态定义 ---
    public enum MagnifierMode
    {
        None,   // 关闭
        Snake,  // Snake 模式
        Blob    // Blob 模式
    }
    private MagnifierMode currentMagMode = MagnifierMode.None;

    // --- 引用与组件 ---
    private LineRenderer lineRenderer;
    private InputDevice leftHandDevice;
    private InputDevice rightHandDevice; // 【新增】右手设备
    private RunTimeController mainController;
    private List<TargetBall> allTargets = new List<TargetBall>();

    // --- 日志缓存 ---
    private StringBuilder logBuilder = new StringBuilder();
    private List<string> hitHistory = new List<string>();

    // =========================================================
    // 核心：监听控制台日志 & 自动保存
    // =========================================================
    void Awake()
    {
        if (Instance == null) Instance = this;
    }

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
        // 给日志加上精确时间戳和类型
        string timeStr = DateTime.Now.ToString("HH:mm:ss.fff");
        string logTypeStr = type == LogType.Log ? "INFO" : type.ToString().ToUpper();
        string finalLog = $"[{timeStr}] [{logTypeStr}] {logString}";

        // 存入缓存
        logBuilder.AppendLine(finalLog);
    }

    // =========================================================
    // 【新增】公开方法：供外部脚本调用以记录 AI 状态
    // =========================================================
    // 在你的 AI 脚本启动时调用： ExperimentLaserController.Instance.RecordAIStart();
    public void RecordAIStart()
    {
        Debug.Log("<color=cyan>[AI System] 用户启动了 AI 功能 (AI Started)</color>");
    }

    // 在你的 AI 脚本结束时调用： ExperimentLaserController.Instance.RecordAIEnd(true);
    public void RecordAIEnd(bool isAutoEnd)
    {
        string reason = isAutoEnd ? "自动结束" : "手动结束";
        Debug.Log($"<color=cyan>[AI System] AI 功能已停止 (AI Stopped) - 原因: {reason}</color>");
    }

    // =========================================================
    // 生命周期
    // =========================================================

    void Start()
    {
        // 1. 初始化 LineRenderer
        lineRenderer = GetComponent<LineRenderer>();
        lineRenderer.startWidth = 0.01f;
        lineRenderer.endWidth = 0.005f;
        lineRenderer.material = new Material(Shader.Find("Unlit/Color"));
        lineRenderer.material.color = Color.blue;
        lineRenderer.useWorldSpace = true;

        // 2. 获取主控制器
        mainController = FindObjectOfType<RunTimeController>();

        // 3. 寻找场景中所有的小球
        FindAndSetupTargets();

        // 4. 初始日志
        Debug.Log(">>> [Experiment] 系统就绪，全功能日志记录已启动...");
    }

    void FindAndSetupTargets()
    {
        allTargets.Clear();
        TargetBall[] found = FindObjectsOfType<TargetBall>();
        allTargets = found.OrderBy(t => t.name).ToList();

        for (int i = 0; i < allTargets.Count; i++)
        {
            allTargets[i].targetID = i + 1;
            allTargets[i].ResetBall();
        }
        Debug.Log($"[System] 找到 {allTargets.Count} 个目标小球。");
    }

    void Update()
    {
        GetDevices(); // 持续更新手柄连接状态

        // 处理放大镜逻辑 (全程都允许操作，或者你可以限制只有实验开始后才能操作)
        HandleMagnifierInput();

        if (!experimentStarted)
        {
            if (CheckStartInput())
            {
                StartExperiment();
            }
        }
        else
        {
            HandleAimingAndShooting();
        }
    }

    // =========================================================
    // 【新增】放大镜与右手输入逻辑
    // =========================================================
    void HandleMagnifierInput()
    {
        if (!rightHandDevice.isValid) return;

        // 1. 获取 A 键 (Primary Button)
        if (rightHandDevice.TryGetFeatureValue(CommonUsages.primaryButton, out bool aButton))
        {
            if (aButton && !lastRightAState) // 按下的一瞬间
            {
                // 逻辑：None -> Snake -> Blob -> Snake -> Blob ...
                if (currentMagMode == MagnifierMode.None)
                {
                    SwitchMagnifier(MagnifierMode.Snake);
                }
                else if (currentMagMode == MagnifierMode.Snake)
                {
                    SwitchMagnifier(MagnifierMode.Blob);
                }
                else if (currentMagMode == MagnifierMode.Blob)
                {
                    SwitchMagnifier(MagnifierMode.Snake);
                }
            }
            lastRightAState = aButton;
        }

        // 2. 获取 B 键 (Secondary Button) - 用于关闭
        if (rightHandDevice.TryGetFeatureValue(CommonUsages.secondaryButton, out bool bButton))
        {
            if (bButton && !lastRightBState) // 按下的一瞬间
            {
                if (currentMagMode != MagnifierMode.None)
                {
                    SwitchMagnifier(MagnifierMode.None); // 关闭
                }
            }
            lastRightBState = bButton;
        }
    }

    void SwitchMagnifier(MagnifierMode newMode)
    {
        currentMagMode = newMode;

        // 这里只是记录日志，你需要在这里添加实际开启/切换放大镜的代码
        // 比如: magnifierScript.SetMode(newMode);

        string logMsg = "";
        string color = "white";

        switch (newMode)
        {
            case MagnifierMode.Snake:
                logMsg = "[Magnifier] 切换模式: Snake Mode (蛇形探针)";
                color = "lime";
                break;
            case MagnifierMode.Blob:
                logMsg = "[Magnifier] 切换模式: Blob Mode (气泡放大)";
                color = "teal";
                break;
            case MagnifierMode.None:
                logMsg = "[Magnifier] 操作: 关闭放大镜 (Closed)";
                color = "grey";
                break;
        }

        Debug.Log($"<color={color}>{logMsg}</color>");
    }

    // =========================================================
    // 射击与交互逻辑
    // =========================================================
    void HandleAimingAndShooting()
    {
        Vector3 handPos = transform.position;
        Vector3 handFwd = transform.forward;

        TargetBall bestTarget = null;
        float minAngle = rayToleranceAngle;

        // 1. 角度检测
        foreach (var target in allTargets)
        {
            if (target == null) continue;
            Vector3 dirToObj = (target.transform.position - handPos).normalized;
            float angle = Vector3.Angle(handFwd, dirToObj);

            if (angle < minAngle)
            {
                minAngle = angle;
                bestTarget = target;
            }
        }

        // 2. 物理射线兜底
        if (bestTarget == null)
        {
            RaycastHit hit;
            if (Physics.Raycast(handPos, handFwd, out hit, laserLength, targetLayer))
            {
                TargetBall hitBall = hit.collider.GetComponent<TargetBall>();
                if (hitBall != null) bestTarget = hitBall;
            }
        }

        // 3. 视觉反馈
        lineRenderer.SetPosition(0, handPos);
        if (bestTarget != null)
        {
            lineRenderer.SetPosition(1, bestTarget.transform.position);
            lineRenderer.material.color = Color.yellow;
        }
        else
        {
            lineRenderer.SetPosition(1, handPos + handFwd * laserLength);
            lineRenderer.material.color = Color.blue;
        }

        // 4. 左手扳机检测 (Trigger)
        if (leftHandDevice.isValid)
        {
            if (leftHandDevice.TryGetFeatureValue(CommonUsages.triggerButton, out bool triggerValue))
            {
                if (triggerValue && !lastLeftTriggerState)
                {
                    PerformShoot(bestTarget);
                }
                lastLeftTriggerState = triggerValue;
            }
        }
    }

    void PerformShoot(TargetBall target)
    {
        float currentTime = Time.time;
        float duration = currentTime - startTime;

        if (target != null)
        {
            leftHandDevice.SendHapticImpulse(0, 0.7f, 0.1f);

            if (!target.IsAlreadyHit())
            {
                target.OnHit();
                Debug.Log($"<color=green>[Interaction] HIT (命中) -> 目标: {target.targetID} | Time: {currentTime:F2}</color>");

                int hitCount = allTargets.Count(t => t.IsAlreadyHit());
                Debug.Log($"<color=green>【进度更新】找到目标: {target.targetID} | 当前进度: {hitCount}/{allTargets.Count} | 耗时: {duration:F2}s</color>");

                hitHistory.Add(target.targetID.ToString());

                if (hitCount >= allTargets.Count)
                {
                    EndExperiment(true);
                }
            }
            else
            {
                Debug.Log($"<color=yellow>[Interaction] HIT (重复) -> 目标: {target.targetID} (已发现) | Time: {currentTime:F2}</color>");
            }
        }
        else
        {
            leftHandDevice.SendHapticImpulse(0, 0.2f, 0.05f);
            Debug.Log($"<color=orange>[Interaction] MISS (未命中) -> 玩家扣动扳机但落空 | Time: {currentTime:F2}</color>");
        }
    }

    // =========================================================
    // 流程控制与文件保存
    // =========================================================
    void StartExperiment()
    {
        experimentStarted = true;
        startTime = Time.time;
        logBuilder.Clear();
        hitHistory.Clear();
        foreach (var t in allTargets) t.ResetBall();

        Debug.Log($"[Experiment] 实验开始！Start Time: {startTime:F5}");
    }

    void EndExperiment(bool success)
    {
        experimentStarted = false;
        endTime = Time.time;
        float totalDuration = endTime - startTime;

        Debug.Log("================================================");
        Debug.Log("<color=magenta>【实验日志】实验结束。</color>");
        Debug.Log("【结束原因】: 自动结束 (已找齐所有堵塞物)");
        Debug.Log($"【有效总耗时】: {totalDuration:F2} 秒");
        Debug.Log("================================================");

        SaveReportToFile(totalDuration);
    }

    void SaveReportToFile(float totalDuration)
    {
        StringBuilder finalReport = new StringBuilder();
        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        string fileTimestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

        finalReport.AppendLine("========== 虚拟血管实验报告 ==========");
        finalReport.AppendLine($"生成时间: {timestamp}");
        finalReport.AppendLine("------------------------------------");

        finalReport.AppendLine("【实验配置】");
        if (mainController != null)
        {
            finalReport.AppendLine($"当前模式 (RenderMode): {mainController.currentSourceType}");
            finalReport.AppendLine($"数据路径: {mainController.dataFilePath}");
        }
        finalReport.AppendLine($"判定容差 (Ray Tolerance): {rayToleranceAngle} 度");
        finalReport.AppendLine("");

        finalReport.AppendLine("【堵塞物列表】");
        for (int i = 0; i < allTargets.Count; i++)
        {
            finalReport.AppendLine($"  [{i}] ID: {allTargets[i].targetID} (Name: {allTargets[i].name})");
        }
        finalReport.AppendLine("");

        finalReport.AppendLine("【实验结果】");
        finalReport.AppendLine($"总耗时 (秒): {totalDuration:F2}");
        finalReport.AppendLine($"发现进度: {hitHistory.Count} / {allTargets.Count}");
        foreach (var id in hitHistory) finalReport.AppendLine($"  - 已发现: {id}");
        finalReport.AppendLine("------------------------------------");
        finalReport.AppendLine("");

        // 所有的 Debug.Log (包括AI的，放大镜的) 都在这里
        finalReport.AppendLine("【系统运行完整日志】");
        finalReport.Append(logBuilder.ToString());
        finalReport.AppendLine("========== 报告结束 ==========");

        try
        {
            if (!Directory.Exists(saveDirectory)) Directory.CreateDirectory(saveDirectory);
            string filename = $"Experiment_Report_{fileTimestamp}.txt";
            string fullPath = Path.Combine(saveDirectory, filename);

            // 暂时移除监听，避免 WriteAllText 产生额外的 Log 导致递归（虽然不太可能，但为了保险）
            Application.logMessageReceived -= HandleLog;
            File.WriteAllText(fullPath, finalReport.ToString(), Encoding.UTF8);
            Debug.Log($"[File] 报告已保存至: {fullPath}");
            Application.logMessageReceived += HandleLog;
        }
        catch (Exception e)
        {
            Debug.LogError($"保存文件失败: {e.Message}");
        }
    }

    // =========================================================
    // 设备获取辅助函数
    // =========================================================
    void GetDevices()
    {
        if (!leftHandDevice.isValid) leftHandDevice = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
        if (!rightHandDevice.isValid) rightHandDevice = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
    }

    bool CheckStartInput()
    {
        if (leftHandDevice.isValid)
        {
            leftHandDevice.TryGetFeatureValue(CommonUsages.triggerButton, out bool tr);
            leftHandDevice.TryGetFeatureValue(CommonUsages.primaryButton, out bool pr);
            leftHandDevice.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 joy);
            if (tr || pr || joy.magnitude > 0.1f) return true;
        }
        return false;
    }
}