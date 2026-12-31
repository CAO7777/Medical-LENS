Shader "Custom/SolidVolumeSlice"
{
    Properties
    {
        [Header(Visuals)]
        _Color ("Base Color", Color) = (0.2, 1.0, 0.2, 1.0) // 默认绿色，方便调试
        _SpecColor ("Specular Color", Color) = (1.0, 1.0, 1.0, 1.0)
        _Gloss ("Smoothness", Range(1.0, 100.0)) = 30.0
        
        [Header(Geometry)]
        _SphereRadius ("Base Radius", Range(0.01, 1.0)) = 0.1
        
        [Header(Lighting Control)]
        _LightDir ("Light Direction", Vector) = (0.5, 1.0, -0.5, 0.0)
        _Ambient ("Ambient", Range(0.0, 1.0)) = 0.3
        _ShadowStrength ("Shadow Strength", Range(0.0, 1.0)) = 0.5 
        
        // --- 切片参数 (虽然这个测试版不用它，但保留以免C#报错) ---
        _SlicePos ("Slice Plane Position", Vector) = (0,0,0,0)
        _SliceNormal ("Slice Plane Normal", Vector) = (0,0,1,0) 
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    struct Particle { 
        float3 pos; 
        float3 normal; 
    };
    StructuredBuffer<Particle> particles;

    float4 _Color, _SpecColor, _LightDir;
    float _Ambient, _Gloss, _SphereRadius;
    float _ShadowStrength;
    
    float3 _SlicePos;
    float3 _SliceNormal;

    struct v2g { 
        float4 pos : TEXCOORD5; 
        float3 col : COLOR; 
        float distToCam : TEXCOORD1; 
        float3 worldPos : TEXCOORD6; // 必须传递世界坐标
    };
    
    struct g2f { 
        float4 pos : SV_POSITION; 
        float3 worldPos : TEXCOORD0; 
        float3 centerPos : TEXCOORD1; 
        float3 col : COLOR; 
        float distToCam : TEXCOORD3;
    };

    v2g vert(uint id : SV_VertexID) {
        v2g o; 
        Particle p = particles[id];
        
        // 1. 获取世界坐标
        float3 worldPos = mul(unity_ObjectToWorld, float4(p.pos, 1.0)).xyz;

        o.pos = float4(p.pos, 1.0); 
        o.worldPos = worldPos; 
        o.col = _Color.rgb; 
        o.distToCam = length(_WorldSpaceCameraPos - worldPos);
        return o;
    }

    [maxvertexcount(4)]
    void geom(point v2g input[1], inout TriangleStream<g2f> outStream) {
        float3 centerWorld = input[0].worldPos; 
        
        // --- 注意：在这个暴力测试版里，我们不在 Geometry Shader 里做剔除 ---
        // --- 我们要把所有点都发给 Fragment Shader，让那里做最终决断 ---

        float r = _SphereRadius; 

        // 构建广告牌 (Billboard)
        float3 look = normalize(_WorldSpaceCameraPos - centerWorld);
        float3 right = normalize(cross(float3(0,1,0), look));
        float3 up = normalize(cross(look, right));
        
        g2f o; 
        o.col = input[0].col; 
        o.centerPos = centerWorld; 
        o.distToCam = input[0].distToCam;
        
        float3 v[4];
        v[0] = centerWorld - right * r - up * r; 
        v[1] = centerWorld + right * r - up * r;
        v[2] = centerWorld - right * r + up * r; 
        v[3] = centerWorld + right * r + up * r;
        
        for(int i=0; i<4; i++) {
            o.pos = mul(UNITY_MATRIX_VP, float4(v[i], 1.0)); 
            o.worldPos = v[i];
            outStream.Append(o);
        }
    }

    struct FragOutput { fixed4 color : SV_Target; float depth : SV_Depth; };

FragOutput frag_solid(g2f i) : SV_Target {
        
        // 【升级版暴力测试】
        // 不再跟 0 比，而是跟红球的 X 坐标比！
        // 这样您可以移动鼠标/键盘，把红球移过去“寻找”您的数据。
        if (i.worldPos.x > _SlicePos.x) discard; 
        
        // =========================================================

        // 下面是正常的渲染逻辑 (保持不变)
        float dist = length(i.worldPos - i.centerPos);
        if (dist > _SphereRadius) discard; 

        float z2 = sqrt(max(0, _SphereRadius*_SphereRadius - dist*dist));
        float3 N_sphere = normalize(i.worldPos - i.centerPos + normalize(_WorldSpaceCameraPos - i.worldPos) * (z2 / _SphereRadius));
        
        float3 L = normalize(_LightDir.xyz);
        float NdotL = dot(N_sphere, L);
        float finalDiff = lerp(NdotL * 0.2 + 0.8, NdotL * 0.5 + 0.5, _ShadowStrength);
        
        float3 viewDir = normalize(_WorldSpaceCameraPos - i.worldPos);
        float NdotV = saturate(dot(N_sphere, viewDir));
        float rim = pow(1.0 - NdotV, 3.0);
        
        float3 lighting = i.col * (finalDiff * 0.5 + _Ambient) + _Color.rgb * rim * 0.1;

        FragOutput o;
        o.color = float4(lighting, 1.0); 
        float4 clipPos = mul(UNITY_MATRIX_VP, float4(i.worldPos, 1.0));
        o.depth = clipPos.z / clipPos.w;
        return o;
    }
    ENDCG

    SubShader
    {
        Tags { "RenderType"="Opaque" "Queue"="Geometry" }
        LOD 100 Cull Off

        Pass {
            ZWrite On
            CGPROGRAM
            #pragma vertex vert
            #pragma geometry geom
            #pragma fragment frag_solid
            #pragma target 5.0
            ENDCG
        }
    }
}