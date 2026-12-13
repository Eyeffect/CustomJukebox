using System;

using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// A loaded tape lives with the recorder, not in a hidden slot. The recorder is
/// stamped with the track key of the tape it holds, so the state travels with
/// the item: dropping, trading or insuring the recorder carries the tape along,
/// and another player's client can read the same stamp.
///
/// The stamp is a real item tag (<see cref="TagComponent"/>), the same field the
/// game stores in <c>upd.Tag</c> and syncs in item descriptors, so it survives a
/// profile save and is visible to other clients.
///
/// The tag is also the recorder's shown name, so it holds the track name ("Kino
/// Gruppa Krovi Tape") and not an id. The name leads back to the track when the
/// item loads, so an older tag with the raw key is still read.
/// </summary>
internal static class CassetteStamp
{
    /// <summary>Old tag form: this prefix plus the 24 hex track key.</summary>
    internal const string Prefix = "jbx:";

    private const int TagColor = 0;

    private static bool _limitReported;

    /// <summary>Track key stamped on the item, or null.</summary>
    internal static string Read(Item item)
    {
        try
        {
            if (item == null || !item.TryGetItemComponent<TagComponent>(out var tag) || tag == null)
            {
                return null;
            }

            var name = tag.Name;
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                var old = name.Substring(Prefix.Length).Trim();
                return SharedIds.IsTrackKey(old) ? old.ToLowerInvariant() : null;
            }

            var tapeId = TrackCache.KeyForName(name);
            return tapeId == null ? null : tapeId.Substring(SharedIds.TapePrefix.Length);
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] stamp read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Stamps the item with a track key, adding a tag component when needed.</summary>
    internal static bool Write(Item item, string trackKey)
    {
        try
        {
            if (item == null || !SharedIds.IsTrackKey(trackKey))
            {
                return false;
            }

            var tag = item.TryGetItemComponent<TagComponent>(out var existing) ? existing : null;
            if (tag == null)
            {
                tag = new TagComponent(item);
                item.Components.Add(tag);
            }

            // The tag is the recorder's shown name, so it is the track name.
            var name = TrackCache.DisplayName(SharedIds.TapePrefix + trackKey) ?? Prefix + trackKey;
            var limit = TagComponent.MAX_TAG_NAME_LENGTH;

            // The tag editor enforces a shorter limit than the stamp needs, but
            // the field itself stores any string: the profile carries the name
            // verbatim and every client reads it back. Write it and verify, and
            // only fall back when the value really does not stick.
            tag.Name = name;
            tag.Color = TagColor;

            if (!_limitReported)
            {
                _limitReported = true;
                Diag.Always(
                    $"[Jukebox] recorder stamp '{name}' length={name.Length} " +
                    $"limit={limit} stored={(tag.Name == name ? "full" : "shortened")}");
            }

            return tag.Name == name;
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] stamp write failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Removes the mod stamp, leaving any unrelated user tag alone.</summary>
    internal static bool Clear(Item item)
    {
        try
        {
            if (item == null || !item.TryGetItemComponent<TagComponent>(out var tag) || tag == null)
            {
                return true;
            }

            if (Read(item) == null)
            {
                return true;
            }

            tag.Name = null;
            tag.Color = TagColor;
            return true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] stamp clear failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
