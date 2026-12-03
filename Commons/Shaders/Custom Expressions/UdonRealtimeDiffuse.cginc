// Realtime-only diffuse for unlit-style ASE shaders (Flipbook Oriented, Fire, ...).
// CONSOLIDATED with the main LayeredLightmapLighting pipeline: same _UdonLightData layout, same
// Light.range (packed per light, slot+7.z), same shadow atlas (_UdonShadowData) as
// LayeredLightmapLighting.cginc. The old version read _UdonShadowViewMatrix /
// _UdonShadowProjectionMatrix / _Udon_LightNear / _Udon_LightFar, which were supplied by the
// removed ShadowAtlasCaster and are written by nobody anymore: its "shadows" were always identity.
#ifndef UDON_REALTIME_DIFFUSE
#define UDON_REALTIME_DIFFUSE

// Included AFTER UnityCG.cginc by the host shader (Flipbook Oriented.shader): UdonShadowAtlas.cginc
// relies on HLSLSupport macros (UNITY_SAMPLE_TEX2D_LOD) that UnityCG pulls in. The host include
// order was fixed with this file: UnityCG first, then this file.
uniform float4 _UdonLightData[257];
uniform float  _UdonDiffuseRealtimeEnabled;
uniform float  _UdonRealtimeShadowsEnabled;

#include "UdonShadowAtlas.cginc"

static const float _RT_MinLightRadius = 1.5;
static const float _RT_DiffuseBoost    = 1.0;

// type: 0 = point, 1 = spot, 2 = area (packed in slot+7.z, see LightingManager.FillUploadBuffers).
int    UdonRTPackedLightType(int packed)  { return packed & 3; }
float  UdonRTPackedLightRange(int packed) { return (float)(packed >> 2) * (1.0 / 16.0); }

float _UdonRTSpotMask(float3 L_norm, float3 lightFwd, float cosOuter, float cosInner)
{
    float cosAngle = dot(-L_norm, lightFwd);
    return smoothstep(cosOuter, cosInner, cosAngle);
}

float _UdonRTAreaMask(float3 L_norm, float3 lightFwd)
{
    return saturate(dot(-L_norm, lightFwd) * 4.0);
}

float3 UdonRealtimeDiffuse(float3 WorldPos, float3 WorldNormal)
{
    float3 diffuse = 0;
    if (_UdonDiffuseRealtimeEnabled < 0.5) return diffuse;

    float3 N = normalize(WorldNormal);
    float4 meta = _UdonLightData[0];
    int loopCount = (int)round(meta.x);

    [loop]
    for (int i = 0; i < loopCount; i++)
    {
        int baseIdx = i * 8 + 1;

        float4 layerSliceAndFlags = _UdonLightData[baseIdx + 6];
        bool diffuseOn = layerSliceAndFlags.y > 0.5;
        if (!diffuseOn) continue;

        // Realtime branch only: this helper runs on dynamic (unlit-style) meshes, baked diffuse
        // comes from the lightmap arrays and is not computed here.
        float4 bakedColorAndRealtimeFlag = _UdonLightData[baseIdx + 5];
        if (bakedColorAndRealtimeFlag.w < 0.5) continue;

        float4 lightPosAndIntensity = _UdonLightData[baseIdx + 0];
        float3 lightPos = lightPosAndIntensity.xyz;

        float3 L_vector = lightPos - WorldPos;
        float  distSq   = dot(L_vector, L_vector);

        float4 cookieShadowTypeRange = _UdonLightData[baseIdx + 7];
        int    packedTypeRange = (int)round(cookieShadowTypeRange.z);
        int    lightType      = UdonRTPackedLightType(packedTypeRange);
        float  lightRange     = UdonRTPackedLightRange(packedTypeRange);
        float  rangeSq        = lightRange * lightRange;

        // Same range rule as the main pipeline: the light's own packed range, not a per-type guess.
        if (distSq > rangeSq) continue;

        float4 liveColorAndIntensity = _UdonLightData[baseIdx + 1];
        if (liveColorAndIntensity.w <= 1e-4) continue;
        float3 currentCol = liveColorAndIntensity.rgb * liveColorAndIntensity.w;

        float  invDist = rsqrt(max(distSq, 1e-6));
        float3 L_norm  = L_vector * invDist;

        float4 forwardAndCosOuter = _UdonLightData[baseIdx + 2];
        float4 rightAndWidth       = _UdonLightData[baseIdx + 3];
        float4 upAndHeight         = _UdonLightData[baseIdx + 4];

        float spotMask = _UdonRTSpotMask(L_norm, forwardAndCosOuter.xyz, forwardAndCosOuter.w, cookieShadowTypeRange.w);
        float areaMask = _UdonRTAreaMask(L_norm, forwardAndCosOuter.xyz);
        float dirMask  = (lightType == 0) ? 1.0 : ((lightType == 1) ? spotMask : areaMask);
        if (dirMask <= 1e-4) continue;

        float nDotL         = saturate(dot(N, L_norm));
        if (nDotL <= 0.0) continue;
        float falloff       = rcp(max(distSq, _RT_MinLightRadius * _RT_MinLightRadius));
        float t             = saturate(distSq * rcp(max(rangeSq, 1e-6)));
        float windowFalloff = 1.0 - smoothstep(0.5, 1.0, t);
        falloff *= windowFalloff;
        if (falloff <= 1e-5) continue;

        // Shadow: the atlas tiles of this light, exactly like the main pipeline (firstTile = slot+7.y;
        // _UdonComputeShadowMapShadow itself no-ops when firstTile < 0 or shadows are globally off).
        float shadowAtten = _UdonComputeShadowMapShadow(
            cookieShadowTypeRange.y, lightType, forwardAndCosOuter.w, false,
            lightPos, rightAndWidth.xyz, upAndHeight.xyz, forwardAndCosOuter.xyz,
            float2(rightAndWidth.w, upAndHeight.w), bakedColorAndRealtimeFlag.x,
            WorldPos, N);

        diffuse += currentCol * _RT_DiffuseBoost * nDotL * dirMask * falloff * shadowAtten;
    }

    return diffuse;
}
#endif
