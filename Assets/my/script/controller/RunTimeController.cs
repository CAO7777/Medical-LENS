using UnityEngine;
using System.IO;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Collections;
using System.Linq;
using UnityEngine.XR;

// =========================================================
// 数据结构定义
// =========================================================
public struct ParticleSolid { public Vector3 pos; public Vector3 normal; }
public struct ParticlePoint { public Vector3 pos; }

public class RunTimeController : MonoBehaviour
{
    [Header("Left Hand Reference")]
    public GameObject leftHandIndicator; // 这是我们要加的参考球
    // =========================================================
    // 1. 基础设置
    // =========================================================
    [Header("File Settings")]
    public string dataFilePath = @"D:\test1\Assets\my\data\data\snap_C02_200_127_animation";

    public enum DataSourceType { SolidVolume, PointCloud }
    [Header("Data Source Status")]
    public DataSourceType currentSourceType = DataSourceType.SolidVolume;

    [Header("KDE Settings")]
    public ComputeShader kdeShader;
    public Vector3Int gridResolution = new Vector3Int(128, 128, 128);

    // =========================================================
    // 2. 渲染 Shader 配置
    // =========================================================
    [Header("Rendering - Solid Mode")]
    public Shader solidSnakeShader;
    public Shader solidBlobShader;

    [Header("Rendering - Point Mode")]
    public Shader pointSnakeShader;
    public Shader pointBlobShader;

    public Shader densityVisShader;

    // --- 视觉参数 (已优化) ---
    [Header("Visuals (Tuned)")]
    public Color cellColor = new Color(0.8f, 0.1f, 0.1f, 0.8f);
    [Range(0.01f, 2.0f)] public float sphereRadius = 0.5f;
    [Range(1.0f, 100.0f)] public float glossiness = 30.0f;
    [Range(0.0f, 1.0f)] public float ambient = 0.6f;
    public Vector3 lightDirection = new Vector3(0.5f, 1.0f, -0.5f);

    [Range(0.01f, 1.0f)] public float minAlpha = 0.5f;
    [Range(0.5f, 8.0f)] public float rimPower = 4.0f;
    [Range(0.0f, 2.0f)] public float gapFillStrength = 1.0f;

    [Header("Lighting & Fusion")]
    [Range(0.0f, 1.0f)] public float shadowStrength = 0.5f;
    [Range(0.0f, 2.0f)] public float glowIntensity = 0.2f;
    [Range(0.0f, 1.0f)] public float fusionStrength = 0.8f;

    [Header("Transparency Gradient")]
    [Range(0.1f, 2.0f)] public float gradientSoftness = 0.8f;

    [Range(0.0f, 1.0f)] public float contextSuppression = 0.98f;

    // =========================================================
    // 3. 交互与控制
    // =========================================================
    [Header("Controls")]
    [Range(1f, 50f)] public float moveSpeed = 10.0f;
    [Range(0.01f, 10f)] public float isoThreshold = 0.5f;

    [Header("VR Settings")]
    public Transform vrRightHand;
    public Transform vrLeftHand;
    [Range(0.1f, 5.0f)] public float joystickSensitivity = 1.0f;

    [Header("Snapping")]
    [Range(10, 500)] public int snapIterations = 200;
    [Range(0.1f, 2.0f)] public float snapStrength = 0.8f;

    [Header("Debug Visuals")]
    public bool showDebugSpheres = false;

    [Header("Blob Algorithm Settings")]
    [Range(0.0f, 1.0f)] public float blobCenterWeight = 0.5f;
    [Range(1.0f, 3.0f)] public float blobRadiusMultiplier = 1.2f;

    // =========================================================
    // 4. 核心参数
    // =========================================================
    [Header("Magnifier Settings")]
    [Range(0.1f, 500f)] public float targetRadius = 10.0f;
    [Range(0.0f, 20f)] public float distortionPower = 2.0f;
    [Range(0.01f, 100f)] public float pointSize = 0.1f;

    [Header("Snake Stability")]
    [Range(0.1f, 10f)] public float radiusLerpSpeed = 2.0f;
    [Range(0, 20)] public int smoothingIterations = 10;

    [Space(10)]
    [Range(0.1f, 5.0f)] public float nodeSpacing = 2.0f;
    [Range(0.1f, 1.0f)] public float shapeTaper = 1.0f;
    [Range(0.1f, 2.0f)] public float radiusSlopeLimit = 0.5f;
    [Range(16, 256)] public int numDetectionRays = 64;
    [Range(0f, 45f)] public float tangentIgnoreAngle = 20f;

    [Header("AI Control")]
    public float aiMoveSpeed = 15.0f;
    public float aiMaxDuration = 10.0f;
    public float autoJumpDistance = 5.0f;
    public float autoJumpMaxAngle = 90.0f;

    [Header("AI Components")]
    public VascularSkeletonizer skeletonizer;

    // =========================================================
    // 内部状态
    // =========================================================
    private ComputeBuffer particleBuffer;
    private Material particleMaterial;
    private Material ellipsoidMaterial;
    private int particleCount;
    private DensityField densityField;
    private Particles particlesData;

    private bool isRecording = false;
    private Vector3 currentCursorPos;

    // Snake 数据
    private List<Vector3> rawSnapPoints = new List<Vector3>();
    private List<GameObject> nodeObjects = new List<GameObject>();
    private List<float> currentNodeRadii = new List<float>();
    private Vector4[] shaderCurvePoints = new Vector4[4];/////////////////////////////////////////////////////总球数

    // Blob 数据
    private Vector3 currentBlobCenter;
    private Vector3 currentBlobRadii;
    private Vector3 initialBlobRadii;
    private float initialSliderValue;

    private GameObject cursorVisual;
    private GameObject snapVisual;
    private GameObject densityVisCube;
    private Material densityVisMat;

    private const float GoldenAngle = 2.39996323f;

    private bool isCalculating = false;
    private float calculationProgress = 0f;
    private string statusText = "";

    public enum RenderMode { Snake, Blob }
    private RenderMode currentMode = RenderMode.Snake;
    private bool isBlobSelecting = false;

    // 按键状态记录
    private bool lastRightTriggerState = false;
    private bool lastRightAButtonState = false;
    private bool lastRightBButtonState = false;

    // 冻结功能状态
    private bool isLensFrozen = false;
    private Vector3 frozenPosition = Vector3.zero;

    void Start()
    {
        // 创建左手跟随球
        leftHandIndicator = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        leftHandIndicator.name = "LeftHand_Reference_Ball";
        leftHandIndicator.transform.localScale = Vector3.one * 1f; // 设置一个小尺寸
        leftHandIndicator.GetComponent<Renderer>().material = new Material(Shader.Find("Unlit/Color")) { color = Color.yellow };
        Destroy(leftHandIndicator.GetComponent<Collider>());
        Debug.Log(">>> 脚本启动！Start() 被调用了！");
        LoadDataToGPU();
        InitializeMaterial();

        Vector3 initPos = Vector3.zero;
        if (particlesData != null)
        {
            initPos = new Vector3(
                (particlesData.XMAX + particlesData.XMIN) / 2,
                (particlesData.YMAX + particlesData.YMIN) / 2,
                (particlesData.ZMAX + particlesData.ZMIN) / 2
            );
        }
        CreateInputVisuals(initPos);
        currentCursorPos = initPos;

        StartCoroutine(CalculateDensityAsync());
    }

    void LoadDataToGPU()
    {
        if (!File.Exists(dataFilePath)) { Debug.LogError("找不到数据文件: " + dataFilePath); return; }

        if (dataFilePath.EndsWith(".bytes") || dataFilePath.Contains("blood") || dataFilePath.Contains("vortex"))
        {
            currentSourceType = DataSourceType.SolidVolume;
            Debug.Log(">>> 检测到实心体积数据 (SolidVolume mode)");
        }
        else
        {
            currentSourceType = DataSourceType.PointCloud;
            Debug.Log(">>> 检测到纯点云数据 (PointCloud mode)");
        }

        byte[] fileData = File.ReadAllBytes(dataFilePath);

        if (particleBuffer != null) particleBuffer.Release();

        Vector3[] sampledPositions = null;
        int sampleRate = 40;

        if (currentSourceType == DataSourceType.SolidVolume)
        {
            particleCount = fileData.Length / 24;
            ParticleSolid[] data = new ParticleSolid[particleCount];
            GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try { Marshal.Copy(fileData, 0, handle.AddrOfPinnedObject(), fileData.Length); }
            finally { handle.Free(); }

            particleBuffer = new ComputeBuffer(particleCount, 24);
            particleBuffer.SetData(data);

            int sampledCount = particleCount / sampleRate;
            sampledPositions = new Vector3[sampledCount];
            for (int i = 0; i < sampledCount; i++) sampledPositions[i] = data[i * sampleRate].pos;
        }
        else
        {
            particleCount = fileData.Length / 12;
            ParticlePoint[] data = new ParticlePoint[particleCount];
            GCHandle handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try { Marshal.Copy(fileData, 0, handle.AddrOfPinnedObject(), fileData.Length); }
            finally { handle.Free(); }

            particleBuffer = new ComputeBuffer(particleCount, 12);
            particleBuffer.SetData(data);

            int sampledCount = particleCount / sampleRate;
            sampledPositions = new Vector3[sampledCount];
            for (int i = 0; i < sampledCount; i++) sampledPositions[i] = data[i * sampleRate].pos;
        }

        Debug.Log($">>> 数据加载完成。总点数: {particleCount}");
        particlesData = new Particles(sampledPositions);
    }

    void InitializeMaterial()
    {
        Shader selectedSnakeShader = (currentSourceType == DataSourceType.SolidVolume) ? solidSnakeShader : pointSnakeShader;
        Shader selectedBlobShader = (currentSourceType == DataSourceType.SolidVolume) ? solidBlobShader : pointBlobShader;

        if (selectedSnakeShader == null || selectedBlobShader == null)
        {
            Debug.LogError("请在 Inspector 中分配所有 Shader！");
            return;
        }

        particleMaterial = new Material(selectedSnakeShader);
        particleMaterial.SetBuffer("particles", particleBuffer);
    }

    IEnumerator CalculateDensityAsync()
    {
        isCalculating = true;
        statusText = "Initializing Field...";

        densityField = new DensityField();
        densityField.CreateField(particlesData, gridResolution.x, gridResolution.y, gridResolution.z);
        yield return null;

        uint tx, ty, tz;
        kdeShader.GetKernelThreadGroupSizes(kdeShader.FindKernel("Pilot"), out tx, out ty, out tz);
        int groupsX = Mathf.CeilToInt(gridResolution.x / (float)tx);
        int groupsY = Mathf.CeilToInt(gridResolution.y / (float)ty);
        int groupsZ = Mathf.CeilToInt(gridResolution.z / (float)tz);

        statusText = "Phase 1/3: Pilot Density...";
        int totalSteps = groupsZ * groupsY;
        int currentStep = 0;
        for (int zGroup = 0; zGroup < groupsZ; zGroup++)
        {
            for (int yGroup = 0; yGroup < groupsY; yGroup++)
            {
                densityField.DispatchPilotSlice(kdeShader, particleBuffer, groupsX, yGroup, zGroup);
                currentStep++;
                calculationProgress = (float)currentStep / totalSteps * 0.33f;
                yield return null;
            }
        }

        statusText = "Phase 2/3: Adaptive Smoothing...";
        densityField.ComputeAdaptiveSL(kdeShader, particleBuffer);
        yield return null;

        statusText = "Phase 3/3: Final Density...";
        currentStep = 0;
        for (int zGroup = 0; zGroup < groupsZ; zGroup++)
        {
            for (int yGroup = 0; yGroup < groupsY; yGroup++)
            {
                densityField.DispatchFinalSlice(kdeShader, particleBuffer, groupsX, yGroup, zGroup);
                currentStep++;
                calculationProgress = 0.33f + ((float)currentStep / totalSteps * 0.67f);
                yield return null;
            }
        }

        densityField.RetrieveDataFromGPU();
        statusText = "Calculation Done!";
        CreateDensityVisualization();

        if (skeletonizer != null)
        {
            statusText = "AI Analyzing Vessels...";
            Debug.Log("[System] Starting AI Vascular Analysis...");
            skeletonizer.AnalyzeVessels(densityField);
        }

        isCalculating = false;
    }

    void Update()
    {
        if (Input.anyKeyDown && isCalculating) return;
        if (isCalculating) return;

        HandleInput();

        if (currentMode == RenderMode.Snake && !isRecording)
        {
            SyncNodesToShader();
            UpdateSnakeShaderParams();
        }
        else if (currentMode == RenderMode.Blob)
        {
            UpdateBlobShaderParams();
        }

        if (densityVisMat != null) densityVisMat.SetFloat("_Threshold", isoThreshold);
        if (leftHandIndicator != null && vrLeftHand != null)
        {
            leftHandIndicator.transform.position = vrLeftHand.position;
            leftHandIndicator.transform.rotation = vrLeftHand.rotation;
        }
    }

    void HandleInput()
    {
        if (particlesData == null || cursorVisual == null) return;

        Vector3 targetPos = currentCursorPos;

        // --- A. 键盘逻辑 ---
        if (!isRecording)
        {
            float dt = Time.deltaTime;
            Vector3 moveDir = Vector3.zero;
            if (Input.GetKey(KeyCode.D)) moveDir.x += 1;
            if (Input.GetKey(KeyCode.A)) moveDir.x -= 1;
            if (Input.GetKey(KeyCode.E)) moveDir.y += 1;
            if (Input.GetKey(KeyCode.Q)) moveDir.y -= 1;
            if (Input.GetKey(KeyCode.W)) moveDir.z += 1;
            if (Input.GetKey(KeyCode.S)) moveDir.z -= 1;

            if (moveDir != Vector3.zero)
            {
                if (isLensFrozen) { isLensFrozen = false; Debug.Log("键盘输入检测：解除冻结"); }
                targetPos += moveDir * moveSpeed * dt;
            }
        }

        // --- B. VR 右手逻辑 ---
        if (vrRightHand != null && !isRecording)
        {
            if (isLensFrozen)
            {
                targetPos = frozenPosition;
            }
            else
            {
                targetPos = vrRightHand.position;
            }
        }

        currentCursorPos = ClampToDataBounds(targetPos);
        cursorVisual.transform.position = currentCursorPos;

        // --- 吸附逻辑 ---
        Vector3 finalSnapPos = currentCursorPos;
        if (!isCalculating && densityField != null && !isLensFrozen)
        {
            if (densityField.GetVisualDensity(currentCursorPos) > isoThreshold)
            {
                Vector3 snapPos = densityField.Emit(currentCursorPos, snapIterations, snapStrength);
                finalSnapPos = snapPos;
                if (isRecording || isBlobSelecting) RecalculateCurve(snapPos);
            }
        }
        if (snapVisual != null) snapVisual.transform.position = finalSnapPos;

        // --- VR 输入检测 ---
        bool isVRTriggerDown = false;
        bool isVRAButtonDown = false;
        bool isVRBButtonDown = false;
        float rightJoystickX = 0f;

        if (vrRightHand != null)
        {
            InputDevice rightDevice = InputDevices.GetDeviceAtXRNode(XRNode.RightHand);
            if (rightDevice.isValid)
            {
                bool triggerVal;
                if (rightDevice.TryGetFeatureValue(CommonUsages.triggerButton, out triggerVal))
                {
                    if (triggerVal && !lastRightTriggerState) isVRTriggerDown = true;
                    lastRightTriggerState = triggerVal;
                }

                bool primaryBtn;
                if (rightDevice.TryGetFeatureValue(CommonUsages.primaryButton, out primaryBtn))
                {
                    if (primaryBtn && !lastRightAButtonState) isVRAButtonDown = true;
                    lastRightAButtonState = primaryBtn;
                }

                bool secondaryBtn;
                if (rightDevice.TryGetFeatureValue(CommonUsages.secondaryButton, out secondaryBtn))
                {
                    if (secondaryBtn && !lastRightBButtonState) isVRBButtonDown = true;
                    lastRightBButtonState = secondaryBtn;
                }

                Vector2 axisVal;
                if (rightDevice.TryGetFeatureValue(CommonUsages.primary2DAxis, out axisVal))
                {
                    rightJoystickX = axisVal.x;
                }
            }
        }

        // --- 功能执行 ---

        // (1) Snake Mode
        if (Input.GetKeyDown(KeyCode.Alpha1) || isVRTriggerDown)
        {
            isBlobSelecting = false;
            currentMode = RenderMode.Snake;
            isRecording = !isRecording;

            Shader targetShader = (currentSourceType == DataSourceType.SolidVolume) ? solidSnakeShader : pointSnakeShader;
            if (particleMaterial == null || particleMaterial.shader != targetShader)
            {
                particleMaterial = new Material(targetShader);
                particleMaterial.SetBuffer("particles", particleBuffer);
            }

            if (isRecording) { rawSnapPoints.Clear(); foreach (var n in nodeObjects) Destroy(n); nodeObjects.Clear(); currentNodeRadii.Clear(); }
        }

        // (2) Blob Mode
        if (Input.GetKeyDown(KeyCode.Alpha2) || isVRAButtonDown)
        {
            if (densityField == null) return;

            if (!isBlobSelecting)
            {
                isBlobSelecting = true; currentMode = RenderMode.Snake;
                Shader targetShader = (currentSourceType == DataSourceType.SolidVolume) ? solidSnakeShader : pointSnakeShader;
                if (particleMaterial == null || particleMaterial.shader != targetShader)
                {
                    particleMaterial = new Material(targetShader);
                    particleMaterial.SetBuffer("particles", particleBuffer);
                }
                rawSnapPoints.Clear(); foreach (var n in nodeObjects) Destroy(n); nodeObjects.Clear(); currentNodeRadii.Clear();
            }
            else
            {
                isBlobSelecting = false;
                if (rawSnapPoints.Count == 0) return;

                Vector3 center, radii;
                densityField.CalculateWeightedBlobBounds(rawSnapPoints, blobCenterWeight, blobRadiusMultiplier, out center, out radii);

                if (float.IsNaN(center.x)) center = Vector3.zero;
                if (float.IsNaN(radii.x) || radii.x < 0.1f) radii = Vector3.one * 5.0f;

                currentBlobCenter = center; currentBlobRadii = radii;
                initialBlobRadii = radii; initialSliderValue = targetRadius;
                currentMode = RenderMode.Blob;

                Shader blobShader = (currentSourceType == DataSourceType.SolidVolume) ? solidBlobShader : pointBlobShader;
                ellipsoidMaterial = new Material(blobShader);
                ellipsoidMaterial.SetBuffer("particles", particleBuffer);
            }
        }

        // (3) Freeze Mode (B Button)
        if (isVRBButtonDown)
        {
            isLensFrozen = !isLensFrozen;
            if (isLensFrozen) { frozenPosition = currentCursorPos; Debug.Log(">>> 放大镜已冻结"); }
            else { Debug.Log(">>> 放大镜已解冻"); }
        }

        // (4) Right Joystick (Magnification)
        if (Mathf.Abs(rightJoystickX) > 0.1f)
        {
            distortionPower += rightJoystickX * joystickSensitivity * Time.deltaTime * 5.0f;
            distortionPower = Mathf.Clamp(distortionPower, 0.0f, 20.0f);
        }
    }

    // =========================================================
    // AI 自动化接口 (之前缺失的部分，现在补回来了)
    // =========================================================

    public void AutoMoveLens(Vector3 targetPos)
    {
        StartCoroutine(SmoothMoveRoutine(targetPos));
    }

    public void AutoMoveLensRelative(string direction, float amount)
    {
        Transform cam = Camera.main.transform;
        Vector3 moveDir = Vector3.zero;

        if (direction.ToUpper() == "LEFT") moveDir = -cam.right;
        if (direction.ToUpper() == "RIGHT") moveDir = cam.right;
        if (direction.ToUpper() == "UP") moveDir = cam.up;
        if (direction.ToUpper() == "DOWN") moveDir = -cam.up;
        if (direction.ToUpper() == "FORWARD") moveDir = cam.forward;
        if (direction.ToUpper() == "BACK") moveDir = -cam.forward;

        Vector3 target = currentCursorPos + moveDir * amount;
        target = ClampToDataBounds(target);

        StartCoroutine(SmoothMoveRoutine(target));
    }

    IEnumerator SmoothMoveRoutine(Vector3 target)
    {
        float duration = 2.0f;
        float elapsed = 0f;
        Vector3 start = currentCursorPos;

        while (elapsed < duration)
        {
            elapsed += Time.deltaTime;
            float t = elapsed / duration;
            t = Mathf.Sin(t * Mathf.PI * 0.5f);

            Vector3 newPos = Vector3.Lerp(start, target, t);
            currentCursorPos = newPos;
            if (cursorVisual != null) cursorVisual.transform.position = currentCursorPos;

            yield return null;
        }
    }

    // 【重要修复】这就是报错提示缺失的函数 TriggerAutoSnake
    public void TriggerAutoSnake(List<Vector3> initialPath)
    {
        if (isCalculating || initialPath == null || initialPath.Count < 2) return;
        StartCoroutine(AutoSnakeContinuousRoutine(initialPath));
    }

    IEnumerator AutoSnakeContinuousRoutine(List<Vector3> initialPath)
    {
        Debug.Log($"[AI] 启动连续导航模式。总时间限制: {aiMaxDuration}秒");

        Vector3 start = initialPath[0];
        currentCursorPos = start;
        if (cursorVisual != null) cursorVisual.transform.position = start;

        isRecording = true;
        currentMode = RenderMode.Snake;

        Shader targetShader = (currentSourceType == DataSourceType.SolidVolume) ? solidSnakeShader : pointSnakeShader;
        if (particleMaterial == null || particleMaterial.shader != targetShader)
        {
            particleMaterial = new Material(targetShader);
            particleMaterial.SetBuffer("particles", particleBuffer);
        }

        rawSnapPoints.Clear();
        foreach (var node in nodeObjects) Destroy(node);
        nodeObjects.Clear();
        currentNodeRadii.Clear();

        Queue<Vector3> pathQueue = new Queue<Vector3>(initialPath);
        HashSet<string> visitedSegments = new HashSet<string>();

        float timeElapsed = 0f;
        Vector3 lastMoveDir = (initialPath[1] - initialPath[0]).normalized;

        while (timeElapsed < aiMaxDuration)
        {
            if (pathQueue.Count <= 1)
            {
                if (skeletonizer != null)
                {
                    AutoVesselSegment nextSeg = FindNextBestSegment(currentCursorPos, lastMoveDir, visitedSegments);
                    if (nextSeg != null)
                    {
                        Debug.Log($"[AI] 自动衔接到下一段: {nextSeg.id}");
                        visitedSegments.Add(nextSeg.id);
                        int startIndex = 0;
                        if (Vector3.Distance(nextSeg.pathPoints[0], currentCursorPos) < 1.0f) startIndex = 1;
                        for (int i = startIndex; i < nextSeg.pathPoints.Count; i++) pathQueue.Enqueue(nextSeg.pathPoints[i]);
                    }
                    else
                    {
                        Debug.Log("[AI] 前方无路可走，导航结束。");
                        break;
                    }
                }
                else break;
            }

            if (pathQueue.Count == 0) break;

            Vector3 target = pathQueue.Peek();
            float step = aiMoveSpeed * Time.deltaTime;

            Vector3 diff = target - currentCursorPos;
            if (diff.sqrMagnitude > 0.001f) lastMoveDir = diff.normalized;

            currentCursorPos = Vector3.MoveTowards(currentCursorPos, target, step);

            if (cursorVisual != null) cursorVisual.transform.position = currentCursorPos;
            RecalculateCurve(currentCursorPos);

            if (Vector3.Distance(currentCursorPos, target) < 0.1f) pathQueue.Dequeue();

            timeElapsed += Time.deltaTime;
            yield return null;
        }

        isRecording = false;
        Debug.Log("[AI] 自动绘制完成");
    }

    AutoVesselSegment FindNextBestSegment(Vector3 currentPos, Vector3 currentDir, HashSet<string> visited)
    {
        if (skeletonizer == null) return null;
        AutoVesselSegment bestSeg = null;
        float bestScore = -1.0f;

        foreach (var seg in skeletonizer.extractedSegments)
        {
            if (visited.Contains(seg.id)) continue;
            if (seg.pathPoints == null || seg.pathPoints.Count < 2) continue;

            Vector3 segStart = seg.pathPoints[0];
            Vector3 segEnd = seg.pathPoints[seg.pathPoints.Count - 1];

            float distStart = Vector3.Distance(currentPos, segStart);
            float distEnd = Vector3.Distance(currentPos, segEnd);

            if (distStart > autoJumpDistance && distEnd > autoJumpDistance) continue;

            bool connectToStart = distStart < distEnd;
            List<Vector3> orderedPath = new List<Vector3>(seg.pathPoints);
            if (!connectToStart) orderedPath.Reverse();

            Vector3 newSegDir = (orderedPath[1] - orderedPath[0]).normalized;
            float angle = Vector3.Angle(currentDir, newSegDir);

            if (angle > autoJumpMaxAngle) continue;

            float distScore = 1.0f / (Mathf.Min(distStart, distEnd) + 0.1f);
            float angleScore = 1.0f - (angle / 180.0f);
            float totalScore = distScore * 2.0f + angleScore;

            if (totalScore > bestScore)
            {
                bestScore = totalScore;
                bestSeg = new AutoVesselSegment();
                bestSeg.id = seg.id;
                bestSeg.pathPoints = orderedPath;
            }
        }
        return bestSeg;
    }

    // =========================================================
    // Shader 参数更新
    // =========================================================

    void UpdateSnakeShaderParams()
    {
        if (particleMaterial == null) return;
        particleMaterial.SetFloat("_DistortionFactor", distortionPower);
        particleMaterial.SetFloat("_PointSize", pointSize);
        particleMaterial.SetColor("_Color", cellColor);
        particleMaterial.SetFloat("_SphereRadius", sphereRadius);
        particleMaterial.SetFloat("_MinAlpha", minAlpha);
        particleMaterial.SetFloat("_TargetRadius", targetRadius);

        // 上下文抑制
        particleMaterial.SetFloat("_SnakeBaseRadius", sphereRadius);
        particleMaterial.SetFloat("_SuppressionPower", contextSuppression);

        // 其他参数
        particleMaterial.SetFloat("_Gloss", glossiness);
        particleMaterial.SetFloat("_Ambient", ambient);
        particleMaterial.SetVector("_LightDir", new Vector4(lightDirection.x, lightDirection.y, lightDirection.z, 0));
        particleMaterial.SetFloat("_RimPower", rimPower);
        particleMaterial.SetFloat("_GapFill", gapFillStrength);
        particleMaterial.SetFloat("_GradientWidth", gradientSoftness);
        particleMaterial.SetFloat("_ShadowStrength", shadowStrength);
        particleMaterial.SetFloat("_GlowIntensity", glowIntensity);
        particleMaterial.SetFloat("_FusionStrength", fusionStrength);
    }

    void UpdateBlobShaderParams()
    {
        if (ellipsoidMaterial == null) return;
        ellipsoidMaterial.SetVector("_Center", currentBlobCenter);
        ellipsoidMaterial.SetVector("_Radii", currentBlobRadii);
        ellipsoidMaterial.SetFloat("_DistortionFactor", distortionPower);
        ellipsoidMaterial.SetFloat("_PointSize", pointSize);
        ellipsoidMaterial.SetColor("_Color", cellColor);
        ellipsoidMaterial.SetFloat("_MinAlpha", minAlpha);
        ellipsoidMaterial.SetFloat("_SuppressionPower", contextSuppression);

        // 其他参数
        ellipsoidMaterial.SetFloat("_SphereRadius", sphereRadius);
        ellipsoidMaterial.SetFloat("_Gloss", glossiness);
        ellipsoidMaterial.SetFloat("_Ambient", ambient);
        ellipsoidMaterial.SetVector("_LightDir", new Vector4(lightDirection.x, lightDirection.y, lightDirection.z, 0));
        ellipsoidMaterial.SetFloat("_RimPower", rimPower);
        ellipsoidMaterial.SetFloat("_GapFill", gapFillStrength);
        ellipsoidMaterial.SetFloat("_TargetRadius", targetRadius);
        ellipsoidMaterial.SetFloat("_GradientWidth", gradientSoftness);
        ellipsoidMaterial.SetFloat("_ShadowStrength", shadowStrength);
        ellipsoidMaterial.SetFloat("_GlowIntensity", glowIntensity);
        ellipsoidMaterial.SetFloat("_FusionStrength", fusionStrength);
    }

    void OnRenderObject()
    {
        if (particleBuffer == null) return;

        Material matToRender = null;
        if (currentMode == RenderMode.Blob && ellipsoidMaterial != null) matToRender = ellipsoidMaterial;
        else if (currentMode == RenderMode.Snake && particleMaterial != null) matToRender = particleMaterial;

        if (matToRender != null)
        {
            int passCount = matToRender.passCount;
            if (passCount > 0)
            {
                matToRender.SetPass(0);
                Graphics.DrawProceduralNow(MeshTopology.Points, particleCount);
            }
            if (passCount > 1)
            {
                matToRender.SetPass(1);
                Graphics.DrawProceduralNow(MeshTopology.Points, particleCount);
            }
        }
    }

    void SyncNodesToShader()
    {
        int count = nodeObjects.Count;
        if (count == 0) return;

        float[] pathDistances = new float[count];
        float totalLength = 0f;
        pathDistances[0] = 0f;
        for (int i = 1; i < count; i++)
        {
            totalLength += Vector3.Distance(nodeObjects[i].transform.position, nodeObjects[i - 1].transform.position);
            pathDistances[i] = totalLength;
        }

        float[] targetRadii = new float[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 pos = nodeObjects[i].transform.position;
            Vector3 tangent = Vector3.forward;
            if (count > 1)
            {
                if (i == 0) tangent = (nodeObjects[1].transform.position - pos).normalized;
                else if (i == count - 1) tangent = (pos - nodeObjects[i - 1].transform.position).normalized;
                else tangent = (nodeObjects[i + 1].transform.position - nodeObjects[i - 1].transform.position).normalized;
            }

            float collisionLimit = CalculateSafeRadius(pos, tangent, targetRadius);
            float t = (totalLength > 0.001f) ? (pathDistances[i] / totalLength) : 0.5f;
            float envelope = Mathf.Sin(t * Mathf.PI);
            envelope = Mathf.Lerp(1.0f - shapeTaper, 1.0f, envelope);
            float shapeLimit = targetRadius * envelope;
            targetRadii[i] = Mathf.Min(collisionLimit, shapeLimit);
        }

        for (int i = 1; i < count; i++) targetRadii[i] = Mathf.Min(targetRadii[i], targetRadii[i - 1] + radiusSlopeLimit);
        for (int i = count - 2; i >= 0; i--) targetRadii[i] = Mathf.Min(targetRadii[i], targetRadii[i + 1] + radiusSlopeLimit);

        targetRadii = SmoothRadiiIterative(targetRadii, smoothingIterations);

        for (int i = 0; i < count; i++)
        {
            float smoothed = Mathf.Lerp(currentNodeRadii[i], targetRadii[i], Time.deltaTime * radiusLerpSpeed);
            if (smoothed > targetRadius) smoothed = targetRadius;
            currentNodeRadii[i] = smoothed;

            Vector3 p = nodeObjects[i].transform.position;
            shaderCurvePoints[i] = new Vector4(p.x, p.y, p.z, smoothed);
            nodeObjects[i].transform.localScale = Vector3.one * (smoothed * 0.8f);

            Renderer r = nodeObjects[i].GetComponent<Renderer>();
            if (r != null) r.enabled = showDebugSpheres;
        }

        if (particleMaterial != null)
        {
            particleMaterial.SetVectorArray("_CurvePoints", shaderCurvePoints);
            particleMaterial.SetInt("_CurvePointCount", count);
        }
    }

    void RecalculateCurve(Vector3 newPoint)
    {
        rawSnapPoints.Add(newPoint);
        if (rawSnapPoints.Count < 2) return;

        float fixedInterval = 7f;//////////////////////////////////////////////////////////////////球和球之间的长度256的时候是0.5
        List<Vector3> uniformPoints = ResamplePathUniformly(rawSnapPoints, fixedInterval);

        int maxShaderNodes = 3;////////////////////////////////////////15球减一
        if (uniformPoints.Count > maxShaderNodes)
        {
            int removeCount = uniformPoints.Count - maxShaderNodes;
            uniformPoints.RemoveRange(0, removeCount);
        }

        AdjustNodeObjectCount(uniformPoints.Count);

        float[] targetRadii = new float[uniformPoints.Count];

        for (int i = 0; i < uniformPoints.Count; i++)
        {
            Vector3 pos = uniformPoints[i];
            Vector3 tangent = Vector3.forward;
            if (i < uniformPoints.Count - 1) tangent = (uniformPoints[i + 1] - pos).normalized;
            else if (i > 0) tangent = (pos - uniformPoints[i - 1]).normalized;

            nodeObjects[i].transform.position = pos;

            float detectedThickness = DetectThicknessFromDensity(pos, tangent);
            float targetR = Mathf.Max(sphereRadius, detectedThickness * 1.2f);
            targetR = Mathf.Min(targetR, targetRadius);
            targetRadii[i] = targetR;
        }

        targetRadii = SmoothRadiiIterative(targetRadii, smoothingIterations);

        for (int i = 0; i < uniformPoints.Count; i++)
        {
            float smoothedR = 0f;
            if (i >= currentNodeRadii.Count)
                smoothedR = targetRadii[i];
            else
                smoothedR = Mathf.Lerp(currentNodeRadii[i], targetRadii[i], Time.deltaTime * radiusLerpSpeed);

            if (i < currentNodeRadii.Count) currentNodeRadii[i] = smoothedR;
            else currentNodeRadii.Add(smoothedR);

            Vector3 pos = uniformPoints[i];
            shaderCurvePoints[i] = new Vector4(pos.x, pos.y, pos.z, smoothedR);
            nodeObjects[i].transform.localScale = Vector3.one * (smoothedR * 2.0f);

            Renderer r = nodeObjects[i].GetComponent<Renderer>();
            if (r != null) r.enabled = showDebugSpheres;
        }

        if (particleMaterial != null)
        {
            particleMaterial.SetVectorArray("_CurvePoints", shaderCurvePoints);
            particleMaterial.SetInt("_CurvePointCount", uniformPoints.Count);
        }
    }

    List<Vector3> ResamplePathUniformly(List<Vector3> rawPoints, float spacing)
    {
        List<Vector3> denseSpline = new List<Vector3>();
        List<Vector3> controlPoints = new List<Vector3>();
        Vector3 p0 = rawPoints[0] + (rawPoints[0] - rawPoints[1]);
        controlPoints.Add(p0);
        controlPoints.AddRange(rawPoints);
        Vector3 pN = rawPoints[rawPoints.Count - 1] + (rawPoints[rawPoints.Count - 1] - rawPoints[rawPoints.Count - 2]);
        controlPoints.Add(pN);

        for (int i = 0; i < controlPoints.Count - 3; i++)
        {
            Vector3 a = controlPoints[i];
            Vector3 b = controlPoints[i + 1];
            Vector3 c = controlPoints[i + 2];
            Vector3 d = controlPoints[i + 3];
            int steps = 10;
            for (int j = 0; j < steps; j++)
            {
                float t = j / (float)steps;
                denseSpline.Add(GetCatmullRomPosition(t, a, b, c, d));
            }
        }
        denseSpline.Add(controlPoints[controlPoints.Count - 2]);

        List<Vector3> uniformPoints = new List<Vector3>();
        if (denseSpline.Count == 0) return uniformPoints;

        uniformPoints.Add(denseSpline[0]);
        float distAccumulated = 0f;

        for (int i = 1; i < denseSpline.Count; i++)
        {
            Vector3 p1 = denseSpline[i - 1];
            Vector3 p2 = denseSpline[i];
            float dist = Vector3.Distance(p1, p2);
            while (distAccumulated + dist >= spacing)
            {
                float needed = spacing - distAccumulated;
                float t = needed / dist;
                Vector3 newPoint = Vector3.Lerp(p1, p2, t);
                uniformPoints.Add(newPoint);
                distAccumulated = 0f;
                p1 = newPoint;
                dist -= needed;
            }
            distAccumulated += dist;
        }
        if (Vector3.Distance(uniformPoints[uniformPoints.Count - 1], denseSpline[denseSpline.Count - 1]) > spacing * 0.2f)
        {
            uniformPoints.Add(denseSpline[denseSpline.Count - 1]);
        }
        return uniformPoints;
    }

    Vector3 GetCatmullRomPosition(float t, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
    {
        return 0.5f * (
            (2f * p1) +
            (-p0 + p2) * t +
            (2f * p0 - 5f * p1 + 4f * p2 - p3) * t * t +
            (-p0 + 3f * p1 - 3f * p2 + p3) * t * t * t
        );
    }

    float DetectThicknessFromDensity(Vector3 center, Vector3 tangent)
    {
        if (densityField == null) return sphereRadius;
        Vector3 right = Vector3.Cross(tangent, Vector3.up).normalized;
        if (right.sqrMagnitude < 0.01f) right = Vector3.Cross(tangent, Vector3.right).normalized;
        Vector3 up = Vector3.Cross(right, tangent).normalized;

        float totalDist = 0f;
        int rayCount = 4;
        for (int i = 0; i < rayCount; i++)
        {
            float angle = (360f / rayCount) * i * Mathf.Deg2Rad;
            Vector3 dir = (right * Mathf.Cos(angle) + up * Mathf.Sin(angle)).normalized;
            float dist = 0f;
            float stepSize = 0.5f;
            float maxSearch = 20.0f;
            for (float d = 0; d < maxSearch; d += stepSize)
            {
                float density = densityField.GetVisualDensity(center + dir * d);
                if (density < isoThreshold * 0.2f) { dist = d; break; }
                dist = d;
            }
            totalDist += dist;
        }
        return Mathf.Max(0.5f, totalDist / rayCount);
    }

    void AdjustNodeObjectCount(int targetCount)
    {
        while (nodeObjects.Count < targetCount) nodeObjects.Add(CreateNodeObject(Vector3.zero, nodeObjects.Count));
        while (nodeObjects.Count > targetCount) { Destroy(nodeObjects[nodeObjects.Count - 1]); nodeObjects.RemoveAt(nodeObjects.Count - 1); }
    }

    GameObject CreateNodeObject(Vector3 pos, int index)
    {
        GameObject node = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        node.name = $"Curve Node {index}";
        node.transform.position = pos;
        node.transform.localScale = Vector3.one * 0.1f;
        Material greenMat = new Material(Shader.Find("Unlit/Color"));
        greenMat.color = Color.green;
        Renderer r = node.GetComponent<Renderer>();
        if (r != null) { r.material = greenMat; r.enabled = showDebugSpheres; }
        node.transform.SetParent(this.transform);
        return node;
    }

    float CalculateSafeRadius(Vector3 center, Vector3 tangent, float maxDesiredRadius)
    {
        float minCollisionDist = maxDesiredRadius;
        float dotThreshold = Mathf.Cos(tangentIgnoreAngle * Mathf.Deg2Rad);
        for (int i = 0; i < numDetectionRays; i++)
        {
            float y = 1.0f - (i / (float)(numDetectionRays - 1.0f)) * 2.0f;
            float radiusAtY = Mathf.Sqrt(1.0f - y * y);
            float theta = GoldenAngle * i;
            float x = Mathf.Cos(theta) * radiusAtY;
            float z = Mathf.Sin(theta) * radiusAtY;
            Vector3 dir = new Vector3(x, y, z);
            if (Mathf.Abs(Vector3.Dot(dir, tangent)) > dotThreshold) continue;
            float dist = RayMarchCollision(center, dir, maxDesiredRadius);
            if (dist < minCollisionDist) minCollisionDist = dist;
        }
        return Mathf.Max(0.1f, minCollisionDist);
    }

    float RayMarchCollision(Vector3 origin, Vector3 dir, float maxDist)
    {
        int steps = 15;
        float stepSize = maxDist / steps;
        bool hasLeftHome = false;
        for (int i = 1; i <= steps; i++)
        {
            float currentDist = i * stepSize;
            Vector3 samplePos = origin + dir * currentDist;
            if (densityField == null) return maxDist;
            float den = densityField.GetVisualDensity(samplePos);
            if (!hasLeftHome) { if (den < isoThreshold * 0.8f) hasLeftHome = true; }
            else { if (den >= isoThreshold) return Mathf.Max(0.1f, currentDist - 0.2f); }
        }
        return maxDist;
    }

    float[] SmoothRadiiIterative(float[] input, int iterations)
    {
        if (input.Length < 3 || iterations <= 0) return input;
        float[] current = (float[])input.Clone();
        float[] next = new float[input.Length];
        for (int iter = 0; iter < iterations; iter++)
        {
            next[0] = current[0];
            next[input.Length - 1] = current[input.Length - 1];
            for (int i = 1; i < input.Length - 1; i++)
                next[i] = (current[i - 1] + current[i] + current[i + 1]) / 3.0f;
            float[] temp = current; current = next; next = temp;
        }
        return current;
    }

    void CreateDensityVisualization()
    {
        if (densityField == null) return;
        if (densityVisShader == null) densityVisShader = Shader.Find("Custom/DensityVis");
        Texture3D tex = densityField.GenerateDensityTexture();
        if (tex == null) return;
        if (densityVisCube == null) { densityVisCube = GameObject.CreatePrimitive(PrimitiveType.Cube); densityVisCube.name = "Density Volume Visualization"; Destroy(densityVisCube.GetComponent<Collider>()); }
        densityVisMat = new Material(densityVisShader);
        densityVisMat.SetTexture("_DensityTex", tex);
        float dx = particlesData.XMAX - particlesData.XMIN; float dy = particlesData.YMAX - particlesData.YMIN; float dz = particlesData.ZMAX - particlesData.ZMIN;
        Vector3 center = new Vector3((particlesData.XMAX + particlesData.XMIN) / 2, (particlesData.YMAX + particlesData.YMIN) / 2, (particlesData.ZMAX + particlesData.ZMIN) / 2);
        densityVisCube.transform.position = center;
        densityVisCube.transform.localScale = new Vector3(dx, dy, dz);
        densityVisCube.GetComponent<Renderer>().material = densityVisMat;
    }

    void CreateInputVisuals(Vector3 startPos)
    {
        if (cursorVisual != null) Destroy(cursorVisual);
        if (snapVisual != null) Destroy(snapVisual);
        cursorVisual = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        cursorVisual.transform.position = startPos;
        cursorVisual.transform.localScale = Vector3.one * 0.5f;
        Material redMat = new Material(Shader.Find("Unlit/Color"));
        redMat.color = new Color(1, 0, 0, 0.5f);
        cursorVisual.GetComponent<Renderer>().material = redMat;
        snapVisual = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        snapVisual.transform.position = startPos;
        snapVisual.transform.localScale = Vector3.one * 0.3f;
        Destroy(snapVisual.GetComponent<Collider>());
        Material yellowMat = new Material(Shader.Find("Unlit/Color"));
        yellowMat.color = Color.yellow;
        snapVisual.GetComponent<Renderer>().material = yellowMat;
    }

    Vector3 ClampToDataBounds(Vector3 input)
    {
        if (particlesData == null) return input;
        float padding = 0.1f;
        float x = Mathf.Clamp(input.x, particlesData.XMIN + padding, particlesData.XMAX - padding);
        float y = Mathf.Clamp(input.y, particlesData.YMIN + padding, particlesData.YMAX - padding);
        float z = Mathf.Clamp(input.z, particlesData.ZMIN + padding, particlesData.ZMAX - padding);
        return new Vector3(x, y, z);
    }

    void OnGUI()
    {
        if (isCalculating)
        {
            float w = 400; float h = 120;
            float x = (Screen.width - w) / 2; float y = (Screen.height - h) / 2;
            GUI.Box(new Rect(x, y, w, h), "System Initializing...");
            GUIStyle style = new GUIStyle(GUI.skin.label);
            style.alignment = TextAnchor.MiddleCenter; style.fontSize = 16;
            GUI.Label(new Rect(x, y + 30, w, 30), statusText, style);
            GUI.Label(new Rect(x, y + 55, w, 30), $"{calculationProgress * 100:F1}%", style);
            GUI.Box(new Rect(x + 20, y + 90, w - 40, 10), "");
            GUI.Box(new Rect(x + 20, y + 90, (w - 40) * calculationProgress, 10), "");
        }
    }

    void OnDestroy()
    {
        if (particleBuffer != null) particleBuffer.Release();
        if (densityField != null) densityField.Release();
    }
}