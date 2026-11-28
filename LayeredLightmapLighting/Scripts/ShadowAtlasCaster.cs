#if UDONSHARP
using UdonSharp;
#endif
using UnityEngine;
using VRC.SDKBase;

/// <summary>
/// Renders realtime shadow tiles into one 8 x 8 atlas.
/// Tiles are rendered by Unity's normal camera loop: this component configures an enabled camera
/// for one tile, but deliberately never calls Camera.Render().
///
/// Each camera in the pool renders at most one tile per frame. The pool size therefore defines
/// the hard per-frame rendering limit.
///
/// Tile keys are assigned by LightingManager:
///   face 0..5 : cube faces (+X, -X, +Y, -Y, +Z, -Z)
///   face 6    : spot frustum
///   face 7    : baked light, frustum aimed at the local player; player-only culling mask
///
/// The assigned tile set already follows LightingManager.SortNearest() view/range culling.
/// </summary>
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class ShadowAtlasCaster : UdonSharpBehaviour
{
    private const int SHADOW_TILES = 64;
    private const int ATLAS_COLS = 8;
    private const int ATLAS_ROWS = 8;
    private const int DATA_STRIDE = 4;
    private const int FACE_SPOT = 6;
    private const int FACE_PLAYER = 7;
    private const float MAX_PLAYER_FOV = 150f;

    public LightingManager lightingManager;

    [Header("Camera Pool")]
    [Tooltip("Primary camera. Unity renders it automatically when this component assigns it a tile.")]
    public Camera shadowCamera;
    [Tooltip("Additional cameras. One camera renders one atlas tile per frame. Use separate GameObjects.")]
    public Camera[] additionalShadowCameras;

    [Tooltip("Clear quad belonging to the primary camera. Required for a multi-camera pool.")]
    public Transform clearQuad;
    [Tooltip("One clear quad per additional camera, in the same order as Additional Shadow Cameras.")]
    public Transform[] additionalClearQuads;

    [Tooltip("What casts shadows for BAKED lights: the local player only. MirrorReflection includes the head.")]
    public LayerMask playerShadowMask = 1 << 18;

    [Header("Render Texture")]
    public RenderTexture shadowMap;
    [Tooltip("Resolution of one tile. Atlas = 8 x 8 tiles.")]
    public int tileResolution = 512;

    [Header("Replacement Shader")]
    public Shader shadowCasterShader;

    [Header("Refresh")]
    [Tooltip("Target refresh period in frames. 1 = refresh every active tile as fast as the camera pool allows.")]
    [Range(1, 120)] public int refreshIntervalFrames = 1;

    [Header("Runtime Debug")]
    [Tooltip("Number of active atlas tiles assigned by LightingManager.")]
    public int activeShadowTiles;
    [Tooltip("Active world shadow tiles (not baked player-only tiles).")]
    public int activeWorldShadowTiles;
    [Tooltip("Active baked player-only shadow tiles.")]
    public int activePlayerShadowTiles;
    [Tooltip("Tiles scheduled to render this PostLateUpdate. Unity renders the enabled cameras later in its camera loop.")]
    public int renderedTilesThisFrame;
    [Tooltip("Number of valid cameras in the pool.")]
    public int cameraPoolCount;
    [Tooltip("Measured average frame interval between refreshes of the same atlas tile.")]
    public float averageRefreshIntervalFrames;
    [Tooltip("Measured average refresh frequency per tile, in Hz.")]
    public float measuredRefreshRateHz;

    [Header("Projection")]
    [Tooltip("Near plane (m) of the shadow cameras.")]
    public float nearPlane = 0.05f;
    [Tooltip("FOV of cube faces. Slightly above 90 degrees so PCF has data at face seams.")]
    public float cubeFaceFov = 95f;
    [Tooltip("Radius of the sphere around the player covered by baked-light frustums, multiplied by avatar eye height.")]
    public float playerRadiusScale = 0.75f;
    [Tooltip("Depth bias in normalized depth (0..1 over the light range).")]
    public float depthBias = 0.002f;
    [Tooltip("Receiver offset along its normal (m).")]
    public float normalBias = 0.02f;

    // Shader IDs
    private int _shadowMapID;
    private int _shadowDataID;
    private int _atlasParamsID;
    private int _depthBiasID;
    private int _normalBiasID;

    // Compact camera pool. Null or unusable extra-camera entries are skipped during initialization.
    private Camera[] _poolCameras;
    private Transform[] _poolTransforms;
    private Transform[] _poolClearQuads;
    private int[] _poolWorldMask;
    private int[] _poolPlayerMask;
    private int[] _poolCurrentMask;
    private float[] _poolQuadNear;
    private int _poolCount;

    // Per-child light cache. Call RefreshLightCache() if spot angle or range changes at runtime.
    private Transform[] _lightTransforms;
    private float[] _lightSpotFov;
    private float[] _lightFar;
    private float[] _lightInvDepthLen;
    private int _lightCount;

    // Per-tile cache
    private float[] _tileX = new float[SHADOW_TILES];
    private float[] _tileY = new float[SHADOW_TILES];
    private Quaternion[] _faceRot = new Quaternion[7];
    private float _tileW;
    private float _tileH;
    private float _tileHalfW;
    private float _tileHalfH;

    // State
    private Vector4[] _shadowData = new Vector4[SHADOW_TILES * DATA_STRIDE];
    private int[] _renderedKey = new int[SHADOW_TILES];
    private int[] _slotStamp = new int[SHADOW_TILES];
    private int[] _lastRenderFrame = new int[SHADOW_TILES];
    private float[] _lastRenderTime = new float[SHADOW_TILES];
    private int[] _tileKey;
    private VRCPlayerApi _localPlayer;
    private int _playerFrame = -1;
    private Vector3 _playerCenter;
    private float _playerRadius;
    private int _refreshCursor;
    private int _frameId;
    private float _refreshCredits;
    private int _refreshSamples;
    private bool _initialized;

    void Start()
    {
        if (lightingManager == null || shadowCamera == null || shadowMap == null) return;

        _shadowMapID = VRCShader.PropertyToID("_UdonShadowMap");
        _shadowDataID = VRCShader.PropertyToID("_UdonShadowData");
        _atlasParamsID = VRCShader.PropertyToID("_UdonShadowAtlasParams");
        _depthBiasID = VRCShader.PropertyToID("_UdonShadowDepthBias");
        _normalBiasID = VRCShader.PropertyToID("_UdonShadowNormalBias");

        InitializeCameraPool();
        if (_poolCount == 0) return;

        // Atlas
        int width = tileResolution * ATLAS_COLS;
        int height = tileResolution * ATLAS_ROWS;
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
        shadowMap.filterMode = FilterMode.Point;
        shadowMap.wrapMode = TextureWrapMode.Clamp;
        shadowMap.Create();

        _localPlayer = Networking.LocalPlayer;

        _faceRot[0] = Quaternion.LookRotation(Vector3.right, Vector3.up);
        _faceRot[1] = Quaternion.LookRotation(Vector3.left, Vector3.up);
        _faceRot[2] = Quaternion.LookRotation(Vector3.up, Vector3.back);
        _faceRot[3] = Quaternion.LookRotation(Vector3.down, Vector3.forward);
        _faceRot[4] = Quaternion.identity;
        _faceRot[5] = Quaternion.LookRotation(Vector3.back, Vector3.up);
        _faceRot[6] = Quaternion.identity; // spot; player face computes its rotation per render

        _tileW = 1f / ATLAS_COLS;
        _tileH = 1f / ATLAS_ROWS;
        _tileHalfW = 0.5f * _tileW;
        _tileHalfH = 0.5f * _tileH;

        for (int s = 0; s < SHADOW_TILES; s++)
        {
            _tileX[s] = (s % ATLAS_COLS) * _tileW;
            _tileY[s] = (s / ATLAS_COLS) * _tileH;
            _renderedKey[s] = -1;
            _slotStamp[s] = -1;
            _lastRenderFrame[s] = -1;
            _lastRenderTime[s] = 0f;
        }

        RefreshLightCache();

        VRCShader.SetGlobalTexture(_shadowMapID, shadowMap);
        VRCShader.SetGlobalVector(_atlasParamsID, new Vector4(ATLAS_COLS, ATLAS_ROWS, 1f / width, 1f / height));
        ApplyBias();
        VRCShader.SetGlobalVectorArray(_shadowDataID, _shadowData);

        cameraPoolCount = _poolCount;
        _initialized = true;
    }

    private void InitializeCameraPool()
    {
        int extraCount = (additionalShadowCameras != null) ? additionalShadowCameras.Length : 0;
        int capacity = 1 + extraCount;

        _poolCameras = new Camera[capacity];
        _poolTransforms = new Transform[capacity];
        _poolClearQuads = new Transform[capacity];
        _poolWorldMask = new int[capacity];
        _poolPlayerMask = new int[capacity];
        _poolCurrentMask = new int[capacity];
        _poolQuadNear = new float[capacity];
        _poolCount = 0;

        int sourceWorldMask = shadowCamera.cullingMask;

        for (int i = 0; i < capacity; i++)
        {
            Camera cam = (i == 0) ? shadowCamera : additionalShadowCameras[i - 1];
            Transform quad = (i == 0)
                ? clearQuad
                : ((additionalClearQuads != null && i - 1 < additionalClearQuads.Length)
                    ? additionalClearQuads[i - 1] : null);

            if (cam == null) continue;

            // Without a clear quad the fallback camera clear may wipe the rest of the atlas.
            // Therefore only the primary camera is safe in this configuration.
            if (i > 0 && clearQuad == null) continue;
            if (i > 0 && quad == null) continue;

            int p = _poolCount++;
            _poolCameras[p] = cam;
            _poolTransforms[p] = cam.transform;
            _poolClearQuads[p] = quad;
            _poolWorldMask[p] = sourceWorldMask | ((quad != null) ? (1 << quad.gameObject.layer) : 0);
            _poolPlayerMask[p] = playerShadowMask.value | ((quad != null) ? (1 << quad.gameObject.layer) : 0);
            _poolCurrentMask[p] = 0;
            _poolQuadNear[p] = nearPlane;

            // Keep the camera enabled permanently so Unity's camera loop owns its timing.
            // An unused camera is made harmless (no culling, no clear, no atlas writes) below.
            cam.enabled = true;
            cam.depth = -100f + p * 0.01f;
            cam.clearFlags = CameraClearFlags.Nothing;
            cam.cullingMask = 0;
            cam.backgroundColor = Color.white;
            cam.depthTextureMode = DepthTextureMode.None;
            cam.allowHDR = false;
            cam.allowMSAA = false;
            cam.orthographic = false;
            cam.nearClipPlane = nearPlane;
            cam.aspect = 1f;
            cam.SetReplacementShader(shadowCasterShader, "RenderType");
            cam.targetTexture = shadowMap;

            if (quad != null)
            {
                quad.SetParent(_poolTransforms[p], false);
                quad.localPosition = new Vector3(0f, 0f, nearPlane * 4f);
                quad.localRotation = Quaternion.identity;
                quad.localScale = new Vector3(0.01f, 0.01f, 0.01f);
            }
        }
    }

    void OnEnable()
    {
        if (!_initialized) return;
        shadowMap.Create();
        VRCShader.SetGlobalTexture(_shadowMapID, shadowMap);
        for (int p = 0; p < _poolCount; p++)
        {
            if (_poolCameras[p] == null) continue;
            _poolCameras[p].enabled = true;
            _poolCameras[p].cullingMask = 0;
            _poolCameras[p].clearFlags = CameraClearFlags.Nothing;
            _poolCurrentMask[p] = 0;
        }
    }

    void OnDisable()
    {
        if (shadowMap != null) shadowMap.Release();
        for (int p = 0; p < _poolCount; p++)
            if (_poolCameras[p] != null) _poolCameras[p].enabled = false;

        if (!_initialized) return;
        for (int s = 0; s < SHADOW_TILES; s++) ClearSlot(s);
        VRCShader.SetGlobalVectorArray(_shadowDataID, _shadowData);
    }

    // Reads spot angle / range of every child light. Call again if they change at runtime.
    public void RefreshLightCache()
    {
        if (lightingManager == null) return;
        Light[] lights = lightingManager.childLights;
        _lightCount = (lights != null) ? lights.Length : 0;
        _lightTransforms = new Transform[_lightCount];
        _lightSpotFov = new float[_lightCount];
        _lightFar = new float[_lightCount];
        _lightInvDepthLen = new float[_lightCount];

        for (int i = 0; i < _lightCount; i++)
        {
            Light l = lights[i];
            if (l == null) continue;
            float far = Mathf.Max(l.range, nearPlane + 0.01f);
            _lightTransforms[i] = l.transform;
            _lightSpotFov[i] = l.spotAngle;
            _lightFar[i] = far;
            _lightInvDepthLen[i] = 1f / (far - nearPlane);
        }

        if (_initialized)
            for (int s = 0; s < SHADOW_TILES; s++) _renderedKey[s] = -2;
    }

    public void ApplyBias()
    {
        VRCShader.SetGlobalFloat(_depthBiasID, depthBias);
        VRCShader.SetGlobalFloat(_normalBiasID, normalBias);
    }

    /// <summary>
    /// Called by LightingManager.PostLateUpdate after tile assignment.
    /// The enabled pool cameras are rendered automatically by Unity later in its normal camera loop.
    /// </summary>
    public void RenderShadows()
    {
        renderedTilesThisFrame = 0;
        if (!_initialized || _poolCount == 0) return;

        if (_tileKey == null)
        {
            _tileKey = lightingManager.shadowTileKey;
            if (_tileKey == null) return;
        }

        _frameId++;
        bool dataChanged = false;

        // The tile list already passed LightingManager's diffuse/specular range and view-angle culling.
        activeShadowTiles = 0;
        activeWorldShadowTiles = 0;
        activePlayerShadowTiles = 0;
        for (int s = 0; s < SHADOW_TILES; s++)
        {
            int key = _tileKey[s];
            if (key < 0) continue;
            activeShadowTiles++;
            if ((key & 7) == FACE_PLAYER) activePlayerShadowTiles++;
            else activeWorldShadowTiles++;
        }

        // Generate refresh work in proportion to the number of active tiles.
        // With refreshIntervalFrames=1, the pool is kept fully busy while there are
        // at least as many active tiles as cameras. A smaller pool necessarily means
        // each individual tile is revisited over multiple frames.
        if (activeShadowTiles == 0)
            _refreshCredits = 0f;
        else
            _refreshCredits = Mathf.Min(_poolCount,
                _refreshCredits + (float)activeShadowTiles / Mathf.Max(1, refreshIntervalFrames));

        // 1. Invalidate changed/removed keys. Never let an old depth tile be sampled
        // with a new light's projection while waiting for a camera.
        for (int s = 0; s < SHADOW_TILES; s++)
        {
            int key = _tileKey[s];
            if (key == _renderedKey[s]) continue;
            if (_renderedKey[s] != -1)
            {
                ClearSlot(s);
                dataChanged = true;
            }
        }

        int cameraUsed = 0;

        // 2. New/changed tiles are rendered first. Player-only tiles first, then world tiles.
        for (int pass = 0; pass < 2 && cameraUsed < _poolCount; pass++)
        {
            bool wantPlayer = (pass == 0);
            for (int s = 0; s < SHADOW_TILES && cameraUsed < _poolCount; s++)
            {
                int key = _tileKey[s];
                if (key < 0 || key == _renderedKey[s]) continue;
                bool isPlayer = ((key & 7) == FACE_PLAYER);
                if (isPlayer != wantPlayer) continue;

                if (RenderSlot(s, key, cameraUsed))
                {
                    cameraUsed++;
                    _refreshCredits = Mathf.Max(0f, _refreshCredits - 1f);
                }
                dataChanged = true;
            }
        }

        // 3. Round-robin refresh of every active tile class with one shared budget.
        // This prevents a large number of baked-player tiles from starving world shadows.
        int budget = Mathf.FloorToInt(_refreshCredits);
        int tries = 0;
        while (budget > 0 && cameraUsed < _poolCount && tries < SHADOW_TILES)
        {
            tries++;
            _refreshCursor++;
            if (_refreshCursor >= SHADOW_TILES) _refreshCursor = 0;

            int key = _tileKey[_refreshCursor];
            if (key < 0 || key != _renderedKey[_refreshCursor]) continue;
            if (_slotStamp[_refreshCursor] == _frameId) continue;

            if (RenderSlot(_refreshCursor, key, cameraUsed))
            {
                cameraUsed++;
                budget--;
                _refreshCredits = Mathf.Max(0f, _refreshCredits - 1f);
                dataChanged = true;
            }
            else
            {
                // The slot was invalidated (for example, the baked light cannot reach the player).
                dataChanged = true;
            }
        }

        // Keep the cameras enabled for Unity's normal loop, but make unused ones inert.
        for (int p = cameraUsed; p < _poolCount; p++)
        {
            if (_poolCameras[p] == null) continue;
            _poolCameras[p].cullingMask = 0;
            _poolCameras[p].clearFlags = CameraClearFlags.Nothing;
            _poolCurrentMask[p] = 0;
        }

        renderedTilesThisFrame = cameraUsed;
        if (dataChanged)
            VRCShader.SetGlobalVectorArray(_shadowDataID, _shadowData);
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
        _playerRadius = eye * playerRadiusScale;
    }

    // false means no camera was needed (invalid light or baked light cannot reach the player).
    private bool RenderSlot(int s, int key, int poolIndex)
    {
        _renderedKey[s] = key;
        _slotStamp[s] = _frameId;

        int li = key >> 3;
        int face = key & 7;
        if (li >= _lightCount || _lightTransforms[li] == null)
        {
            ZeroSlot(s);
            return false;
        }

        Camera cam = _poolCameras[poolIndex];
        Transform camTransform = _poolTransforms[poolIndex];
        Transform quad = _poolClearQuads[poolIndex];
        if (cam == null || camTransform == null)
        {
            ZeroSlot(s);
            return false;
        }

        Transform lt = _lightTransforms[li];
        Vector3 lightPos = lt.position;
        float nearP = nearPlane;
        float farP = _lightFar[li];
        float invLen = _lightInvDepthLen[li];
        int mask = _poolWorldMask[poolIndex];

        if (face == FACE_PLAYER)
        {
            UpdatePlayerSphere();
            if (_playerRadius <= 0f)
            {
                ZeroSlot(s);
                return false;
            }

            Vector3 toPlayer = _playerCenter - lightPos;
            float d = toPlayer.magnitude;
            float r = _playerRadius;
            if (d - r > farP)
            {
                ZeroSlot(s);
                return false;
            }

            Vector3 dir = (d > 1e-4f) ? toPlayer / d : Vector3.down;
            Vector3 upHint = (Mathf.Abs(dir.y) > 0.99f) ? Vector3.forward : Vector3.up;
            camTransform.SetPositionAndRotation(lightPos, Quaternion.LookRotation(dir, upHint));
            cam.fieldOfView = (d > r * 1.05f)
                ? Mathf.Min(2f * Mathf.Asin(Mathf.Clamp(r / d, 0f, 1f)) * Mathf.Rad2Deg, MAX_PLAYER_FOV)
                : MAX_PLAYER_FOV;

            nearP = Mathf.Clamp(d - r, nearPlane, Mathf.Max(nearPlane, farP * 0.5f));
            invLen = 1f / Mathf.Max(farP - nearP, 1e-4f);
            mask = _poolPlayerMask[poolIndex];
        }
        else
        {
            camTransform.SetPositionAndRotation(lightPos, lt.rotation * _faceRot[face]);
            cam.fieldOfView = (face == FACE_SPOT) ? _lightSpotFov[li] : cubeFaceFov;
        }

        if (_poolCurrentMask[poolIndex] != mask)
        {
            cam.cullingMask = mask;
            _poolCurrentMask[poolIndex] = mask;
        }

        cam.rect = new Rect(_tileX[s], _tileY[s], _tileW, _tileH);
        cam.nearClipPlane = nearP;
        cam.farClipPlane = farP;

        // The clear quad must remain beyond the near plane or frustum culling can skip it.
        if (quad != null && nearP != _poolQuadNear[poolIndex])
        {
            quad.localPosition = new Vector3(0f, 0f, nearP * 1.5f + nearPlane * 2f);
            _poolQuadNear[poolIndex] = nearP;
        }

        // Unity renders this already-enabled camera in its normal camera loop. Do not call cam.Render().
        cam.clearFlags = (quad != null) ? CameraClearFlags.Nothing : CameraClearFlags.SolidColor;

        Matrix4x4 view = cam.worldToCameraMatrix;
        Matrix4x4 viewProj = cam.projectionMatrix * view;
        Vector4 r0 = viewProj.GetRow(0);
        Vector4 r1 = viewProj.GetRow(1);
        Vector4 r3 = viewProj.GetRow(3);
        Vector4 vz = view.GetRow(2);

        float bx = _tileX[s] + _tileHalfW;
        float by = _tileY[s] + _tileHalfH;
        int b = s * DATA_STRIDE;
        _shadowData[b + 0] = r0 * _tileHalfW + r3 * bx;
        _shadowData[b + 1] = r1 * _tileHalfH + r3 * by;
        _shadowData[b + 2] = r3;
        _shadowData[b + 3] = new Vector4(
            -vz.x * invLen,
            -vz.y * invLen,
            -vz.z * invLen,
            (-vz.w - nearP) * invLen);

        // Measure the real per-tile scheduling interval, not the requested target.
        float now = Time.realtimeSinceStartup;
        if (_lastRenderFrame[s] >= 0)
        {
            int frameInterval = _frameId - _lastRenderFrame[s];
            float timeInterval = now - _lastRenderTime[s];
            if (frameInterval > 0)
                averageRefreshIntervalFrames = (_refreshSamples == 0)
                    ? frameInterval
                    : Mathf.Lerp(averageRefreshIntervalFrames, frameInterval, 0.1f);
            if (timeInterval > 0.0001f)
            {
                float intervalHz = 1f / timeInterval;
                measuredRefreshRateHz = (_refreshSamples == 0)
                    ? intervalHz
                    : Mathf.Lerp(measuredRefreshRateHz, intervalHz, 0.1f);
            }
            _refreshSamples++;
        }
        _lastRenderFrame[s] = _frameId;
        _lastRenderTime[s] = now;

        return true;
    }

    private void ZeroSlot(int s)
    {
        int b = s * DATA_STRIDE;
        _shadowData[b + 0] = Vector4.zero;
        _shadowData[b + 1] = Vector4.zero;
        _shadowData[b + 2] = Vector4.zero;
        _shadowData[b + 3] = Vector4.zero;
    }

    private void ClearSlot(int s)
    {
        ZeroSlot(s);
        _renderedKey[s] = -1;
        _slotStamp[s] = -1;
        _lastRenderFrame[s] = -1;
        _lastRenderTime[s] = 0f;
    }
}
