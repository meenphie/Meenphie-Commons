# Changelog

## 1.0.0-beta.3 — consolidation pass

### Fixed — shadows appearing / disappearing with position and view direction

Three independent flicker sources were found and fixed in `LightingManager.cs`:

1. **Cone-cull hysteresis** (`SortNearest`). A light sitting on the `fovCullAngle` boundary was
   selected/deselected on every head turn at the sort rate (10 Hz): its diffuse, specular AND shadow
   popped on and off with camera rotation. A light that survived the previous pass is now kept within
   `CONE_CULL_ANGLE_MARGIN` (8°) beyond the cone and `CONE_CULL_HYSTERESIS_M` (2 m) beyond the cone
   minimum distance, so leaving the cone is a one-way latch until the next full re-sort.
2. **Player-shadow reach hysteresis** (`RenderShadows`). For baked lights (player-only shadow frustum),
   standing near the light's range edge cleared then re-allocated the tile every scheduled pass: the
   player's own shadow visibly flickered. A tile that already holds valid depth now survives
   `PLAYER_SHADOW_REACH_HYSTERESIS` (2 m) beyond the range before being cleared.
3. **Runtime `Light.range` / `Light.spotAngle` changes** were never re-read after `Start`
   (`RefreshShadowLightCache` had to be called manually). An animated range (dimmer, opening cone)
   left the shadow cameras on the old far plane / fov, so shadows turned wrong or vanished at the
   cone edge. `PollShadowProjection` now sweeps both values with the enabled-state poll and refreshes
   the cache when they drift.

### Fixed — CPU cost of the LightingManager (VRChat)

- **Shadow scheduling capped at 60 Hz** (`SHADOW_SCHEDULE_MAX_HZ`). Previously the 64-tile scan +
  scoring + camera setup ran on every `PostLateUpdate`: at 300 FPS that is 300 scheduling passes per
  second for an atlas that is time-sliced in *frames* — the cameras were re-armed 300 times for tiles
  that were not even due. A viewer move, head turn, light change or tile reassignment forces the next
  schedule immediately, so responsiveness is unchanged.
- **One-shot pool cameras.** Between two scheduled passes the pool cameras are disabled: a camera
  renders its tile exactly once per configuration instead of on every Unity frame until the next
  pass. This was the multiplier that dropped 300 FPS to ~150 with shadows on.
- **Compact wanted-tile list** (`_wantedTiles`): `RenderShadows` walks only the wanted tiles instead
  of scanning the whole atlas each pass.
- **Upload-on-change.** The 257-vector `_UdonLightData` `SetGlobalVectorArray` (the single most
  expensive Udon call of the manager) is no longer issued from the idle path: live reads still run at
  90 Hz, the upload only happens when a read actually changed something (or via a full `Tick`).

### Consolidated — shader / material / lighting coherence

- **`UdonRealtimeDiffuse.cginc` rewritten.** The old version sampled `_UdonShadowViewMatrix` /
  `_UdonShadowProjectionMatrix` / `_Udon_LightNear` / `_Udon_LightFar`, supplied by the *removed*
  `ShadowAtlasCaster` (merged into the LightingManager in an earlier refactor): nobody wrote them
  anymore, its "shadow" attenuation was permanently 1. It also used hard-coded per-type max ranges
  (10/14/30 m) that contradicted the manager's per-light range. It now reads the same
  `_UdonLightData` layout, the same packed `Light.range` (`type + 4 * round(range * 16)`), and
  samples the shared shadow atlas through `UdonShadowAtlas.cginc` — the sprite pipeline
  (`Flipbook Oriented`) is back on the same shadow source as the standard shaders.
  `Flipbook Oriented.shader` was fixed to include it *after* `UnityCG.cginc` (the atlas cginc needs
  the HLSLSupport macros).
- **Shader naming unified under `Meenphie/<category>/<name>`**: `Fairplex/Mirror` →
  `Meenphie/FX/Mirror`, `Fairplex/LED Screen` → `Meenphie/FX/LED Screen`,
  `Fairplex/Particles/Additive|Multiply` → `Meenphie/Particle/Additive|Multiply`,
  `Meenphie/Particle/Particle` (root duplicate) → `Meenphie/Particle/Alpha`,
  `Meenphie/Water` → `Meenphie/FX/Water`, `Meenphie/Skybox/Skybox *` → `Meenphie/Skybox/*`,
  `Meenphie/UI/UI *` → `Meenphie/UI/*`. File layout matches: root-level shaders moved into
  `Sprite/` and `FX/`, the duplicated `Particles.shader` into `Particle/Particles Alpha.shader`
  (metas moved along, GUIDs preserved — existing materials keep working).
- **Dead references removed**: `CustomEditor "SkyboxPanoramicShaderGUI"` (class not in the package,
  missing-script warning at import) and the `Fairplex/Refraction Quest` fallback (shader not in the
  package).
- **Labels fixed**: the Light inspector's Shadow Priority help still said "Max Shadow Lights" while
  the budget is tiles since the atlas refactor (`Max Shadow Tiles`), and mentioned the removed
  `ShadowAtlasCaster`.

### Notes for the Amplify graph (user action required)

- The **`Meenphie` master function's Custom Expression node** loads `LayeredLightmapLighting.cginc`
  by GUID, so renaming that file would break every Standard shader: do NOT rename the cginc files
  without re-linking the node in Amplify.
- If you open a **moved shader** (`Sprite/Flipbook Oriented`, `FX/*`, `Particle/Particles *`,
  `Skybox/*`) in Amplify and save, the editor rewrites the include order it prefers — re-check that
  `Flipbook Oriented` keeps `UnityCG.cginc` before `UdonRealtimeDiffuse.cginc` (currently set by
  hand in the generated shader).

## 1.0.0-beta.2

- Package baseline (as uploaded).
