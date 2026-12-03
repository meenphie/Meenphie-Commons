using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

public enum ReverbPreset
{
    MetroStation,
    LofiRoom,
    Custom
}

public class ReverbPresetController : UdonSharpBehaviour
{
    public ReverbPreset currentPreset = ReverbPreset.MetroStation;
    private AudioReverbFilter reverbFilter;

    void Start()
    {
        reverbFilter = GetComponent<AudioReverbFilter>();
        ApplyPreset(currentPreset);

    }

    public void SetPreset(int presetIndex)
    {
        currentPreset = (ReverbPreset)presetIndex;
        ApplyPreset(currentPreset);
    }

    private void ApplyPreset(ReverbPreset preset)
    {
        if (reverbFilter == null) return;

        switch (preset)
        {
            case ReverbPreset.MetroStation:
                reverbFilter.room = -1000;
                reverbFilter.roomHF = -200;
                reverbFilter.roomLF = -50;
                reverbFilter.decayTime = 2.2f;
                reverbFilter.decayHFRatio = 0.85f;
                reverbFilter.reflectionsLevel = -1000;
                reverbFilter.reflectionsDelay = 0.02f;
                reverbFilter.reverbLevel = -200;
                reverbFilter.reverbDelay = 0.05f;
                reverbFilter.hfReference = 5000f;
                reverbFilter.lfReference = 250f;
                reverbFilter.diffusion = 100f;
                reverbFilter.density = 85f;
                break;

            case ReverbPreset.LofiRoom:
                reverbFilter.room = -500;
                reverbFilter.roomHF = -500;
                reverbFilter.roomLF = -200;
                reverbFilter.decayTime = 1.2f;
                reverbFilter.decayHFRatio = 0.7f;
                reverbFilter.reflectionsLevel = -500;
                reverbFilter.reflectionsDelay = 0.01f;
                reverbFilter.reverbLevel = -300;
                reverbFilter.reverbDelay = 0.02f;
                reverbFilter.hfReference = 5000f;
                reverbFilter.lfReference = 250f;
                reverbFilter.diffusion = 70f;
                reverbFilter.density = 60f;
                break;

            case ReverbPreset.Custom:
                break;
        }
    }
}