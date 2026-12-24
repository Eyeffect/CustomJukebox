using System;
using System.Collections.Generic;

using HarmonyLib;

using SPTarkov.Common.Models.Logging;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;

namespace SPTapes.Server;

/// <summary>
/// Template ids of every tape this mod has in the database. The current ids
/// come from the track files found this start; an older id with no current
/// file is a removed tape. Used by the routing patch below and the profile fixup.
/// </summary>
internal static class SPTapesTapeIds
{
    private static readonly HashSet<string> Ids = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every tape template id this mod has ever created, read from the
    /// tape id file on start. An id here that is not in <see cref="Ids"/> is a
    /// tape whose track file was removed or renamed.</summary>
    private static readonly HashSet<string> Historical = new(StringComparer.OrdinalIgnoreCase);

    internal static ISptLogger<SPTapesLoader> Log;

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

    internal static void RegisterHistorical(string itemId)
    {
        if (!string.IsNullOrEmpty(itemId))
        {
            Historical.Add(itemId);
        }
    }

    internal static void SetHistorical(IEnumerable<string> ids)
    {
        Historical.Clear();
        if (ids == null)
        {
            return;
        }

        foreach (var id in ids)
        {
            RegisterHistorical(id);
        }
    }

    /// <summary>True when this id was a mod tape before and no track file makes it now.</summary>
    internal static bool IsRemovedTape(string templateId) =>
        !string.IsNullOrEmpty(templateId)
        && Historical.Contains(templateId)
        && !Ids.Contains(templateId);

    internal static IEnumerable<string> HistoricalSnapshot => Historical;

    internal static IEnumerable<string> Snapshot => Ids;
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
        if (!SPTapesTapeIds.IsTape(templateId))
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
            if (item != null && SPTapesTapeIds.IsTape(item.Template))
            {
                __result = false;
                return false;
            }
        }

        return true;
    }
}
