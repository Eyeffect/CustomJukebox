using System;
using System.Collections.Generic;

using EFT;
using EFT.InventoryLogic;

using HarmonyLib;

namespace CustomJukebox.Client;

/// <summary>
/// Identifies tapes created by this mod. The template id of a tape is the track
/// key of its audio file (24 hex), so "jbx_" + template id is the tape id the
/// audio cache uses. A local track file must exist for that id, which keeps the
/// check to this mod's tapes only.
/// </summary>
internal static class ModTape
{
    internal static bool IsModName(string name) =>
        !string.IsNullOrEmpty(name) && name.StartsWith(SharedIds.TapePrefix, StringComparison.Ordinal);

    /// <summary>Tape id of a mod item, or null when the item is not a mod tape.</summary>
    internal static string TapeId(Item item)
    {
        try
        {
            var templateId = item?.TemplateId?.ToString();
            if (!string.IsNullOrEmpty(templateId))
            {
                var byTemplate = SharedIds.TapePrefix + templateId;
                if (TrackCache.HasTrack(byTemplate))
                {
                    return byTemplate;
                }
            }

            // Stand-in tapes carry the id directly.
            var tape = item.TryCast<TapeItem>();
            if (tape != null && IsModName(tape.TapeId))
            {
                return tape.TapeId;
            }

            var name = item?.Template?.Name;
            if (IsModName(name) && TrackCache.HasTrack(name))
            {
                return name;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsModTape(Item item) => TapeId(item) != null;
}

/// <summary>
/// The recorder builds its tape list here. A mod tape is no longer a tape item,
/// so the mod hands the vanilla window a stand-in tape for each tape the player
/// owns. The window, its buttons and the raid animations then work as they do
/// for vanilla tapes, while the item itself stays an ordinary inventory item and
/// is never treated as a quest object.
/// </summary>
[HarmonyPatch(typeof(PlayerRecorderController), "FindTapes", new[] { typeof(Inventory) })]
internal static class FindTapesInventoryPatch
{
    [HarmonyPostfix]
    private static void Postfix(
        Inventory inventory,
        ref Il2CppSystem.Collections.Generic.IEnumerable<TapeItem> __result)
    {
        try
        {
            if (inventory == null)
            {
                Diag.Always("[Jukebox] FindTapes(inventory): no inventory");
                return;
            }

            var found = new List<TapeItem>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var scanned = 0;

            if (__result != null)
            {
                foreach (var vanilla in __result)
                {
                    if (vanilla != null && seen.Add(vanilla.Id.ToString()))
                    {
                        found.Add(vanilla);
                    }
                }
            }

            var vanillaCount = found.Count;
            var added = 0;

            void Consider(Item item)
            {
                if (item == null || !seen.Add(item.Id.ToString()))
                {
                    return;
                }

                scanned++;

                var tapeId = ModTape.TapeId(item);
                if (tapeId == null)
                {
                    return;
                }

                Diag.Once(
                    $"[Jukebox] tape item {tapeId}: class={item.GetType().Name} quest={item.QuestItem} " +
                    $"templateClass={item.Template?.GetType().Name}");

                var shadow = ShadowTape.Build(item.Template, tapeId, item.Id.ToString());
                if (shadow != null)
                {
                    found.Add(shadow);
                    added++;
                }
            }

            // Equipment is scanned flat. The tape inside the recorder is the one
            // that is already playing; vanilla does not list it either, and an
            // entry for it would only offer a second "insert".
            foreach (var item in inventory.AllRealPlayerItems)
            {
                Consider(item);
            }

            // The stash is scanned as a tree: a tape inside an item case or a
            // backpack must still show up in the recorder's list.
            void ConsiderTree(Item root)
            {
                if (root == null)
                {
                    return;
                }

                try
                {
                    var any = false;
                    foreach (var child in root.GetAllItems())
                    {
                        any = true;
                        Consider(child);
                    }

                    if (!any)
                    {
                        Consider(root);
                    }
                }
                catch
                {
                    Consider(root);
                }
            }

            var stashGrid = inventory.Stash != null ? inventory.Stash.Grid : null;
            if (stashGrid != null && stashGrid.Items != null)
            {
                foreach (var item in stashGrid.Items)
                {
                    ConsiderTree(item);
                }
            }

            Diag.Always(
                $"[Jukebox] FindTapes(inventory): scanned={scanned} vanilla={vanillaCount} " +
                $"added={added} total={found.Count}");

            foreach (var tape in found)
            {
                TrackCache.RequestDecode(tape.TapeId);
            }

            if (added == 0)
            {
                return;
            }

            var merged = new Il2CppSystem.Collections.Generic.List<TapeItem>();
            foreach (var tape in found)
            {
                merged.Add(tape);
            }

            __result = merged;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] FindTapes diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
