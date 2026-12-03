#ifndef UDON_SHADOW_ATLAS_INCLUDED
    #define UDON_SHADOW_ATLAS_INCLUDED

    #define UDON_SHADOW_TILES 64          // must match LightingManager.MAX_SHADOW_TILES
    #define UDON_SHADOW_WIDE_SPOT_COS 0.5 // must match LightingManager.WIDE_SPOT_COS

    // =====================================================================
    // [1] Structurel
    // =====================================================================
    // PCF kernel (define it before including this file to force it):
    //   2 = 2x2 bilinear weights, 4 taps  (cheap, default on mobile / Quest)
    //   3 = 3x3 quadratic B-spline, 9 taps (smooth edges, no visible texels, default on PC)
    #ifndef UDON_SHADOW_PCF_KERNEL
        #if defined(SHADER_API_MOBILE)
            #define UDON_SHADOW_PCF_KERNEL 2
        #else
            #define UDON_SHADOW_PCF_KERNEL 3
        #endif
    #endif

    // Vogel disk taps for the physical penumbra (only active when blurTexels is significant).
    #ifndef UDON_SHADOW_BLUR
        #define UDON_SHADOW_BLUR 1
    #endif
    #ifndef UDON_SHADOW_BLUR_TAPS
        #if defined(SHADER_API_MOBILE)
            #define UDON_SHADOW_BLUR_TAPS 6
        #else
            #define UDON_SHADOW_BLUR_TAPS 12
        #endif
    #endif

    // Blocker search (PCSS): taps used to find the average occluder depth.
    #ifndef UDON_SHADOW_SEARCH_TAPS
        #if defined(SHADER_API_MOBILE)
            #define UDON_SHADOW_SEARCH_TAPS 4
        #else
            #define UDON_SHADOW_SEARCH_TAPS 8
        #endif
    #endif

    // Maximum penumbra radius, in shadow map texels (also bounds the blocker search).
    #ifndef UDON_SHADOW_MAX_BLUR_TEXELS
        #define UDON_SHADOW_MAX_BLUR_TEXELS 16.0
    #endif

    // =====================================================================
    // [2] Physique du penumbra
    // =====================================================================
    // Multiplicateur global sur le penumbra calculé. 1 = physique exacte.
    #ifndef UDON_SHADOW_PENUMBRA_SCALE
        #define UDON_SHADOW_PENUMBRA_SCALE 1.0
    #endif

    // Rayons de source de secours (m), utilisés si la lumière n'a pas de rayon propre (slot+5.x <= 0).
    #ifndef UDON_SHADOW_SRC_RADIUS_POINT
        #define UDON_SHADOW_SRC_RADIUS_POINT 0.015
    #endif
    #ifndef UDON_SHADOW_SRC_RADIUS_SPOT_BASE
        #define UDON_SHADOW_SRC_RADIUS_SPOT_BASE 0.02
    #endif
    #ifndef UDON_SHADOW_SRC_RADIUS_AREA_SCALE
        #define UDON_SHADOW_SRC_RADIUS_AREA_SCALE 1.0
    #endif

    // Distance minimale lumière→occulteur (m). Évite que la pénombre diverge.
    #ifndef UDON_SHADOW_OCCLUDER_MIN_DEPTH
        #define UDON_SHADOW_OCCLUDER_MIN_DEPTH 0.05
    #endif

    // =====================================================================
    // [3] Fondu et bias
    // =====================================================================
    // Sous BLEND_START le blur physique est ignoré (PCF seul), au-dessus de BLEND_END il domine.
    #ifndef UDON_SHADOW_BLUR_BLEND_START
        #define UDON_SHADOW_BLUR_BLEND_START 0.5
    #endif
    #ifndef UDON_SHADOW_BLUR_BLEND_END
        #define UDON_SHADOW_BLUR_BLEND_END 2.0
    #endif

    // Bias additionnel quand le kernel devient large (acné sur pentes).
    #ifndef UDON_SHADOW_BLUR_BIAS_BOOST
        #define UDON_SHADOW_BLUR_BIAS_BOOST 0.0
    #endif
    #ifndef UDON_SHADOW_BIAS_BOOST_SCALE_TEXELS
        #define UDON_SHADOW_BIAS_BOOST_SCALE_TEXELS 8.0
    #endif

    UNITY_DECLARE_TEX2D(_UdonShadowMap);
    uniform float4 _UdonShadowData[UDON_SHADOW_TILES * 4];   // per tile: uv row 0, uv row 1, w row, depth row
    uniform float4 _UdonShadowAtlasParams;                   // cols, rows, 1/width, 1/height
    uniform float  _UdonShadowDepthBias;
    uniform float  _UdonShadowNormalBias;

    // =====================================================================
    // Helpers
    // =====================================================================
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

    // Raw stored depth of one atlas texel. LOD 0: no derivatives inside dynamic branches.
    float _UdonShadowRaw(float2 uv)
    {
        return UNITY_SAMPLE_TEX2D_LOD(_UdonShadowMap, uv, 0).r;
    }

    // 1 = lit, 0 = shadowed for one atlas texel.
    float _UdonShadowTap(float2 uv, float depth)
    {
        return step(depth, _UdonShadowRaw(uv));
    }

    // Rayon équivalent de la source (m). Area : disque de même aire (4·hx·hy).
    // Point/spot : rayon par lumière (slot+5.x), sinon valeur de secours.
    float _UdonShadowSourceRadius(int lightType, float2 halfExtents, float radius)
    {
        if (lightType == 2)
            return max(2.0 * sqrt(halfExtents.x * halfExtents.y * 0.31830989) * UDON_SHADOW_SRC_RADIUS_AREA_SCALE, 0.001);
        if (radius > 0.0) return radius;
        return (lightType == 1) ? UDON_SHADOW_SRC_RADIUS_SPOT_BASE : UDON_SHADOW_SRC_RADIUS_POINT;
    }

    // =====================================================================
    // Main entry point
    // =====================================================================
    // firstTile = _UdonLightData[baseIdx + 7].y (-1 = no shadow). geoNormal = geometric normal (no normal map).
    // lightHalfExtents = (half-width, half-height) for area lights.
    // lightSrcRadius   = source radius in metres for point / spot (_UdonLightData[baseIdx + 5].x).
    // 1 = lit, 0 = shadowed.
    half _UdonComputeShadowMapShadow(
        float firstTile, int lightType, half cosOuter, bool playerOnly,
        float3 lightPos, float3 lightRight, float3 lightUp, float3 lightFwd,
        float2 lightHalfExtents, float lightSrcRadius,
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
        float w = dot(r3, p);                       // = profondeur vue du récepteur (m)
        if (w <= 1e-5) return 1.0h;
        float rawDepth = dot(rd, p);
        if (rawDepth >= 1.0) return 1.0h;

        float2 uv = float2(dot(r0, p), dot(r1, p)) / w;
        float2 texel    = _UdonShadowAtlasParams.zw;
        float2 tileSize = 1.0 / _UdonShadowAtlasParams.xy;
        float  ft = (float)tile;
        float2 tileMin = float2(fmod(ft, _UdonShadowAtlasParams.x), floor(ft / _UdonShadowAtlasParams.x)) * tileSize;
        if (any(uv < tileMin) || any(uv > tileMin + tileSize)) return 1.0h;

        float2 lo = tileMin + 1.5 * texel;
        float2 hi = tileMin + tileSize - 1.5 * texel;
        uv = clamp(uv, lo, hi);

        // Données exactes de la tile (valables cube, spot, frustum joueur)
        float zR     = w;
        float invLen = length(rd.xyz);              // 1 / (far - near)
        float texelsPerTan = length(r0.xyz - r3.xyz * (tileMin.x + 0.5 * tileSize.x)) / texel.x;

        float srcR = _UdonShadowSourceRadius(lightType, lightHalfExtents, lightSrcRadius) * UDON_SHADOW_PENUMBRA_SCALE;
        float baseDepth = rawDepth - _UdonShadowDepthBias;
        if (baseDepth >= 1.0) return 1.0h;

        float3 hp = pw * 173.0;
        float ang = frac(52.9829189 * frac(dot(hp.xy + hp.zx * 0.618, float2(0.06711056, 0.00583715)))) * 6.2831853;
        float2 dir0 = float2(cos(ang), sin(ang));

        // -------- Blocker search + pénombre physique --------
        float blurTexels = 0.0;
        #if UDON_SHADOW_BLUR
            float maxPen = srcR * (1.0 / UDON_SHADOW_OCCLUDER_MIN_DEPTH - 1.0 / zR) * texelsPerTan;
            float searchTexels = min(maxPen, UDON_SHADOW_MAX_BLUR_TEXELS);
            [branch]
            if (searchTexels > UDON_SHADOW_BLUR_BLEND_START)
            {
                float bSum = 0.0, bCnt = 0.0;
                float c0 = _UdonShadowRaw(uv);
                if (c0 < baseDepth) { bSum += c0; bCnt += 1.0; }

                float2 sd = dir0;
                [unroll]
                for (int k = 0; k < UDON_SHADOW_SEARCH_TAPS; k++)
                {
                    float r = sqrt((k + 0.5) / UDON_SHADOW_SEARCH_TAPS) * searchTexels;
                    float s = _UdonShadowRaw(clamp(uv + sd * (r * texel), lo, hi));
                    if (s < baseDepth) { bSum += s; bCnt += 1.0; }
                    sd = float2(sd.x * -0.737369 - sd.y * 0.675490,
                                sd.x *  0.675490 + sd.y * -0.737369);
                }
                if (bCnt < 0.5) return 1.0h;        // aucun occulteur dans la zone : éclairé

                float zO = clamp(zR + (bSum / bCnt - rawDepth) / invLen, UDON_SHADOW_OCCLUDER_MIN_DEPTH, zR);
                blurTexels = min(srcR * (1.0 / zO - 1.0 / zR) * texelsPerTan, UDON_SHADOW_MAX_BLUR_TEXELS);
            }
        #endif

        float blurBiasBoost = 1.0 + UDON_SHADOW_BLUR_BIAS_BOOST
                                  * saturate(blurTexels / UDON_SHADOW_BIAS_BOOST_SCALE_TEXELS);
        float depth = rawDepth - _UdonShadowDepthBias * blurBiasBoost;
        if (depth >= 1.0) return 1.0h;

        float lit;
        // -------- PCF de base --------
        #if UDON_SHADOW_PCF_KERNEL >= 3
            float2 st = uv / texel;
            float2 ci = floor(st);
            float2 dd = st - ci - 0.5;
            float2 c  = (ci + 0.5) * texel;
            float2 wa = 0.5 * (0.5 - dd) * (0.5 - dd);
            float2 wb = 0.75 - dd * dd;
            float2 wc = 0.5 * (0.5 + dd) * (0.5 + dd);
            float3 wx = float3(wa.x, wb.x, wc.x);
            float3 wy = float3(wa.y, wb.y, wc.y);
            lit = 0.0;
            [unroll]
            for (int j = 0; j < 3; j++)
            {
                float row = 0.0;
                [unroll]
                for (int i = 0; i < 3; i++)
                    row += wx[i] * _UdonShadowTap(c + float2(i - 1, j - 1) * texel, depth);
                lit += wy[j] * row;
            }
        #else
            float2 st = uv / texel - 0.5;
            float2 f = frac(st);
            float2 c = (floor(st) + 0.5) * texel;
            float s00 = _UdonShadowTap(c, depth);
            float s10 = _UdonShadowTap(c + float2(texel.x, 0), depth);
            float s01 = _UdonShadowTap(c + float2(0, texel.y), depth);
            float s11 = _UdonShadowTap(c + texel, depth);
            lit = lerp(lerp(s00, s10, f.x), lerp(s01, s11, f.x), f.y);
        #endif

        // -------- Disque de Vogel (pénombre) --------
        #if UDON_SHADOW_BLUR
            float blend = smoothstep(UDON_SHADOW_BLUR_BLEND_START, UDON_SHADOW_BLUR_BLEND_END, blurTexels);
            [branch]
            if (blend > 0.001)
            {
                float2 dir = dir0;
                float sum = 0.0;
                [unroll]
                for (int k2 = 0; k2 < UDON_SHADOW_BLUR_TAPS; k2++)
                {
                    float r2 = sqrt((k2 + 0.5) / UDON_SHADOW_BLUR_TAPS) * blurTexels;
                    sum += _UdonShadowTap(clamp(uv + dir * (r2 * texel), lo, hi), depth);
                    dir = float2(dir.x * -0.737369 - dir.y * 0.675490,
                                 dir.x *  0.675490 + dir.y * -0.737369);
                }
                lit = lerp(lit, sum / UDON_SHADOW_BLUR_TAPS, blend);
            }
        #endif

        return (half)lit;
    }

#endif
