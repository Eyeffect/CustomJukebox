using System;
using System.Text;

namespace CustomJukebox.Client;

/// <summary>
/// A small rolling record of what happened to the recorder key and the pause
/// state. A stop whose stack ends in native code cannot name what ran just
/// before it, so the last events are kept here and quoted on the rare
/// involuntary stops; the ring is never written out on every stop.
/// </summary>
internal static class KeyDiag
{
    private const int RingSize = 24;

    private static readonly string[] Ring = new string[RingSize];
    private static int _next;
    private static int _count;

    /// <summary>
    /// Records one event. Kept out of the log on purpose: the key is seen by
    /// several input nodes on every press.
    /// </summary>
    internal static void Note(string what)
    {
        try
        {
            Ring[_next] = $"{what} (active={RecorderPause.HasTape} paused={RecorderPause.IsPaused})";
            _next = (_next + 1) % RingSize;
            if (_count < RingSize)
            {
                _count++;
            }
        }
        catch
        {
            // Diagnostics must never break the recorder.
        }
    }

    /// <summary>The most recent events, oldest first, joined on one line.</summary>
    internal static string Recent(int max)
    {
        try
        {
            if (_count == 0 || max <= 0)
            {
                return string.Empty;
            }

            var take = Math.Min(max, _count);
            var text = new StringBuilder();
            for (var i = _count - take; i < _count; i++)
            {
                var index = (_next - _count + i + RingSize * 2) % RingSize;
                if (text.Length > 0)
                {
                    text.Append(" | ");
                }

                text.Append(Ring[index]);
            }

            return text.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }
}
