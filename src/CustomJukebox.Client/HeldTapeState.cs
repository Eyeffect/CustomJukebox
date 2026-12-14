using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

    /// <summary>Reports the server has not acknowledged yet, replayed on the next start.</summary>
    internal const string JournalFile = "held-tapes-outbox.txt";

    /// <summary>How long a state change waits for its report. A local post is a few milliseconds.</summary>
    private const int AckTimeoutMs = 250;

    private const int JournalAttempts = 5;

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

    /// <summary>Reports still waiting for the server.</summary>
    private static readonly Dictionary<string, Entry> Pending = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object Gate = new();

    private static readonly AutoResetEvent Wake = new(false);
    private static readonly ManualResetEventSlim Settled = new(false);

    private static HttpClient _http;
    private static Thread _sender;
    private static string _url;
    private static bool _urlResolved;
    private static string _journal;
    private static bool _journalResolved;
    private static bool _started;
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

                // Durable before it is claimed: a report that never leaves this
                // process is still in the journal for the next run.
                WriteJournal();
            }

            Diag.Always(
                $"[Jukebox] tape state queued: {CassetteBay.Short(entry.RecorderId)} " +
                $"{(held ? HeldState : FreeState)} {entry.TrackKey} {entry.TapeItemId}");

            // The profile save follows a raid end by seconds, not immediately,
            // but waiting for the answer keeps the report ordered with the tape
            // move that caused it. The sender gives up quickly on its own.
            Settled.Reset();
            Wake.Set();
            Settled.Wait(AckTimeoutMs);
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
                Wake.WaitOne(30000);
                Flush();
            }
            catch (Exception ex)
            {
                Diag.Once($"[Jukebox] tape state sender threw: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static void Flush()
    {
        List<Entry> batch;

        lock (Gate)
        {
            if (Pending.Count == 0)
            {
                Settled.Set();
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

        lock (Gate)
        {
            WriteJournal();
        }

        if (sent > 0)
        {
            _lastFailure = 0;
            Diag.Always($"[Jukebox] tape state reported: {sent} recorder(s)");
        }
        else if (batch.Count > 0)
        {
            NoteFailure();
        }

        Settled.Set();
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
        _url = $"https://{ip}:{port}{RoutePath}";
        Diag.Always($"[Jukebox] tape state route: {_url}");
        return _url;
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

    /// <summary>Rewrites the journal with what is still unsent. Caller holds the gate.</summary>
    private static void WriteJournal()
    {
        var path = JournalPath();
        if (path == null)
        {
            return;
        }

        try
        {
            if (Pending.Count == 0)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }

            var text = new StringBuilder();
            text.Append("# custom jukebox: tape state waiting to be reported to the server\n");

            foreach (var entry in Pending.Values.OrderBy(pair => pair.RecorderId, StringComparer.OrdinalIgnoreCase))
            {
                text.Append(Line(entry)).Append('\n');
            }

            var temp = path + ".tmp";
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));

            for (var attempt = 0; attempt < JournalAttempts; attempt++)
            {
                try
                {
                    File.Move(temp, path, true);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(5);
                }
            }

            Diag.Once($"[Jukebox] tape state journal is locked: {path}");
        }
        catch (Exception ex)
        {
            Diag.Once($"[Jukebox] tape state journal write failed: {ex.GetType().Name}: {ex.Message}");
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
}
