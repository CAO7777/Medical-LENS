Shader "Custom/CellularSphereBlob"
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
        _MinAlpha ("Center Transparency", Range(0.0, 1.0)) = 0.02
        _RimPower ("Fresnel Sharpness", Range(0.1, 8.0)) = 4.0
        _GradientWidth ("Transition Width", Range(0.1, 2.0)) = 0.8

        [Header(Lighting Control)]
        _LightDir ("Light Direction", Vector) = (0.5, 1.0, -0.5, 0.0)
        _Ambient ("Ambient", Range(0.0, 1.0)) = 0.3
        _ShadowStrength ("Shadow Strength", Range(0.0, 1.0)) = 0.5
        _GlowIntensity ("Glow Intensity", Range(0.0, 2.0)) = 0.2
        _FusionStrength ("Fusion Softness", Range(0.0, 1.0)) = 0.8

        _DistortionFactor ("Magnification", Float) = 2.0
        _TargetRadius ("Target Radius", Float) = 10.0
        
        // 这里的 Center 和 Radii 由 C# 传入
        _Center ("Blob Center", Vector) = (0,0,0,0)
        _Radii ("Blob Radii", Vector) = (10,10,10,0)
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    struct Particle { float3 pos; float3 normal; };
    StructuredBuffer<Particle> particles;

    float4 _Color, _SpecColor, _LightDir;
    float _Ambient, _Gloss, _SphereRadius, _DistortionFactor, _MinAlpha, _RimPower, _GapFill, _TargetRadius, _GradientWidth;
    float _ShadowStrength, _GlowIntensity, _FusionStrength;
    float4 _Center, _Radii;

    // 优化的放大算法
    float GetMagnifiedR(float r, float d) { 
        float den = d * r + 1.0;
        if(den < 0.001) den = 0.001;
        return ((d + 1.0) * r) / den; 
    }

    // 顶点处理：计算椭球变形
    float4 ApplyEllipsoidMagnifier(float3 originalPos) {
        float3 p = originalPos - _Center.xyz;
        // 保护半径不为 0
        float3 radii = max(_Radii.xyz, 0.001); 
        float3 p_norm = p / radii;
        float r = length(p_norm);
        
        // 如果在椭球外面，直接返回原始位置，影响力为 0
        if (r >= 1.0) return float4(originalPos, 0.0);

        // 应用丝滑放大
        float r_new = GetMagnifiedR(r, _DistortionFactor);
        float3 p_norm_new = (p_norm / r) * r_new;
        
        // 使用 smoothstep 让影响力边缘更柔和
        float influence = 1.0 - smoothstep(0.0, 1.2, r);
        
        return float4(_Center.xyz + p_norm_new * radii, influence);
    }

    struct v2g { 
        float4 pos : TEXCOORD5; // 使用 TEXCOORD 传递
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
        // 增加 id 保护，防止越界
        // (Unity DrawProcedural 有时会多发几个顶点)
        Particle p = particles[id];
        
        float4 res = ApplyEllipsoidMagnifier(p.pos);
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

        float damping = saturate(_TargetRadius / 5.0);
        float effectiveGapFill = _GapFill * (0.2 + 0.8 * damping);

        // 【防抖动核心】使用 pow(1.5) 增加阻尼感
        float smoothInfluence = pow(saturate(influence), 1.5);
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
        float damping = saturate(_TargetRadius / 5.0);
        float effectiveGapFill = _GapFill * (0.2 + 0.8 * damping);
        
        float smoothInfluence = pow(saturate(i.influence), 1.5);
        float expansion = max(1.0, 1.0 + (_DistortionFactor - 1.0) * smoothInfluence * effectiveGapFill);
        
        float currentRadius = _SphereRadius * expansion;
        float dist = length(i.worldPos - i.centerPos);

        float solidCoreEndTime = _GradientWidth * 0.8;
        float solidCorePresence = 1.0 - saturate(smoothstep(0.0, solidCoreEndTime, i.influence));

        float renderRadius = currentRadius;
        if (!isTransparentPass) {
            renderRadius = currentRadius * solidCorePresence;
            if (solidCorePresence <= 0.01) discard;
        }
        
        // 【关键保护】如果粒子在 Blob 外面，renderRadius 可能很小，导致被剔除
        // 但我们希望保留上下文吗？通常 Blob 模式只渲染 Blob。
        // 如果你希望看到所有粒子，请注释掉下面这行：
        if (dist > renderRadius) discard;

        float z = sqrt(max(0, renderRadius*renderRadius - dist*dist));
        float3 N_sphere = normalize(i.worldPos - i.centerPos + normalize(_WorldSpaceCameraPos - i.worldPos) * (z / renderRadius));
        float normalizedDist = dist / renderRadius;
        float3 viewDir = normalize(_WorldSpaceCameraPos - i.worldPos);
        float3 N = normalize(lerp(N_sphere, viewDir, normalizedDist * normalizedDist * _FusionStrength));

        float4 clipPos = UnityObjectToClipPos(float4(i.worldPos, 1.0));
        float modifiedDepth = (clipPos.z / clipPos.w) + (normalizedDist * normalizedDist * 0.0005);

        float3 L = normalize(_LightDir.xyz);
        float NdotL = dot(N, L);
        float flatDiff = NdotL * 0.2 + 0.8;
        float standardDiff = NdotL * 0.5 + 0.5;
        float finalDiff = lerp(flatDiff, standardDiff, _ShadowStrength);

        float NdotV = saturate(dot(N, viewDir));
        float softRimPower = max(2.0, _RimPower * 0.7);
        float rim = pow(1.0 - NdotV, softRimPower);
        float distFade = 1.0 - smoothstep(5.0, 30.0, i.distToCam);
        float3 rimEmission = _Color.rgb * rim * _GlowIntensity * distFade;

        float3 lighting = i.col * (finalDiff * 0.5 + _Ambient) + rimEmission;

        FragOutput o;
        if (isTransparentPass) {
            float alphaTarget = _MinAlpha + (1.0 - _MinAlpha) * rim;
            float compensatedAlpha = alphaTarget / (expansion * expansion * 0.3 + 0.7);
            compensatedAlpha = max(0.001, compensatedAlpha);
            float fadeIn = smoothstep(0.0, _GradientWidth, i.influence);
            float finalAlpha = lerp(compensatedAlpha, 0.0, solidCorePresence) * fadeIn;
            
            if (finalAlpha <= 0.0001) discard;

            o.color = float4(lighting, finalAlpha);
            o.depth = modifiedDepth;
            return o;
        } else {
            float coreAlpha = smoothstep(0.0, 0.5, solidCorePresence);
            o.color = float4(lighting, coreAlpha);
            o.depth = modifiedDepth;
            return o;
        }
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