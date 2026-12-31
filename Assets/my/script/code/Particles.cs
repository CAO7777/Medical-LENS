using UnityEngine;
using System.Collections.Generic;

// 这是一个简化的包装类，为了兼容 DensityField 的计算逻辑
public class Particles
{
    public string name = "Data";
    public Vector3[] positions;

    public float XMIN, XMAX, YMIN, YMAX, ZMIN, ZMAX;

    public Particles(Vector3[] posArray)
    {
        positions = posArray;
        CalculateBounds();
    }

    public int GetParticlenum()
    {
        return positions.Length;
    }

    public Vector3 GetParticleObjectPos(int index)
    {
        return positions[index];
    }

    private void CalculateBounds()
    {
        if (positions.Length == 0) return;
        XMIN = XMAX = positions[0].x;
        YMIN = YMAX = positions[0].y;
        ZMIN = ZMAX = positions[0].z;

        foreach (var p in positions)
        {
            if (p.x < XMIN) XMIN = p.x;
            if (p.x > XMAX) XMAX = p.x;
            if (p.y < YMIN) YMIN = p.y;
            if (p.y > YMAX) YMAX = p.y;
            if (p.z < ZMIN) ZMIN = p.z;
            if (p.z > ZMAX) ZMAX = p.z;
        }

        // 稍微扩大一点边界，防止边界粒子计算溢出
        float padding = 0.1f;
        XMIN -= padding; XMAX += padding;
        YMIN -= padding; YMAX += padding;
        ZMIN -= padding; ZMAX += padding;
    }
}