using System;

using EFT;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;

using HarmonyLib;

using UnityEngine.EventSystems;

namespace CustomJukebox.Client;

/// <summary>
/// The drop target side: <see cref="ItemView.ProcessItem"/> runs on the item the
/// player dropped onto, with the dragged item in the context. A recorder cannot
/// accept anything itself (it has no slot), so when the pair is a mod tape and a
/// recorder the vanilla placement is skipped and the tape is played instead.
/// </summary>
[HarmonyPatch(typeof(ItemView), nameof(ItemView.ProcessItem))]
internal static class RecorderDropTargetPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ItemView __instance, DragItemContext dragItemContext)
    {
        try
        {
            if (__instance == null || dragItemContext == null)
            {
                return true;
            }

            var dropped = dragItemContext.Item;
            if (ModTape.IsModTape(dropped) || ModTape.IsModTape(__instance.Item))
            {
                Diag.Drag(
                    $"[Jukebox] drop target: {RecorderDrop.Describe(__instance.Item)} " +
                    $"<- {RecorderDrop.Describe(dropped)}");
            }

            if (RecorderDrop.Handle(__instance.Item, dropped, __instance.ItemController, "target"))
            {
                return false;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] drop target hook failed: {ex.GetType().Name}: {ex.Message}");
        }

        return true;
    }
}

/// <summary>
/// The source side. The dragged view knows which item context was under the
/// cursor when the drag ended, but a target with no slot is not always offered
/// as one, so the drop is looked up under the cursor as well. Neither route
/// works for the recorder on its own: the first is what the game itself decided
/// the drop meant, the second is what the player was pointing at.
/// </summary>
[HarmonyPatch(typeof(ItemView), nameof(ItemView.OnEndDrag))]
internal static class RecorderDropSourcePatch
{
    [HarmonyPrefix]
    private static void Prefix(ItemView __instance, object[] __args)
    {
        try
        {
            if (__instance == null)
            {
                return;
            }

            var dragged = __instance.DraggedItemView;
            var target = dragged != null ? dragged._currentTargetItemContext : null;
            var item = __instance.Item;
            var mod = ModTape.TapeId(item);

            if (target != null && RecorderDrop.Handle(target.Item, item, __instance.ItemController, "source"))
            {
                return;
            }

            var under = mod != null ? ViewUnderCursor(__args) : null;
            if (under != null && RecorderDrop.Handle(under.Item, item, under.ItemController, "cursor"))
            {
                return;
            }

            if (mod != null)
            {
                Diag.Drag(
                    $"[Jukebox] drag end: tape {CassetteBay.Short(mod)} over " +
                    $"{(target != null ? RecorderDrop.Describe(target.Item) : "<no target>")} " +
                    $"/ cursor {(under != null ? RecorderDrop.Describe(under.Item) : "<none>")}");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] drop source hook failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The item view under the pointer, skipping the ghost that is being dragged.
    /// Null when there is no UI under it or no view in its parents.
    /// </summary>
    private static ItemView ViewUnderCursor(object[] args)
    {
        try
        {
            if (args == null || args.Length == 0 || !(args[0] is PointerEventData data))
            {
                return null;
            }

            var systems = EventSystem.current;
            if (systems == null)
            {
                return null;
            }

            var hits = new Il2CppSystem.Collections.Generic.List<RaycastResult>();
            systems.RaycastAll(data, hits);

            for (var i = 0; i < hits.Count; i++)
            {
                var go = hits[i].gameObject;
                if (go == null)
                {
                    continue;
                }

                var view = go.GetComponentInParent<ItemView>();
                if (view != null && !(view.BeingDragged))
                {
                    return view;
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] cursor lookup failed: {ex.GetType().Name}: {ex.Message}");
        }

        return null;
    }
}

/// <summary>
/// The recorder's stop path. Every stop of the local player's recorder passes
/// through here: a stop the player asked for, a play aborted before its audio
/// started, a natural end, or one nobody asked for (death, teardown). The pause
/// state classifies it before the game tears the recorder down, and the postfix
/// closes the involuntary-stop window the prefix opened. Stops arriving on any
/// other player's recorder (bot deaths) are left entirely alone.
/// </summary>
[HarmonyPatch(typeof(EFT.PlayerRecorderController), "StopOperation")]
internal static class RecorderStopOperationHook
{
    [HarmonyPrefix]
    private static bool Prefix(EFT.PlayerRecorderController __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (!RecorderPause.IsLocalRecorder(__instance))
            {
                if (RecorderPause.HasTape)
                {
                    Diag.Once("[Jukebox] stop operation ignored: not the local player's recorder");
                }

                return true;
            }

            __state = RecorderPause.OnStopOperation("PlayerRecorderController.StopOperation");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] stop operation hook failed: {ex.GetType().Name}: {ex.Message}");
        }

        return true;
    }

    [HarmonyPostfix]
    private static void Postfix(bool __state)
    {
        if (__state)
        {
            RecorderPause.EndStopOperation();
        }
    }
}
