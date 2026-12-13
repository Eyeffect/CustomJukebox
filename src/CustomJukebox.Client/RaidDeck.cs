using System;
using System.Collections.Generic;

using EFT;
using EFT.InventoryLogic;
using EFT.UI;

namespace CustomJukebox.Client;

/// <summary>
/// The raid recorder has no deck. The player presses play on a tape and the game
/// streams it through the equipped recorder
/// (<c>InventoryController.PlayTape</c> -> <c>PlayTapeAudio</c>), but it leaves
/// the item in the inventory, so the tape never really goes anywhere.
///
/// Here the played tape leaves the inventory and the recorder is stamped with
/// its track, exactly like the stash deck does:
///
/// - play moves the tape out of the inventory and stamps the recorder,
/// - play with another tape returns the previous one first,
/// - stop (the game reports it as a play with no tape) puts the tape back.
///
/// The stamp is the state that travels with the recorder. If the recorder leaves
/// the inventory while it is playing, the tape goes with it and is not returned
/// to the player; the stamp is then the only thing that knows what is inside.
///
/// Inventory changes are deferred to the next pass instead of running inside the
/// game's play call, so the audio path never sees the item move underneath it.
/// </summary>
internal static class RaidDeck
{
    private const float CheckInterval = 0.25f;

    private static readonly List<Hold> Holds = new();

    private static float _nextCheck;

    private sealed class Hold
    {
        public InventoryController Owner;

        public RecorderItem Recorder;

        public string RecorderId;

        /// <summary>Id of the tape item the player pressed play on.</summary>
        public string TapeId;

        /// <summary>Track the recorder should carry; null means nothing is playing.</summary>
        public string Track;

        /// <summary>The item taken out of the inventory, kept so a stop returns it.</summary>
        public Item Detached;

        /// <summary>The container the tape came from, so it goes back to the same place.</summary>
        public IContainer Home;

        /// <summary>Time of the play request; a fresh hold is never thrown away.</summary>
        public float Started;

        /// <summary>Set once the first pass for this hold has been logged.</summary>
        public bool LoggedPass;

        /// <summary>Set when the recorder and the inventory may disagree.</summary>
        public bool Dirty = true;
    }

    /// <summary>
    /// Records what the game is playing. Called from the inventory controller, so
    /// both "play" and the stop signal (no tape) arrive here.
    /// </summary>
    internal static void SetPlaying(InventoryController owner, TapeItem tape, RecorderItem recorder)
    {
        try
        {
            if (owner == null || IsLobby(owner))
            {
                return;
            }

            if (tape == null)
            {
                StopAll(owner);
                return;
            }

            var track = CassetteBay.TrackKeyOf(ModTape.TapeId(tape));
            if (track == null || recorder == null)
            {
                return;
            }

            var recorderId = recorder.Id.ToString();
            var hold = Find(recorderId);

            // A new raid brings a new controller and new item objects, but the
            // recorder keeps its id. A hold from the old raid must not be reused,
            // or its tape from the dead raid would never go back.
            if (hold != null && !SameOwner(hold.Owner, owner))
            {
                Holds.Remove(hold);
                hold = null;
            }

            if (hold == null)
            {
                hold = new Hold();
                Holds.Add(hold);
            }

            hold.Owner = owner;
            hold.Recorder = recorder;
            hold.RecorderId = recorderId;
            hold.TapeId = SafeId(tape);
            hold.Track = track;
            hold.Started = UnityEngine.Time.time;
            hold.Dirty = true;

            Diag.Once($"[Jukebox] raid play request tape={CassetteBay.Short(track)} recorder={CassetteBay.Short(recorderId)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] raid play request failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Per-frame pass over the recorders that disagree with the inventory.</summary>
    internal static void Tick()
    {
        if (Holds.Count == 0)
        {
            return;
        }

        var now = UnityEngine.Time.time;
        if (now < _nextCheck)
        {
            return;
        }

        _nextCheck = now + CheckInterval;

        for (var i = Holds.Count - 1; i >= 0; i--)
        {
            var hold = Holds[i];
            if (!hold.Dirty)
            {
                continue;
            }

            try
            {
                if (Reconcile(hold))
                {
                    Holds.RemoveAt(i);
                }
            }
            catch (Exception ex)
            {
                hold.Dirty = false;
                Diag.Warn($"[Jukebox] raid cassette pass failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Returns true when the hold is finished and can be forgotten.</summary>
    private static bool Reconcile(Hold hold)
    {
        var owner = hold.Owner;
        var recorder = hold.Recorder;
        if (owner == null || recorder == null)
        {
            Diag.Once(
                $"[Jukebox] raid hold dropped: owner null={owner == null} " +
                $"recorder null={recorder == null}");
            return true;
        }

        if (!hold.LoggedPass)
        {
            hold.LoggedPass = true;
            Diag.Always(
                $"[Jukebox] raid pass start recorder={CassetteBay.Short(hold.RecorderId)} " +
                $"tape={CassetteBay.Short(hold.Track)}");
        }

        var items = CassetteBay.Collect(owner);
        var present = ContainsRecorder(items, hold.RecorderId);
        var stamp = CassetteStamp.Read(recorder);
        var desired = hold.Track;

        Diag.Once(
            $"[Jukebox] raid pass recorder={CassetteBay.Short(hold.RecorderId)} " +
            $"track={desired ?? "<none>"} stamp={stamp ?? "<none>"} " +
            $"present={present} items={items.Count} detached={hold.Detached != null} " +
            $"inventory={(owner.Inventory != null)}");

        if (desired == null)
        {
            if (stamp == null && hold.Detached == null)
            {
                Unseat(owner, recorder);
                return true;
            }

            if (stamp != null && !present)
            {
                // The recorder left the player while it was playing. The tape
                // went with it and belongs to whoever holds the recorder now.
                Diag.Always(
                    $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} left the inventory " +
                    $"with tape {CassetteBay.Short(stamp)}");
                return true;
            }

            return Release(hold, stamp);
        }

        // A stamped recorder and an inventory copy of the same tape cannot both
        // be right. The copy wins, so the stamp can never mint a second tape.
        if (CassetteBay.Same(stamp, desired) && hold.Detached == null)
        {
            var copy = CassetteBay.FindTapeByTrack(items, desired);
            if (copy != null)
            {
                CassetteStamp.Clear(recorder);
                Diag.Always(
                    $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} stamp " +
                    $"{CassetteBay.Short(desired)} dropped: the tape is already in the inventory");
                stamp = null;
            }
        }

        if (CassetteBay.Same(stamp, desired))
        {
            hold.Dirty = false;
            return false;
        }

        if (stamp != null && !Release(hold, stamp))
        {
            // Keep the old stamp so the swap is retried instead of swallowing
            // one of the two tapes.
            return false;
        }

        var item = hold.Detached;
        var detachedNow = false;

        if (item == null)
        {
            item = FindByItemId(items, hold.TapeId) ?? CassetteBay.FindTapeByTrack(items, desired);

            if (item == null)
            {
                Diag.Once(
                    $"[Jukebox] raid tape {CassetteBay.Short(desired)} is not in the inventory; " +
                    $"recorder {CassetteBay.Short(hold.RecorderId)} stays empty");
                hold.Dirty = false;
                return false;
            }

            if (!InventoryOps.TryDetach(owner, item, out var home))
            {
                return false;
            }

            hold.Home = home;
            detachedNow = true;
        }

        if (!CassetteStamp.Write(recorder, desired))
        {
            // Without the stamp the tape would vanish, so put it back.
            if (detachedNow)
            {
                InventoryOps.TryAttach(owner, item, hold.Home);
            }

            hold.Dirty = false;
            return false;
        }

        hold.Detached = item;
        hold.Dirty = false;
        Seat(owner, recorder, desired);

        Diag.Always(
            $"[Jukebox] raid recorder {CassetteBay.Short(hold.RecorderId)} holds " +
            $"{CassetteBay.Short(desired)} (tape left the inventory)");
        return false;
    }

    /// <summary>Puts the tape back into the inventory and clears the stamp.</summary>
    private static bool Release(Hold hold, string trackKey)
    {
        var owner = hold.Owner;
        var item = hold.Detached;
        hold.Detached = null;

        if (item == null && trackKey != null)
        {
            item = TapeFactory.CreateTape(trackKey);
        }

        if (item == null)
        {
            Diag.Once($"[Jukebox] cannot rebuild tape {CassetteBay.Short(trackKey)}");
            return false;
        }

        if (!InventoryOps.TryAttach(owner, item, hold.Home))
        {
            hold.Detached = item;
            Diag.Once(
                $"[Jukebox] no free slot for tape {CassetteBay.Short(trackKey)}; " +
                $"it stays in recorder {CassetteBay.Short(hold.RecorderId)}");
            return false;
        }

        CassetteStamp.Clear(hold.Recorder);
        Unseat(owner, hold.Recorder);
        TrackCache.NoteStopped();
        Diag.Always(
            $"[Jukebox] raid recorder {CassetteBay.Short(hold.RecorderId)} released tape " +
            $"{CassetteBay.Short(trackKey)}");
        return true;
    }

    /// <summary>
    /// Shows the track on the recorder's deck. The deck reads its loaded tape
    /// from the recorder controller, which the game only fills in when the
    /// player loads a tape by hand; without this the panel keeps the old name
    /// after a tape returns.
    /// </summary>
    private static void Seat(InventoryController owner, RecorderItem recorder, string track)
    {
        try
        {
            var inserted = owner?.RecorderController?._insertedTapes;
            if (inserted == null || recorder == null || string.IsNullOrEmpty(track))
            {
                return;
            }

            if (inserted.TryGetValue(recorder, out var current) && current != null)
            {
                if (CassetteBay.Same(
                        CassetteBay.TrackKeyOf(ModTape.TapeId(current)),
                        track))
                {
                    return;
                }
            }

            var shadow = TapeFactory.CreateShadow(track);
            if (shadow == null)
            {
                return;
            }

            inserted[recorder] = shadow;
            Diag.Always(
                $"[Jukebox] raid deck shows {CassetteBay.Short(track)} on recorder " +
                $"{CassetteBay.Short(recorder.Id.ToString())}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] raid deck seat failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Takes our stand-in tape off the deck; the recorder is empty again.</summary>
    private static void Unseat(InventoryController owner, RecorderItem recorder)
    {
        try
        {
            var inserted = owner?.RecorderController?._insertedTapes;
            if (inserted == null || recorder == null)
            {
                return;
            }

            var id = recorder.Id.ToString();
            List<RecorderItem> stale = null;

            foreach (var pair in inserted)
            {
                var key = pair.Key;
                if (key == null || !ModTape.IsModTape(pair.Value))
                {
                    continue;
                }

                if (!string.Equals(key.Id.ToString(), id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                (stale ??= new List<RecorderItem>()).Add(key);
            }

            if (stale == null)
            {
                return;
            }

            foreach (var key in stale)
            {
                inserted.Remove(key);
            }

            Diag.Always($"[Jukebox] raid deck cleared recorder {CassetteBay.Short(id)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] raid deck unseat failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Stops whatever is playing through this controller.</summary>
    private static void StopAll(InventoryController owner)
    {
        foreach (var hold in Holds)
        {
            if (SameOwner(hold.Owner, owner))
            {
                hold.Track = null;
                hold.Dirty = true;
            }
        }
    }

    /// <summary>
    /// True outside a raid. The stash and the hideout drive the recorder through
    /// the deck (insert and eject), so the tape is moved there instead.
    /// </summary>
    private static bool IsLobby(InventoryController owner)
    {
        var lobby = false;
        try
        {
            var context = ItemUiContext.Instance;
            lobby = context != null && context.UseLobbyLogicForRecorder;
        }
        catch
        {
            // A released UI wrapper means no recorder panel; treat it as a raid.
        }

        Diag.Once(
            $"[Jukebox] recorder context: controller={(owner != null ? owner.GetType().Name : "<null>")} " +
            $"lobbyLogic={lobby}");

        return lobby;
    }

    private static Hold Find(string recorderId)
    {
        foreach (var hold in Holds)
        {
            if (string.Equals(hold.RecorderId, recorderId, StringComparison.OrdinalIgnoreCase))
            {
                return hold;
            }
        }

        return null;
    }

    /// <summary>The tape the player pressed play on, by the id it reported.</summary>
    private static Item FindByItemId(List<Item> items, string itemId)
    {
        if (string.IsNullOrEmpty(itemId))
        {
            return null;
        }

        try
        {
            return CassetteBay.FindTape(items, new MongoID(itemId));
        }
        catch
        {
            return null;
        }
    }

    private static bool ContainsRecorder(List<Item> items, string recorderId)
    {
        foreach (var item in items)
        {
            try
            {
                if (item != null && string.Equals(item.Id.ToString(), recorderId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch
            {
                // Skip released wrappers.
            }
        }

        return false;
    }

    private static bool SameOwner(InventoryController left, InventoryController right)
    {
        try
        {
            return left != null && right != null && left.Pointer == right.Pointer;
        }
        catch
        {
            return false;
        }
    }

    private static string SafeId(Item item)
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
}
