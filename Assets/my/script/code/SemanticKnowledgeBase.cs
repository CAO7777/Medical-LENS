using UnityEngine;
using System.Text;
using System.Collections.Generic;

public class SemanticKnowledgeBase : MonoBehaviour
{
    public VascularSkeletonizer skeletonizer; // 引用提取器

    private struct VisibleEntry
    {
        public int index;
        public Vector3 viewportPos;
    }

    // 生成当前视角的语义描述 (Context)，已对齐论文解剖术语与动态中位数深度切分
    public string GenerateVascularContext(Transform cameraTrans)
    {
        if (skeletonizer == null || skeletonizer.extractedSegments.Count == 0)
            return "No vascular structures detected yet.";

        Camera cam = Camera.main;
        if (cam == null && cameraTrans != null)
            cam = cameraTrans.GetComponent<Camera>();
        if (cam == null)
            return "No MainCamera found.";

        // 第一遍：收集当前视口内所有可见血管，并记录深度 z
        List<VisibleEntry> visibleEntries = new List<VisibleEntry>();
        List<float> depthValues = new List<float>();

        for (int i = 0; i < skeletonizer.extractedSegments.Count; i++)
        {
            var seg = skeletonizer.extractedSegments[i];
            Vector3 centerPos = (seg.startPos + seg.endPos) * 0.5f;
            Vector3 viewportPoint = cam.WorldToViewportPoint(centerPos);

            // 剔除脑后与超出视野范围的血管段
            if (viewportPoint.z < 0f) continue;
            if (viewportPoint.x < -0.2f || viewportPoint.x > 1.2f ||
                viewportPoint.y < -0.2f || viewportPoint.y > 1.2f) continue;

            visibleEntries.Add(new VisibleEntry { index = i, viewportPos = viewportPoint });
            depthValues.Add(viewportPoint.z);
        }

        if (visibleEntries.Count == 0)
            return "No visible vascular structures in current viewport.";

        // 计算可见血管深度的中位数，替代写死的 15.0f 阈值
        depthValues.Sort();
        int count = depthValues.Count;
        float medianDepth = (count % 2 == 1)
            ? depthValues[count / 2]
            : 0.5f * (depthValues[count / 2 - 1] + depthValues[count / 2]);

        // 第二遍：生成与《格氏解剖学》口径一致的 Textual Scene Graph
        StringBuilder sb = new StringBuilder();
        sb.AppendLine("Current Visible Vessels (Relative to User's Viewport):");
        sb.AppendLine("Format: [ID] | Size | Position(Vertical, Horizontal) | Depth");

        for (int i = 0; i < visibleEntries.Count; i++)
        {
            var entry = visibleEntries[i];
            var seg = skeletonizer.extractedSegments[entry.index];
            Vector3 vp = entry.viewportPos;

            // 1. 形态粗细标签映射（对齐 Gray's Anatomy 论文口径）
            string sizeLabel = MapSizeLabel(seg.sizeTag);

            // 2. 空间方位映射（临床解剖方位 + 视口方位双锚点）
            string horizontal = "CENTER";
            if (vp.x < 0.4f) horizontal = "LEFT";
            else if (vp.x > 0.6f) horizontal = "RIGHT";

            string vertical = "Middle";
            if (vp.y < 0.4f) vertical = "Inferior(BOTTOM)";
            else if (vp.y > 0.6f) vertical = "Superior(TOP)";

            // 3. 动态中位数深度映射
            string depth = (vp.z <= medianDepth) ? "Anterior/FRONT(NEAR)" : "Posterior/BACK(FAR)";

            sb.AppendLine($"- ID: {seg.id} | Size: {sizeLabel} | Pos: [{vertical}, {horizontal}] | Depth: {depth}");
        }

        return sb.ToString();
    }

    private string MapSizeLabel(string rawTag)
    {
        if (string.IsNullOrEmpty(rawTag)) return "Unknown";
        string upper = rawTag.Trim().ToUpperInvariant();
        if (upper.Contains("THICK") || upper.Contains("MAIN") || upper.Contains("TRUNK") || upper.Contains("ARTERY"))
            return "Main Trunk/Artery (THICK)";
        if (upper.Contains("FINE") || upper.Contains("THIN") || upper.Contains("DISTAL") || upper.Contains("PERIPHERAL") || upper.Contains("BRANCH"))
            return "Distal Peripheral Branch (FINE)";
        return rawTag.Trim();
    }

    // 根据ID获取Snake生成的参数
    public bool GetSnakeParams(string id, out Vector3 start, out Vector3 end)
    {
        start = Vector3.zero;
        end = Vector3.zero;

        var seg = skeletonizer.extractedSegments.Find(x => x.id == id);
        if (seg != null)
        {
            start = seg.startPos;
            end = seg.endPos;
            return true;
        }
        return false;
    }

    // 获取完整路径
    public List<Vector3> GetSnakePath(string id)
    {
        var seg = skeletonizer.extractedSegments.Find(x => x.id == id);
        if (seg != null)
        {
            return seg.pathPoints;
        }
        return null;
    }
}
