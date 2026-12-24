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
                Diag.Once($"[SPTapes] remove failed for item {Short(item)}: {Describe(result)}");
                return false;
            }

            controller.RaiseRemoveEvent(
                new RemoveItemEventArgs(item, address, CommandStatus.Succeed, controller));

            // The cached inventory pass still holds this item where it used to
            // be, so the next pass must walk again.
            CassetteBay.Invalidate();
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] remove threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Puts the item back into <paramref name="home"/> when that is known, and
    /// otherwise into the first place in the player's inventory that takes it.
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

            if (controller.TryFindLocationForItem(item, out var location)
                && location != null
                && TryAdd(controller, item, location))
            {
                return true;
            }

            // The controller's own answer is the fast path, but in a raid it
            // came back empty for a tape while a pocket special slot was free,
            // so the previous tape never left the recorder and every swap
            // stalled. Ask the containers directly instead, which is the same
            // question a grid or slot answers when the player drags an item.
            if (!TryFindCarriedLocation(controller, item, out location, out var origin)
                || location == null)
            {
                Diag.Once($"[SPTapes] no free slot for item {Short(item)}");
                return false;
            }

            if (!TryAdd(controller, item, location))
            {
                return false;
            }

            Diag.Always($"[SPTapes] item {Short(item)} goes to {origin} ({ContainerName(location)})");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[SPTapes] add threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// A raid player only carries what is on him, while the stash belongs to the
    /// hideout. Searching the stash in a raid would move a returned tape out of
    /// the player's inventory and into a container he cannot open.
    /// </summary>
    private static bool IsRaid(InventoryController controller) =>
        controller is EFT.Player.PlayerOwnerInventoryController;

    private static bool TryFindCarriedLocation(
        InventoryController controller,
        Item item,
        out ItemAddress location,
        out string origin)
    {
        location = null;
        origin = null;

        var inventory = controller?.Inventory;
        if (inventory == null)
        {
            return false;
        }

        if (!IsRaid(controller))
        {
            // Outside a raid the stash is where a tape belongs, so it is asked
            // before the equipment. The stash is made of grids, so both passes
            // land in the same place there.
            if (TryFindInContainers(inventory.Stash, item, 0, false, out location))
            {
                origin = "the stash";
                return true;
            }

            if (TryFindInContainers(inventory.SortingTable, item, 0, false, out location))
            {
                origin = "the sorting table";
                return true;
            }
        }

        // A tape fits a pocket special slot, which is where the player keeps it
        // and where the recorder deck inserts it from. Walking the equipment in
        // item order reaches the secure container grid first, so the slots are
        // asked first and the grids (secure container, backpack) only after
        // every slot has refused the item.
        if (TryFindInContainers(inventory.Equipment, item, 0, true, out location)
            || TryFindInContainers(inventory.Equipment, item, 0, false, out location))
        {
            origin = IsRaid(controller) ? "the carried inventory" : "the equipment";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Walks a compound item and everything inside it, asking each container for
    /// a free location. A container that cannot take the item is skipped, and a
    /// contained compound item (pockets, vest, backpack, case) is walked in turn.
    /// With <paramref name="slotsOnly"/> only slot containers are asked, which is
    /// how the pocket special slots win over the grids they hang next to. The
    /// depth limit keeps a broken item tree from looping.
    /// </summary>
    private static bool TryFindInContainers(
        Item parent,
        Item item,
        int depth,
        bool slotsOnly,
        out ItemAddress location)
    {
        location = null;

        if (parent == null || depth > 8)
        {
            return false;
        }

        ContainerCollection compound;
        try
        {
            compound = parent.TryCast<ContainerCollection>();
        }
        catch
        {
            return false;
        }

        if (compound == null)
        {
            return false;
        }

        try
        {
            foreach (var container in compound.Containers)
            {
                if (container == null || (slotsOnly && !IsSlot(container)))
                {
                    continue;
                }

                if (container.TryFindLocationForItem(item, out location) && location != null)
                {
                    return true;
                }
            }

            foreach (var container in compound.Containers)
            {
                if (container == null)
                {
                    continue;
                }

                foreach (var child in container.Items)
                {
                    if (child == null || child.Pointer == item.Pointer)
                    {
                        continue;
                    }

                    if (TryFindInContainers(child, item, depth + 1, slotsOnly, out location))
                    {
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Once(
                $"[SPTapes] container walk failed at {Short(parent)}: {ex.GetType().Name}: {ex.Message}");
        }

        return false;
    }

    private static bool IsSlot(IContainer container)
    {
        try
        {
            return container.TryCast<Slot>() != null;
        }
        catch
        {
            return false;
        }
    }

    private static string ContainerName(ItemAddress location)
    {
        try
        {
            return location?.Container?.ID ?? "container";
        }
        catch
        {
            return "container";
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
                $"[SPTapes] home container refused item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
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
                CassetteBay.Invalidate();
                return true;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] AddAndRaiseEvents threw for item {Short(item)}: {ex.GetType().Name}: {ex.Message}");
        }

        var result = location.Add(item, false);
        if (result == null || result.Failed)
        {
            Diag.Once($"[SPTapes] add failed for item {Short(item)}: {Describe(result)}");
            return false;
        }

        controller.RaiseAddEvent(
            new AddItemEventArgs(item, location, CommandStatus.Succeed, controller));
        CassetteBay.Invalidate();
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
