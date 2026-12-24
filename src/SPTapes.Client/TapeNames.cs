using System;

using EFT;

using HarmonyLib;

namespace SPTapes.Client;

/// <summary>
/// One place where a mod tape becomes a readable track name.
///
/// The game asks the item and the locale for a tape's name, so the name is
/// answered there instead of on a label: a mod tape reports its tag-based name
/// ("Кино - Группа крови"), and every screen that shows the tape (recorder
/// panel, progress notification, inventory tooltip) gets the same text.
/// </summary>
internal static class TapeNames
{
    internal const string Marker = SharedIds.TapePrefix;

    /// <summary>
    /// Track name for a name key the game holds ("sptapes_&lt;id&gt;",
    /// "&lt;id&gt; Name", "sptapes_&lt;id&gt; ShortName"), or null when the text is
    /// not a mod tape and must be left alone.
    /// </summary>
    internal static string Resolve(string raw)
    {
        try
        {
            if (string.IsNullOrEmpty(raw))
            {
                return null;
            }

            // Drop the locale suffix the game appends to item name keys.
            var key = raw.Trim();
            foreach (var suffix in new[] { " ShortName", " Name", " Description" })
            {
                if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    key = key.Substring(0, key.Length - suffix.Length).Trim();
                    break;
                }
            }

            // The prefix can be written "sptapes_", "sptapes:" or "sptapes-", so only the
            // letters are matched and the separator is skipped with the hex run.
            var start = key.IndexOf("sptapes", StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                key = key.Substring(start + "sptapes".Length);
            }

            var first = 0;
            while (first < key.Length && !Uri.IsHexDigit(key[first]))
            {
                first++;
            }

            key = key.Substring(first);

            // The key can carry more text after the id; only the id is used.
            var end = 0;
            while (end < key.Length && Uri.IsHexDigit(key[end]))
            {
                end++;
            }

            key = key.Substring(0, end).ToLowerInvariant();
            if (!SharedIds.IsTrackKey(key))
            {
                return null;
            }

            var tapeId = Marker + key;
            var title = TrackCache.DisplayName(tapeId);
            if (string.IsNullOrEmpty(title) || string.Equals(title, raw, StringComparison.Ordinal))
            {
                return null;
            }

            return title;
        }
        catch
        {
            return null;
        }
    }

}

/// <summary>
/// The name lookups the game uses. The interop log shows the <c>Item</c>
/// overloads are inlined and the template id overloads are called instead, so
/// only those are patched.
/// </summary>
[HarmonyPatch(typeof(LocalizationExtensions), nameof(LocalizationExtensions.LocalizedName), new[] { typeof(MongoID) })]
internal static class TapeLocalizedNameByIdPatch
{
    [HarmonyPostfix]
    private static void Postfix(MongoID itemTemplateId, ref string __result)
    {
        var title = TapeNames.Resolve(itemTemplateId.ToString());
        if (title == null)
        {
            return;
        }

        Diag.Once($"[SPTapes] tape name '{__result}' -> '{title}'");
        __result = title;
    }
}

[HarmonyPatch(typeof(LocalizationExtensions), nameof(LocalizationExtensions.LocalizedShortName), new[] { typeof(MongoID) })]
internal static class TapeLocalizedShortNameByIdPatch
{
    [HarmonyPostfix]
    private static void Postfix(MongoID itemTemplateId, ref string __result)
    {
        var title = TapeNames.Resolve(itemTemplateId.ToString());
        if (title == null)
        {
            return;
        }

        __result = title;
    }
}

/// <summary>
/// The locale dictionary has no entry for a mod tape, so the lookup returns the
/// key it was given. This is the last point where the id can become a name.
/// </summary>
[HarmonyPatch(typeof(LocalizationManager), nameof(LocalizationManager.LocalizedValue), new[] { typeof(string) })]
internal static class TapeLocalizedValuePatch
{
    [HarmonyPostfix]
    private static void Postfix(string id, ref string __result)
    {
        var title = TapeNames.Resolve(id);
        if (title == null)
        {
            return;
        }

        Diag.Once($"[SPTapes] locale key '{id}' -> '{title}'");
        __result = title;
    }
}

