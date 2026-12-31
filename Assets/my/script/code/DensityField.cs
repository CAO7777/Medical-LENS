using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

[System.Serializable]
public class DensityField
{
    public string name;

    // =========================================================
    // 1. 核心数据存储
    // =========================================================
    // CPU 端数据 (用于碰撞检测和吸附)
    public float[] densities;      // 密度数组 (从 GPU 拉回)
    public Vector3[] gradients;    // 梯度数组 (CPU 计算或从 GPU 拉回)
    private Vector3[] gridPositions; // 网格物理坐标

    // Compute Buffers (GPU 端)
    public ComputeBuffer gridPosBuffer;
    public ComputeBuffer gradientBuffer;     // 密度数据 (Pilot 和 Final 共用)
    public ComputeBuffer slModifiedBuffer;   // 自适应平滑长度
    public ComputeBuffer totalDenBuffer;     // 总密度
    public ComputeBuffer parGradientBuffer;  // 粒子处的 Pilot 密度

    // 参数
    private float maxDensityVal = 1.0f;
    private int xNum, yNum, zNum;
    private float xStep, yStep, zStep;
    private Vector3 minPos, maxPos;

    // Shader 参数缓存
    private Vector4 gridStepVec;
    private Vector4 gridNumVec;
    private Vector4 minPosVec;
    private Vector4 SLVec;


    #region Properties
    public float XSTEP { get { return xStep; } }
    public float YSTEP { get { return yStep; } }
    public float ZSTEP { get { return zStep; } }
    public int XNUM { get { return xNum; } }
    public int YNUM { get { return yNum; } }
    public int ZNUM { get { return zNum; } }
    public int GetNodeNum() { return xNum * yNum * zNum; }

    // 【新增】为了给 AI 分析器使用，公开这些属性
    public Vector3 MinPos { get { return minPos; } }
    public Vector3 MaxPos { get { return maxPos; } }
    public float[] Densities { get { return densities; } }
    public float MaxDensity { get { return maxDensityVal; } }
    #endregion
  


    // 加在 DensityField 类里面

    // =========================================================
    // 新版算法：几何中心 + 局部密度峰值加权 + 动态包围盒
    // =========================================================
    public void CalculateWeightedBlobBounds(List<Vector3> pathPoints, float densityWeight, float radiusMultiplier, out Vector3 finalCenter, out Vector3 finalRadii)
    {
        // 1. 基础检查
        if (pathPoints == null || pathPoints.Count == 0)
        {
            finalCenter = Vector3.zero;
            finalRadii = Vector3.one;
            return;
        }

        // 2. 计算【几何中心】(Geometric Center) - 用户圈出来的物理中心
        Vector3 geoCenter = Vector3.zero;
        Vector3 minP = pathPoints[0];
        Vector3 maxP = pathPoints[0];

        foreach (var p in pathPoints)
        {
            geoCenter += p;
            minP = Vector3.Min(minP, p);
            maxP = Vector3.Max(maxP, p);
        }
        geoCenter /= pathPoints.Count;

        // 3. 计算【密度中心】(Density Center)
        // 逻辑：只在用户画的包围盒(minP ~ maxP)范围内搜索密度最大值
        // 这样既能找到高光点，又不会飞到几公里外去
        int iMinX = Mathf.FloorToInt((minP.x - minPos.x) / xStep);
        int iMaxX = Mathf.CeilToInt((maxP.x - minPos.x) / xStep);
        int iMinY = Mathf.FloorToInt((minP.y - minPos.y) / yStep);
        int iMaxY = Mathf.CeilToInt((maxP.y - minPos.y) / yStep);
        int iMinZ = Mathf.FloorToInt((minP.z - minPos.z) / zStep);
        int iMaxZ = Mathf.CeilToInt((maxP.z - minPos.z) / zStep);

        // 边界安全钳制
        iMinX = Mathf.Clamp(iMinX, 0, xNum - 1); iMaxX = Mathf.Clamp(iMaxX, 0, xNum - 1);
        iMinY = Mathf.Clamp(iMinY, 0, yNum - 1); iMaxY = Mathf.Clamp(iMaxY, 0, yNum - 1);
        iMinZ = Mathf.Clamp(iMinZ, 0, zNum - 1); iMaxZ = Mathf.Clamp(iMaxZ, 0, zNum - 1);

        float maxDen = -1f;
        Vector3 densityCenter = geoCenter; // 默认值设为几何中心，以防万一

        // 局部遍历搜索
        for (int z = iMinZ; z <= iMaxZ; z++)
        {
            for (int y = iMinY; y <= iMaxY; y++)
            {
                for (int x = iMinX; x <= iMaxX; x++)
                {
                    int idx = (z * yNum + y) * xNum + x;
                    float den = densities[idx];
                    if (den > maxDen)
                    {
                        maxDen = den;
                        densityCenter = new Vector3(
                            minPos.x + x * xStep,
                            minPos.y + y * yStep,
                            minPos.z + z * zStep
                        );
                    }
                }
            }
        }

        // 4. 【加权融合】
        // weight = 0: 完全是绿球的中心
        // weight = 1: 完全是该区域内最亮点的中心
        finalCenter = Vector3.Lerp(geoCenter, densityCenter, densityWeight);

        // 5. 计算【包围半径】
        // 核心思路：中心点确定后，遍历所有绿球点，找到距离新中心最远的点
        // 这样可以保证椭球一定能包住用户画的所有路径
        float maxDistX = 0f;
        float maxDistY = 0f;
        float maxDistZ = 0f;

        foreach (var p in pathPoints)
        {
            Vector3 diff = p - finalCenter;
            maxDistX = Mathf.Max(maxDistX, Mathf.Abs(diff.x));
            maxDistY = Mathf.Max(maxDistY, Mathf.Abs(diff.y));
            maxDistZ = Mathf.Max(maxDistZ, Mathf.Abs(diff.z));
        }

        // 应用倍率 (给一点呼吸空间)
        finalRadii = new Vector3(maxDistX, maxDistY, maxDistZ) * radiusMultiplier;

        // 兜底：防止半径太小变成不可见
        finalRadii = Vector3.Max(finalRadii, Vector3.one * 1.5f);
    }

    #region Initialization
    // 创建场并初始化 Buffer
    public void CreateField(Particles pG, int xAxisNum, int yAxisNum, int zAxisNum)
    {
        Release(); // 防止内存泄漏

        name = pG.name + "_DF";
        xNum = xAxisNum; yNum = yAxisNum; zNum = zAxisNum;
        minPos = new Vector3(pG.XMIN, pG.YMIN, pG.ZMIN);
        maxPos = new Vector3(pG.XMAX, pG.YMAX, pG.ZMAX);

        // 稍微扩大一点包围盒，防止边界溢出
        float padding = 0.1f;
        xStep = (maxPos.x - minPos.x + padding * 2) / (xAxisNum - 1);
        yStep = (maxPos.y - minPos.y + padding * 2) / (yAxisNum - 1);
        zStep = (maxPos.z - minPos.z + padding * 2) / (zAxisNum - 1);

        // 更新 minPos 为带 padding 的起点
        minPos -= new Vector3(padding, padding, padding);

        // 缓存 Shader 向量
        gridStepVec = new Vector4(xStep, yStep, zStep, 0);
        gridNumVec = new Vector4(xNum, yNum, zNum, 0);
        minPosVec = new Vector4(minPos.x, minPos.y, minPos.z, 0);

        // 初始平滑长度 (Silverman's Rule)
        float smoothScale = (xNum >= 128) ? 1.5f : 2.0f; // 大网格用小一点的系数
        SLVec = new Vector4(xStep * smoothScale, yStep * smoothScale, zStep * smoothScale, 0);

        int totalNodes = xNum * yNum * zNum;

        // 1. 初始化 CPU 数组
        densities = new float[totalNodes];
        gradients = new Vector3[totalNodes];
        gridPositions = new Vector3[totalNodes];

        // 2. 生成网格坐标 (CPU)
        Parallel.For(0, zNum, k => {
            for (int j = 0; j < yNum; j++)
            {
                for (int i = 0; i < xNum; i++)
                {
                    int index = (k * yNum + j) * xNum + i;
                    gridPositions[index] = new Vector3(
                        minPos.x + i * xStep,
                        minPos.y + j * yStep,
                        minPos.z + k * zStep
                    );
                }
            }
        });

        // 3. 创建 GPU Buffers
        gridPosBuffer = new ComputeBuffer(totalNodes, 12); // float3
        gridPosBuffer.SetData(gridPositions);

        gradientBuffer = new ComputeBuffer(totalNodes, 4); // float

        // 粒子相关 Buffer 大小
        int parCount = pG.positions.Length;
        slModifiedBuffer = new ComputeBuffer(parCount, 12); // float3
        parGradientBuffer = new ComputeBuffer(parCount, 4); // float
        totalDenBuffer = new ComputeBuffer(1, 4); // float

        Debug.Log($"[DensityField] Created {xNum}x{yNum}x{zNum}. Nodes: {totalNodes}");
    }
    #endregion

    #region Async GPU Dispatch (核心修复部分)

    // 阶段 1: Pilot Density 分片计算
    // 【关键修改】必须传入 particleBuffer，修复 Reference Missing 报错
    public void DispatchPilotSlice(ComputeShader shader, ComputeBuffer particleBuffer, int groupsX, int currentYGroup, int currentZGroup)
    {
        int kernel = shader.FindKernel("Pilot");

        // 计算实际的像素偏移 (每个 Group 包含 8 个像素)
        int yOffset = currentYGroup * 8;
        int zOffset = currentZGroup * 8;

        shader.SetInt("y_offset", yOffset); // 【新增】
        shader.SetInt("z_offset", zOffset);

        // ... 其他 SetBuffer 和 SetVector 保持不变 ...
        shader.SetVector("gridStep", gridStepVec);
        shader.SetVector("gridNum", gridNumVec);
        shader.SetVector("SL", SLVec);
        shader.SetVector("parMinPos", minPosVec);
        shader.SetBuffer(kernel, "gridPos", gridPosBuffer);
        shader.SetBuffer(kernel, "Gradient", gradientBuffer);
        shader.SetBuffer(kernel, "partiPos", particleBuffer);

        // 【关键】每次只 Dispatch Y=1, Z=1 (也就是 8x8x8 的一块厚度，但在 X 轴铺满)
        shader.Dispatch(kernel, groupsX, 1, 1);
    }

    // 阶段 2: 自适应平滑长度 (一次性计算)
    public void ComputeAdaptiveSL(ComputeShader shader, ComputeBuffer particleBuffer)
    {
        // ==========================================
        // A. Average Density (Kernel Index 1)
        // ==========================================
        int kernelAve = shader.FindKernel("aveDen");

        shader.SetBuffer(kernelAve, "partiPos", particleBuffer);
        shader.SetBuffer(kernelAve, "totalDen", totalDenBuffer);

        // 【这里是修复点】必须把 Gradient 传给 aveDen，因为 InterpolateVector 函数要用！
        shader.SetBuffer(kernelAve, "Gradient", gradientBuffer);

        // 辅助参数
        shader.SetVector("gridStep", gridStepVec);
        shader.SetVector("gridNum", gridNumVec);
        shader.SetVector("parMinPos", minPosVec); // InterpolateVector 也需要 minPos

        // 执行平均密度计算 (单线程累加)
        shader.Dispatch(kernelAve, 1, 1, 1);

        // ==========================================
        // B. SL Modified (Kernel Index 2)
        // ==========================================
        int kernelSL = shader.FindKernel("SL_Modified");

        shader.SetBuffer(kernelSL, "partiPos", particleBuffer);
        shader.SetBuffer(kernelSL, "Gradient", gradientBuffer); // Pilot Density
        shader.SetBuffer(kernelSL, "totalDen", totalDenBuffer);
        shader.SetBuffer(kernelSL, "parGradient", parGradientBuffer);
        shader.SetBuffer(kernelSL, "SL_ModifiedRW", slModifiedBuffer);

        shader.SetVector("SL", SLVec);
        shader.SetVector("gridStep", gridStepVec);
        shader.SetVector("parMinPos", minPosVec);

        int threadGroups = Mathf.CeilToInt(particleBuffer.count / 1024.0f);
        shader.Dispatch(kernelSL, threadGroups, 1, 1);
    }

    // 阶段 3: Final Density 分片计算
    // 【关键修改】必须传入 particleBuffer
    public void DispatchFinalSlice(ComputeShader shader, ComputeBuffer particleBuffer, int groupsX, int currentYGroup, int currentZGroup)
    {
        int kernel = shader.FindKernel("FinalDensity");

        int yOffset = currentYGroup * 8;
        int zOffset = currentZGroup * 8;

        shader.SetInt("y_offset", yOffset); // 【新增】
        shader.SetInt("z_offset", zOffset);

        // ... 其他参数保持不变 ...
        shader.SetVector("gridStep", gridStepVec);
        shader.SetVector("gridNum", gridNumVec);
        shader.SetVector("parMinPos", minPosVec);
        shader.SetBuffer(kernel, "gridPos", gridPosBuffer);
        shader.SetBuffer(kernel, "Gradient", gradientBuffer);
        shader.SetBuffer(kernel, "SL_ModifiedRW", slModifiedBuffer);
        shader.SetBuffer(kernel, "partiPos", particleBuffer);

        // 【关键】同上，只算一层
        shader.Dispatch(kernel, groupsX, 1, 1);
    }

    // 阶段 4: 从 GPU 拉回数据到 CPU
    public void RetrieveDataFromGPU()
    {
        if (gradientBuffer != null)
        {
            gradientBuffer.GetData(densities);

            // 计算最大值用于归一化
            maxDensityVal = 0;
            for (int i = 0; i < densities.Length; i += 10) // 采样检查最大值，提升性能
            {
                if (densities[i] > maxDensityVal) maxDensityVal = densities[i];
            }
            if (maxDensityVal <= 0) maxDensityVal = 1;
        }
    }
    #endregion

    #region Visualization & CPU Logic

    public Texture3D GenerateDensityTexture()
    {
        if (densities == null || densities.Length == 0) return null;

        Texture3D tex = new Texture3D(xNum, yNum, zNum, TextureFormat.RFloat, false);
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        // 直接传入 float 数组，速度最快 (Unity 2019.1+)
        tex.SetPixelData(densities, 0);
        tex.Apply();

        return tex;
    }

    // 视觉密度 (用于光标探测)
    public float GetVisualDensity(Vector3 pos)
    {
        double rawDen = InterpolateDensity(pos);
        float linear = (float)rawDen / maxDensityVal;
        return Mathf.Pow(linear, 0.2f); // Gamma 0.2 用于显示
    }

    // 三线性插值 (CPU)
    public double InterpolateDensity(Vector3 pos)
    {
        if (densities == null || densities.Length == 0) return 0;

        float x_sc = (pos.x - minPos.x) / xStep; int x = (int)x_sc; float xr = x_sc - x;
        float y_sc = (pos.y - minPos.y) / yStep; int y = (int)y_sc; float yr = y_sc - y;
        float z_sc = (pos.z - minPos.z) / zStep; int z = (int)z_sc; float zr = z_sc - z;

        if (x < 0 || x >= xNum - 1 || y < 0 || y >= yNum - 1 || z < 0 || z >= zNum - 1) return 0;

        int idx = (z * yNum + y) * xNum + x;

        // 快速计算邻居索引
        int idx_x = idx + 1;
        int idx_y = idx + xNum;
        int idx_xy = idx + xNum + 1;
        int idx_z = idx + xNum * yNum;
        int idx_zx = idx_z + 1;
        int idx_zy = idx_z + xNum;
        int idx_zxy = idx_z + xNum + 1;

        // 边界检查 (防止数组越界)
        if (idx_zxy >= densities.Length) return 0;

        double c00 = densities[idx] * (1 - xr) + densities[idx_x] * xr;
        double c10 = densities[idx_y] * (1 - xr) + densities[idx_xy] * xr;
        double c01 = densities[idx_z] * (1 - xr) + densities[idx_zx] * xr;
        double c11 = densities[idx_zy] * (1 - xr) + densities[idx_zxy] * xr;

        return (c00 * (1 - yr) + c10 * yr) * (1 - zr) + (c01 * (1 - yr) + c11 * yr) * zr;
    }

    // 吸附算法
    public Vector3 Emit(Vector3 start, int maxSteps, float speedMultiplier)
    {
        Vector3 curr = start;
        float stepSize = ((xStep + yStep + zStep) / 3.0f) * speedMultiplier;

        for (int i = 0; i < maxSteps; i++)
        {
            Vector3 grad = GetGradient(curr);
            if (grad.sqrMagnitude < 1e-8) break;

            Vector3 next = curr + grad.normalized * stepSize;

            // 简单的回退策略：如果密度变小了，说明跑过头了，减速
            if (InterpolateDensity(next) < InterpolateDensity(curr))
            {
                stepSize *= 0.5f;
                if (stepSize < 0.001f) break;
                continue;
            }
            curr = next;
        }
        return curr;
    }

    // 实时计算梯度 (CPU)
    private Vector3 GetGradient(Vector3 pos)
    {
        float d = xStep * 0.1f;
        float dx = (float)(InterpolateDensity(pos + Vector3.right * d) - InterpolateDensity(pos - Vector3.right * d));
        float dy = (float)(InterpolateDensity(pos + Vector3.up * d) - InterpolateDensity(pos - Vector3.up * d));
        float dz = (float)(InterpolateDensity(pos + Vector3.forward * d) - InterpolateDensity(pos - Vector3.forward * d));
        return new Vector3(dx, dy, dz).normalized;
    }

    public void Release()
    {
        if (gridPosBuffer != null) gridPosBuffer.Release();
        if (gradientBuffer != null) gradientBuffer.Release();
        if (slModifiedBuffer != null) slModifiedBuffer.Release();
        if (totalDenBuffer != null) totalDenBuffer.Release();
        if (parGradientBuffer != null) parGradientBuffer.Release();

        gridPosBuffer = null;
        gradientBuffer = null;
        slModifiedBuffer = null;
        totalDenBuffer = null;
        parGradientBuffer = null;
    }
    #endregion
}











