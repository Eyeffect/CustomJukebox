using System;

using EFT;
using EFT.CameraControl;
using EFT.InventoryLogic;

using HarmonyLib;

using UnityEngine;

namespace CustomJukebox.Client;

/// <summary>
/// Inventory, stash and icon models come out of the objects factory. A postfix
/// on both <c>CreateItem</c> copies labels the model when the item is a mod
/// tape. The first log line of each hook tells from the BepInEx log whether the
/// game uses this path at all.
/// </summary>
[HarmonyPatch(typeof(EFT.ObjectsFactory), nameof(EFT.ObjectsFactory.CreateItem), new[] { typeof(Item), typeof(bool) })]
internal static class LabelCreateItemHook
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

            Diag.Once("[Jukebox] label hook: ObjectsFactory.CreateItem(Item,bool) fired for a mod tape");

            if (__result != null)
            {
                LabelTexture.Apply(item, __result, "CreateItem(Item,bool)");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] label hook CreateItem(Item,bool) failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}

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
