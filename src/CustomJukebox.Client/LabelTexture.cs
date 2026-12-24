using System;
using System.Collections.Generic;
using System.IO;

using EFT.InventoryLogic;

using Il2CppInterop.Runtime.InteropTypes.Arrays;

using UnityEngine;

namespace CustomJukebox.Client;

/// <summary>One glyph of the baked handwriting atlas, in atlas and font pixels.</summary>
internal sealed class LabelGlyph
{
    public int X;
    public int Y;
    public int W;
    public int H;
    public int Ox;
    public int Oy;
    public float Advance;
}

/// <summary>
/// Draws the artist and title of a mod tape onto a clean copy of its cassette
/// label texture, and gives that texture to the renderers of one model instance
/// only. The vanilla prefab material is never changed, so vanilla tapes stay as
/// they are.
/// </summary>
internal static class LabelTexture
{
    private const int Size = 512;

    // Safe white label strip inside the paper, above the spool frame.
    private const int LabX = 52;
    private const int LabY = 249;
    private const int LabW = 356;
    private const int LabH = 60;
    private const int MaxW = LabW - 20;
    private const int MaxH = LabH - 2;
    private const int Gap = 2;
    private const int MinSize = 12;
    private const int MaxTitleSize = 40;

    private const float InkR = 23f;
    private const float InkG = 21f;
    private const float InkB = 24f;
    private const float InkAlpha = 242f / 255f;

    private const string ResourcePrefix = "CustomJukebox.Client.Resources.";

    // Vanilla bundle tags that map onto the five clean label bases.
    private static readonly Dictionary<string, string> ShellByTag = new(StringComparer.OrdinalIgnoreCase)
    {
        ["startmission_day35"] = "day35",
        ["witness"] = "witness",
        ["moreman_01"] = "moreman",
        ["moreman_02"] = "moreman",
        ["igor_01"] = "igor",
        ["igor_02"] = "igor",
        ["scientist"] = "scientist"
    };

    private static readonly Dictionary<string, byte[]> Bases = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Texture2D> Textures = new(StringComparer.Ordinal);

    // Renderer native pointers already given a per-instance label material.
    private static readonly HashSet<IntPtr> LabelledRenderers = new();

    private static Dictionary<char, LabelGlyph> _glyphs;
    private static byte[] _atlas;

    private sealed class LineMetrics
    {
        public int Size;
        public float Width;
        public float Top;
        public float Bottom;
        public float Height => Bottom - Top;
    }

    /// <summary>Drops the cached labels with the scene they belonged to.</summary>
    internal static void ForgetScene()
    {
        foreach (var texture in Textures.Values)
        {
            try
            {
                if (texture != null)
                {
                    UnityEngine.Object.Destroy(texture);
                }
            }
            catch
            {
                // already released
            }
        }

        Textures.Clear();
        LabelledRenderers.Clear();
    }

    /// <summary>
    /// Labels a model instance for a mod tape. Does nothing for vanilla items.
    /// </summary>
    internal static void Apply(Item item, GameObject model, string hook)
    {
        try
        {
            if (item == null || model == null)
            {
                return;
            }

            var tapeId = ModTape.TapeId(item);
            if (tapeId == null)
            {
                return;
            }

            var shell = ShellOf(item, out var tag);
            if (shell == null)
            {
                Diag.Once(
                    $"[SPTapes] label: no clean base for shell '{tag ?? "?"}' " +
                    $"of tape {CassetteBay.Short(tapeId)} ({hook})");
                return;
            }

            var texture = TextureFor(tapeId, shell);
            if (texture == null)
            {
                return;
            }

            var count = ApplyToRenderers(model, texture);
            if (count > 0)
            {
                Diag.Once(
                    $"[SPTapes] label applied: tape={CassetteBay.Short(tapeId)} " +
                    $"shell={shell} renderers={count} via {hook}");
            }
            else
            {
                Diag.Once(
                    $"[SPTapes] label: model of tape {CassetteBay.Short(tapeId)} " +
                    $"has no unlabeled tape renderer ({hook})");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] label apply failed via {hook}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Shell key of the item's prefab bundle tag, or null when it is not one of ours.</summary>
    private static string ShellOf(Item item, out string tag)
    {
        tag = null;

        try
        {
            var template = item != null ? item.Template : null;
            if (template == null)
            {
                return null;
            }

            var prefab = template.Prefab;
            if (prefab != null && !string.IsNullOrEmpty(prefab.path) && FindTag(prefab.path, out tag))
            {
                return ShellForTag(tag);
            }

            foreach (var resource in template.AllResources)
            {
                if (resource == null || string.IsNullOrEmpty(resource.path))
                {
                    continue;
                }

                if (FindTag(resource.path, out tag))
                {
                    return ShellForTag(tag);
                }
            }
        }
        catch
        {
            // A released template means no model either way.
        }

        return null;
    }

    private static string ShellForTag(string tag) =>
        ShellByTag.TryGetValue(tag, out var shell) ? shell : null;

    private static bool FindTag(string path, out string tag)
    {
        tag = null;

        const string marker = "item_info_recorder_tape_";
        var start = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return false;
        }

        start += marker.Length;
        var end = path.IndexOf('.', start);
        if (end < 0)
        {
            end = path.Length;
        }

        if (end <= start)
        {
            return false;
        }

        tag = path.Substring(start, end - start);
        return true;
    }

    /// <summary>
    /// Copies the label texture onto every tape material of this model only.
    /// Reading Renderer.material makes a per-renderer copy, so the shared
    /// prefab material that vanilla tapes use is never touched.
    /// </summary>
    private static int ApplyToRenderers(GameObject model, Texture2D texture)
    {
        var count = 0;

        try
        {
            var renderers = model.GetComponentsInChildren<Renderer>(true);
            foreach (var renderer in renderers)
            {
                if (renderer == null)
                {
                    continue;
                }

                if (!IsTapeMaterial(renderer.sharedMaterial))
                {
                    continue;
                }

                var pointer = renderer.Pointer;
                if (pointer == IntPtr.Zero || LabelledRenderers.Contains(pointer))
                {
                    continue;
                }

                var material = renderer.material;
                if (material == null)
                {
                    continue;
                }

                material.mainTexture = texture;
                LabelledRenderers.Add(pointer);
                count++;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] label renderer pass failed: {ex.GetType().Name}: {ex.Message}");
        }

        return count;
    }

    private static bool IsTapeMaterial(Material material)
    {
        if (material == null)
        {
            return false;
        }

        try
        {
            var name = material.name;
            if (!string.IsNullOrEmpty(name)
                && name.StartsWith("item_info_recorder_tape", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Shadow materials have no _MainTex; reading it logs a Unity error.
            if (!material.HasProperty("_MainTex"))
            {
                return false;
            }

            var texture = material.mainTexture;
            var textureName = texture != null ? texture.name : null;
            return !string.IsNullOrEmpty(textureName)
                && textureName.StartsWith("item_info_recorder_tape", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Texture2D TextureFor(string tapeId, string shell)
    {
        if (Textures.TryGetValue(tapeId, out var cached) && cached != null)
        {
            return cached;
        }

        var pixels = Render(tapeId, shell);
        if (pixels == null)
        {
            return null;
        }

        try
        {
            var texture = new Texture2D(Size, Size, TextureFormat.RGBA32, false);
            texture.name = "jbx_label_" + tapeId;
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.filterMode = FilterMode.Bilinear;
            texture.hideFlags = HideFlags.DontUnloadUnusedAsset;

            // The game strips LoadRawTextureData, so the pixels go in through
            // SetPixels32. Unity texture rows start at the bottom; the drawing
            // above is top-down like the source image.
            texture.SetPixels32((Il2CppStructArray<Color32>)ToColors(pixels));
            texture.Apply(false, false);

            Textures[tapeId] = texture;
            return texture;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] label texture upload failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static Color32[] ToColors(byte[] pixels)
    {
        var colors = new Color32[Size * Size];

        for (var y = 0; y < Size; y++)
        {
            var source = (Size - 1 - y) * Size;
            var target = y * Size;

            for (var x = 0; x < Size; x++)
            {
                var p = (source + x) * 3;
                colors[target + x] = new Color32(pixels[p], pixels[p + 1], pixels[p + 2], 255);
            }
        }

        return colors;
    }

    private static byte[] Render(string tapeId, string shell)
    {
        var baseBytes = BaseFor(shell);
        if (baseBytes == null)
        {
            return null;
        }

        var pixels = new byte[Size * Size * 3];
        Buffer.BlockCopy(baseBytes, 0, pixels, 0, pixels.Length);

        if (!TrackCache.TryGetLabel(tapeId, out var artist, out var title))
        {
            return pixels;
        }

        artist = artist?.Trim();
        title = title?.Trim();

        if (string.IsNullOrEmpty(title))
        {
            title = artist;
            artist = null;
        }

        if (string.IsNullOrEmpty(title))
        {
            return pixels;
        }

        try
        {
            DrawLabel(pixels, artist, title);
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] label draw failed for {CassetteBay.Short(tapeId)}: {ex.GetType().Name}: {ex.Message}");
        }

        return pixels;
    }

    private static byte[] BaseFor(string shell)
    {
        if (Bases.TryGetValue(shell, out var cached))
        {
            return cached;
        }

        EnsureGlyphs();

        var bytes = Resource(shell + "_base.bin");
        if (bytes == null || bytes.Length != Size * Size * 3)
        {
            Diag.Once($"[SPTapes] label base '{shell}' missing or wrong size");
            return null;
        }

        Bases[shell] = bytes;
        return bytes;
    }

    private static void EnsureGlyphs()
    {
        if (_glyphs != null)
        {
            return;
        }

        var chars = LabelGlyphData.Chars;
        var map = new Dictionary<char, LabelGlyph>(chars.Length);

        for (var i = 0; i < chars.Length; i++)
        {
            map[chars[i]] = new LabelGlyph
            {
                X = LabelGlyphData.X[i],
                Y = LabelGlyphData.Y[i],
                W = LabelGlyphData.W[i],
                H = LabelGlyphData.H[i],
                Ox = LabelGlyphData.Ox[i],
                Oy = LabelGlyphData.Oy[i],
                Advance = LabelGlyphData.Advance[i]
            };
        }

        _glyphs = map;
        _atlas = Resource("glyphs.bin");
    }

    private static byte[] Resource(string file)
    {
        try
        {
            using var stream = typeof(LabelTexture).Assembly.GetManifestResourceStream(ResourcePrefix + file);
            if (stream == null)
            {
                Diag.Once($"[SPTapes] label resource missing: {file}");
                return null;
            }

            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] label resource read failed ({file}): {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static bool TryGlyph(char c, out LabelGlyph glyph)
    {
        if (_glyphs == null)
        {
            return NoGlyph(c, out glyph);
        }

        if (_glyphs.TryGetValue(c, out glyph))
        {
            return true;
        }

        // Typographic characters that are not in the atlas fall back to a
        // plain look-alike, then to the question mark.
        var mapped = c switch
        {
            '\u00A0' => ' ',
            '\u2018' or '\u2019' => '\'',
            '\u201C' or '\u201D' => '"',
            '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' => '-',
            '\u2026' => '.',
            _ => '?'
        };

        return NoGlyph(mapped, out glyph);
    }

    private static bool NoGlyph(char mapped, out LabelGlyph fallback)
    {
        if (_glyphs != null && _glyphs.TryGetValue(mapped, out fallback))
        {
            return true;
        }

        fallback = null;
        return false;
    }

    private static float ScaleOf(int size) => size / (float)LabelGlyphData.BaseSize;

    private static LineMetrics Measure(string text, int size)
    {
        var scale = ScaleOf(size);
        var width = 0f;
        var top = float.MaxValue;
        var bottom = float.MinValue;
        var inked = false;

        foreach (var c in text)
        {
            if (!TryGlyph(c, out var glyph) || glyph == null)
            {
                width += 12f * scale;
                continue;
            }

            if (glyph.W > 0 && glyph.H > 0)
            {
                var gTop = glyph.Oy * scale;
                var gBottom = (glyph.Oy + glyph.H) * scale;

                if (gTop < top) top = gTop;
                if (gBottom > bottom) bottom = gBottom;
                inked = true;
            }

            width += glyph.Advance * scale;
        }

        if (!inked)
        {
            top = -size * 0.75f;
            bottom = size * 0.25f;
        }

        return new LineMetrics
        {
            Size = size,
            Width = width,
            Top = top,
            Bottom = bottom
        };
    }

    private static int FitSize(string text, int start)
    {
        for (var size = start; size > MinSize; size--)
        {
            if (Measure(text, size).Width <= MaxW)
            {
                return size;
            }
        }

        return MinSize;
    }

    private static void DrawLabel(byte[] pixels, string artist, string title)
    {
        var hasArtist = !string.IsNullOrEmpty(artist);

        LineMetrics titleLine = null;
        LineMetrics artistLine = null;

        for (var titleSize = MaxTitleSize; titleSize >= MinSize; titleSize--)
        {
            var fittedTitle = FitSize(title, titleSize);
            titleLine = Measure(title, fittedTitle);

            if (hasArtist)
            {
                var artistStart = Math.Max(MinSize, (int)(titleSize * 0.78f));
                var fittedArtist = FitSize(artist, artistStart);
                artistLine = Measure(artist, fittedArtist);
            }

            var height = titleLine.Height + (hasArtist ? Gap + artistLine.Height : 0f);
            if (height <= MaxH || titleSize == MinSize)
            {
                break;
            }
        }

        var block = titleLine.Height + (hasArtist ? Gap + artistLine.Height : 0f);

        // A single-line label may use the full strip height when it fits wide.
        var top = LabY + (LabH - block) / 2f;

        if (hasArtist)
        {
            var baselineArtist = top - artistLine.Top;
            DrawLine(pixels, artist, artistLine, LabX + (LabW - artistLine.Width) / 2f, baselineArtist);

            var titleTop = top + artistLine.Height + Gap;
            var baselineTitle = titleTop - titleLine.Top;
            DrawLine(pixels, title, titleLine, LabX + (LabW - titleLine.Width) / 2f, baselineTitle);
        }
        else
        {
            var baselineTitle = top - titleLine.Top;
            DrawLine(pixels, title, titleLine, LabX + (LabW - titleLine.Width) / 2f, baselineTitle);
        }
    }

    private static void DrawLine(byte[] pixels, string text, LineMetrics line, float startX, float baseline)
    {
        if (_atlas == null)
        {
            return;
        }

        var scale = ScaleOf(line.Size);
        var cursor = startX;

        foreach (var c in text)
        {
            if (!TryGlyph(c, out var glyph) || glyph == null)
            {
                cursor += 12f * scale;
                continue;
            }

            if (glyph.W > 0 && glyph.H > 0)
            {
                DrawGlyph(pixels, glyph, cursor + glyph.Ox * scale, baseline + glyph.Oy * scale, scale);
            }

            cursor += glyph.Advance * scale;
        }
    }

    private static void DrawGlyph(byte[] pixels, LabelGlyph glyph, float destX, float destY, float scale)
    {
        var width = glyph.W * scale;
        var height = glyph.H * scale;

        var x0 = Math.Max(0, (int)MathF.Floor(destX) - 1);
        var x1 = Math.Min(Size - 1, (int)MathF.Ceiling(destX + width) + 1);
        var y0 = Math.Max(0, (int)MathF.Floor(destY) - 1);
        var y1 = Math.Min(Size - 1, (int)MathF.Ceiling(destY + height) + 1);

        for (var py = y0; py <= y1; py++)
        {
            var v = (py + 0.5f - destY) / scale;
            if (v < 0f || v > glyph.H)
            {
                continue;
            }

            for (var px = x0; px <= x1; px++)
            {
                var u = (px + 0.5f - destX) / scale;
                if (u < 0f || u > glyph.W)
                {
                    continue;
                }

                var coverage = Sample(glyph, u - 0.5f, v - 0.5f);
                if (coverage <= 0.001f)
                {
                    continue;
                }

                var alpha = coverage * InkAlpha;
                var index = (py * Size + px) * 3;

                pixels[index] = Blend(pixels[index], InkR, alpha);
                pixels[index + 1] = Blend(pixels[index + 1], InkG, alpha);
                pixels[index + 2] = Blend(pixels[index + 2], InkB, alpha);
            }
        }
    }

    private static float Sample(LabelGlyph glyph, float fx, float fy)
    {
        var ix = (int)MathF.Floor(fx);
        var iy = (int)MathF.Floor(fy);
        var tx = fx - ix;
        var ty = fy - iy;

        var a00 = Alpha(glyph, ix, iy);
        var a10 = Alpha(glyph, ix + 1, iy);
        var a01 = Alpha(glyph, ix, iy + 1);
        var a11 = Alpha(glyph, ix + 1, iy + 1);

        var top = a00 + (a10 - a00) * tx;
        var bottom = a01 + (a11 - a01) * tx;
        return top + (bottom - top) * ty;
    }

    private static float Alpha(LabelGlyph glyph, int localX, int localY)
    {
        if (_atlas == null || localX < 0 || localY < 0 || localX >= glyph.W || localY >= glyph.H)
        {
            return 0f;
        }

        var index = (glyph.Y + localY) * LabelGlyphData.AtlasWidth + glyph.X + localX;
        if (index < 0 || index >= _atlas.Length)
        {
            return 0f;
        }

        return _atlas[index] / 255f;
    }

    private static byte Blend(byte destination, float ink, float alpha)
    {
        var value = destination + (ink - destination) * alpha;
        if (value <= 0f) return 0;
        if (value >= 255f) return 255;
        return (byte)(value + 0.5f);
    }
}
