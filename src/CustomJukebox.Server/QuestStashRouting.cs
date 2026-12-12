using System;
using System.Collections.Generic;

using HarmonyLib;

using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace CustomJukebox.Server;

/// <summary>
/// Template ids of every tape this mod has in the database. Registered once at
/// startup, right after the tapes are created, and used by the routing patch
/// below as well as by the profile fixup.
/// </summary>
internal static class JukeboxTapeIds
{
    private static readonly HashSet<string> Ids = new(StringComparer.OrdinalIgnoreCase);

    internal static ISptLogger<JukeboxLoader> Log;

    /// <summary>Item template table, used by the profile fixup for item sizes.</summary>
    internal static TemplateTable Templates;

    internal static void Register(string itemId)
    {
        if (!string.IsNullOrEmpty(itemId))
        {
            Ids.Add(itemId);
        }
    }

    internal static bool IsTape(MongoId templateId) => IsTape((string)templateId);

    internal static bool IsTape(string templateId) =>
        !string.IsNullOrEmpty(templateId) && Ids.Contains(templateId);

    internal static IEnumerable<string> Snapshot => Ids;

    internal static void LogRegistered()
    {
        Log?.Info($"[CustomJukebox] {Ids.Count} tape template(s) exempt from quest stash routing");
    }
}

/// <summary>
/// SPT routes every item whose template derives from BaseClasses.TAPES into the
/// quest stash, because vanilla tapes are quest objects the player is meant to
/// hand in. Tapes from this mod are ordinary trader goods: they have to stay in
/// the normal stash so they can be carried into a raid and slotted into the
/// recorder. Only our own templates are exempted; vanilla tapes keep the
/// vanilla behaviour.
/// </summary>
[HarmonyPatch(typeof(InventoryHelper), nameof(InventoryHelper.BelongsInQuestStash))]
internal static class QuestStashRoutingPatch
{
    [HarmonyPrefix]
    private static bool Prefix(MongoId templateId, ref bool __result)
    {
        if (!JukeboxTapeIds.IsTape(templateId))
        {
            return true;
        }

        __result = false;
        return false;
    }
}

/// <summary>
/// The quest stash is filled by this helper. A mod tape is never placed there,
/// so it stays in the stash (or in the container inside the stash) where the
/// player dropped it.
/// </summary>
[HarmonyPatch(typeof(InventoryHelper), nameof(InventoryHelper.PlaceItemInQuestStash))]
internal static class QuestStashPlacementPatch
{
    [HarmonyPrefix]
    private static bool Prefix(List<Item> itemWithChildren, ref bool __result)
    {
        if (itemWithChildren == null)
        {
            return true;
        }

        foreach (var item in itemWithChildren)
        {
            if (item != null && JukeboxTapeIds.IsTape(item.Template))
            {
                __result = false;
                return false;
            }
        }

        return true;
    }
}


