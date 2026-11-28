using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

/// <summary>
/// Reads the compression format chosen in the TextureImporter of the source textures
/// (platform override if present, otherwise the "Automatic" format computed by Unity)
/// and translates it into a TextureFormat for building the arrays.
///
/// An array has a single format: the highest-quality format among the channel's textures
/// is kept (not the most frequent one). At equal quality, the first texture
/// (list order) wins. A warning is logged if the formats differ.
/// Formats rejected by the "accept" predicate are ignored; if none is accepted,
/// the fallback is used.
/// </summary>
internal static class ImporterFormat
{
    public const string PC = "Standalone";
    public const string Quest = "Android";

    // Acceptance predicates
    // PC LDR 4 channels (diffuse, emission): DXT1 rejected (no clean alpha).
    public static bool IsPcColor(TextureFormat f) => f == TextureFormat.BC7 || f == TextureFormat.DXT5;
    // PC single red channel (metallic, roughness)
    public static bool IsPcRed(TextureFormat f) => IsPcColor(f) || f == TextureFormat.BC4;
    // PC HDR (lightmaps): BC7 does not handle HDR
    public static bool IsPcHdr(TextureFormat f) => f == TextureFormat.BC6H || f == TextureFormat.RGBAHalf;
    // Quest: no BCn
    public static bool IsAstcLdr(TextureFormat f) =>
        f == TextureFormat.ASTC_4x4 || f == TextureFormat.ASTC_6x6 || f == TextureFormat.ASTC_8x8;
    public static bool IsAstcHdr(TextureFormat f) =>
        f == TextureFormat.ASTC_HDR_4x4 || f == TextureFormat.ASTC_HDR_6x6 || f == TextureFormat.ASTC_HDR_8x8
        || f == TextureFormat.RGBAHalf;

    /// <summary>
    /// Max texture size set in the TextureImporter for a platform (platform override if present,
    /// otherwise the default platform settings). Returns fallback if the asset has no TextureImporter.
    /// </summary>
    public static int MaxSize(Texture t, string platform, int fallback)
    {
        if (t == null) return fallback;
        string path = AssetDatabase.GetAssetPath(t);
        if (string.IsNullOrEmpty(path)) return fallback;
        var imp = AssetImporter.GetAtPath(path) as TextureImporter;
        if (imp == null) return fallback;

        var s = imp.GetPlatformTextureSettings(platform);
        if (!s.overridden) s = imp.GetDefaultPlatformTextureSettings();
        return s.maxTextureSize > 0 ? s.maxTextureSize : fallback;
    }

    public static TextureFormat Resolve(string label, IEnumerable<Texture2D> textures, string platform,
        TextureFormat fallback, Func<TextureFormat, bool> accept)
    {
        var counts = new Dictionary<TextureFormat, int>();
        TextureFormat best = fallback;
        int bestRank = int.MinValue;

        if (textures != null)
        {
            foreach (var t in textures)
            {
                if (t == null) continue;
                string path = AssetDatabase.GetAssetPath(t);
                if (string.IsNullOrEmpty(path)) continue;
                var imp = AssetImporter.GetAtPath(path) as TextureImporter;
                if (imp == null) continue;

                var s = imp.GetPlatformTextureSettings(platform);
                TextureImporterFormat f = (s.overridden && s.format != TextureImporterFormat.Automatic)
                    ? s.format
                    : imp.GetAutomaticFormat(platform);

                TextureFormat? tf = Map(f);
                if (!tf.HasValue || !accept(tf.Value)) continue;

                counts[tf.Value] = counts.TryGetValue(tf.Value, out int n) ? n + 1 : 1;
                int rank = Rank(tf.Value);
                if (rank > bestRank) { best = tf.Value; bestRank = rank; }
            }
        }

        if (counts.Count == 0)
            Debug.Log($"[ImporterFormat] {label} ({platform}) : no usable importer format, fallback {fallback}.");
        else if (counts.Count > 1)
            Debug.LogWarning($"[ImporterFormat] {label} ({platform}) : mixed formats ["
                + string.Join(", ", counts.Select(kv => $"{kv.Key}×{kv.Value}"))
                + $"], keeping {best} (highest quality).");
        else
            Debug.Log($"[ImporterFormat] {label} ({platform}) : {best} ×{counts[best]}");

        return best;
    }

    // Explicit conversion (avoids a raw enum cast, whose values are not guaranteed to match).
    private static TextureFormat? Map(TextureImporterFormat f)
    {
        switch (f)
        {
            case TextureImporterFormat.BC7: return TextureFormat.BC7;
            case TextureImporterFormat.BC6H: return TextureFormat.BC6H;
            case TextureImporterFormat.BC5: return TextureFormat.BC5;
            case TextureImporterFormat.BC4: return TextureFormat.BC4;
            case TextureImporterFormat.DXT5: return TextureFormat.DXT5;
            case TextureImporterFormat.DXT1: return TextureFormat.DXT1;
            case TextureImporterFormat.ASTC_4x4: return TextureFormat.ASTC_4x4;
            case TextureImporterFormat.ASTC_6x6: return TextureFormat.ASTC_6x6;
            case TextureImporterFormat.ASTC_8x8: return TextureFormat.ASTC_8x8;
            case TextureImporterFormat.ASTC_HDR_4x4: return TextureFormat.ASTC_HDR_4x4;
            case TextureImporterFormat.ASTC_HDR_6x6: return TextureFormat.ASTC_HDR_6x6;
            case TextureImporterFormat.ASTC_HDR_8x8: return TextureFormat.ASTC_HDR_8x8;
            case TextureImporterFormat.RGBAHalf: return TextureFormat.RGBAHalf;
            default: return null;
        }
    }

    // Greater = better quality.
    private static int Rank(TextureFormat f)
    {
        switch (f)
        {
            case TextureFormat.RGBAHalf: return 200;
            case TextureFormat.BC7:
            case TextureFormat.BC6H:
            case TextureFormat.ASTC_HDR_4x4: return 100;
            case TextureFormat.ASTC_4x4: return 95;
            case TextureFormat.BC4:
            case TextureFormat.BC5: return 80;
            case TextureFormat.DXT5: return 70;
            case TextureFormat.ASTC_6x6:
            case TextureFormat.ASTC_HDR_6x6: return 60;
            case TextureFormat.ASTC_8x8:
            case TextureFormat.ASTC_HDR_8x8: return 40;
            case TextureFormat.DXT1: return 30;
            default: return 0;
        }
    }
}
