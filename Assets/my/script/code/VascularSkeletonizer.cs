using UnityEngine;
using System.Collections.Generic;
using System.Linq;

[System.Serializable]
public class AutoVesselSegment
{
    public string id;
    public string sizeTag;
    public Vector3 startPos;
    public Vector3 endPos;
    public float length;
    public List<Vector3> pathPoints = new List<Vector3>();
}

public class VascularSkeletonizer : MonoBehaviour
{
    [Header("1. 基础筛选")]
    [Range(0.01f, 0.9f)] public float boneThreshold = 0.1f;

    [Header("2. 网格清理")]
    public float mergeRadius = 2.0f;
    [Range(0, 90)] public float minBranchAngle = 35.0f;

    [Header("3. 动态流体修复 (Flow Repair)")]
    [Tooltip("开启后，会像放大镜一样自动寻找断开的连接")]
    public bool enableFlowRepair = true;
    [Tooltip("探针最大游动距离")]
    public float flowMaxDistance = 15.0f;
    [Tooltip("探针游动步长")]
    public float flowStepSize = 1.0f;

    [Header("4. 密度吸附 (平滑)")]
    public bool enableDensitySnapping = true;
    public int snappingIterations = 10;
    public float snappingStrength = 0.5f;

    [Header("Debug")]
    public bool showGizmos = true;
    [HideInInspector]
    public List<AutoVesselSegment> extractedSegments = new List<AutoVesselSegment>();

    class SkelNode
    {
        public int id;
        public Vector3 pos;
        public float density;
        public List<SkelNode> neighbors = new List<SkelNode>();
        public bool visited = false;
        public int islandId = -1;

        public void AddNeighbor(SkelNode target)
        {
            if (!neighbors.Contains(target)) neighbors.Add(target);
            if (!target.neighbors.Contains(this)) target.neighbors.Add(this);
        }
        public void RemoveNeighbor(SkelNode target)
        {
            if (neighbors.Contains(target)) neighbors.Remove(target);
            if (target.neighbors.Contains(this)) target.neighbors.Remove(this);
        }
    }

    public void AnalyzeVessels(DensityField field)
    {
        extractedSegments.Clear();
        if (field == null || field.Densities == null) return;

        Debug.Log($"[Skeletonizer] 开始流体修复分析...");

        // 1. 预处理
        List<SkelNode> nodes = MergeNodesByGrid(CollectHighDensityNodes(field), mergeRadius);
        if (nodes.Count == 0) return;
        BuildGraph(nodes, field.XSTEP * 3.5f);
        PruneGraph(nodes);

        // 2. 【核心升级】流体修复 (模拟放大镜游动)
        if (enableFlowRepair)
        {
            RepairGapsWithFlow(nodes, field);
        }
        else
        {
            // 如果没开流体，就用老的强力连接保底
            BridgeIslands(nodes, 15.0f, field.MaxDensity);
        }

        // 3. 提取路径
        ExtractSmartPaths(nodes, field.MaxDensity);

        // 4. 密度吸附 (平滑)
        if (enableDensitySnapping)
        {
            foreach (var seg in extractedSegments)
            {
                seg.pathPoints = RefinePathWithDensity(seg.pathPoints, field);
                seg.startPos = seg.pathPoints[0];
                seg.endPos = seg.pathPoints[seg.pathPoints.Count - 1];
            }
        }

        Debug.Log($"[Skeletonizer] 完成！提取出 {extractedSegments.Count} 条血管。");
    }

    // --- 【核心算法】流体修复 (Flow Repair) ---
    // 这个函数模拟一个"智能探针"，从断头出发，沿着高密度区域"游"出去
    void RepairGapsWithFlow(List<SkelNode> nodes, DensityField field)
    {
        // 1. 找到所有断头 (EndPoints)
        List<SkelNode> endpoints = nodes.Where(n => n.neighbors.Count == 1).ToList();
        float connectThresholdSq = 3.0f * 3.0f; // 连上的判定距离

        foreach (var startNode in endpoints)
        {
            // 如果已经被修好了(不再是端点)，跳过
            if (startNode.neighbors.Count > 1) continue;

            // 发射探针！
            Vector3 currentPos = startNode.pos;
            // 初始方向：沿着血管延伸方向 (Current - Neighbor)
            Vector3 moveDir = (startNode.pos - startNode.neighbors[0].pos).normalized;

            bool connected = false;
            List<Vector3> trace = new List<Vector3>();

            // 探针开始游动
            for (float dist = 0; dist < flowMaxDistance; dist += flowStepSize)
            {
                // A. 采样周围密度梯度 (寻找"最亮"的方向)
                Vector3 gradient = CalculateGradient(currentPos, field);

                // B. 修正方向：原来的惯性 + 密度引力
                // 如果梯度很强，就跟着梯度走；否则保持惯性
                if (gradient.sqrMagnitude > 0.001f)
                {
                    moveDir = Vector3.Lerp(moveDir, gradient.normalized, 0.5f).normalized;
                }

                // C. 移动
                currentPos += moveDir * flowStepSize;
                trace.Add(currentPos);

                // D. 碰撞检测：有没有撞到其他血管节点？
                SkelNode hitNode = null;
                float minDSq = float.MaxValue;

                foreach (var target in nodes)
                {
                    if (target == startNode || startNode.neighbors.Contains(target)) continue; // 不连自己

                    float d2 = (target.pos - currentPos).sqrMagnitude;
                    if (d2 < connectThresholdSq && d2 < minDSq)
                    {
                        minDSq = d2;
                        hitNode = target;
                    }
                }

                // E. 连上了！
                if (hitNode != null)
                {
                    // 在图中建立连接
                    startNode.AddNeighbor(hitNode);
                    connected = true;
                    // 可选：把 trace 里的点也加进图里作为中间点，这样曲线更平滑
                    // 为了简单，我们只连拓扑，具体的形状交给后面的 RefinePathWithDensity 去修
                    break;
                }

                // F. 掉进深渊了 (密度太低)，停止
                if (field.GetVisualDensity(currentPos) < field.MaxDensity * 0.05f)
                {
                    break;
                }
            }
        }
    }

    // --- 密度吸附 (平滑) ---
    List<Vector3> RefinePathWithDensity(List<Vector3> roughPath, DensityField field)
    {
        if (roughPath.Count < 2) return roughPath;
        List<Vector3> densePath = new List<Vector3>();
        densePath.Add(roughPath[0]);
        for (int i = 0; i < roughPath.Count - 1; i++)
        {
            float dist = Vector3.Distance(roughPath[i], roughPath[i + 1]);
            int steps = Mathf.CeilToInt(dist / 0.5f);
            for (int j = 1; j <= steps; j++) densePath.Add(Vector3.Lerp(roughPath[i], roughPath[i + 1], (float)j / steps));
        }
        for (int iter = 0; iter < snappingIterations; iter++)
        {
            for (int i = 1; i < densePath.Count - 1; i++)
            {
                Vector3 grad = CalculateGradient(densePath[i], field);
                if (grad.sqrMagnitude > 0.0001f) densePath[i] += grad.normalized * snappingStrength * 0.2f;
                densePath[i] = Vector3.Lerp(densePath[i], (densePath[i - 1] + densePath[i + 1]) * 0.5f, 0.3f);
            }
        }
        return densePath;
    }

    Vector3 CalculateGradient(Vector3 pos, DensityField field)
    {
        float d = 0.5f;
        float vX1 = field.GetVisualDensity(pos + new Vector3(d, 0, 0));
        float vX2 = field.GetVisualDensity(pos - new Vector3(d, 0, 0));
        float vY1 = field.GetVisualDensity(pos + new Vector3(0, d, 0));
        float vY2 = field.GetVisualDensity(pos - new Vector3(0, d, 0));
        float vZ1 = field.GetVisualDensity(pos + new Vector3(0, 0, d));
        float vZ2 = field.GetVisualDensity(pos - new Vector3(0, 0, d));
        return new Vector3(vX1 - vX2, vY1 - vY2, vZ1 - vZ2);
    }

    // --- 路径提取 ---
    void ExtractSmartPaths(List<SkelNode> nodes, float maxDen)
    {
        foreach (var n in nodes) n.visited = false;
        int segId = 0;
        List<SkelNode> seeds = nodes.Where(n => n.neighbors.Count == 1).ToList();
        seeds.AddRange(nodes.Where(n => n.neighbors.Count > 1));

        foreach (var startNode in seeds)
        {
            if (startNode.visited) continue;
            List<Vector3> currentPath = new List<Vector3>();
            currentPath.Add(startNode.pos);
            startNode.visited = true;
            SkelNode prev = startNode;
            SkelNode curr = (startNode.neighbors.Count > 0) ? startNode.neighbors[0] : null;
            if (curr == null) continue;

            while (curr != null)
            {
                currentPath.Add(curr.pos);
                curr.visited = true;
                List<SkelNode> candidates = curr.neighbors.Where(n => n != prev).ToList();
                if (candidates.Count == 0) break;
                else if (candidates.Count == 1)
                {
                    if (candidates[0].visited) break;
                    prev = curr; curr = candidates[0];
                }
                else
                {
                    Vector3 incoming = (curr.pos - prev.pos).normalized;
                    SkelNode bestNext = null;
                    float maxScore = -999;
                    foreach (var cand in candidates)
                    {
                        if (cand.visited) continue;
                        Vector3 outgoing = (cand.pos - curr.pos).normalized;
                        float angle = Vector3.Angle(incoming, outgoing);
                        if (angle < (180.0f - 130.0f))
                        { // smartGoStraightAngle hardcoded here for safety
                            float score = -angle;
                            if (score > maxScore) { maxScore = score; bestNext = cand; }
                        }
                    }
                    if (bestNext != null) { prev = curr; curr = bestNext; } else break;
                }
            }
            if (CalculateLength(currentPath) > 3.0f)
            {
                AutoVesselSegment seg = new AutoVesselSegment();
                seg.id = $"vessel_{segId++}";
                seg.pathPoints = new List<Vector3>(currentPath);
                float endDen = curr != null ? curr.density : 0;
                seg.sizeTag = (endDen / maxDen > 0.5f) ? "THICK" : "FINE";
                extractedSegments.Add(seg);
            }
        }
    }

    // --- 基础函数 ---
    void BridgeIslands(List<SkelNode> nodes, float maxDist, float maxGlobalDen)
    {
        // Fallback for old method
        foreach (var n in nodes) n.islandId = -1;
        int islandId = 0;
        foreach (var n in nodes)
        {
            if (n.islandId == -1)
            {
                Queue<SkelNode> q = new Queue<SkelNode>(); q.Enqueue(n); n.islandId = islandId;
                while (q.Count > 0)
                {
                    var c = q.Dequeue();
                    foreach (var nb in c.neighbors) if (nb.islandId == -1) { nb.islandId = islandId; q.Enqueue(nb); }
                }
                islandId++;
            }
        }
        List<SkelNode> endpoints = nodes.Where(n => n.neighbors.Count <= 1).ToList();
        float sqDist = maxDist * maxDist;
        foreach (var a in endpoints)
        {
            SkelNode best = null; float minD = float.MaxValue;
            foreach (var b in nodes)
            {
                if (a.islandId == b.islandId) continue;
                float d = (a.pos - b.pos).sqrMagnitude;
                if (d < sqDist && d < minD) { minD = d; best = b; }
            }
            if (best != null) a.AddNeighbor(best);
        }
    }

    List<SkelNode> CollectHighDensityNodes(DensityField field)
    {
        List<SkelNode> nodes = new List<SkelNode>();
        float threshold = field.MaxDensity * boneThreshold;
        int w = field.XNUM; int h = field.YNUM; int d = field.ZNUM;
        int stride = 1;
        for (int z = 1; z < d - 1; z += stride) for (int y = 1; y < h - 1; y += stride) for (int x = 1; x < w - 1; x += stride)
                {
                    int idx = (z * h + y) * w + x; float v = field.Densities[idx];
                    if (v > threshold)
                    {
                        if (field.Densities[idx - 1] > v || field.Densities[idx + 1] > v || field.Densities[idx - w] > v || field.Densities[idx + w] > v || field.Densities[idx - w * h] > v || field.Densities[idx + w * h] > v) continue;
                        SkelNode n = new SkelNode(); n.id = idx;
                        n.pos = new Vector3(field.MinPos.x + x * field.XSTEP, field.MinPos.y + y * field.YSTEP, field.MinPos.z + z * field.ZSTEP);
                        n.density = v; nodes.Add(n);
                    }
                }
        return nodes;
    }

    List<SkelNode> MergeNodesByGrid(List<SkelNode> inputNodes, float radius)
    {
        Dictionary<Vector3Int, SkelNode> grid = new Dictionary<Vector3Int, SkelNode>();
        List<SkelNode> result = new List<SkelNode>();
        foreach (var node in inputNodes)
        {
            Vector3Int key = new Vector3Int(Mathf.RoundToInt(node.pos.x / radius), Mathf.RoundToInt(node.pos.y / radius), Mathf.RoundToInt(node.pos.z / radius));
            if (!grid.ContainsKey(key))
            {
                SkelNode rep = new SkelNode(); rep.pos = node.pos; rep.density = node.density; rep.id = node.id;
                grid[key] = rep; result.Add(rep);
            }
            else
            {
                SkelNode rep = grid[key];
                rep.pos = (rep.pos * rep.density + node.pos * node.density) / (rep.density + node.density);
                rep.density = Mathf.Max(rep.density, node.density);
            }
        }
        return result;
    }

    void BuildGraph(List<SkelNode> nodes, float connectDist)
    {
        float sqDist = connectDist * connectDist;
        for (int i = 0; i < nodes.Count; i++) for (int j = i + 1; j < nodes.Count; j++)
            {
                if ((nodes[i].pos - nodes[j].pos).sqrMagnitude < sqDist) nodes[i].AddNeighbor(nodes[j]);
            }
    }

    void PruneGraph(List<SkelNode> nodes)
    {
        foreach (var n in nodes)
        {
            var nbs = new List<SkelNode>(n.neighbors);
            for (int i = 0; i < nbs.Count; i++) for (int j = i + 1; j < nbs.Count; j++)
                {
                    if (nbs[i].neighbors.Contains(nbs[j]))
                    {
                        float d1 = Vector3.Distance(n.pos, nbs[i].pos); float d2 = Vector3.Distance(n.pos, nbs[j].pos); float d3 = Vector3.Distance(nbs[i].pos, nbs[j].pos);
                        if (d1 >= d2 && d1 >= d3) n.RemoveNeighbor(nbs[i]); else if (d2 >= d1 && d2 >= d3) n.RemoveNeighbor(nbs[j]); else nbs[i].RemoveNeighbor(nbs[j]);
                    }
                }
        }
        bool changed = true; int iter = 5;
        while (changed && iter-- > 0)
        {
            changed = false;
            foreach (var n in nodes)
            {
                if (n.neighbors.Count < 2) continue;
                var nbs = new List<SkelNode>(n.neighbors);
                for (int i = 0; i < nbs.Count; i++) for (int j = i + 1; j < nbs.Count; j++)
                    {
                        if (Vector3.Angle((nbs[i].pos - n.pos).normalized, (nbs[j].pos - n.pos).normalized) < minBranchAngle)
                        {
                            if (Vector3.Distance(n.pos, nbs[i].pos) > Vector3.Distance(n.pos, nbs[j].pos)) n.RemoveNeighbor(nbs[j]); else n.RemoveNeighbor(nbs[i]);
                            changed = true; goto Next;
                        }
                    }
                Next:;
            }
        }
    }

    float CalculateLength(List<Vector3> path)
    {
        float l = 0; for (int i = 1; i < path.Count; i++) l += Vector3.Distance(path[i - 1], path[i]); return l;
    }

    void OnDrawGizmos()
    {
        if (!showGizmos) return;
        foreach (var seg in extractedSegments)
        {
            Gizmos.color = seg.sizeTag == "THICK" ? Color.red : Color.green;
            if (seg.pathPoints != null)
            {
                for (int i = 0; i < seg.pathPoints.Count - 1; i++)
                    Gizmos.DrawLine(seg.pathPoints[i], seg.pathPoints[i + 1]);
            }
            Gizmos.DrawWireSphere(seg.startPos, 0.2f);
            Gizmos.DrawWireSphere(seg.endPos, 0.2f);
        }
    }
}