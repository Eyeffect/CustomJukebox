using System;

using EFT;
using EFT.CameraControl;
using EFT.InventoryLogic;

using HarmonyLib;

using UnityEngine;

namespace CustomJukebox.Client;

/// <summary>
/// Inventory, stash and icon models come out of the objects factory. A postfix
/// on <c>ObjectsFactory.CreateItem(Item, ECameraType, IPlayer, bool)</c> labels
/// the model when the item is a mod tape. That is the overload the game calls;
/// the short <c>CreateItem(Item, bool)</c> copy is inlined into its callers. The
/// log line confirms from the BepInEx log that the hook fires in game.
/// </summary>
[HarmonyPatch(typeof(EFT.ObjectsFactory), nameof(EFT.ObjectsFactory.CreateItem), new[] { typeof(Item), typeof(ECameraType), typeof(IPlayer), typeof(bool) })]
internal static class LabelCreateItemCameraHook
{
    [HarmonyPostfix]
    private static void Postfix(Item item, GameObject __result)
    {
        try
        {
            if (!ModTape.IsModTape(item))
            {
                return;
            }

            Diag.Once("[Jukebox] label hook: ObjectsFactory.CreateItem(Item,ECameraType,IPlayer,bool) fired for a mod tape");

            if (__result != null)
            {
                LabelTexture.Apply(item, __result, "CreateItem(Item,ECameraType,IPlayer,bool)");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] label hook CreateItem(Item,ECameraType,IPlayer,bool) failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
