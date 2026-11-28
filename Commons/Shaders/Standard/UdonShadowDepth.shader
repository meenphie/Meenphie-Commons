// Replacement shader of ShadowAtlasCaster: writes linear depth, normalized over [near, far] of the shadow camera.
// near/far come from _ProjectionParams (set per light by ShadowAtlasCaster), so no per-render global is needed.
// Only opaque and alpha-cutout render types are drawn.
Shader "Hidden/Meenphie/UdonShadowDepth"
{
    Properties
    {
        _MainTex("Texture", 2D) = "white" {}
        _Color("Tint", Color) = (1,1,1,1)
        _Cutoff("Alpha Cutoff", Range(0,1)) = 0.5
    }

    CGINCLUDE
    #include "UnityCG.cginc"

    struct appdata
    {
        float4 vertex : POSITION;
        float2 uv : TEXCOORD0;
        UNITY_VERTEX_INPUT_INSTANCE_ID
    };

    struct v2f
    {
        float4 pos : SV_POSITION;
        float2 uv : TEXCOORD0;
        float viewDepth : TEXCOORD1;
    };

    sampler2D _MainTex;
    float4 _MainTex_ST;
    float4 _Color;
    float _Cutoff;

    v2f vert(appdata v)
    {
        v2f o;
        UNITY_SETUP_INSTANCE_ID(v);
        o.pos = UnityObjectToClipPos(v.vertex);
        o.uv = TRANSFORM_TEX(v.uv, _MainTex);
        o.viewDepth = -UnityObjectToViewPos(v.vertex).z;   // linear in view space: interpolates exactly
        return o;
    }

    float4 EncodeDepth(float viewDepth)
    {
        float nearP = _ProjectionParams.y;
        float farP = _ProjectionParams.z;
        return saturate((viewDepth - nearP) / max(farP - nearP, 1e-5)).xxxx;
    }

    float4 fragOpaque(v2f i) : SV_Target
    {
        return EncodeDepth(i.viewDepth);
    }

    float4 fragCutout(v2f i) : SV_Target
    {
        float alpha = tex2D(_MainTex, i.uv).a * _Color.a;
        clip(alpha - _Cutoff);
        return EncodeDepth(i.viewDepth);
    }
    ENDCG

    SubShader
    {
        Tags { "RenderType"="Opaque" }
        Pass
        {
            ZTest LEqual
            ZWrite On
            Blend Off
            ColorMask R
            CGPROGRAM
            #pragma only_renderers d3d11 gles3 metal vulkan
            #pragma multi_compile_instancing
            #pragma vertex vert
            #pragma fragment fragOpaque
            ENDCG
        }
    }

    SubShader
    {
        Tags { "RenderType"="TransparentCutout" }
        Pass
        {
            ZTest LEqual
            ZWrite On
            Blend Off
            ColorMask R
            CGPROGRAM
            #pragma only_renderers d3d11 gles3 metal vulkan
            #pragma multi_compile_instancing
            #pragma vertex vert
            #pragma fragment fragCutout
            ENDCG
        }
    }

    Fallback Off
}