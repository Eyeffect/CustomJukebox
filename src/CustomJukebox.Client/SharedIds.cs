using System;
using System.Security.Cryptography;
using System.Text;

namespace CustomJukebox.Client;

/// <summary>
/// Must stay byte-for-byte identical to the server implementation.
/// </summary>
internal static class SharedIds
{
    internal const string TapePrefix = "jbx_";

    internal static string TrackKey(string fileName)
    {
        using var md5 = MD5.Create();
        var hash = md5.ComputeHash(Encoding.UTF8.GetBytes("customjukebox|" + fileName.ToLowerInvariant()));
        var sb = new StringBuilder(32);
        foreach (var b in hash)
        {
            sb.Append(b.ToString("x2"));
        }

        return sb.ToString(0, 24);
    }

    internal static string TapeIdFor(string fileName) => TapePrefix + TrackKey(fileName);

    /// <summary>True for the 24 lowercase hex track key used as a tape template id.</summary>
    internal static bool IsTrackKey(string key)
    {
        if (key == null || key.Length != 24)
        {
            return false;
        }

        foreach (var c in key)
        {
            var hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }
}
