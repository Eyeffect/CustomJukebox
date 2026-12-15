using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using IOPath = System.IO.Path;
using System.Linq;

using HarmonyLib;

using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Servers;

namespace CustomJukebox.Server;

/// <summary>
/// Track key to the name the recorder shows, filled while the tapes are created.
/// A recorder stamp holds that name (it is what the player reads), so the server
/// needs the same string the locale uses to write it into <c>upd.Tag</c>.
/// </summary>
internal static class JukeboxTrackNames
{
    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    internal static void Register(string trackKey, string displayName)
    {
        if (!string.IsNullOrEmpty(trackKey) && !string.IsNullOrEmpty(displayName))
        {
            Names[trackKey] = displayName;
        }
    }

    internal static string NameFor(string trackKey) =>
        !string.IsNullOrEmpty(trackKey) && Names.TryGetValue(trackKey, out var name) ? name : null;

    /// <summary>True when this tag text was written by the mod (name or old key form).</summary>
    internal static bool IsOurs(string tag)
    {
        if (string.IsNullOrEmpty(tag))
        {
            return false;
        }

        if (tag.StartsWith("jbx:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var name in Names.Values)
        {
            if (string.Equals(name, tag, StringComparison.Ordinal))
            {
                return true;
            }

            // Stamps written before the suffix was dropped read "<name> Tape".
            if (tag.Length == name.Length + 5
                && tag.StartsWith(name, StringComparison.Ordinal)
                && tag.EndsWith(" Tape", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// One recorder's state as the server list route sends it. The fields are the
/// same five a report carries, so the client can parse the line with the parser
/// it already uses for its journal.
/// </summary>
internal sealed class ReportedTape
{
    public string RecorderId { get; set; }

    public bool Held { get; set; }

    public string TrackKey { get; set; }

    public string TapeItemId { get; set; }

    public long Seq { get; set; }
}

/// <summary>
/// The profile is written here, not on the client, so a tape the player loaded
/// in a raid would be back in the stash and the recorder bare after every save.
/// The client reports what its recorders carry to <see cref="TapeStateRoute"/>,
/// and that state is applied on profile load and again before every save:
///
/// - <c>hold</c>: the recorder carries this track. Write the track name into
///   <c>upd.Tag</c> and remove the tape item the client took out of the
///   inventory, so the profile has exactly one place the tape can be.
/// - <c>free</c>: the recorder is empty again. Clear the stamp and put the tape
///   item back, with the id the client used, in a free stash cell.
///
/// A hold is applied on every pass (it also repairs a stamp lost to an item
/// rebuild); a free only once, tracked in <c>held-tapes-applied.txt</c>, so a
/// tape the player later sells is not minted again.
///
/// The state lives in memory and this server is its only writer: it is carried
/// across a server restart by <c>held-tapes.txt</c> next to this assembly, and
/// the file an older build left there is read once as the starting state. A
/// report that arrives with an older sequence number than the one held for a
/// recorder is ignored, which is what makes a client retry harmless.
/// </summary>
internal static class HeldTapeState
{
    private const string MailboxFile = "held-tapes.txt";
    private const string LedgerFile = "held-tapes-applied.txt";
    internal const string HeldState = "hold";
    internal const string FreeState = "free";
    internal const string Dash = "-";

    private static readonly object Gate = new();

    private const string StashSlotId = "hideout";

    private sealed class Entry
    {
        public string RecorderId;
        public bool Held;
        public string TrackKey;
        public string TapeItemId;
        public long Seq;
    }

    /// <summary>
    /// The state that was last written into the profile for a recorder. It is
    /// what makes a swap work: the client reports only the current state, so
    /// "A went in, then B" arrives as one hold line for B, and the tape A that
    /// the previous line put inside has to come back from here.
    /// </summary>
    private sealed class Applied
    {
        public long Seq;
        public bool Held;
        public string TrackKey = Dash;
        public string TapeItemId = Dash;
    }

    private static string ModDirectory
    {
        get
        {
            try
            {
                return IOPath.GetDirectoryName(typeof(HeldTapeState).Assembly.Location);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// What the client last reported for each recorder, newest line per recorder.
    /// This is the whole mailbox on this side now: the client posts into it and
    /// <see cref="Apply"/> reads it, so nothing is read from disk per save.
    /// </summary>
    private static readonly Dictionary<string, Entry> Reported = new(StringComparer.OrdinalIgnoreCase);

    private static bool _loaded;

    /// <summary>How many recorders the server knows about.</summary>
    internal static int Count
    {
        get
        {
            lock (Gate)
            {
                LoadLocked();
                return Reported.Count;
            }
        }
    }

    /// <summary>
    /// The state in the form the list route sends it. The client needs this
    /// after a game restart: the profile's <c>upd.Tag</c> is written here, but
    /// the client's rebuilt item can load without a <c>TagComponent</c>, so the
    /// recorder has to be re-stamped from this record on the client side.
    /// </summary>
    internal static List<ReportedTape> Reports()
    {
        lock (Gate)
        {
            LoadLocked();

            var reports = new List<ReportedTape>(Reported.Count);

            foreach (var entry in Reported.Values.OrderBy(entry => entry.RecorderId, StringComparer.OrdinalIgnoreCase))
            {
                reports.Add(new ReportedTape
                {
                    RecorderId = entry.RecorderId,
                    Held = entry.Held,
                    TrackKey = entry.TrackKey,
                    TapeItemId = entry.TapeItemId,
                    Seq = entry.Seq
                });
            }

            return reports;
        }
    }

    /// <summary>
    /// Reads the state file into memory. The file is written by this server and
    /// by no one else, so it is the restart record; a mailbox left by an older
    /// build has the same lines and is picked up here.
    /// </summary>
    internal static void Load()
    {
        lock (Gate)
        {
            LoadLocked();
        }
    }

    /// <summary>
    /// Takes the state lines the client reported. A line with a sequence number
    /// the server already has, or an older one, changes nothing, so a client can
    /// retry a report that timed out without a duplicate tape appearing.
    /// Returns how many lines were newer than what was held.
    /// </summary>
    internal static int MergeLines(IReadOnlyList<string> lines)
    {
        if (lines == null || lines.Count == 0)
        {
            return 0;
        }

        lock (Gate)
        {
            LoadLocked();

            var accepted = 0;

            foreach (var line in lines)
            {
                if (!TryParseLine(line, out var entry))
                {
                    continue;
                }

                if (Reported.TryGetValue(entry.RecorderId, out var current) && current.Seq >= entry.Seq)
                {
                    continue;
                }

                Reported[entry.RecorderId] = entry;
                accepted++;

                JukeboxTapeIds.Log?.Info(
                    $"[CustomJukebox] tape state reported: recorder {entry.RecorderId} " +
                    $"{(entry.Held ? HeldState : FreeState)} " +
                    $"{entry.TrackKey} {entry.TapeItemId} ({entry.Seq})");
            }

            if (accepted > 0)
            {
                var dir = ModDirectory;
                if (dir != null)
                {
                    WriteStateFile(dir, Reported);
                }
            }

            return accepted;
        }
    }

    private static void LoadLocked()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;

        var dir = ModDirectory;
        if (dir == null)
        {
            return;
        }

        var state = ReadStateFile(dir);
        if (state == null)
        {
            return;
        }

        foreach (var pair in state)
        {
            Reported[pair.Key] = pair.Value;
        }

        JukeboxTapeIds.Log?.Info(
            $"[CustomJukebox] tape state loaded from {MailboxFile}: {Reported.Count} recorder(s)");
    }

    /// <summary>The reported state, for the apply pass. Caller holds the gate.</summary>
    private static List<Entry> SnapshotLocked()
    {
        LoadLocked();
        return Reported.Values.ToList();
    }

    /// <summary>Brings the profile in line with the state the client reported.</summary>
    internal static void Apply(SptProfile profile, string where)
    {
        lock (Gate)
        {
            try
            {
                ApplyLocked(profile, where);
            }
            catch (Exception ex)
            {
                JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape state apply ({where}) failed: {ex.Message}");
            }
        }
    }

    private static void ApplyLocked(SptProfile profile, string where)
    {
        var inventory = profile?.CharacterData?.PmcData?.Inventory;
        var items = inventory?.Items;
        if (items == null || items.Count == 0)
        {
            return;
        }

        var dir = ModDirectory;
        if (dir == null)
        {
            return;
        }

        var mailbox = SnapshotLocked();
        if (mailbox.Count == 0)
        {
            return;
        }

        var byId = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var id = (string)item?.Id;
            if (!string.IsNullOrEmpty(id))
            {
                byId[id] = item;
            }
        }

        var stashId = inventory.Stash?.ToString();
        var ledger = ReadLedger(dir);
        var ledgerChanged = false;

        var stamped = 0;
        var cleared = 0;
        var removed = 0;
        var created = 0;
        var waiting = 0;

        foreach (var entry in mailbox)
        {
            if (!byId.TryGetValue(entry.RecorderId, out var recorder) || recorder == null)
            {
                // The recorder is not in this profile (yet): retried next time.
                waiting++;
                continue;
            }

            ledger.TryGetValue(entry.RecorderId, out var applied);

            if (entry.Held)
            {
                var name = JukeboxTrackNames.NameFor(entry.TrackKey);
                if (string.IsNullOrEmpty(name))
                {
                    waiting++;
                    continue;
                }

                if (IsNew(entry, applied))
                {
                    // The tape that was inside before this one has to come back
                    // before the recorder takes the new one. A swap arrives as a
                    // single hold line, so the only record of the old tape is
                    // the one written last time.
                    if (applied != null
                        && applied.Held
                        && !IsSameTape(applied, entry)
                        && CreateTape(applied.TapeItemId, applied.TrackKey, stashId, items, byId))
                    {
                        created++;
                    }

                    ledger[entry.RecorderId] = Copy(entry);
                    ledgerChanged = true;
                }

                // The stamp is written on every pass, not only when the state
                // changed: it is what repairs a tag an item rebuild dropped.
                if (SetTag(recorder, name))
                {
                    stamped++;
                }

                if (entry.TapeItemId != Dash
                    && byId.TryGetValue(entry.TapeItemId, out var tape)
                    && tape != null
                    && IsTrackOf(tape, entry.TrackKey))
                {
                    items.Remove(tape);
                    byId.Remove(entry.TapeItemId);
                    removed++;
                }

                continue;
            }

            if (!IsNew(entry, applied))
            {
                continue;
            }

            if (ClearTag(recorder))
            {
                cleared++;
            }

            // A hold that was never saved (the client played the tape and put it
            // back between two saves) reports the tape with an id the profile
            // still has. That is the state the line asks for, not a failure to
            // retry: mark it applied so the next swap reads the right previous
            // tape out of the ledger.
            var present = entry.TapeItemId != Dash && byId.ContainsKey(entry.TapeItemId);
            if (!present)
            {
                if (CreateTape(entry.TapeItemId, entry.TrackKey, stashId, items, byId))
                {
                    created++;
                }
                else if (entry.TapeItemId != Dash && entry.TrackKey != Dash)
                {
                    // The template is unknown right now: try again next save.
                    waiting++;
                    continue;
                }
            }

            ledger[entry.RecorderId] = Copy(entry);
            ledgerChanged = true;
        }

        if (ledgerChanged)
        {
            WriteLedger(dir, ledger);
        }

        if (stamped + cleared + removed + created > 0)
        {
            JukeboxTapeIds.Log?.Info(
                $"[CustomJukebox] tape state ({where}): {stamped} stamped, {cleared} cleared, " +
                $"{removed} removed, {created} created" +
                (waiting > 0 ? $", {waiting} waiting" : string.Empty));
        }
    }

    private static bool IsTrackOf(Item tape, string trackKey)
    {
        try
        {
            return string.Equals((string)tape.Template, trackKey, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when this line carries state the profile has not had yet.</summary>
    private static bool IsNew(Entry entry, Applied applied) =>
        applied == null || entry.Seq > applied.Seq;

    /// <summary>True when this hold names the same tape the ledger already has.</summary>
    private static bool IsSameTape(Applied applied, Entry entry) =>
        string.Equals(applied.TrackKey, entry.TrackKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(applied.TapeItemId, entry.TapeItemId, StringComparison.OrdinalIgnoreCase);

    private static Applied Copy(Entry entry) => new()
    {
        Seq = entry.Seq,
        Held = entry.Held,
        TrackKey = entry.TrackKey,
        TapeItemId = entry.TapeItemId
    };

    /// <summary>
    /// Puts a reported tape back in the stash, unless that item is already in the
    /// profile. False when there was nothing to create or the track is unknown.
    /// </summary>
    private static bool CreateTape(
        string tapeItemId,
        string trackKey,
        string stashId,
        List<Item> items,
        Dictionary<string, Item> byId)
    {
        if (string.IsNullOrEmpty(tapeItemId)
            || tapeItemId == Dash
            || string.IsNullOrEmpty(trackKey)
            || trackKey == Dash
            || byId.ContainsKey(tapeItemId))
        {
            return false;
        }

        var tape = NewTape(tapeItemId, trackKey, stashId);
        if (tape == null)
        {
            return false;
        }

        items.Add(tape);
        byId[tapeItemId] = tape;
        return true;
    }

    private static string GetTag(Item item)
    {
        try
        {
            return item?.Upd?.Tag?.Name;
        }
        catch
        {
            return null;
        }
    }

    private static bool SetTag(Item item, string name)
    {
        if (string.Equals(GetTag(item), name, StringComparison.Ordinal))
        {
            return false;
        }

        item.Upd ??= new Upd();
        item.Upd.Tag ??= new UpdTag();
        item.Upd.Tag.Name = name;
        item.Upd.Tag.Color = 0;
        return true;
    }

    private static bool ClearTag(Item item)
    {
        if (!JukeboxTrackNames.IsOurs(GetTag(item)))
        {
            return false;
        }

        item.Upd.Tag.Name = null;
        return true;
    }

    private static Item NewTape(string id, string trackKey, string stashId)
    {
        if (string.IsNullOrEmpty(stashId) || string.IsNullOrEmpty(id))
        {
            return null;
        }

        if (!JukeboxTapeIds.IsTape(trackKey))
        {
            JukeboxTapeIds.Log?.Warning(
                $"[CustomJukebox] cannot rebuild tape {trackKey}: not a known tape template");
            return null;
        }

        return new Item
        {
            Id = id,
            Template = trackKey,
            ParentId = stashId,
            SlotId = StashSlotId,
            Upd = new Upd
            {
                StackObjectsCount = 1
            }
        };
    }

    /// <summary>
    /// The state file, newest line per recorder. A hand-edited file can hold
    /// two lines for one recorder; the newest sequence wins, the same rule the
    /// report path uses.
    /// </summary>
    private static Dictionary<string, Entry> ReadStateFile(string dir)
    {
        var path = IOPath.Combine(dir, MailboxFile);
        if (!File.Exists(path))
        {
            return null;
        }

        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        foreach (var line in File.ReadAllLines(path))
        {
            if (!TryParseLine(line, out var entry))
            {
                continue;
            }

            if (entries.TryGetValue(entry.RecorderId, out var seen) && seen.Seq >= entry.Seq)
            {
                continue;
            }

            entries[entry.RecorderId] = entry;
        }

        return entries;
    }

    /// <summary>
    /// One record: <c>&lt;recorderId&gt; &lt;hold|free&gt; &lt;trackKey&gt; &lt;tapeItemId&gt; &lt;seq&gt;</c>.
    /// This is the format the client used to write into a file and the same one
    /// older files hold, so nothing had to be migrated.
    /// </summary>
    private static bool TryParseLine(string line, out Entry entry)
    {
        entry = null;

        if (string.IsNullOrWhiteSpace(line) || line[0] == '#')
        {
            return false;
        }

        var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0].Length != 24)
        {
            return false;
        }

        bool held;
        if (string.Equals(parts[1], HeldState, StringComparison.OrdinalIgnoreCase))
        {
            held = true;
        }
        else if (string.Equals(parts[1], FreeState, StringComparison.OrdinalIgnoreCase))
        {
            held = false;
        }
        else
        {
            return false;
        }

        if (!long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq))
        {
            return false;
        }

        entry = new Entry
        {
            RecorderId = parts[0],
            Held = held,
            TrackKey = parts[2],
            TapeItemId = parts[3],
            Seq = seq
        };

        return true;
    }

    /// <summary>
    /// Keeps the state across a server restart. This process is the only writer,
    /// so the replace runs into a reader only if something else opens the file
    /// by hand; retry briefly and let the next report try again otherwise.
    /// </summary>
    private static void WriteStateFile(string dir, Dictionary<string, Entry> state)
    {
        var text = new System.Text.StringBuilder();
        text.Append("# custom jukebox: <recorderId> <hold|free> <trackKey|-> <tapeItemId|-> <seq>\n");

        foreach (var pair in state.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var entry = pair.Value;
            text.Append(pair.Key).Append(' ')
                .Append(entry.Held ? HeldState : FreeState).Append(' ')
                .Append(entry.TrackKey).Append(' ')
                .Append(entry.TapeItemId).Append(' ')
                .Append(entry.Seq.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        var path = IOPath.Combine(dir, MailboxFile);
        var temp = path + ".tmp";

        try
        {
            File.WriteAllText(temp, text.ToString(), new System.Text.UTF8Encoding(false));

            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    File.Move(temp, path, true);
                    return;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(10);
                }
            }

            JukeboxTapeIds.Log?.Warning(
                $"[CustomJukebox] tape state file is locked; {MailboxFile} keeps the previous state");
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape state file write failed: {ex.Message}");
        }
    }

    private static Dictionary<string, Applied> ReadLedger(string dir)
    {
        var ledger = new Dictionary<string, Applied>(StringComparer.OrdinalIgnoreCase);
        var path = IOPath.Combine(dir, LedgerFile);
        if (!File.Exists(path))
        {
            return ledger;
        }

        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line) || line[0] == '#')
            {
                continue;
            }

            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0].Length != 24)
            {
                continue;
            }

            if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq))
            {
                continue;
            }

            // Older files held only the sequence of an applied free line.
            if (parts.Length < 5)
            {
                ledger[parts[0]] = new Applied { Seq = seq, Held = false };
                continue;
            }

            ledger[parts[0]] = new Applied
            {
                Seq = seq,
                Held = string.Equals(parts[2], HeldState, StringComparison.OrdinalIgnoreCase),
                TrackKey = parts[3],
                TapeItemId = parts[4]
            };
        }

        return ledger;
    }

    private static void WriteLedger(string dir, Dictionary<string, Applied> ledger)
    {
        var text = new System.Text.StringBuilder();
        text.Append("# custom jukebox: recorder id, sequence, and the tape state written into the profile\n");

        foreach (var pair in ledger)
        {
            var state = pair.Value;
            text.Append(pair.Key).Append(' ')
                .Append(state.Seq.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(state.Held ? HeldState : FreeState).Append(' ')
                .Append(state.TrackKey).Append(' ')
                .Append(state.TapeItemId).Append('\n');
        }

        var path = IOPath.Combine(dir, LedgerFile);
        var temp = path + ".tmp";
        File.WriteAllText(temp, text.ToString(), new System.Text.UTF8Encoding(false));
        File.Move(temp, path, true);
    }
}

/// <summary>
/// The profile is serialized inside this call, so the tape state is written in
/// just before it. Cheaper and more reliable than guessing when the game is done
/// with the profile: whatever a raid merge did to the items, the save matches
/// what the client last reported.
/// </summary>
[HarmonyPatch(typeof(SaveServer), nameof(SaveServer.SaveProfileAsync))]
internal static class HeldTapeSaveHook
{
    [HarmonyPrefix]
    private static void Prefix(SaveServer __instance, MongoId sessionID)
    {
        try
        {
            if (__instance == null || !__instance.ProfileExists(sessionID))
            {
                return;
            }

            var profile = __instance.GetProfile(sessionID);
            if (profile == null)
            {
                return;
            }

            HeldTapeState.Apply(profile, "save");
            ProfileTapeFixup.Repair(profile);
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape state save hook failed: {ex.Message}");
        }
    }
}
