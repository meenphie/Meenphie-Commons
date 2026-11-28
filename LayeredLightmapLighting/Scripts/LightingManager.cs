#if UDONSHARP
using UdonSharp;
#endif
using UnityEngine;
using VRC.SDKBase;

public enum LightFaultState { Normal, Broken, Panic, Off }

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
/// </summary>
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class LightingManager : UdonSharpBehaviour
{
    // Constants
    private const int MAX_LIGHTS = 32;          // must stay consistent with _UdonLightData[MAX_LIGHTS * 8 + 1] on the shader side
    private const int SLOT_STRIDE = 8;
    private const float RANGE_STEPS_PER_METER = 16f;   // must stay consistent with UdonPackedLightRange in the shader
    public const int MAX_SHADOW_TILES = 64;     // must stay consistent with ShadowAtlasCaster.SHADOW_TILES and UDON_SHADOW_TILES
    public const int SHADOW_FACE_SPOT = 6;      // tile key face value for a single spot frustum (0..5 = cube faces)
    public const int SHADOW_FACE_PLAYER = 7;    // baked light: 1 frustum aimed at the local player, player-only casters
    private const float WIDE_SPOT_COS = 0.5f;   // spot angle > 120°: hemisphere (5 cube faces), same test in the shader

    private const float MOTION_EPSILON_SQ = 0.000001f;      // 1 mm
    private const float ROTATION_EPSILON_DOT = 0.9998477f;  // ~2° difference
    private const float COLOR_EPSILON = 0.004f;
    private const float INTENSITY_EPSILON = 0.001f;
    private const float SMOOTHING_HALF_LIFE = 0.5f;

    private const float FAULT_FADE_SPEED = 15.0f;
    private const float PANIC_ON_MEAN_SLOW = 0.30f;
    private const float PANIC_ON_MEAN_FAST = 0.01f;
    private const float PANIC_OFF_MEAN_SLOW = 0.80f;
    private const float PANIC_OFF_MEAN_FAST = 0.02f;

    public const float UPDATE_INTERVAL = 1f / 90f;          // minimum interval between two upload passes
    public const float VIEWER_UPDATE_INTERVAL = 1f / 10f;   // distance re-sort frequency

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
    public ShadowAtlasCaster shadowAtlasCaster;
    [Tooltip("Maximum number of lights with a realtime shadow (closest first). 0 = no shadow. " +
             "Tiles used: spot 1 (5 if angle > 120°), area 5, point 6; the atlas has 64.")]
    [Range(0, MAX_LIGHTS)] public int maxShadowLights = MAX_LIGHTS;
    [HideInInspector] public int[] shadowTileKey;        // atlas tile -> child * 8 + face (-1 = free), read by ShadowAtlasCaster
    [HideInInspector] public int[] mergedToShadowSlot;   // merged -> first tile of its block (-1 = none)

    [Header("8. Animation & Audio")]
    public AudioClip faultAudioClip;
    [Range(0f, 1f)] public float audioMasterVolume = 1.0f;

    [Header("9. Performance Metrics")]
    [Tooltip("Uncheck to stop measurements once tuning is finished.")]
    public bool collectMetrics = true;
    public float avgShaderUpdatesPerSecond;
    public float avgUdonMsPerFrame;

    [Header("Shadow Debug (Runtime)")]
    [Tooltip("Lights that currently own at least one allocated shadow tile.")]
    public int debugShadowLights;
    [Tooltip("Total active atlas tiles allocated to shadows.")]
    public int debugShadowTiles;
    [Tooltip("Active world shadow tiles (spot/area/point faces).")]
    public int debugShadowWorldTiles;
    [Tooltip("Active baked player-only shadow tiles.")]
    public int debugShadowPlayerTiles;
    [Tooltip("Tiles scheduled for rendering this frame. Unity draws the enabled cameras later in its camera loop.")]
    public int debugShadowRendersThisFrame;
    [Tooltip("Number of cameras in the shadow-camera pool.")]
    public int debugShadowCameraCount;
    [Tooltip("Measured average number of frames between refreshes of the same tile.")]
    public float debugShadowAverageRefreshFrames;
    [Tooltip("Measured refresh frequency per tile, in Hz.")]
    public float debugShadowRefreshRateHz;

    [Header("10. Light Sources (Auto-filled)")]
    public Light[] childLights;

    [HideInInspector] public Vector2[] childLightHalfExtents;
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

    // Debug counters (runtime readable, written by SortNearest / BuildMergedGroups)
    [HideInInspector] public int activeSpecularCount;   // slots using specular in the last upload pass

#if UNITY_EDITOR
    [Header("11. Debug (Editor only)")]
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
    private float _debugTimer;
    private int _debugUpdateCount;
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
    private bool[] _shadowKeep = new bool[MAX_SHADOW_TILES];   // indexed by first tile of a block
    private bool[] _slotWantsShadow = new bool[MAX_LIGHTS];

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

    // Metrics
    private float _emaShaderUpdatesPerSecond;
    private float _emaUdonMs;
    private float _lastRateUpdateTime;
    private int _shaderUpdateCounter;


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

        UploadStaticGlobals();

        ValidateChildArrays();
        _childCount = (childLights != null) ? childLights.Length : 0;
        CacheChildData();
        AllocateMergeBuffers();
        AllocatePhysicalAnimState();

        _lastRateUpdateTime = Time.realtimeSinceStartup;

#if UNITY_EDITOR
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

        Debug.Log($"[ID] Diffuse={VRCShader.PropertyToID("_UdonDiffuseArray")} " +
                  $"Normal={VRCShader.PropertyToID("_UdonNormalArray")} " +
                  $"Metallic={VRCShader.PropertyToID("_UdonMetallicArray")} " +
                  $"Roughness={VRCShader.PropertyToID("_UdonRoughnessArray")} " +
                  $"Emission={VRCShader.PropertyToID("_UdonEmissionArray")} " +
                  $"Table={VRCShader.PropertyToID("_UdonMaterialTable")}");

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
        _childCosOuter = new float[n];
        _childCosInner = new float[n];
        _childAudioSources = new AudioSource[n];
        _lastEnabledState = new bool[n];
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
        if (_isReady) PushMeshArrayGlobals();
        if (_localPlayer == null) return;
        // Lights may have changed while the manager was disabled: rebuild everything.
        // Shadow tiles stay assigned per child: AssignShadowSlots frees the ones that are no longer valid.
        _mergedDirty = true;
        _lastFinalCount = -1;
        _viewerTickTimer = 0f;
        lastViewerPos = new Vector3(float.MaxValue, 0, 0);
    }

    void OnDisable()
    {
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
        float startTime = collectMetrics ? Time.realtimeSinceStartup : 0f;

#if UNITY_EDITOR
        shaderWasUpdated = false;
        shaderUpdatesThisFrame = 0;
#endif
        if (!_isReady) return;

        float dt = Time.deltaTime;
        _tickAccumDt += dt;
        _viewerTickTimer += dt;

        bool lightsChanged = false;
        _pollAccumDt += dt;
        if (_pollAccumDt >= enabledPollInterval)
        {
            _pollAccumDt = 0f;
            lightsChanged = PollEnabledStates();
        }

        if (lightsChanged)
        {
            _mergedDirty = true;
            ForceRefresh();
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
                // Fast path: only the realtime lights present in a slot are re-read
                if (UpdateLiveData()) UploadLightData();
                _tickAccumDt = 0f;
            }
        }

        // The caster schedules shadow tiles every PostLateUpdate; Unity renders its enabled cameras later.
        if (shadowAtlasCaster != null && shadowAtlasCaster.enabled)
        {
            shadowAtlasCaster.RenderShadows();
            debugShadowTiles = shadowAtlasCaster.activeShadowTiles;
            debugShadowWorldTiles = shadowAtlasCaster.activeWorldShadowTiles;
            debugShadowPlayerTiles = shadowAtlasCaster.activePlayerShadowTiles;
            debugShadowRendersThisFrame = shadowAtlasCaster.renderedTilesThisFrame;
            debugShadowCameraCount = shadowAtlasCaster.cameraPoolCount;
            debugShadowAverageRefreshFrames = shadowAtlasCaster.averageRefreshIntervalFrames;
            debugShadowRefreshRateHz = shadowAtlasCaster.measuredRefreshRateHz;
        }
        else
        {
            debugShadowRendersThisFrame = 0;
            debugShadowCameraCount = 0;
        }

        if (collectMetrics) UpdateMetrics(startTime, dt);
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

    private void UploadLightData()
    {
        if (_liveModActive) ApplyLiveModulation();
        VRCShader.SetGlobalVectorArray(_lightDataID, _shaderData);
        _shaderUpdateCounter++;
#if UNITY_EDITOR
        shaderWasUpdated = true;
        shaderUpdatesThisFrame++;
        totalShaderUpdates++;
        _debugUpdateCount++;
#endif
    }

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

#if UNITY_EDITOR
        _debugTimer += dt;
        if (_debugTimer >= 1.0f)
        {
            float currentRate = _debugUpdateCount / _debugTimer;
            shaderUpdatesPerSecond = Mathf.Lerp(shaderUpdatesPerSecond, currentRate, 0.1f);
            _debugTimer = 0f;
            _debugUpdateCount = 0;
        }
#endif
    }

    public void Tick(float dt)
    {
        if (!_isReady) return;

        bool mergedRebuilt = false;
        if (_mergedDirty) { BuildMergedGroups(); _mergedDirty = false; mergedRebuilt = true; }

        // Sorting (and everything that depends on it) is only redone every VIEWER_UPDATE_INTERVAL
        // or after a rebuild; in between, _indices and the slot maps remain valid.
        bool viewerDue = mergedRebuilt || _viewerTickTimer >= VIEWER_UPDATE_INTERVAL || _lastFinalCount < 0;
        int finalCount = _lastFinalCount;
        if (viewerDue)
        {
            _viewerTickTimer = 0f;

            Vector3 viewerPos;
            if (_localPlayer != null)
            {
                VRCPlayerApi.TrackingData head = _localPlayer.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
                viewerPos = head.position;
                _viewForward = (head.rotation * Vector3.forward).normalized;
            }
            else
            {
                viewerPos = _thisTransform.position;
                _viewForward = _thisTransform.forward;
            }

            finalCount = SortNearest(viewerPos);
            lastViewerPos = viewerPos;
            RebuildSlotMaps(finalCount);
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

        if (isDirty)
        {
            AssignShadowSlots(finalCount);
            FillUploadBuffers(finalCount);
        }

        bool liveChanged = UpdateLiveData();
        bool animated = TickPhysicalAnimation(dt);
        if (mergedRebuilt || _animCount > 0 || _audioPlayingCount > 0) TickAudio();

        if (isDirty || animated || liveChanged) UploadLightData();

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
            // XYZ of the baked color is no longer read by the shader; only the realtime flag matters.
            mergedBakedCol[mi] = new Vector4(0f, 0f, 0f, isRealtime ? 1f : 0f);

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

        // Same view angle for diffuse and specular
        float cosHalfFov = Mathf.Cos(fovCullAngle * 0.5f * Mathf.Deg2Rad);

        float vx = viewerPos.x, vy = viewerPos.y, vz = viewerPos.z;
        float fx = _viewForward.x, fy = _viewForward.y, fz = _viewForward.z;

        int bakedCount = 0, realtimeCount = 0;

        for (int i = 0; i < mergedCount; i++)
        {
            if (mergedFaultState[i] == LightFaultState.Off) continue;

            bool isRealtime = IsEffectivelyRealtime(_mergedToChild[i]);
            bool canDiffuse = mergedDiffuseEnabled[i] && diffuseGloballyOn;
            bool specAllowed = mergedSpecularEnabled[i] && _specularEnabled
                               && (_diffuseRealtimeEnabled || !isRealtime);
            if (!canDiffuse && !specAllowed) continue;

            Vector4 mp = mergedPos[i];
            float dx = vx - mp.x, dy = vy - mp.y, dz = vz - mp.z;
            float distSq = dx * dx + dy * dy + dz * dz;
            float dist = Mathf.Sqrt(distSq);
            float lightRange = mergedRange[i];

            // Global cap, range included: a big light slightly beyond rangeScale still lights pixels near the viewer
            if (dist > rangeScale + lightRange) continue;

            // Specular reach from the viewer: triangle inequality.
            // A specular pixel is within specCameraFadeEnd of the viewer AND within lightRange of the light,
            // so the light itself can be up to specCameraFadeEnd + lightRange away.
            float specReach = specCameraFadeEnd + specCullMargin + lightRange;
            bool withinDiffuse = canDiffuse;   // rangeScale + range already bounds it
            bool withinSpec = specAllowed && dist <= specReach;
            if (!withinDiffuse && !withinSpec) continue;

            // Cone culling, only beyond coneCullMinDistance + range (avoids popping of nearby lights)
            float coneMin = coneCullMinDistance + lightRange;
            if (dist > coneMin)
            {
                float cosAngle = ((mp.x - vx) * fx + (mp.y - vy) * fy + (mp.z - vz) * fz) / dist;
                if (cosAngle < cosHalfFov) continue;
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

        // Debug: how many of the slots that made it are actually using specular
        int specSlots = 0;
        if (_specularEnabled)
        {
            for (int i = 0; i < count; i++)
                if (mergedSpecularEnabled[_indices[i]]) specSlots++;
        }
        activeSpecularCount = specSlots;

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

    // Baked lights with castsShadow get one tile: the local player's shadow only (see ShadowAtlasCaster).
    // Each shadowed light present in a slot owns a contiguous block of atlas tiles, sized to what its diffuse covers:
    // spot = 1 frustum (cone), wide spot (> 120°) and area = 5 cube faces (front hemisphere), point = 6 cube faces.
    // A light keeps its block while it stays in a slot (no re-render when slots are reordered); new lights take
    // the first free run of tiles, closest first. shadowTileKey[tile] = child * 8 + face, read by ShadowAtlasCaster.
    private void AssignShadowSlots(int finalCount)
    {
        for (int i = 0; i < mergedCount; i++) mergedToShadowSlot[i] = -1;
        for (int s = 0; s < MAX_SHADOW_TILES; s++) _shadowKeep[s] = false;

        int maxLights = Mathf.Clamp(maxShadowLights, 0, MAX_LIGHTS);
        int wanted = 0;

        // 1. Which slots want a shadow; their current block is kept
        for (int i = 0; i < finalCount; i++)
        {
            int mi = _indices[i];
            int li = _mergedToChild[mi];
            bool wants = wanted < maxLights
                         && mergedCastShadow[mi]
                         && mergedFaultState[mi] != LightFaultState.Off;
            _slotWantsShadow[i] = wants;
            if (!wants) continue;
            wanted++;

            int start = _childShadowSlot[li];
            if (start >= 0) _shadowKeep[start] = true;
        }

        // 2. Free the blocks whose light left
        for (int s = 0; s < MAX_SHADOW_TILES; s++)
        {
            int key = shadowTileKey[s];
            if (key < 0) continue;
            int li = key >> 3;
            int start = _childShadowSlot[li];
            if (start >= 0 && _shadowKeep[start]) continue;
            shadowTileKey[s] = -1;
            _childShadowSlot[li] = -1;
        }

        // 3. Give a free block to the new ones (slots are sorted by distance: closest first)
        for (int i = 0; i < finalCount; i++)
        {
            if (!_slotWantsShadow[i]) continue;
            int mi = _indices[i];
            int li = _mergedToChild[mi];

            int start = _childShadowSlot[li];
            if (start < 0)
            {
                int n = _childShadowFaces[li];
                start = FindFreeTileRun(n);
                if (start < 0) continue;   // atlas full: no shadow for this light
                for (int f = 0; f < n; f++)
                    shadowTileKey[start + f] = li * 8 + (_childShadowPlayer[li] ? SHADOW_FACE_PLAYER
                                                        : (n == 1 ? SHADOW_FACE_SPOT : f));
                _childShadowSlot[li] = start;
            }
            mergedToShadowSlot[mi] = start;
        }

        UpdateShadowAssignmentDebug();
    }

    private void UpdateShadowAssignmentDebug()
    {
        debugShadowLights = 0;
        for (int i = 0; i < mergedCount; i++)
            if (mergedToShadowSlot[i] >= 0) debugShadowLights++;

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

        if (shadowAtlasCaster != null)
            shadowAtlasCaster.enabled = enabled;
    }

    // Maximum number of shadowed lights (0 = none). Name kept for existing callers.
    public void SetActiveShadowSlots(int count)
    {
        maxShadowLights = Mathf.Clamp(count, 0, MAX_LIGHTS);
        ForceRefresh();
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
        dest[b + 5] = new Vector4(0f, 0f, 0f, realtime ? 1f : 0f);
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