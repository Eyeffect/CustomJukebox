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
}
