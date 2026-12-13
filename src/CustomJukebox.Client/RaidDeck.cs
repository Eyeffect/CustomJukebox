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
/// The game can rebuild an item when it is dropped and picked up, and a rebuilt
/// item can come back without its tag. A hold is therefore kept alive while the
/// recorder is out of the inventory, and the stamp and deck are written again
/// from the hold as soon as the recorder is back. The live recorder is looked up
/// by id on every pass, because the item object from the play request is not the
/// object the game hands back.
///
/// Inventory changes are deferred to the next pass instead of running inside the
/// game's play call, so the audio path never sees the item move underneath it.
/// </summary>
internal static class RaidDeck
{
    private const float CheckInterval = 0.25f;

    /// <summary>A hold that has seen nothing for this long is forgotten.</summary>
    private const float AbandonAfter = 1800f;

    private static readonly List<Hold> Holds = new();

    private static float _nextCheck;

    private sealed class Hold
    {
        public InventoryController Owner;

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

        /// <summary>Set while the recorder is not in the inventory.</summary>
        public bool Missing;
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
            hold.RecorderId = recorderId;
            hold.TapeId = SafeId(tape);
            hold.Track = track;
            hold.Started = UnityEngine.Time.time;
            hold.Missing = false;

            Diag.Once($"[Jukebox] raid play request tape={CassetteBay.Short(track)} recorder={CassetteBay.Short(recorderId)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] raid play request failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Rewrites the stamp from a hold that still owns the tape, for the recorder
    /// panel. The item tag can be lost when the game rebuilds the recorder on a
    /// drop and pickup; the hold is what knows what is inside at that point.
    /// </summary>
    internal static bool TryRestore(InventoryController owner, RecorderItem recorder, out string track)
    {
        track = null;

        try
        {
            if (owner == null || recorder == null)
            {
                return false;
            }

            var hold = Find(SafeId(recorder));
            if (hold == null || !SameOwner(hold.Owner, owner))
            {
                return false;
            }

            if (string.IsNullOrEmpty(hold.Track) || hold.Detached == null)
            {
                return false;
            }

            if (!CassetteBay.Same(TrackOf(hold.Detached), hold.Track))
            {
                return false;
            }

            if (!CassetteStamp.Write(recorder, hold.Track))
            {
                return false;
            }

            track = hold.Track;
            Diag.Always(
                $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored from the deck: " +
                $"{CassetteBay.Short(track)}");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] raid stamp restore failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Per-frame pass over the recorders that are playing a tape.</summary>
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

            try
            {
                if (Reconcile(hold))
                {
                    Holds.RemoveAt(i);
                }
            }
            catch (Exception ex)
            {
                Diag.Warn($"[Jukebox] raid cassette pass failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Returns true when the hold is finished and can be forgotten.</summary>
    private static bool Reconcile(Hold hold)
    {
        var owner = hold.Owner;
        if (owner == null)
        {
            Diag.Once("[Jukebox] raid hold dropped: the controller is gone");
            return true;
        }

        var now = UnityEngine.Time.time;
        var items = CassetteBay.Collect(owner);

        // The play request handed us the recorder object the game had at that
        // moment. After a drop and pickup the item is a new object with the same
        // id, so the live one is looked up on every pass and only that one is
        // stamped or seated.
        var recorder = CassetteBay.FindRecorder(items, hold.RecorderId);
        var desired = hold.Track;

        if (!hold.LoggedPass)
        {
            hold.LoggedPass = true;
            Diag.Always(
                $"[Jukebox] raid pass start recorder={CassetteBay.Short(hold.RecorderId)} " +
                $"tape={CassetteBay.Short(desired)}");
        }

        if (recorder == null)
        {
            // The recorder is on the floor or in somebody else's hands. The tape
            // stays with it and the hold keeps the track, so picking it back up
            // restores the stamp and the deck without another play.
            if (!hold.Missing)
            {
                hold.Missing = true;
                Diag.Always(
                    $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} left the inventory " +
                    $"with tape {CassetteBay.Short(desired ?? TrackOf(hold.Detached))}");
            }

            return now - hold.Started > AbandonAfter;
        }

        hold.Missing = false;

        var stamp = CassetteStamp.Read(recorder);

        Diag.Once(
            $"[Jukebox] raid pass recorder={CassetteBay.Short(hold.RecorderId)} " +
            $"track={desired ?? "<none>"} stamp={stamp ?? "<none>"} " +
            $"items={items.Count} detached={hold.Detached != null}");

        if (desired == null)
        {
            TrackCache.NoteStopped();

            if (stamp != null && CassetteBay.FindTapeByTrack(items, stamp) != null)
            {
                // The tape came back some other way; do not mint a second copy.
                CassetteStamp.Clear(recorder);
                Unseat(owner, recorder);
                return true;
            }

            if (stamp == null && hold.Detached == null)
            {
                Unseat(owner, recorder);
                return true;
            }

            return Release(hold, recorder, stamp ?? TrackOf(hold.Detached));
        }

        // A tape we still hold belongs to an earlier play request. If the player
        // asked for another track, the old tape goes back first: reusing the
        // detached item here is what made Tape B play without leaving the
        // inventory while Tape A was never returned.
        if (hold.Detached != null && !Matches(hold.Detached, desired))
        {
            if (!Release(hold, recorder, TrackOf(hold.Detached) ?? stamp))
            {
                return false;
            }

            stamp = CassetteStamp.Read(recorder);
        }

        // The game can rebuild the recorder item on a drop and pickup and lose
        // the tag. The tape is still detached with us, so write the stamp again
        // instead of treating the recorder as empty.
        if (stamp == null && hold.Detached != null && Matches(hold.Detached, desired))
        {
            if (CassetteStamp.Write(recorder, desired))
            {
                stamp = desired;
                Diag.Always(
                    $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored to " +
                    $"{CassetteBay.Short(desired)}");
            }
        }

        if (hold.Detached == null && stamp != null && !CassetteBay.Same(stamp, desired))
        {
            if (CassetteBay.FindTapeByTrack(items, stamp) != null)
            {
                // The old tape is already back in the inventory; clearing the
                // stamp is enough, no second copy is minted.
                CassetteStamp.Clear(recorder);
                Diag.Always(
                    $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} stamp " +
                    $"{CassetteBay.Short(stamp)} dropped: the tape is already in the inventory");
            }
            else if (!Release(hold, recorder, stamp))
            {
                // Keep the old stamp so the swap is retried instead of
                // swallowing one of the two tapes.
                return false;
            }

            stamp = CassetteStamp.Read(recorder);
        }

        if (hold.Detached != null)
        {
            // It matches the requested track (a mismatched one left above).
            if (!CassetteBay.Same(stamp, desired) && !CassetteStamp.Write(recorder, desired))
            {
                return false;
            }

            Seat(owner, recorder, desired);
            return false;
        }

        if (CassetteBay.Same(stamp, desired))
        {
            var copy = CassetteBay.FindTapeByTrack(items, desired);
            if (copy == null)
            {
                // The stamp already names this track and the tape is not in the
                // inventory: it came from an earlier session and is inside.
                Seat(owner, recorder, desired);
                return false;
            }

            // A stamp and an inventory copy of the same tape cannot both be
            // right; the copy wins so the stamp never mints a second tape.
            CassetteStamp.Clear(recorder);
            Diag.Always(
                $"[Jukebox] recorder {CassetteBay.Short(hold.RecorderId)} stamp " +
                $"{CassetteBay.Short(desired)} dropped: the tape is already in the inventory");
            stamp = null;
        }

        var item = FindRequested(items, hold.TapeId, desired);
        if (item == null)
        {
            Diag.Once(
                $"[Jukebox] raid tape {CassetteBay.Short(desired)} is not in the inventory; " +
                $"recorder {CassetteBay.Short(hold.RecorderId)} stays empty");
            return now - hold.Started > AbandonAfter;
        }

        if (!InventoryOps.TryDetach(owner, item, out var home))
        {
            return false;
        }

        hold.Home = home;

        if (!CassetteStamp.Write(recorder, desired))
        {
            // Without the stamp the tape would vanish, so put it back.
            InventoryOps.TryAttach(owner, item, hold.Home);
            return false;
        }

        hold.Detached = item;
        hold.TapeId = SafeId(item);
        Seat(owner, recorder, desired);

        Diag.Always(
            $"[Jukebox] raid recorder {CassetteBay.Short(hold.RecorderId)} holds " +
            $"{CassetteBay.Short(desired)} (tape left the inventory)");
        return false;
    }

    /// <summary>Puts the tape back into the inventory and clears the stamp.</summary>
    private static bool Release(Hold hold, RecorderItem recorder, string trackKey)
    {
        var owner = hold.Owner;
        var item = hold.Detached;
        hold.Detached = null;

        if (item == null && !string.IsNullOrEmpty(trackKey))
        {
            item = TapeFactory.CreateTape(trackKey);
        }

        if (item == null)
        {
            CassetteStamp.Clear(recorder);
            Unseat(owner, recorder);
            return true;
        }

        if (!InventoryOps.TryAttach(owner, item, hold.Home))
        {
            hold.Detached = item;
            Diag.Once(
                $"[Jukebox] no free slot for tape {CassetteBay.Short(trackKey ?? TrackOf(item))}; " +
                $"it stays in recorder {CassetteBay.Short(hold.RecorderId)}");
            return false;
        }

        CassetteStamp.Clear(recorder);
        Unseat(owner, recorder);
        Diag.Always(
            $"[Jukebox] raid recorder {CassetteBay.Short(hold.RecorderId)} released tape " +
            $"{CassetteBay.Short(trackKey ?? TrackOf(item))}");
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
            Diag.Once(
                $"[Jukebox] raid deck shows {CassetteBay.Short(track)} on recorder " +
                $"{CassetteBay.Short(SafeId(recorder))}");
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

            var id = SafeId(recorder);
            List<RecorderItem> stale = null;

            foreach (var pair in inserted)
            {
                var key = pair.Key;
                if (key == null || !ModTape.IsModTape(pair.Value))
                {
                    continue;
                }

                if (!string.Equals(SafeId(key), id, StringComparison.OrdinalIgnoreCase))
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

    /// <summary>
    /// The tape the player pressed play on, by the id it reported, falling back
    /// to any copy of the same track.
    /// </summary>
    private static Item FindRequested(List<Item> items, string itemId, string trackKey)
    {
        var byId = FindByItemId(items, itemId);
        if (byId != null && CassetteBay.Same(TrackOf(byId), trackKey))
        {
            return byId;
        }

        return CassetteBay.FindTapeByTrack(items, trackKey);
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

    private static bool Matches(Item tape, string trackKey) =>
        tape != null && CassetteBay.Same(TrackOf(tape), trackKey);

    private static string TrackOf(Item tape)
    {
        try
        {
            return tape == null ? null : CassetteBay.TrackKeyOf(ModTape.TapeId(tape));
        }
        catch
        {
            return null;
        }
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
