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
/// The tag is also the recorder's shown name, so a track whose readable name
/// fits the field is stamped with that name ("Test Tone Tape") and the name
/// leads back to the track on load. The field has a hard length limit
/// (<see cref="TagComponent.MAX_TAG_NAME_LENGTH"/>, 16 here) and the game
/// enforces it when it rebuilds an item from its profile data, which is what
/// made a longer name disappear on a drop and pickup. A name that does not fit
/// is therefore written as <c>jbx:</c> plus as much of the track key as the
/// field takes, and the key is resolved by prefix against the tracks folder.
/// </summary>
internal static class CassetteStamp
{
    /// <summary>Stamp form: this prefix plus a full or shortened track key.</summary>
    internal const string Prefix = "jbx:";

    /// <summary>
    /// Hex characters of the track key kept in the compact stamp. The field's
    /// limit is read at runtime; the stamp stays one character under it so a
    /// build that measures the terminator too still accepts the value.
    /// </summary>
    private const int CompactKeyChars = 11;

    private const int TagColor = 0;

    private static bool _formatReported;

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
                var body = name.Substring(Prefix.Length).Trim();

                // A full key is the oldest form; a shortened key has to be
                // resolved against the tracks folder.
                if (SharedIds.IsTrackKey(body))
                {
                    return body.ToLowerInvariant();
                }

                return TrackCache.TrackForShortKey(body);
            }

            // The tag is the track name when it was short enough to fit.
            var tapeId = TrackCache.KeyForName(name);
            return tapeId == null ? null : CassetteBay.TrackKeyOf(tapeId);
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

            var name = StampName(trackKey);
            if (name == null)
            {
                Diag.Once($"[Jukebox] no stamp fits track {CassetteBay.Short(trackKey)}");
                return false;
            }

            var tag = item.TryGetItemComponent<TagComponent>(out var existing) ? existing : null;
            if (tag == null)
            {
                tag = new TagComponent(item);
                item.Components.Add(tag);
            }

            tag.Name = name;
            tag.Color = TagColor;

            if (!_formatReported)
            {
                _formatReported = true;
                Diag.Always(
                    $"[Jukebox] recorder stamp '{name}' length={name.Length} " +
                    $"limit={TagComponent.MAX_TAG_NAME_LENGTH}");
            }

            if (!string.Equals(tag.Name, name, StringComparison.Ordinal))
            {
                Diag.Once(
                    $"[Jukebox] stamp '{name}' did not stick (stored '{tag.Name}')");
                return false;
            }

            return CassetteBay.Same(Read(item), trackKey);
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] stamp write failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The value written into the tag. The readable name is used only when it
    /// fits and leads back to this exact track; otherwise the prefix plus the
    /// beginning of the key, which always fits and needs no name lookup.
    /// </summary>
    private static string StampName(string trackKey)
    {
        var limit = TagComponent.MAX_TAG_NAME_LENGTH;
        if (limit <= Prefix.Length)
        {
            return null;
        }

        var readable = TrackCache.DisplayName(SharedIds.TapePrefix + trackKey);
        if (!string.IsNullOrEmpty(readable)
            && readable.Length <= limit
            && CassetteBay.Same(
                CassetteBay.TrackKeyOf(TrackCache.KeyForName(readable)),
                trackKey))
        {
            return readable;
        }

        var room = Math.Min(CompactKeyChars, Math.Min(limit - Prefix.Length, trackKey.Length));
        return Prefix + trackKey.Substring(0, room);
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
