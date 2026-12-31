using UnityEngine;
using UnityEngine.XR;
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;

public class ClinicalTrialLogger : MonoBehaviour
{
    // 供 SpatialAIAgent 自动访问的全局入口
    public static ClinicalTrialLogger Instance { get; private set; }

    [Header("文件保存路径")]
    public string saveDirectory = @"D:\VR_Experiment_Data";
    public string doctorID = "Doctor_01";
    public string currentCondition = "DP-LENS"; // "2D_CT" 或 "Pure_3D"

    [Header("设备引用")]
    public Transform leftHandTransform;

    [Header("标记球半径设置")]
    [Tooltip("肿瘤球的半径 (默认7)")]
    public float tumorRadius = 25.0f;
    [Tooltip("动静脉球的半径 (默认4)")]
    public float vesselRadius = 4.0f;

    [Header("记录设置")]
    public float recordInterval = 0.1f; // 默认每 0.1 秒记录一次 FPS 和状态

    // --- 独立并列的实验状态 ---
    private bool isObserving = false;
    private bool isTesting = false;

    private float observationStartTime;
    private float testingStartTime;

    // --- 放大镜状态与右手A键记录 ---
    private bool isLensActive = false;
    private bool lastRightAState = false;

    // --- 生成的标记球 (左手) ---
    private GameObject arteryBall; // 动脉 (蓝)
    private GameObject veinBall;   // 静脉 (红)
    private GameObject tumorBall;  // 肿瘤 (绿)

    // --- 左手输入状态与防连发 ---
    private bool lastLeftTriggerState = false;
    private bool lastLeftGripState = false;
    private bool lastLeftJoystickClickState = false;

    // --- 双击判定逻辑计时器 ---
    private int gripClickCount = 0;
    private float lastGripClickTime = 0f;
    private float doubleClickThreshold = 0.3f; // 0.3秒内连按两次算双击

    // --- 帧率记录相关 (融合了 FPSLogger 的机制) ---
    private float fpsTimer = 0f;
    private int fpsFrameCount = 0;

    // --- 语音交互统计缓存（用于最终 TXT 报告汇总） ---
    private int voiceCommandCount = 0;
    private int voiceSuccessCount = 0;
    private List<double> asrLatencyList = new List<double>();
    private List<double> llmLatencyList = new List<double>();
    private List<double> textToLensLatencyList = new List<double>();
    private List<double> e2eLatencyList = new List<double>();

    // --- 日志与数据缓存 ---
    private StringBuilder txtLogBuilder = new StringBuilder();
    private StringBuilder csvDataBuilder = new StringBuilder();

    void Awake()
    {
        Instance = this;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    void Start()
    {
        if (!Directory.Exists(saveDirectory)) Directory.CreateDirectory(saveDirectory);

        // 在原有 11 列之后追加语音延迟列，保持向前兼容
        csvDataBuilder.AppendLine("Timestamp,TimeSinceStart,Is_Observing,Is_Testing,FPS,FrameTime(ms),Lens_Status,Action,Artery_Pos,Vein_Pos,Tumor_Pos,ASR_Latency_ms,LLM_Latency_ms,TextToLens_ms,Total_Voice_E2E_ms,Voice_Target_ID");

        LogToTXT($"[系统就绪] 医生编号: {doctorID}, 当前环境: {currentCondition}");
        LogToTXT("控制快捷键: [L]观察模式 | [O]测试模式 | [P]结束并导出");
    }

    void Update()
    {
        // ==========================================
        // 1. 独立并列的键盘控制逻辑
        // ==========================================
        if (Input.GetKeyDown(KeyCode.L))
        {
            if (!isObserving) StartObservation();
            else StopObservation();
        }

        if (Input.GetKeyDown(KeyCode.O))
        {
            if (!isTesting) StartTesting();
            else StopTesting();
        }

        if (Input.GetKeyDown(KeyCode.P))
        {
            EndAndExportEverything();
        }

        // ==========================================
        // 2. 核心状态监视与数据记录
        // ==========================================
        if (isObserving || isTesting)
        {
            HandleRightHandLensTracking();

            // 帧率累计
            fpsTimer += Time.unscaledDeltaTime;
            fpsFrameCount++;

            // 按照指定的 recordInterval (默认 0.1 秒) 写入 CSV
            if (fpsTimer >= recordInterval && fpsFrameCount > 0)
            {
                RecordCSVRow("Tracking Status");
                fpsTimer = 0f;
                fpsFrameCount = 0;
            }

            if (isTesting)
            {
                HandleLeftHandMarking();
            }
        }
    }

    // ==========================================
    // 新增：供 SpatialAIAgent 调用的语音交互记录接口
    // ==========================================
    public void LogVoiceRecordStart(string triggerSource)
    {
        voiceCommandCount++;
        LogToTXT($"[语音交互 #{voiceCommandCount}] 按下 {triggerSource} -> 开始录音");
        RecordCSVRow($"Voice Record Start ({triggerSource})");
    }

    public void LogVoiceRecordStop(string triggerSource, double audioDurationSec)
    {
        LogToTXT($"[语音交互 #{voiceCommandCount}] 按下 {triggerSource} -> 停止录音 (录音时长: {audioDurationSec:F2}s)，开始 ASR 识别");
        RecordCSVRow($"Voice Record Stop ({triggerSource})");
    }

    public void LogVoiceAsrResult(string transcript, double asrMs, bool success, string errorMsg = "")
    {
        if (success)
        {
            asrLatencyList.Add(asrMs);
            LogToTXT($"[语音转文本完成 #{voiceCommandCount}] ASR延迟: {asrMs:F1} ms | 识别内容: \"{transcript}\"");
            RecordCSVRow("Voice ASR Done", asrMs: asrMs);
        }
        else
        {
            LogToTXT($"[语音转文本失败 #{voiceCommandCount}] ASR耗时: {asrMs:F1} ms | 原因: {errorMsg}");
            RecordCSVRow("Voice ASR Failed", asrMs: asrMs);
        }
    }

    public void LogVoiceLlmAndLensResult(
        string transcript,
        double asrMs,
        double llmMs,
        double textToLensMs,
        double totalE2eMs,
        string targetId,
        string reasoning,
        bool lensTriggered,
        string errorMsg = "")
    {
        string cleanReason = string.IsNullOrEmpty(reasoning)
            ? ""
            : reasoning.Replace("\r", " ").Replace("\n", " ").Trim();

        if (lensTriggered)
        {
            voiceSuccessCount++;
            llmLatencyList.Add(llmMs);
            textToLensLatencyList.Add(textToLensMs);
            e2eLatencyList.Add(totalE2eMs);

            LogToTXT(
                $"[自动放大镜触发 #{voiceCommandCount}] 目标: {targetId} | " +
                $"文本: \"{transcript}\" | " +
                $"ASR延迟: {asrMs:F1} ms | LLM延迟: {llmMs:F1} ms | " +
                $"文本->放大镜启动延迟: {textToLensMs:F1} ms | 端到端总延迟: {totalE2eMs:F1} ms | " +
                $"Reasoning: {cleanReason}"
            );

            RecordCSVRow(
                "Voice AutoSnake Triggered",
                asrMs: asrMs,
                llmMs: llmMs,
                textToLensMs: textToLensMs,
                totalE2eMs: totalE2eMs,
                voiceTargetId: targetId
            );
        }
        else
        {
            LogToTXT(
                $"[自动放大镜未触发 #{voiceCommandCount}] 文本: \"{transcript}\" | " +
                $"ASR延迟: {asrMs:F1} ms | LLM耗时: {llmMs:F1} ms | " +
                $"文本->结束耗时: {textToLensMs:F1} ms | 目标: {targetId} | 原因: {errorMsg}"
            );

            RecordCSVRow(
                "Voice AutoSnake Failed",
                asrMs: asrMs,
                llmMs: llmMs,
                textToLensMs: textToLensMs,
                totalE2eMs: totalE2eMs,
                voiceTargetId: targetId
            );
        }
    }

    // ==========================================
    // 观察模式核心：追踪右手 A 键
    // ==========================================
    void HandleRightHandLensTracking()
    {
        InputDevice rightDevice = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
        if (!rightDevice.isValid) return;

        if (rightDevice.TryGetFeatureValue(CommonUsages.primaryButton, out bool isAPressed))
        {
            if (isAPressed && !lastRightAState)
            {
                isLensActive = !isLensActive;
                string statusStr = isLensActive ? "开启 (ON)" : "关闭 (OFF)";
                LogToTXT($"[放大镜操作] 医生按下右手 A 键 -> 放大镜状态切换为: {statusStr}");
                // 按下的瞬间强制在 CSV 中记录一行动作
                RecordCSVRow($"Lens Toggled {statusStr}");
            }
            lastRightAState = isAPressed;
        }
    }

    // ==========================================
    // 测试模式核心：左手凭空打点 (含单击/双击)
    // ==========================================
    void HandleLeftHandMarking()
    {
        if (leftHandTransform == null) return;

        InputDevice leftDevice = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
        if (!leftDevice.isValid) return;

        // 1. 摇杆按下 (Joystick Click) -> 动脉 (蓝)
        if (leftDevice.TryGetFeatureValue(CommonUsages.primary2DAxisClick, out bool isJoystickClicked))
        {
            if (isJoystickClicked && !lastLeftJoystickClickState)
            {
                PlaceMarker(ref arteryBall, "靶动脉 (Artery)", Color.blue, vesselRadius * 2f);
                leftDevice.SendHapticImpulse(0, 0.6f, 0.1f);
            }
            lastLeftJoystickClickState = isJoystickClicked;
        }

        // 2. 侧边握把键 (Grip) -> 单击静脉(红)，双击动脉(蓝)
        if (leftDevice.TryGetFeatureValue(CommonUsages.gripButton, out bool isGripPressed))
        {
            if (isGripPressed && !lastLeftGripState)
            {
                gripClickCount++;
                if (gripClickCount == 1) lastGripClickTime = Time.time;
            }
            lastLeftGripState = isGripPressed;
        }

        if (gripClickCount > 0 && (Time.time - lastGripClickTime) > doubleClickThreshold)
        {
            if (gripClickCount == 1)
            {
                PlaceMarker(ref veinBall, "靶静脉 (Vein)", Color.red, vesselRadius * 2f);
                leftDevice.SendHapticImpulse(0, 0.4f, 0.1f);
            }
            else if (gripClickCount >= 2)
            {
                PlaceMarker(ref arteryBall, "靶动脉 (Artery)", Color.blue, vesselRadius * 2f);
                leftDevice.SendHapticImpulse(0, 0.6f, 0.1f);
            }
            gripClickCount = 0;
        }

        // 3. 扳机键 (Trigger) -> 肿瘤 (绿)
        if (leftDevice.TryGetFeatureValue(CommonUsages.triggerButton, out bool isTriggerPressed))
        {
            if (isTriggerPressed && !lastLeftTriggerState)
            {
                PlaceMarker(ref tumorBall, "肿瘤 (Tumor)", Color.green, tumorRadius * 2f);
                leftDevice.SendHapticImpulse(0, 0.9f, 0.15f);
            }
            lastLeftTriggerState = isTriggerPressed;
        }
    }

    void PlaceMarker(ref GameObject ball, string targetName, Color color, float size)
    {
        Vector3 pos = leftHandTransform.position;
        float elapsed = Time.time - testingStartTime;

        if (ball == null)
        {
            ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            ball.name = targetName;
            ball.transform.localScale = Vector3.one * size;
            Destroy(ball.GetComponent<Collider>());

            Material mat = new Material(Shader.Find("Unlit/Color"));
            mat.color = color;
            ball.GetComponent<Renderer>().material = mat;

            LogToTXT($"[打点创建] {targetName} | 坐标: {pos.ToString("F4")} | 测试开始后第 {elapsed:F2} 秒放球");
        }
        else
        {
            LogToTXT($"[打点修改] {targetName} 位置更新至: {pos.ToString("F4")} | 测试开始后第 {elapsed:F2} 秒移动");
        }

        // 【关键修复】：将位置赋值移到 if-else 外面，保证每次操作都一定把球放到左手位置
        ball.transform.position = pos;

        RecordCSVRow($"Marked {targetName}");
    }

    // ==========================================
    // 自由状态切分控制函数
    // ==========================================
    void StartObservation()
    {
        isObserving = true;
        observationStartTime = Time.time;
        LogToTXT(">>> 医生开启【观察模式】(L)。");
        RecordCSVRow("Observation Mode ON");
    }

    void StopObservation()
    {
        isObserving = false;
        LogToTXT($">>> 医生关闭【观察模式】(L)。");
        RecordCSVRow("Observation Mode OFF");
    }

    void StartTesting()
    {
        isTesting = true;
        testingStartTime = Time.time;
        LogToTXT(">>> 医生开启【测试模式】(O)。开始记录打点。");
        RecordCSVRow("Testing Mode ON");
    }

    void StopTesting()
    {
        isTesting = false;
        LogToTXT($">>> 医生关闭【测试模式】(O)。");
        RecordCSVRow("Testing Mode OFF");
    }

    void EndAndExportEverything()
    {
        isObserving = false;
        isTesting = false;

        LogToTXT("==============================================");
        LogToTXT(">>> [P 键触发] 实验强行终止并生成最终报告文件...");
        LogToTXT("==============================================");

        string aPos = arteryBall != null ? arteryBall.transform.position.ToString("F4") : "未标记 (Missing)";
        string vPos = veinBall != null ? veinBall.transform.position.ToString("F4") : "未标记 (Missing)";
        string tPos = tumorBall != null ? tumorBall.transform.position.ToString("F4") : "未标记 (Missing)";

        LogToTXT("【测试模式最终打点快照】");
        LogToTXT($"最终 -> 肿瘤中心坐标: {tPos}");
        LogToTXT($"最终 -> 靶动脉根坐标: {aPos}");
        LogToTXT($"最终 -> 靶静脉根坐标: {vPos}");

        LogToTXT("【语音交互与延迟汇总】");
        LogToTXT($"语音发起次数: {voiceCommandCount} | 成功触发自动放大镜次数: {voiceSuccessCount}");
        if (asrLatencyList.Count > 0)
            LogToTXT($"平均 ASR 语音转文本延迟: {CalcMean(asrLatencyList):F1} ms (N={asrLatencyList.Count})");
        if (llmLatencyList.Count > 0)
            LogToTXT($"平均 LLM 推理延迟: {CalcMean(llmLatencyList):F1} ms | 平均 文本->放大镜启动延迟: {CalcMean(textToLensLatencyList):F1} ms | 平均 端到端总延迟: {CalcMean(e2eLatencyList):F1} ms (N={llmLatencyList.Count})");

        SaveFilesToDisk();
    }

    // ==========================================
    // 底层数据组装与写盘
    // ==========================================
    void RecordCSVRow(
        string action,
        double? asrMs = null,
        double? llmMs = null,
        double? textToLensMs = null,
        double? totalE2eMs = null,
        string voiceTargetId = "")
    {
        float timeSinceStart = Time.time;
        float realFPS = (fpsFrameCount > 0 && fpsTimer > 0) ? (fpsFrameCount / fpsTimer) : (1.0f / Time.unscaledDeltaTime);
        float frameTimeMs = (fpsFrameCount > 0 && fpsTimer > 0) ? ((fpsTimer / fpsFrameCount) * 1000f) : (Time.unscaledDeltaTime * 1000f);

        string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
        string lensStatus = isLensActive ? "OPEN" : "CLOSE";

        string aPos = arteryBall != null ? arteryBall.transform.position.ToString("F3").Replace(",", "") : "None";
        string vPos = veinBall != null ? veinBall.transform.position.ToString("F3").Replace(",", "") : "None";
        string tPos = tumorBall != null ? tumorBall.transform.position.ToString("F3").Replace(",", "") : "None";

        string cleanAction = (action ?? "").Replace(",", " ").Replace("\r", " ").Replace("\n", " ");
        string cleanTarget = (voiceTargetId ?? "").Replace(",", " ").Replace("\r", " ").Replace("\n", " ");

        string asrCol = asrMs.HasValue ? asrMs.Value.ToString("F1") : "";
        string llmCol = llmMs.HasValue ? llmMs.Value.ToString("F1") : "";
        string ttlCol = textToLensMs.HasValue ? textToLensMs.Value.ToString("F1") : "";
        string e2eCol = totalE2eMs.HasValue ? totalE2eMs.Value.ToString("F1") : "";

        string row = $"{timestamp},{timeSinceStart:F2},{isObserving},{isTesting},{realFPS:F1},{frameTimeMs:F2},{lensStatus},{cleanAction},{aPos},{vPos},{tPos},{asrCol},{llmCol},{ttlCol},{e2eCol},{cleanTarget}";
        csvDataBuilder.AppendLine(row);
    }

    double CalcMean(List<double> values)
    {
        if (values == null || values.Count == 0) return 0.0;
        double sum = 0.0;
        for (int i = 0; i < values.Count; i++) sum += values[i];
        return sum / values.Count;
    }

    void LogToTXT(string msg)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
        string logLine = $"[{timestamp}] {msg}";
        txtLogBuilder.AppendLine(logLine);
        Debug.Log(logLine);
    }

    void SaveFilesToDisk()
    {
        string filePrefix = $"{saveDirectory}\\{doctorID}_{currentCondition}_{DateTime.Now:yyyyMMdd_HHmmss}";
        try
        {
            File.WriteAllText(filePrefix + "_Report.txt", txtLogBuilder.ToString(), Encoding.UTF8);
            File.WriteAllText(filePrefix + "_Data.csv", csvDataBuilder.ToString(), Encoding.UTF8);
            Debug.Log($"<color=green>[数据写盘成功] 目标路径: {filePrefix}</color>");
        }
        catch (Exception e)
        {
            Debug.LogError($"[写盘失败] 错误信息: {e.Message}");
        }
    }
}