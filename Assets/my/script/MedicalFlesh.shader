Shader "Custom/MedicalFlesh"
{
    Properties
    {
        _Color ("Flesh Color", Color) = (0.6, 0.1, 0.1, 1.0) // 深红肉色
        _RimColor ("Rim Color", Color) = (1.0, 0.5, 0.4, 1.0) // 边缘粉白光
        _RimPower ("Rim Power", Range(0.5, 8.0)) = 2.0 
        _PointSize ("Point Size", Float) = 0.1 // 基础点大小
        _Intensity ("Brightness", Range(0.0, 5.0)) = 1.5
        
        // --- 必须保留的参数 (为了兼容你的C#脚本) ---
        _DistortionFactor ("Magnification", Float) = 2.0 
    }

    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        LOD 100
        // 核心混合模式：让点看起来像半透明的烟雾，而不是发光的霓虹灯
        Blend SrcAlpha OneMinusSrcAlpha 
        ZWrite Off 
        Cull Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 5.0
            #include "UnityCG.cginc"

            struct Particle { float3 position; };
            StructuredBuffer<Particle> particles;

            float4 _Color;
            float4 _RimColor;
            float _RimPower;
            float _PointSize;
            float _DistortionFactor;
            float _Intensity;

            // --- 骨架数据 (保持接口兼容) ---
            uniform float4 _CurvePoints[128]; 
            uniform int _CurvePointCount;

            // 占位函数：暂时不加畸变，确保先看到漂亮的颜色
            // 等你确定效果好，再把之前的 ApplyAdaptiveSnake 逻辑拷回来
            float3 ApplyAdaptiveSnake(float3 p) { return p; } 

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 col : COLOR;
                float size : PSIZE;
                float3 worldPos : TEXCOORD0;
            };

            v2f vert (uint id : SV_VertexID)
            {
                v2f o;
                float3 rawPos = particles[id].position;
                
                // 目前先不应用畸变，只看原始数据
                float3 finalPos = ApplyAdaptiveSnake(rawPos); 

                o.pos = UnityObjectToClipPos(float4(finalPos, 1.0));
                o.worldPos = mul(unity_ObjectToWorld, float4(finalPos, 1.0)).xyz;

                float viewDist = length(_WorldSpaceCameraPos - finalPos);
                
                // 距离自适应大小：越远点越大一点，防止远处看不清
                // 越近点越小，防止糊脸
                o.size = _PointSize * (10.0 / (viewDist + 0.1)); 

                o.col = _Color;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                // 计算边缘光 (Rim Light) 模拟 X-Ray 体积感
                float3 viewDir = normalize(_WorldSpaceCameraPos - i.worldPos);
                // 这里用简单的 Up 向量模拟法线，或者假设点是球体
                // 为了简单且效果好，我们让颜色随透明度变化
                
                float4 finalCol = i.col;
                
                // 核心魔法：把透明度设得非常低，利用 100万个点叠加产生体积感
                finalCol.a = 0.02; // 极低透明度！
                
                // 亮度增强
                finalCol.rgb *= _Intensity;

                return finalCol;
            }
            ENDCG
        }
    }
}