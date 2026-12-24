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

    /// <summary>
    /// Set when the game reports the end of a raid. The recorder is torn down by
    /// that same teardown and reports a stop; a stop at that moment is not the
    /// player ejecting the tape, so the tape stays inside and the stamp is kept
    /// for the profile that is about to be written.
    /// </summary>
    private static bool _raidEnding;

    private sealed class Hold
    {
        public InventoryController Owner;

        public string RecorderId;

        /// <summary>Id of the tape item the player pressed play on.</summary>
        public string TapeId;

        /// <summary>Track the recorder should carry; null means nothing is playing.</summary>
        public string Track;

        /// <summary>
        /// Track the recorder carried before the tape item was lost with the
        /// previous raid. Kept so the next play can return (rebuild) that tape.
        /// </summary>
        public string PreviousTrack;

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
    /// Called when the game starts ending the raid. Anything the recorders carry
    /// stays with them: the profile written on the way out keeps the stamp, and
    /// the detached tape item is rebuilt from it when it is next needed.
    /// </summary>
    internal static void NoteRaidEnding()
    {
        _raidEnding = true;

        foreach (var hold in Holds)
        {
            // The tape item belongs to the world that is going away; keep only
            // the track, which is what the recorder's stamp already says.
            hold.Owner = null;
            hold.Detached = null;
            hold.Home = null;

            if (!string.IsNullOrEmpty(hold.Track))
            {
                hold.PreviousTrack = hold.Track;
            }
        }

        if (Holds.Count > 0)
        {
            Diag.Always("[SPTapes] raid ending: loaded tapes stay with their recorders");
        }
    }

    /// <summary>
    /// The tape came back out of the recorder outside a raid (the hideout deck
    /// ejected it). A hold retired by the raid that carried it still names that
    /// track, and the next raid would restore it into an empty recorder and mint
    /// a second copy of the tape.
    /// </summary>
    internal static void HandedBack(RecorderItem recorder)
    {
        try
        {
            var hold = Find(SafeId(recorder));
            if (hold == null)
            {
                return;
            }

            hold.Track = null;
            hold.PreviousTrack = null;
            hold.Detached = null;
            hold.Home = null;

            Diag.Once(
                $"[SPTapes] deck hold for recorder {CassetteBay.Short(hold.RecorderId)} " +
                "retired: the tape was handed back outside a raid");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] deck hold retire failed: {ex.GetType().Name}: {ex.Message}");
        }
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
                if (_raidEnding)
                {
                    // The recorder is being torn down with the raid. This is not
                    // an eject: keeping Track means the tape is not returned.
                    return;
                }

                StopAll(owner);
                return;
            }

            _raidEnding = false;

            var track = CassetteBay.TrackKeyOf(ModTape.TapeId(tape));
            if (track == null || recorder == null)
            {
                return;
            }

            var recorderId = recorder.Id.ToString();
            var hold = Find(recorderId);

            // A new raid brings a new controller and new item objects, but the
            // recorder keeps its id. The tape item from the old raid is gone, so
            // the track is carried over instead: the next play must return
            // (rebuild) that tape before it takes the new one.
            if (hold != null && !SameOwner(hold.Owner, owner))
            {
                if (hold.Owner != null && !string.IsNullOrEmpty(hold.Track))
                {
                    // Mid-session transition: the previous track moves aside.
                    hold.PreviousTrack = hold.Track;
                }

                hold.Owner = owner;
                hold.Detached = null;
                hold.Home = null;

                Diag.Always(
                    $"[SPTapes] recorder {CassetteBay.Short(recorderId)} carried " +
                    $"{CassetteBay.Short(hold.PreviousTrack ?? hold.Track)} into the new raid");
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

            Diag.Once($"[SPTapes] raid play request tape={CassetteBay.Short(track)} recorder={CassetteBay.Short(recorderId)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] raid play request failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes the stamp a hold still remembers, for the recorder panel. The item
    /// tag can be lost when the game rebuilds the recorder on a drop and pickup
    /// or at the end of a raid; the hold is what knows what is inside at that
    /// point.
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
            if (hold == null)
            {
                return false;
            }

            if (hold.Owner == null)
            {
                // Retired when the previous raid ended. It still knows what its
                // recorder carries, which repairs a stamp lost to an item
                // rebuild, but it must not be adopted here: this also runs from
                // the hideout inventory screen, and adopting it there let the
                // per-frame pass loose on the hideout inventory.
                var retired = !string.IsNullOrEmpty(hold.Track) ? hold.Track : hold.PreviousTrack;
                if (string.IsNullOrEmpty(retired) || !CassetteStamp.Write(recorder, retired, null))
                {
                    return false;
                }

                track = retired;
                Diag.Once(
                    $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored from the " +
                    $"retired deck: {CassetteBay.Short(track)}");
                return true;
            }

            if (!SameOwner(hold.Owner, owner))
            {
                return false;
            }

            var carried = !string.IsNullOrEmpty(hold.Track) ? hold.Track : hold.PreviousTrack;
            if (string.IsNullOrEmpty(carried))
            {
                return false;
            }

            if (hold.Detached != null && !CassetteBay.Same(TrackOf(hold.Detached), carried))
            {
                return false;
            }

            if (!CassetteStamp.Write(recorder, carried, SafeId(hold.Detached)))
            {
                return false;
            }

            track = carried;
            hold.PreviousTrack = null;
            Diag.Always(
                $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored from the deck: " +
                $"{CassetteBay.Short(track)}");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] raid stamp restore failed: {ex.GetType().Name}: {ex.Message}");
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
                Diag.Warn($"[SPTapes] raid cassette pass failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Returns true when the hold is finished and can be forgotten.</summary>
    private static bool Reconcile(Hold hold)
    {
        var owner = hold.Owner;
        if (owner == null)
        {
            // Retired at the end of a raid. Keep the carried track for the next
            // raid, then let it expire like any other abandoned hold.
            return UnityEngine.Time.time - hold.Started > AbandonAfter;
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
                $"[SPTapes] raid pass start recorder={CassetteBay.Short(hold.RecorderId)} " +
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
                    $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} left the inventory " +
                    $"with tape {CassetteBay.Short(desired ?? TrackOf(hold.Detached))}");
            }

            return now - hold.Started > AbandonAfter;
        }

        hold.Missing = false;

        var stamp = CassetteStamp.Read(recorder);

        if (stamp == null && !string.IsNullOrEmpty(hold.PreviousTrack))
        {
            // A recorder carried out of the previous raid lost its tag with the
            // item rebuild at the end of that raid; the hold still knows what it
            // carries, so put the stamp back before the swap is evaluated.
            if (CassetteStamp.Write(recorder, hold.PreviousTrack))
            {
                stamp = hold.PreviousTrack;
                hold.PreviousTrack = null;
                Diag.Always(
                    $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored to " +
                    $"{CassetteBay.Short(stamp)} from the previous raid");
            }
        }

        if (stamp == null
            && HeldTapeState.TryServerTrack(hold.RecorderId, out var serverTrack, out var serverTapeId)
            && CassetteStamp.Write(recorder, serverTrack, serverTapeId))
        {
            // The recorder came out of an earlier session (or a drop) and the
            // item rebuild dropped its tag. The server still knows what it
            // carries, so the stamp and the tape come back before the swap or
            // stop is evaluated instead of the recorder reading as empty.
            stamp = serverTrack;
            Diag.Always(
                $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored from the " +
                $"server: {CassetteBay.Short(stamp)}");
        }

        Diag.Once(
            $"[SPTapes] raid pass recorder={CassetteBay.Short(hold.RecorderId)} " +
            $"track={desired ?? "<none>"} stamp={stamp ?? "<none>"} " +
            $"items={items.Count} detached={hold.Detached != null}");

        if (desired == null)
        {
            TrackCache.NoteStopped();

            if (stamp == null && hold.Detached == null)
            {
                Unseat(owner, recorder);
                return true;
            }

            // The player stopped the tape, or the recorder was unloaded: the
            // tape goes back into the inventory whether or not a copy of the
            // same track is already there. Those are two different tapes.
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
            if (CassetteStamp.Write(recorder, desired, SafeId(hold.Detached)))
            {
                stamp = desired;
                Diag.Always(
                    $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} stamp restored to " +
                    $"{CassetteBay.Short(desired)}");
            }
        }

        if (hold.Detached == null && stamp != null && !CassetteBay.Same(stamp, desired))
        {
            // The recorder carries another track (that is how it came out of the
            // previous raid). That tape goes back before this one goes in.
            if (!Release(hold, recorder, stamp))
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
            if (!CassetteBay.Same(stamp, desired)
                && !CassetteStamp.Write(recorder, desired, SafeId(hold.Detached)))
            {
                return false;
            }

            Seat(owner, recorder, desired);
            return false;
        }

        if (CassetteBay.Same(stamp, desired))
        {
            // The recorder already carries this track (it came from the profile
            // or from the previous raid): nothing to move, only show it on the
            // deck. A copy of the same track in the inventory is a second tape,
            // not this one coming back.
            Seat(owner, recorder, desired);
            return false;
        }

        var item = FindRequested(items, hold.TapeId, desired);
        if (item == null)
        {
            Diag.Once(
                $"[SPTapes] raid tape {CassetteBay.Short(desired)} is not in the inventory; " +
                $"recorder {CassetteBay.Short(hold.RecorderId)} stays empty");
            return now - hold.Started > AbandonAfter;
        }

        if (!InventoryOps.TryDetach(owner, item, out var home))
        {
            return false;
        }

        hold.Home = home;

        if (!CassetteStamp.Write(recorder, desired, SafeId(item)))
        {
            // Without the stamp the tape would vanish, so put it back.
            InventoryOps.TryAttach(owner, item, hold.Home);
            return false;
        }

        hold.Detached = item;
        hold.TapeId = SafeId(item);
        Seat(owner, recorder, desired);

        Diag.Always(
            $"[SPTapes] raid recorder {CassetteBay.Short(hold.RecorderId)} holds " +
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
            // A tape the recorder already carried - it came from the profile or
            // out of the previous raid - was never taken out of the inventory.
            // Building a tape for it put one more copy in the stash on every
            // stop: four of the same track after a few plays. When the tape is
            // already there it is the one this recorder holds; the stamp is all
            // that has to go.
            var here = CassetteBay.FindTapeByTrack(CassetteBay.Collect(owner), trackKey);
            if (here != null)
            {
                CassetteStamp.Clear(recorder, trackKey, SafeId(here));
                Unseat(owner, recorder);
                hold.PreviousTrack = null;

                Diag.Always(
                    $"[SPTapes] recorder {CassetteBay.Short(hold.RecorderId)} freed " +
                    $"{CassetteBay.Short(trackKey)}; the tape was never out of the inventory");
                return true;
            }

            item = TapeFactory.CreateTape(trackKey);
        }

        if (item == null)
        {
            CassetteStamp.Clear(recorder, trackKey, null);
            Unseat(owner, recorder);
            return true;
        }

        if (!InventoryOps.TryAttach(owner, item, hold.Home))
        {
            hold.Detached = item;
            Diag.Once(
                $"[SPTapes] no free slot for tape {CassetteBay.Short(trackKey ?? TrackOf(item))}; " +
                $"it stays in recorder {CassetteBay.Short(hold.RecorderId)}");
            return false;
        }

        CassetteStamp.Clear(recorder, trackKey ?? TrackOf(item), SafeId(item));
        Unseat(owner, recorder);

        // The track carried out of the previous raid is accounted for now: it
        // went back into the inventory. Keeping it would restore that stamp over
        // whatever the recorder holds next if the tag is lost again.
        hold.PreviousTrack = null;

        Diag.Always(
            $"[SPTapes] raid recorder {CassetteBay.Short(hold.RecorderId)} released tape " +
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
            var inserted = CassetteBay.InsertedMap(owner?.RecorderController);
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
                $"[SPTapes] raid deck shows {CassetteBay.Short(track)} on recorder " +
                $"{CassetteBay.Short(SafeId(recorder))}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] raid deck seat failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>Takes our stand-in tape off the deck; the recorder is empty again.</summary>
    private static void Unseat(InventoryController owner, RecorderItem recorder)
    {
        try
        {
            var inserted = CassetteBay.InsertedMap(owner?.RecorderController);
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

            Diag.Always($"[SPTapes] raid deck cleared recorder {CassetteBay.Short(id)}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] raid deck unseat failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Stops whatever is playing through this controller.
    /// </summary>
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
    /// A play that was aborted before its audio started (the recorder operation
    /// was stopped while the tape was still in the hands animation). The hold
    /// made for that play is dropped so the next pass returns the tape and
    /// clears the stamp. A hold retired by a raid end is left alone: its track
    /// is what the recorder keeps carrying.
    /// </summary>
    internal static void Stop(string recorderId)
    {
        try
        {
            if (string.IsNullOrEmpty(recorderId) || _raidEnding)
            {
                return;
            }

            var hold = Find(recorderId);
            if (hold == null || hold.Owner == null || hold.Track == null)
            {
                return;
            }

            hold.Track = null;
            Diag.Always(
                $"[SPTapes] deck hold for recorder {CassetteBay.Short(recorderId)} stopped: " +
                "the aborted play will be released");
        }
        catch (Exception ex)
        {
            Diag.Once($"[SPTapes] deck hold stop failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>True when this controller is a raid inventory, not the stash/hideout deck.</summary>
    internal static bool InRaid(InventoryController owner) => owner != null && !IsLobby(owner);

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
            $"[SPTapes] recorder context: controller={(owner != null ? owner.GetType().Name : "<null>")} " +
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
