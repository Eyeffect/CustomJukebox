using System;

using EFT.InventoryLogic;

namespace SPTapes.Client;

/// <summary>
/// A loaded tape lives with the recorder, not in a hidden slot. The recorder is
/// stamped with the track it holds, so the state travels with the item:
/// dropping, trading or insuring the recorder carries the tape along, and
/// another player's client can read the same stamp.
///
/// The stamp is a real item tag (<see cref="TagComponent"/>), the same field the
/// game stores in <c>upd.Tag</c> and syncs in item descriptors, so it survives a
/// profile save and is visible to other clients.
///
/// The tag is also the recorder's shown name, so it holds the track name
/// ("Кино - Группа крови") and not an id. The name leads back to the track when
/// the item loads. A key form (<c>sptapes:</c> plus the whole or the beginning of
/// the track key) is still read, so a recorder stamped by an older build keeps
/// its tape, and the deck rewrites such a tag as the name when it sees it.
/// </summary>
internal static class CassetteStamp
{
    /// <summary>Key form of the stamp: this prefix plus a full or shortened track key.</summary>
    internal const string Prefix = "sptapes:";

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

                // A full key is the original form; a shortened key was written
                // by a build that tried to fit the tag field and is resolved
                // against the tracks folder.
                if (SharedIds.IsTrackKey(body))
                {
                    return body.ToLowerInvariant();
                }

                return TrackCache.TrackForShortKey(body);
            }

            var tapeId = TrackCache.KeyForName(name);
            return tapeId == null ? null : CassetteBay.TrackKeyOf(tapeId);
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] stamp read failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>The tag text as stored on the item, or null.</summary>
    internal static string Raw(Item item)
    {
        try
        {
            return item != null && item.TryGetItemComponent<TagComponent>(out var tag) && tag != null
                ? tag.Name
                : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Stamps the item with a track key, adding a tag component when needed.
    /// <paramref name="tapeItemId"/> is the inventory item that went inside, when
    /// the caller knows it: the server removes exactly that item from the profile.
    /// </summary>
    internal static bool Write(Item item, string trackKey, string tapeItemId = null)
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
                // No track name means the tracks folder no longer holds this
                // file. Without a readable stamp the recorder would hold a tape
                // nobody can name; the caller keeps the tape in the inventory.
                Diag.Once($"[SPTapes] no track name for tape {CassetteBay.Short(trackKey)}; not stamping");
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
                Diag.Always($"[SPTapes] recorder stamp '{name}'");
            }

            if (!string.Equals(tag.Name, name, StringComparison.Ordinal))
            {
                Diag.Once($"[SPTapes] stamp '{name}' did not stick (stored '{tag.Name}')");
                return false;
            }

            var written = CassetteBay.Same(Read(item), trackKey);
            if (written)
            {
                // The profile is written by the server; this is what makes the
                // stamp and the tape follow the recorder across a load.
                HeldTapeState.Hold(item, trackKey, tapeItemId);
            }

            return written;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] stamp write failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The tag value: the track name, which is also what the recorder shows and
    /// what the game stores in the profile. The name leads back to the track
    /// through the tracks folder.
    /// </summary>
    private static string StampName(string trackKey) =>
        TrackCache.DisplayName(SharedIds.TapePrefix + trackKey);

    /// <summary>
    /// Removes the mod stamp, leaving any unrelated user tag alone, and tells the
    /// server that the tape is in the inventory again. The track and the item id
    /// are what the server needs to recreate the item in the profile; pass what
    /// the caller knows.
    /// </summary>
    internal static bool Clear(Item item, string trackKey = null, string tapeItemId = null)
    {
        try
        {
            if (item == null)
            {
                return true;
            }

            // The tape left the recorder even when the tag had already been lost
            // to an item rebuild: the profile still has to get the item back.
            HeldTapeState.Free(item, trackKey, tapeItemId);

            if (!item.TryGetItemComponent<TagComponent>(out var tag) || tag == null)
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
            Diag.Once($"[SPTapes] stamp clear failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
