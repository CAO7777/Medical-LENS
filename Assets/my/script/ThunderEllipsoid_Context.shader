Shader "Custom/ThunderEllipsoid_Context"
{
    Properties
    {
        [Header(Visuals)]
        _Color ("Color", Color) = (0.2, 0.8, 1.0, 0.5)
        _PointSize ("Point Size", Float) = 0.1
        _Intensity ("Brightness", Range(0.01, 1.0)) = 0.7

        [Header(Distortion)]
        _DistortionFactor ("Magnification Power", Float) = 2.0 

        [Header(Ellipsoid Geometry)]
        _Center ("Center", Vector) = (0,0,0,0)
        _Radii ("Radii (Extents)", Vector) = (10, 10, 10, 0)

        [Header(Context Suppression)]
        // 抑制强度：0.0 = 无效果，1.0 = 完全透明
        _SuppressionPower ("Suppression Power", Range(0.0, 1.0)) = 0.8
    }

    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        LOD 100
        Blend SrcAlpha One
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
            float _PointSize;
            float _DistortionFactor; 
            float _Intensity;
            
            float4 _Center;
            float4 _Radii;
            float _SuppressionPower;

            // Sarkar-Brown 放大函数
            float GetMagnifiedR(float r, float d)
            {
                return ((d + 1.0) * r) / (d * r + 1.0);
            }

            // ========================================================
            // 【核心逻辑 1】变形计算
            // 返回: xyz=新位置, w=是否在椭球体内(0=外, 1=内)
            // ========================================================
            float4 ApplyEllipsoidMagnifier(float3 originalPos)
            {
                // 1. 计算相对位置
                float3 p = originalPos - _Center.xyz;

                // 2. 归一化空间 (把椭圆压扁成单位球)
                float3 radii = max(_Radii.xyz, 0.001);
                float3 p_norm = p / radii;

                // 3. 计算在归一化空间中的距离 (0~1 表示在内部)
                float r = length(p_norm);

                // 4. 如果在椭圆外
                if (r >= 1.0) {
                    // 返回原始位置，并标记 w=0 (外部)
                    return float4(originalPos, 0.0);
                }

                // 5. 应用放大 (Sarkar-Brown)
                float r_new = GetMagnifiedR(r, _DistortionFactor);

                // 6. 计算新的归一化位置
                float3 p_norm_new = (p_norm / r) * r_new;

                // 7. 还原回世界空间，并标记 w=1 (内部)
                float3 finalPos = _Center.xyz + p_norm_new * radii;
                return float4(finalPos, 1.0);
            }

            // ========================================================
            // 【核心逻辑 2】射线-椭球体 遮挡检测
            // ========================================================
            float CalculateEllipsoidOcclusion(float3 particlePos)
            {
                // 这里的思路是：把整个世界缩放，让椭球体变成一个半径为1的球 (Unit Sphere)
                // 然后我们只需要检测“射线是否穿过这个单位球”
                
                float3 radii = max(_Radii.xyz, 0.001);

                // 1. 将 相机 和 粒子位置 都变换到“单位球空间”
                // 原点变为 (0,0,0)
                float3 relCamPos = (_WorldSpaceCameraPos - _Center.xyz) / radii;
                float3 relPartPos = (particlePos - _Center.xyz) / radii;

                // 2. 构建射线
                // 射线起点：relCamPos
                // 射线方向：指向粒子
                float3 rayDir = normalize(relPartPos - relCamPos);

                // 3. 计算原点(0,0,0)到射线的垂直距离
                // 投影向量公式: Proj = V - dot(V, N) * N
                // 这里 V 是从相机指向原点的向量 = -relCamPos
                float3 vecToCenter = -relCamPos;
                float t = dot(vecToCenter, rayDir); // 投影长度

                // 如果 t < 0，说明球在相机背后，不应该产生遮挡 (虽然后视镜里可能看到，但通常点云只看前方)
                // if (t < 0) return 0.0; 

                // 最近点
                float3 closestPointOnRay = relCamPos + rayDir * t;
                
                // 距离平方
                float distSqr = dot(closestPointOnRay, closestPointOnRay);
                float distFromCenter = sqrt(distSqr);

                // 4. 判定遮挡
                // 在这个空间里，椭球体的半径就是 1.0
                // 为了视觉效果好，我们可以稍微把遮挡范围弄大一点点 (1.05)，防止边缘太硬
                float occlusionRadius = 1.0; 

                if (distFromCenter > occlusionRadius) return 0.0;

                // 边缘羽化 (0.8 ~ 1.0 之间过渡)
                return smoothstep(occlusionRadius, occlusionRadius * 0.8, distFromCenter);
            }

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 col : COLOR;
                float size : PSIZE;
            };

            v2f vert (uint id : SV_VertexID)
            {
                v2f o;
                float3 rawPos = particles[id].position;
                
                // 1. 计算变形
                float4 res = ApplyEllipsoidMagnifier(rawPos);
                float3 finalPos = res.xyz;
                float isInside = res.w;

                o.pos = UnityObjectToClipPos(float4(finalPos, 1.0));
                
                float4 finalColor = _Color;

                // 2. 上下文抑制逻辑
                // 只有当点在“外部”时，才检测它是否挡住了椭球体
                if (isInside < 0.5)
                {
                    // 注意：这里传入 finalPos (即 rawPos，因为外部点没动)
                    float occlusion = CalculateEllipsoidOcclusion(finalPos);
                    
                    // 叠加混合模式下，降低 Alpha 就能变暗/消失
                    finalColor.a *= (1.0 - occlusion * _SuppressionPower);
                }

                o.col = finalColor;

                float viewDist = length(_WorldSpaceCameraPos - finalPos);
                o.size = _PointSize / (viewDist * 0.1 + 0.01);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target { return i.col * _Intensity; }
            ENDCG
        }
    }
}