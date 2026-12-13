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
    /// <summary>
    /// Takes an item out of its container. The container it came from is handed
    /// back so the item can return there: the player's own search for a free
    /// slot does not know about the pocket special slot or the secure container
    /// grids that accept a tape.
    /// </summary>
    internal static bool TryDetach(InventoryController controller, Item item, out IContainer home)
    {
        home = null;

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

            home = SafeContainer(address);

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

    /// <summary>
    /// Puts the item back into <paramref name="home"/> when that is known, and
    /// otherwise into the first container the controller finds.
    /// </summary>
    internal static bool TryAttach(InventoryController controller, Item item, IContainer home = null)
    {
        try
        {
            if (controller == null || item == null)
            {
                return false;
            }

            if (home != null && TryAddTo(controller, item, home))
            {
                return true;
            }

            if (!controller.TryFindLocationForItem(item, out var location) || location == null)
            {
                Diag.Once($"[Jukebox] no free slot for item {Short(item)}");
                return false;
            }

            return TryAdd(controller, item, location);
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] add threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryAddTo(InventoryController controller, Item item, IContainer home)
    {
        try
        {
            if (!home.TryFindLocationForItem(item, out var location) || location == null)
            {
                return false;
            }

            return TryAdd(controller, item, location);
        }
        catch (Exception ex)
        {
            Diag.Once(
                $"[Jukebox] home container refused item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool TryAdd(InventoryController controller, Item item, ItemAddress location)
    {
        // AddAndRaiseEvents is the game's own "put it there and tell the views"
        // call: it adds the item and raises the add and refresh events, which is
        // what an open grid needs to draw the item at once. Doing the add and the
        // event by hand left the grid stale until the screen was reopened.
        try
        {
            controller.AddAndRaiseEvents(item, location);
            if (IsAttached(item))
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] AddAndRaiseEvents threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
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

    private static bool IsAttached(Item item)
    {
        try
        {
            return item != null && item.CurrentAddress != null;
        }
        catch
        {
            return false;
        }
    }

    private static IContainer SafeContainer(ItemAddress address)
    {
        try
        {
            return address.Container;
        }
        catch
        {
            return null;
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
