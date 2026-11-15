#if VRC_SDK_VRCSDK3 && UDON
using UnityEngine;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine.Rendering.PostProcessing;
using VRC.SDK3.Components;

public class PostProcessingInitializer : IActiveBuildTargetChanged
{
    public int callbackOrder => 0;

    public void OnActiveBuildTargetChanged(BuildTarget previousTarget, BuildTarget newTarget)
    {
        // Check the new build target via the 'newTarget' argument
        bool isAndroid = (newTarget == BuildTarget.Android);
        UpdatePostProcessingSettings(isAndroid);
    }

    private static void UpdatePostProcessingSettings(bool toAndroid)
    {
        var sceneDescriptor = Object.FindObjectOfType<VRCSceneDescriptor>(true);
        if (sceneDescriptor == null || sceneDescriptor.ReferenceCamera == null) return;

        var refCam = sceneDescriptor.ReferenceCamera;
        var postProcessLayer = refCam.GetComponent<PostProcessLayer>();
        var postProcessVolumes = Object.FindObjectsOfType<PostProcessVolume>(true);

        if (toAndroid)
        {
            // Settings for Android (disabled)
            SetPostProcessingSettings(false, "EditorOnly", postProcessLayer, postProcessVolumes);
            Debug.Log("[<color=purple>Meenphie</color>] Switch to Android: Post-processing Disabled");
        }
        else
        {
            // Settings for PC / others (enabled)
            SetPostProcessingSettings(true, "Untagged", postProcessLayer, postProcessVolumes);
            Debug.Log("[<color=purple>Meenphie</color>] Switch to PC: Post-processing Enabled");
        }
    }

    private static void SetPostProcessingSettings(bool enable, string tag, PostProcessLayer layer, PostProcessVolume[] volumes)
    {
        if (layer != null)
        {
            layer.gameObject.tag = tag; // Change the GameObject's tag
            layer.enabled = enable;
        }

        foreach (var volume in volumes)
        {
            if (volume != null)
            {
                volume.gameObject.tag = tag;
                volume.enabled = enable; // Optional: also disables the volume component
            }
        }
    }
}
#endif