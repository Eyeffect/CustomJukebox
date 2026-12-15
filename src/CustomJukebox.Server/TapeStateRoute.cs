using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;

namespace CustomJukebox.Server;

/// <summary>
/// The routes the client talks to. Both are dynamic routes, so every field
/// rides the path and no request body is needed:
///
/// <code>
/// GET /singleplayer/customjukebox/tape-state/&lt;recorder&gt;/&lt;hold|free&gt;/&lt;track&gt;/&lt;tape&gt;/&lt;seq&gt;
/// GET /singleplayer/customjukebox/tape-list
/// </code>
///
/// A GET is deliberate. SPT de-shuffles the body of every POST outside a small
/// set of paths, so a plain JSON body arrives mangled at a route of our own; a
/// request with no body has nothing to mangle, and it can be replayed from a
/// browser (or <c>curl -k</c>) when a state needs to be fixed by hand.
///
/// The replies are plain strings. A dynamic route in SPT 5.0 casts the handler
/// result to <see cref="string"/>; any other object becomes a null body and SPT
/// answers 404 "UNHANDLED RESPONSE" even though the handler ran. The listener
/// wraps the text in zlib without a <c>Content-Encoding</c> header, so a reader
/// outside the game decodes it with zlib/deflate. The <c>/singleplayer</c>
/// prefix groups the routes with the mod routes SPT already serves.
///
/// The state route is the write channel: a report is idempotent by its sequence
/// number, and the reply is <c>ok &lt;accepted&gt; &lt;known&gt;</c>.
/// The list route is the read channel: after a game restart the client cannot
/// rely on <c>upd.Tag</c> becoming a readable <c>TagComponent</c>, so it reads
/// the state back and stamps its recorders from this list.
/// </summary>
public static class TapeStateRoute
{
    internal const string Path = "/singleplayer/customjukebox/tape-state";

    internal const string ListPath = "/singleplayer/customjukebox/tape-list";

    /// <summary>Segments after the report route: recorder, state, track, tape, sequence.</summary>
    private const int Fields = 5;

    internal static ValueTask<object> Handle(
        string url,
        IRequestData request,
        MongoId sessionId,
        string output,
        CancellationToken cancellationToken)
    {
        try
        {
            var line = LineFrom(url);
            if (line == null)
            {
                return new ValueTask<object>("err the url does not carry a five-field tape state record");
            }

            var accepted = HeldTapeState.MergeLines(new[] { line });
            return new ValueTask<object>($"ok {accepted} {HeldTapeState.Count}");
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape state route failed: {ex.Message}");
            return new ValueTask<object>($"err {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends the state back as the same five-field lines the state file holds,
    /// one per recorder, under a comment header. The client parses the lines
    /// with the parser it already uses for its journal.
    /// </summary>
    internal static ValueTask<object> HandleList(
        string url,
        IRequestData request,
        MongoId sessionId,
        string output,
        CancellationToken cancellationToken)
    {
        try
        {
            var reports = HeldTapeState.Reports();
            var text = new StringBuilder(reports.Count * 64 + 96);

            text.Append("# custom jukebox: <recorderId> <hold|free> <trackKey|-> <tapeItemId|-> <seq>\n");

            foreach (var report in reports)
            {
                text.Append(report.RecorderId).Append(' ')
                    .Append(report.Held ? HeldTapeState.HeldState : HeldTapeState.FreeState).Append(' ')
                    .Append(report.TrackKey).Append(' ')
                    .Append(report.TapeItemId).Append(' ')
                    .Append(report.Seq.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            return new ValueTask<object>(text.ToString());
        }
        catch (Exception ex)
        {
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape list route failed: {ex.Message}");
            return new ValueTask<object>($"err {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Turns <c>.../tape-state/a/hold/b/c/123</c> into the <c>a hold b c 123</c>
    /// record the rest of the mod already reads. Nothing is trusted here: the
    /// parser in <see cref="HeldTapeState"/> checks the ids and the sequence.
    /// </summary>
    private static string LineFrom(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        var at = url.IndexOf(Path, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return null;
        }

        var rest = url.Substring(at + Path.Length).Trim('/');
        if (rest.Length == 0)
        {
            return null;
        }

        var parts = rest.Split('/');
        if (parts.Length != Fields)
        {
            return null;
        }

        var line = string.Join(" ", parts);

        // A query string is not part of a report; drop it rather than parsing it
        // as part of the sequence number.
        var query = line.IndexOf('?');
        return query < 0 ? line : line.Substring(0, query);
    }
}

/// <summary>
/// Registers the routes. SPT 5.x discovers routers through dependency injection:
/// a router is a singleton in the container and every one of them is asked
/// whether it handles a path.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class TapeStateRouter : DynamicRouter
{
    public TapeStateRouter(JsonUtil jsonUtil)
        : base(jsonUtil, new RouteAction[]
        {
            // No body type: the state is in the path (reports) or absent
            // entirely (list), so the router never tries to deserialize
            // anything. The list is registered first; the router takes the
            // first route whose path the url contains.
            new RouteAction(TapeStateRoute.ListPath, TapeStateRoute.HandleList, null),
            new RouteAction(TapeStateRoute.Path, TapeStateRoute.Handle, null)
        })
    {
    }
}
