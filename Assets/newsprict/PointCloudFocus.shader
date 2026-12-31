Shader "Custom/PointCloudFocus"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Color", Color) = (0, 0.8, 1, 0.5) // 半透明青色
        _PointSize ("Point Size", Float) = 0.05
        
        // 放大镜参数
        _FocusCenter ("Focus Center", Vector) = (0,0,0,0)
        _ExpansionThreshold ("Expansion Threshold", Float) = 10.0
        _SqueezeFactor ("Squeeze Factor", Float) = 2.0
        _EnlargeFactor ("Enlarge Factor", Float) = 2.0
    }

    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        LOD 100
        Blend SrcAlpha OneMinusSrcAlpha // 开启半透明混合
        ZWrite Off // 关闭深度写入，适合密集点云

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0 // 需要 DX11/ComputeShader 支持

            #include "UnityCG.cginc"

            struct appdata
            {
                uint id : SV_VertexID; // 使用顶点ID来索引Buffer
            };

            struct v2f
            {
                float4 vertex : SV_POSITION;
                float4 color : COLOR;
                float size : PSIZE;
            };

            // 从 C# 传入的点云数据 Buffer
            StructuredBuffer<float3> _PointBuffer;

            float4 _Color;
            float _PointSize;
            
            // 交互参数
            float4 _FocusCenter;
            float _ExpansionThreshold;
            float _SqueezeFactor;
            float _EnlargeFactor;

            // 对应论文中的 tanh 变换逻辑 [cite: 1, 7]
            // Python: 1 - np.tanh(normalized_distances * squeezefactor)
            float GetScalingFactor(float distance)
            {
                float normalizedDist = saturate(distance / _ExpansionThreshold);
                float tanhValue = tanh(normalizedDist * _SqueezeFactor);
                return 1.0 + (_EnlargeFactor - 1.0) * (1.0 - tanhValue);
            }

            v2f vert (appdata v)
            {
                v2f o;
                
                // 1. 获取原始点位置
                float3 originalPos = _PointBuffer[v.id];

                // 2. 计算变换 (完全还原论文逻辑 Eq.4 和 Python 代码)
                float dist = distance(originalPos, _FocusCenter.xyz);
                float scalingFactor = GetScalingFactor(dist);

                // 论文公式 (4): p' = focusCenter + (p - focusCenter) * scalingFactor 
                // 这样点会以 FocusCenter 为中心向外推，形成放大镜效果
                float3 transformedPos = _FocusCenter.xyz + (originalPos - _FocusCenter.xyz) * scalingFactor;

                // 3. 转换到裁剪空间
                o.vertex = UnityObjectToClipPos(float4(transformedPos, 1.0));
                o.color = _Color;
                o.size = _PointSize; // 如果是 VR，这里可能需要根据距离调整大小
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                // 渲染简单的圆形点
                return i.color;
            }
            ENDCG
        }
    }
}