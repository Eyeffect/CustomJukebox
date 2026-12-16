using System;

using EFT;
using EFT.InventoryLogic;
using EFT.UI;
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
/// The recorder's stop path. A play that the game tears down a moment later
/// looks exactly like a play that never started, so the stop is logged while the
/// drop feature is being brought up. Throttled: a stop happens on every eject.
/// </summary>
[HarmonyPatch(typeof(EFT.PlayerRecorderController), "StopOperation")]
internal static class RecorderStopOperationDiag
{
    [HarmonyPrefix]
    private static void Prefix() => Diag.Drag("[Jukebox] PlayerRecorderController.StopOperation");
}

/// <summary>
/// The recorder panel's own play entry point, the one the drop calls as well.
/// A panel play and a dropped tape reach the mod by different routes, so a
/// silent recorder has to be attributed to one of them.
/// </summary>
[HarmonyPatch(typeof(ItemUiContext), nameof(ItemUiContext.PlayTape))]
internal static class RecorderUiPlayDiag{
    [HarmonyPrefix]
    private static void Prefix(ItemUiContext __instance, object[] __args)
    {
        try
        {
            var tape = __args != null && __args.Length > 0 ? __args[0] as TapeItem : null;
            var recorder = __args != null && __args.Length > 1 ? __args[1] as RecorderItem : null;
            if (tape == null)
            {
                return;
            }

            var mod = ModTape.TapeId(tape);
            Diag.Always(
                $"[Jukebox] ItemUiContext.PlayTape tape={CassetteBay.Short(mod ?? tape.TapeId)} " +
                $"mod={(mod != null)} recorder={CassetteBay.Short(recorder)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] play diag failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
