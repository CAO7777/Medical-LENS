Shader "Custom/DensityVis"
{
    Properties
    {
        _Color ("Surface Color", Color) = (0.8, 0.8, 0.8, 1) // 表面颜色（灰色）
        _Threshold ("Iso Threshold", Range(0.001, 1.0)) = 0.1 // 密度阈值
        _DensityTex ("Density Texture", 3D) = "" {}
    }
    SubShader
    {
        // 改为不透明队列
        Tags { "Queue" = "Geometry" "RenderType" = "Opaque" }
        ZWrite On // 开启深度写入，让它像一个实体一样
        Cull Front // 依然剔除正面，从背面开始计算射线

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            struct appdata { float4 vertex : POSITION; };
            struct v2f 
            { 
                float4 pos : SV_POSITION; 
                float3 objPos : TEXCOORD0; // 物体空间坐标 (0~1)
            };

            sampler3D _DensityTex;
            float4 _Color;
            float _Threshold;
            // 3D纹理的纹素大小，用于计算梯度，假设是 128分辨率
            float3 _TexelSize; 

            // 简单的 AABB 盒相交检测
            float2 RayBoxIntersection(float3 rayOrigin, float3 rayDir, float3 boxMin, float3 boxMax) 
            {
                float3 t0 = (boxMin - rayOrigin) / rayDir;
                float3 t1 = (boxMax - rayOrigin) / rayDir;
                float3 tmin = min(t0, t1);
                float3 tmax = max(t0, t1);
                float dstA = max(max(tmin.x, tmin.y), tmin.z);
                float dstB = min(min(tmax.x, tmax.y), tmax.z);
                return float2(dstA, dstB);
            }

            // 计算法线（通过采样周围密度梯度）
            float3 CalculateNormal(float3 pos)
            {
                float delta = 0.01; // 采样偏移量
                float dx = tex3D(_DensityTex, pos + float3(delta, 0, 0)).r - tex3D(_DensityTex, pos - float3(delta, 0, 0)).r;
                float dy = tex3D(_DensityTex, pos + float3(0, delta, 0)).r - tex3D(_DensityTex, pos - float3(0, delta, 0)).r;
                float dz = tex3D(_DensityTex, pos + float3(0, 0, delta)).r - tex3D(_DensityTex, pos - float3(0, 0, delta)).r;
                // 梯度指向密度增加的方向，法线应该指向外面（密度减小的方向），所以取反
                return normalize(-float3(dx, dy, dz));
            }

            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                // 将 Unity 默认 Cube (-0.5 ~ 0.5) 映射到纹理坐标 (0 ~ 1)
                o.objPos = v.vertex.xyz + 0.5; 
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                // 1. 准备射线
                float3 rayOrigin = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1)).xyz + 0.5;
                float3 rayDir = normalize(i.objPos - rayOrigin);

                // 2. 计算射线在 0~1 盒子内的起点和终点
                float2 intersection = RayBoxIntersection(rayOrigin, rayDir, float3(0,0,0), float3(1,1,1));
                float rayStart = max(0, intersection.x);
                float rayEnd = intersection.y;

                if (rayEnd < rayStart) discard; // 没打中盒子

                // 3. Raymarching 循环 (寻找表面)
                int steps = 128; // 采样次数，越多越精确
                float stepSize = (rayEnd - rayStart) / steps;
                float3 currPos = rayOrigin + rayDir * rayStart;

                for (int j = 0; j < steps; j++)
                {
                    // 采样密度
                    float den = tex3D(_DensityTex, currPos).r;
                    
                    // --- 核心修改：撞到表面就停止 ---
                    if (den >= _Threshold)
                    {
                        // 找到了表面！计算法线和光照
                        float3 normal = CalculateNormal(currPos);
                        // 简单的漫反射光照，假设光从摄像机方向照过来
                        float3 lightDir = -rayDir;
                        float NdotL = max(0.2, dot(normal, lightDir)); // 0.2 是环境光，防止背面全黑

                        // 返回不透明的颜色
                        return float4(_Color.rgb * NdotL, 1.0);
                    }

                    currPos += rayDir * stepSize;
                }

                // 走完了全程都没碰到大于阈值的点，还是透明
                discard;
                return float4(0,0,0,0);
            }
            ENDCG
        }
    }
}