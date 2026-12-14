using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CustomJukebox.Audio;

/// <summary>
/// The tag values a tape is named after. Any field may be empty; the caller
/// falls back to the file name when nothing could be read.
/// </summary>
internal readonly struct AudioTags
{
    public AudioTags(string title, string artist, string album)
    {
        Title = Clean(title);
        Artist = Clean(artist);
        Album = Clean(album);
    }

    public string Title { get; }

    public string Artist { get; }

    public string Album { get; }

    private static string Clean(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().Trim('\0').Trim('\uFEFF', '\u200B').Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}

/// <summary>
/// Minimal tag reader for the formats the mod accepts. It only looks for title,
/// artist and album, never throws, and returns an empty result when the file has
/// no usable metadata.
///
/// Supported: ID3v2.2/2.3/2.4 and ID3v1 (MP3), Vorbis comments (FLAC), MP4
/// ilst atoms (M4A), RIFF LIST/INFO (WAV). WMA has no cheap parser and falls
/// back to the file name.
/// </summary>
internal static class AudioTagsReader
{
    internal static AudioTags Read(string path)
    {
        try
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            switch (extension)
            {
                case ".mp3":
                    return ReadMp3(path);
                case ".flac":
                    return ReadFlac(path);
                case ".m4a":
                case ".mp4":
                    return ReadMp4(path);
                case ".wav":
                    return ReadWav(path);
                default:
                    return default;
            }
        }
        catch
        {
            return default;
        }
    }

    // ---------------------------------------------------------------- MP3 ----

    private static AudioTags ReadMp3(string path)
    {
        var tags = ReadId3v2(path);
        if (tags.Title != null || tags.Artist != null || tags.Album != null)
        {
            return tags;
        }

        return ReadId3v1(path);
    }

    private static AudioTags ReadId3v2(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var header = new byte[10];

        if (stream.Read(header, 0, header.Length) != header.Length
            || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
        {
            return default;
        }

        var major = header[3];
        var flags = header[5];
        var size = SyncSafe(header, 6);
        if (size <= 0 || size > 64 * 1024 * 1024)
        {
            return default;
        }

        var body = new byte[size];
        var read = 0;
        while (read < size)
        {
            var chunk = stream.Read(body, read, size - read);
            if (chunk <= 0)
            {
                break;
            }

            read += chunk;
        }

        // Whole-tag unsynchronisation: every 0xFF 0x00 pair becomes 0xFF again.
        var data = (flags & 0x80) != 0 ? Deunsync(body, read) : Trim(body, read);

        return major == 2 ? ParseId3v22(data) : ParseId3v24(data, major);
    }

    private static AudioTags ParseId3v22(byte[] data)
    {
        string title = null, artist = null, album = null;
        var offset = 0;

        while (offset + 6 <= data.Length)
        {
            var id = Encoding.ASCII.GetString(data, offset, 3);
            if (!IsFrameId(id))
            {
                break;
            }

            var size = (data[offset + 3] << 16) | (data[offset + 4] << 8) | data[offset + 5];
            offset += 6;

            if (size <= 0 || offset + size > data.Length)
            {
                break;
            }

            switch (id)
            {
                case "TT2":
                    title ??= ReadTextFrame(data, offset, size);
                    break;
                case "TP1":
                    artist ??= ReadTextFrame(data, offset, size);
                    break;
                case "TAL":
                    album ??= ReadTextFrame(data, offset, size);
                    break;
            }

            offset += size;
        }

        return new AudioTags(title, artist, album);
    }

    private static AudioTags ParseId3v24(byte[] data, byte major)
    {
        string title = null, artist = null, album = null;
        var offset = 0;

        // An extended header starts with a size, not with a valid frame id.
        // (ID3v2.4 stores that size syncsafe, v2.3 stores it big-endian.)
        if (data.Length >= 4 && !IsFrameId(Encoding.ASCII.GetString(data, 0, 4)))
        {
            var extSize = major >= 4
                ? SyncSafe(data, 0)
                : (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];

            if (extSize > 0 && extSize + 4 <= data.Length)
            {
                offset = extSize + 4;
            }
        }

        while (offset + 10 <= data.Length)
        {
            var id = Encoding.ASCII.GetString(data, offset, 4);
            if (!IsFrameId(id))
            {
                break;
            }

            var size = major >= 4
                ? SyncSafe(data, offset + 4)
                : (data[offset + 4] << 24) | (data[offset + 5] << 16) | (data[offset + 6] << 8) | data[offset + 7];

            var frameFlags = data[offset + 9];
            offset += 10;

            if (size <= 0 || offset + size > data.Length)
            {
                break;
            }

            if ((frameFlags & 0x0C) != 0)
            {
                // Compressed or encrypted frames are skipped rather than guessed.
                offset += size;
                continue;
            }

            switch (id)
            {
                case "TIT2":
                    title ??= ReadTextFrame(data, offset, size);
                    break;
                case "TPE1":
                    artist ??= ReadTextFrame(data, offset, size);
                    break;
                case "TALB":
                    album ??= ReadTextFrame(data, offset, size);
                    break;
            }

            offset += size;
        }

        return new AudioTags(title, artist, album);
    }

    private static AudioTags ReadId3v1(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < 128)
            {
                return default;
            }

            stream.Seek(-128, SeekOrigin.End);
            var tag = new byte[128];
            if (stream.Read(tag, 0, 128) != 128 || tag[0] != 'T' || tag[1] != 'A' || tag[2] != 'G')
            {
                return default;
            }

            var encoding = Encoding.GetEncoding("ISO-8859-1");
            return new AudioTags(
                encoding.GetString(tag, 3, 30),
                encoding.GetString(tag, 33, 30),
                encoding.GetString(tag, 63, 30));
        }
        catch
        {
            return default;
        }
    }

    private static string ReadTextFrame(byte[] data, int offset, int size)
    {
        if (size < 2)
        {
            return null;
        }

        var encoding = data[offset];
        var start = offset + 1;
        var length = size - 1;

        var text = encoding switch
        {
            0 => Encoding.GetEncoding("ISO-8859-1").GetString(data, start, length),
            1 => Encoding.Unicode.GetString(data, start, length),
            2 => Encoding.BigEndianUnicode.GetString(data, start, length),
            3 => Encoding.UTF8.GetString(data, start, length),
            _ => null
        };

        return text?.Trim('\uFEFF', '\u200B', '\0').Trim();
    }

    private static byte[] Deunsync(byte[] source, int length)
    {
        var result = new List<byte>(length);
        for (var i = 0; i < length; i++)
        {
            result.Add(source[i]);
            if (source[i] == 0xFF && i + 1 < length && source[i + 1] == 0x00)
            {
                i++;
            }
        }

        return result.ToArray();
    }

    private static byte[] Trim(byte[] source, int length)
    {
        if (length == source.Length)
        {
            return source;
        }

        var result = new byte[length];
        Array.Copy(source, result, length);
        return result;
    }

    private static bool IsFrameId(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        foreach (var c in id)
        {
            if (!((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
            {
                return false;
            }
        }

        return true;
    }

    private static int SyncSafe(byte[] data, int offset) =>
        ((data[offset] & 0x7F) << 21)
        | ((data[offset + 1] & 0x7F) << 14)
        | ((data[offset + 2] & 0x7F) << 7)
        | (data[offset + 3] & 0x7F);

    // --------------------------------------------------------------- FLAC ----

    private static AudioTags ReadFlac(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var header = new byte[4];
        if (stream.Read(header, 0, 4) != 4 || header[0] != 'f' || header[1] != 'L' || header[2] != 'a' || header[3] != 'C')
        {
            return default;
        }

        var blockHeader = new byte[4];
        while (stream.Read(blockHeader, 0, 4) == 4)
        {
            var last = (blockHeader[0] & 0x80) != 0;
            var type = blockHeader[0] & 0x7F;
            var length = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];

            if (length < 0 || length > 16 * 1024 * 1024)
            {
                return default;
            }

            if (type == 4)
            {
                var block = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var chunk = stream.Read(block, read, length - read);
                    if (chunk <= 0)
                    {
                        break;
                    }

                    read += chunk;
                }

                return ParseVorbisComment(block, read);
            }

            if (last)
            {
                break;
            }

            stream.Seek(length, SeekOrigin.Current);
        }

        return default;
    }

    private static AudioTags ParseVorbisComment(byte[] data, int length)
    {
        var offset = 0;

        if (!TryReadUInt32(data, length, ref offset, out var vendorLength)
            || vendorLength < 0
            || offset + vendorLength > length)
        {
            return default;
        }

        offset += (int)vendorLength;

        if (!TryReadUInt32(data, length, ref offset, out var count))
        {
            return default;
        }

        string title = null, artist = null, album = null;
        var limit = Math.Min(count, 256);

        for (var i = 0; i < limit; i++)
        {
            if (!TryReadUInt32(data, length, ref offset, out var commentLength)
                || commentLength < 0
                || offset + commentLength > length)
            {
                break;
            }

            var comment = Encoding.UTF8.GetString(data, offset, (int)commentLength);
            offset += (int)commentLength;

            var equals = comment.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var key = comment.Substring(0, equals).Trim().ToUpperInvariant();
            var value = comment.Substring(equals + 1);

            switch (key)
            {
                case "TITLE":
                    title ??= value;
                    break;
                case "ARTIST":
                    artist ??= value;
                    break;
                case "ALBUM":
                    album ??= value;
                    break;
            }
        }

        return new AudioTags(title, artist, album);
    }

    // ---------------------------------------------------------------- M4A ----

    private static AudioTags ReadMp4(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        string title = null, artist = null, album = null;

        WalkMp4(stream, 0, stream.Length, ref title, ref artist, ref album, 0);
        return new AudioTags(title, artist, album);
    }

    private static void WalkMp4(
        FileStream stream,
        long start,
        long end,
        ref string title,
        ref string artist,
        ref string album,
        int depth)
    {
        if (depth > 8)
        {
            return;
        }

        var position = start;
        var header = new byte[8];

        while (position + 8 <= end)
        {
            stream.Position = position;
            if (stream.Read(header, 0, 8) != 8)
            {
                return;
            }

            var size = ((long)header[0] << 24) | ((long)header[1] << 16) | ((long)header[2] << 8) | header[3];
            var type = Encoding.ASCII.GetString(header, 4, 4);
            var headerSize = 8;

            if (size == 1)
            {
                var large = new byte[8];
                if (stream.Read(large, 0, 8) != 8)
                {
                    return;
                }

                size = 0;
                for (var i = 0; i < 8; i++)
                {
                    size = (size << 8) | large[i];
                }

                headerSize = 16;
            }
            else if (size == 0)
            {
                size = end - position;
            }

            if (size < headerSize || position + size > end)
            {
                return;
            }

            var bodyStart = position + headerSize;
            var bodyEnd = position + size;

            switch (type)
            {
                case "moov":
                case "udta":
                case "ilst":
                    WalkMp4(stream, bodyStart, bodyEnd, ref title, ref artist, ref album, depth + 1);
                    break;
                case "meta":
                    // meta is a full atom: skip the 4 byte version/flags.
                    WalkMp4(stream, bodyStart + 4, bodyEnd, ref title, ref artist, ref album, depth + 1);
                    break;
                case "\u00A9nam":
                    title ??= ReadMp4Text(stream, bodyStart, bodyEnd);
                    break;
                case "\u00A9ART":
                    artist ??= ReadMp4Text(stream, bodyStart, bodyEnd);
                    break;
                case "\u00A9alb":
                    album ??= ReadMp4Text(stream, bodyStart, bodyEnd);
                    break;
            }

            position = bodyEnd;
        }
    }

    private static string ReadMp4Text(FileStream stream, long start, long end)
    {
        var position = start;
        var header = new byte[8];

        while (position + 16 <= end)
        {
            stream.Position = position;
            if (stream.Read(header, 0, 8) != 8)
            {
                return null;
            }

            var size = ((long)header[0] << 24) | ((long)header[1] << 16) | ((long)header[2] << 8) | header[3];
            var type = Encoding.ASCII.GetString(header, 4, 4);

            if (size < 16 || position + size > end)
            {
                return null;
            }

            if (type == "data")
            {
                var flags = new byte[4];
                if (stream.Read(flags, 0, 4) != 4)
                {
                    return null;
                }

                // The data type indicator is the low 24 bits of the flags word:
                // 1 = UTF-8, 2 = UTF-16BE.
                var indicator = (flags[1] << 16) | (flags[2] << 8) | flags[3];

                var payloadLength = (int)size - 16;
                if (payloadLength <= 0)
                {
                    return null;
                }

                var buffer = new byte[payloadLength];
                stream.Position = position + 16;
                var read = stream.Read(buffer, 0, payloadLength);
                if (read <= 0)
                {
                    return null;
                }

                var text = indicator == 2
                    ? Encoding.BigEndianUnicode.GetString(buffer, 0, read)
                    : Encoding.UTF8.GetString(buffer, 0, read);

                return text.TrimEnd('\0').Trim();
            }

            position += size;
        }

        return null;
    }

    private static bool TryReadUInt32(byte[] data, int length, ref int offset, out uint value)
    {
        value = 0;
        if (offset + 4 > length)
        {
            return false;
        }

        value = (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
        offset += 4;
        return true;
    }

    // ---------------------------------------------------------------- WAV ----

    private static AudioTags ReadWav(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var header = new byte[12];
        if (stream.Read(header, 0, 12) != 12 || header[0] != 'R' || header[1] != 'I' || header[2] != 'F' || header[3] != 'F')
        {
            return default;
        }

        var chunkHeader = new byte[8];
        string title = null, artist = null, album = null;

        while (stream.Read(chunkHeader, 0, 8) == 8)
        {
            var id = Encoding.ASCII.GetString(chunkHeader, 0, 4);
            var size = chunkHeader[4] | (chunkHeader[5] << 8) | (chunkHeader[6] << 16) | (chunkHeader[7] << 24);

            if (size < 0)
            {
                break;
            }

            if (id == "LIST")
            {
                var list = new byte[size];
                var read = 0;
                while (read < size)
                {
                    var chunk = stream.Read(list, read, size - read);
                    if (chunk <= 0)
                    {
                        break;
                    }

                    read += chunk;
                }

                if (read >= 4 && Encoding.ASCII.GetString(list, 0, 4) == "INFO")
                {
                    ParseRiffInfo(list, read, ref title, ref artist, ref album);
                }

                if (size % 2 == 1)
                {
                    stream.Seek(1, SeekOrigin.Current);
                }

                continue;
            }

            stream.Seek(size + (size % 2), SeekOrigin.Current);
        }

        return new AudioTags(title, artist, album);
    }

    private static void ParseRiffInfo(byte[] data, int length, ref string title, ref string artist, ref string album)
    {
        var offset = 4;
        while (offset + 8 <= length)
        {
            var id = Encoding.ASCII.GetString(data, offset, 4);
            var size = data[offset + 4] | (data[offset + 5] << 8) | (data[offset + 6] << 16) | (data[offset + 7] << 24);
            offset += 8;

            if (size < 0 || offset + size > length)
            {
                return;
            }

            var value = Encoding.GetEncoding("ISO-8859-1").GetString(data, offset, size).TrimEnd('\0').Trim();
            switch (id)
            {
                case "INAM":
                    title ??= value;
                    break;
                case "IART":
                    artist ??= value;
                    break;
                case "IPRD":
                    album ??= value;
                    break;
            }

            offset += size + (size % 2);
        }
    }
}

/// <summary>
/// Turns tags plus a file name into the strings the tape item and the recorder
/// panel show. The id scheme is unaffected: it is always derived from the file
/// name, so re-tagging a file does not change an already purchased tape.
/// </summary>
internal static class TapeNaming
{
    internal static (string Title, string Artist, string Album, string Display, string Description) Resolve(
        string path,
        AudioTags tags)
    {
        var fileName = Path.GetFileName(path);
        var raw = Path.GetFileNameWithoutExtension(path);

        var title = tags.Title;
        var artist = tags.Artist;
        var album = tags.Album;

        if (title == null)
        {
            var fallback = Fallback(raw);
            title = fallback.Title;

            if (artist == null)
            {
                artist = fallback.Artist;
            }
        }

        var display = artist != null ? $"{artist} - {title}" : title;

        var description = album != null
            ? $"{album} ({fileName})"
            : $"Custom audio tape: {fileName}";

        return (title, artist, album, display, description);
    }

    /// <summary>
    /// Name built from the file name alone, the string an untagged file gets.
    /// The recorder stamp holds this name, so the client and the server have to
    /// build it identically or the stamp no longer leads back to the track.
    /// </summary>
    internal static string FileNameDisplay(string path)
    {
        var raw = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var fallback = Fallback(raw);
        return fallback.Artist != null
            ? $"{fallback.Artist} - {fallback.Title}"
            : fallback.Title;
    }

    private static (string Title, string Artist) Fallback(string raw)    {
        var text = raw.Replace('_', ' ').Replace('.', ' ').Trim();

        // "Artist - Title" is the usual naming convention; capture the split so
        // the tape reads like a track instead of one long string.
        var dash = text.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            var left = text.Substring(0, dash).Trim();
            var right = text.Substring(dash + 3).Trim();
            if (left.Length > 0 && right.Length > 0)
            {
                return (TitleCase(right), TitleCase(left));
            }
        }

        text = text.Replace('-', ' ');

        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ");
        }

        return (TitleCase(text.Trim()), null);
    }

    private static string TitleCase(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        // Only reshape names that are entirely lower case; mixed-case file names
        // are usually intentional.
        if (value != value.ToLowerInvariant())
        {
            return value;
        }

        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(value);
    }
}
