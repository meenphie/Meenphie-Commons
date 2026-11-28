// Realtime shadows rendered by ShadowAtlasCaster (8 x 8 tile atlas). Included by LayeredLightmapLighting.cginc.
// Coverage follows the diffuse of each light type:
//   spot           : 1 tile, frustum = cone
//   wide spot/area : 5 tiles, cube faces of the front hemisphere (light local +X, -X, +Y, -Y, +Z)
//   point          : 6 tiles, full cube (+X, -X, +Y, -Y, +Z, -Z)
//   baked light    : 1 tile, frustum aimed at the local player, only the player is rendered in it
// No shadow beyond the light range (depth >= 1).
#ifndef UDON_SHADOW_ATLAS_INCLUDED
#define UDON_SHADOW_ATLAS_INCLUDED

#define UDON_SHADOW_TILES 64          // must match ShadowAtlasCaster.SHADOW_TILES
#define UDON_SHADOW_WIDE_SPOT_COS 0.5 // must match LightingManager.WIDE_SPOT_COS

UNITY_DECLARE_TEX2D(_UdonShadowMap);
uniform float4 _UdonShadowData[UDON_SHADOW_TILES * 4];   // per tile: uv row 0, uv row 1, w row, depth row
uniform float4 _UdonShadowAtlasParams;                   // cols, rows, 1/width, 1/height
uniform float  _UdonShadowDepthBias;
uniform float  _UdonShadowNormalBias;

// Tile of the block that sees this light-local direction; -1 = not covered (behind an area / wide spot).
int _UdonShadowTileForDir(int firstTile, int lightType, half cosOuter, bool playerOnly, float3 localDir)
{
    if (playerOnly) return firstTile;
    bool cube = (lightType == 0) || (lightType == 2) || (cosOuter < UDON_SHADOW_WIDE_SPOT_COS);
    if (!cube) return firstTile;

    float3 a = abs(localDir);
    int face;
    if (a.x >= a.y && a.x >= a.z) face = (localDir.x > 0.0) ? 0 : 1;
    else if (a.y >= a.z)          face = (localDir.y > 0.0) ? 2 : 3;
    else                          face = (localDir.z > 0.0) ? 4 : 5;

    if (face == 5 && lightType != 0) return -1;   // hemisphere: no back face
    return firstTile + face;
}

// firstTile = _UdonLightData[baseIdx + 7].y (-1 = no shadow). geoNormal = geometric normal (no normal map).
// 1 = lit, 0 = shadowed.
half _UdonComputeShadowMapShadow(
    float firstTile, int lightType, half cosOuter, bool playerOnly,
    float3 lightPos, float3 lightRight, float3 lightUp, float3 lightFwd,
    float3 WorldPos, float3 geoNormal)
{
    if (firstTile < 0.0 || _UdonRealtimeShadowsEnabled < 0.5) return 1.0h;

    float3 pw = WorldPos + geoNormal * _UdonShadowNormalBias;
    float3 d  = pw - lightPos;
    int tile = _UdonShadowTileForDir((int)round(firstTile), lightType, cosOuter, playerOnly,
                                     float3(dot(d, lightRight), dot(d, lightUp), dot(d, lightFwd)));
    if (tile < 0) return 1.0h;

    int b = tile * 4;
    float4 r0 = _UdonShadowData[b + 0];
    float4 r1 = _UdonShadowData[b + 1];
    float4 r3 = _UdonShadowData[b + 2];
    float4 rd = _UdonShadowData[b + 3];

    float4 p = float4(pw, 1.0);
    float w = dot(r3, p);
    if (w <= 1e-5) return 1.0h;                      // tile not rendered yet, or behind the face

    float depth = dot(rd, p) - _UdonShadowDepthBias;
    if (depth >= 1.0) return 1.0h;                   // beyond the light range

    float2 uv = float2(dot(r0, p), dot(r1, p)) / w;
    float2 tileSize = 1.0 / _UdonShadowAtlasParams.xy;
    float  ft = (float)tile;
    float2 tileMin = float2(fmod(ft, _UdonShadowAtlasParams.x), floor(ft / _UdonShadowAtlasParams.x)) * tileSize;
    if (any(uv < tileMin) || any(uv > tileMin + tileSize)) return 1.0h;   // outside the frustum

    // 2x2 manual PCF (RFloat: no comparison sampler); the footprint never leaves the tile
    float2 texel = _UdonShadowAtlasParams.zw;
    uv = clamp(uv, tileMin + texel, tileMin + tileSize - texel);
    float2 st = uv / texel - 0.5;
    float2 f = frac(st);
    float2 c = (floor(st) + 0.5) * texel;

    float s00 = step(depth, UNITY_SAMPLE_TEX2D_LOD(_UdonShadowMap, c, 0).r);
    float s10 = step(depth, UNITY_SAMPLE_TEX2D_LOD(_UdonShadowMap, c + float2(texel.x, 0), 0).r);
    float s01 = step(depth, UNITY_SAMPLE_TEX2D_LOD(_UdonShadowMap, c + float2(0, texel.y), 0).r);
    float s11 = step(depth, UNITY_SAMPLE_TEX2D_LOD(_UdonShadowMap, c + texel, 0).r);
    return (half)lerp(lerp(s00, s10, f.x), lerp(s01, s11, f.x), f.y);
}

#endif
