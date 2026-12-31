using UnityEngine;
using System.IO;
using UnityEngine.XR;

public class FPSLogger : MonoBehaviour
{
    [Header("记录设置")]
    public string fileName = "FPS_Log.csv";
    public float recordInterval = 0.1f; // 0.1 秒记录一次

    // --- 帧率计算相关 ---
    private float timer = 0f;
    private int frameCount = 0;

    // --- 状态追踪相关 ---
    private bool isMagnifierActive = false;
    private bool lastAButtonState = false;

    // --- 文件写入相关 ---
    private string filePath;
    private StreamWriter writer;

    void Start()
    {
        filePath = Path.Combine(Application.dataPath, "../", fileName);

        // 初始化并写入表头，增加 FrameTime(ms)
        writer = new StreamWriter(filePath, false);
        writer.WriteLine("Time(s),FPS,FrameTime(ms),State");

        Debug.Log(">>> [FPSLogger] 开始记录帧率，文件路径: " + filePath);
    }

    void Update()
    {
        // 1. 独立运行：每帧最高优先级检测按键输入
        CheckMagnifierInput();

        // 2. 帧数与真实时间累加
        timer += Time.unscaledDeltaTime;
        frameCount++;

        // 3. 时间窗口结算：达到 0.1 秒时写入数据
        if (timer >= recordInterval && frameCount > 0)
        {
            // 计算平均 FPS
            float realFPS = frameCount / timer;

            // 计算单帧平均延迟 (毫秒)
            // 公式: (总时间 / 总帧数) * 1000
            float frameTimeMs = (timer / frameCount) * 1000f;

            // 状态转化为可读字符串
            string currentState = isMagnifierActive ? "Magnifier_ON" : "Baseline_OFF";

            // 写入 CSV (FPS 保留1位小数，ms 保留2位小数)
            writer.WriteLine($"{Time.realtimeSinceStartup:F2},{realFPS:F1},{frameTimeMs:F2},{currentState}");

            // 重置时间窗口与帧计数器
            timer = 0f;
            frameCount = 0;
        }
    }

    /// <summary>
    /// 独立管理的输入检测函数
    /// </summary>
    private void CheckMagnifierInput()
    {
        InputDevice rightHand = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
        if (rightHand.isValid)
        {
            bool isAButtonDown;
            if (rightHand.TryGetFeatureValue(CommonUsages.primaryButton, out isAButtonDown))
            {
                // 仅在按键“从抬起到按下”的瞬间触发状态翻转
                if (isAButtonDown && !lastAButtonState)
                {
                    isMagnifierActive = !isMagnifierActive;
                }

                // 无论是否翻转，都必须更新上一帧的物理状态
                lastAButtonState = isAButtonDown;
            }
        }
    }

    void OnDestroy()
    {
        if (writer != null)
        {
            writer.Close();
            Debug.Log(">>> [FPSLogger] 帧率与延迟记录已保存完毕！");
        }
    }
}