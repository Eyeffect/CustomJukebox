using System;
using System.Collections.Generic;
using System.Linq;

using HarmonyLib;

using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Profile;

namespace CustomJukebox.Server;

/// <summary>
/// Two problems are repaired every time a profile is loaded:
///
/// 1. Purchases made before the routing patch existed (and anything the vanilla
///    "MoveQuestItemsToQuestStash" migration already swept up) can leave a mod
///    tape inside the quest stash or the quest raid container, where it is not
///    available in a raid. Those tapes are moved back into the regular stash.
/// 2. Tapes moved by earlier versions of this fixup all received the same stash
///    coordinates, so the client could only place one of them and the rest ended
///    up outside the grid, where they cannot be dragged at all. Every tape is now
///    given a free cell, so all of them are normal, movable stash items.
///
/// Both passes are idempotent: a profile that is already correct is untouched.
/// </summary>
[HarmonyPatch(typeof(ProfileMigrationService), nameof(ProfileMigrationService.MigrateAndValidateProfile))]
internal static class ProfileTapeFixup
{
    private const string StashSlotId = "hideout";
    private const int DefaultGridWidth = 10;
    private const int DefaultGridHeight = 68;

    [HarmonyPostfix]
    private static void Postfix(ref SptProfile __result)
    {
        try
        {
            // A recorder's stamp and the tape it carries come from the client's
            // state file, not from the save the client is about to read.
            HeldTapeState.Apply(__result, "load");
            Relocate(__result);
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape profile fixup failed: {ex.Message}");
        }
    }

    /// <summary>Re-runs the placement pass, used after a tape is added before a save.</summary>
    internal static void Repair(SptProfile profile)
    {
        try
        {
            Relocate(profile);
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape placement failed: {ex.Message}");
        }
    }

    private static void Relocate(SptProfile profile)
    {
        var inventory = profile?.CharacterData?.PmcData?.Inventory;
        if (inventory?.Items == null || inventory.Items.Count == 0)
        {
            return;
        }

        var stashId = inventory.Stash?.ToString();
        if (string.IsNullOrEmpty(stashId))
        {
            return;
        }

        var questStashId = inventory.QuestStashItems?.ToString();
        var questRaidId = inventory.QuestRaidItems?.ToString();

        // A tape can also sit inside a container that is in the quest stash, so
        // the whole parent chain is checked, not only the direct parent.
        var parents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inventory.Items)
        {
            var id = (string)item.Id;
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(item.ParentId))
            {
                parents[id] = item.ParentId;
            }
        }

        var moved = 0;
        var details = string.Empty;

        foreach (var item in inventory.Items)
        {
            if (!JukeboxTapeIds.IsTape(item.Template))
            {
                continue;
            }

            var parentId = item.ParentId;
            if (string.IsNullOrEmpty(parentId))
            {
                continue;
            }

            var kind = ChainKind(parentId, parents, questStashId, questRaidId);
            var inQuestRaid = kind == "questRaid";
            var inQuestStash = kind == "questStash";

            if (!inQuestStash && !inQuestRaid)
            {
                continue;
            }

            item.ParentId = stashId;
            item.SlotId = StashSlotId;

            // The old coordinates belong to the quest stash grid, not to the
            // stash; the placement pass below hands out a fresh free cell.
            item.Location = null;

            moved++;
            details += $" {item.Id}({(inQuestRaid ? "questRaid" : "questStash")})";
        }

        if (moved > 0)
        {
            JukeboxTapeIds.Log?.Info($"[CustomJukebox] moved {moved} tape(s) back to the stash:{details}");
        }

        RepairPlacement(inventory.Items, stashId);
    }

    /// <summary>
    /// Gives every stashed mod tape a unique, free stash cell. Items are read
    /// with their real template size, so a tape is never dropped into the middle
    /// of a bigger item.
    /// </summary>
    private static void RepairPlacement(ICollection<Item> items, string stashId)
    {
        var templates = JukeboxTapeIds.Templates;
        if (templates == null || items == null || items.Count == 0)
        {
            return;
        }

        var (width, height) = StashSize(templates, items, stashId);
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var used = new bool[width * height];

        foreach (var item in items)
        {
            if (!IsInStash(item, stashId) || JukeboxTapeIds.IsTape(item.Template))
            {
                continue;
            }

            Occupy(used, width, height, templates, item);
        }

        var repaired = 0;
        var stranded = 0;

        foreach (var item in items)
        {
            if (!IsInStash(item, stashId) || !JukeboxTapeIds.IsTape(item.Template))
            {
                continue;
            }

            var (itemWidth, itemHeight) = ItemSize(templates, item);
            var (x, y) = Position(item);

            if (x >= 0 && IsFree(used, width, height, x, y, itemWidth, itemHeight))
            {
                Occupy(used, width, height, x, y, itemWidth, itemHeight);
                continue;
            }

            var spot = FindFree(used, width, height, itemWidth, itemHeight);
            if (spot == null)
            {
                stranded++;
                JukeboxTapeIds.Log?.Warning(
                    $"[CustomJukebox] no free stash cell for tape {item.Id}, it stays unplaced");
                continue;
            }

            item.Location = new ItemLocationOrIndex(new ItemLocation
            {
                X = spot.Value.X,
                Y = spot.Value.Y,
                Rotation = false,
                R = ItemRotation.Horizontal
            });

            Occupy(used, width, height, spot.Value.X, spot.Value.Y, itemWidth, itemHeight);
            repaired++;
        }

        if (repaired > 0 || stranded > 0)
        {
            JukeboxTapeIds.Log?.Info(
                $"[CustomJukebox] stash placement: {repaired} tape(s) moved to a free cell, " +
                $"{stranded} could not be placed (grid {width}x{height})");
        }
    }

    /// <summary>
    /// Walks from a parent id up to the profile roots. Returns "questStash" or
    /// "questRaid" when the chain starts in one of them, otherwise an empty
    /// string. The hop limit stops a broken profile from looping forever.
    /// </summary>
    private static string ChainKind(
        string parentId,
        Dictionary<string, string> parents,
        string questStashId,
        string questRaidId)
    {
        var current = parentId;

        for (var hop = 0; hop < 32 && !string.IsNullOrEmpty(current); hop++)
        {
            if (!string.IsNullOrEmpty(questRaidId)
                && current.Equals(questRaidId, StringComparison.OrdinalIgnoreCase))
            {
                return "questRaid";
            }

            if (!string.IsNullOrEmpty(questStashId)
                && current.Equals(questStashId, StringComparison.OrdinalIgnoreCase))
            {
                return "questStash";
            }

            if (!parents.TryGetValue(current, out var next) || next == current)
            {
                break;
            }

            current = next;
        }

        return string.Empty;
    }

    private static bool IsInStash(Item item, string stashId) =>
        item != null
        && !string.IsNullOrEmpty(item.ParentId)
        && item.ParentId.Equals(stashId, StringComparison.OrdinalIgnoreCase);

    private static (int Width, int Height) StashSize(
        TemplateTable templates,
        IEnumerable<Item> items,
        string stashId)
    {
        var stash = items.FirstOrDefault(i =>
            i != null && ((string)i.Id).Equals(stashId, StringComparison.OrdinalIgnoreCase));

        if (stash != null
            && templates.Items != null
            && templates.Items.TryGetValue((string)stash.Template, out var template)
            && template?.Properties?.Grids != null)
        {
            foreach (var grid in template.Properties.Grids)
            {
                var cellsH = grid?.Properties?.CellsH;
                var cellsV = grid?.Properties?.CellsV;
                if (cellsH.HasValue && cellsV.HasValue && cellsH.Value > 0 && cellsV.Value > 0)
                {
                    return (cellsH.Value, cellsV.Value);
                }
            }
        }

        return (DefaultGridWidth, DefaultGridHeight);
    }

    private static (int Width, int Height) ItemSize(TemplateTable templates, Item item)
    {
        var width = 1;
        var height = 1;

        if (item != null
            && templates.Items != null
            && templates.Items.TryGetValue((string)item.Template, out var template)
            && template?.Properties != null)
        {
            width = Math.Max(1, template.Properties.Width);
            height = Math.Max(1, template.Properties.Height);
        }

        if (item?.Location?.Value is ItemLocation location && location.Rotation == true)
        {
            (width, height) = (height, width);
        }

        return (width, height);
    }

    private static (int X, int Y) Position(Item item)
    {
        if (item?.Location?.Value is ItemLocation location
            && location.X.HasValue
            && location.Y.HasValue)
        {
            return (location.X.Value, location.Y.Value);
        }

        return (-1, -1);
    }

    private static void Occupy(bool[] used, int gridWidth, int gridHeight, TemplateTable templates, Item item)
    {
        var (x, y) = Position(item);
        if (x < 0)
        {
            return;
        }

        var (width, height) = ItemSize(templates, item);
        Occupy(used, gridWidth, gridHeight, x, y, width, height);
    }

    private static void Occupy(bool[] used, int gridWidth, int gridHeight, int x, int y, int width, int height)
    {
        for (var iy = y; iy < y + height; iy++)
        {
            if (iy < 0 || iy >= gridHeight)
            {
                continue;
            }

            for (var ix = x; ix < x + width; ix++)
            {
                if (ix < 0 || ix >= gridWidth)
                {
                    continue;
                }

                used[(iy * gridWidth) + ix] = true;
            }
        }
    }

    private static bool IsFree(bool[] used, int gridWidth, int gridHeight, int x, int y, int width, int height)
    {
        if (x < 0 || y < 0 || x + width > gridWidth || y + height > gridHeight)
        {
            return false;
        }

        for (var iy = y; iy < y + height; iy++)
        {
            for (var ix = x; ix < x + width; ix++)
            {
                if (used[(iy * gridWidth) + ix])
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static (int X, int Y)? FindFree(bool[] used, int gridWidth, int gridHeight, int width, int height)
    {
        for (var y = 0; y + height <= gridHeight; y++)
        {
            for (var x = 0; x + width <= gridWidth; x++)
            {
                if (IsFree(used, gridWidth, gridHeight, x, y, width, height))
                {
                    return (x, y);
                }
            }
        }

        return null;
    }
}
