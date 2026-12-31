Shader "Custom/ThunderSnake_Context"
{
    Properties
    {
        [Header(Visuals)]
        _Color ("Color", Color) = (0.2, 0.8, 1.0, 0.5)
        _PointSize ("Point Size", Float) = 0.1
        _Intensity ("Brightness", Range(0.01, 2.0)) = 0.7
        
        [Header(Distortion)]
        _DistortionFactor ("Magnification Power", Float) = 2.0 
        
        [Header(Context Suppression)]
        // 定义“蛇”的基础粗细，用于计算遮挡范围。通常设为跟生成数据时的半径一致。
        _SnakeBaseRadius ("Snake Base Radius", Float) = 1.0
        // 抑制强度：1.0表示完全透明（看不见），0.0表示不抑制
        _SuppressionPower ("Suppression Power", Range(0.0, 1.0)) = 0.95
    }

    SubShader
    {
        // 保持点云常用的叠加混合模式
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        LOD 100
        Blend SrcAlpha One // 叠加混合，会让星星看起来发光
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
            float _SnakeBaseRadius;
            float _SuppressionPower;

            uniform float4 _CurvePoints[128]; 
            uniform int _CurvePointCount;

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 col : COLOR;
                float size : PSIZE;
            };

            // ========================================================
            // 基础几何函数
            // ========================================================
            
            // 计算点到线段的距离平方 (用于射线检测)
            float DistancePointSegmentSqr(float3 p, float3 a, float3 b) {
                float3 pa = p - a;
                float3 ba = b - a;
                float h = clamp(dot(pa, ba) / dot(ba, ba), 0.0, 1.0);
                float3 v = pa - ba * h;
                return dot(v, v);
            }

            // 查找最近的骨架段
            float3 GetClosestSegment(float3 p)
            {
                float minDst = 100000.0;
                float bestH = 0;
                float bestIdx = 0;

                for (int i = 0; i < _CurvePointCount - 1; i++)
                {
                    float3 a = _CurvePoints[i].xyz;
                    float3 b = _CurvePoints[i+1].xyz;
                    float3 pa = p - a; float3 ba = b - a;
                    float len2 = dot(ba, ba);
                    float h = 0;
                    if (len2 > 0.000001) h = clamp(dot(pa, ba) / len2, 0.0, 1.0);
                    float dist = length(pa - ba * h);
                    if (dist < minDst) { minDst = dist; bestH = h; bestIdx = (float)i; }
                }
                return float3(minDst, bestH, bestIdx);
            }

            float GetMagnifiedR(float r, float d) {
                return ((d + 1.0) * r) / (d * r + 1.0);
            }

            // ========================================================
            // 【核心逻辑 1】变形计算
            // 返回 float4: xyz=新位置, w=是否在蛇体内(0=外, 1=内)
            // ========================================================
            float4 ApplyAdaptiveSnake(float3 originalPos)
            {
                if (_CurvePointCount < 2) return float4(originalPos, 0);

                float3 info = GetClosestSegment(originalPos);
                float u = info.y;
                int idx = (int)info.z;

                // 获取当前段的半径
                float r1 = _CurvePoints[idx].w;
                float r2 = _CurvePoints[idx+1].w;
                // 如果你的 _CurvePoints.w 存的是半径，就用它；
                // 如果存的是其他数据，请在这里使用 _SnakeBaseRadius
                // 这里假设 .w 是这一段的粗细权重，或者直接使用 _SnakeBaseRadius
                float limitRadius = lerp(r1, r2, smoothstep(0.0, 1.0, u));
                if (limitRadius <= 0.001) limitRadius = _SnakeBaseRadius; // 回退保护

                float3 p1 = _CurvePoints[idx].xyz;
                float3 p2 = _CurvePoints[idx+1].xyz;
                float3 proj = lerp(p1, p2, u);
                
                float3 dir = originalPos - proj;
                float distReal = length(dir);
                if(distReal < 0.00001) dir = float3(0,1,0); else dir /= distReal;

                // 归一化距离
                float r_normalized = distReal / limitRadius;
                float finalDist = distReal;
                float isInside = 0.0;

                // === 变形逻辑 ===
                if (r_normalized < 1.0)
                {
                    // 【内部】：非线性放大
                    float r_new = GetMagnifiedR(r_normalized, _DistortionFactor);
                    finalDist = r_new * limitRadius;
                    isInside = 1.0; // 标记为内部点
                }
                else
                {
                    // 【外部】：线性推挤 (Context)
                    float r_edge_new = GetMagnifiedR(1.0, _DistortionFactor);
                    float shift = (r_edge_new - 1.0) * limitRadius;
                    float decay = exp(-(r_normalized - 1.0) * 2.0);
                    finalDist = distReal + shift * decay;
                    isInside = 0.0; // 标记为外部点
                }

                return float4(proj + dir * finalDist, isInside);
            }

            // ========================================================
            // 【核心逻辑 2】射线-圆柱 遮挡检测
            // ========================================================
            float CalculateTubeOcclusion(float3 particlePos) {
                if (_CurvePointCount < 2) return 0.0;

                // 1. 找到对应的骨架段
                float3 info = GetClosestSegment(particlePos);
                int idx = (int)info.z;
                float3 p1 = _CurvePoints[idx].xyz; 
                float3 p2 = _CurvePoints[idx+1].xyz;
                
                // 2. 确定“视线通道”的半径
                // 这个半径应该是：骨架基础半径 * 放大倍率
                // 也就是说，任何挡在这个放大后的圆柱体前面的点，都要变透明
                float r1 = _CurvePoints[idx].w;
                float r2 = _CurvePoints[idx+1].w;
                float currentBaseRadius = lerp(r1, r2, smoothstep(0.0,1.0,info.y));
                if(currentBaseRadius < 0.001) currentBaseRadius = _SnakeBaseRadius;

                // 视觉通道半径 (比实际放大稍微大一点点，保证边缘干净)
                float visualTubeRadius = currentBaseRadius * max(1.0, _DistortionFactor) * 1.05;

                // 3. 射线投影计算 (Ray-Segment Distance)
                float3 camPos = _WorldSpaceCameraPos;
                float3 rayDir = normalize(particlePos - camPos);
                
                float3 v1 = p1 - camPos;
                float3 v2 = p2 - camPos;
                
                // 投影到视线切平面
                float3 p1_proj = v1 - dot(v1, rayDir) * rayDir;
                float3 p2_proj = v2 - dot(v2, rayDir) * rayDir;
                
                // 计算原点到线段的距离
                float distSqr = DistancePointSegmentSqr(float3(0,0,0), p1_proj, p2_proj);
                float distFromAxis = sqrt(distSqr);

                // 4. 判定遮挡
                // 如果距离小于视觉通道半径，说明由于相机视角，这个点看起来就在蛇的“体内”
                // 无论它在蛇前还是蛇后，为了不干扰视觉，我们都降低它的 Alpha
                if (distFromAxis > visualTubeRadius) return 0.0;
                
                // 边缘柔和过渡
                return smoothstep(visualTubeRadius, visualTubeRadius * 0.8, distFromAxis);
            }

            v2f vert (uint id : SV_VertexID)
            {
                v2f o;
                float3 rawPos = particles[id].position;
                
                // 1. 计算变形位置
                float4 res = ApplyAdaptiveSnake(rawPos);
                float3 finalPos = res.xyz;
                float isInsideSnake = res.w; // 1.0 = 内部, 0.0 = 外部

                o.pos = UnityObjectToClipPos(float4(finalPos, 1.0));
                
                // 2. 基础颜色
                float4 finalColor = _Color;

                // 3. 上下文抑制逻辑 (Context Suppression)
                // 只有当点在“外部”(isInsideSnake < 0.5) 时，才计算是否挡住了视野
                if (isInsideSnake < 0.5)
                {
                    // 计算射线遮挡 (0~1, 1表示完全挡住)
                    // 注意：我们要用变形后的位置(finalPos)还是原始位置(rawPos)来算？
                    // 逻辑上：外部点虽然被轻微推挤了，但我们关心的是它“现在”是否挡住了视线。
                    // 所以用 finalPos 比较合理。
                    float occlusion = CalculateTubeOcclusion(finalPos);
                    
                    // 如果被遮挡，降低 Alpha
                    // _SuppressionPower 控制降低多少 (0.95 = 几乎看不见, 0.5 = 半透明)
                    finalColor.a *= (1.0 - occlusion * _SuppressionPower);
                }
                
                // 4. 计算点大小 (根据距离衰减)
                float viewDist = length(_WorldSpaceCameraPos - finalPos);
                o.size = _PointSize / (viewDist * 0.1 + 0.01);
                
                o.col = finalColor;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target 
            { 
                // 点云渲染通常不需要 discard，直接输出带 Alpha 的颜色
                // 叠加模式下，Alpha 越低，对屏幕的加成越少，看起来就越暗/消失
                return i.col * _Intensity; 
            }
            ENDCG
        }
    }
}