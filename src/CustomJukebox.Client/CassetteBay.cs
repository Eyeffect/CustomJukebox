using System;
using System.Collections.Generic;

using EFT;
using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// Keeps the inventory and the recorder in agreement about which tape is inside
/// a recorder.
///
/// Vanilla keeps the loaded tape in <c>PlayerRecorderController._insertedTapes</c>
/// and leaves the item in the inventory. The jukebox instead takes the tape out
/// of the inventory and stamps the recorder, so the tape physically travels with
/// the recorder. This reconciler watches the public recorder state and moves
/// items to match it:
///
/// - a tape inserted into a recorder is detached from the inventory,
/// - inserting another tape returns the previous one,
/// - ejecting returns the tape,
/// - a recorder that arrives already stamped (dropped by another player, or
///   carried over from the previous raid) re-seats its tape so it can be played
///   and ejected normally.
///
/// The stamp is the only state that leaves the process, which is what keeps the
/// model correct for a dropped recorder: nothing points back at the player who
/// loaded it.
/// </summary>
internal static class CassetteBay
{
    private const float CheckInterval = 0.25f;

    /// <summary>
    /// How long a full inventory pass may be reused. The stash tick, the raid
    /// tick and the inventory screen all ask for the same list, and a pass over
    /// a full stash is the most expensive thing this mod does on a timer. The
    /// snapshot is dropped the moment the mod moves an item itself
    /// (<see cref="Invalidate"/>), so its own moves are never read back stale;
    /// the lifetime only covers moves the game makes without telling us, and
    /// those are noticed on the next tick either way.
    /// </summary>
    private const float SnapshotLifetime = 0.5f;

    private static readonly List<Session> Sessions = new();

    private static float _nextCheck;

    private static int _snapshotGeneration;
    private static int _cacheGeneration = -1;
    private static float _cacheTime = -1000f;
    private static IntPtr _cacheOwner;
    private static List<Item> _cacheItems;

    /// <summary>
    /// The controller whose screen last drew recorder names. Kept so a server
    /// answer that arrives after that draw can still fix the stamps.
    /// </summary>
    private static InventoryController _upgradeController;

    private sealed class Track
    {
        /// <summary>Vanilla had a loaded entry for this recorder in this session.</summary>
        public bool SeenLoaded;

        /// <summary>The detached tape item, kept so an eject returns the same item.</summary>
        public Item Held;

        /// <summary>The container the tape came from, so it goes back to the same place.</summary>
        public IContainer Home;
    }

    private sealed class Session
    {
        public PlayerRecorderController Controller;

        public readonly Dictionary<string, Track> Tracks = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Remembers a controller whose recorder UI was opened.</summary>
    internal static void Register(PlayerRecorderController controller)
    {
        try
        {
            if (controller == null)
            {
                return;
            }

            var pointer = controller.Pointer;
            foreach (var session in Sessions)
            {
                if (session.Controller != null && session.Controller.Pointer == pointer)
                {
                    return;
                }
            }

            Sessions.Add(new Session { Controller = controller });
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] cassette register failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Runs before the recorder handler is built so a recorder that arrived with
    /// a tape already inside shows it immediately, instead of an empty deck.
    /// </summary>
    internal static void Prepare(PlayerRecorderController controller, RecorderItem recorder)
    {
        try
        {
            Register(controller);

            if (controller == null || recorder == null || !IsRaid(controller))
            {
                return;
            }

            // In a raid this map can be null until a tape is inserted. The
            // getter then hands back null, and the seat below would be a no-op:
            // the panel would open with every play control disabled even though
            // the recorder carries a stamped tape. Create it before the check.
            var inserted = InsertedMap(controller);
            if (inserted == null)
            {
                return;
            }

            if (HasEntry(inserted, recorder))
            {
                return;
            }

            var stamp = ResolveTrack(controller._controller, recorder);
            if (stamp == null)
            {
                Diag.Once(
                    $"[SPTapes] prepare recorder {Short(recorder)}: no stamp and no server hold");
                return;
            }

            var shadow = TapeFactory.CreateShadow(stamp);
            if (shadow == null)
            {
                Diag.Once(
                    $"[SPTapes] prepare recorder {Short(recorder)}: no stand-in tape for {Short(stamp)}");
                return;
            }

            inserted[recorder] = shadow;

            var track = GetTrack(controller, recorder);
            if (track != null)
            {
                track.SeenLoaded = true;
            }

            Diag.Always($"[SPTapes] recorder {Short(recorder)} seated stamped tape {Short(stamp)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] cassette prepare failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// The recorder controller's inserted-tape map. In a raid the backing field
    /// is null until the game inserts a tape itself, and the property getter
    /// returns null without creating one; every seat and deck lookup would then
    /// silently do nothing. Creates the map once on demand.
    /// </summary>
    internal static Il2CppSystem.Collections.Generic.Dictionary<RecorderItem, TapeItem> InsertedMap(
        PlayerRecorderController controller)
    {
        if (controller == null)
        {
            return null;
        }

        try
        {
            var inserted = controller._insertedTapes;
            if (inserted != null)
            {
                return inserted;
            }

            inserted = new Il2CppSystem.Collections.Generic.Dictionary<RecorderItem, TapeItem>();
            controller._insertedTapes = inserted;
            Diag.Once("[SPTapes] created the recorder inserted-tape map");
            return controller._insertedTapes;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] inserted-tape map failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The recorder panel's last chance to show a carried tape in a raid. If the
    /// handler was built before the map existed (or without one), seating the
    /// stamped recorder here gives the panel the tape it should show and returns
    /// the stand-in so the caller can hand it to the panel as its active tape.
    /// </summary>
    internal static TapeItem SeatCarried(InventoryController itemController)
    {
        try
        {
            var controller = itemController?.RecorderController;
            if (controller == null || !controller.TryFindEquippedRecorder(out var recorder) || recorder == null)
            {
                return null;
            }

            var inserted = InsertedMap(controller);
            if (inserted == null)
            {
                return null;
            }

            if (Inserted(inserted, recorder, out var seated))
            {
                return seated;
            }

            var stamp = ResolveTrack(itemController, recorder);
            if (stamp == null)
            {
                return null;
            }

            var shadow = TapeFactory.CreateShadow(stamp);
            if (shadow == null)
            {
                return null;
            }

            inserted[recorder] = shadow;
            Diag.Always(
                $"[SPTapes] recorder {Short(recorder)} seated carried tape {Short(stamp)} for the panel");
            return shadow;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] panel seat failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Seats a tape in a recorder ahead of the next pass, for a tape that was
    /// dropped onto it. The item move and the stamp are left to the pass,
    /// exactly as if the player had inserted the tape through the recorder
    /// panel: the drop arrives from inside the inventory screen's drag code, and
    /// taking the item out there would destroy the view that code is still
    /// reading.
    ///
    /// The stand-in carries the dropped item's own id, so the pass finds that
    /// item in the inventory and detaches it.
    /// </summary>
    internal static TapeItem Stage(
        InventoryController itemController,
        RecorderItem recorder,
        string trackKey,
        string tapeId)
    {
        try
        {
            var controller = itemController?.RecorderController;
            if (controller == null || recorder == null || trackKey == null)
            {
                return null;
            }

            Register(controller);

            var inserted = InsertedMap(controller);
            if (inserted == null)
            {
                return null;
            }

            var shadow = TapeFactory.CreateShadow(trackKey, tapeId);
            if (shadow == null)
            {
                return null;
            }

            var track = GetTrack(controller, recorder);
            if (track != null)
            {
                track.SeenLoaded = true;
            }

            inserted[recorder] = shadow;

            Diag.Always(
                $"[SPTapes] recorder {Short(recorder)} staged dropped tape {Short(trackKey)}");
            return shadow;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] tape stage failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The track the equipped recorder carries, for a recorder whose tape has no
    /// inventory item in this raid. That is the restart case: the tape left the
    /// profile together with the recorder's stamp, so the raid list has to offer
    /// the carried tape itself, otherwise the player has nothing to press play
    /// on. The stamp is refreshed from the deck hold and the server first, so a
    /// rebuilt recorder is read correctly.
    /// </summary>
    internal static bool TryCarried(InventoryController itemController, out RecorderItem recorder, out string track)
    {
        recorder = null;
        track = null;

        try
        {
            var controller = itemController?.RecorderController;
            if (controller == null
                || !controller.TryFindEquippedRecorder(out recorder)
                || recorder == null)
            {
                return false;
            }

            var stamp = ResolveTrack(itemController, recorder);
            if (stamp == null)
            {
                return false;
            }

            track = stamp;
            return true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] carried tape read failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool Inserted(
        Il2CppSystem.Collections.Generic.Dictionary<RecorderItem, TapeItem> inserted,
        RecorderItem recorder,
        out TapeItem tape)
    {
        tape = null;
        if (inserted == null || recorder == null)
        {
            return false;
        }

        try
        {
            return inserted.TryGetValue(recorder, out tape) && tape != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Rewrites the stamps of the recorders the controller can see. The
    /// inventory screen calls this before it draws item names, so a recorder
    /// stamped by an older build shows the current track name, never a key or a
    /// stale file-name name.
    /// </summary>
    internal static void UpgradeStamps(InventoryController itemController)
    {
        try
        {
            if (itemController == null)
            {
                return;
            }

            _upgradeController = itemController;

            foreach (var item in Collect(itemController))
            {
                RecorderItem recorder;
                try
                {
                    recorder = item.TryCast<RecorderItem>();
                }
                catch
                {
                    continue;
                }

                if (recorder == null)
                {
                    continue;
                }

                var track = CassetteStamp.Read(recorder);
                if (track == null
                    && RaidDeck.TryRestore(itemController, recorder, out var restored))
                {
                    // The tag is client state and can be missing after the game
                    // rebuilt the recorder; the raid deck still knows what the
                    // recorder carries.
                    track = restored;
                }

                if (track == null && TryServerStamp(recorder, out var serverTrack))
                {
                    // No hold in this process: the recorder came out of an
                    // earlier session. The server kept the state the profile's
                    // tag could not deliver, so the stamp is written from it.
                    track = serverTrack;
                }

                if (track != null)
                {
                    UpgradeStampName(recorder, track);
                    continue;
                }

                // A recorder with neither a tag nor a server record is empty:
                // nothing was ever loaded, or the tape was handed back.
                Diag.Once(
                    $"[SPTapes] recorder {Short(recorder)} carries no tape " +
                    $"(no stamp, server has no hold; profile id {recorder.Id})");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] stamp upgrade failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// What a recorder carries, from the three places that know it, in the order
    /// they can be trusted: its own tag, the raid deck's hold (the tag is lost
    /// when the game rebuilds the item on a drop and pickup), and the server's
    /// record (a recorder that came out of an earlier session). The name is
    /// upgraded to the track's current name before it is returned.
    /// </summary>
    private static string ResolveTrack(InventoryController itemController, RecorderItem recorder)
    {
        var track = CassetteStamp.Read(recorder);

        if (track == null
            && RaidDeck.TryRestore(itemController, recorder, out var restored))
        {
            track = restored;
        }

        if (track == null && TryServerStamp(recorder, out var serverTrack))
        {
            track = serverTrack;
        }

        if (track != null)
        {
            UpgradeStampName(recorder, track);
        }

        return track;
    }

    /// <summary>
    /// Writes the stamp the server kept for a recorder. This is the restart
    /// path: the server applies the tag to the profile before the client loads
    /// it, but a rebuilt client item can load without a <c>TagComponent</c>, so
    /// the same five-field state is read back and turned into a tag the client
    /// can read. A recorder the server has no hold for is left alone.
    /// </summary>
    private static bool TryServerStamp(RecorderItem recorder, out string track)
    {
        track = null;

        try
        {
            if (!HeldTapeState.TryServerTrack(SafeId(recorder), out var trackKey, out var tapeItemId))
            {
                return false;
            }

            if (!CassetteStamp.Write(recorder, trackKey, tapeItemId))
            {
                return false;
            }

            track = trackKey;
            Diag.Once(
                $"[SPTapes] recorder {Short(recorder)} stamp restored from the server: {Short(track)}");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] server stamp restore failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Puts the current track name on the recorder when the tag still holds a
    /// key or a name written before tag naming (a file-name name). The recorder
    /// shows its tag as the item name, so this keeps the shown name in step with
    /// the tracks folder.
    /// </summary>
    private static void UpgradeStampName(RecorderItem recorder, string track)
    {
        if (track == null)
        {
            return;
        }

        var name = TrackCache.DisplayName(SharedIds.TapePrefix + track);
        if (name == null)
        {
            return;
        }

        if (string.Equals(CassetteStamp.Raw(recorder), name, StringComparison.Ordinal))
        {
            return;
        }

        if (CassetteStamp.Write(recorder, track))
        {
            Diag.Once($"[SPTapes] recorder {Short(recorder)} stamp rewritten as '{name}'");
        }
    }

    /// <summary>
    /// Drops every recorded controller. Called when a raid ends: those
    /// controllers belong to the scene that is going away, and a pass over them
    /// after the transition only touches dead state. The stash deck registers
    /// its own controller again the next time it is opened.
    /// </summary>
    internal static void ForgetSessions()
    {
        if (Sessions.Count == 0)
        {
            return;
        }

        var dropped = Sessions.Count;
        Sessions.Clear();
        _nextCheck = 0f;

        // The snapshot holds item wrappers from the scene that is going away.
        Invalidate();
        _upgradeController = null;

        Diag.Always($"[SPTapes] released {dropped} recorder session(s) at the end of the raid");
    }

    /// <summary>Per-frame pass, throttled.</summary>
    internal static void Tick()
    {
        // The server's answer can land after the screen that needed it was
        // drawn (a restart reloads the stamps from there). Fix the stamps on the
        // pass after a fresh read instead of waiting for the answer inline.
        if (_upgradeController != null && HeldTapeState.TakeFreshRead())
        {
            try
            {
                UpgradeStamps(_upgradeController);
            }
            catch (Exception ex)
            {
                // The screen may belong to a scene that is already gone.
                _upgradeController = null;
                Diag.Once($"[SPTapes] stamp repair after a server read failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (Sessions.Count == 0)
        {
            return;
        }

        var now = UnityEngine.Time.time;
        if (now < _nextCheck)
        {
            return;
        }

        _nextCheck = now + CheckInterval;

        for (var i = Sessions.Count - 1; i >= 0; i--)
        {
            var session = Sessions[i];

            try
            {
                if (session.Controller == null || session.Controller._controller == null)
                {
                    Sessions.RemoveAt(i);
                    continue;
                }

                Reconcile(session);
            }
            catch (Exception ex)
            {
                Diag.Once($"[SPTapes] cassette pass failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void Reconcile(Session session)
    {
        var controller = session.Controller;
        var itemController = controller._controller;

        Diag.Once($"[SPTapes] cassette controller type={itemController.GetType().Name}");

        // A raid recorder is driven by RaidDeck: the player plays a tape and the
        // game reports the stop. Both reconcilers moving the same tape fought
        // each other, so this one stays out of a raid.
        if (itemController is EFT.Player.PlayerOwnerInventoryController)
        {
            return;
        }

        var inventory = itemController.Inventory;
        if (inventory == null)
        {
            return;
        }

        var items = Collect(itemController);
        var recorders = new Dictionary<string, RecorderItem>(StringComparer.OrdinalIgnoreCase);
        var loaded = new Dictionary<string, TapeItem>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items)
        {
            try
            {
                var recorder = item.TryCast<RecorderItem>();
                if (recorder != null)
                {
                    recorders[recorder.Id.ToString()] = recorder;
                }
            }
            catch
            {
                // Skip released wrappers.
            }
        }

        var inserted = controller._insertedTapes;
        if (inserted != null)
        {
            foreach (var pair in inserted)
            {
                var recorder = pair.Key;
                if (recorder == null)
                {
                    continue;
                }

                var id = recorder.Id.ToString();
                recorders[id] = recorder;
                loaded[id] = pair.Value;
            }
        }

        foreach (var entry in recorders)
        {
            try
            {
                loaded.TryGetValue(entry.Key, out var tape);
                ReconcileRecorder(session, itemController, controller, entry.Value, tape, items);
            }
            catch (Exception ex)
            {
                Diag.Once($"[SPTapes] recorder {Short(entry.Value)} failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void ReconcileRecorder(
        Session session,
        InventoryController itemController,
        PlayerRecorderController controller,
        RecorderItem recorder,
        TapeItem tape,
        List<Item> inventoryItems)
    {
        var track = GetTrack(controller, recorder);
        if (track == null)
        {
            return;
        }

        var stamp = CassetteStamp.Read(recorder);
        var live = tape != null ? TrackKeyOf(ModTape.TapeId(tape)) : null;

        if (stamp != null)
        {
            // A stamp written before tag naming (a key, or the old file-name
            // name) is rewritten now that the track's tags are known.
            UpgradeStampName(recorder, stamp);
        }

        if (live != null)
        {
            if (Same(stamp, live))
            {
                track.SeenLoaded = true;
                return;
            }

            if (stamp != null && !Return(itemController, recorder, stamp, track))
            {
                // No room for the previous tape; keep the old stamp so the swap
                // is retried instead of silently swallowing one of the tapes.
                return;
            }

            if (!AlreadyHeld(track, tape))
            {
                var item = FindTape(inventoryItems, tape.Id);
                if (item == null)
                {
                    // The deck reports a tape that is not in the inventory. Do
                    // not stamp a recorder we could not take the tape out of.
                    Diag.Once(
                        $"[SPTapes] recorder {Short(recorder)} reports tape {Short(tape.Id.ToString())} " +
                        "that is not in the inventory");
                    return;
                }

                if (!InventoryOps.TryDetach(itemController, item, out var home))
                {
                    return;
                }

                track.Held = item;
                track.Home = home;
            }

            if (!CassetteStamp.Write(recorder, live, SafeId(track.Held)))
            {
                // Keep the item out of a recorder that cannot carry the stamp;
                // without the stamp the tape would vanish on the next load.
                if (track.Held != null)
                {
                    InventoryOps.TryAttach(itemController, track.Held, track.Home);
                    track.Held = null;
                }

                track.SeenLoaded = false;
                return;
            }

            track.SeenLoaded = true;

            Diag.Always(
                $"[SPTapes] recorder {Short(recorder)} holds {Short(live)}" +
                (stamp != null ? $" (returned {Short(stamp)})" : " (tape left the inventory)"));
            return;
        }

        if (stamp == null)
        {
            track.SeenLoaded = false;
            return;
        }

        if (!track.SeenLoaded)
        {
            // A recorder from a previous raid, from a drop, or from another
            // player. Seat its tape so the deck is usable again. A copy of the
            // same track in the inventory is a second tape, not proof that this
            // one came back: the stamp is the only record of what is inside.
            var shadow = TapeFactory.CreateShadow(stamp);
            if (shadow == null)
            {
                return;
            }

            var inserted = controller._insertedTapes;
            if (inserted == null)
            {
                return;
            }

            inserted[recorder] = shadow;
            track.SeenLoaded = true;
            Diag.Always($"[SPTapes] recorder {Short(recorder)} seated stamped tape {Short(stamp)}");
            return;
        }

        // The entry vanished after we saw it: the player ejected.
        Return(itemController, recorder, stamp, track);
    }

    /// <summary>Puts the tape back into the inventory and clears the stamp.</summary>
    private static bool Return(
        InventoryController itemController,
        RecorderItem recorder,
        string trackKey,
        Track track)
    {
        var item = track.Held;
        track.Held = null;

        if (item == null)
        {
            // The recorder carried a tape that was never taken out of the
            // inventory (it came from the profile or from the previous raid).
            // Building one here put a second copy of the same track in the stash
            // on every eject, so an existing tape is left where it is and only
            // the stamp is cleared.
            var here = FindTapeByTrack(Collect(itemController), trackKey);
            if (here != null)
            {
                CassetteStamp.Clear(recorder, trackKey, SafeId(here));
                track.SeenLoaded = false;
                RaidDeck.HandedBack(recorder);
                Diag.Always(
                    $"[SPTapes] recorder {Short(recorder)} freed {Short(trackKey)}; " +
                    "the tape was never out of the inventory");
                return true;
            }

            item = TapeFactory.CreateTape(trackKey);
        }

        if (item == null)
        {
            Diag.Once($"[SPTapes] cannot rebuild tape {Short(trackKey)} for recorder {Short(recorder)}");
            return false;
        }

        if (!InventoryOps.TryAttach(itemController, item, track.Home))
        {
            track.Held = item;
            Diag.Once(
                $"[SPTapes] no free slot for tape {Short(trackKey)}; " +
                $"it stays in recorder {Short(recorder)}");
            return false;
        }

        CassetteStamp.Clear(recorder, trackKey, SafeId(item));
        track.SeenLoaded = false;

        // The recorder is empty again, so a hold the raid deck kept for it from
        // the raid that carried it here no longer describes it.
        RaidDeck.HandedBack(recorder);

        Diag.Always($"[SPTapes] recorder {Short(recorder)} released tape {Short(trackKey)}");
        return true;
    }

    private static Track GetTrack(PlayerRecorderController controller, RecorderItem recorder)
    {
        try
        {
            var session = FindSession(controller);
            if (session == null)
            {
                return null;
            }

            var id = recorder.Id.ToString();
            if (!session.Tracks.TryGetValue(id, out var track))
            {
                track = new Track();
                session.Tracks[id] = track;
            }

            return track;
        }
        catch
        {
            return null;
        }
    }

    private static Session FindSession(PlayerRecorderController controller)
    {
        if (controller == null)
        {
            return null;
        }

        var pointer = controller.Pointer;
        foreach (var session in Sessions)
        {
            if (session.Controller != null && session.Controller.Pointer == pointer)
            {
                return session;
            }
        }

        Sessions.Add(new Session { Controller = controller });
        return Sessions[Sessions.Count - 1];
    }

    private static bool IsRaid(PlayerRecorderController controller) =>
        controller?._controller is EFT.Player.PlayerOwnerInventoryController;

    private static bool HasEntry(
        Il2CppSystem.Collections.Generic.Dictionary<RecorderItem, TapeItem> inserted,
        RecorderItem recorder)
    {
        try
        {
            return inserted.TryGetValue(recorder, out var tape) && tape != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Every item the controller can see, deduplicated by id. The list is reused
    /// between calls, so callers must read it and never add to or reorder it.
    /// </summary>
    internal static List<Item> Collect(InventoryController itemController)
    {
        var now = UnityEngine.Time.time;

        if (_cacheItems != null
            && _cacheGeneration == _snapshotGeneration
            && now - _cacheTime < SnapshotLifetime
            && SameController(_cacheOwner, itemController))
        {
            return _cacheItems;
        }

        var items = new List<Item>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Consider(Item item)
        {
            if (item == null)
            {
                return;
            }

            try
            {
                if (!seen.Add(item.Id.ToString()))
                {
                    return;
                }
            }
            catch
            {
                return;
            }

            items.Add(item);
        }

        var inventory = itemController?.Inventory;
        if (inventory != null)
        {
            try
            {
                foreach (var item in inventory.AllRealPlayerItems)
                {
                    Consider(item);
                }
            }
            catch
            {
                // The flat list is a convenience; the tree walks below are the fallback.
            }
        }

        Walk(itemController?.Root, Consider);

        if (inventory != null)
        {
            Walk(inventory.Equipment, Consider);
        }

        _cacheOwner = PointerOf(itemController);
        _cacheItems = items;
        _cacheTime = now;
        _cacheGeneration = _snapshotGeneration;

        return items;
    }

    /// <summary>
    /// Drops the cached inventory pass. Called after the mod moves an item, so a
    /// move it just made is visible to the very next pass.
    /// </summary>
    internal static void Invalidate()
    {
        _snapshotGeneration++;
        _cacheItems = null;
    }

    private static IntPtr PointerOf(InventoryController controller)
    {
        try
        {
            return controller?.Pointer ?? IntPtr.Zero;
        }
        catch
        {
            // A released wrapper has no native object left to ask.
            return IntPtr.Zero;
        }
    }

    private static bool SameController(IntPtr owner, InventoryController controller)
    {
        var pointer = PointerOf(controller);
        return pointer != IntPtr.Zero && pointer == owner;
    }

    private static void Walk(Item root, Action<Item> visit)
    {
        if (root == null)
        {
            return;
        }

        visit(root);

        try
        {
            foreach (var child in root.GetAllItems())
            {
                visit(child);
            }
        }
        catch
        {
            // A released wrapper is not a reason to stop the pass.
        }
    }

    /// <summary>The live recorder item with this id, or null when it is not in the inventory.</summary>
    internal static RecorderItem FindRecorder(List<Item> items, string recorderId)
    {
        if (string.IsNullOrEmpty(recorderId))
        {
            return null;
        }

        foreach (var item in items)
        {
            try
            {
                if (item == null
                    || !string.Equals(item.Id.ToString(), recorderId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var recorder = item.TryCast<RecorderItem>();
                if (recorder != null)
                {
                    return recorder;
                }
            }
            catch
            {
                // Skip released wrappers.
            }
        }

        return null;
    }

    internal static Item FindTape(List<Item> items, MongoID id)
    {
        foreach (var item in items)
        {
            try
            {
                if (item != null && item.Id == id && ModTape.IsModTape(item))
                {
                    return item;
                }
            }
            catch
            {
                // Skip released wrappers.
            }
        }

        return null;
    }

    /// <summary>True when the deck's tape is the one already detached on an earlier pass.</summary>
    private static bool AlreadyHeld(Track track, TapeItem tape)
    {
        if (track.Held == null || tape == null)
        {
            return false;
        }

        try
        {
            return track.Held.Id == tape.Id;
        }
        catch
        {
            return false;
        }
    }

    internal static Item FindTapeByTrack(List<Item> items, string trackKey)
    {
        if (string.IsNullOrEmpty(trackKey))
        {
            return null;
        }

        foreach (var item in items)
        {
            try
            {
                if (item != null && ModTape.IsModTape(item) && Same(TrackKeyOf(ModTape.TapeId(item)), trackKey))
                {
                    return item;
                }
            }
            catch
            {
                // Skip released wrappers.
            }
        }

        return null;
    }

    internal static string TrackKeyOf(string tapeId) =>
        ModTape.IsModName(tapeId) ? tapeId.Substring(SharedIds.TapePrefix.Length) : null;

    internal static bool Same(string left, string right) =>
        !string.IsNullOrEmpty(left)
        && !string.IsNullOrEmpty(right)
        && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static string Short(string key) =>
        string.IsNullOrEmpty(key) || key.Length <= 6 ? key : key.Substring(0, 6);

    /// <summary>The item id as text, or null for a released wrapper.</summary>
    internal static string SafeId(Item item)
    {
        try
        {
            return item?.Id.ToString();
        }
        catch
        {
            return null;
        }
    }

    internal static string Short(RecorderItem recorder)
    {
        try
        {
            return Short(recorder?.Id.ToString());
        }
        catch
        {
            return "<released>";
        }
    }
}
