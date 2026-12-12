using System;

using Diz.LanguageExtensions;

using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// Detaches and re-attaches items using the same container calls the game's own
/// inventory operations use, and raises the matching add/remove events so every
/// open grid, the recorder panel and the hands controller refresh immediately.
/// </summary>
internal static class InventoryOps
{
    /// <summary>Takes an item out of its container, keeping the item alive.</summary>
    internal static bool TryDetach(InventoryController controller, Item item)
    {
        try
        {
            if (controller == null || item == null)
            {
                return false;
            }

            var address = item.CurrentAddress;
            if (address == null)
            {
                return false;
            }

            var result = address.Remove(item, false);
            if (result == null || result.Failed)
            {
                Diag.Once($"[Jukebox] remove failed for item {Short(item)}: {Describe(result)}");
                return false;
            }

            controller.RaiseRemoveEvent(
                new RemoveItemEventArgs(item, address, CommandStatus.Succeed, controller));
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] remove threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Puts an item into the first container that accepts it.</summary>
    internal static bool TryAttach(InventoryController controller, Item item)
    {
        try
        {
            if (controller == null || item == null)
            {
                return false;
            }

            if (!controller.TryFindLocationForItem(item, out var location) || location == null)
            {
                return false;
            }

            var result = location.Add(item, false);
            if (result == null || result.Failed)
            {
                Diag.Once($"[Jukebox] add failed for item {Short(item)}: {Describe(result)}");
                return false;
            }

            controller.RaiseAddEvent(
                new AddItemEventArgs(item, location, CommandStatus.Succeed, controller));
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] add threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static string Short(Item item)
    {
        try
        {
            return item?.Id.ToString() ?? "<null>";
        }
        catch
        {
            return "<released>";
        }
    }

    private static string Describe(OperationResult result)
    {
        try
        {
            return result?.Error?.ToString() ?? "no error";
        }
        catch
        {
            return "no error";
        }
    }
}
