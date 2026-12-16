using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;

using EFT.InventoryLogic;

namespace CustomJukebox.Client;

/// <summary>
/// A loaded tape is item state: the recorder is stamped with the track and the
/// tape item leaves the inventory. The profile, though, is written by the
/// server, so that state has to cross the process boundary or every save hands
/// the tape back and strips the stamp.
///
/// The client reports it to the server mod over the server's own listener:
///
/// <code>GET /singleplayer/customjukebox/tape-state/&lt;recorder&gt;/&lt;hold|free&gt;/&lt;track&gt;/&lt;tape&gt;/&lt;seq&gt;</code>
///
/// One record per recorder, the same five fields the old mailbox file held, and
/// the sequence number makes a report idempotent: the server keeps the newest
/// record for a recorder and ignores an older one, so a retry after a timeout
/// cannot mint a second tape.
///
/// The record is written to a journal before it is sent and removed once the
/// server has answered. If the server is down, or the game closes first, the
/// journal is replayed on the next start: the tape state survives without a
/// file the server has to read while the client may be rewriting it.
/// </summary>
internal static class HeldTapeState
{
    internal const string HeldState = "hold";
    internal const string FreeState = "free";
    internal const string Dash = "-";

    /// <summary>The dynamic route the server mod registers, one record per path.</summary>
    internal const string RoutePath = "/singleplayer/customjukebox/tape-state";

    /// <summary>The read route: every recorder's state, so a restart can restore stamps.</summary>
    internal const string ListPath = "/singleplayer/customjukebox/tape-list";

    /// <summary>Reports the server has not acknowledged yet, replayed on the next start.</summary>
    internal const string JournalFile = "held-tapes-outbox.txt";

    private sealed class Entry
    {
        public string RecorderId;
        public bool Held;
        public string TrackKey;
        public string TapeItemId;
        public long Seq;
    }

    /// <summary>What each recorder last reported, so a caller that knows only half the state can repeat it.</summary>
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the server said on the last successful list read, for stamp restore.</summary>
    private static readonly Dictionary<string, Entry> OnServer = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reports still waiting for the server.</summary>
    private static readonly Dictionary<string, Entry> Pending = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object Gate = new();

    /// <summary>
    /// Serializes journal writes without holding <see cref="Gate"/>. The journal
    /// sits in the game folder, where a sharing violation is possible; that must
    /// never stall the pass that asked for it or the sender working beside it.
    /// </summary>
    private static readonly object JournalGate = new();

    private static readonly AutoResetEvent Wake = new(false);

    private static HttpClient _http;
    private static Thread _sender;
    private static string _base;
    private static string _url;
    private static bool _urlResolved;
    private static string _journal;
    private static bool _journalResolved;
    private static bool _started;
    private static volatile bool _needsRefresh;
    private static bool _readOnce;
    private static volatile bool _freshRead;
    private static long _seq;
    private static long _lastFailure;

    /// <summary>The recorder now carries this track; the tape item is out of the inventory.</summary>
    internal static void Hold(Item recorder, string trackKey, string tapeItemId) =>
        Update(recorder, true, trackKey, tapeItemId);

    /// <summary>The recorder is empty again; the tape item belongs in the inventory.</summary>
    internal static void Free(Item recorder, string trackKey, string tapeItemId) =>
        Update(recorder, false, trackKey, tapeItemId);

    /// <summary>Starts the reporter and retries whatever the journal still holds.</summary>
    internal static void Tick() => EnsureStarted();

    /// <summary>
    /// True once after the server answered a read, then cleared. The main thread
    /// uses it to repair the stamps it drew from a state it had before the
    /// answer arrived, instead of waiting for that answer inside a UI call.
    /// </summary>
    internal static bool TakeFreshRead()
    {
        if (!_freshRead)
        {
            return false;
        }

        _freshRead = false;
        return true;
    }

    /// <summary>
    /// The tape the server says a recorder carries, for a recorder whose item
    /// tag did not survive a game restart. The profile's <c>upd.Tag</c> can load
    /// without a <c>TagComponent</c> on the client, so this read is the only
    /// record of what is inside at that point. Returns false when the server
    /// knows nothing, the recorder is empty, or the track's file is gone.
    /// </summary>
    internal static bool TryServerTrack(string recorderId, out string trackKey, out string tapeItemId)
    {
        trackKey = null;
        tapeItemId = null;

        if (string.IsNullOrEmpty(recorderId))
        {
            return false;
        }

        // This runs on the game's UI thread (the inventory screen asks for a
        // stamp before it draws names), so it never waits for the network: the
        // reporter starts here and the answer is taken by the next pass. A
        // screen opened before the read lands is repaired by TakeFreshRead.
        if (!_readOnce)
        {
            EnsureStarted();
            return false;
        }

        try
        {
            lock (Gate)
            {
                Entry best = null;

                if (Entries.TryGetValue(recorderId, out var local) && local != null)
                {
                    best = local;
                }

                if (OnServer.TryGetValue(recorderId, out var server)
                    && server != null
                    && (best == null || server.Seq > best.Seq))
                {
                    best = server;
                }

                if (best == null
                    || !best.Held
                    || string.IsNullOrEmpty(best.TrackKey)
                    || best.TrackKey == Dash
                    || !TrackCache.HasTrack(SharedIds.TapePrefix + best.TrackKey))
                {
                    return false;
                }

                trackKey = best.TrackKey;
                tapeItemId = string.IsNullOrEmpty(best.TapeItemId) || best.TapeItemId == Dash
                    ? null
                    : best.TapeItemId;
                return true;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] server tape state lookup failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static void Update(Item recorder, bool held, string trackKey, string tapeItemId)
    {
        try
        {
            EnsureStarted();

            Entry entry;

            lock (Gate)
            {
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

                entry = new Entry
                {
                    RecorderId = id,
                    Held = held,
                    TrackKey = trackKey,
                    TapeItemId = tapeItemId,
                    Seq = NextSeq()
                };

                Entries[id] = entry;
                Pending[id] = entry;
            }

            // Durable before it is claimed: a report that never leaves this
            // process is still in the journal for the next run. The write sits
            // outside the gate so a file failure cannot hold the state lock.
            WriteJournal();

            Diag.Always(
                $"[Jukebox] tape state queued: {CassetteBay.Short(entry.RecorderId)} " +
                $"{(held ? HeldState : FreeState)} {entry.TrackKey} {entry.TapeItemId}");

            // Nothing waits for the answer. The sequence number makes a report
            // idempotent and out-of-order replays harmless, so the sender is
            // left to take it on its own thread.
            Wake.Set();
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape state report failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void EnsureStarted()
    {
        if (_started)
        {
            return;
        }

        lock (Gate)
        {
            if (_started)
            {
                return;
            }

            _started = true;
            LoadJournal();
            _needsRefresh = true;

            try
            {
                _sender = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "CustomJukebox tape state"
                };

                _sender.Start();
            }
            catch (Exception ex)
            {
                _sender = null;
                Diag.Warn($"[Jukebox] tape state sender not started: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // A journal left by an earlier run goes out as soon as the game is up,
        // before a new state change would otherwise have woken the sender.
        Wake.Set();
    }

    private static void Loop()
    {
        while (true)
        {
            try
            {
                // A state waiting in the journal goes out before the read, so
                // the list the game starts from reflects the newest report.
                Wake.WaitOne(_needsRefresh ? 15000 : 30000);
                Flush();

                if (_needsRefresh)
                {
                    Refresh();
                }
            }
            catch (Exception ex)
            {
                Diag.Once($"[Jukebox] tape state sender threw: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Reads every recorder's state from the server. Runs on the sender thread;
    /// a failed read is retried on the next wait, and the local journal stays
    /// the newest source for anything that has not been acknowledged yet.
    /// </summary>
    private static void Refresh()
    {
        try
        {
            var url = ListUrl();
            if (url == null)
            {
                return;
            }

            using var response = Client().GetAsync(url).GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                Diag.Once($"[Jukebox] tape state list answered {(int)response.StatusCode} {response.StatusCode}");
                NoteReadFailure();
                return;
            }

            var raw = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var lines = ReadList(Decode(raw));

            var changed = false;

            lock (Gate)
            {
                foreach (var entry in lines)
                {
                    if (!OnServer.TryGetValue(entry.RecorderId, out var seen)
                        || seen.Seq < entry.Seq
                        || seen.Held != entry.Held
                        || !string.Equals(seen.TrackKey, entry.TrackKey, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(seen.TapeItemId, entry.TapeItemId, StringComparison.OrdinalIgnoreCase))
                    {
                        OnServer[entry.RecorderId] = entry;
                        changed = true;
                    }

                    // A pending report is newer than anything the server has
                    // applied, so it must not be overwritten by the read.
                    if (!Entries.TryGetValue(entry.RecorderId, out var local)
                        || local == null
                        || local.Seq <= entry.Seq)
                    {
                        Entries[entry.RecorderId] = entry;
                    }
                }
            }

            _needsRefresh = false;

            // The main thread may have drawn a recorder before this answer
            // arrived; it takes this on its next tick and fixes the stamp.
            _freshRead = true;

            if (changed || lines.Count > 0)
            {
                Diag.Always($"[Jukebox] tape state read from the server: {lines.Count} recorder(s)");
            }
            else
            {
                Diag.Once("[Jukebox] tape state read from the server: no recorders");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape state list failed: {ex.GetType().Name}: {ex.Message}");
            NoteReadFailure();
        }
        finally
        {
            _readOnce = true;
        }
    }

    /// <summary>
    /// SPT wraps a route's text in zlib without setting <c>Content-Encoding</c>.
    /// The game's runtime has no <see cref="ZLibStream"/>, so the two-byte zlib
    /// header is skipped and the deflate payload read directly (the Adler-32
    /// trailer is ignored by <see cref="DeflateStream"/>).
    /// </summary>
    private static string Decode(byte[] raw)
    {
        if (raw == null || raw.Length == 0)
        {
            return string.Empty;
        }

        if (raw.Length > 2 && raw[0] == 0x78 && (raw[1] == 0x01 || raw[1] == 0x9c || raw[1] == 0xda))
        {
            using var input = new MemoryStream(raw, 2, raw.Length - 2, false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(deflate, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return Encoding.UTF8.GetString(raw);
    }

    /// <summary>The state lines in a list reply, parsed with the journal parser.</summary>
    private static List<Entry> ReadList(string text)
    {
        var lines = new List<Entry>();

        if (string.IsNullOrEmpty(text))
        {
            return lines;
        }

        foreach (var line in text.Split('\n'))
        {
            if (TryParseLine(line.Trim(), out var entry))
            {
                lines.Add(entry);
            }
        }

        return lines;
    }

    private static void Flush()
    {
        List<Entry> batch;

        lock (Gate)
        {
            if (Pending.Count == 0)
            {
                return;
            }

            batch = Pending.Values.ToList();
        }

        var sent = 0;

        foreach (var entry in batch)
        {
            if (!Post(entry))
            {
                break;
            }

            sent++;

            lock (Gate)
            {
                // A newer state for the same recorder may have arrived while
                // this one was in flight; it stays queued.
                if (Pending.TryGetValue(entry.RecorderId, out var current) && current.Seq == entry.Seq)
                {
                    Pending.Remove(entry.RecorderId);
                }
            }
        }

        WriteJournal();

        if (sent > 0)
        {
            _lastFailure = 0;
            Diag.Always($"[Jukebox] tape state reported: {sent} recorder(s)");
        }
        else if (batch.Count > 0)
        {
            NoteFailure();
        }
    }

    private static bool Post(Entry entry)
    {
        var url = Url();
        if (url == null)
        {
            return false;
        }

        try
        {
            var full = url
                + "/" + entry.RecorderId
                + "/" + (entry.Held ? HeldState : FreeState)
                + "/" + entry.TrackKey
                + "/" + entry.TapeItemId
                + "/" + entry.Seq.ToString(CultureInfo.InvariantCulture);

            using var response = Client().GetAsync(full).GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape state post failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static HttpClient Client()
    {
        if (_http != null)
        {
            return _http;
        }

        // A loopback server is never behind a proxy, and a proxy lookup on the
        // first request is the one thing that can make a play take a second.
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false
        };

        // SPT serves its own listener over HTTPS with a self-signed certificate,
        // and the address comes from the local server config, so there is no
        // chain worth validating here. A certificate failure would otherwise
        // read as "server down" and leave every report in the journal.
        try
        {
            handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] certificate validation could not be relaxed: {ex.GetType().Name}: {ex.Message}");
        }

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        return _http;
    }

    /// <summary>The route on the server the game is talking to, from the server's own http config.</summary>
    private static string Url()
    {
        if (_urlResolved)
        {
            return _url;
        }

        _urlResolved = true;

        var ip = "127.0.0.1";
        var port = 6969;

        try
        {
            foreach (var root in GameRoots())
            {
                var path = Path.Combine(root, "SPT_Runtime", "SPT_Data", "configs", "http.json");
                if (!File.Exists(path))
                {
                    continue;
                }

                var text = File.ReadAllText(path);

                var backend = JsonString(text, "backendIp") ?? JsonString(text, "ip");
                if (!string.IsNullOrEmpty(backend) && backend != "0.0.0.0" && backend != "::")
                {
                    ip = backend;
                }

                var backendPort = JsonNumber(text, "backendPort") ?? JsonNumber(text, "port");
                if (backendPort is > 0 and < 65536)
                {
                    port = backendPort.Value;
                }

                break;
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] server address could not be read: {ex.GetType().Name}: {ex.Message}");
        }

        // The listener is HTTPS-only; http.json has an address but no scheme.
        _base = $"https://{ip}:{port}";
        _url = _base + RoutePath;
        Diag.Always($"[Jukebox] tape state route: {_url}");
        return _url;
    }

    /// <summary>The read route on the same listener.</summary>
    private static string ListUrl()
    {
        if (Url() == null)
        {
            return null;
        }

        return _base + ListPath;
    }

    /// <summary>The value of a flat string field in a small json file.</summary>
    private static string JsonString(string text, string key)
    {
        var at = text.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var colon = text.IndexOf(':', at + key.Length);
        if (colon < 0)
        {
            return null;
        }

        var open = text.IndexOf('"', colon + 1);
        if (open < 0)
        {
            return null;
        }

        var close = text.IndexOf('"', open + 1);
        return close < 0 ? null : text.Substring(open + 1, close - open - 1);
    }

    /// <summary>The value of a flat integer field in a small json file.</summary>
    private static int? JsonNumber(string text, string key)
    {
        var at = text.IndexOf("\"" + key + "\"", StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var colon = text.IndexOf(':', at + key.Length);
        if (colon < 0)
        {
            return null;
        }

        var end = colon + 1;
        while (end < text.Length && (char.IsWhiteSpace(text[end]) || text[end] == '"'))
        {
            end++;
        }

        var start = end;
        while (end < text.Length && char.IsDigit(text[end]))
        {
            end++;
        }

        return end > start && int.TryParse(text.Substring(start, end - start), out var value) ? value : null;
    }

    private static IEnumerable<string> GameRoots()
    {
        string pluginParent = null;
        try
        {
            pluginParent = Path.GetFullPath(Path.Combine(BepInEx.Paths.PluginPath, ".."));
        }
        catch
        {
            // BepInEx always knows it; the assembly location below is the fallback.
        }

        if (!string.IsNullOrEmpty(pluginParent))
        {
            yield return pluginParent;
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
            && !string.Equals(assemblyRoot, pluginParent, StringComparison.OrdinalIgnoreCase))
        {
            yield return assemblyRoot;
        }
    }

    private static string JournalPath()
    {
        if (_journalResolved)
        {
            return _journal;
        }

        _journalResolved = true;

        try
        {
            var dir = Path.GetDirectoryName(TrackCache.TracksFolder);
            if (string.IsNullOrEmpty(dir))
            {
                dir = Path.GetDirectoryName(typeof(HeldTapeState).Assembly.Location);
            }

            if (!string.IsNullOrEmpty(dir))
            {
                _journal = Path.Combine(dir, JournalFile);
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape state journal path failed: {ex.GetType().Name}: {ex.Message}");
        }

        return _journal;
    }

    /// <summary>
    /// Rewrites the journal with what is still unsent. Takes the state gate only
    /// long enough to copy the pending reports, then does the file work under
    /// <see cref="JournalGate"/>: a slow disk or a locked file must not hold the
    /// state lock, and a failed write is not retried here because this is
    /// usually the main thread.
    /// </summary>
    private static void WriteJournal()
    {
        var path = JournalPath();
        if (path == null)
        {
            return;
        }

        List<Entry> pending;

        lock (Gate)
        {
            pending = Pending.Values.ToList();
        }

        lock (JournalGate)
        {
            try
            {
                if (pending.Count == 0)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                var text = new StringBuilder();
                text.Append("# custom jukebox: tape state waiting to be reported to the server\n");

                foreach (var entry in pending.OrderBy(pair => pair.RecorderId, StringComparer.OrdinalIgnoreCase))
                {
                    text.Append(Line(entry)).Append('\n');
                }

                var temp = path + ".tmp";
                File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));

                try
                {
                    File.Move(temp, path, true);
                }
                catch (IOException)
                {
                    // Something else holds the file. The report is still in
                    // memory and the sender rewrites the journal after its next
                    // pass, so there is nothing to gain from waiting here.
                    try
                    {
                        File.Delete(temp);
                    }
                    catch
                    {
                        // The next write overwrites it.
                    }

                    Diag.Once($"[Jukebox] tape state journal is locked: {path}");
                }
            }
            catch (Exception ex)
            {
                Diag.Once($"[Jukebox] tape state journal write failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>Picks up reports a previous run could not send. Caller holds the gate.</summary>
    private static void LoadJournal()
    {
        var path = JournalPath();
        if (path == null || !File.Exists(path))
        {
            return;
        }

        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                if (!TryParseLine(line, out var entry))
                {
                    continue;
                }

                Pending[entry.RecorderId] = entry;
                Entries[entry.RecorderId] = entry;

                if (entry.Seq > _seq)
                {
                    _seq = entry.Seq;
                }
            }

            if (Pending.Count > 0)
            {
                Diag.Always($"[Jukebox] tape state journal replayed: {Pending.Count} recorder(s) waiting");
            }
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape state journal could not be read: {ex.GetType().Name}: {ex.Message}");
        }
    }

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

    private static string Line(Entry entry) =>
        entry.RecorderId + " "
        + (entry.Held ? HeldState : FreeState) + " "
        + entry.TrackKey + " "
        + entry.TapeItemId + " "
        + entry.Seq.ToString(CultureInfo.InvariantCulture);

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

    /// <summary>Logged at most every half minute while the server is not answering.</summary>
    private static void NoteFailure()
    {
        var now = Environment.TickCount64;
        if (_lastFailure != 0 && now - _lastFailure < 30000)
        {
            return;
        }

        _lastFailure = now;
        Diag.Warn(
            $"[Jukebox] tape state not reported yet ({Pending.Count} waiting): {_url ?? "server address unknown"}; " +
            "kept in the journal and retried");
    }

    /// <summary>The read channel is down; stamps fall back to the local state.</summary>
    private static void NoteReadFailure()
    {
        var now = Environment.TickCount64;
        if (_lastFailure != 0 && now - _lastFailure < 30000)
        {
            return;
        }

        _lastFailure = now;
        Diag.Warn(
            $"[Jukebox] tape state list not read yet: {_url ?? "server address unknown"}; " +
            "retried on the next pass");
    }
}
