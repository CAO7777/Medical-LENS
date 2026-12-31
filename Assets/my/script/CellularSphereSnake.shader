Shader "Custom/CellularSphereSnake_Fixed"
{
    Properties
    {
        [Header(Visuals)]
        _Color ("Blood Color", Color) = (0.8, 0.1, 0.1, 1.0)
        _SpecColor ("Specular Color", Color) = (1.0, 0.9, 0.9, 1.0)
        _Gloss ("Smoothness", Range(1.0, 100.0)) = 30.0
        
        [Header(Geometry)]
        _SphereRadius ("Base Radius", Range(0.01, 1.0)) = 0.1
        _GapFill ("Gap Fill Strength", Range(0.0, 2.0)) = 1.0
        
        [Header(Transparency Gradient)]
        _MinAlpha ("Center Transparency", Range(0.0, 1.0)) = 0.05 
        _RimPower ("Fresnel Sharpness", Range(0.1, 8.0)) = 4.0      
        _GradientWidth ("Transition Width", Range(0.1, 2.0)) = 0.8 
        
        // 默认极低透明度 0.005
        _GhostAlpha ("Ghost Base Alpha", Range(0.0, 0.5)) = 0.005

        [Header(Lighting Control)]
        _LightDir ("Light Direction", Vector) = (0.5, 1.0, -0.5, 0.0)
        _Ambient ("Ambient", Range(0.0, 1.0)) = 0.3
        _ShadowStrength ("Shadow Strength", Range(0.0, 1.0)) = 0.5 
        _GlowIntensity ("Glow Intensity", Range(0.0, 2.0)) = 0.2
        _FusionStrength ("Fusion Softness", Range(0.0, 1.0)) = 0.8

        _DistortionFactor ("Magnification", Float) = 2.0
        _TargetRadius ("Target Radius", Float) = 10.0
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    struct Particle { 
        float3 pos; 
        float3 normal; 
    };
    StructuredBuffer<Particle> particles;

    float4 _Color, _SpecColor, _LightDir;
    float _Ambient, _Gloss, _SphereRadius, _DistortionFactor, _MinAlpha, _RimPower, _GapFill, _TargetRadius, _GradientWidth;
    float _ShadowStrength, _GlowIntensity, _FusionStrength;
    float _GhostAlpha;

    uniform float4 _CurvePoints[16];///////////////////////////////////////////////总球数15
    uniform int _CurvePointCount;

    // ========================================================
    // 基础数学函数
    // ========================================================
    float smin(float a, float b, float k) {
        float h = clamp(0.5 + 0.5 * (b - a) / k, 0.0, 1.0);
        return lerp(b, a, h) - k * h * (1.0 - h);
    }

    float GetMagnifiedR(float r, float d) { 
        float den = d * r + 1.0;
        if(den < 0.001) den = 0.001;
        return ((d + 1.0) * r) / den; 
    }

    float DistancePointSegmentSqr(float3 p, float3 a, float3 b) {
        float3 pa = p - a;
        float3 ba = b - a;
        float h = clamp(dot(pa, ba) / dot(ba, ba), 0.0, 1.0);
        float3 v = pa - ba * h;
        return dot(v, v);
    }

    float3 GetClosestSegment(float3 p) {
        float minDst = 1e8; 
        float bestH = 0; 
        float bestIdx = 0;
        
        [loop]
        for (int i = 0; i < 15; i++) {////////////////////////////15总球数减一
            if (i >= _CurvePointCount - 1) break;

            float3 a = _CurvePoints[i].xyz; 
            float3 b = _CurvePoints[i+1].xyz;
            float3 pa = p - a; 
            float3 ba = b - a;
            float len2 = dot(ba, ba);
            
            float h = 0;
            if (len2 > 1e-6) h = clamp(dot(pa, ba) / len2, 0.0, 1.0);
            
            float dist = length(pa - ba * h);
            
            if (dist < minDst) {
                minDst = smin(minDst, dist, 0.2); 
                bestH = h;
                bestIdx = (float)i;
            } else {
                minDst = smin(minDst, dist, 0.2);
            }
        }
        return float3(minDst, bestH, bestIdx);
    }

    // ========================================================
    // 射线遮挡检测
    // ========================================================
// ========================================================
    // 【重写】射线遮挡检测 - 逻辑与视觉解耦版
    // ========================================================
    float CalculateRayOcclusion(float3 particlePos) {
        if (_CurvePointCount < 2) return 0.0;

        float maxOcclusion = 0.0;
        float3 camPos = _WorldSpaceCameraPos;
        float3 rayDir = normalize(particlePos - camPos);
        int stride = 2; 

        [loop] 
        for (int i = 0; i < _CurvePointCount - 1; i += stride) {
            
            int nextIdx = min(i + stride, _CurvePointCount - 1);
            float3 p1 = _CurvePoints[i].xyz; 
            float3 p2 = _CurvePoints[nextIdx].xyz; 

            // --- 快速剔除 ---
            float3 v1 = p1 - camPos;
            float proj1 = dot(v1, rayDir);
            if (proj1 < 0) continue; 
            
            // --- 关键修改开始 ---
            
            float r1 = _CurvePoints[i].w;
            float r2 = _CurvePoints[nextIdx].w;
            float avgRadius = (r1 + r2) * 0.5;

            // 【修正前】：错误的逻辑，遮挡范围随着视觉放大而变大
            // float ghostRadius = avgRadius * max(1.0, _DistortionFactor); 
            
            // 【修正后】：正确的逻辑，遮挡范围只由密度场（骨骼半径）决定
            // 这里我用 _TargetRadius 作为一个额外的“固定安全边距” (Margin)，
            // 而不是作为乘数。如果你希望 _TargetRadius 是绝对半径，可以直接用它。
            // 但通常骨骼半径(avgRadius)就是密度场的定义，加一点点 _SphereRadius 防止穿模即可。
            
            // 方案 A：严格遵守密度场 (建议)
            // 遮挡半径 = 骨骼半径 + 粒子自身半径 (防止边缘闪烁)
            float ghostRadius = avgRadius + _SphereRadius; 

            // 方案 B：如果你希望 TargetRadius 控制额外的“气场”范围
            // 注意：你的 _TargetRadius 默认值是 10.0，如果用这个方案请确保在这个属性里填入很小的值（比如 0.2）
            // float ghostRadius = avgRadius + _TargetRadius; 

            float detectionThreshold = ghostRadius; 

            // --- 关键修改结束 ---

            float3 v2 = p2 - camPos;
            float3 p1_proj = v1 - dot(v1, rayDir) * rayDir;
            float3 p2_proj = v2 - dot(v2, rayDir) * rayDir;
            
            float distSqr = DistancePointSegmentSqr(float3(0,0,0), p1_proj, p2_proj);
            
            if (distSqr < detectionThreshold * detectionThreshold) {
                float distFromAxis = sqrt(distSqr);
                // 使得遮挡边缘稍微柔和一点
                float occlusion = smoothstep(detectionThreshold, detectionThreshold * 0.5, distFromAxis);
                
                maxOcclusion = max(maxOcclusion, occlusion);
                if (maxOcclusion > 0.95) break;
            }
        }
        
        return maxOcclusion;
    }

    // ========================================================
    // 变形函数
    // ========================================================
    float4 ApplyAdaptiveSnake(float3 originalPos) {
        if (_CurvePointCount < 2) return float4(originalPos, 0);
        float3 info = GetClosestSegment(originalPos);
        float distReal = info.x; float u = info.y; int idx = (int)info.z;
        float r1 = _CurvePoints[idx].w; float r2 = _CurvePoints[idx+1].w;
        float u_smooth = smoothstep(0.0, 1.0, u);
        float limitRadius = lerp(r1, r2, u_smooth);
        limitRadius = max(0.001, limitRadius);
        float3 p1 = _CurvePoints[idx].xyz; float3 p2 = _CurvePoints[idx+1].xyz;
        float3 proj = lerp(p1, p2, u); float3 dir = originalPos - proj;
        float currentDist = length(dir);
        if(currentDist > 1e-6) dir /= currentDist; else dir = float3(0,1,0);
        float r_norm = distReal / limitRadius;
        float finalDist = distReal;
        float effDistortion = max(0.1, _DistortionFactor);
        if (r_norm < 1.0) {
            float r_new = GetMagnifiedR(r_norm, effDistortion);
            finalDist = r_new * limitRadius;
        } else {
            float shift = (GetMagnifiedR(1.0, effDistortion) - 1.0) * limitRadius;
            float decay = exp(-(r_norm - 1.0) * 3.0); 
            finalDist = distReal + shift * decay;
        }
        float influence = 1.0 - smoothstep(0.0, 1.5, r_norm);
        return float4(proj + dir * finalDist, influence);
    }

    // ========================================================
    // 渲染管线
    // ========================================================
    struct v2g { 
        float4 pos : TEXCOORD5; 
        float3 col : COLOR; 
        float influence : TEXCOORD0; 
        float distToCam : TEXCOORD1; 
    };
    
    struct g2f { 
        float4 pos : SV_POSITION; 
        float3 worldPos : TEXCOORD0; 
        float3 centerPos : TEXCOORD1; 
        float3 col : COLOR; 
        float influence : TEXCOORD2; 
        float distToCam : TEXCOORD3;
        float4 screenPos : TEXCOORD4;
    };

    v2g vert(uint id : SV_VertexID) {
        v2g o; 
        Particle p = particles[id];
        float4 res = ApplyAdaptiveSnake(p.pos);
        o.pos = float4(res.xyz, 1.0); 
        o.col = _Color.rgb; 
        o.influence = res.w;
        o.distToCam = length(_WorldSpaceCameraPos - p.pos);
        return o;
    }

    [maxvertexcount(4)]
    void geom(point v2g input[1], inout TriangleStream<g2f> outStream) {
        float3 center = input[0].pos.xyz; 
        float influence = input[0].influence;
        float distToCam = input[0].distToCam;
        float r = _SphereRadius;

        float smoothInfluence = pow(saturate(influence), 1.5);
        float damping = saturate(_TargetRadius / 5.0); 
        float effectiveGapFill = _GapFill * (0.2 + 0.8 * damping);
        float scaleFactor = max(1.0, 1.0 + (_DistortionFactor - 1.0) * smoothInfluence * effectiveGapFill);
        r *= scaleFactor;

        float3 look = normalize(_WorldSpaceCameraPos - center);
        float3 right = normalize(cross(float3(0,1,0), look));
        float3 up = normalize(cross(look, right));
        
        g2f o; 
        o.col = input[0].col; 
        o.centerPos = center; 
        o.influence = influence; 
        o.distToCam = distToCam;
        
        float3 v[4];
        v[0] = center - right * r - up * r; v[1] = center + right * r - up * r;
        v[2] = center - right * r + up * r; v[3] = center + right * r + up * r;
        
        for(int i=0; i<4; i++) {
            o.pos = UnityObjectToClipPos(float4(v[i], 1.0)); 
            o.worldPos = v[i];
            o.screenPos = ComputeScreenPos(o.pos);
            outStream.Append(o);
        }
    }

    struct FragOutput { fixed4 color : SV_Target; float depth : SV_Depth; };

FragOutput frag_logic(g2f i, bool isTransparentPass) {
        // --- 几何与光照计算 ---
        float damping = saturate(_TargetRadius / 5.0);
        float effectiveGapFill = _GapFill * (0.2 + 0.8 * damping);
        float smoothInfluence = pow(saturate(i.influence), 1.5);
        float expansion = max(1.0, 1.0 + (_DistortionFactor - 1.0) * smoothInfluence * effectiveGapFill);
        
        float currentRadius = _SphereRadius * expansion;
        float dist = length(i.worldPos - i.centerPos);
        
        // 稍微提前一点结束实体核心
        float solidCoreEndTime = _GradientWidth * 0.7; 
        float solidCorePresence = 1.0 - saturate(smoothstep(0.0, solidCoreEndTime, i.influence));
        
        // =========================================================
        // 遮挡检测 (保持之前的逻辑，范围稍微给大点以防万一)
        // =========================================================
        float occlusion = 0.0;
        if (i.influence < 0.3) { 
            occlusion = CalculateRayOcclusion(i.centerPos);
        }

        // =========================================================
        // 【关键修复】: 软化遮挡带来的实体消失
        // =========================================================
        // 之前的逻辑是: if (occlusion > 0.01) discard; -> 这是导致断层的罪魁祸首
        
        // 现在的逻辑: 定义一个“遮挡侵蚀因子”。
        // 当 occlusion 从 0 增加到 0.2 时，实体球会慢慢缩小直至消失。
        // 0.2 是一个缓冲带，保证实体球不会突然没有。
        float occlusionErosion = 1.0 - smoothstep(0.0, 0.2, occlusion);
        
        // 将这个侵蚀因子应用到实体存在感上
        float finalSolidPresence = solidCorePresence * occlusionErosion;

        // =========================================================
        // Pass A: 实心 (Solid)
        // =========================================================
        if (!isTransparentPass) {
            // 只有当实体被侵蚀得非常非常小的时候，才丢弃
            if (finalSolidPresence <= 0.01) discard; 

            // 用 finalSolidPresence 来控制半径，实现“被遮挡时慢慢缩小”的效果
            float renderRadius = currentRadius * finalSolidPresence;
            
            // 【圆形切割】
            if (dist > renderRadius) discard; 
        } 
        
        // =========================================================
        // Pass B: 透明 (Transparent)
        // =========================================================
        if (isTransparentPass) {
            // 【圆形切割】始终基于最大膨胀半径
            if (dist > currentRadius) discard;

            float z = sqrt(max(0, currentRadius*currentRadius - dist*dist));
            float3 N_sphere = normalize(i.worldPos - i.centerPos + normalize(_WorldSpaceCameraPos - i.worldPos) * (z / currentRadius));
            float normalizedDist = dist / currentRadius;
            float3 viewDir = normalize(_WorldSpaceCameraPos - i.worldPos);
            float3 N = normalize(lerp(N_sphere, viewDir, normalizedDist * normalizedDist * _FusionStrength));
            float NdotV = saturate(dot(N, viewDir));
            float rim = pow(1.0 - NdotV, max(2.0, _RimPower * 0.7));
            
            float alphaTarget = _MinAlpha + (1.0 - _MinAlpha) * rim;
            float compensatedAlpha = alphaTarget / (expansion * expansion * 0.3 + 0.7);
            float fadeIn = smoothstep(0.0, _GradientWidth, i.influence);
            
            float finalAlpha = 0;

            // 这里逻辑稍微调整：
            // 如果有遮挡，显示幽灵态；
            // 如果没遮挡，显示正常的蛇身渐变态。
            // 使用 occlusion 作为混合因子，保证过渡平滑。
            
            float ghostAlpha = (_GhostAlpha + rim * 0.1) * occlusion; // 幽灵态越遮挡越明显
            float bodyAlpha = lerp(compensatedAlpha, 0.0, solidCorePresence * 0.8) * fadeIn;
            
            // 如果没有遮挡(occlusion=0)，完全显示 bodyAlpha
            // 如果完全遮挡(occlusion=1)，完全显示 ghostAlpha
            // 中间状态混合，填补断层
            finalAlpha = max(ghostAlpha, bodyAlpha * occlusionErosion);

            if (finalAlpha <= 0.0001) discard;
            
            float3 L = normalize(_LightDir.xyz);
            float NdotL = dot(N, L);
            float finalDiff = lerp(NdotL * 0.2 + 0.8, NdotL * 0.5 + 0.5, _ShadowStrength);
            float distFade = 1.0 - smoothstep(5.0, 30.0, i.distToCam);
            float3 rimEmission = _Color.rgb * rim * _GlowIntensity * distFade;
            float3 lighting = i.col * (finalDiff * 0.5 + _Ambient) + rimEmission;

            FragOutput o;
            o.color = float4(lighting, finalAlpha);
            float4 clipPos = UnityObjectToClipPos(float4(i.worldPos, 1.0));
            o.depth = clipPos.z / clipPos.w;
            return o;
        }

        // --- Solid Pass 结尾补全 (渲染实体球) ---
        // 注意：这里要用侵蚀后的半径 finalSolidPresence
        float renderRadius = currentRadius * finalSolidPresence;
        
        float z2 = sqrt(max(0, renderRadius*renderRadius - dist*dist));
        float3 N_sphere2 = normalize(i.worldPos - i.centerPos + normalize(_WorldSpaceCameraPos - i.worldPos) * (z2 / renderRadius));
        float normalizedDist2 = dist / renderRadius;
        float3 viewDir2 = normalize(_WorldSpaceCameraPos - i.worldPos);
        float3 N2 = normalize(lerp(N_sphere2, viewDir2, normalizedDist2 * normalizedDist2 * _FusionStrength));
        float3 L2 = normalize(_LightDir.xyz);
        float NdotL2 = dot(N2, L2);
        float finalDiff2 = lerp(NdotL2 * 0.2 + 0.8, NdotL2 * 0.5 + 0.5, _ShadowStrength);
        float NdotV2 = saturate(dot(N2, viewDir2));
        float rim2 = pow(1.0 - NdotV2, max(2.0, _RimPower * 0.7));
        float distFade2 = 1.0 - smoothstep(5.0, 30.0, i.distToCam);
        float3 rimEmission2 = _Color.rgb * rim2 * _GlowIntensity * distFade2;
        float3 lighting2 = i.col * (finalDiff2 * 0.5 + _Ambient) + rimEmission2;

        float coreAlpha = smoothstep(0.0, 0.5, finalSolidPresence); 
        FragOutput o;
        o.color = float4(lighting2, coreAlpha);
        float4 clipPos = UnityObjectToClipPos(float4(i.worldPos, 1.0));
        o.depth = clipPos.z / clipPos.w;
        return o;
    }
    ENDCG

    SubShader
    {
        Tags { "RenderType"="Transparent" "Queue"="Transparent" }
        LOD 100 Cull Off

        Pass {
            ZWrite On
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma geometry geom
            #pragma fragment frag_solid
            #pragma target 5.0
            FragOutput frag_solid(g2f i) : SV_Target { return frag_logic(i, false); }
            ENDCG
        }

        Pass {
            ZWrite Off
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma geometry geom
            #pragma fragment frag_trans
            #pragma target 5.0
            FragOutput frag_trans(g2f i) : SV_Target { return frag_logic(i, true); }
            ENDCG
        }
    }
}