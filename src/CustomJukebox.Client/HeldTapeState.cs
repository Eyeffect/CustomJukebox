using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// The profile is written by the server. Anything this plugin moves or stamps
/// locally is therefore gone on the next load: the tape reappears in the stash
/// and the recorder loses its tag. This is the one piece of state that has to
/// cross the process boundary, so it is kept in a small text file next to the
/// server mod, one line per recorder, rewritten whenever the state changes.
///
/// The server reads the file when it loads a profile and again before every
/// save. It writes the track name into the recorder's <c>upd.Tag</c>, removes
/// the tape item the client took out of the inventory and creates the tape item
/// the client handed back. Plain text on purpose: no JSON schema to break, and
/// the file can be read and fixed by hand when a save goes wrong.
///
/// A <c>hold</c> line is applied on every save (it is idempotent and repairs a
/// stamp lost to an item rebuild), a <c>free</c> line only once, so a tape the
/// player later sells is not minted again.
/// </summary>
internal static class HeldTapeState
{
    internal const string MailboxFile = "held-tapes.txt";
    internal const string HeldState = "hold";
    internal const string FreeState = "free";
    internal const string Dash = "-";

    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private static string _path;
    private static bool _pathResolved;
    private static bool _loaded;
    private static long _seq;

    private sealed class Entry
    {
        public bool Held;
        public string TrackKey;
        public string TapeItemId;
        public long Seq;
    }

    /// <summary>Where the mailbox lives, or null when the server folder is not next to the game.</summary>
    internal static string FilePath => Resolve();

    /// <summary>The recorder now carries this track; the tape item is out of the inventory.</summary>
    internal static void Hold(Item recorder, string trackKey, string tapeItemId) =>
        Update(recorder, true, trackKey, tapeItemId);

    /// <summary>The recorder is empty again; the tape item belongs in the inventory.</summary>
    internal static void Free(Item recorder, string trackKey, string tapeItemId) =>
        Update(recorder, false, trackKey, tapeItemId);

    private static void Update(Item recorder, bool held, string trackKey, string tapeItemId)
    {
        try
        {
            lock (Gate)
            {
                if (!Load())
                {
                    return;
                }

                var id = IdOf(recorder);
                if (id == null)
                {
                    return;
                }

                Entries.TryGetValue(id, out var current);

                // The caller does not always know the item (a stamp restored
                // after the game rebuilt the recorder): keep what we had.
                if (string.IsNullOrEmpty(tapeItemId))
                {
                    tapeItemId = current?.TapeItemId;
                }

                if (string.IsNullOrEmpty(trackKey))
                {
                    trackKey = current?.TrackKey;
                }

                if (string.IsNullOrEmpty(tapeItemId))
                {
                    tapeItemId = Dash;
                }

                if (string.IsNullOrEmpty(trackKey))
                {
                    trackKey = Dash;
                }

                if (held && trackKey == Dash)
                {
                    return;
                }

                if (current != null
                    && current.Held == held
                    && current.TrackKey == trackKey
                    && current.TapeItemId == tapeItemId)
                {
                    return;
                }

                Entries[id] = new Entry
                {
                    Held = held,
                    TrackKey = trackKey,
                    TapeItemId = tapeItemId,
                    Seq = NextSeq()
                };

                Save();
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] held tape state write failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string IdOf(Item item)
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

    private static long NextSeq()
    {
        _seq = Math.Max(DateTime.UtcNow.Ticks, _seq + 1);
        return _seq;
    }

    private static bool Load()
    {
        if (_loaded)
        {
            return _path != null;
        }

        _loaded = true;
        var path = Resolve();
        if (path == null || !File.Exists(path))
        {
            return path != null;
        }

        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                ParseLine(line);
            }

            Diag.Always($"[Jukebox] held tape state loaded from {path} ({Entries.Count} recorder(s))");
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] held tape state could not be read: {ex.GetType().Name}: {ex.Message}");
        }

        return true;
    }

    private static void ParseLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] == '#')
        {
            return;
        }

        var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5)
        {
            return;
        }

        var id = parts[0];
        if (id.Length != 24)
        {
            return;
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
            return;
        }

        if (!long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq))
        {
            return;
        }

        Entries[id] = new Entry
        {
            Held = held,
            TrackKey = parts[2],
            TapeItemId = parts[3],
            Seq = seq
        };

        if (seq > _seq)
        {
            _seq = seq;
        }
    }

    private static void Save()
    {
        var path = _path;
        if (path == null)
        {
            return;
        }

        var text = new StringBuilder();
        text.Append("# custom jukebox: <recorderId> <hold|free> <trackKey|-> <tapeItemId|-> <seq>\n");

        // One line per recorder, in a stable order: the file is hand-editable
        // and a stable order makes a changed line easy to spot.
        foreach (var pair in Entries.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var entry = pair.Value;
            text.Append(pair.Key).Append(' ')
                .Append(entry.Held ? HeldState : FreeState).Append(' ')
                .Append(entry.TrackKey).Append(' ')
                .Append(entry.TapeItemId).Append(' ')
                .Append(entry.Seq.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));

        // The server reads this file while the game is running. On Windows a
        // reader without delete sharing makes the replace fail, and a lost write
        // means a tape the profile never hears about, so retry briefly and fall
        // back to a direct write instead of dropping the state.
        var replaced = false;
        for (var attempt = 0; attempt < 10 && !replaced; attempt++)
        {
            try
            {
                File.Move(temp, path, true);
                replaced = true;
            }
            catch (IOException)
            {
                System.Threading.Thread.Sleep(10);
            }
        }

        if (!replaced)
        {
            Diag.Warn(
                "[Jukebox] held tape state could not be replaced in place (server reading it?), " +
                "writing it directly");
            File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));

            try
            {
                File.Delete(temp);
            }
            catch
            {
                // A leftover .tmp is harmless; the next write replaces it.
            }
        }

        Diag.Always($"[Jukebox] held tape state written: {Entries.Count} recorder(s) -> {path}");
    }

    private static string Resolve()
    {
        if (_pathResolved)
        {
            return _path;
        }

        _pathResolved = true;

        foreach (var root in GameRoots())
        {
            try
            {
                var dir = Path.Combine(root, "SPT_Runtime", "user", "mods", "CustomJukebox");
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                _path = Path.Combine(dir, MailboxFile);
                Diag.Always($"[Jukebox] tape state file: {_path}");
                return _path;
            }
            catch (Exception ex)
            {
                Diag.Once($"[Jukebox] tape state path failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        Diag.Warn(
            "[Jukebox] server mod folder not found; a tape loaded in a raid will not survive the profile save");

        return null;
    }

    private static IEnumerable<string> GameRoots()
    {
        string pluginRoot = null;
        try
        {
            pluginRoot = Path.GetFullPath(Path.Combine(BepInEx.Paths.PluginPath, "..", ".."));
        }
        catch
        {
            // BepInEx always knows it; the assembly location below is the fallback.
        }

        if (!string.IsNullOrEmpty(pluginRoot))
        {
            yield return pluginRoot;
        }

        string assemblyRoot = null;
        try
        {
            var dir = Path.GetDirectoryName(typeof(HeldTapeState).Assembly.Location);
            if (!string.IsNullOrEmpty(dir))
            {
                assemblyRoot = Path.GetFullPath(Path.Combine(dir, "..", "..", ".."));
            }
        }
        catch
        {
            // Nothing left to try.
        }

        if (!string.IsNullOrEmpty(assemblyRoot)
            && !string.Equals(assemblyRoot, pluginRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return assemblyRoot;
        }
    }
}
