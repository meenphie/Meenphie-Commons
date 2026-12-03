using System.Collections.Generic;
using UnityEngine;
using UnityEditor;

[CustomEditor(typeof(Light))]
[CanEditMultipleObjects]
public class LightInspector : Editor
{
    private Editor _defaultEditor;
    private bool _foldoutOpen = true;

    // Derived from the manager enum: stays in sync if a state is added.
    private static readonly string[] FaultStateNames = System.Enum.GetNames(typeof(LightFaultState));

    // FindObjectsOfType on every IMGUI event (several per frame, one more on every mouse move)
    // is expensive in a large scene: the list is kept for one second.
    private static LightingManager[] _managers;
    private static double _managersTime = -10.0;
    private const double ManagerCacheSeconds = 1.0;

    // In Play mode, the LightingManager seen by this editor is the C# proxy: MarkDirty() would run on it and not in
    // the running Udon program. SendCustomEvent (inherited from UdonSharpBehaviour) sends the event to the program.
    private static readonly System.Reflection.MethodInfo SendCustomEventMethod =
        typeof(LightingManager).GetMethod("SendCustomEvent", new[] { typeof(string) });

    // Lifecycle
    private void OnSceneGUI()
    {
        var method = _defaultEditor?.GetType().GetMethod("OnSceneGUI",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        method?.Invoke(_defaultEditor, null);
    }

    private void OnEnable()
    {
        _managers = null;
        var defaultEditorType = System.Type.GetType("UnityEditor.LightEditor, UnityEditor");
        if (defaultEditorType != null)
            _defaultEditor = CreateEditor(targets, defaultEditorType);
    }

    private void OnDisable()
    {
        if (_defaultEditor != null)
        {
            DestroyImmediate(_defaultEditor);
            _defaultEditor = null;
        }
    }

    // Main GUI

    public override void OnInspectorGUI()
    {
        EditorGUI.BeginChangeCheck();
        if (_defaultEditor != null)
            _defaultEditor.OnInspectorGUI();
        else
            base.OnInspectorGUI();
        bool lightEdited = EditorGUI.EndChangeCheck();

        // Intensity, color, type... modified in the standard part: the edit-mode preview must follow.
        if (lightEdited) QueuePreviewForSelection();

        EditorGUILayout.Space(6);
        DrawLayeredLightingFoldout();
    }

    // U# compiles the whole assembly (inspector included) with COMPILER_UDONSHARP defined: QueuePreviewRefresh only exists
    // in the manager's editor block, so the calls are guarded the same way.
    private void QueuePreviewForSelection()
    {
#if !COMPILER_UDONSHARP
        if (Application.isPlaying) return;

        var seen = new HashSet<LightingManager>();
        foreach (Object t in targets)
        {
            Light light = t as Light;
            if (light == null) continue;

            int index;
            LightingManager mgr = FindManagerFor(light, out index);
            if (mgr != null && seen.Add(mgr)) mgr.QueuePreviewRefresh();
        }
#endif
    }

    // Entry struct

    private struct Entry
    {
        public LightingManager manager;
        public int index;
        public Light light;
    }

    // Foldout

    private void DrawLayeredLightingFoldout()
    {
        _foldoutOpen = EditorGUILayout.BeginFoldoutHeaderGroup(_foldoutOpen, "Layered Lighting");
        if (!_foldoutOpen)
        {
            EditorGUILayout.EndFoldoutHeaderGroup();
            return;
        }

        EditorGUI.indentLevel++;

        var tracked = new List<Entry>();
        var untracked = new List<string>();

        foreach (Object t in targets)
        {
            Light light = t as Light;
            if (light == null) continue;

            int index;
            LightingManager mgr = FindManagerFor(light, out index);

            if (!IsTracked(mgr, index))
            {
                untracked.Add(light.gameObject.name);
                continue;
            }

            tracked.Add(new Entry { manager = mgr, index = index, light = light });
        }

        if (tracked.Count > 0)
        {
            DrawIgnoredNotice(tracked);
            DrawRenderingSection(tracked);
            DrawCookieSection(tracked);
            DrawAnimationSection(tracked);
        }

        if (untracked.Count > 0)
        {
            string names = string.Join(", ", untracked.ToArray());
            EditorGUILayout.HelpBox(
                tracked.Count > 0
                    ? $"Not yet tracked by a LightingManager: {names}."
                    : $"{names} is not tracked by any LightingManager in the scene.",
                MessageType.Info);
        }

        EditorGUI.indentLevel--;
        EditorGUILayout.EndFoldoutHeaderGroup();
    }

    // Sections

    // The manager never sends directional lights or those with Render Mode "Not Important" to the shader.
    private static void DrawIgnoredNotice(List<Entry> tracked)
    {
        var names = new List<string>();
        foreach (var e in tracked)
            if (e.light.type == LightType.Directional || e.light.renderMode == LightRenderMode.ForceVertex)
                names.Add(e.light.gameObject.name);

        if (names.Count == 0) return;

        EditorGUILayout.HelpBox(
            "Ignored by the LightingManager (directional, or Render Mode = Not Important): "
            + string.Join(", ", names.ToArray()) + ". The settings below have no effect on them.",
            MessageType.Warning);
    }

    private static void DrawRenderingSection(List<Entry> tracked)
    {
        EditorGUILayout.LabelField("Rendering", EditorStyles.boldLabel);

        DrawSharedToggle(
            tracked, "Is Realtime",
            "Forces the selected light(s) into the analytic (non-lightmap) diffuse branch.",
            e => e.manager.childLightIsRealtime[e.index],
            (e, v) => e.manager.childLightIsRealtime[e.index] = v);

        DrawSharedToggle(
            tracked, "Diffuse",
            "Include the selected light(s) in the diffuse channel.",
            e => e.manager.childLightDiffuseEnabled[e.index],
            (e, v) => e.manager.childLightDiffuseEnabled[e.index] = v);

        DrawSharedToggle(
            tracked, "Specular",
            "Include the selected light(s) in the specular channel.",
            e => e.manager.childLightSpecularDistance[e.index],
            (e, v) => e.manager.childLightSpecularDistance[e.index] = v);

        DrawSharedToggle(
            tracked, "Casts Shadow",
            "Marks the light as eligible for a shadow atlas tile (LightingManager > Shadow Camera Pool), " +
            "regardless of the native Shadow Type of the Light component.",
            e => e.manager.childLightCastsShadow[e.index],
            (e, v) => e.manager.childLightCastsShadow[e.index] = v);

        // Shadow priority: Important = shadow always granted (outside the Max Shadow Tiles budget).
        bool prioOk = true;
        bool anyCasts = false;
        foreach (var e in tracked)
        {
            if (!Has(e.manager.childLightShadowImportant, e.index)) { prioOk = false; break; }
            if (e.manager.childLightCastsShadow[e.index]) anyCasts = true;
        }

        if (prioOk)
        {
            EditorGUI.BeginDisabledGroup(!anyCasts);
            DrawSharedDropdown(
                tracked, "Shadow Priority",
                "Not Important: the shadow is only given to the closest lights, within LightingManager > Max Shadow Tiles " +
                "(a TILE budget: spot 1, area/wide spot 5, point 6, baked-light player 1; the atlas holds 64). " +
                "Important: the shadow is always given (while the light is selected by the manager), " +
                "and it does not count in the Max Shadow Tiles budget.",
                new[] { "Not Important", "Important" },
                e => e.manager.childLightShadowImportant[e.index] ? 1 : 0,
                (e, v) => e.manager.childLightShadowImportant[e.index] = (v == 1));
            EditorGUI.EndDisabledGroup();
        }
        else
        {
            EditorGUILayout.HelpBox(
                "Shadow Priority array is not sized yet. Select the LightingManager once (or re-save the scene) so it gets resized.",
                MessageType.Info);
        }

        // Realtime / lightmap consistency: a "baked" light without a slice adds no diffuse;
        // a "realtime" light ignores the baked lightmap that exists for it.
        int bakedNoSlice = 0, realtimeWithSlice = 0;
        foreach (var e in tracked)
        {
            bool realtime = e.manager.childLightIsRealtime[e.index];
            int slice = SliceOf(e);
            if (!realtime && slice < 0) bakedNoSlice++;
            if (realtime && slice >= 0) realtimeWithSlice++;
        }

        if (tracked.Count == 1)
        {
            int slice = SliceOf(tracked[0]);
            EditorGUILayout.LabelField("Lightmap slice", slice >= 0 ? slice.ToString() : "none (-1)");
        }

        if (bakedNoSlice > 0)
            EditorGUILayout.HelpBox(
                bakedNoSlice + " light(s) set to Baked without a lightmap slice: they add no diffuse (specular only). " +
                "Re-run the layer bake, or tick Is Realtime.",
                MessageType.Warning);

        if (realtimeWithSlice > 0)
            EditorGUILayout.HelpBox(
                realtimeWithSlice + " light(s) set to Realtime while a baked lightmap exists: it is ignored, " +
                "the light goes through analytic diffuse.",
                MessageType.Info);
    }

    private static void DrawCookieSection(List<Entry> tracked)
    {
        EditorGUILayout.Space(6);
        EditorGUILayout.LabelField("Cookie", EditorStyles.boldLabel);

        // Arrays are no longer modified while drawing (merely selecting a light used to dirty the scene).
        bool arraysOk = true;
        foreach (var e in tracked)
            if (!CookieArraysOk(e.manager)) { arraysOk = false; break; }

        if (!arraysOk)
        {
            EditorGUILayout.HelpBox("The cookie arrays do not match the size of childLights.", MessageType.Warning);
            if (GUILayout.Button("Resize cookie arrays"))
                FixCookieArrays(tracked);
            return;
        }

        DrawSharedObjectField(
            tracked, "Cookie Texture",
            "Assign a Texture2D cookie. It will be used on dynamic meshes and for lights marked as realtime.",
            e => e.manager.childLightCookieTexture[e.index],
            (e, v) => e.manager.childLightCookieTexture[e.index] = v,
            false);   // no direct runtime effect: the texture is used to bake the cookie array

        bool allPoint = true;
        foreach (var e in tracked)
            if (e.light.type != LightType.Point) { allPoint = false; break; }

        if (allPoint)
        {
            EditorGUILayout.HelpBox("Point lights ignore cookies (only Spot and Area lights use them).", MessageType.Info);
        }
        else if (tracked.Count == 1
                 && tracked[0].manager.childLightIsRealtime[tracked[0].index]
                 && tracked[0].manager.childLightCookieTexture[tracked[0].index] == null)
        {
            EditorGUILayout.HelpBox(
                "No cookie texture assigned. Use the Cookie Texture field above to assign a Texture2D.",
                MessageType.Info);
        }
    }

    private static void DrawAnimationSection(List<Entry> tracked)
    {
        EditorGUILayout.Space(6);
        EditorGUILayout.LabelField("Animation", EditorStyles.boldLabel);

        DrawSharedDropdown(
            tracked, "State",
            "Normal: not animated.\nBroken: slow irregular blink with smooth fade.\nPanic: rapid erratic flicker at random intensities.\nOff: forced to zero intensity.",
            FaultStateNames,
            e => (int)e.manager.childLightFaultState[e.index],
            (e, v) => e.manager.childLightFaultState[e.index] = (LightFaultState)v);   // changing state => rebuild

        bool anyBroken = false, anyPanic = false;
        foreach (var e in tracked)
        {
            var s = e.manager.childLightFaultState[e.index];
            if (s == LightFaultState.Broken) anyBroken = true;
            if (s == LightFaultState.Panic) anyPanic = true;
        }

        // Timing sliders do not require a rebuild: the manager re-reads these arrays on every tick.
        if (anyBroken)
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Broken timing", EditorStyles.miniBoldLabel);

            DrawSharedSlider(
                tracked, "On min",
                "Minimum duration (seconds) the light stays on per blink.",
                0.001f, 5f,
                e => e.manager.childLightBrokenOnMin[e.index],
                (e, v) => e.manager.childLightBrokenOnMin[e.index] = v, false);

            DrawSharedSlider(
                tracked, "On max",
                "Maximum duration (seconds) the light stays on per blink.",
                0.001f, 5f,
                e => e.manager.childLightBrokenOnMax[e.index],
                (e, v) => e.manager.childLightBrokenOnMax[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Off min",
                "Minimum duration (seconds) the light stays off per blink.",
                0.001f, 5f,
                e => e.manager.childLightBrokenOffMin[e.index],
                (e, v) => e.manager.childLightBrokenOffMin[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Off max",
                "Maximum duration (seconds) the light stays off per blink.",
                0.001f, 5f,
                e => e.manager.childLightBrokenOffMax[e.index],
                (e, v) => e.manager.childLightBrokenOffMax[e.index] = v, false);

            DrawSharedSlider(
                tracked, "On intensity",
                "Intensity multiplier (0–1) applied to the light's base intensity when it is in its on-phase.",
                0f, 1f,
                e => e.manager.childLightBrokenOnIntensity[e.index],
                (e, v) => e.manager.childLightBrokenOnIntensity[e.index] = v, false);

            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Broken organic texture", EditorStyles.miniBoldLabel);

            DrawSharedSlider(
                tracked, "Noise amount",
                "Depth of the low-frequency breathing applied during the ON phase. 0 = flat, 1 = maximum depth.",
                0f, 1f,
                e => e.manager.childLightBrokenNoiseAmount[e.index],
                (e, v) => e.manager.childLightBrokenNoiseAmount[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Ember",
                "Residual warm glow during the OFF phase. 0 = pure black, 0.2 = hot filament still cooling.",
                0f, 0.2f,
                e => e.manager.childLightBrokenEmber[e.index],
                (e, v) => e.manager.childLightBrokenEmber[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Sputter",
                "Turn-on catch + dying flicker intensity. 0 = clean, 1 = maximum.",
                0f, 1f,
                e => e.manager.childLightBrokenSputter[e.index],
                (e, v) => e.manager.childLightBrokenSputter[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Fade speed",
                "How fast the intensity reaches its target each tick. Low values (3-6) make the organic texture visible; high (>15) looks binary.",
                1f, 30f,
                e => e.manager.childLightBrokenFadeSpeed[e.index],
                (e, v) => e.manager.childLightBrokenFadeSpeed[e.index] = v, false);
        }

        if (anyPanic)
        {
            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Panic timing", EditorStyles.miniBoldLabel);

            DrawSharedSlider(
                tracked, "Speed",
                "Controls how fast the light flickers. 0 = slow sparse blinks, 1 = rapid near-continuous strobe. " +
                "LightAnomalyController overwrites this at runtime based on proximity.",
                0f, 1f,
                e => e.manager.childLightPanicSpeed[e.index],
                (e, v) => e.manager.childLightPanicSpeed[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Intensity min",
                "Minimum random multiplier applied to the light's base intensity during a Panic on-phase. Values above 1 overshoot the base intensity.",
                0f, 2f,
                e => e.manager.childLightPanicIntensityMin[e.index],
                (e, v) => e.manager.childLightPanicIntensityMin[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Intensity max",
                "Maximum random multiplier applied to the light's base intensity during a Panic on-phase. Values above 1 overshoot the base intensity.",
                0f, 2f,
                e => e.manager.childLightPanicIntensityMax[e.index],
                (e, v) => e.manager.childLightPanicIntensityMax[e.index] = v, false);

            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField("Panic organic texture", EditorStyles.miniBoldLabel);

            DrawSharedSlider(
                tracked, "Noise amount",
                "Depth of the high-frequency jitter during an ON phase. 0 = clean strobe, 1 = maximum jitter.",
                0f, 1f,
                e => e.manager.childLightPanicNoiseAmount[e.index],
                (e, v) => e.manager.childLightPanicNoiseAmount[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Ghost rate",
                "Probability per second of a sudden near-death spike during an ON phase.",
                0f, 3f,
                e => e.manager.childLightPanicGhostRate[e.index],
                (e, v) => e.manager.childLightPanicGhostRate[e.index] = v, false);

            DrawSharedSlider(
                tracked, "Ember",
                "Residual warm glow during an OFF phase. 0 = pure black, 0.2 = hot filament.",
                0f, 0.2f,
                e => e.manager.childLightPanicEmber[e.index],
                (e, v) => e.manager.childLightPanicEmber[e.index] = v, false);
        }

        if (anyBroken || anyPanic)
            DrawAudioSection(tracked);
    }

    private static void DrawAudioSection(List<Entry> tracked)
    {
        EditorGUILayout.Space(4);
        EditorGUILayout.LabelField("Audio (optional override)", EditorStyles.miniBoldLabel);

        if (tracked.Count == 1)
        {
            var e = tracked[0];
            bool hasOverride = Has(e.manager.childLightAudioClipOverride, e.index)
                               && e.manager.childLightAudioClipOverride[e.index] != null;
            if (!hasOverride)
                EditorGUILayout.HelpBox("Default: the manager's fault audio clip.", MessageType.None);
        }

        DrawSharedAudioClipField(
            tracked,
            "Clip Override",
            "Replaces the manager's default fault clip for this specific light. Leave None to use the manager's clip.",
            e => Has(e.manager.childLightAudioClipOverride, e.index) ? e.manager.childLightAudioClipOverride[e.index] : null,
            (e, v) =>
            {
                if (Has(e.manager.childLightAudioClipOverride, e.index))
                    e.manager.childLightAudioClipOverride[e.index] = v;
            },
            false);   // read by the manager when the sound starts

        if (tracked.Count != 1) return;

        var single = tracked[0];
        AudioSource src = single.light.GetComponent<AudioSource>();
        if (src == null)
        {
            EditorGUILayout.HelpBox(
                "No AudioSource found on this Light. Add one (3D, loop) to enable spatial audio.",
                MessageType.Warning);

            if (GUILayout.Button("Add AudioSource"))
            {
                Undo.AddComponent<AudioSource>(single.light.gameObject);
                AudioSource added = single.light.GetComponent<AudioSource>();
                added.spatialBlend = 1f;
                added.loop = true;
                added.playOnAwake = false;
                added.volume = 0f;
                EditorUtility.SetDirty(single.light.gameObject);
            }
        }
        else
        {
            EditorGUI.BeginDisabledGroup(true);
            EditorGUILayout.FloatField("Spatial Blend", src.spatialBlend);
            EditorGUILayout.FloatField("Max Distance", src.maxDistance);
            EditorGUI.EndDisabledGroup();

            if (!Mathf.Approximately(src.spatialBlend, 1f))
                EditorGUILayout.HelpBox(
                    "Spatial Blend is not 1 — audio will not be fully 3D.",
                    MessageType.Warning);
        }
    }

    // Data helpers

    private static bool Has<T>(T[] arr, int index)
    {
        return arr != null && index >= 0 && index < arr.Length;
    }

    private static int SliceOf(Entry e)
    {
        return Has(e.manager.childLightLayerSlices, e.index) ? e.manager.childLightLayerSlices[e.index] : -1;
    }

    private static bool IsTracked(LightingManager mgr, int index)
    {
        return mgr != null && index >= 0
            && Has(mgr.childLightIsRealtime, index)
            && Has(mgr.childLightDiffuseEnabled, index)
            && Has(mgr.childLightSpecularDistance, index)
            && Has(mgr.childLightCastsShadow, index)
            && Has(mgr.childLightFaultState, index)
            && Has(mgr.childLightBrokenOnMin, index)
            && Has(mgr.childLightBrokenOnMax, index)
            && Has(mgr.childLightBrokenOffMin, index)
            && Has(mgr.childLightBrokenOffMax, index)
            && Has(mgr.childLightBrokenOnIntensity, index)
            && Has(mgr.childLightBrokenNoiseAmount, index)
            && Has(mgr.childLightBrokenEmber, index)
            && Has(mgr.childLightBrokenSputter, index)
            && Has(mgr.childLightBrokenFadeSpeed, index)
            && Has(mgr.childLightPanicSpeed, index)
            && Has(mgr.childLightPanicIntensityMin, index)
            && Has(mgr.childLightPanicIntensityMax, index)
            && Has(mgr.childLightPanicNoiseAmount, index)
            && Has(mgr.childLightPanicGhostRate, index)
            && Has(mgr.childLightPanicEmber, index);
    }

    private static bool CookieArraysOk(LightingManager mgr)
    {
        int cap = mgr.childLights.Length;
        return mgr.childLightCookieTexture != null && mgr.childLightCookieTexture.Length == cap
            && mgr.childLightCookieSlice != null && mgr.childLightCookieSlice.Length == cap;
    }

    private static void FixCookieArrays(List<Entry> entries)
    {
        var managers = new HashSet<LightingManager>();
        foreach (var e in entries) managers.Add(e.manager);

        foreach (var mgr in managers)
        {
            Undo.RecordObject(mgr, "Resize cookie arrays");
            EnsureCookieArraysSized(mgr, mgr.childLights.Length);
            EditorUtility.SetDirty(mgr);
        }
    }

    private static void EnsureCookieArraysSized(LightingManager mgr, int cap)
    {
        if (mgr.childLightCookieTexture == null || mgr.childLightCookieTexture.Length != cap)
        {
            var newTex = new Texture2D[cap];
            if (mgr.childLightCookieTexture != null)
            {
                int copyLen = Mathf.Min(mgr.childLightCookieTexture.Length, cap);
                System.Array.Copy(mgr.childLightCookieTexture, newTex, copyLen);
            }
            mgr.childLightCookieTexture = newTex;
        }

        if (mgr.childLightCookieSlice == null || mgr.childLightCookieSlice.Length != cap)
        {
            var newSlice = new int[cap];
            int oldLen = 0;
            if (mgr.childLightCookieSlice != null)
            {
                oldLen = Mathf.Min(mgr.childLightCookieSlice.Length, cap);
                System.Array.Copy(mgr.childLightCookieSlice, newSlice, oldLen);
            }
            for (int i = oldLen; i < cap; i++) newSlice[i] = -1;
            mgr.childLightCookieSlice = newSlice;
        }
    }

    // Shared control helpers
    // needsRebuild: true if the manager must rebuild its merged data to see the change
    // (flags, fault state). Timing and audio parameters are re-read on every tick: false.

    private static void DrawSharedToggle(
        List<Entry> entries, string label, string tooltip,
        System.Func<Entry, bool> getValue,
        System.Action<Entry, bool> setValue,
        bool needsRebuild = true)
    {
        bool first = getValue(entries[0]);
        bool mixed = false;
        for (int i = 1; i < entries.Count; i++)
            if (getValue(entries[i]) != first) { mixed = true; break; }

        EditorGUI.showMixedValue = mixed;
        EditorGUI.BeginChangeCheck();
        bool newValue = EditorGUILayout.Toggle(new GUIContent(label, tooltip), first);
        EditorGUI.showMixedValue = false;

        if (EditorGUI.EndChangeCheck())
            CommitChange(entries, "Change " + label, e => setValue(e, newValue), needsRebuild);
    }

    private static void DrawSharedDropdown(
        List<Entry> entries, string label, string tooltip, string[] options,
        System.Func<Entry, int> getValue,
        System.Action<Entry, int> setValue,
        bool needsRebuild = true)
    {
        int first = getValue(entries[0]);
        bool mixed = false;
        for (int i = 1; i < entries.Count; i++)
            if (getValue(entries[i]) != first) { mixed = true; break; }

        EditorGUI.showMixedValue = mixed;
        EditorGUI.BeginChangeCheck();
        int newValue = EditorGUILayout.Popup(new GUIContent(label, tooltip), first, options);
        EditorGUI.showMixedValue = false;

        if (EditorGUI.EndChangeCheck())
            CommitChange(entries, "Change " + label, e => setValue(e, newValue), needsRebuild);
    }

    private static void DrawSharedSlider(
        List<Entry> entries, string label, string tooltip, float min, float max,
        System.Func<Entry, float> getValue,
        System.Action<Entry, float> setValue,
        bool needsRebuild = true)
    {
        float first = getValue(entries[0]);
        bool mixed = false;
        for (int i = 1; i < entries.Count; i++)
            if (!Mathf.Approximately(getValue(entries[i]), first)) { mixed = true; break; }

        EditorGUI.showMixedValue = mixed;
        EditorGUI.BeginChangeCheck();
        float newValue = EditorGUILayout.Slider(new GUIContent(label, tooltip), first, min, max);
        EditorGUI.showMixedValue = false;

        if (EditorGUI.EndChangeCheck())
            CommitChange(entries, "Change " + label, e => setValue(e, newValue), needsRebuild);
    }

    private static void DrawSharedAudioClipField(
        List<Entry> entries, string label, string tooltip,
        System.Func<Entry, AudioClip> getValue,
        System.Action<Entry, AudioClip> setValue,
        bool needsRebuild = true)
    {
        AudioClip first = getValue(entries[0]);
        bool mixed = false;
        for (int i = 1; i < entries.Count; i++)
            if (getValue(entries[i]) != first) { mixed = true; break; }

        EditorGUI.showMixedValue = mixed;
        EditorGUI.BeginChangeCheck();
        var newValue = (AudioClip)EditorGUILayout.ObjectField(
            new GUIContent(label, tooltip), first, typeof(AudioClip), false);
        EditorGUI.showMixedValue = false;

        if (EditorGUI.EndChangeCheck())
            CommitChange(entries, "Change " + label, e => setValue(e, newValue), needsRebuild);
    }

    private static void DrawSharedObjectField(
        List<Entry> entries, string label, string tooltip,
        System.Func<Entry, Texture2D> getValue,
        System.Action<Entry, Texture2D> setValue,
        bool needsRebuild = true)
    {
        Texture2D first = getValue(entries[0]);
        bool mixed = false;
        for (int i = 1; i < entries.Count; i++)
            if (getValue(entries[i]) != first) { mixed = true; break; }

        EditorGUI.showMixedValue = mixed;
        EditorGUI.BeginChangeCheck();
        var newValue = (Texture2D)EditorGUILayout.ObjectField(
            new GUIContent(label, tooltip), first, typeof(Texture2D), false);
        EditorGUI.showMixedValue = false;

        if (EditorGUI.EndChangeCheck())
            CommitChange(entries, "Change " + label, e => setValue(e, newValue), needsRebuild);
    }

    // Generic undo-aware commit

    private static void CommitChange(
        List<Entry> entries, string undoLabel,
        System.Action<Entry> apply, bool needsRebuild)
    {
        var managers = new HashSet<LightingManager>();
        foreach (var e in entries) managers.Add(e.manager);

        foreach (var mgr in managers) Undo.RecordObject(mgr, undoLabel);
        foreach (var e in entries) apply(e);
        foreach (var mgr in managers)
        {
            EditorUtility.SetDirty(mgr);
            if (needsRebuild) RequestRebuild(mgr);
        }
    }

    private static void RequestRebuild(LightingManager mgr)
    {
        if (!Application.isPlaying)
        {
#if !COMPILER_UDONSHARP
            mgr.QueuePreviewRefresh();   // outside Play mode the manager does not run: update the shader preview
#endif
            return;
        }

        try
        {
            if (SendCustomEventMethod != null)
            {
                SendCustomEventMethod.Invoke(mgr, new object[] { "MarkDirty" });
                return;
            }
        }
        catch (System.Exception) { }

        mgr.MarkDirty();   // fallback: at worst, no effect on the Udon program
    }

    // Manager lookup

    private static LightingManager[] GetManagers()
    {
        double now = EditorApplication.timeSinceStartup;
        if (_managers == null || now - _managersTime > ManagerCacheSeconds)
        {
            _managers = Object.FindObjectsOfType<LightingManager>(true);
            _managersTime = now;
        }
        return _managers;
    }

    private static LightingManager FindManagerFor(Light light, out int index)
    {
        index = -1;
        LightingManager[] managers = GetManagers();

        for (int m = 0; m < managers.Length; m++)
        {
            LightingManager mgr = managers[m];
            if (mgr == null || mgr.childLights == null) continue;   // destroyed since it was cached
            for (int i = 0; i < mgr.childLights.Length; i++)
            {
                if (mgr.childLights[i] == light)
                {
                    index = i;
                    return mgr;
                }
            }
        }
        return null;
    }
}