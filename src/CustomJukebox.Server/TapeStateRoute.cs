using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Utils;

namespace CustomJukebox.Server;

/// <summary>
/// What a report answers. The client only looks at the status code, and SPT
/// shuffles the body like every other route's, so the fields are for the mod's
/// own bookkeeping and a log line rather than for a readable page.
/// </summary>
public sealed class TapeStateReply
{
    public bool Ok { get; set; }

    /// <summary>Lines that carried state the server had not seen yet.</summary>
    public int Accepted { get; set; }

    /// <summary>Recorders the server now knows about.</summary>
    public int Reported { get; set; }

    public string Error { get; set; }
}

/// <summary>
/// The route the client reports tape state to. It is a dynamic route, so the
/// five fields of a report ride the path and no request body is needed:
///
/// <code>GET /singleplayer/customjukebox/tape-state/&lt;recorder&gt;/&lt;hold|free&gt;/&lt;track&gt;/&lt;tape&gt;/&lt;seq&gt;</code>
///
/// A GET is deliberate. SPT de-shuffles the body of every POST outside a small
/// set of paths, so a plain JSON body arrives mangled at a route of our own; a
/// request with no body has nothing to mangle, and it can be replayed from a
/// browser (or <c>curl -k</c>) when a state needs to be fixed by hand.
///
/// The reply is shuffled the way SPT answers every route, so it is not meant to
/// be read: the client checks the status code, and what a report changed is in
/// the server log. The <c>/singleplayer</c> prefix groups the route with the
/// mod routes SPT already serves.
/// </summary>
public static class TapeStateRoute
{
    internal const string Path = "/singleplayer/customjukebox/tape-state";

    /// <summary>Segments after the route: recorder, state, track, tape, sequence.</summary>
    private const int Fields = 5;

    internal static ValueTask<object> Handle(
        string url,
        IRequestData request,
        MongoId sessionId,
        string output,
        CancellationToken cancellationToken)
    {
        var reply = new TapeStateReply();

        try
        {
            var line = LineFrom(url);
            if (line == null)
            {
                reply.Error = "the url does not carry a five-field tape state record";
                return new ValueTask<object>(reply);
            }

            reply.Accepted = HeldTapeState.MergeLines(new[] { line });
            reply.Reported = HeldTapeState.Count;
            reply.Ok = true;
        }
        catch (Exception ex)
        {
            reply.Error = $"{ex.GetType().Name}: {ex.Message}";
            JukeboxTapeIds.Log?.Warning($"[CustomJukebox] tape state route failed: {ex.Message}");
        }

        return new ValueTask<object>(reply);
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
/// Registers the route. SPT 5.x discovers routers through dependency injection:
/// a router is a singleton in the container and every one of them is asked
/// whether it handles a path.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class TapeStateRouter : DynamicRouter
{
    public TapeStateRouter(JsonUtil jsonUtil)
        : base(jsonUtil, new RouteAction[]
        {
            // No body type: the state is in the path, so the router passes an
            // empty request and never tries to deserialize anything.
            new RouteAction(TapeStateRoute.Path, TapeStateRoute.Handle, null)
        })
    {
    }
}
