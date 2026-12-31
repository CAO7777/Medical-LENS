using UnityEngine;
using System.IO;
using System.Runtime.InteropServices;

public class PointCloudRenderer : MonoBehaviour
{
    // 指定你的数据路径
    public string dataFilePath = @"D:\test1\Assets\my\data\data\snap_C02_200_127_animation";

    public Material pointCloudMaterial; // 拖入上面创建的 Material
    public Transform magnifierObject;   // 拖入你那个类似"放大镜"的物体

    // 对应 Python 代码中的参数
    [Header("Lens Settings")]
    [Range(0.1f, 50f)] public float expansionThreshold = 10.0f;
    [Range(0.1f, 10f)] public float squeezeFactor = 2.0f;
    [Range(1.0f, 10f)] public float enlargeFactor = 2.0f;

    private ComputeBuffer pointBuffer;
    private int pointCount;

    void Start()
    {
        LoadPoints();
    }

    void LoadPoints()
    {
        if (!File.Exists(dataFilePath))
        {
            Debug.LogError("File not found: " + dataFilePath);
            return;
        }

        // 读取二进制数据
        byte[] byteData = File.ReadAllBytes(dataFilePath);

        // 一个 float 是 4 字节，一个 Vector3 是 12 字节
        int bytesPerPoint = 12;
        if (byteData.Length % bytesPerPoint != 0)
        {
            Debug.LogError("数据长度错误，无法被12整除 (float3)");
            return;
        }

        pointCount = byteData.Length / bytesPerPoint;
        Vector3[] points = new Vector3[pointCount];

        // 快速从 byte[] 复制到 Vector3[]
        // 注意：这里假设文件存储顺序是 x, y, z (Little Endian)
        GCHandle handle = GCHandle.Alloc(points, GCHandleType.Pinned);
        try
        {
            Marshal.Copy(byteData, 0, handle.AddrOfPinnedObject(), byteData.Length);
        }
        finally
        {
            handle.Free();
        }

        // 创建 ComputeBuffer 发送到 GPU
        pointBuffer = new ComputeBuffer(pointCount, 12);
        pointBuffer.SetData(points);

        // 绑定 Buffer 到材质
        pointCloudMaterial.SetBuffer("_PointBuffer", pointBuffer);
        Debug.Log($"成功加载 {pointCount} 个点");
    }

    void Update()
    {
        if (pointCloudMaterial == null || pointBuffer == null) return;

        // 更新放大镜参数到 Shader
        if (magnifierObject != null)
        {
            pointCloudMaterial.SetVector("_FocusCenter", magnifierObject.position);
        }

        pointCloudMaterial.SetFloat("_ExpansionThreshold", expansionThreshold);
        pointCloudMaterial.SetFloat("_SqueezeFactor", squeezeFactor);
        pointCloudMaterial.SetFloat("_EnlargeFactor", enlargeFactor);
    }

    // 每一帧渲染
    void OnRenderObject()
    {
        if (pointCloudMaterial == null || pointBuffer == null) return;

        // 设置 Pass (通常是 0)
        pointCloudMaterial.SetPass(0);

        // 利用 GPU 绘制，不需要 GameObject
        Graphics.DrawProceduralNow(MeshTopology.Points, pointCount);
    }

    void OnDestroy()
    {
        if (pointBuffer != null)
        {
            pointBuffer.Release();
            pointBuffer = null;
        }
    }
}