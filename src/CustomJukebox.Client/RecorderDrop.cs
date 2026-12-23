using System;

using EFT;
using EFT.InventoryLogic;
using EFT.UI;

namespace CustomJukebox.Client;

/// <summary>
/// Dropping a tape onto a recorder plays that tape on it.
///
/// A recorder has no slot, so the game cannot place a dropped tape into it; the
/// drop is instead turned into the same play call the recorder panel makes. The
/// rest of the mod then runs unchanged: the stash deck pass takes the item out
/// of the inventory and stamps the recorder, and in a raid the raid deck keeps
/// the tape with the recorder exactly as it does for a play from the panel.
///
/// The play is not started from inside the drop handler. The game finishes the
/// drag after the handler returns and closes whatever the drag left behind,
/// which stops a recorder that was started in the same instant: measured, the
/// deck seated the tape and the game stopped the playback on the next frame, so
/// the tape was handed straight back. The request is therefore parked and played
/// from the plugin update, once the drop is over.
/// </summary>
internal static class RecorderDrop
{
    /// <summary>How long the drop is given to finish before the tape is played.</summary>
    private const float SettleSeconds = 0.15f;

    /// <summary>Two hooks see the same drop; only the first of them acts.</summary>
    private const float RepeatWindow = 1f;

    private static Request _pending;

    private static float _lastTime = -1000f;
    private static string _lastKey;

    private sealed class Request
    {
        public string RecorderId;

        public string Track;

        public string TapeId;

        public string Origin;

        public float Due;
    }

    /// <summary>
    /// Handles a drop between two items, in either order. True when the drop was
    /// a mod tape onto a recorder and has been dealt with, so the caller can
    /// suppress the vanilla attempt (which can only fail).
    /// </summary>
    internal static bool Handle(Item first, Item second, ItemController itemController, string origin)
    {
        try
        {
            var recorder = AsRecorder(first);
            var tape = second;

            if (recorder == null)
            {
                recorder = AsRecorder(second);
                tape = first;
            }

            if (recorder == null || tape == null)
            {
                if (ModTape.IsModTape(first) || ModTape.IsModTape(second))
                {
                    Diag.Drag(
                        $"[Jukebox] drop: no recorder in {Describe(first)} / {Describe(second)}");
                }

                return false;
            }

            var track = CassetteBay.TrackKeyOf(ModTape.TapeId(tape));
            if (track == null)
            {
                Diag.Drag(
                    $"[Jukebox] drop: recorder {CassetteBay.Short(recorder)} got a plain item " +
                    Describe(tape));
                return false;
            }

            if (itemController == null || itemController.TryCast<InventoryController>() == null)
            {
                Diag.Always(
                    $"[Jukebox] drop {origin}: tape {CassetteBay.Short(track)} onto recorder " +
                    $"{CassetteBay.Short(recorder)} with no inventory controller " +
                    $"({(itemController == null ? "<null>" : itemController.GetType().Name)})");
                return false;
            }

            // Dragging a tape onto a recorder only plays in a raid. Outside one the
            // recorder belongs to the stash/hideout, where the tape goes in through
            // the recorder panel and the deck, so the drop is swallowed instead of
            // starting the raid path. The drop is still claimed, so the game does not
            // try to place the tape in a recorder that has no slot for it.
            if (!RaidDeck.InRaid(itemController.TryCast<InventoryController>()))
            {
                Diag.Always(
                    $"[Jukebox] drop {origin}: tape {CassetteBay.Short(track)} onto recorder " +
                    $"{CassetteBay.Short(recorder)} ignored, not in a raid");
                return true;
            }

            var recorderId = CassetteBay.SafeId(recorder);
            var tapeId = CassetteBay.SafeId(tape);
            var key = recorderId + "|" + tapeId;
            if (Repeated(key))
            {
                return true;
            }

            _pending = new Request
            {
                RecorderId = recorderId,
                Track = track,
                TapeId = tapeId,
                Origin = origin,
                Due = UnityEngine.Time.unscaledTime + SettleSeconds
            };

            Diag.Always(
                $"[Jukebox] drop {origin}: tape {CassetteBay.Short(track)} " +
                $"onto recorder {CassetteBay.Short(recorder)}, playing after the drop");
            return true;
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] drop {origin} failed: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Plays a parked drop once the drag that produced it has finished.</summary>
    internal static void Tick()
    {
        var request = _pending;
        if (request == null)
        {
            return;
        }

        if (UnityEngine.Time.unscaledTime < request.Due)
        {
            return;
        }

        _pending = null;

        try
        {
            Play(request);
        }
        catch (Exception ex)
        {
            Diag.Warn($"[Jukebox] drop {request.Origin} play failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void Play(Request request)
    {
        var context = ItemUiContext.Instance;
        var inventory = context != null ? context._inventoryController : null;
        if (inventory == null)
        {
            Diag.Always($"[Jukebox] drop {request.Origin}: no inventory controller, nothing played");
            return;
        }

        // The recorder is looked up by id: the drop handed over the view's item,
        // and the game can rebuild an item between the drop and this pass.
        var recorder = CassetteBay.FindRecorder(CassetteBay.Collect(inventory), request.RecorderId);
        if (recorder == null)
        {
            Diag.Always(
                $"[Jukebox] drop {request.Origin}: recorder {CassetteBay.Short(request.RecorderId)} " +
                "is no longer in the inventory, nothing played");
            return;
        }

        var shadow = TapeFactory.CreateShadow(request.Track, request.TapeId);
        if (shadow == null)
        {
            Diag.Always(
                $"[Jukebox] drop {request.Origin}: no stand-in tape for {CassetteBay.Short(request.Track)}");
            return;
        }

        // Start the decode before the game does: a raid recorder resolves the
        // clip once, when it starts the tape, and a clip still being decoded at
        // that moment plays nothing. The first drop used to be silent for this.
        TrackCache.RequestDecode(shadow.TapeId, true);

        // The raid deck holds the tape and stamps the recorder from the play
        // itself. Staging is only the stash-deck fallback, for the unlikely case
        // of the raid ending during the settle delay.
        if (!(inventory is EFT.Player.PlayerOwnerInventoryController)
            && CassetteBay.Stage(inventory, recorder, request.Track, request.TapeId) == null)
        {
            Diag.Always($"[Jukebox] drop {request.Origin}: could not stage the tape in the recorder");
            return;
        }

        // The game's own play entry point, the one the recorder panel uses in
        // both the stash and a raid.
        context.PlayTape(shadow, recorder);

        Diag.Always(
            $"[Jukebox] drop {request.Origin}: playing {CassetteBay.Short(request.Track)} " +
            $"on recorder {CassetteBay.Short(request.RecorderId)}");
    }

    /// <summary>Item type and template id, for the drag log.</summary>
    internal static string Describe(Item item)
    {
        if (item == null)
        {
            return "<none>";
        }

        try
        {
            return item.GetType().Name + "/" + item.StringTemplateId;
        }
        catch
        {
            return "<released>";
        }
    }

    private static RecorderItem AsRecorder(Item item)
    {
        try
        {
            return item?.TryCast<RecorderItem>();
        }
        catch
        {
            return null;
        }
    }

    private static bool Repeated(string key)
    {
        var now = UnityEngine.Time.unscaledTime;
        if (string.Equals(_lastKey, key, StringComparison.Ordinal) && now - _lastTime < RepeatWindow)
        {
            return true;
        }

        _lastKey = key;
        _lastTime = now;
        return false;
    }
}
