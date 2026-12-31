using UnityEngine;

public class TargetBall : MonoBehaviour
{
    private bool isHit = false;
    private Renderer _renderer;

    [Header("Settings")]
    // 给每个球一个ID，方便报告里显示 "目标: 1"
    public int targetID = 0;

    [Header("Material Settings (在此处拖拽材质球)")]
    [Tooltip("这里拖拽未被击中时的材质 (比如蓝色的 UI/Default 材质)")]
    public Material normalMaterial;

    [Tooltip("这里拖拽被击中后的材质 (比如黄色的 UI/Default 材质)")]
    public Material hitMaterial;

    void Start()
    {
        _renderer = GetComponent<Renderer>();

        // 确保一开始就应用正常状态的材质
        ResetBall();
    }

    public void OnHit()
    {
        if (!isHit)
        {
            isHit = true;

            // 如果你在 Inspector 里指定了击中材质，就使用它
            if (_renderer != null && hitMaterial != null)
            {
                _renderer.material = hitMaterial;
            }
            // 如果没指定材质，作为备选方案，还是尝试变个色（防止你忘了拖材质看不出效果）
            else if (_renderer != null)
            {
                _renderer.material.color = Color.yellow;
            }
        }
    }

    public void ResetBall()
    {
        isHit = false;

        // 恢复到正常状态的材质
        if (_renderer != null && normalMaterial != null)
        {
            _renderer.material = normalMaterial;
        }
        else if (_renderer != null)
        {
            _renderer.material.color = Color.cyan; // 备选方案
        }
    }

    public bool IsAlreadyHit()
    {
        return isHit;
    }
}