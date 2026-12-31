using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.XR;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;

// =========================================================
// 1. 定义数据结构（保持原有公开结构不变）
// =========================================================

// 发送给 AIHubMix (OpenAI 兼容格式) 的请求体
[System.Serializable]
public class OpenAIRequest
{
    public string model;
    public float temperature;
    public List<OpenAIMessage> messages;
}

[System.Serializable]
public class OpenAIMessage
{
    public string role;
    public string content;
    public OpenAIMessage(string r, string c) { role = r; content = c; }
}

// 接收 API 返回的数据结构
[System.Serializable]
public class OpenAIResponse
{
    public List<OpenAIChoice> choices;
}

[System.Serializable]
public class OpenAIChoice
{
    public OpenAIMessage message;
}

// AI 返回的指令 JSON (核心业务逻辑)
[System.Serializable]
public class AgentCommand
{
    public string action;      // "SNAKE_EXTEND"
    public string target_id;   // "vessel_0"
    public string reasoning;
}

// =========================================================
// 2. 核心脚本
// =========================================================
public class SpatialAIAgent : MonoBehaviour
{
    public enum AsrProvider
    {
        OpenAI_Compatible_Multipart,   // 标准 /v1/audio/transcriptions (支持 AIHubMix whisper-1 / 本地 Qwen3-ASR 兼容服)
        QwenASR_DashScope_Compatible,  // 阿里云 DashScope 原生多模态接口 (qwen3-asr-flash，base64 WAV)
        IFlytek_WebSocket_Fixed        // 修复分片+英文+去重后的讯飞 WebSocket 接口
    }

    [Header("AIHubMix (Brain) Settings")]
    public string apiKey = "";
    public string apiUrl = "https://aihubmix.com/v1/chat/completions";
    public string modelName = "gpt-4o";
    [Tooltip("网络失败最大重试次数")]
    public int maxRetries = 2;

    [Header("ASR (Ear) Settings")]
    public AsrProvider asrProvider = AsrProvider.OpenAI_Compatible_Multipart;
    [Tooltip("Multipart 模式填 .../v1/audio/transcriptions；Qwen DashScope 模式填百炼域名即可（会自动转换原生端点）")]
    public string sttApiUrl = "https://aihubmix.com/v1/audio/transcriptions";
    [Tooltip("留空时自动复用上方 apiKey（如用 DashScope Qwen3-ASR，请填 DashScope API Key）")]
    public string sttApiKey = "";
    [Tooltip("AIHubMix 可填 whisper-1 或 gpt-4o-mini-transcribe；DashScope 可填 qwen3-asr-flash")]
    public string sttModel = "whisper-1";
    [Tooltip("英文指令填 en，中文填 zh（讯飞模式自动映射为 en_us / zh_cn）")]
    public string sttLanguage = "en";

    [Header("iFlytek (Ear) Settings (仅选择 IFlytek_WebSocket_Fixed 时需要)")]
    public string iatUrl = "wss://iat-api.xfyun.cn/v2/iat";
    public string iatAppId = "";
    public string iatApiKey = "";
    public string iatApiSecret = "";

    [Header("References")]
    public SemanticKnowledgeBase knowledgeBase;
    public RunTimeController runtimeController;
    [Tooltip("留空时自动查找场景中的 ClinicalTrialLogger")]
    public ClinicalTrialLogger trialLogger;

    // --- 内部状态 ---
    private bool isRecording = false;
    private AudioClip micClip;
    private string micDeviceName;
    private bool lastBButtonState = false; // 用于检测按键按下瞬间
    private int detectedQwenAsrFormat = -1;

    // 自动获取 ClinicalTrialLogger，防止未手动拖拽
    private ClinicalTrialLogger Logger
    {
        get
        {
            if (trialLogger == null)
            {
                trialLogger = ClinicalTrialLogger.Instance != null
                    ? ClinicalTrialLogger.Instance
                    : FindObjectOfType<ClinicalTrialLogger>();
            }
            return trialLogger;
        }
    }

    // --- ASR 私有反序列化结构 ---
    [Serializable] private class SttRespBody { public string text; }
    [Serializable] private class DashScopeResp { public DashScopeOutput output; }
    [Serializable] private class DashScopeOutput { public List<DashScopeChoice> choices; }
    [Serializable] private class DashScopeChoice { public DashScopeMsg message; }
    [Serializable] private class DashScopeMsg { public List<DashScopeContentItem> content; }
    [Serializable] private class DashScopeContentItem { public string text; }

    // 与 LLMBenchmarkRunner.cs 保持一致的 Reason-First System Prompt
    private const string SYSTEM_PROMPT = @"You are a VR Vascular Assistant.
Analyze the provided [VISIBLE DATA] and the [USER INPUT].

Logic:
1. First, analyze the user's final intent in ""reasoning"" (if the user self-corrects, discard the initial target and resolve only the revised target) and verify its exact attributes against [VISIBLE DATA].
2. If multiple matches exist, pick the best one.
3. Return a JSON command with ""reasoning"" FIRST, followed by ""action"" and ""target_id"" matching your final verified ID.

Output Format (JSON ONLY, NO MARKDOWN):
{ ""reasoning"": ""..."", ""action"": ""SNAKE_EXTEND"", ""target_id"": ""vessel_xx"" }";

    void Start()
    {
        // 初始化麦克风
        if (Microphone.devices.Length > 0)
        {
            micDeviceName = Microphone.devices[0];
            Debug.Log($"[SpatialAI] 麦克风就绪: {micDeviceName} | ASR: {asrProvider} ({sttModel}) | LLM: {modelName}");
        }
        else
        {
            Debug.LogError("[SpatialAI] 未找到麦克风！语音功能将不可用。");
        }
    }

    void Update()
    {
        HandleVRInput();
    }

    // =========================================================
    // 3. VR 输入与录音控制
    // =========================================================
    void HandleVRInput()
    {
        // 获取右手手柄
        InputDevice rightHand = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);

        // 键盘调试 (按 V 键模拟 B 键；放在手柄判空之前，未戴头盔也能直接测)
        if (Input.GetKeyDown(KeyCode.V))
        {
            if (!isRecording) StartRecording(rightHand, "Keyboard_V");
            else StopRecordingAndProcess(rightHand, "Keyboard_V");
        }

        if (!rightHand.isValid) return;

        // 获取 B 键 (SecondaryButton)
        bool bButtonValue;
        if (rightHand.TryGetFeatureValue(CommonUsages.secondaryButton, out bButtonValue))
        {
            // 检测按下瞬间 (Down)
            if (bButtonValue && !lastBButtonState)
            {
                if (!isRecording)
                {
                    StartRecording(rightHand, "RightHand_B");
                }
                else
                {
                    StopRecordingAndProcess(rightHand, "RightHand_B");
                }
            }
            lastBButtonState = bButtonValue;
        }
    }

    void StartRecording(InputDevice device, string triggerSource)
    {
        if (string.IsNullOrEmpty(micDeviceName))
        {
            Debug.LogError("[Voice] 无可用麦克风，无法录音！");
            return;
        }

        Debug.Log($">>> [Voice] 开始录音 ({triggerSource}) <<<");
        isRecording = true;

        // 震动反馈
        if (device.isValid) device.SendHapticImpulse(0, 0.5f, 0.1f);

        // 16k 采样率录音
        micClip = Microphone.Start(micDeviceName, false, 30, 16000);

        // 写入实验日志
        if (Logger != null) Logger.LogVoiceRecordStart(triggerSource);
    }

    void StopRecordingAndProcess(InputDevice device, string triggerSource)
    {
        Debug.Log($">>> [Voice] 停止录音 ({triggerSource})，开始识别... <<<");
        isRecording = false;

        // 端到端计时：从停止说话瞬间开始，直到自动放大镜启动
        System.Diagnostics.Stopwatch e2eSw = System.Diagnostics.Stopwatch.StartNew();

        // 震动反馈
        if (device.isValid) device.SendHapticImpulse(0, 0.5f, 0.1f);

        int lastPos = Microphone.GetPosition(micDeviceName);
        Microphone.End(micDeviceName);

        double audioDurationSec = (micClip != null && micClip.frequency > 0 && lastPos > 0)
            ? (double)lastPos / micClip.frequency
            : 0.0;

        if (Logger != null) Logger.LogVoiceRecordStop(triggerSource, audioDurationSec);

        // 启动处理流程
        StartCoroutine(ProcessAudioPipeline(micClip, lastPos, e2eSw));
    }

    // =========================================================
    // 4. 音频处理与识别管线 (Pipeline)
    // =========================================================
    IEnumerator ProcessAudioPipeline(AudioClip clip, int lastPos, System.Diagnostics.Stopwatch e2eSw)
    {
        if (clip == null || lastPos <= 0)
        {
            if (Logger != null) Logger.LogVoiceAsrResult("", 0.0, false, "录音为空或时长过短");
            yield break;
        }

        // 1. 转码：AudioClip -> 标准 16kHz Mono PCM16 & WAV
        if (!ConvertAudioClipTo16kMono(clip, lastPos, out byte[] pcm16k, out byte[] wav16k))
        {
            Debug.LogWarning("[SpatialAI] 音频转码失败，流程结束。");
            if (Logger != null) Logger.LogVoiceAsrResult("", 0.0, false, "音频转码失败");
            yield break;
        }

        // 2. 语音转文本 (ASR)
        Debug.Log($"[SpatialAI] 正在调用 ASR ({asrProvider})...");
        string userText = "";
        double asrMs = 0.0;
        string asrErr = "";

        yield return StartCoroutine(TranscribeAudioCoroutine(wav16k, pcm16k, (transcript, ms, err) =>
        {
            userText = transcript ?? "";
            asrMs = ms;
            asrErr = err ?? "";
        }));

        if (!string.IsNullOrEmpty(asrErr))
        {
            Debug.LogError($"[SpatialAI] ASR 失败 ({asrMs:F0}ms): {asrErr}");
            if (Logger != null) Logger.LogVoiceAsrResult("", asrMs, false, asrErr);
            yield break;
        }

        userText = userText.Trim();
        if (string.IsNullOrEmpty(userText))
        {
            Debug.LogWarning($"[SpatialAI] 未识别到有效语音 ({asrMs:F0}ms)，流程结束。");
            if (Logger != null) Logger.LogVoiceAsrResult("", asrMs, false, "未识别到有效语音");
            yield break;
        }

        // 记录 ASR 转写内容与耗时
        Debug.Log($"<color=yellow>[Voice Result] ({asrMs:F0}ms): {userText}</color>");
        if (Logger != null) Logger.LogVoiceAsrResult(userText, asrMs, true, "");

        // 3. 开始计时：文字交给大模型 -> 自动运行放大镜的延迟
        System.Diagnostics.Stopwatch textToLensSw = System.Diagnostics.Stopwatch.StartNew();
        StartCoroutine(ProcessLLMRequest(userText, asrMs, e2eSw, textToLensSw));
    }

    // =========================================================
    // 5. AIHubMix / GPT-4o 逻辑
    // =========================================================
    IEnumerator ProcessLLMRequest(
        string userText,
        double asrMs,
        System.Diagnostics.Stopwatch e2eSw,
        System.Diagnostics.Stopwatch textToLensSw)
    {
        Debug.Log($"<color=cyan>[AI Brain] Processing: {userText}</color>");

        // 1. 获取场景上下文
        string context = "No features visible.";
        if (knowledgeBase != null && Camera.main != null)
        {
            context = knowledgeBase.GenerateVascularContext(Camera.main.transform);
        }

        string fullSystemContent = $"{SYSTEM_PROMPT}\n\n[VISIBLE DATA]:\n{context}";

        // 2. 发送给 LLM（带超时与重试）
        string aiContent = null;
        double llmMs = 0.0;
        string httpErr = "";

        yield return StartCoroutine(CallLLMWithRetry(
            apiUrl, apiKey, modelName,
            fullSystemContent, userText,
            (content, ms, err) =>
            {
                aiContent = content;
                llmMs = ms;
                httpErr = err;
            }
        ));

        if (!string.IsNullOrEmpty(httpErr))
        {
            textToLensSw.Stop();
            e2eSw.Stop();
            Debug.LogError($"[AI Brain] API Error ({llmMs:F0}ms): {httpErr}");
            if (Logger != null)
            {
                Logger.LogVoiceLlmAndLensResult(
                    userText, asrMs, llmMs,
                    textToLensSw.Elapsed.TotalMilliseconds,
                    e2eSw.Elapsed.TotalMilliseconds,
                    "", "", false, httpErr
                );
            }
            yield break;
        }

        Debug.Log($"[AI Brain] Response ({llmMs:F0}ms): {aiContent}");
        ParseAndExecute(aiContent, userText, asrMs, llmMs, e2eSw, textToLensSw);
    }

    IEnumerator CallLLMWithRetry(string url, string key, string model, string systemContent, string userText, Action<string, double, string> onDone)
    {
        OpenAIRequest reqData = new OpenAIRequest
        {
            model = model,
            temperature = 0.1f,
            messages = new List<OpenAIMessage>
            {
                new OpenAIMessage("system", systemContent),
                new OpenAIMessage("user", userText)
            }
        };
        byte[] bodyRaw = Encoding.UTF8.GetBytes(JsonUtility.ToJson(reqData));
        string lastErr = "";
        double lastMs = 0.0;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyRaw);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.timeout = 45;
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Authorization", "Bearer " + key);
                yield return req.SendWebRequest();
                sw.Stop();
                lastMs = sw.Elapsed.TotalMilliseconds;

                if (req.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        OpenAIResponse resp = JsonUtility.FromJson<OpenAIResponse>(req.downloadHandler.text);
                        if (resp != null && resp.choices != null && resp.choices.Count > 0 && resp.choices[0].message != null)
                        {
                            onDone?.Invoke(resp.choices[0].message.content, lastMs, "");
                            yield break;
                        }
                        lastErr = "Empty choices in API response";
                    }
                    catch (Exception e)
                    {
                        lastErr = "Response wrapper parse error: " + e.Message;
                    }
                }
                else
                {
                    long code = req.responseCode;
                    string body = req.downloadHandler != null ? req.downloadHandler.text : "";
                    if (body.Length > 200) body = body.Substring(0, 200);
                    lastErr = $"HTTP {code}: {req.error} {body}";
                    if (code == 400 || code == 401 || code == 403 || code == 404) break;
                }
            }
            if (attempt < maxRetries) yield return new WaitForSeconds(1.5f * (attempt + 1));
        }

        onDone?.Invoke(null, lastMs, lastErr);
    }

    void ParseAndExecute(
        string aiContent,
        string userText,
        double asrMs,
        double llmMs,
        System.Diagnostics.Stopwatch e2eSw,
        System.Diagnostics.Stopwatch textToLensSw)
    {
        AgentCommand cmd = TryParseCmd(aiContent, out string parseErr);
        if (cmd == null)
        {
            textToLensSw.Stop();
            e2eSw.Stop();
            Debug.LogError($"[AI] JSON 解析失败 ({parseErr}): {aiContent}");
            if (Logger != null)
            {
                Logger.LogVoiceLlmAndLensResult(
                    userText, asrMs, llmMs,
                    textToLensSw.Elapsed.TotalMilliseconds,
                    e2eSw.Elapsed.TotalMilliseconds,
                    "", "", false, $"JSON 解析失败: {parseErr}"
                );
            }
            return;
        }

        string action = (cmd.action ?? "").Trim();
        string targetId = (cmd.target_id ?? "").Trim();

        if (action == "SNAKE_EXTEND" && !string.IsNullOrEmpty(targetId))
        {
            Debug.Log($"<color=green>[AI] Action: {action} -> Target: {targetId} | Reasoning: {cmd.reasoning}</color>");

            if (knowledgeBase != null && runtimeController != null)
            {
                List<Vector3> path = knowledgeBase.GetSnakePath(targetId);
                if (path != null)
                {
                    // 在启动自动放大镜的精确瞬间停止计时
                    textToLensSw.Stop();
                    e2eSw.Stop();
                    double textToLensMs = textToLensSw.Elapsed.TotalMilliseconds;
                    double totalE2eMs = e2eSw.Elapsed.TotalMilliseconds;

                    // 调用 RuntimeController 绘制路径 / 运行自动放大镜
                    runtimeController.TriggerAutoSnake(path);

                    if (Logger != null)
                    {
                        Logger.LogVoiceLlmAndLensResult(
                            userText, asrMs, llmMs,
                            textToLensMs, totalE2eMs,
                            targetId, cmd.reasoning, true, ""
                        );
                    }
                    return;
                }
                else
                {
                    textToLensSw.Stop();
                    e2eSw.Stop();
                    Debug.LogError($"[AI] 找不到 ID: {targetId}");
                    if (Logger != null)
                    {
                        Logger.LogVoiceLlmAndLensResult(
                            userText, asrMs, llmMs,
                            textToLensSw.Elapsed.TotalMilliseconds,
                            e2eSw.Elapsed.TotalMilliseconds,
                            targetId, cmd.reasoning, false, $"KnowledgeBase 找不到 ID: {targetId}"
                        );
                    }
                    return;
                }
            }
            else
            {
                textToLensSw.Stop();
                e2eSw.Stop();
                if (Logger != null)
                {
                    Logger.LogVoiceLlmAndLensResult(
                        userText, asrMs, llmMs,
                        textToLensSw.Elapsed.TotalMilliseconds,
                        e2eSw.Elapsed.TotalMilliseconds,
                        targetId, cmd.reasoning, false, "knowledgeBase 或 runtimeController 未绑定"
                    );
                }
                return;
            }
        }
        else
        {
            textToLensSw.Stop();
            e2eSw.Stop();
            Debug.LogWarning($"[AI] 未触发路径动作: action={action}, target_id={targetId}");
            if (Logger != null)
            {
                Logger.LogVoiceLlmAndLensResult(
                    userText, asrMs, llmMs,
                    textToLensSw.Elapsed.TotalMilliseconds,
                    e2eSw.Elapsed.TotalMilliseconds,
                    targetId, cmd.reasoning, false, $"无效动作: action={action}"
                );
            }
        }
    }

    AgentCommand TryParseCmd(string content, out string err)
    {
        err = "";
        if (string.IsNullOrEmpty(content)) { err = "empty_response"; return null; }
        string cleaned = content.Replace("```json", "").Replace("```", "").Trim();
        List<string> candidates = new List<string> { cleaned };
        int i = cleaned.IndexOf('{'), j = cleaned.LastIndexOf('}');
        if (i >= 0 && j > i) candidates.Add(cleaned.Substring(i, j - i + 1));

        foreach (string c in candidates)
        {
            try
            {
                AgentCommand obj = JsonUtility.FromJson<AgentCommand>(c);
                if (obj != null && (!string.IsNullOrEmpty(obj.action) || !string.IsNullOrEmpty(obj.target_id)))
                    return obj;
            }
            catch { }
        }
        err = "json_parse_error";
        return null;
    }

    // =========================================================
    // 6. ASR 语音转文本模块（与 LLMBenchmarkRunner 一致，支持 3 种后端）
    // =========================================================
    IEnumerator TranscribeAudioCoroutine(byte[] wav16kBytes, byte[] pcm16kBytes, Action<string, double, string> onDone)
    {
        if (asrProvider == AsrProvider.OpenAI_Compatible_Multipart)
        {
            yield return StartCoroutine(CallOpenAIMultipartStt(wav16kBytes, onDone));
        }
        else if (asrProvider == AsrProvider.QwenASR_DashScope_Compatible)
        {
            yield return StartCoroutine(CallQwenAsrChatStt(wav16kBytes, onDone));
        }
        else
        {
            yield return StartCoroutine(CallIFlytekSttFixed(pcm16kBytes, onDone));
        }
    }

    // B1: OpenAI 兼容 multipart/form-data (/v1/audio/transcriptions)
    IEnumerator CallOpenAIMultipartStt(byte[] wavBytes, Action<string, double, string> onDone)
    {
        string url = sttApiUrl.Trim();
        string key = string.IsNullOrWhiteSpace(sttApiKey) ? apiKey : sttApiKey.Trim();
        string lastErr = "";
        double lastMs = 0.0;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            List<IMultipartFormSection> form = new List<IMultipartFormSection>
            {
                new MultipartFormFileSection("file", wavBytes, "command.wav", "audio/wav"),
                new MultipartFormDataSection("model", sttModel)
            };
            if (!string.IsNullOrWhiteSpace(sttLanguage))
                form.Add(new MultipartFormDataSection("language", sttLanguage.Trim()));

            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            using (UnityWebRequest req = UnityWebRequest.Post(url, form))
            {
                req.timeout = 45;
                req.SetRequestHeader("Authorization", "Bearer " + key);
                yield return req.SendWebRequest();
                sw.Stop();
                lastMs = sw.Elapsed.TotalMilliseconds;

                if (req.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        SttRespBody resp = JsonUtility.FromJson<SttRespBody>(req.downloadHandler.text);
                        if (resp != null && resp.text != null)
                        {
                            onDone?.Invoke(resp.text.Trim(), lastMs, "");
                            yield break;
                        }
                        lastErr = "Empty text field in STT response: " + req.downloadHandler.text;
                    }
                    catch (Exception e)
                    {
                        lastErr = "STT JSON parse error: " + e.Message;
                    }
                }
                else
                {
                    long code = req.responseCode;
                    string msg = req.downloadHandler != null ? req.downloadHandler.text : "";
                    if (msg.Length > 200) msg = msg.Substring(0, 200);
                    lastErr = $"STT HTTP {code}: {req.error} {msg}";
                    if (code == 400 || code == 401 || code == 403 || code == 404) break;
                }
            }
            if (attempt < maxRetries) yield return new WaitForSeconds(1.2f * (attempt + 1));
        }

        onDone?.Invoke("", lastMs, lastErr);
    }

    // B2: 阿里云百炼 Qwen-Audio-3.0-ASR 官方原生 HTTP 协议
    IEnumerator CallQwenAsrChatStt(byte[] wavBytes, Action<string, double, string> onDone)
    {
        if (detectedQwenAsrFormat < 0)
        {
            string probeLog = "";
            for (int mode = 0; mode < 4; mode++)
            {
                string pText = "", pErr = "";
                double pMs = 0.0;
                yield return StartCoroutine(SendQwenAsrOnce(mode, wavBytes, (t, ms, e) => { pText = t; pMs = ms; pErr = e; }));
                if (string.IsNullOrEmpty(pErr) && !string.IsNullOrWhiteSpace(pText))
                {
                    detectedQwenAsrFormat = mode;
                    Debug.Log($"<color=lime>[SpatialAI] 百炼 Qwen-ASR 联通成功！锁定 Mode {mode}（转写: \"{pText}\"）</color>");
                    onDone?.Invoke(pText, pMs, "");
                    yield break;
                }
                probeLog += $"[Mode {mode}: {pErr}] ";
            }

            onDone?.Invoke("", 0.0, "Qwen ASR probe failed: " + probeLog);
            yield break;
        }

        string lastErr = "";
        double lastMs = 0.0;
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            string text = "", err = "";
            double ms = 0.0;
            yield return StartCoroutine(SendQwenAsrOnce(detectedQwenAsrFormat, wavBytes, (t, m, e) => { text = t; ms = m; err = e; }));
            lastMs = ms;
            lastErr = err;
            if (string.IsNullOrEmpty(err) && !string.IsNullOrWhiteSpace(text))
            {
                onDone?.Invoke(text, ms, "");
                yield break;
            }
            if (err.Contains("HTTP 400") || err.Contains("HTTP 401") || err.Contains("HTTP 403") || err.Contains("HTTP 404"))
                break;
            if (attempt < maxRetries) yield return new WaitForSeconds(1.2f * (attempt + 1));
        }

        onDone?.Invoke("", lastMs, lastErr);
    }

    IEnumerator SendQwenAsrOnce(int mode, byte[] wavBytes, Action<string, double, string> onDone)
    {
        Uri u = new Uri(sttApiUrl.Trim());
        string targetUrl = $"{u.Scheme}://{u.Authority}/api/v1/services/aigc/multimodal-generation/generation";

        string key = string.IsNullOrWhiteSpace(sttApiKey) ? apiKey : sttApiKey.Trim();
        string lang = string.IsNullOrWhiteSpace(sttLanguage) ? "en" : sttLanguage.Trim();
        string b64 = Convert.ToBase64String(wavBytes);
        string mEsc = EscapeJson(sttModel);
        string lEsc = EscapeJson(lang);

        string parametersJson;
        if (mode == 0)
            parametersJson = $"{{\"format\":\"wav\",\"sample_rate\":16000,\"language_hints\":[\"{lEsc}\"]}}";
        else if (mode == 1)
            parametersJson = $"{{\"format\":\"wav\",\"sample_rate\":\"16000\",\"language_hints\":[\"{lEsc}\"]}}";
        else
            parametersJson = "{\"format\":\"wav\",\"sample_rate\":16000}";

        string jsonBody =
            "{" +
            $"\"model\":\"{mEsc}\"," +
            "\"input\":{\"messages\":[{\"role\":\"user\",\"content\":[{" +
            "\"type\":\"input_audio\"," +
            $"\"input_audio\":{{\"data\":\"data:audio/wav;base64,{b64}\"}}" +
            "}]}]}," +
            $"\"parameters\":{parametersJson}" +
            "}";

        byte[] bodyRaw = Encoding.UTF8.GetBytes(jsonBody);
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        using (UnityWebRequest req = new UnityWebRequest(targetUrl, "POST"))
        {
            req.uploadHandler = new UploadHandlerRaw(bodyRaw);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.timeout = 45;
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("Authorization", "Bearer " + key);
            req.SetRequestHeader("X-DashScope-SSE", "disable");
            yield return req.SendWebRequest();
            sw.Stop();
            HandleAsrResponse(req, sw.Elapsed.TotalMilliseconds, onDone);
        }
    }

    void HandleAsrResponse(UnityWebRequest req, double ms, Action<string, double, string> onDone)
    {
        string raw = req.downloadHandler != null ? req.downloadHandler.text : "";
        if (req.result == UnityWebRequest.Result.Success)
        {
            string extracted = ExtractAsrTranscript(raw);
            if (!string.IsNullOrWhiteSpace(extracted))
            {
                onDone?.Invoke(extracted.Trim(), ms, "");
                return;
            }
            string prev = raw.Length > 300 ? raw.Substring(0, 300) : raw;
            onDone?.Invoke("", ms, "HTTP 200 but empty transcript: " + prev);
        }
        else
        {
            string prev = raw.Length > 300 ? raw.Substring(0, 300) : raw;
            onDone?.Invoke("", ms, $"HTTP {req.responseCode}: {req.error} {prev}");
        }
    }

    string ExtractAsrTranscript(string rawJson)
    {
        if (string.IsNullOrEmpty(rawJson)) return "";

        try
        {
            DashScopeResp ds = JsonUtility.FromJson<DashScopeResp>(rawJson);
            if (ds != null && ds.output != null && ds.output.choices != null && ds.output.choices.Count > 0)
            {
                var msg = ds.output.choices[0].message;
                if (msg != null && msg.content != null)
                {
                    foreach (var item in msg.content)
                    {
                        if (item != null && !string.IsNullOrWhiteSpace(item.text))
                            return item.text.Trim();
                    }
                }
            }
        }
        catch { }

        try
        {
            OpenAIResponse r = JsonUtility.FromJson<OpenAIResponse>(rawJson);
            if (r != null && r.choices != null && r.choices.Count > 0 && r.choices[0].message != null && !string.IsNullOrWhiteSpace(r.choices[0].message.content))
                return r.choices[0].message.content.Trim();
        }
        catch { }

        Match m = Regex.Match(rawJson, "\"text\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)+)\"");
        if (m.Success)
        {
            string val = m.Groups[1].Value;
            try { val = Regex.Unescape(val); } catch { }
            return val.Trim();
        }
        return "";
    }

    // B3: 修复版讯飞 WebSocket（按 1280B 分片发送 + 中英文适配 + 关闭 wpgs 防重复词 + 完整帧接收）
    IEnumerator CallIFlytekSttFixed(byte[] pcm16kBytes, Action<string, double, string> onDone)
    {
        if (string.IsNullOrWhiteSpace(iatAppId) || string.IsNullOrWhiteSpace(iatApiKey) || string.IsNullOrWhiteSpace(iatApiSecret))
        {
            onDone?.Invoke("", 0.0, "iFlytek AppId/ApiKey/ApiSecret not configured on SpatialAIAgent");
            yield break;
        }

        string iflyLang = (sttLanguage ?? "en").ToLowerInvariant().StartsWith("zh") ? "zh_cn" : "en_us";
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();

        Task<Tuple<string, string>> task = Task.Run(() => RecognizeIFlytekChunkedAsync(iatUrl, iatAppId, iatApiKey, iatApiSecret, iflyLang, pcm16kBytes));
        while (!task.IsCompleted) yield return null;
        sw.Stop();

        onDone?.Invoke(task.Result.Item1, sw.Elapsed.TotalMilliseconds, task.Result.Item2);
    }

    static async Task<Tuple<string, string>> RecognizeIFlytekChunkedAsync(
        string hostUrl, string appId, string apiKey, string apiSecret, string language, byte[] pcmAudio)
    {
        using (ClientWebSocket ws = new ClientWebSocket())
        {
            try
            {
                string authUrl = BuildIFlytekAuthUrl(hostUrl, apiKey, apiSecret);
                await ws.ConnectAsync(new Uri(authUrl), CancellationToken.None);

                StringBuilder transcript = new StringBuilder();
                string wsErr = "";

                Task recvTask = Task.Run(async () =>
                {
                    byte[] buf = new byte[8192];
                    while (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseSent)
                    {
                        using (MemoryStream ms = new MemoryStream())
                        {
                            WebSocketReceiveResult r;
                            do
                            {
                                r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                                if (r.MessageType == WebSocketMessageType.Close) return;
                                ms.Write(buf, 0, r.Count);
                            } while (!r.EndOfMessage);

                            string respJson = Encoding.UTF8.GetString(ms.ToArray());
                            if (!respJson.Contains("\"code\":0"))
                            {
                                wsErr = "iFlytek WS error: " + (respJson.Length > 200 ? respJson.Substring(0, 200) : respJson);
                                return;
                            }
                            transcript.Append(ParseIFlytekWords(respJson));
                            if (respJson.Contains("\"status\":2")) return;
                        }
                    }
                });

                const int chunkSize = 1280;
                int offset = 0;
                bool isFirst = true;

                while (offset < pcmAudio.Length && ws.State == WebSocketState.Open)
                {
                    int len = Math.Min(chunkSize, pcmAudio.Length - offset);
                    string b64 = Convert.ToBase64String(pcmAudio, offset, len);
                    offset += len;

                    string frameJson;
                    if (isFirst)
                    {
                        isFirst = false;
                        string accentPart = language == "zh_cn" ? ",\"accent\":\"mandarin\"" : "";
                        frameJson = "{" +
                            $"\"common\":{{\"app_id\":\"{appId}\"}}," +
                            $"\"business\":{{\"language\":\"{language}\",\"domain\":\"iat\"{accentPart},\"vad_eos\":3000}}," +
                            "\"data\":{" +
                            $"\"status\":0,\"format\":\"audio/L16;rate=16000\",\"encoding\":\"raw\",\"audio\":\"{b64}\"" +
                            "}}";
                    }
                    else
                    {
                        frameJson = "{\"data\":{" +
                            $"\"status\":1,\"format\":\"audio/L16;rate=16000\",\"encoding\":\"raw\",\"audio\":\"{b64}\"" +
                            "}}";
                    }

                    byte[] payload = Encoding.UTF8.GetBytes(frameJson);
                    await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, CancellationToken.None);
                    await Task.Delay(25);
                }

                if (ws.State == WebSocketState.Open)
                {
                    byte[] endPayload = Encoding.UTF8.GetBytes("{\"data\":{\"status\":2,\"format\":\"audio/L16;rate=16000\",\"encoding\":\"raw\",\"audio\":\"\"}}");
                    await ws.SendAsync(new ArraySegment<byte>(endPayload), WebSocketMessageType.Text, true, CancellationToken.None);
                }

                await Task.WhenAny(recvTask, Task.Delay(15000));
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Done", CancellationToken.None);

                return Tuple.Create(transcript.ToString().Trim(), wsErr);
            }
            catch (Exception e)
            {
                return Tuple.Create("", "iFlytek exception: " + e.Message);
            }
        }
    }

    static string ParseIFlytekWords(string json)
    {
        StringBuilder sb = new StringBuilder();
        int idx = 0;
        while (true)
        {
            idx = json.IndexOf("\"w\":\"", idx, StringComparison.Ordinal);
            if (idx == -1) break;
            idx += 5;
            int end = json.IndexOf("\"", idx, StringComparison.Ordinal);
            if (end == -1) break;
            sb.Append(json.Substring(idx, end - idx));
            idx = end + 1;
        }
        return sb.ToString();
    }

    static string BuildIFlytekAuthUrl(string hostUrl, string apiKey, string apiSecret)
    {
        Uri uri = new Uri(hostUrl);
        string date = DateTime.UtcNow.ToString("r");
        string sigOrigin = $"host: {uri.Host}\ndate: {date}\nGET {uri.AbsolutePath} HTTP/1.1";
        using (HMACSHA256 hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiSecret)))
        {
            string sig = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(sigOrigin)));
            string auth = $"api_key=\"{apiKey}\", algorithm=\"hmac-sha256\", headers=\"host date request-line\", signature=\"{sig}\"";
            string authB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(auth));
            return $"{hostUrl}?authorization={authB64}&date={Uri.EscapeDataString(date)}&host={uri.Host}";
        }
    }

    // =========================================================
    // 7. 工具函数：AudioClip 转 16kHz Mono PCM16 / WAV
    // =========================================================
    static bool ConvertAudioClipTo16kMono(AudioClip clip, int lastPos, out byte[] pcm16k, out byte[] wav16k)
    {
        pcm16k = null;
        wav16k = null;
        if (clip == null || lastPos <= 0) return false;

        int channels = clip.channels;
        int srcRate = clip.frequency;
        float[] rawSamples = new float[lastPos * channels];
        clip.GetData(rawSamples, 0);

        float[] monoSrc = new float[lastPos];
        if (channels == 1)
        {
            monoSrc = rawSamples;
        }
        else
        {
            for (int i = 0; i < lastPos; i++)
            {
                float sum = 0f;
                for (int ch = 0; ch < channels; ch++)
                    sum += rawSamples[i * channels + ch];
                monoSrc[i] = sum / channels;
            }
        }

        float[] mono16k;
        if (srcRate == 16000)
        {
            mono16k = monoSrc;
        }
        else
        {
            int outLen = Math.Max(1, (int)Math.Round(lastPos * (16000.0 / srcRate)));
            mono16k = new float[outLen];
            double ratio = (double)(lastPos - 1) / Math.Max(1, outLen - 1);
            for (int i = 0; i < outLen; i++)
            {
                double srcPos = i * ratio;
                int idx0 = (int)Math.Floor(srcPos);
                int idx1 = Math.Min(idx0 + 1, lastPos - 1);
                float frac = (float)(srcPos - idx0);
                mono16k[i] = monoSrc[idx0] * (1f - frac) + monoSrc[idx1] * frac;
            }
        }

        pcm16k = new byte[mono16k.Length * 2];
        for (int i = 0; i < mono16k.Length; i++)
        {
            short val = (short)Mathf.Clamp(Mathf.RoundToInt(mono16k[i] * 32767f), -32768, 32767);
            pcm16k[i * 2] = (byte)(val & 0xFF);
            pcm16k[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
        }

        wav16k = BuildWav16kMono(pcm16k);
        return true;
    }

    static byte[] BuildWav16kMono(byte[] pcm16k)
    {
        using (MemoryStream ms = new MemoryStream(44 + pcm16k.Length))
        using (BinaryWriter bw = new BinaryWriter(ms))
        {
            int sampleRate = 16000;
            short channels = 1;
            short bits = 16;
            int byteRate = sampleRate * channels * (bits / 8);
            short blockAlign = (short)(channels * (bits / 8));

            bw.Write(Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + pcm16k.Length);
            bw.Write(Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1);
            bw.Write(channels);
            bw.Write(sampleRate);
            bw.Write(byteRate);
            bw.Write(blockAlign);
            bw.Write(bits);
            bw.Write(Encoding.ASCII.GetBytes("data"));
            bw.Write(pcm16k.Length);
            bw.Write(pcm16k);
            return ms.ToArray();
        }
    }

    static string EscapeJson(string s)
    {
        return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "\\n");
    }
}