# Meenphie Commons

Layered lightmap lighting system for VRChat worlds (PC + Quest).

![Logo](Logo.png)

## What is in the package

| Folder | Content |
| --- | --- |
| `Commons/Shaders/Standard` | The main lit shaders (`Opaque`, `Transparent/Alpha`, `Transparent/Cutout`, `Transparent/Additive`), driven by the `LightingManager` through `_UdonLightData` + the lightmap/mesh texture arrays, plus `Hidden/Meenphie/UdonShadowDepth` (shadow-atlas caster replacement shader). |
| `Commons/Shaders/Sprite` | `Fire`, `Flipbook Oriented` — unlit-style animated shaders; `Flipbook Oriented` receives realtime diffuse + shadows from the same pipeline (`UdonRealtimeDiffuse.cginc`). |
| `Commons/Shaders/FX` | `Mirror`, `Water`, `Refraction GrabPass`, `Refraction Probe`. |
| `Commons/Shaders/Particle` | `Alpha`, `Additive`, `Multiply` particle shaders. |
| `Commons/Shaders/Skybox` | `Panoramic`, `Cubemap`, `Simple Gradient`. |
| `Commons/Shaders/UI` | `Image`, `Text`. |
| `Commons/Shaders/Custom Expressions` | The HLSL heart of the system: `LayeredLightmapLighting.cginc` (diffuse/specular/reflections/SSS/cookies/lightmap layers), `UdonShadowAtlas.cginc` (PCF + PCSS penumbra on an 8×8 tile atlas), `UdonRealtimeDiffuse.cginc` (realtime-only path for unlit-style shaders), `GeometricAA.cginc`, `GlobalTextures.cginc`, `BlackHole.cginc`. |
| `Commons/Shaders/Functions` | Amplify function assets. `Meenphie.asset` is the master lighting function: its Custom Expression node loads `LayeredLightmapLighting.cginc` **by GUID** (`779f0b27…` = `LayeredLightmapLighting.cginc.meta`). |
| `Commons/Editor` | Amplify drawers (`Meenphie_Drawer*`), the ShaderGUI, import presets, LOD tools, light probe placement, MeshImporter, post-process switcher, Steam Audio enabler. |
| `LayeredLightmapLighting` | The bake pipeline (Editor) and the `LightingManager` (Udon runtime). |

## Shader naming convention

Every shader lives under `Meenphie/<category>/<name>`:

- `Meenphie/Standard/…` — full lighting (lightmap layers + realtime + specular + reflections + shadows).
- `Meenphie/Standard/Transparent/…` — the transparent variants of the same lighting.
- `Meenphie/Sprite/…` — camera-facing animated shaders (realtime diffuse only).
- `Meenphie/FX/…` — special effects (mirror, water, refraction).
- `Meenphie/Particle/…` — particles (Alpha / Additive / Multiply).
- `Meenphie/Skybox/…`, `Meenphie/UI/…` — environment and UI.
- `Hidden/Meenphie/…` — internal (shadow depth caster, probe hotspot filter).

Materials baked by the pipeline are shared per (shader, keywords, group mask) into `…/LayeredLightmapLighting/Materials/Shared_<hash>.mat`, and the lightmap group materials are named `GI - <Group> - …` (see `LightmapArrayBuilder`).

## LightingManager (runtime)

One UdonSharp behaviour per world: selects the 32 most relevant lights around the player, uploads them to the shader (`_UdonLightData`), schedules the shadow atlas onto a pool of cameras, and drives fault animation (Broken/Panic/Off) + audio. The full field-by-field contract is documented in the header comment of `LayeredLightmapLighting/Scripts/LightingManager.cs`.

Performance defaults (see the header constants):
- Live reads at 90 Hz, uploads only on actual change.
- Shadow scheduling capped at 60 Hz (the atlas itself is time-sliced in frames).
- Viewer re-sort at 10 Hz.

## Bake pipeline (editor)

`Meenphie/Bake Manager` runs the whole chain: lightmap layers + cookies → reflection probes (CubemapArray PC / Texture2DArray Quest) → mesh/material texture arrays + material table + baked meshes (slice indices in UV2/UV3/UV8) → renderer swap-in. Original meshes/materials are remembered in `BakedMeshRegistry`.

## Requirements

- Unity 2022.3+ (VRChat worlds base), Udon Sharp, VRC SDK Worlds.
- The shadow rig (pool cameras, the `shadowMap` RenderTexture and the `Hidden/Meenphie/UdonShadowDepth` replacement shader) is scene-side: assign them on the LightingManager (`Shadow Camera Pool` section). Nothing in the package creates them automatically.

## Changelog

See `CHANGELOG.md`.
