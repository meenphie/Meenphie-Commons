#if UDONSHARP
using UdonSharp;
#endif
using UnityEngine;
using VRC.SDKBase;

public enum LightFaultState { Normal, Broken, Panic, Off }

/// <summary>
/// How shadow tiles are scheduled onto the camera pool.
///   EveryFrame : every tile that is useful this frame is re-rendered every frame (oldest first if the pool is too small).
///   TimeSliced : tiles refresh at a distance-based rate in FRAMES: near rate while the light edge is closer than
///                shadowFarRefreshDistance, far rate beyond it. IMPORTANT lights follow the same rates.
/// </summary>
public enum ShadowRefreshMode
{
    EveryFrame,
    TimeSliced
}

/// <summary>
/// Selects the MAX_LIGHTS most relevant lights around the player and sends them to the shader
/// in the global _UdonLightData array:
///
///   [0]              nbLights, 0, reflectionOn, specularOn
///   [1 + 8*slot + 0] pos.xyz, intensity at merge time
///              + 1   live color.rgb, live intensity (animated by faults)
///              + 2   forward.xyz, cosOuter
///              + 3   right.xyz, half-width (area)
///              + 4   up.xyz, half-height (area)
///              + 5   0,0,0 (was baked color, no longer read), realtime flag
///              + 6   lightmap slice, diffuse on, specular on, group mask
///              + 7   cookie slice, first shadow tile (-1 = none), type + 4 * round(range * 16) (type: 0 point / 1 spot / 2 area; range = Light.range in m), cosInner
///
/// Vocabulary: "child" = index into childLights (stable); "merged" = compacted index of the active
/// lights (changes on every rebuild); "slot" = position in the array sent to the shader (sorted by distance);
/// "shadow slot" = tile of the shadow atlas (stable per child while the light stays in a slot).
///
/// The shadow atlas rendering (camera pool, tile scheduling) lives in this same behaviour (see the
/// "Shadow atlas rendering" region): one UdonBehaviour, one PostLateUpdate, one viewer read per frame.
/// </summary>
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class LightingManager : UdonSharpBehaviour
{
    // Constants
    private const int MAX_LIGHTS = 32;          // must stay consistent with _UdonLightData[MAX_LIGHTS * 8 + 1] on the shader side
    private const int SLOT_STRIDE = 8;
    private const float RANGE_STEPS_PER_METER = 16f;   // must stay consistent with UdonPackedLightRange in the shader
    public const int MAX_SHADOW_TILES = 64;     // must stay consistent with ATLAS_COLS * ATLAS_ROWS and UDON_SHADOW_TILES (shader)
    public const int SHADOW_FACE_SPOT = 6;      // tile key face value for a single spot frustum (0..5 = cube faces)
    public const int SHADOW_FACE_PLAYER = 7;    // baked light: 1 frustum aimed at the local player, player-only casters
    private const float WIDE_SPOT_COS = 0.5f;   // spot angle > 120°: hemisphere (5 cube faces), same test in the shader

    // Shadow atlas rendering
    private const int ATLAS_COLS = 8;
    private const int ATLAS_ROWS = 8;
    private const int SHADOW_DATA_STRIDE = 4;
    private const float MAX_PLAYER_FOV = 150f;
    private const float SHADOW_MOVE_EPSILON_SQ = 0.000001f;      // 1 mm
    private const float SHADOW_ROTATE_EPSILON_DOT = 0.99999f;    // ~0.5 degree
    private const float FACE_SPHERE_CENTER = 0.6f;               // bounding sphere of one cube face, in light ranges
    private const float FACE_SPHERE_RADIUS = 0.9f;
    private const float SHADOW_CULL_HYSTERESIS = 3f;             // m, on shadowCullDistance

    private const float MOTION_EPSILON_SQ = 0.000001f;      // 1 mm
    private const float ROTATION_EPSILON_DOT = 0.9998477f;  // ~2° difference
    private const float COLOR_EPSILON = 0.004f;
    private const float INTENSITY_EPSILON = 0.001f;
    private const float SMOOTHING_HALF_LIFE = 0.5f;

    // Cone-cull hysteresis (SortNearest): a light at the fovCullAngle boundary must not flap in and
    // out on every head turn. The angle margin is SHADOW_CULL_HYSTERESIS-like but angular:
    // keep a light that was kept last pass while it is within +8 degrees of the cone edge.
    private const float CONE_CULL_ANGLE_MARGIN = 8f;       // degrees beyond fovCullAngle, kept if it was selected
    private const float CONE_CULL_HYSTERESIS_M = 2f;        // m added to coneCullMinDistance, kept if it was selected

    // Player-shadow reach hysteresis (RenderShadows): the frustum aimed at the player must not be
    // cleared then re-allocated while the player stands near the light's range edge.
    private const float PLAYER_SHADOW_REACH_HYSTERESIS = 2f;   // m beyond the light range, kept if it had a tile

    private const float FAULT_FADE_SPEED = 15.0f;
    private const float PANIC_ON_MEAN_SLOW = 0.30f;
    private const float PANIC_ON_MEAN_FAST = 0.01f;
    private const float PANIC_OFF_MEAN_SLOW = 0.80f;
    private const float PANIC_OFF_MEAN_FAST = 0.02f;

    // Upload cadence: the 257-vector _UdonLightData array upload (SetGlobalVectorArray) is the single
    // most expensive Udon call of the manager. UPDATE_INTERVAL stays at 90 Hz for the READS (motion is
    // mirrored into merged* at eye-tracked rate), but an UPLOAD only happens when a read actually
    // changed something, or through a Tick (fault animation, re-sort, rebuild). A still world pays
    // the reads and never the upload.
    public const float UPDATE_INTERVAL = 1f / 90f;          // live-read cadence (reads, upload on change)
    public const float VIEWER_UPDATE_INTERVAL = 1f / 10f;   // distance re-sort frequency

    // Shadow scheduling budget: the shadow pass (64-tile scan + scoring + camera setup) runs at most
    // SHADOW_SCHEDULE_MAX_HZ per second. The atlas is time-sliced by design: scheduling it at render
    // rate (300+ Hz on a fast GPU) only re-arms cameras for tiles that are not due, burning CPU on
    // every PostLateUpdate and forcing camera reconfigures in Unity's loop. The viewer read and the
    // player sphere stay per-frame (they feed the schedule), the scan itself is capped.
    public const float SHADOW_SCHEDULE_MAX_HZ = 60f;

    // Inspector
    [Header("1. Global Settings (Distance & Performance)")]
    [Tooltip("Global distance (m) within which lights are loaded around the player. A light's own range is added to it (the range applies to the lit pixel, not to the camera).")]
    public float rangeScale = 50f;
    [Tooltip("Interval (s) between two light checks. 0 = every frame.")]
    public float enabledPollInterval = 0.1f;
    [Tooltip("Minimum distance before angle culling is applied (the light's own range is added to it, prevents lights that are too close from disappearing).")]
    public float coneCullMinDistance = 15f;

    [Header("2. View Culling (Diffuse and Specular)")]
    [Tooltip("View angle (degrees) within which lights are kept (same angle for diffuse and specular). 360 = no culling.")]
    public float fovCullAngle = 240f;

    [Header("3. Specular Culling (Reflections)")]
    [Tooltip("Maximum distance (m) at which the specular reflection is computed on the GPU.")]
    public float specCameraFadeEnd = 20f;
    [Tooltip("CPU safety margin (m) to prevent the reflection from flickering (popping) when the player steps back.")]
    public float specCullMargin = 0f;

    [Header("4. Lightmaps & Mesh Data")]
    public Texture2D materialTable;
    public int lightmapGroupCount = 0;
    [Range(0f, 50f)] public float lodDistanceNear = 5f;
    [Range(0f, 80f)] public float lodDistanceFar = 35f;
    [Range(0f, 9f)] public float lodAtFar = 2f;


    [Header("5. Platform Texture Arrays")]
#if UNITY_ANDROID && !UNITY_EDITOR
        public Texture2DArray lightLayerArrayQuest;
        public Texture2DArray diffuseArrayQuest;
        public Texture2DArray normalArrayQuest;
        public Texture2DArray metallicArrayQuest;
        public Texture2DArray roughnessArrayQuest;
        public Texture2DArray emissionArrayQuest;
#elif !UNITY_ANDROID && !UNITY_EDITOR
    public Texture2DArray lightLayerArrayPC;
    public Texture2DArray diffuseArrayPC;
    public Texture2DArray normalArrayPC;
    public Texture2DArray metallicArrayPC;
    public Texture2DArray roughnessArrayPC;
    public Texture2DArray emissionArrayPC;
#else
    public Texture2DArray lightLayerArrayPC;
    public Texture2DArray lightLayerArrayQuest;
    public Texture2DArray diffuseArrayPC;
    public Texture2DArray diffuseArrayQuest;
    public Texture2DArray normalArrayPC;
    public Texture2DArray normalArrayQuest;
    public Texture2DArray metallicArrayPC;
    public Texture2DArray metallicArrayQuest;
    public Texture2DArray roughnessArrayPC;
    public Texture2DArray roughnessArrayQuest;
    public Texture2DArray emissionArrayPC;
    public Texture2DArray emissionArrayQuest;
#endif

    [Header("6. Cookies & Reflections")]
    public Texture2DArray cookieArray;
    [HideInInspector] public Texture2D[] childLightCookieTexture;
    [HideInInspector] public int[] childLightCookieSlice;
    [HideInInspector] public int[] mergedCookieSlice;

#if UNITY_ANDROID && !UNITY_EDITOR
        public Texture2DArray reflectionProbeArrayQuest;
#elif !UNITY_ANDROID && !UNITY_EDITOR
    public CubemapArray reflectionProbeArrayPC;
#else
    public CubemapArray reflectionProbeArrayPC;
    public Texture2DArray reflectionProbeArrayQuest;
#endif
    [HideInInspector] public Vector4[] reflectionProbeData;
    [HideInInspector] public Vector4[] reflectionProbeHDR;
    public int reflectionProbeCount;
    [HideInInspector] public float reflectionProbeMaxMip;

    [Header("7. Shadows")]
    // ---------------------------------------------------------------------
    // IMPORTANT vs NOT IMPORTANT (per light, Light inspector > Rendering > Shadow Priority).
    // The shadow tick rates are GLOBAL (shadowNearRefreshFrames / shadowFarRefreshFrames),
    // never per light: the priority only says WHO is granted a slot in the atlas, not how fast.
    //
    // IMPORTANT - what it does:
    //   - Shadow always granted while the light is selected by the manager (outside this maxShadowTiles
    //     budget, see AssignShadowSlots: important lights are ranked first, pass 0).
    //   - Never evicted from the atlas by a NOT IMPORTANT light (EvictShadowBlock never takes a block
    //     whose rank is better than the requester's, and important lights always rank first).
    //   - Rendered at the SAME tick rates as any other light (in range = near rate, beyond = far rate).
    //
    // NOT IMPORTANT - what is optimized (default):
    //   - Shadow granted only to the closest lights, within the tile budget maxShadowTiles.
    //   - First evicted when the atlas is full (unused the longest, then farthest wanted).
    //   - Tiles follow the global tick rates: a tile is re-rendered at most every shadowNearRefreshFrames
    //     (light edge closer than shadowFarRefreshDistance) or shadowFarRefreshFrames (farther) frames.
    //   - Lights whose edge is farther than shadowCullDistance get no shadow at all (IMPORTANT lights are exempt).
    // ---------------------------------------------------------------------
    [Tooltip("Tile budget for NOT IMPORTANT lights (closest first). 0 = none. IMPORTANT lights (Light " +
             "inspector > Shadow Priority) always get their shadow and do not count here. " +
             "Tiles per light: spot 1 (5 if angle > 120°), area 5, point 6, baked 1; the atlas has 64. " +
             "The camera pool renders at most one tile per camera per frame, so the budget also bounds " +
             "the camera shortage: keep it under pool size x (pool size / tiles per light).")]
    [Range(0, MAX_SHADOW_TILES)] public int maxShadowTiles = 12;
    [HideInInspector] public bool[] childLightShadowImportant;   // per child: true = IMPORTANT, see the list above
    [HideInInspector] public int[] shadowTileKey;        // atlas tile -> child * 8 + face (-1 = free), read by the shadow rendering
    [HideInInspector] public int[] mergedToShadowSlot;   // merged -> first tile of its block (-1 = none)
    [HideInInspector] public bool[] shadowTileWanted;    // atlas tile -> its light is selected right now (slot + maxShadowTiles); false = kept allocated for reuse

    [Tooltip("Hard distance (m) from the viewer to the EDGE of a light's influence sphere beyond which a NOT IMPORTANT " +
             "light gets no shadow (same idea as the specular distance cull). It frees tile budget and cameras for " +
             "closer lights and the shader skips the shadow sample. 0 = off (only rangeScale applies). Keep it above " +
             "Shadow Far Refresh Distance. IMPORTANT lights are exempt.")]
    public float shadowCullDistance = 40f;

    [Header("7a. Shadow Refresh")]
    [Tooltip("EveryFrame: every useful tile is re-rendered every frame (most late first if the pool is too small). " +
             "TimeSliced: tiles refresh at a distance-based rate in frames (below).")]
    public ShadowRefreshMode shadowRefreshMode = ShadowRefreshMode.EveryFrame;
    [Tooltip("TimeSliced. Frames between two renders of a tile while the light EDGE is closer than Far Refresh " +
             "Distance (1 = every frame).")]
    public int shadowNearRefreshFrames = 1;
    [Tooltip("TimeSliced. Frames between two renders once the light edge is beyond Far Refresh Distance (and " +
             "closer than Shadow Cull Distance). The shadow is kept, only its refresh rate drops.")]
    public int shadowFarRefreshFrames = 2;
    [Tooltip("TimeSliced. Distance (m) from the viewer to the light EDGE (position minus its range) where the " +
             "slower rate starts. Clamped to Shadow Cull Distance (or rangeScale when the cull is off).")]
    public float shadowFarRefreshDistance = 25f;

    [Header("7b. Shadow Camera Pool")]
    [Tooltip("Primary camera. Enabled by the manager only on frames where it renders a tile.")]
    public Camera shadowCamera;
    [Tooltip("Additional cameras. One camera renders one atlas tile per frame. Use separate GameObjects.")]
    public Camera[] additionalShadowCameras;
    [Tooltip("What casts shadows for BAKED lights: the local player only. MirrorReflection includes the head.")]
    public LayerMask playerShadowMask = 1 << 18;

    [Header("7c. Shadow Render Texture & Projection")]
    public RenderTexture shadowMap;
    [Tooltip("Resolution of one tile. Atlas = 8 x 8 tiles.")]
    public int shadowTileResolution = 512;
    public Shader shadowCasterShader;
    [Tooltip("Near plane (m) of the shadow cameras.")]
    public float shadowNearPlane = 0.05f;
    [Tooltip("FOV of cube faces. Slightly above 90 degrees so PCF has data at face seams.")]
    public float shadowCubeFaceFov = 95f;
    [Tooltip("Radius of the sphere around the player covered by baked-light frustums, multiplied by avatar eye height.")]
    public float shadowPlayerRadiusScale = 0.75f;
    [Tooltip("Depth bias in normalized depth (0..1 over the light range).")]
    public float shadowDepthBias = 0.002f;
    [Tooltip("Receiver offset along its normal (m).")]
    public float shadowNormalBias = 0.02f;

    [Header("8. Animation & Audio")]
    public AudioClip faultAudioClip;
    [Range(0f, 1f)] public float audioMasterVolume = 1.0f;

    [Header("10. Light Sources (Auto-filled)")]
    public Light[] childLights;

    [HideInInspector] public Vector2[] childLightHalfExtents;
    [HideInInspector] public float[] childLightSourceRadius;   // m, point/spot
    [HideInInspector] public bool[] childLightIsRealtime;
    [HideInInspector] public Vector3[] childLightBakedColors;   // kept for future use; XYZ no longer uploaded to the shader
    public int[] childLightLayerSlices;

    [HideInInspector] public bool[] childLightDiffuseEnabled;
    [HideInInspector] public bool[] childLightSpecularDistance;
    [HideInInspector] public bool[] childLightCastsShadow;
    [HideInInspector] public LightFaultState[] childLightFaultState;
    [HideInInspector] public int[] childLightGroupIndex;
    [HideInInspector] public AudioClip[] childLightAudioClipOverride;

    // Animation parameters (Broken / Panic)
    [HideInInspector] public float[] childLightBrokenOnMin;
    [HideInInspector] public float[] childLightBrokenOnMax;
    [HideInInspector] public float[] childLightBrokenOffMin;
    [HideInInspector] public float[] childLightBrokenOffMax;
    [HideInInspector] public float[] childLightBrokenOnIntensity;
    [HideInInspector] public float[] childLightBrokenNoiseAmount;
    [HideInInspector] public float[] childLightBrokenEmber;
    [HideInInspector] public float[] childLightBrokenSputter;
    [HideInInspector] public float[] childLightBrokenFadeSpeed;
    [HideInInspector] public float[] childLightPanicSpeed;
    [HideInInspector] public float[] childLightPanicIntensityMin;
    [HideInInspector] public float[] childLightPanicIntensityMax;
    [HideInInspector] public float[] childLightPanicNoiseAmount;
    [HideInInspector] public float[] childLightPanicGhostRate;
    [HideInInspector] public float[] childLightPanicEmber;

    [Header("10. Merged & Internal States")]
    [HideInInspector] public Vector4[] mergedPos;
    [HideInInspector] public Vector4[] mergedCol;
    [HideInInspector] public Vector4[] mergedRight;
    [HideInInspector] public Vector4[] mergedUp;
    [HideInInspector] public Vector4[] mergedDir;
    [HideInInspector] public Vector4[] mergedBakedCol;
    [HideInInspector] public int[] mergedLayerSlice;
    [HideInInspector] public bool[] mergedDiffuseEnabled;
    [HideInInspector] public bool[] mergedSpecularEnabled;
    [HideInInspector] public LightFaultState[] mergedFaultState;
    [HideInInspector] public int[] mergedGroupMask;
    [HideInInspector] public int mergedCount;
    [HideInInspector] public float[] mergedCosInner;
    [HideInInspector] public float[] mergedRange;       // Light.range in metres, read once at merge time
    [HideInInspector] public bool[] mergedCastShadow;
    [HideInInspector] public float[] _faultIntensity;

    // Live modulation (music / rave): per child, applied on top of the merged light data at every upload.
    // Works for BAKED and realtime lights, no rebuild needed. Identity = 1 / (0,0,0,0).
    [HideInInspector] public float[] liveIntensityMul;     // multiplies the light intensity
    [HideInInspector] public Vector4[] liveColorOverride;  // rgb = colour, w = blend (0 = keep the light's own colour)
    private bool _liveModActive;

    [HideInInspector] public Vector3[] lastLightPositions;
    [HideInInspector] public Quaternion[] lastLightRotations;
    [HideInInspector] public float[] lastLightIntensities;
    [HideInInspector] public Vector3[] lastLightColors;
    [HideInInspector] public Vector3 lastViewerPos = new Vector3(float.MaxValue, 0, 0);

#if UNITY_EDITOR
    // ---------------------------------------------------------------------
    // Debug (Editor only): every inspector counter lives here, together with every write to it.
    // ---------------------------------------------------------------------
    [Header("11. Debug - Performance (Editor only)")]
    [Tooltip("Uncheck to stop measurements once tuning is finished.")]
    public bool collectMetrics = true;
    public float avgShaderUpdatesPerSecond;
    public float avgUdonMsPerFrame;

    [Header("11. Debug - Lights (Editor only)")]
    public int currentStaticLights;
    public int currentDynamicLights;
    public int currentAnimatedLights;
    public int currentSpecularsCount;
    public int sampledLightmapsCount;
    public int currentSlicesCount;
    public int currentProbesCount;
    public bool shaderWasUpdated;
    public int shaderUpdatesThisFrame;
    public int totalShaderUpdates;
    public float shaderUpdatesPerSecond;

    [Header("11. Debug - Shadows (Editor only)")]
    [Tooltip("Lights that currently own at least one allocated shadow tile (important + not important).")]
    public int debugShadowLights;
    [Tooltip("Of those, lights marked Important (always shadowed, outside the budget).")]
    public int debugShadowImportantLights;
    [Tooltip("Of those, Not Important lights (limited by the Max Shadow Tiles budget).")]
    public int debugShadowNormalLights;
    [Tooltip("Tiles allocated to NOT IMPORTANT lights this pass, against the Max Shadow Tiles budget.")]
    public int debugShadowBudgetTiles;
    [Tooltip("Active atlas tiles (their light is selected right now).")]
    public int debugShadowTiles;
    public int debugShadowWorldTiles;
    public int debugShadowPlayerTiles;
    [Tooltip("Active tiles that survived view / range culling this frame.")]
    public int debugShadowCandidateTiles;
    [Tooltip("Tiles configured on a camera this frame. Unity renders the enabled cameras later in its camera loop.")]
    public int debugShadowRendersThisFrame;
    [Tooltip("Tiles whose own refresh rate is being missed because the pool is too small. > 0 for long = add cameras, " +
             "lower maxShadowTiles / shadowCullDistance / fovCullAngle, or use TimeSliced.")]
    public int debugShadowCameraShortage;
    public int debugShadowCameraCount;
    [Tooltip("Measured average number of frames between refreshes of the same tile.")]
    public float debugShadowAverageRefreshFrames;

    private float _debugTimer;
    private int _debugUpdateCount;
    private int _debugRefreshSamples;
    private float _emaShaderUpdatesPerSecond;
    private float _emaUdonMs;
    private float _lastRateUpdateTime;
    private int _shaderUpdateCounter;
#endif

    // Internal state
    // Per-child cache (filled once in Start)
    private int _childCount;
    private bool[] _childValid;             // childLights[i] != null
    private GameObject[] _childObjects;     // avoids l.gameObject on every poll
    private Transform[] _childTransforms;
    private bool[] _childEligible;          // neither directional nor ForceVertex
    private int[] _childShadowFaces;        // tiles needed for a shadow: spot 1 (wide spot 5), area 5, point 6, baked 1
    private bool[] _childShadowPlayer;      // baked light: its shadow is the local player only (aimed frustum)
    private int[] _childShadowSlot;         // child -> first tile of its block (-1 = none), stable across re-sorts
    private float[] _childCosOuter;
    private float[] _childCosInner;
    private AudioSource[] _childAudioSources;
    private bool[] _lastEnabledState;       // enabled && activeInHierarchy as seen at the last poll/rebuild

    // Merge (indexed by merged)
    private int[] _lightToMerged = new int[0];
    private int[] _mergedToChild;
    private int[] _mergedToShader;          // merged -> shader slot (-1 = not sent)
    private float[] _mergedBaseIntensity;
    private float[] _mergedLastAnimated;

    // Sorting and slots
    private int[] _indices = new int[MAX_LIGHTS];           // slot -> merged
    private int[] _sortBaked;
    private int[] _sortRealtime;
    private float[] _sortBakedDist;
    private float[] _sortRealtimeDist;
    private int[] _slotMerged = new int[MAX_LIGHTS];        // merged actually present in each slot...
    private int[] _slotShadow = new int[MAX_LIGHTS];        // ... and its shadow slot (part of the slot identity)
    private int _lastFinalCount = -1;
    private int _lastUploadedSlotCount;

    // Shadow tile assignment (scratch)
    private int[] _childShadowStamp;    // last AssignShadowSlots pass in which this child wanted a shadow
    private int[] _childShadowRank;     // its priority in that pass (0 = closest)
    private int _shadowStamp; private bool[] _slotWantsShadow = new bool[MAX_LIGHTS];

    // Realtime lights present in a slot, tracked on every pass
    private int _liveCount;
    private int[] _liveChild = new int[MAX_LIGHTS];
    private int[] _liveMerged = new int[MAX_LIGHTS];
    private int[] _liveSlot = new int[MAX_LIGHTS];

    // Fault animation
    private int[] _animList;                // merged indices to animate, in ascending order
    private int _animCount;
    private float[] _faultStateTimer;
    private bool[] _faultIsOn;
    private float[] _panicTargetIntensity;
    private float[] _panicPhase;
    private float[] _brokenSinceToggle;

    // Audio
    private int[] _audioChildren;           // children that have an AudioSource
    private int _audioCount;
    private int _audioPlayingCount;

    // Shader upload
    private Vector4[] _shaderData = new Vector4[MAX_LIGHTS * SLOT_STRIDE + 1];
    private int _lightDataID;
    private int _diffuseStaticEnabledID;
    private int _diffuseRealtimeEnabledID;
    private int _directionalEnabledID;
    private int _realtimeShadowsEnabledID;
    private int _sssEnabledID;

    // Time / player
    private VRCPlayerApi _localPlayer;
    private Transform _thisTransform;
    private Vector3 _viewForward;
    private float _tickAccumDt;
    private float _pollAccumDt;
    private float _viewerTickTimer;
    private bool _isReady;
    private bool _mergedDirty = true;
    private bool _forceAllLightsRealtime;

    // Toggles
    private bool _diffuseStaticEnabled = true;
    private bool _diffuseRealtimeEnabled = true;
    private bool _specularEnabled = true;
    private bool _reflectionEnabled = true;
    private bool _directionalEnabled = true;    // analytic N·L on the lightmap transfer (see cginc)
    private bool _realtimeShadowsEnabled = true;
    private bool _sssEnabled = true;

    // Shadow atlas rendering state (merged from the former ShadowAtlasCaster)
    private bool _shadowReady;              // cameras + atlas created
    private bool _shadowRunning;            // _shadowReady and realtime shadows on
    private int _shadowWantedCount;         // tiles with shadowTileWanted set (0 = the whole shadow pass is skipped)
    private int _shadowRangeSig;            // bit i = slot i within shadow reach, last re-sort
    private bool[] _childShadowInRange;     // per child, written by ComputeShadowRangeSignature
    private float[] _mergedViewEdge;        // per merged: viewer distance to the light's influence-sphere edge (SortNearest)
    private float _shadowSchedAccumDt;      // SHADOW_SCHEDULE_MAX_HZ budget accumulator
    private bool _shadowSchedDue;           // force the next schedule (viewer move, light move, enable)
    private int[] _wantedTiles = new int[MAX_SHADOW_TILES];   // compact list of wanted tiles (AssignShadowSlots)

    private int _shadowMapID;
    private int _shadowDataID;
    private int _atlasParamsID;
    private int _depthBiasID;
    private int _normalBiasID;

    // Compact camera pool. Invariant: camera enabled <=> _poolCurrentMask != 0.
    private Camera[] _poolCameras;
    private Transform[] _poolTransforms;
    private int[] _poolWorldMask;
    private int[] _poolPlayerMask;
    private int[] _poolCurrentMask;
    private int[] _camTile;                 // tile each camera is configured for (-1 = none)
    private int _poolCount;

    // Per-light shadow cache. Static part: RefreshShadowLightCache() if spot angle or range changes at runtime.
    private float[] _lightSpotFov;
    private float[] _lightFar;
    private float[] _lightInvDepthLen;
    // Per-light, per-frame (filled lazily by RefreshLightFrameData)
    private int[] _lightFrame;
    private bool[] _lightMoved;
    private Vector3[] _lightPos;
    private Quaternion[] _lightRot;
    private Vector3[] _lightAxisX;
    private Vector3[] _lightAxisY;
    private Vector3[] _lightAxisZ;
    private float[] _lightViewDist;

    // Per-tile
    private float[] _tileX = new float[MAX_SHADOW_TILES];
    private float[] _tileY = new float[MAX_SHADOW_TILES];
    private Quaternion[] _faceRot = new Quaternion[7];
    private float _tileW;
    private float _tileH;
    private float _tileHalfW;
    private float _tileHalfH;
    private Vector4[] _shadowData = new Vector4[MAX_SHADOW_TILES * SHADOW_DATA_STRIDE];
    private int[] _renderedKey = new int[MAX_SHADOW_TILES];        // key whose depth sits in the tile (-1 = nothing valid)
    private bool[] _tileDirty = new bool[MAX_SHADOW_TILES];        // light moved / changed since the last render
    private int[] _lastRenderFrame = new int[MAX_SHADOW_TILES];
    private int[] _cand = new int[MAX_SHADOW_TILES];
    private float[] _candScore = new float[MAX_SHADOW_TILES];

    // Viewer / player (one read per frame, see ReadViewer)
    private int _frameId;
    private int _viewerStamp = -1;
    private Vector3 _viewerPos;
    private float _viewFovCached = -1f;
    private float _viewHalfAngle = 3.1416f;
    private float _viewCos = -1f;
    private float _viewSin = 0f;
    private int _playerFrame = -1;
    private Vector3 _playerCenter;
    private float _playerRadius;

    // Cone-cull hysteresis state (SortNearest): per child, true while the light survived the last
    // sort pass (kept at the margin). Reset by BuildMergedGroups when the light is not selected.
    private bool[] _childKeptLastSort;


    // Initialization
    public void MarkDirty()
    {
        _mergedDirty = true;
        _lastFinalCount = -1;
    }

#if !COMPILER_UDONSHARP && UNITY_EDITOR
    public static event System.Action EditorPreviewRefreshRequested;

    private void OnValidate()
    {
        if (childLights == null) return;
        ValidateChildArrays();

        // Play mode: any inspector edit (fault state, realtime flag, group mask, parameters...) must
        // trigger a rebuild so the change is visible without restarting. QueuePreviewRefresh only
        // refreshes the edit-mode preview.
        if (Application.isPlaying)
        {
            MarkDirty();
            ForceRefresh();
        }

        QueuePreviewRefresh();
        LightingManagerEvents.RaisePreviewRefresh();
    }
#endif

    void Start()
    {
        _localPlayer = Networking.LocalPlayer;
        _thisTransform = transform;

        _lightDataID = VRCShader.PropertyToID("_UdonLightData");
        _directionalEnabledID = VRCShader.PropertyToID("_UdonDirectionalEnabled");
        _diffuseStaticEnabledID = VRCShader.PropertyToID("_UdonDiffuseStaticEnabled");
        _diffuseRealtimeEnabledID = VRCShader.PropertyToID("_UdonDiffuseRealtimeEnabled");
        _realtimeShadowsEnabledID = VRCShader.PropertyToID("_UdonRealtimeShadowsEnabled");
        _sssEnabledID = VRCShader.PropertyToID("_UdonSSSEnabled");

        for (int i = 0; i < MAX_LIGHTS; i++) { _slotMerged[i] = -1; _slotShadow[i] = -1; }

        // Allocated here (not by a field initializer) so an older serialized length can never survive
        shadowTileKey = new int[MAX_SHADOW_TILES];
        for (int i = 0; i < MAX_SHADOW_TILES; i++) shadowTileKey[i] = -1;

        shadowTileWanted = new bool[MAX_SHADOW_TILES];
        UploadStaticGlobals();

        ValidateChildArrays();
        _childCount = (childLights != null) ? childLights.Length : 0;
        CacheChildData();
        AllocateMergeBuffers();
        AllocatePhysicalAnimState();
        InitShadowSystem();

#if UNITY_EDITOR
        _lastRateUpdateTime = Time.realtimeSinceStartup;
        LogSetupSummary();
#endif
    }

    // Globals that do not change during the session (sent once)
    private void UploadStaticGlobals()
    {
        int layerArrayID = VRCShader.PropertyToID("_UdonLightmapArray");
        int cookieArrayID = VRCShader.PropertyToID("_UdonCookieArray");
        int reflectionArrayID = VRCShader.PropertyToID("_UdonReflectionProbeArray");
        int reflectionValidID = VRCShader.PropertyToID("_UdonReflectionArrayValid");

#if UNITY_ANDROID
            Texture2DArray layerArray = lightLayerArrayQuest;
#else
        Texture2DArray layerArray = lightLayerArrayPC;
#endif
        _forceAllLightsRealtime = layerArray == null;
        if (layerArray != null)
        {
            VRCShader.SetGlobalTexture(layerArrayID, layerArray);
            VRCShader.SetGlobalVector(VRCShader.PropertyToID("_UdonLightmapArray_TexelSize"),
                new Vector4(1f / layerArray.width, 1f / layerArray.height, layerArray.width, layerArray.height));
        }
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonLightmapArrayValid"), layerArray != null ? 1f : 0f);

        if (cookieArray != null) VRCShader.SetGlobalTexture(cookieArrayID, cookieArray);
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonCookieArrayValid"), cookieArray != null ? 1f : 0f);

#if UNITY_ANDROID
            VRCShader.SetGlobalTexture(reflectionArrayID, reflectionProbeArrayQuest);
            VRCShader.SetGlobalFloat(reflectionValidID, reflectionProbeArrayQuest != null ? 1f : 0f);
#else
        VRCShader.SetGlobalTexture(reflectionArrayID, reflectionProbeArrayPC);
        VRCShader.SetGlobalFloat(reflectionValidID, reflectionProbeArrayPC != null ? 1f : 0f);
#endif
        if (reflectionProbeData != null && reflectionProbeData.Length > 0)
            VRCShader.SetGlobalVectorArray(VRCShader.PropertyToID("_UdonReflectionProbeData"), reflectionProbeData);
        if (reflectionProbeHDR != null && reflectionProbeHDR.Length > 0)
            VRCShader.SetGlobalVectorArray(VRCShader.PropertyToID("_UdonReflectionProbeHDR"), reflectionProbeHDR);
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonReflectionProbeCount"), (float)reflectionProbeCount);
#if UNITY_EDITOR
        currentProbesCount = reflectionProbeCount;
#endif
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonReflectionProbeMaxMip"), reflectionProbeMaxMip);

        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonLightmapSliceOffset"), (float)lightmapGroupCount);
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonLODDistanceNear"), lodDistanceNear);
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonLODDistanceFar"), lodDistanceFar);
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonLODMaxMip"), lodAtFar);
        VRCShader.SetGlobalFloat(VRCShader.PropertyToID("_UdonSpecCameraFadeEnd"), specCameraFadeEnd);

        VRCShader.SetGlobalFloat(_diffuseStaticEnabledID, _diffuseStaticEnabled ? 1f : 0f);
        VRCShader.SetGlobalFloat(_diffuseRealtimeEnabledID, _diffuseRealtimeEnabled ? 1f : 0f);
        VRCShader.SetGlobalFloat(_directionalEnabledID, _directionalEnabled ? 1f : 0f);
        VRCShader.SetGlobalFloat(_realtimeShadowsEnabledID, _realtimeShadowsEnabled ? 1f : 0f);
        VRCShader.SetGlobalFloat(_sssEnabledID, _sssEnabled ? 1f : 0f);

        PushMeshArrayGlobals();
    }

    private bool IsEffectivelyRealtime(int childIndex)
    {
        return _forceAllLightsRealtime || childLightIsRealtime[childIndex];
    }

    // Mesh array and material table globals. Set once at Start, never rewritten at runtime.
    private void PushMeshArrayGlobals()
    {
#if UNITY_ANDROID
    Texture2DArray meshDiffuse    = diffuseArrayQuest;
    Texture2DArray meshNormal    = normalArrayQuest;
    Texture2DArray meshMetallic  = metallicArrayQuest;
    Texture2DArray meshRoughness = roughnessArrayQuest;
    Texture2DArray meshEmission  = emissionArrayQuest;
#else
        Texture2DArray meshDiffuse = diffuseArrayPC;
        Texture2DArray meshNormal = normalArrayPC;
        Texture2DArray meshMetallic = metallicArrayPC;
        Texture2DArray meshRoughness = roughnessArrayPC;
        Texture2DArray meshEmission = emissionArrayPC;
#endif

#if UNITY_EDITOR
        Debug.Log($"[ID] Diffuse={VRCShader.PropertyToID("_UdonDiffuseArray")} " +
                  $"Normal={VRCShader.PropertyToID("_UdonNormalArray")} " +
                  $"Metallic={VRCShader.PropertyToID("_UdonMetallicArray")} " +
                  $"Roughness={VRCShader.PropertyToID("_UdonRoughnessArray")} " +
                  $"Emission={VRCShader.PropertyToID("_UdonEmissionArray")} " +
                  $"Table={VRCShader.PropertyToID("_UdonMaterialTable")}");
#endif

        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonDiffuseArray"), meshDiffuse);
        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonNormalArray"), meshNormal);
        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonMetallicArray"), meshMetallic);
        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonRoughnessArray"), meshRoughness);
        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonEmissionArray"), meshEmission);
        VRCShader.SetGlobalTexture(VRCShader.PropertyToID("_UdonMaterialTable"), materialTable);
        // Unity does not populate _TexelSize for a global texture: without it, _UdonMaterialRow always reads column 0.
        if (materialTable != null)
            VRCShader.SetGlobalVector(VRCShader.PropertyToID("_UdonMaterialTable_TexelSize"),
                new Vector4(1f / materialTable.width, 1f / materialTable.height, materialTable.width, materialTable.height));
    }

    // Everything computed once per child: references, eligibility, angles, audio, reference state.
    private void CacheChildData()
    {
        int n = _childCount;
        _childValid = new bool[n];
        _childObjects = new GameObject[n];
        _childTransforms = new Transform[n];
        _childEligible = new bool[n];
        _childShadowFaces = new int[n];
        _childShadowPlayer = new bool[n];
        _childShadowSlot = new int[n];
        _childShadowStamp = new int[n];
        _childShadowRank = new int[n];
        _childShadowInRange = new bool[n];
        _childCosOuter = new float[n];
        _childCosInner = new float[n];
        _childAudioSources = new AudioSource[n];
        _lastEnabledState = new bool[n];
        _childKeptLastSort = new bool[n];
        _audioChildren = new int[n];
        _audioCount = 0;

        lastLightPositions = new Vector3[n];
        lastLightRotations = new Quaternion[n];
        lastLightIntensities = new float[n];
        lastLightColors = new Vector3[n];

        for (int i = 0; i < n; i++)
        {
            _childShadowSlot[i] = -1;

            Light l = childLights[i];
            if (l == null) continue;

            GameObject go = l.gameObject;
            Transform t = l.transform;
            _childValid[i] = true;
            _childObjects[i] = go;
            _childTransforms[i] = t;
            _childEligible[i] = !(l.type == LightType.Directional || l.renderMode == LightRenderMode.ForceVertex);

            float cosOuter = ComputeCosOuter(l.type, l.spotAngle);
            _childCosOuter[i] = cosOuter;
            _childCosInner[i] = ComputeCosInner(cosOuter);

            // Shadow coverage follows the diffuse: spot cone, area front hemisphere, point full sphere
            int lightTypeInt = GetLightTypeInt(cosOuter);
            // Baked light: the lightmap already holds the world shadows; only the local player is added,
            // with one frustum aimed at the player whatever the light type.
            _childShadowPlayer[i] = !IsEffectivelyRealtime(i);
            if (_childShadowPlayer[i]) _childShadowFaces[i] = 1;
            else if (lightTypeInt == 0) _childShadowFaces[i] = 6;
            else if (lightTypeInt == 2 || cosOuter < WIDE_SPOT_COS) _childShadowFaces[i] = 5;
            else _childShadowFaces[i] = 1;

            AudioSource src = l.GetComponent<AudioSource>();
            _childAudioSources[i] = src;
            if (src != null) { _audioChildren[_audioCount] = i; _audioCount++; }

            _lastEnabledState[i] = l.enabled && go.activeInHierarchy;

            lastLightPositions[i] = t.position;
            lastLightRotations[i] = t.rotation;
            lastLightIntensities[i] = l.intensity;
            Color c = l.color;
            lastLightColors[i] = new Vector3(c.r, c.g, c.b);
        }
    }

    private void AllocateMergeBuffers()
    {
        int cap = _childCount;

        mergedPos = new Vector4[cap];
        mergedCol = new Vector4[cap];
        mergedRight = new Vector4[cap];
        mergedUp = new Vector4[cap];
        mergedDir = new Vector4[cap];
        mergedBakedCol = new Vector4[cap];
        mergedLayerSlice = new int[cap];
        mergedDiffuseEnabled = new bool[cap];
        mergedSpecularEnabled = new bool[cap];
        mergedFaultState = new LightFaultState[cap];
        mergedGroupMask = new int[cap];
        mergedCastShadow = new bool[cap];
        mergedCookieSlice = new int[cap];
        mergedCosInner = new float[cap];
        mergedRange = new float[cap];
        mergedToShadowSlot = new int[cap];
        _mergedViewEdge = new float[cap];

        _lightToMerged = new int[cap];
        _mergedToChild = new int[cap];
        _mergedToShader = new int[cap];
        _mergedBaseIntensity = new float[cap];
        _mergedLastAnimated = new float[cap];

        // Sized on the number of lights (no longer on MAX_LIGHTS): no overflow with more than 32 lights
        _animList = new int[cap];
        _sortBaked = new int[cap];
        _sortRealtime = new int[cap];
        _sortBakedDist = new float[cap];
        _sortRealtimeDist = new float[cap];

        for (int i = 0; i < cap; i++)
        {
            mergedLayerSlice[i] = -1;
            mergedDiffuseEnabled[i] = true;
            mergedSpecularEnabled[i] = true;
            mergedFaultState[i] = LightFaultState.Normal;
            mergedGroupMask[i] = ~0;
            mergedCastShadow[i] = false;
            mergedCookieSlice[i] = -1;
            mergedCosInner[i] = -1f;
            mergedRange[i] = 0f;
            mergedToShadowSlot[i] = -1;

            _lightToMerged[i] = -1;
            _mergedToChild[i] = -1;
            _mergedToShader[i] = -1;
            _mergedBaseIntensity[i] = 1f;
            _mergedLastAnimated[i] = -1f;
        }
    }

    private void AllocatePhysicalAnimState()
    {
        int cap = _childCount;
        _faultStateTimer = new float[cap];
        _faultIsOn = new bool[cap];
        _faultIntensity = new float[cap];
        _panicTargetIntensity = new float[cap];
        _panicPhase = new float[cap];
        _brokenSinceToggle = new float[cap];

        for (int i = 0; i < cap; i++)
        {
            _faultStateTimer[i] = Random.Range(0f, 1f);
            _faultIsOn[i] = true;
            _faultIntensity[i] = 1f;
            _panicTargetIntensity[i] = (childLightPanicIntensityMax != null && i < childLightPanicIntensityMax.Length)
                ? childLightPanicIntensityMax[i] : 1.2f;
            _panicPhase[i] = Random.Range(0f, Mathf.PI * 2f);
            _brokenSinceToggle[i] = 999f;
        }

        liveIntensityMul = new float[cap];
        liveColorOverride = new Vector4[cap];
        for (int i = 0; i < cap; i++) liveIntensityMul[i] = 1f;
    }

    // Resizing of the inspector arrays (one overload per type: no generics in U#)
    private Texture2D[] ResizeOrDefault(Texture2D[] arr, int cap, Texture2D def)
    {
        if (arr != null && arr.Length == cap) return arr;
        Texture2D[] r = new Texture2D[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }
    private bool[] ResizeOrDefault(bool[] arr, int cap, bool def)
    {
        if (arr != null && arr.Length == cap) return arr;
        bool[] r = new bool[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }
    private Vector3[] ResizeOrDefault(Vector3[] arr, int cap, Vector3 def)
    {
        if (arr != null && arr.Length == cap) return arr;
        Vector3[] r = new Vector3[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }
    private int[] ResizeOrDefault(int[] arr, int cap, int def)
    {
        if (arr != null && arr.Length == cap) return arr;
        int[] r = new int[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }
    private float[] ResizeOrDefault(float[] arr, int cap, float def)
    {
        if (arr != null && arr.Length == cap) return arr;
        float[] r = new float[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }
    private LightFaultState[] ResizeOrDefault(LightFaultState[] arr, int cap, LightFaultState def)
    {
        if (arr != null && arr.Length == cap) return arr;
        LightFaultState[] r = new LightFaultState[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }
    private Vector2[] ResizeOrDefault(Vector2[] arr, int cap, Vector2 def)
    {
        if (arr != null && arr.Length == cap) return arr;
        Vector2[] r = new Vector2[cap];
        int c = (arr != null) ? Mathf.Min(arr.Length, cap) : 0;
        if (c > 0) System.Array.Copy(arr, r, c);
        for (int i = c; i < cap; i++) r[i] = def;
        return r;
    }

    private void ValidateChildArrays()
    {
        int cap = (childLights != null) ? childLights.Length : 0;
        childLightHalfExtents = ResizeOrDefault(childLightHalfExtents, cap, new Vector2(0.01f, 0.01f));
        childLightSourceRadius = ResizeOrDefault(childLightSourceRadius, cap, 0.05f);
        childLightIsRealtime = ResizeOrDefault(childLightIsRealtime, cap, true);
        childLightBakedColors = ResizeOrDefault(childLightBakedColors, cap, Vector3.one);
        childLightLayerSlices = ResizeOrDefault(childLightLayerSlices, cap, -1);
        childLightDiffuseEnabled = ResizeOrDefault(childLightDiffuseEnabled, cap, true);
        childLightSpecularDistance = ResizeOrDefault(childLightSpecularDistance, cap, true);

        if (childLightCastsShadow == null || childLightCastsShadow.Length != cap)
        {
            bool[] resized = new bool[cap];
            int copyLen = (childLightCastsShadow != null) ? Mathf.Min(childLightCastsShadow.Length, cap) : 0;
            if (copyLen > 0) System.Array.Copy(childLightCastsShadow, resized, copyLen);
            for (int i = copyLen; i < cap; i++)
                resized[i] = (childLights[i] != null) && (childLights[i].shadows != LightShadows.None);
            childLightCastsShadow = resized;
        }

        childLightShadowImportant = ResizeOrDefault(childLightShadowImportant, cap, false);

        childLightFaultState = ResizeOrDefault(childLightFaultState, cap, LightFaultState.Normal);
        childLightGroupIndex = ResizeOrDefault(childLightGroupIndex, cap, ~0);

        childLightBrokenOnMin = ResizeOrDefault(childLightBrokenOnMin, cap, 0.01f);
        childLightBrokenOnMax = ResizeOrDefault(childLightBrokenOnMax, cap, 1.5f);
        childLightBrokenOffMin = ResizeOrDefault(childLightBrokenOffMin, cap, 0.5f);
        childLightBrokenOffMax = ResizeOrDefault(childLightBrokenOffMax, cap, 2.0f);
        childLightBrokenOnIntensity = ResizeOrDefault(childLightBrokenOnIntensity, cap, 0.8f);
        childLightBrokenNoiseAmount = ResizeOrDefault(childLightBrokenNoiseAmount, cap, 0.4f);
        childLightBrokenEmber = ResizeOrDefault(childLightBrokenEmber, cap, 0.02f);
        childLightBrokenSputter = ResizeOrDefault(childLightBrokenSputter, cap, 0.7f);
        childLightBrokenFadeSpeed = ResizeOrDefault(childLightBrokenFadeSpeed, cap, 6f);
        childLightPanicSpeed = ResizeOrDefault(childLightPanicSpeed, cap, 0.5f);
        childLightPanicIntensityMin = ResizeOrDefault(childLightPanicIntensityMin, cap, 0.1f);
        childLightPanicIntensityMax = ResizeOrDefault(childLightPanicIntensityMax, cap, 1.2f);

        childLightPanicNoiseAmount = ResizeOrDefault(childLightPanicNoiseAmount, cap, 0.7f);
        childLightPanicGhostRate = ResizeOrDefault(childLightPanicGhostRate, cap, 0.5f);
        childLightPanicEmber = ResizeOrDefault(childLightPanicEmber, cap, 0.03f);

        childLightCookieTexture = ResizeOrDefault(childLightCookieTexture, cap, null);
        childLightCookieSlice = ResizeOrDefault(childLightCookieSlice, cap, -1);

        if (childLightAudioClipOverride == null || childLightAudioClipOverride.Length != cap)
        {
            AudioClip[] tmp = new AudioClip[cap];
            int copyLen = (childLightAudioClipOverride != null)
                ? Mathf.Min(childLightAudioClipOverride.Length, cap) : 0;
            if (copyLen > 0) System.Array.Copy(childLightAudioClipOverride, tmp, copyLen);
            childLightAudioClipOverride = tmp;
        }
        _isReady = cap > 0;
    }

    // Lifecycle
    void OnEnable()
    {
        if (_shadowReady && _realtimeShadowsEnabled) EnableShadowSystem();
        if (_isReady) PushMeshArrayGlobals();
        if (_localPlayer == null) return;
        // Lights may have changed while the manager was disabled: rebuild everything.
        // Shadow tiles stay assigned per child: AssignShadowSlots frees the ones that are no longer valid.
        _mergedDirty = true;
        _lastFinalCount = -1;
        _viewerTickTimer = 0f;
        _shadowSchedAccumDt = 0f;
        _shadowSchedDue = true;
        lastViewerPos = new Vector3(float.MaxValue, 0, 0);
    }

    void OnDisable()
    {
        DisableShadowSystem();   // cameras are separate GameObjects: they must not keep rendering without the manager
        _shaderData[0] = new Vector4(0f, 0f, _reflectionEnabled ? 1f : 0f, _specularEnabled ? 1f : 0f);
        for (int i = 1; i < _shaderData.Length; i++) _shaderData[i] = Vector4.zero;
        VRCShader.SetGlobalVectorArray(_lightDataID, _shaderData);
        _lastFinalCount = 0;
        for (int i = 0; i < MAX_LIGHTS; i++) { _slotMerged[i] = -1; _slotShadow[i] = -1; }

        if (_childAudioSources != null)
            for (int k = 0; k < _audioCount; k++)
                _childAudioSources[_audioChildren[k]].Stop();
        _audioPlayingCount = 0;
    }

    // Live modulation API (used by LightRaveController)
    // Write liveIntensityMul[child] / liveColorOverride[child], then call PushLiveModulation() once.
    // Cheap: re-derives the live colour of the sent slots from the merged data and uploads. No rebuild, no sort.
    public void SetLiveModulationActive(bool active)
    {
        if (!_isReady || liveIntensityMul == null) return;
        if (!active && _liveModActive)
        {
            for (int i = 0; i < liveIntensityMul.Length; i++)
            {
                liveIntensityMul[i] = 1f;
                liveColorOverride[i] = Vector4.zero;
            }
            UploadLightData();   // flag still set: writes the identity back into the slots
        }
        _liveModActive = active;
    }

    public void PushLiveModulation()
    {
        if (!_isReady || !_liveModActive) return;
        UploadLightData();
    }

    private void ApplyLiveModulation()
    {
        int n = _lastUploadedSlotCount;
        for (int s = 0; s < n; s++)
        {
            int mi = _slotMerged[s];
            if (mi < 0) continue;
            int li = _mergedToChild[mi];

            Vector4 c = mergedCol[mi];
            // Fault animation (if any) already wrote its own intensity for this light: start from it.
            float inten = (_mergedLastAnimated[mi] >= 0f) ? _mergedLastAnimated[mi] : c.w;
            inten *= liveIntensityMul[li];

            Vector4 o = liveColorOverride[li];
            _shaderData[s * SLOT_STRIDE + 2] = new Vector4(
                Mathf.Lerp(c.x, o.x, o.w),
                Mathf.Lerp(c.y, o.y, o.w),
                Mathf.Lerp(c.z, o.z, o.w),
                inten);
        }
    }

    // Immediate re-sort (no rebuild): call after a global setting change.
    public void ForceRefresh()
    {
        _lastFinalCount = -1;
        _viewerTickTimer = VIEWER_UPDATE_INTERVAL;
        Tick(UPDATE_INTERVAL);
        _tickAccumDt = 0f;
    }

    // Immediate rebuild + re-sort: call after enabling/disabling a light.
    public void OnLightsChanged()
    {
        _mergedDirty = true;
        ForceRefresh();
    }

    // Runtime fault state change: rebuilds the merge so the new state is picked up immediately
    // (adds/removes the light from _liveList and _animList as needed).
    public void SetFaultState(int childIndex, LightFaultState state)
    {
        if (childLightFaultState == null) return;
        if (childIndex < 0 || childIndex >= childLightFaultState.Length) return;
        childLightFaultState[childIndex] = state;
        MarkDirty();
    }

    private void RefreshRealtimeMergedTransforms()
    {
        for (int i = 0; i < mergedCount; i++)
        {
            int li = _mergedToChild[i];
            if (!IsEffectivelyRealtime(li)) continue;

            Transform t = _childTransforms[li];
            Vector3 pos = t.position;
            Vector3 fwd = t.forward;
            Vector3 right = t.right;
            Vector3 up = t.up;

            mergedPos[i] = new Vector4(pos.x, pos.y, pos.z, mergedPos[i].w);
            mergedDir[i] = new Vector4(fwd.x, fwd.y, fwd.z, mergedDir[i].w);
            mergedRight[i] = new Vector4(right.x, right.y, right.z, mergedRight[i].w);
            mergedUp[i] = new Vector4(up.x, up.y, up.z, mergedUp[i].w);
        }
    }

    // Main loop
    public override void PostLateUpdate()
    {
#if UNITY_EDITOR
        float startTime = collectMetrics ? Time.realtimeSinceStartup : 0f;
        shaderWasUpdated = false;
        shaderUpdatesThisFrame = 0;
#endif
        if (!_isReady) return;

        _frameId++;
        float dt = Time.deltaTime;
        _tickAccumDt += dt;
        _viewerTickTimer += dt;

        bool lightsChanged = false;
        _pollAccumDt += dt;
        if (_pollAccumDt >= enabledPollInterval)
        {
            _pollAccumDt = 0f;
            lightsChanged = PollEnabledStates();
            if (!lightsChanged && _shadowRunning) lightsChanged = PollShadowProjection();
        }

        if (lightsChanged)
        {
            _mergedDirty = true;
            ForceRefresh();
            _shadowSchedDue = true;   // the light set changed: schedule the atlas immediately
        }
        else
        {
            bool needsResort = _viewerTickTimer >= VIEWER_UPDATE_INTERVAL || _lastFinalCount < 0;
            bool intervalElapsed = _tickAccumDt >= UPDATE_INTERVAL;

            if (_mergedDirty || _animCount > 0 || needsResort)
            {
                if (intervalElapsed || needsResort)
                {
                    Tick(_tickAccumDt);
                    _tickAccumDt = 0f;
                }
            }
            else if (intervalElapsed)
            {
                // Fast path: only the realtime lights present in a slot are re-read. A real change
                // (a light moved/colored) uploads immediately; a still world pays the reads but
                // not the SetGlobalVectorArray of the 257-vector array.
                if (UpdateLiveData()) UploadLightData();
                _tickAccumDt = 0f;
            }
        }

        // Shadow tiles are scheduled at a capped rate (SHADOW_SCHEDULE_MAX_HZ): the atlas refresh
        // itself is time-sliced in FRAMES, so scheduling above that only re-arms cameras for tiles
        // that are not due. A viewer or light movement forces the next schedule immediately.
        // Between two scheduled passes the pool cameras are DISABLED (one render per configuration):
        // an enabled camera would re-render its tile on every Unity frame until the next pass, which
        // is what multiplied the GPU shadow cost at high frame rates (300 fps -> 150 with shadows).
        if (_shadowRunning)
        {
            _shadowSchedAccumDt += dt;
            if (_shadowSchedDue || _shadowSchedAccumDt >= 1f / SHADOW_SCHEDULE_MAX_HZ)
            {
                _shadowSchedAccumDt = 0f;
                _shadowSchedDue = false;
                RenderShadows();
            }
            else
            {
                // One-shot: a camera configured by the last scheduled pass has rendered once (the
                // frame it was enabled in); kill it before Unity's camera loop runs again.
                IdleCameras(0);
            }
        }
#if UNITY_EDITOR
        else debugShadowRendersThisFrame = 0;

        if (collectMetrics) UpdateMetrics(startTime, dt);
#endif
    }

    // true as soon as a light has changed active state since the last rebuild.
    // The rebuild resyncs _lastEnabledState for all lights, so there is no need to continue the loop.
    private bool PollEnabledStates()
    {
        for (int i = 0; i < _childCount; i++)
        {
            if (!_childValid[i]) continue;
            bool cur = childLights[i].enabled && _childObjects[i].activeInHierarchy;
            if (cur != _lastEnabledState[i]) return true;
        }
        return false;
    }

    // Per-light shadow projection cache sweep, run with the enabled-state poll (enabledPollInterval).
    // RefreshShadowLightCache re-reads spotAngle and range of every child; if one of them animates at
    // runtime (dimmer, opening cone), the shadow cameras keep the OLD far plane and fov until the next
    // manual call: the shadow becomes wrong or vanishes at the cone edge. The sweep detects a changed
    // angle/range and refreshes the cache (the tiles are then flagged dirty by the refresh itself).
    // One extra read of two floats per light per poll: negligible against the transform reads.
    private bool PollShadowProjection()
    {
        bool changed = false;
        for (int i = 0; i < _childCount; i++)
        {
            if (!_childValid[i]) continue;
            Light l = childLights[i];
            float far = Mathf.Max(l.range, shadowNearPlane + 0.01f);
            if (_lightSpotFov[i] != l.spotAngle || _lightFar[i] != far)
            {
                changed = true;
                break;
            }
        }
        if (changed) RefreshShadowLightCache();
        return changed;
    }

    private void UploadLightData()
    {
        if (_liveModActive) ApplyLiveModulation();
        VRCShader.SetGlobalVectorArray(_lightDataID, _shaderData);
#if UNITY_EDITOR
        _shaderUpdateCounter++;
        shaderWasUpdated = true;
        shaderUpdatesThisFrame++;
        totalShaderUpdates++;
        _debugUpdateCount++;
#endif
    }

#if UNITY_EDITOR
    private void UpdateMetrics(float startTime, float dt)
    {
        float now = Time.realtimeSinceStartup;
        float decay = 1f - Mathf.Exp(-dt / SMOOTHING_HALF_LIFE);

        _emaUdonMs += ((now - startTime) * 1000f - _emaUdonMs) * decay;
        avgUdonMsPerFrame = _emaUdonMs;

        float rateInterval = now - _lastRateUpdateTime;
        if (rateInterval > 0.5f)
        {
            float rate = _shaderUpdateCounter / rateInterval;
            _shaderUpdateCounter = 0;
            _lastRateUpdateTime = now;

            _emaShaderUpdatesPerSecond += (rate - _emaShaderUpdatesPerSecond) * decay;
            avgShaderUpdatesPerSecond = _emaShaderUpdatesPerSecond;
        }

        _debugTimer += dt;
        if (_debugTimer >= 1.0f)
        {
            float currentRate = _debugUpdateCount / _debugTimer;
            shaderUpdatesPerSecond = Mathf.Lerp(shaderUpdatesPerSecond, currentRate, 0.1f);
            _debugTimer = 0f;
            _debugUpdateCount = 0;
        }
    }
#endif

    public void Tick(float dt)
    {
        if (!_isReady) return;

        bool mergedRebuilt = false;
        if (_mergedDirty) { BuildMergedGroups(); _mergedDirty = false; mergedRebuilt = true; }

        // Sorting (and everything that depends on it) is only redone every VIEWER_UPDATE_INTERVAL
        // or after a rebuild; in between, _indices and the slot maps remain valid.
        bool viewerDue = mergedRebuilt || _viewerTickTimer >= VIEWER_UPDATE_INTERVAL || _lastFinalCount < 0;
        bool shadowRangeChanged = false;
        int finalCount = _lastFinalCount;
        if (viewerDue)
        {
            _viewerTickTimer = 0f;

            ReadViewer();   // one head read per frame, shared with the shadow scheduling
            Vector3 viewerPos = _viewerPos;

            finalCount = SortNearest(viewerPos);
            lastViewerPos = viewerPos;
            RebuildSlotMaps(finalCount);

            // Shadow reach can change without any change of slot order (the viewer just walked away).
            int rangeSig = ComputeShadowRangeSignature(finalCount);
            if (rangeSig != _shadowRangeSig)
            {
                _shadowRangeSig = rangeSig;
                shadowRangeChanged = true;
                _shadowSchedDue = true;   // a tile gained or lost its shadow: re-schedule the atlas now
            }
#if UNITY_EDITOR
            UpdateEditorStats(finalCount, viewerPos);
#endif
        }

        bool isDirty = mergedRebuilt || finalCount != _lastFinalCount;
        if (!isDirty && viewerDue)
        {
            for (int i = 0; i < finalCount; i++)
                if (_indices[i] != _slotMerged[i]) { isDirty = true; break; }
        }

        if (isDirty || shadowRangeChanged)
        {
            AssignShadowSlots(finalCount);
            FillUploadBuffers(finalCount);
            _shadowSchedDue = true;   // tile ownership may have changed: re-schedule the atlas
        }

        bool liveChanged = UpdateLiveData();
        bool animated = TickPhysicalAnimation(dt);
        if (mergedRebuilt || _animCount > 0 || _audioPlayingCount > 0) TickAudio();

        if (isDirty || shadowRangeChanged || animated || liveChanged) UploadLightData();

        _lastFinalCount = finalCount;
    }

    // Merge / sort / upload
    public void BuildMergedGroups()
    {
        if (!_isReady || mergedPos == null) return;

        mergedCount = 0;
        _animCount = 0;
        _liveCount = 0;
        _lastFinalCount = -1;   // merged indices have just changed: the next Tick must re-sort
                                // Merged indices are recompacted: the "what each slot contains" cache is stale.
        for (int i = 0; i < MAX_LIGHTS; i++) { _slotMerged[i] = -1; _slotShadow[i] = -1; }
        if (_childKeptLastSort != null)
            for (int i = 0; i < _childKeptLastSort.Length; i++) _childKeptLastSort[i] = false;

        for (int li = 0; li < _childCount; li++)
        {
            _lightToMerged[li] = -1;
            if (!_childValid[li]) continue;

            Light l = childLights[li];
            bool active = l.enabled && _childObjects[li].activeInHierarchy;
            _lastEnabledState[li] = active;
            if (!active || !_childEligible[li]) continue;

            int mi = mergedCount;
            Transform t = _childTransforms[li];
            bool isRealtime = IsEffectivelyRealtime(li);
            LightFaultState faultState = childLightFaultState[li];

            // A single read per property (each Unity call is expensive in Udon)
            Vector3 pos = t.position;
            Vector3 right = t.right;
            Vector3 up = t.up;
            Vector3 fwd = t.forward;
            float liveIntensity = l.intensity;
            Color lColor = l.color;
            float intensity = (faultState == LightFaultState.Off) ? 0f : liveIntensity;
            Vector2 half = childLightHalfExtents[li];

            if (isRealtime)
            {
                // Align the reference state: UpdateLiveData will not rewrite what was just read
                lastLightPositions[li] = pos;
                lastLightRotations[li] = t.rotation;
                lastLightIntensities[li] = liveIntensity;
                lastLightColors[li] = new Vector3(lColor.r, lColor.g, lColor.b);
            }

            mergedPos[mi] = new Vector4(pos.x, pos.y, pos.z, intensity);
            mergedCol[mi] = new Vector4(lColor.r, lColor.g, lColor.b, intensity);
            mergedRight[mi] = new Vector4(right.x, right.y, right.z, half.x);
            mergedUp[mi] = new Vector4(up.x, up.y, up.z, half.y);
            mergedDir[mi] = new Vector4(fwd.x, fwd.y, fwd.z, _childCosOuter[li]);
            mergedCosInner[mi] = _childCosInner[li];
            mergedRange[mi] = l.range;
            mergedBakedCol[mi] = new Vector4(childLightSourceRadius[li], 0f, 0f, isRealtime ? 1f : 0f);
            mergedLayerSlice[mi] = childLightLayerSlices[li];
            mergedDiffuseEnabled[mi] = childLightDiffuseEnabled[li];
            mergedSpecularEnabled[mi] = childLightSpecularDistance[li];
            mergedFaultState[mi] = faultState;
            mergedGroupMask[mi] = childLightGroupIndex[li];
            mergedCastShadow[mi] = childLightCastsShadow[li];
            mergedCookieSlice[mi] = childLightCookieSlice[li];

            _mergedBaseIntensity[mi] = intensity;
            _mergedToChild[mi] = li;
            _mergedToShader[mi] = -1;
            _lightToMerged[li] = mi;

            // To animate: active faults, or gradual return to 1 after a fault.
            // An Off light is never animated (otherwise it would force a full Tick on every frame).
            if (faultState != LightFaultState.Off
                && (faultState != LightFaultState.Normal || Mathf.Abs(_faultIntensity[li] - 1f) > INTENSITY_EPSILON))
            {
                _animList[_animCount] = mi;
                _animCount++;
            }

            mergedCount++;
        }
    }

    // Candidates: baked and realtime are sorted by influence-sphere edge distance and then INTERLEAVED
    // (closest first, regardless of type), up to MAX_LIGHTS.
    // Light.range applies to the lit pixel, not to the camera: reaches below add the range to the viewer distance.
    // Distances are computed once and the sorted insertion is done on the fly.
    public int SortNearest(Vector3 viewerPos)
    {
        RefreshRealtimeMergedTransforms();

        bool diffuseGloballyOn = _diffuseStaticEnabled || _diffuseRealtimeEnabled;

        // Same view angle for diffuse and specular.
        // TWO thresholds for a hysteresis band: a light OUTSIDE the cone is culled at cosHalfFov,
        // a light that was selected last pass is only culled at the margin (CONE_CULL_ANGLE_MARGIN
        // degrees further). Without this, a light sitting on the fovCullAngle boundary flaps in and
        // out on every head turn: light + shadow pop on and off with the camera rotation.
        float halfFovRad = fovCullAngle * 0.5f * Mathf.Deg2Rad;
        float cosHalfFov = Mathf.Cos(halfFovRad);
        float cosHalfFovKept = Mathf.Cos(Mathf.Clamp(halfFovRad + CONE_CULL_ANGLE_MARGIN * Mathf.Deg2Rad, 0f, Mathf.PI));
        float coneMinBase = coneCullMinDistance;
        float coneMinKept = coneCullMinDistance + CONE_CULL_HYSTERESIS_M;

        float vx = viewerPos.x, vy = viewerPos.y, vz = viewerPos.z;
        float fx = _viewForward.x, fy = _viewForward.y, fz = _viewForward.z;

        int bakedCount = 0, realtimeCount = 0;

        for (int i = 0; i < mergedCount; i++)
        {
            if (mergedFaultState[i] == LightFaultState.Off) continue;

            int li = _mergedToChild[i];   // child index of this merged light (cone hysteresis reads it)
            bool isRealtime = IsEffectivelyRealtime(li);
            bool canDiffuse = mergedDiffuseEnabled[i] && diffuseGloballyOn;
            bool specAllowed = mergedSpecularEnabled[i] && _specularEnabled
                               && (_diffuseRealtimeEnabled || !isRealtime);
            if (!canDiffuse && !specAllowed) continue;

            Vector4 mp = mergedPos[i];
            float dx = vx - mp.x, dy = vy - mp.y, dz = vz - mp.z;
            float distSq = dx * dx + dy * dy + dz * dz;
            float dist = Mathf.Sqrt(distSq);
            float lightRange = mergedRange[i];
            _mergedViewEdge[i] = dist - lightRange;   // read by ComputeShadowRangeSignature

            // Global cap, range included: a big light slightly beyond rangeScale still lights pixels near the viewer
            if (dist > rangeScale + lightRange) continue;

            // Specular reach from the viewer: triangle inequality.
            // A specular pixel is within specCameraFadeEnd of the viewer AND within lightRange of the light,
            // so the light itself can be up to specCameraFadeEnd + lightRange away.
            float specReach = specCameraFadeEnd + specCullMargin + lightRange;
            bool withinDiffuse = canDiffuse;   // rangeScale + range already bounds it
            bool withinSpec = specAllowed && dist <= specReach;
            if (!withinDiffuse && !withinSpec) continue;

            // Cone culling, only beyond coneCullMinDistance + range (avoids popping of nearby lights).
            // Kept lights use the wider margin (hysteresis, see the thresholds above).
            float coneMin = (_childKeptLastSort[li] ? coneMinKept : coneMinBase) + lightRange;
            if (dist > coneMin)
            {
                float cosAngle = ((mp.x - vx) * fx + (mp.y - vy) * fy + (mp.z - vz) * fz) / dist;
                if (cosAngle < (_childKeptLastSort[li] ? cosHalfFovKept : cosHalfFov)) continue;
            }

            // Sort key: squared distance to the edge of the influence sphere
            float edge = Mathf.Max(0f, dist - lightRange);
            float sortKey = edge * edge + 0.01f * distSq;

            // Sorted insertion (stable: at equal key, merged order is preserved)
            if (isRealtime)
            {
                if (realtimeCount == MAX_LIGHTS)
                {
                    if (sortKey >= _sortRealtimeDist[MAX_LIGHTS - 1]) continue;
                    realtimeCount--;
                }
                int j = realtimeCount - 1;
                while (j >= 0 && _sortRealtimeDist[j] > sortKey)
                {
                    _sortRealtime[j + 1] = _sortRealtime[j];
                    _sortRealtimeDist[j + 1] = _sortRealtimeDist[j];
                    j--;
                }
                _sortRealtime[j + 1] = i;
                _sortRealtimeDist[j + 1] = sortKey;
                realtimeCount++;
            }
            else
            {
                if (bakedCount == MAX_LIGHTS)
                {
                    if (sortKey >= _sortBakedDist[MAX_LIGHTS - 1]) continue;
                    bakedCount--;
                }
                int j = bakedCount - 1;
                while (j >= 0 && _sortBakedDist[j] > sortKey)
                {
                    _sortBaked[j + 1] = _sortBaked[j];
                    _sortBakedDist[j + 1] = _sortBakedDist[j];
                    j--;
                }
                _sortBaked[j + 1] = i;
                _sortBakedDist[j + 1] = sortKey;
                bakedCount++;
            }
        }

        // Two-pointer merge: interleave by key, closest first, regardless of type.
        // At equal key, baked wins (cheaper to render).
        int count = 0;
        int bi = 0, ri = 0;
        while (count < MAX_LIGHTS && (bi < bakedCount || ri < realtimeCount))
        {
            if (bi < bakedCount && (ri >= realtimeCount || _sortBakedDist[bi] <= _sortRealtimeDist[ri]))
                _indices[count++] = _sortBaked[bi++];
            else
                _indices[count++] = _sortRealtime[ri++];
        }

        // Hysteresis bookkeeping: a light that made it into a slot this pass (or was already in one)
        // is "kept" and survives the next pass inside the wider margin. Everything else is reset,
        // so a light that walked away leaves the band instead of staying forever.
        for (int i = 0; i < mergedCount; i++) _childKeptLastSort[_mergedToChild[i]] = false;
        for (int i = 0; i < count; i++) _childKeptLastSort[_mergedToChild[_indices[i]]] = true;

        return count;
    }

    // merged -> slot, and compact list of realtime lights to track (excluding Off: their intensity is forced to 0)
    private void RebuildSlotMaps(int finalCount)
    {
        for (int i = 0; i < mergedCount; i++) _mergedToShader[i] = -1;

        _liveCount = 0;
        for (int s = 0; s < finalCount; s++)
        {
            int mi = _indices[s];
            _mergedToShader[mi] = s;

            int li = _mergedToChild[mi];
            if (IsEffectivelyRealtime(li) && mergedFaultState[mi] != LightFaultState.Off)
            {
                _liveChild[_liveCount] = li;
                _liveMerged[_liveCount] = mi;
                _liveSlot[_liveCount] = s;
                _liveCount++;
            }
        }
    }

    // Shadows
    // Turns the realtime shadow of a light on/off at runtime (only spot lights cast one).
    public void SetLightCastsShadow(int childIndex, bool castsShadow)
    {
        if (childLightCastsShadow == null || childIndex < 0 || childIndex >= childLightCastsShadow.Length) return;
        if (childLightCastsShadow[childIndex] == castsShadow) return;
        childLightCastsShadow[childIndex] = castsShadow;
        MarkDirty();
    }

    // Important = the shadow is always granted (as long as the light is selected / visible), outside the
    // maxShadowTiles budget. The RENDER side is identical to any other light (see the shadow rendering region).
    public void SetLightShadowImportant(int childIndex, bool important)
    {
        if (childLightShadowImportant == null || childIndex < 0 || childIndex >= childLightShadowImportant.Length) return;
        if (childLightShadowImportant[childIndex] == important) return;
        childLightShadowImportant[childIndex] = important;
        MarkDirty();
    }

    // Kept for existing callers (pickups): enables the shadow of this light, the others keep theirs.
    // Spot, area and point lights can all cast a shadow.
    public void SetShadowCasterLight(int childLightIndex)
    {
        SetLightCastsShadow(childLightIndex, true);
    }

    public void SetShadowCasterLightByLight(Light targetLight)
    {
        if (childLights == null) return;
        for (int i = 0; i < childLights.Length; i++)
        {
            if (childLights[i] == targetLight)
            {
                SetLightCastsShadow(i, true);
                return;
            }
        }
    }

    // Shadow blocks are PERSISTENT: a light keeps its tiles after it leaves a slot (view cull, re-sort, budget)
    // and they are only reclaimed when another light needs room. Nothing is zeroed or re-rendered because a light
    // briefly dropped out of the selection: that was the main source of flicker.
    //   shadowTileKey[tile]    = child * 8 + face, read by the shadow rendering
    //   shadowTileWanted[tile] = the owner is in a slot AND inside the maxShadowTiles budget right now
    // Block size follows what the diffuse covers: spot 1 (cone), wide spot (> 120°) and area 5 (front hemisphere),
    // point 6 (cube), baked light 1 (local player only).
    // The budget is in TILES, not in lights: spot 1, wide spot/area 5, point 6, baked 1. Counting lights would
    // make the camera load jump with the light mix (six point lights = 36 tiles); counting tiles makes the
    // camera shortage predictable from the pool size, whatever the mix.
    // Atlas full: the victim is the block unused the longest, then the farthest wanted one,
    // and a light never evicts a block that is closer than itself.
    private void AssignShadowSlots(int finalCount)
    {
        for (int i = 0; i < mergedCount; i++) mergedToShadowSlot[i] = -1;

        _shadowStamp++;
        int maxTiles = Mathf.Clamp(maxShadowTiles, 0, MAX_SHADOW_TILES);

        // 1. Who gets a shadow this pass. Slots are sorted by distance (closest first).
        //    Pass 0: IMPORTANT lights, always wanted, outside the budget.
        //    Pass 1: NOT IMPORTANT lights, the closest ones while their tiles fit in maxTiles
        //    (a single light whose block alone exceeds what is left still gets it: the budget is
        //    not a hard wall, the closest lights win and the far ones wait for the next pass).
        //    Rank = priority (0 = best): important lights always rank before the others,
        //    so a not-important light can never evict an important one.
        // IMPORTANT lights are NOT counted in tilesSpent: their tiles are outside the budget, and
        // only they can be granted when the budget is already spent (tilesSpent == 0 guard above
        // lets the single closest light through even past a 0 budget).
        int rank = 0;
        int tilesSpent = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            bool importantPass = (pass == 0);
            for (int i = 0; i < finalCount; i++)
            {
                int mi = _indices[i];
                int li = _mergedToChild[mi];
                bool important = IsShadowImportant(li);
                if (important != importantPass) continue;

                int tiles = _childShadowFaces[li];
                bool wants = mergedCastShadow[mi]
                             && mergedFaultState[mi] != LightFaultState.Off
                             && _childShadowInRange[li]      // shadowCullDistance (important lights always in range)
                             && (importantPass || tilesSpent + tiles <= maxTiles || tilesSpent == 0);
                _slotWantsShadow[i] = wants;
                if (!wants) continue;

                _childShadowStamp[li] = _shadowStamp;
                _childShadowRank[li] = rank;
                rank++;
                if (!importantPass) tilesSpent += tiles;
            }
        }

        // 2. Blocks: keep the ones that exist, allocate (evicting if needed) for the others, best rank first
        for (int pass = 0; pass < 2; pass++)
        {
            bool importantPass = (pass == 0);
            for (int i = 0; i < finalCount; i++)
            {
                if (!_slotWantsShadow[i]) continue;
                int mi = _indices[i];
                int li = _mergedToChild[mi];
                if (IsShadowImportant(li) != importantPass) continue;

                if (_childShadowSlot[li] < 0)
                {
                    int n = _childShadowFaces[li];
                    int start = FindFreeTileRun(n);
                    while (start < 0 && EvictShadowBlock(_childShadowRank[li]))
                        start = FindFreeTileRun(n);

                    if (start >= 0)
                    {
                        for (int f = 0; f < n; f++)
                            shadowTileKey[start + f] = li * 8 + (_childShadowPlayer[li] ? SHADOW_FACE_PLAYER
                                                                : (n == 1 ? SHADOW_FACE_SPOT : f));
                        _childShadowSlot[li] = start;
                    }
                }
                mergedToShadowSlot[mi] = _childShadowSlot[li];
            }
        }

        // 3. Which tiles the caster should care about this frame + compact list for RenderShadows
        // (RenderShadows then walks _wantedTiles[0.._shadowWantedCount) instead of scanning the 64
        // atlas slots: the scan runs per scheduled pass, the list is rebuilt per assign at 10 Hz).
        _shadowWantedCount = 0;
        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            int key = shadowTileKey[s];
            bool wanted = key >= 0 && _childShadowStamp[key >> 3] == _shadowStamp;
            shadowTileWanted[s] = wanted;
            if (wanted) { _wantedTiles[_shadowWantedCount] = s; _shadowWantedCount++; }
        }

#if UNITY_EDITOR
        UpdateShadowAssignmentDebug();
#endif
    }

    // Frees the block of the least useful allocated light. Unused blocks go first (longest unused first),
    // then wanted blocks farther than the requester (farthest first). false = nothing can be evicted.
    private bool EvictShadowBlock(int requesterRank)
    {
        int victim = -1;
        int victimScore = -1;
        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            int key = shadowTileKey[s];
            if (key < 0) continue;
            int li = key >> 3;

            int score;
            if (_childShadowStamp[li] == _shadowStamp)
            {
                if (_childShadowRank[li] <= requesterRank) continue;   // never evict someone closer (or itself)
                score = _childShadowRank[li];                          // wanted: 0..MAX_LIGHTS-1
            }
            else
            {
                score = 1000 + (_shadowStamp - _childShadowStamp[li]); // unused: always worse than any wanted block
            }

            if (score > victimScore)
            {
                victimScore = score;
                victim = li;
            }
        }
        if (victim < 0) return false;

        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            int key = shadowTileKey[s];
            if (key >= 0 && (key >> 3) == victim) shadowTileKey[s] = -1;
        }
        _childShadowSlot[victim] = -1;
        return true;
    }

    private bool IsShadowImportant(int li)
    {
        return childLightShadowImportant != null && li < childLightShadowImportant.Length && childLightShadowImportant[li];
    }

#if UNITY_EDITOR
    private void UpdateShadowAssignmentDebug()
    {
        debugShadowLights = 0;
        debugShadowImportantLights = 0;
        debugShadowNormalLights = 0;
        debugShadowBudgetTiles = 0;
        for (int i = 0; i < mergedCount; i++)
        {
            if (mergedToShadowSlot[i] < 0) continue;
            debugShadowLights++;
            if (IsShadowImportant(_mergedToChild[i])) debugShadowImportantLights++;
            else
            {
                debugShadowNormalLights++;
                debugShadowBudgetTiles += _childShadowFaces[_mergedToChild[i]];
            }
        }

        debugShadowTiles = 0;
        debugShadowWorldTiles = 0;
        debugShadowPlayerTiles = 0;
        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            int key = shadowTileKey[s];
            if (key < 0) continue;
            debugShadowTiles++;
            if ((key & 7) == SHADOW_FACE_PLAYER) debugShadowPlayerTiles++;
            else debugShadowWorldTiles++;
        }
    }
#endif

    // First index of n consecutive free tiles, -1 if none.
    private int FindFreeTileRun(int n)
    {
        int run = 0;
        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            if (shadowTileKey[s] >= 0) { run = 0; continue; }
            run++;
            if (run == n) return s - n + 1;
        }
        return -1;
    }

    // Only rewrites slots whose content has changed. A slot's identity = (merged, shadow slot):
    // changing the shadow caster must re-upload the old and the new one even if their index has not moved.
    private void FillUploadBuffers(int finalCount)
    {
        _shaderData[0] = new Vector4((float)finalCount, 0f, _reflectionEnabled ? 1f : 0f, _specularEnabled ? 1f : 0f);

        for (int i = 0; i < finalCount; i++)
        {
            int idx = _indices[i];
            int shadowSlot = mergedToShadowSlot[idx];
            if (_slotMerged[i] == idx && _slotShadow[i] == shadowSlot) continue;

            int b = i * SLOT_STRIDE + 1;
            Vector4 dir = mergedDir[idx];

            _shaderData[b + 0] = mergedPos[idx];
            _shaderData[b + 1] = mergedCol[idx];
            _shaderData[b + 2] = dir;
            _shaderData[b + 3] = mergedRight[idx];
            _shaderData[b + 4] = mergedUp[idx];
            _shaderData[b + 5] = mergedBakedCol[idx];
            _shaderData[b + 6] = new Vector4(
                mergedLayerSlice[idx],
                mergedDiffuseEnabled[idx] ? 1f : 0f,
                mergedSpecularEnabled[idx] ? 1f : 0f,
                (float)mergedGroupMask[idx]);
            _shaderData[b + 7] = new Vector4(
                (float)mergedCookieSlice[idx], (float)shadowSlot,
                (float)(GetLightTypeInt(dir.w) + 4 * Mathf.RoundToInt(mergedRange[idx] * RANGE_STEPS_PER_METER)),
                mergedCosInner[idx]);

            _slotMerged[i] = idx;
            _slotShadow[i] = shadowSlot;
            _mergedLastAnimated[idx] = -1f;     // forces the animated intensity to be rewritten
        }

        // Slots that have just been freed
        int clearUpTo = Mathf.Max(finalCount, _lastUploadedSlotCount);
        for (int i = finalCount; i < clearUpTo; i++)
        {
            int b = i * SLOT_STRIDE + 1;
            for (int k = 0; k < 6; k++) _shaderData[b + k] = Vector4.zero;
            _shaderData[b + 6] = new Vector4(-1f, 0f, 0f, 0f);
            _shaderData[b + 7] = new Vector4(0f, -1f, 0f, 0f);
            _slotMerged[i] = -1;
            _slotShadow[i] = -1;
        }
        _lastUploadedSlotCount = finalCount;
    }

    // Realtime lights (per-frame tracking)
    // Only walks the realtime lights present in a slot, and only rewrites what has changed.
    private bool UpdateLiveData()
    {
        bool changed = false;
        for (int k = 0; k < _liveCount; k++)
        {
            int li = _liveChild[k];
            Transform t = _childTransforms[li];
            Light l = childLights[li];

            Vector3 pos = t.position;
            Quaternion rot = t.rotation;
            float intensity = l.intensity;
            Color lColor = l.color;
            Vector3 lastCol = lastLightColors[li];

            bool posChanged = (pos - lastLightPositions[li]).sqrMagnitude > MOTION_EPSILON_SQ;
            bool rotChanged = Quaternion.Dot(rot, lastLightRotations[li]) < ROTATION_EPSILON_DOT;
            bool intChanged = Mathf.Abs(intensity - lastLightIntensities[li]) > INTENSITY_EPSILON;
            bool colChanged = Mathf.Abs(lColor.r - lastCol.x) > COLOR_EPSILON ||
                              Mathf.Abs(lColor.g - lastCol.y) > COLOR_EPSILON ||
                              Mathf.Abs(lColor.b - lastCol.z) > COLOR_EPSILON;

            if (!posChanged && !rotChanged && !intChanged && !colChanged) continue;

            changed = true;
            int mi = _liveMerged[k];
            int baseIdx = _liveSlot[k] * SLOT_STRIDE + 1;

            if (posChanged || rotChanged)
            {
                Vector3 fwd = t.forward;
                Vector3 right = t.right;
                Vector3 up = t.up;
                Vector4 oldRight = mergedRight[mi];
                Vector4 oldUp = mergedUp[mi];

                Vector4 vPos = new Vector4(pos.x, pos.y, pos.z, intensity);
                Vector4 vDir = new Vector4(fwd.x, fwd.y, fwd.z, _childCosOuter[li]);
                Vector4 vRight = new Vector4(right.x, right.y, right.z, oldRight.w);
                Vector4 vUp = new Vector4(up.x, up.y, up.z, oldUp.w);

                mergedPos[mi] = vPos;
                mergedDir[mi] = vDir;
                mergedRight[mi] = vRight;
                mergedUp[mi] = vUp;
                lastLightPositions[li] = pos;
                lastLightRotations[li] = rot;

                _shaderData[baseIdx + 0] = vPos;
                _shaderData[baseIdx + 2] = vDir;
                _shaderData[baseIdx + 3] = vRight;
                _shaderData[baseIdx + 4] = vUp;
            }

            if (intChanged || colChanged)
            {
                Vector4 vCol = new Vector4(lColor.r, lColor.g, lColor.b, intensity);
                mergedCol[mi] = vCol;
                _mergedBaseIntensity[mi] = intensity;
                lastLightIntensities[li] = intensity;
                lastLightColors[li] = new Vector3(lColor.r, lColor.g, lColor.b);

                _shaderData[baseIdx + 1] = vCol;
                // If the light is faulted, the animation must re-set its animated intensity right after
                _mergedLastAnimated[mi] = -1f;
            }
        }
        return changed;
    }

    // Faults (Broken / Panic) and audio
    // Only walks _animList; a light leaves it as soon as it has settled at 1.
    private bool TickPhysicalAnimation(float dt)
    {
        if (_animCount == 0) return false;

        bool anyChanged = false;
        int keep = 0;
        for (int k = 0; k < _animCount; k++)
        {
            int mi = _animList[k];
            int li = _mergedToChild[mi];
            LightFaultState state = mergedFaultState[mi];

            bool isFaulted = state != LightFaultState.Normal;
            if (!isFaulted && Mathf.Abs(_faultIntensity[li] - 1f) <= INTENSITY_EPSILON) continue;  // settled

            _animList[keep] = mi;
            keep++;

            float newIntensity = isFaulted ? TickFault(li, state, dt) : SettleFault(li, dt);
            float animated = _mergedBaseIntensity[mi] * newIntensity;

            int si = _mergedToShader[mi];
            if (si < 0) continue;   // the fault keeps running even if the light is not sent
            if (Mathf.Abs(animated - _mergedLastAnimated[mi]) <= INTENSITY_EPSILON) continue;

            _mergedLastAnimated[mi] = animated;
            anyChanged = true;

            Vector4 c = mergedCol[mi];
            _shaderData[si * SLOT_STRIDE + 2] = new Vector4(c.x, c.y, c.z, animated);
        }
        _animCount = keep;
        return anyChanged;
    }

    private float SettleFault(int li, float dt)
    {
        _faultIntensity[li] = Mathf.MoveTowards(_faultIntensity[li], 1f, FAULT_FADE_SPEED * dt);
        return _faultIntensity[li];
    }

    private static void SpeedToMeans(float speed, out float onMean, out float offMean)
    {
        float t = speed * speed;
        onMean = Mathf.Lerp(PANIC_ON_MEAN_SLOW, PANIC_ON_MEAN_FAST, t);
        offMean = Mathf.Lerp(PANIC_OFF_MEAN_SLOW, PANIC_OFF_MEAN_FAST, t);
    }

    // state is Broken or Panic (Off lights are never animated). Parameters are read
    // directly from the child arrays: an inspector change is picked up immediately.
    private float TickFault(int li, LightFaultState state, float dt)
    {
        if (state == LightFaultState.Panic)
        {
            float onMean, offMean;
            SpeedToMeans(childLightPanicSpeed[li], out onMean, out offMean);

            _faultStateTimer[li] -= dt;
            while (_faultStateTimer[li] <= 0f)
            {
                _faultIsOn[li] = !_faultIsOn[li];
                float mean = _faultIsOn[li] ? onMean : offMean;
                float u = 1f - Random.value;
                if (u <= 0.0001f) u = 0.0001f;
                _faultStateTimer[li] += -mean * Mathf.Log(u);
                if (_faultIsOn[li])
                    _panicTargetIntensity[li] = Random.Range(childLightPanicIntensityMin[li], childLightPanicIntensityMax[li]);
            }

            float baseIntensity;
            if (_faultIsOn[li])
            {
                baseIntensity = _panicTargetIntensity[li];

                // Organic noise: two sines with an irrational ratio, so non-periodic
                float noiseAmount = childLightPanicNoiseAmount[li];
                if (noiseAmount > 0.0001f)
                {
                    float phase = Time.time * 11.3f + _panicPhase[li];
                    float n1 = Mathf.Sin(phase) * 0.5f + 0.5f;
                    float n2 = Mathf.Sin(phase * 2.71f + 1.3f + _panicPhase[li]) * 0.5f + 0.5f;
                    float noise = n1 * 0.6f + n2 * 0.4f;
                    // noise=1: full intensity; noise=0: (1 - noiseAmount) minimum
                    baseIntensity *= 1f - noiseAmount * (1f - noise);
                }

                // Ghost spike: brief, unpredictable collapse
                float ghostRate = childLightPanicGhostRate[li];
                if (ghostRate > 0f && Random.value < ghostRate * dt)
                    baseIntensity *= Random.Range(0.03f, 0.15f);
            }
            else
            {
                // Ember: a still-hot filament that pulses faintly in the dark
                float ember = childLightPanicEmber[li];
                if (ember > 0.0001f)
                {
                    float phase = Time.time * 4.7f + _panicPhase[li] * 1.9f;
                    float flicker = Mathf.Sin(phase) * 0.5f + 0.5f;
                    baseIntensity = ember * flicker * flicker;   // squared: mostly 0, rare flashes
                }
                else
                {
                    baseIntensity = 0f;
                }
            }

            _faultIntensity[li] = baseIntensity;
            return _faultIntensity[li];
        }

        // Broken
        float fadeSpeed = childLightBrokenFadeSpeed[li];
        float sputterAmount = childLightBrokenSputter[li];

        _brokenSinceToggle[li] += dt;
        _faultStateTimer[li] -= dt;

        if (_faultStateTimer[li] <= 0f)
        {
            _faultIsOn[li] = !_faultIsOn[li];
            _faultStateTimer[li] = _faultIsOn[li]
                ? Random.Range(childLightBrokenOnMin[li], childLightBrokenOnMax[li])
                : Random.Range(childLightBrokenOffMin[li], childLightBrokenOffMax[li]);
            _brokenSinceToggle[li] = 0f;
        }

        float brokenPhase = Time.time * 5.1f + _panicPhase[li] * 1.7f;
        float target;

        if (_faultIsOn[li])
        {
            target = childLightBrokenOnIntensity[li];

            // 1) Sputter at turn-on: the filament tries to "catch"
            if (sputterAmount > 0.0001f && _brokenSinceToggle[li] < 0.35f)
            {
                float catchT = _brokenSinceToggle[li] / 0.35f;
                float catchEnv = 1f - Mathf.SmoothStep(0f, 1f, catchT);
                float osc = Mathf.Sin(_brokenSinceToggle[li] * 87f) * 0.5f + 0.5f;
                target *= 1f - sputterAmount * catchEnv * (1f - osc);
            }

            // 2) Organic breathing while steadily ON
            float noiseAmount = childLightBrokenNoiseAmount[li];
            if (noiseAmount > 0.0001f)
            {
                float n1 = Mathf.Sin(brokenPhase) * 0.5f + 0.5f;
                float n2 = Mathf.Sin(brokenPhase * 2.37f + 1.7f) * 0.5f + 0.5f;
                float noise = n1 * 0.65f + n2 * 0.35f;
                target *= 1f - noiseAmount * (1f - noise);
            }

            // 3) Dying flicker over the last 0.4 seconds of ON
            if (sputterAmount > 0.0001f && _faultStateTimer[li] < 0.4f)
            {
                float dieT = 1f - (_faultStateTimer[li] / 0.4f);
                float dieEnv = Mathf.SmoothStep(0f, 1f, dieT);
                float osc = Mathf.Sin(_faultStateTimer[li] * -73f) * 0.5f + 0.5f;
                target *= 1f - sputterAmount * dieEnv * (1f - osc);
            }
        }
        else
        {
            // 4) Residual ember while OFF
            float ember = childLightBrokenEmber[li];
            if (ember > 0.0001f)
            {
                float slowPhase = Time.time * 2.3f + _panicPhase[li] * 2.1f;
                float slow = Mathf.Sin(slowPhase) * 0.5f + 0.5f;
                float pulse = Mathf.Sin(slowPhase * 4.7f + 0.9f) * 0.5f + 0.5f;
                float warmth = slow * slow * (0.7f + 0.3f * pulse);
                target = ember * warmth;
            }
            else
            {
                target = 0f;
            }
        }

        _faultIntensity[li] = Mathf.MoveTowards(_faultIntensity[li], target, fadeSpeed * dt);
        return _faultIntensity[li];
    }

    // Called only after a rebuild, while a fault is animating, or while a sound is playing:
    // otherwise nothing can have changed on the audio side.
    private void TickAudio()
    {
        int playing = 0;
        for (int k = 0; k < _audioCount; k++)
        {
            int li = _audioChildren[k];
            AudioSource src = _childAudioSources[li];

            int mi = _lightToMerged[li];
            bool faulted = false;
            if (mi >= 0)
            {
                LightFaultState fs = mergedFaultState[mi];
                faulted = fs == LightFaultState.Broken || fs == LightFaultState.Panic;
            }

            if (!faulted)
            {
                if (src.isPlaying) src.Stop();
                continue;
            }

            if (!src.isPlaying)
            {
                AudioClip clip = (childLightAudioClipOverride != null
                                  && li < childLightAudioClipOverride.Length
                                  && childLightAudioClipOverride[li] != null)
                    ? childLightAudioClipOverride[li]
                    : faultAudioClip;

                if (clip == null) continue;

                src.clip = clip;
                src.loop = true;
                src.time = Random.Range(0f, clip.length);
                src.Play();
            }

            float vol = (mergedFaultState[mi] == LightFaultState.Panic) ? 1f : Mathf.Clamp01(_faultIntensity[li]);
            src.volume = vol * audioMasterVolume;
            playing++;
        }
        _audioPlayingCount = playing;
    }

    // Immediately pushes the current intensity of a light that was just repaired
    public void FlushRestoredLight(int li)
    {
        if (_lightToMerged == null || li < 0 || li >= _lightToMerged.Length) return;
        int mi = _lightToMerged[li];
        if (mi < 0) return;
        int si = _mergedToShader[mi];
        if (si < 0) return;

        Vector4 c = mergedCol[mi];
        _shaderData[si * SLOT_STRIDE + 2] = c;
        _mergedLastAnimated[mi] = c.w;

        UploadLightData();
    }

    // =====================================================================
    // Shadow atlas rendering (formerly ShadowAtlasCaster, merged into this behaviour: one UdonBehaviour,
    // one PostLateUpdate, one viewer read per frame).
    //
    // Tiles are rendered by Unity's normal camera loop: this code configures pool cameras for one tile each
    // and NEVER calls Camera.Render(). One camera renders at most one tile per frame, so the pool size IS the
    // per-frame tile budget. A camera that has no tile this frame is DISABLED (not just masked to 0), so an
    // idle camera costs nothing in Unity's camera loop.
    //
    // Tile keys are assigned by AssignShadowSlots (shadowTileKey) and flagged with shadowTileWanted:
    //   face 0..5 : cube faces (+X, -X, +Y, -Y, +Z, -Z)
    //   face 6    : spot frustum
    //   face 7    : baked light, frustum aimed at the local player; player-only culling mask
    //
    // Rules:
    //   1. A tile keeps its depth + matrices as long as its key does not change. Culled / unwanted / late tiles
    //      are never zeroed, only refreshed later (stale but consistent; a zeroed tile = "no shadow" = flicker).
    //   2. Only tiles that can matter are scheduled: light selected by the manager (range + view cull + distance
    //      cull + budget) AND face bounding sphere inside the view cone AND (baked) player within range.
    //   3. Priority: never rendered > light moved (once due) > most late relative to its own rate (player x2).
    //   4. TimeSliced rates are in FRAMES (no Time.* calls), first render of a tile is phase-staggered by its
    //      tile index so the 6 faces of a point light never all fall due on the same frame.
    //   5. A camera that renders the same static tile as last frame is not reconfigured at all.
    // =====================================================================

    private void InitShadowSystem()
    {
        _shadowReady = false;
        _shadowRunning = false;
        if (shadowCamera == null || shadowMap == null) return;

        _shadowMapID = VRCShader.PropertyToID("_UdonShadowMap");
        _shadowDataID = VRCShader.PropertyToID("_UdonShadowData");
        _atlasParamsID = VRCShader.PropertyToID("_UdonShadowAtlasParams");
        _depthBiasID = VRCShader.PropertyToID("_UdonShadowDepthBias");
        _normalBiasID = VRCShader.PropertyToID("_UdonShadowNormalBias");

        InitShadowCameraPool();
        if (_poolCount == 0) return;

        // Atlas
        int width = shadowTileResolution * ATLAS_COLS;
        int height = shadowTileResolution * ATLAS_ROWS;
        shadowMap.Release();
        shadowMap.width = width;
        shadowMap.height = height;
#if UNITY_ANDROID
        shadowMap.format = RenderTextureFormat.RHalf;
#else
        shadowMap.format = RenderTextureFormat.RFloat;
#endif
        shadowMap.depth = 24;
        shadowMap.useMipMap = false;
        shadowMap.autoGenerateMips = false;
        // Point on purpose: depths must be compared first and filtered afterwards (PCF in the shader).
        shadowMap.filterMode = FilterMode.Point;
        shadowMap.wrapMode = TextureWrapMode.Clamp;
        shadowMap.Create();

        _faceRot[0] = Quaternion.LookRotation(Vector3.right, Vector3.up);
        _faceRot[1] = Quaternion.LookRotation(Vector3.left, Vector3.up);
        _faceRot[2] = Quaternion.LookRotation(Vector3.up, Vector3.back);
        _faceRot[3] = Quaternion.LookRotation(Vector3.down, Vector3.forward);
        _faceRot[4] = Quaternion.identity;
        _faceRot[5] = Quaternion.LookRotation(Vector3.back, Vector3.up);
        _faceRot[6] = Quaternion.identity; // spot; the player face computes its rotation per render

        _tileW = 1f / ATLAS_COLS;
        _tileH = 1f / ATLAS_ROWS;
        _tileHalfW = 0.5f * _tileW;
        _tileHalfH = 0.5f * _tileH;

        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            _tileX[s] = (s % ATLAS_COLS) * _tileW;
            _tileY[s] = (s / ATLAS_COLS) * _tileH;
            _renderedKey[s] = -1;
            _tileDirty[s] = false;
            _lastRenderFrame[s] = -1;
        }

        RefreshShadowLightCache();

        VRCShader.SetGlobalTexture(_shadowMapID, shadowMap);
        VRCShader.SetGlobalVector(_atlasParamsID, new Vector4(ATLAS_COLS, ATLAS_ROWS, 1f / width, 1f / height));
        ApplyShadowBias();
        VRCShader.SetGlobalVectorArray(_shadowDataID, _shadowData);

#if UNITY_EDITOR
        debugShadowCameraCount = _poolCount;
#endif
        _shadowReady = true;
        _shadowRunning = true;
    }

    private void InitShadowCameraPool()
    {
        int extraCount = (additionalShadowCameras != null) ? additionalShadowCameras.Length : 0;
        int capacity = 1 + extraCount;

        _poolCameras = new Camera[capacity];
        _poolTransforms = new Transform[capacity];
        _poolWorldMask = new int[capacity];
        _poolPlayerMask = new int[capacity];
        _poolCurrentMask = new int[capacity];
        _camTile = new int[capacity];
        _poolCount = 0;

        int sourceWorldMask = shadowCamera.cullingMask;

        for (int i = 0; i < capacity; i++)
        {
            Camera cam = (i == 0) ? shadowCamera : additionalShadowCameras[i - 1];
            if (cam == null) continue;

            int p = _poolCount++;
            _poolCameras[p] = cam;
            _poolTransforms[p] = cam.transform;
            _poolWorldMask[p] = sourceWorldMask;
            _poolPlayerMask[p] = playerShadowMask.value;
            _poolCurrentMask[p] = 0;    // 0 = camera is disabled (invariant: enabled <=> current mask != 0)
            _camTile[p] = -1;

            cam.enabled = false;
            cam.depth = -100f + p * 0.01f;
            cam.clearFlags = CameraClearFlags.Nothing;
            cam.cullingMask = 0;
            cam.backgroundColor = Color.white; // 1.0 = max depth (no shadow)
            cam.depthTextureMode = DepthTextureMode.None;
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.orthographic = false;
            cam.nearClipPlane = shadowNearPlane;
            cam.aspect = 1f;
            cam.SetReplacementShader(shadowCasterShader, "RenderType");
            cam.targetTexture = shadowMap;
        }
    }

    // Runtime on/off (SetRealtimeShadows, OnEnable / OnDisable of this behaviour).
    private void EnableShadowSystem()
    {
        if (!_shadowReady || _shadowRunning) return;
        shadowMap.Create();
        VRCShader.SetGlobalTexture(_shadowMapID, shadowMap);
        for (int p = 0; p < _poolCount; p++)
        {
            _poolCameras[p].enabled = false;
            _poolCameras[p].cullingMask = 0;
            _poolCameras[p].clearFlags = CameraClearFlags.Nothing;
            _poolCurrentMask[p] = 0;
            _camTile[p] = -1;
        }
        _shadowRunning = true;
    }

    private void DisableShadowSystem()
    {
        if (!_shadowReady || !_shadowRunning) return;
        _shadowRunning = false;
        IdleCameras(0);
        shadowMap.Release();
        for (int s = 0; s < MAX_SHADOW_TILES; s++) ClearShadowSlot(s);
        VRCShader.SetGlobalVectorArray(_shadowDataID, _shadowData);
    }

    // Disables the pool cameras from index 'from' on (only the ones that are currently active).
    private void IdleCameras(int from)
    {
        for (int p = from; p < _poolCount; p++)
        {
            if (_poolCurrentMask[p] == 0) continue;
            _poolCameras[p].enabled = false;
            _poolCurrentMask[p] = 0;
        }
    }

    // Reads spot angle / range of every child light. Call again if they change at runtime.
    public void RefreshShadowLightCache()
    {
        int n = _childCount;

        _lightSpotFov = new float[n];
        _lightFar = new float[n];
        _lightInvDepthLen = new float[n];

        _lightFrame = new int[n];
        _lightMoved = new bool[n];
        _lightPos = new Vector3[n];
        _lightRot = new Quaternion[n];
        _lightAxisX = new Vector3[n];
        _lightAxisY = new Vector3[n];
        _lightAxisZ = new Vector3[n];
        _lightViewDist = new float[n];

        for (int i = 0; i < n; i++)
        {
            _lightFrame[i] = -1;
            if (!_childValid[i]) continue;

            Light l = childLights[i];
            float far = Mathf.Max(l.range, shadowNearPlane + 0.01f);
            _lightSpotFov[i] = l.spotAngle;
            _lightFar[i] = far;
            _lightInvDepthLen[i] = 1f / (far - shadowNearPlane);
        }

        // Projection parameters changed: matrices + depth must be redone, but the old tile stays usable until then.
        if (_shadowReady)
            for (int s = 0; s < MAX_SHADOW_TILES; s++) _tileDirty[s] = true;
    }

    // Change the two tick rates at runtime, in frames between two renders (near >= 1, far >= near).
    public void SetRefreshFrames(int nearFrames, int farFrames)
    {
        shadowNearRefreshFrames = Mathf.Max(1, nearFrames);
        shadowFarRefreshFrames = Mathf.Max(shadowNearRefreshFrames, farFrames);
    }

    public void ApplyShadowBias()
    {
        VRCShader.SetGlobalFloat(_depthBiasID, shadowDepthBias);
        VRCShader.SetGlobalFloat(_normalBiasID, shadowNormalBias);
    }

    // Viewer position / direction, once per frame (shared by the light sort and the shadow scheduling).
    private void ReadViewer()
    {
        if (_viewerStamp == _frameId) return;
        _viewerStamp = _frameId;

        Vector3 prevPos = _viewerPos;
        Vector3 prevFwd = _viewForward;

        if (_localPlayer != null && _localPlayer.IsValid())
        {
            VRCPlayerApi.TrackingData head = _localPlayer.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
            _viewerPos = head.position;
            _viewForward = (head.rotation * Vector3.forward).normalized;
        }
        else
        {
            _viewerPos = _thisTransform.position;
            _viewForward = _thisTransform.forward;
        }

        // Viewer motion / head turn: the player-aimed frustums and the face cone test both depend on
        // it, so force an immediate shadow schedule instead of waiting for the capped timer.
        if ((prevPos - _viewerPos).sqrMagnitude > MOTION_EPSILON_SQ
            || Vector3.Dot(prevFwd, _viewForward) < ROTATION_EPSILON_DOT)
            _shadowSchedDue = true;
    }

    // Called every PostLateUpdate. The enabled pool cameras are rendered by Unity later in its camera loop.
    private void RenderShadows()
    {
        // Nothing wanted (no shadow light selected): no scan, no viewer read, all cameras off.
        if (_shadowWantedCount == 0)
        {
            IdleCameras(0);
#if UNITY_EDITOR
            debugShadowTiles = 0; debugShadowWorldTiles = 0; debugShadowPlayerTiles = 0;
            debugShadowCandidateTiles = 0; debugShadowRendersThisFrame = 0; debugShadowCameraShortage = 0;
#endif
            return;
        }

        bool dataChanged = false;
        ReadViewer();

        // View cone = fovCullAngle, the single source of truth for lights AND shadow faces (cached: only
        // recomputed when the angle changes).
        if (fovCullAngle != _viewFovCached)
        {
            _viewFovCached = fovCullAngle;
            float half = Mathf.Clamp(fovCullAngle * 0.5f, 1f, 180f) * Mathf.Deg2Rad;
            _viewHalfAngle = half;
            _viewCos = Mathf.Cos(half);
            _viewSin = Mathf.Sin(half);
        }

        // 1. Collect the tiles worth rendering this frame. The loop walks the compact wanted list
        // (rebuilt by AssignShadowSlots at re-sort rate), not the whole atlas: the clear-on-key-change
        // pass below only concerns tiles that own a key, and an unwanted tile's key change is handled
        // the next time it becomes wanted (ClearShadowSlot is then forced by renderedKey mismatch).
        int active = 0;
        int activePlayer = 0;
        int candCount = 0;

        for (int w = 0; w < _shadowWantedCount; w++)
        {
            int s = _wantedTiles[w];
            int key = shadowTileKey[s];

            // The tile now belongs to somebody else (or to nobody): its depth must never be sampled
            // with another light's projection. This is the ONLY case where data is thrown away.
            if (key != _renderedKey[s] && _renderedKey[s] != -1)
            {
                ClearShadowSlot(s);
                dataChanged = true;
            }

            // Wanted implies a valid key (AssignShadowSlots), but keep the guard cheap and total.
            if (key < 0) continue;

            active++;
            int li = key >> 3;
            int face = key & 7;
            bool isPlayer = (face == SHADOW_FACE_PLAYER);
            if (isPlayer) activePlayer++;

            if (li >= _childCount || !_childValid[li])
            {
                if (_renderedKey[s] != key)
                {
                    ZeroShadowSlot(s);
                    _renderedKey[s] = key;
                    dataChanged = true;
                }
                continue;
            }

            RefreshLightFrameData(li);
            if (_lightMoved[li]) _tileDirty[s] = true;

            if (isPlayer)
            {
                // Baked light: the player is the only caster. Out of reach = no shadow, and the stale player is dropped.
                // Hysteresis: a tile that already has valid depth survives PLAYER_SHADOW_REACH_HYSTERESIS
                // beyond the range, so a player walking on the range edge does not clear/recreate the
                // frustum every frame (that was a visible flicker of the player's own shadow).
                UpdatePlayerSphere();
                float reachLimit = _lightFar[li]
                                   + ((_renderedKey[s] == key) ? PLAYER_SHADOW_REACH_HYSTERESIS : 0f);
                bool reach = _playerRadius > 0f
                             && (_playerCenter - _lightPos[li]).magnitude - _playerRadius <= reachLimit;
                if (!reach)
                {
                    if (_renderedKey[s] != -1)
                    {
                        ClearShadowSlot(s);
                        dataChanged = true;
                    }
                    continue;
                }
            }
            else if (!FaceUseful(li, face))
            {
                continue;   // outside the view cone: keep the (stale but consistent) tile, refresh it when it comes back
            }

            _cand[candCount] = s;
            candCount++;
        }

        // 2. Score the candidates. score < 0 = not due. The pool size IS the budget.
        int budget = _poolCount;
        bool sliced = (shadowRefreshMode == ShadowRefreshMode.TimeSliced);
        int eligible = 0;

        for (int k = 0; k < candCount; k++)
        {
            int s = _cand[k];
            int key = shadowTileKey[s];
            int frames = sliced ? TileFrames(key >> 3) : 1;
            int age = _frameId - _lastRenderFrame[s];
            float score;

            if (key != _renderedKey[s]) score = 1e12f;                      // never rendered: first
            else if (age < frames) score = -1f;                             // not due yet at its rate (moved or not)
            else
            {
                // Urgency is relative to the tile's OWN rate: under a camera shortage the tiles whose rate is
                // actually being missed win the cameras, the slow-rate tiles yield theirs first.
                float lateness = (float)age / (float)frames;
                if (_tileDirty[s]) score = 1e9f + lateness;                 // light moved / changed, and due
                else score = ((key & 7) == SHADOW_FACE_PLAYER) ? lateness * 2f : lateness;
            }

            _candScore[k] = score;
            if (score >= 0f) eligible++;
        }

        // 3. Render. Enough cameras: everything that is due. Otherwise the best-scored ones.
        int used = 0;
        if (eligible <= budget)
        {
            for (int k = 0; k < candCount; k++)
            {
                if (_candScore[k] < 0f) continue;
                if (RenderSlot(_cand[k], used)) dataChanged = true;
                used++;
            }
        }
        else
        {
            while (used < budget)
            {
                int best = -1;
                float bestScore = -1f;
                for (int k = 0; k < candCount; k++)
                {
                    if (_candScore[k] > bestScore)
                    {
                        bestScore = _candScore[k];
                        best = k;
                    }
                }
                if (best < 0) break;

                if (RenderSlot(_cand[best], used)) dataChanged = true;
                _candScore[best] = -2f;
                used++;
            }
        }

        // Cameras without a tile this frame are switched off (only touched when they were active).
        IdleCameras(used);

#if UNITY_EDITOR
        // Rate-aware camera shortage: only tiles whose OWN rate is actually violated count as starved
        // (due, unrendered AND more than 2 periods old). Must run after the render loop (rendered = -2).
        int starved = 0;
        if (eligible > budget)
        {
            for (int k = 0; k < candCount; k++)
            {
                if (_candScore[k] < 0f) continue;
                int s = _cand[k];
                int frames = sliced ? TileFrames(shadowTileKey[s] >> 3) : 1;
                if (!sliced || (_frameId - _lastRenderFrame[s]) > 2 * frames) starved++;
            }
        }
        debugShadowTiles = active;
        debugShadowPlayerTiles = activePlayer;
        debugShadowWorldTiles = active - activePlayer;
        debugShadowCandidateTiles = candCount;
        debugShadowCameraShortage = starved;
        debugShadowRendersThisFrame = used;
#endif

        if (dataChanged)
            VRCShader.SetGlobalVectorArray(_shadowDataID, _shadowData);
    }

    // Light transform data, once per frame per light that owns a wanted tile.
    private void RefreshLightFrameData(int li)
    {
        if (_lightFrame[li] == _frameId) return;
        bool first = _lightFrame[li] < 0;
        _lightFrame[li] = _frameId;

        Transform lt = _childTransforms[li];
        Vector3 pos = lt.position;
        Quaternion rot = lt.rotation;

        bool moved = first
                     || (pos - _lightPos[li]).sqrMagnitude > SHADOW_MOVE_EPSILON_SQ
                     || Quaternion.Dot(rot, _lightRot[li]) < SHADOW_ROTATE_EPSILON_DOT;

        _lightMoved[li] = moved;
        _lightPos[li] = pos;
        _lightRot[li] = rot;
        _lightViewDist[li] = (pos - _viewerPos).magnitude;

        if (moved)
        {
            _lightAxisX[li] = lt.right;
            _lightAxisY[li] = lt.up;
            _lightAxisZ[li] = lt.forward;
        }
    }

    // Can anything seen by the viewer land in this face? Bounding sphere of the face (cube face or spot cone,
    // clipped by the light range) against the view cone.
    private bool FaceUseful(int li, int face)
    {
        if (_viewHalfAngle >= 3.14f) return true;   // 360 degrees: no view culling

        float range = _lightFar[li];
        Vector3 axis;
        if (face == SHADOW_FACE_SPOT)
        {
            axis = _lightAxisZ[li];
        }
        else
        {
            int a = face >> 1;
            axis = (a == 0) ? _lightAxisX[li] : ((a == 1) ? _lightAxisY[li] : _lightAxisZ[li]);
            if ((face & 1) == 1) axis = axis * -1f;
        }

        Vector3 toCenter = _lightPos[li] + axis * (range * FACE_SPHERE_CENTER) - _viewerPos;
        float radius = range * FACE_SPHERE_RADIUS;
        float dist = toCenter.magnitude;
        if (dist <= radius) return true;            // the viewer is inside the face volume

        // angle(view, center) <= viewHalfAngle + asin(radius / dist), without any asin
        float sinEps = radius / dist;
        if (_viewHalfAngle > 1.5708f && sinEps >= _viewSin) return true;
        float cosLimit = _viewCos * Mathf.Sqrt(1f - sinEps * sinEps) - _viewSin * sinEps;
        return Vector3.Dot(toCenter, _viewForward) / dist >= cosLimit;
    }

    // TimeSliced: frames between two refreshes of a tile, from the distance between the viewer and the
    // EDGE of the light's influence sphere (same convention as the manager's sort key and shadow cull):
    //   edge < shadowFarRefreshDistance : near rate (default every frame)
    //   edge >= shadowFarRefreshDistance: far rate  (default every 2 frames)
    // Beyond shadowCullDistance the light has no shadow at all (see AssignShadowSlots).
    private int TileFrames(int li)
    {
        float cap = (shadowCullDistance > 0f) ? shadowCullDistance : rangeScale;
        float nearDist = (shadowFarRefreshDistance < cap) ? shadowFarRefreshDistance : cap;
        float edge = _lightViewDist[li] - _lightFar[li];
        return (edge < nearDist) ? Mathf.Max(1, shadowNearRefreshFrames) : Mathf.Max(1, shadowFarRefreshFrames);
    }

    private void UpdatePlayerSphere()
    {
        if (_playerFrame == _frameId) return;
        _playerFrame = _frameId;

        if (_localPlayer == null || !_localPlayer.IsValid())
        {
            _playerRadius = -1f;
            return;
        }

        float eye = Mathf.Max(_localPlayer.GetAvatarEyeHeightAsMeters(), 0.2f);
        _playerCenter = _localPlayer.GetPosition() + Vector3.up * (eye * 0.5f);
        _playerRadius = eye * shadowPlayerRadiusScale;
    }

    // Configures pool camera poolIndex for tile s. Unity renders it later in its normal camera loop
    // (never call cam.Render()). Returns true when the tile's projection data changed (array must be re-uploaded).
    private bool RenderSlot(int s, int poolIndex)
    {
        int key = shadowTileKey[s];
        int li = key >> 3;
        int face = key & 7;
        bool isPlayer = (face == SHADOW_FACE_PLAYER);
        bool isNewKey = (key != _renderedKey[s]);

        // Matrices only change when the key is new, the light moved, or the frustum follows the player.
        bool needData = isNewKey || _tileDirty[s] || isPlayer;
        // A camera that already sits on this exact tile does not need to be touched.
        bool reconfigure = needData || (_camTile[poolIndex] != s);

        Camera cam = _poolCameras[poolIndex];
        int mask = isPlayer ? _poolPlayerMask[poolIndex] : _poolWorldMask[poolIndex];

        if (reconfigure)
        {
            Transform camTransform = _poolTransforms[poolIndex];
            Vector3 lightPos = _lightPos[li];
            float nearP = shadowNearPlane;
            float farP = _lightFar[li];
            float invLen = _lightInvDepthLen[li];

            if (isPlayer)
            {
                Vector3 toPlayer = _playerCenter - lightPos;
                float d = toPlayer.magnitude;
                float r = _playerRadius;

                Vector3 dir = (d > 1e-4f) ? toPlayer / d : Vector3.down;
                Vector3 upHint = (Mathf.Abs(dir.y) > 0.99f) ? Vector3.forward : Vector3.up;
                camTransform.SetPositionAndRotation(lightPos, Quaternion.LookRotation(dir, upHint));
                cam.fieldOfView = (d > r * 1.05f)
                    ? Mathf.Min(2f * Mathf.Asin(Mathf.Clamp(r / d, 0f, 1f)) * Mathf.Rad2Deg, MAX_PLAYER_FOV)
                    : MAX_PLAYER_FOV;

                nearP = Mathf.Clamp(d - r, shadowNearPlane, Mathf.Max(shadowNearPlane, farP * 0.5f));
                invLen = 1f / Mathf.Max(farP - nearP, 1e-4f);
            }
            else
            {
                camTransform.SetPositionAndRotation(lightPos, _lightRot[li] * _faceRot[face]);
                cam.fieldOfView = (face == SHADOW_FACE_SPOT) ? _lightSpotFov[li] : shadowCubeFaceFov;
            }

            cam.rect = new Rect(_tileX[s], _tileY[s], _tileW, _tileH);
            cam.nearClipPlane = nearP;
            cam.farClipPlane = farP;

            if (needData)
            {
                Matrix4x4 view = cam.worldToCameraMatrix;
                Matrix4x4 viewProj = cam.projectionMatrix * view;
                Vector4 r0 = viewProj.GetRow(0);
                Vector4 r1 = viewProj.GetRow(1);
                Vector4 r3 = viewProj.GetRow(3);
                Vector4 vz = view.GetRow(2);

                float bx = _tileX[s] + _tileHalfW;
                float by = _tileY[s] + _tileHalfH;
                int b = s * SHADOW_DATA_STRIDE;
                _shadowData[b + 0] = r0 * _tileHalfW + r3 * bx;
                _shadowData[b + 1] = r1 * _tileHalfH + r3 * by;
                _shadowData[b + 2] = r3;
                _shadowData[b + 3] = new Vector4(
                    -vz.x * invLen,
                    -vz.y * invLen,
                    -vz.z * invLen,
                    (-vz.w - nearP) * invLen);
            }

            _camTile[poolIndex] = s;
        }

        // Activating a camera (it was off last frame) or switching between world / player masks.
        if (_poolCurrentMask[poolIndex] != mask)
        {
            if (_poolCurrentMask[poolIndex] == 0) cam.enabled = true;
            cam.cullingMask = mask;
            // SolidColor clears ONLY this tile's rect, not the whole atlas
            cam.clearFlags = CameraClearFlags.SolidColor;
            _poolCurrentMask[poolIndex] = mask;
        }

#if UNITY_EDITOR
        // Measured per-tile interval in frames (skips the first render of a key: its age is staggered on purpose).
        if (!isNewKey && _lastRenderFrame[s] >= 0)
        {
            int frameInterval = _frameId - _lastRenderFrame[s];
            if (frameInterval > 0)
                debugShadowAverageRefreshFrames = (_debugRefreshSamples == 0)
                    ? frameInterval
                    : Mathf.Lerp(debugShadowAverageRefreshFrames, frameInterval, 0.1f);
            _debugRefreshSamples++;
        }
#endif

        _renderedKey[s] = key;
        _tileDirty[s] = false;

        // Phase stagger, first render of a key only: the next due frame is shifted by (tile index % period), so
        // the faces of one point light spread over the period instead of all falling due on the same frame.
        // Later renders store the real frame, so the period stays exact.
        int framesNow = (shadowRefreshMode == ShadowRefreshMode.TimeSliced) ? TileFrames(li) : 1;
        _lastRenderFrame[s] = (isNewKey && framesNow > 1) ? _frameId - (s % framesNow) : _frameId;
        return needData;
    }

    private void ZeroShadowSlot(int s)
    {
        int b = s * SHADOW_DATA_STRIDE;
        _shadowData[b + 0] = Vector4.zero;
        _shadowData[b + 1] = Vector4.zero;
        _shadowData[b + 2] = Vector4.zero;
        _shadowData[b + 3] = Vector4.zero;
    }

    private void ClearShadowSlot(int s)
    {
        ZeroShadowSlot(s);
        _renderedKey[s] = -1;
        _tileDirty[s] = false;
        _lastRenderFrame[s] = -1;
    }

    // Bit i = slot i's light is within shadow reach (shadowCullDistance, same idea as the specular distance cull:
    // the shadow only matters if a lit pixel can be near the viewer, so the light EDGE is compared to the distance).
    // IMPORTANT lights are exempt. A small hysteresis stops a light at the limit from flapping on every re-sort.
    // Also fills _childShadowInRange, read by AssignShadowSlots. Cheap: one pass over <= 32 slots every re-sort.
    private int ComputeShadowRangeSignature(int finalCount)
    {
        int sig = 0;
        bool cull = shadowCullDistance > 0f;
        for (int i = 0; i < finalCount; i++)
        {
            int mi = _indices[i];
            int li = _mergedToChild[mi];

            bool inRange;
            if (!cull || IsShadowImportant(li))
            {
                inRange = true;
            }
            else
            {
                float limit = _childShadowInRange[li] ? shadowCullDistance + SHADOW_CULL_HYSTERESIS : shadowCullDistance;
                inRange = _mergedViewEdge[mi] <= limit;
            }

            _childShadowInRange[li] = inRange;
            if (inRange) sig |= (1 << i);
        }
        return sig;
    }

    // Utilities
    private static float Sq(float x) => x * x;

    private static float ComputeCosOuter(LightType type, float spotAngleDegrees)
    {
        if (type == LightType.Spot) return Mathf.Cos(spotAngleDegrees * 0.5f * Mathf.Deg2Rad);
        if (type == LightType.Area) return 0.0f;
        return -1.0f;
    }

    private static float ComputeCosInner(float cosOuter)
    {
        if (cosOuter < -0.9f) return -1.0f;
        if (cosOuter <= 0.0f) return 0.0f;
        float angleOuter = Mathf.Acos(cosOuter);
        float angleInner = angleOuter * 0.85f;
        return Mathf.Cos(angleInner);
    }

    // 0 = point, 1 = spot, 2 = area (derived from cosOuter, see ComputeCosOuter)
    private static int GetLightTypeInt(float cosOuter)
    {
        if (cosOuter < -0.9f) return 0;
        if (cosOuter <= 0.0f) return 2;
        return 1;
    }

    // Toggles (Diffuse static / realtime, Specular, Reflection, Directional, SSS, Shadows)
    public void ToggleDiffuseStatic() => SetDiffuseStatic(!_diffuseStaticEnabled);

    public void SetDiffuseStatic(bool enabled)
    {
        _diffuseStaticEnabled = enabled;
        VRCShader.SetGlobalFloat(_diffuseStaticEnabledID, enabled ? 1f : 0f);
        ForceRefresh();     // changes eligibility in SortNearest: immediate re-sort
    }

    public void ToggleDiffuseRealtime() => SetDiffuseRealtime(!_diffuseRealtimeEnabled);

    public void SetDiffuseRealtime(bool enabled)
    {
        _diffuseRealtimeEnabled = enabled;
        VRCShader.SetGlobalFloat(_diffuseRealtimeEnabledID, enabled ? 1f : 0f);
        ForceRefresh();
    }

    public void ToggleSpecular() => SetSpecular(!_specularEnabled);

    public void SetSpecular(bool enabled)
    {
        _specularEnabled = enabled;
        _shaderData[0] = new Vector4(_shaderData[0].x, _shaderData[0].y, _shaderData[0].z, enabled ? 1f : 0f);
        ForceRefresh();
    }

    public void ToggleReflection() => SetReflection(!_reflectionEnabled);

    public void SetReflection(bool enabled)
    {
        _reflectionEnabled = enabled;
        _shaderData[0] = new Vector4(_shaderData[0].x, _shaderData[0].y, enabled ? 1f : 0f, _shaderData[0].w);
        UploadLightData();
    }

    // Analytic N·L applied to the baked lightmap transfer (see LayeredLightmapLighting.cginc)
    public void ToggleDirectional() => SetDirectional(!_directionalEnabled);

    public void SetDirectional(bool enabled)
    {
        _directionalEnabled = enabled;
        VRCShader.SetGlobalFloat(_directionalEnabledID, enabled ? 1f : 0f);
    }

    public void ToggleSSS() => SetSSS(!_sssEnabled);

    public void SetSSS(bool enabled)
    {
        _sssEnabled = enabled;
        VRCShader.SetGlobalFloat(_sssEnabledID, enabled ? 1f : 0f);
    }

    public void ToggleRealtimeShadows() => SetRealtimeShadows(!_realtimeShadowsEnabled);

    // Turns off the shadow map sample AND the shadow cam render (does not affect light eligibility)
    public void SetRealtimeShadows(bool enabled)
    {
        _realtimeShadowsEnabled = enabled;
        VRCShader.SetGlobalFloat(_realtimeShadowsEnabledID, enabled ? 1f : 0f);

        if (enabled) EnableShadowSystem();
        else DisableShadowSystem();
    }

    // Tile budget for NOT IMPORTANT lights (0 = none, 64 = the whole atlas).
    public void SetActiveShadowTiles(int tileBudget)
    {
        maxShadowTiles = Mathf.Clamp(tileBudget, 0, MAX_SHADOW_TILES);
        ForceRefresh();
    }

    // Old name kept for existing callers: the value is now a TILE budget, not a light count.
    public void SetActiveShadowSlots(int tileBudget)
    {
        SetActiveShadowTiles(tileBudget);
    }

    // Runtime setters for the global shadow tick rates (forwarded to the caster). Both tiers apply to
    // IMPORTANT and NOT IMPORTANT lights alike. SetRefreshFrames is in FRAMES between two renders:
    // near tier = viewer inside the light's range, far tier = viewer beyond it (default x 2).
    public void SetShadowRefreshMode(int mode)
    {
        shadowRefreshMode = (mode == 1) ? ShadowRefreshMode.TimeSliced : ShadowRefreshMode.EveryFrame;
    }

    public void SetShadowRefreshFrames(int nearFrames, int farFrames)
    {
        SetRefreshFrames(nearFrames, farFrames);
    }

    public bool IsDiffuseStaticEnabled() => _diffuseStaticEnabled;
    public bool IsDiffuseRealtimeEnabled() => _diffuseRealtimeEnabled;
    public bool IsSpecularEnabled() => _specularEnabled;
    public bool IsReflectionEnabled() => _reflectionEnabled;
    public bool IsDirectionalEnabled() => _directionalEnabled;
    public bool IsRealtimeShadowsEnabled() => _realtimeShadowsEnabled;
    public bool IsSSSEnabled() => _sssEnabled;

    // Debug (editor only)
#if UNITY_EDITOR
    // Configuration summary at Start. Spots the classic causes of a black scene: no Light Layer Array
    // for the current platform (UNITY_ANDROID is defined in the editor when the build target is Android),
    // baked lights without a lightmap slice, missing references, no lights.
    private void LogSetupSummary()
    {
#if UNITY_ANDROID
            bool layerArrayOk = lightLayerArrayQuest != null;
            string platform = "Quest/Android";
#else
        bool layerArrayOk = lightLayerArrayPC != null;
        string platform = "PC";
#endif
        int realtime = 0, baked = 0, bakedNoSlice = 0, missing = 0;
        for (int i = 0; i < _childCount; i++)
        {
            if (!_childValid[i]) { missing++; continue; }
            if (IsEffectivelyRealtime(i))
            {
                realtime++;
            }
            else
            {
                baked++;
                if (childLightLayerSlices[i] < 0) bakedNoSlice++;
            }
        }

        Debug.Log("[LightingManager] " + _childCount + " lights (" + realtime + " realtime, " + baked
                  + " baked) - Light Layer Array " + platform + " : " + (layerArrayOk ? "OK" : "MISSING"));
        Debug.Log("[LightingManager] " + reflectionProbeCount + " reflection probe(s) sent to the shader.");
        if (reflectionProbeCount == 0)
            Debug.LogWarning("[LightingManager] No reflection probe sent to the shader: reflections will be black.");
        if (_forceAllLightsRealtime)
            Debug.LogWarning("[LightingManager] No Light Layer Array for " + platform
                             + ": all lights are treated as realtime until the next bake.");

        if (_childCount == 0)
            Debug.LogWarning("[LightingManager] childLights is empty: no light will be sent to the shader (black scene).");
        if (!layerArrayOk && baked > 0)
            Debug.LogWarning("[LightingManager] No Light Layer Array for " + platform
                             + ": baked diffuse is disabled, only realtime lights illuminate.");
        if (bakedNoSlice > 0)
            Debug.LogWarning("[LightingManager] " + bakedNoSlice
                             + " baked light(s) without a lightmap slice (-1): no diffuse for them.");
        if (missing > 0)
            Debug.LogWarning("[LightingManager] " + missing + " missing reference(s) in childLights.");
    }

    private void UpdateEditorStats(int finalCount, Vector3 viewerPos)
    {
        int dynCount = 0, statCount = 0, animCount = 0, specCount = 0, sliceCount = 0, sliceMask = 0;

        for (int i = 0; i < finalCount; i++)
        {
            int mi = _indices[i];
            if (mergedBakedCol[mi].w > 0.5f) dynCount++; else statCount++;

            LightFaultState fs = mergedFaultState[mi];
            if (fs == LightFaultState.Broken || fs == LightFaultState.Panic) animCount++;

            // Same specular-reach rule as SortNearest: within specCameraFadeEnd of the viewer AND
            // within lightRange of the light, so the light itself can be up to specCameraFadeEnd + lightRange away.
            Vector4 mp = mergedPos[mi];
            float dx = viewerPos.x - mp.x, dy = viewerPos.y - mp.y, dz = viewerPos.z - mp.z;
            float specReach = specCameraFadeEnd + specCullMargin + mergedRange[mi];
            if (mergedSpecularEnabled[mi] && _specularEnabled && dx * dx + dy * dy + dz * dz <= specReach * specReach) specCount++;

            int sl = mergedLayerSlice[mi];
            if (sl >= 0 && sl < 32) { sliceCount++; sliceMask |= (1 << sl); }
        }

        currentStaticLights = statCount;
        currentDynamicLights = dynCount;
        currentAnimatedLights = animCount;
        currentSpecularsCount = specCount;
        currentSlicesCount = sliceCount;
        sampledLightmapsCount = CountBits(sliceMask);
    }

    private static int CountBits(int v) { int c = 0; while (v != 0) { v &= (v - 1); c++; } return c; }
#endif

#if !COMPILER_UDONSHARP && UNITY_EDITOR
    // Edit-mode preview (C# only: never compiled by U#)
    // Outside Play mode, the Udon program does not run: nobody sends _UdonLightData or the globals to the shader,
    // which reads zeros (loopCount = 0, toggles at 0) and renders black. They are therefore pushed here, from OnValidate
    // (called on scene load, on exiting Play mode and on every manager change), from the LightInspector
    // and from the component's context menu.
    // Everything goes through private static buffers: no serialized field of the manager is modified.
    // Simplified preview: no cone culling, no fault animation, no shadow map.
    private static readonly Vector4[] _previewData = new Vector4[MAX_LIGHTS * SLOT_STRIDE + 1];
    private static bool _previewQueued;
    private static bool _previewWarnedLayerMissing;

    // Deferred to the end of the editor frame (on scene load, other objects are not necessarily
    // ready during OnValidate) and deduplicated.
    public void QueuePreviewRefresh()
    {
        if (Application.isPlaying || _previewQueued || !gameObject.scene.IsValid()) return;
        _previewQueued = true;
        UnityEditor.EditorApplication.delayCall += () =>
        {
            _previewQueued = false;
            if (this != null && !Application.isPlaying) PushPreview();
        };
    }

    [ContextMenu("Refresh edit-mode lighting preview")]
    public void RefreshPreviewNow()
    {
        if (!Application.isPlaying) PushPreview();
    }

    private void PushPreview()
    {
        if (childLights == null) return;

        ApplyPreviewGlobals();

        if (isActiveAndEnabled)
            BuildPreviewData(PreviewViewerPosition(), _previewData, !HasPlatformLightLayerArray());
        else
            _previewData[0] = new Vector4(0f, 0f, 1f, 1f);   // manager disabled: no lights, as in play mode

        Shader.SetGlobalVectorArray("_UdonLightData", _previewData);
        UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
    }

    private Vector3 PreviewViewerPosition()
    {
        UnityEditor.SceneView view = UnityEditor.SceneView.lastActiveSceneView;
        if (view != null && view.camera != null) return view.camera.transform.position;
        if (Camera.main != null) return Camera.main.transform.position;
        return transform.position;
    }

    // Same names and default values as UploadStaticGlobals + the initial state of the toggles.
    private void ApplyPreviewGlobals()
    {
#if UNITY_ANDROID
            Texture2DArray layerArray = lightLayerArrayQuest;
            Texture reflectionArray = reflectionProbeArrayQuest;
            string platform = "Quest/Android";
#else
        Texture2DArray layerArray = lightLayerArrayPC;
        Texture reflectionArray = reflectionProbeArrayPC;
        string platform = "PC";
#endif
        bool layerMissing = layerArray == null;
        if (layerMissing != _previewWarnedLayerMissing)
        {
            _previewWarnedLayerMissing = layerMissing;
            if (layerMissing)
                Debug.LogWarning("[LightingManager] Edit mode preview: no Light Layer Array for " + platform
                                 + ", baked diffuse will stay black.");
        }

        Shader.SetGlobalTexture("_UdonLightmapArray", layerArray);
        if (layerArray != null)
            Shader.SetGlobalVector("_UdonLightmapArray_TexelSize",
                new Vector4(1f / layerArray.width, 1f / layerArray.height, layerArray.width, layerArray.height));
        Shader.SetGlobalFloat("_UdonLightmapArrayValid", layerArray != null ? 1f : 0f);
        Shader.SetGlobalFloat("_UdonLightmapSliceOffset", (float)lightmapGroupCount);

        Shader.SetGlobalTexture("_UdonCookieArray", cookieArray);
        Shader.SetGlobalFloat("_UdonCookieArrayValid", cookieArray != null ? 1f : 0f);

        Shader.SetGlobalTexture("_UdonReflectionProbeArray", reflectionArray);
        Shader.SetGlobalFloat("_UdonReflectionArrayValid", reflectionArray != null ? 1f : 0f);
        if (reflectionProbeData != null && reflectionProbeData.Length > 0)
            Shader.SetGlobalVectorArray("_UdonReflectionProbeData", reflectionProbeData);
        if (reflectionProbeHDR != null && reflectionProbeHDR.Length > 0)
            Shader.SetGlobalVectorArray("_UdonReflectionProbeHDR", reflectionProbeHDR);
        Shader.SetGlobalFloat("_UdonReflectionProbeCount", (float)reflectionProbeCount);
        Shader.SetGlobalFloat("_UdonReflectionProbeMaxMip", reflectionProbeMaxMip);

        Shader.SetGlobalFloat("_UdonLODDistanceNear", lodDistanceNear);
        Shader.SetGlobalFloat("_UdonLODDistanceFar", lodDistanceFar);
        Shader.SetGlobalFloat("_UdonLODMaxMip", lodAtFar);
        Shader.SetGlobalFloat("_UdonSpecCameraFadeEnd", specCameraFadeEnd);
        Shader.SetGlobalFloat("_UdonDiffuseStaticEnabled", _diffuseStaticEnabled ? 1f : 0f);
        Shader.SetGlobalFloat("_UdonDiffuseRealtimeEnabled", _diffuseRealtimeEnabled ? 1f : 0f);
        Shader.SetGlobalFloat("_UdonDirectionalEnabled", _directionalEnabled ? 1f : 0f);
        Shader.SetGlobalFloat("_UdonSSSEnabled", _sssEnabled ? 1f : 0f);
        Shader.SetGlobalFloat("_UdonRealtimeShadowsEnabled", _realtimeShadowsEnabled ? 1f : 0f);
    }

    private bool HasPlatformLightLayerArray()
    {
#if UNITY_ANDROID
            return lightLayerArrayQuest != null;
#else
        return lightLayerArrayPC != null;
#endif
    }

    // Same layout and sorting rules as BuildMergedGroups / SortNearest / FillUploadBuffers.
    // Eligible: active, neither directional nor "Not Important", diffuse or specular enabled, within rangeScale + range.
    // Order: closest influence-sphere edge first, regardless of type (interleaved), up to MAX_LIGHTS.
    private int BuildPreviewData(Vector3 viewer, Vector4[] dest, bool forceAllRealtime)
    {
        int n = childLights.Length;
        int[] bakedIdx = new int[n];
        float[] bakedDist = new float[n];
        int[] realtimeIdx = new int[n];
        float[] realtimeDist = new float[n];
        int bakedCount = 0, realtimeCount = 0;

        for (int li = 0; li < n; li++)
        {
            if (PreviewAt(childLightFaultState, li, LightFaultState.Normal) == LightFaultState.Off) continue;

            Light l = childLights[li];
            if (l == null || !l.enabled || !l.gameObject.activeInHierarchy) continue;
            if (l.type == LightType.Directional || l.renderMode == LightRenderMode.ForceVertex) continue;
            if (!PreviewAt(childLightDiffuseEnabled, li, true) && !PreviewAt(childLightSpecularDistance, li, true)) continue;

            Vector3 p = l.transform.position;
            float dx = viewer.x - p.x, dy = viewer.y - p.y, dz = viewer.z - p.z;
            float distSq = dx * dx + dy * dy + dz * dz;
            float dist = Mathf.Sqrt(distSq);
            float range = l.range;
            if (dist > rangeScale + range) continue;

            float edge = Mathf.Max(0f, dist - range);
            float sortKey = edge * edge + 0.01f * distSq;

            // stable sorted insertion, as in SortNearest
            if (forceAllRealtime || PreviewAt(childLightIsRealtime, li, true))
            {
                int j = realtimeCount - 1;
                while (j >= 0 && realtimeDist[j] > sortKey)
                {
                    realtimeIdx[j + 1] = realtimeIdx[j];
                    realtimeDist[j + 1] = realtimeDist[j];
                    j--;
                }
                realtimeIdx[j + 1] = li;
                realtimeDist[j + 1] = sortKey;
                realtimeCount++;
            }
            else
            {
                int j = bakedCount - 1;
                while (j >= 0 && bakedDist[j] > sortKey)
                {
                    bakedIdx[j + 1] = bakedIdx[j];
                    bakedDist[j + 1] = bakedDist[j];
                    j--;
                }
                bakedIdx[j + 1] = li;
                bakedDist[j + 1] = sortKey;
                bakedCount++;
            }
        }

        // Same two-pointer interleave as SortNearest: baked wins at equal key
        int count = 0;
        int bi = 0, ri = 0;
        int maxSlots = Mathf.Min(bakedCount + realtimeCount, MAX_LIGHTS);
        dest[0] = new Vector4((float)maxSlots, 0f, 1f, 1f);   // light count, -, reflections on, specular on

        while (count < maxSlots && (bi < bakedCount || ri < realtimeCount))
        {
            int li;
            if (bi < bakedCount && (ri >= realtimeCount || bakedDist[bi] <= realtimeDist[ri]))
                li = bakedIdx[bi++];
            else
                li = realtimeIdx[ri++];

            WritePreviewSlot(childLights[li], li, dest, 1 + count * SLOT_STRIDE, forceAllRealtime);
            count++;
        }

        for (int slot = count; slot < MAX_LIGHTS; slot++)
        {
            int b = 1 + slot * SLOT_STRIDE;
            for (int k = 0; k < 6; k++) dest[b + k] = Vector4.zero;
            dest[b + 6] = new Vector4(-1f, 0f, 0f, 0f);
            dest[b + 7] = new Vector4(0f, -1f, 0f, 0f);
        }

        return count;
    }

    private void WritePreviewSlot(Light l, int li, Vector4[] dest, int b, bool forceAllRealtime)
    {
        Transform t = l.transform;
        Vector3 pos = t.position, fwd = t.forward, right = t.right, up = t.up;
        Color c = l.color;

        bool realtime = forceAllRealtime || PreviewAt(childLightIsRealtime, li, true);
        float intensity = PreviewAt(childLightFaultState, li, LightFaultState.Normal) == LightFaultState.Off ? 0f : l.intensity;
        Vector2 half = PreviewAt(childLightHalfExtents, li, new Vector2(0.01f, 0.01f));

        float cosOuter = ComputeCosOuter(l.type, l.spotAngle);
        float cosInner = ComputeCosInner(cosOuter);

        dest[b + 0] = new Vector4(pos.x, pos.y, pos.z, intensity);
        dest[b + 1] = new Vector4(c.r, c.g, c.b, intensity);
        dest[b + 2] = new Vector4(fwd.x, fwd.y, fwd.z, cosOuter);
        dest[b + 3] = new Vector4(right.x, right.y, right.z, half.x);
        dest[b + 4] = new Vector4(up.x, up.y, up.z, half.y);
        // XYZ of the baked color is no longer read by the shader; only the realtime flag matters.
        dest[b + 5] = new Vector4(PreviewAt(childLightSourceRadius, li, 0.05f), 0f, 0f, realtime ? 1f : 0f);
        dest[b + 6] = new Vector4(
            (float)PreviewAt(childLightLayerSlices, li, -1),
            PreviewAt(childLightDiffuseEnabled, li, true) ? 1f : 0f,
            PreviewAt(childLightSpecularDistance, li, true) ? 1f : 0f,
            (float)PreviewAt(childLightGroupIndex, li, ~0));
        dest[b + 7] = new Vector4(
            (float)PreviewAt(childLightCookieSlice, li, -1), -1f,
            (float)(GetLightTypeInt(cosOuter) + 4 * Mathf.RoundToInt(l.range * RANGE_STEPS_PER_METER)),
            cosInner);
    }

    private static T PreviewAt<T>(T[] arr, int index, T fallback)
    {
        return (arr != null && index >= 0 && index < arr.Length) ? arr[index] : fallback;
    }
#endif
}