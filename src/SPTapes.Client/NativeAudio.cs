using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

using UnityEngine;

namespace SPTapes.Client;

internal sealed class DecodedAudio
{
    public float[] Samples;
    public int Channels;
    public int SampleRate;
    public string Error;
}

/// <summary>
/// Decodes an audio file into interleaved float samples.
///
/// Unity's own file decoder (DownloadHandlerAudioClip) is unusable on this
/// IL2CPP build: its ICall is not registered, so every UnityWebRequestMultimedia
/// call throws. WAV files are parsed in managed code and everything else is
/// decoded with the Windows Media Foundation source reader, which ships with
/// Windows and handles MP3, FLAC, M4A/AAC and WMA.
/// </summary>
internal static class NativeAudio
{
    internal static DecodedAudio Decode(string path)
    {
        var result = new DecodedAudio();

        try
        {
            if (Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
                && WavDecoder.TryDecode(path, result))
            {
                return result;
            }
        }
        catch (Exception ex)
        {
            result.Error = "wav: " + ex.Message;
        }

        try
        {
            MediaFoundation.Decode(path, result);
        }
        catch (Exception ex)
        {
            result.Error = string.IsNullOrEmpty(result.Error)
                ? "media foundation: " + ex.Message
                : result.Error + " / media foundation: " + ex.Message;
        }

        return result;
    }

    /// <summary>PCM RIFF parser. Covers the WAV files a user actually drops in.</summary>
    private static class WavDecoder
    {
        internal static bool TryDecode(string path, DecodedAudio result)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 44
                || Tag(bytes, 0) != "RIFF"
                || Tag(bytes, 8) != "WAVE")
            {
                return false;
            }

            var offset = 12;
            var format = 0;
            var channels = 0;
            var sampleRate = 0;
            var bits = 0;
            var dataOffset = -1;
            var dataLength = 0;

            while (offset + 8 <= bytes.Length)
            {
                var id = Tag(bytes, offset);

                // The size field is unsigned. A large value must end the scan,
                // not wrap the offset and loop forever.
                var size = BitConverter.ToUInt32(bytes, offset + 4);
                var body = offset + 8;

                if (id == "data")
                {
                    // A shortened data chunk still decodes what is in the file.
                    dataOffset = body;
                    dataLength = (int)Math.Min((long)size, bytes.Length - body);
                    break;
                }

                // Any other chunk that claims more bytes than the file has
                // ends the scan.
                if ((long)size > bytes.Length - body)
                {
                    break;
                }

                if (id == "fmt ")
                {
                    if (size < 16)
                    {
                        return false;
                    }

                    format = BitConverter.ToUInt16(bytes, body);
                    channels = BitConverter.ToUInt16(bytes, body + 2);
                    sampleRate = BitConverter.ToInt32(bytes, body + 4);
                    bits = BitConverter.ToUInt16(bytes, body + 14);

                    // WAVE_FORMAT_EXTENSIBLE: the real format is the first two
                    // bytes of the sub-format GUID at the end of the chunk.
                    if (format == 0xFFFE)
                    {
                        if (size < 40)
                        {
                            return false;
                        }

                        format = BitConverter.ToUInt16(bytes, body + 24);
                    }
                }

                var next = (long)body + size + (size & 1);
                if (next >= bytes.Length)
                {
                    break;
                }

                offset = (int)next;
            }

            if (dataOffset < 0 || channels <= 0 || channels > 8 || sampleRate <= 0
                || (format != 1 && format != 3))
            {
                return false;
            }

            var bitsOk = format == 3
                ? (bits == 32 || bits == 64)
                : (bits == 8 || bits == 16 || bits == 24 || bits == 32);
            if (!bitsOk)
            {
                return false;
            }

            var bytesPerSample = bits / 8;
            var frameSize = bytesPerSample * channels;

            // Drop a partial frame so the loop never reads past the data.
            dataLength -= dataLength % frameSize;
            var frameCount = dataLength / frameSize;
            if (frameCount <= 0)
            {
                return false;
            }

            var samples = new float[frameCount * channels];
            var p = dataOffset;

            for (var i = 0; i < samples.Length; i++)
            {
                if (format == 3)
                {
                    samples[i] = bits == 64
                        ? (float)BitConverter.ToDouble(bytes, p)
                        : BitConverter.ToSingle(bytes, p);
                }
                else
                {
                    switch (bits)
                    {
                        case 8:
                            samples[i] = (bytes[p] - 128) / 128f;
                            break;
                        case 16:
                            samples[i] = BitConverter.ToInt16(bytes, p) / 32768f;
                            break;
                        case 24:
                            var v = bytes[p] | (bytes[p + 1] << 8) | (bytes[p + 2] << 16);
                            if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                            samples[i] = v / 8388608f;
                            break;
                        case 32:
                            samples[i] = BitConverter.ToInt32(bytes, p) / 2147483648f;
                            break;
                        default:
                            return false;
                    }
                }

                p += bytesPerSample;
            }

            result.Samples = samples;
            result.Channels = channels;
            result.SampleRate = sampleRate;
            return true;
        }

        private static string Tag(byte[] b, int i) =>
            i + 4 <= b.Length ? System.Text.Encoding.ASCII.GetString(b, i, 4) : string.Empty;
    }

    /// <summary>Minimal IMFSourceReader pipeline that always outputs 16-bit PCM.</summary>
    private static class MediaFoundation
    {
        private const int MfVersion = 0x00020070;

        private const uint FirstAudioStream = 0xFFFFFFFD;
        private const uint AllStreams = 0xFFFFFFFE;

        private const uint SourceReaderError = 0x00000001;
        private const uint SourceReaderEndOfStream = 0x00000002;

        private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
        private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
        private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
        private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
        private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37E48BF5-645E-4C5B-89DE-ADA9E29B696A");
        private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5FAEEAE7-0290-4C31-9E8A-C534F68D9DBA");
        private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("F2DEB57F-40FA-4764-AA33-ED4F2D1FF669");
        private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322DE230-9EEB-43BD-AB7A-FF412251541D");
        private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1AAB75C8-CFEF-451C-AB95-AC034B8E1731");

        internal static void Decode(string path, DecodedAudio result)
        {
            var hr = MFStartup(MfVersion, 0);
            if (hr < 0)
            {
                throw new Exception($"MFStartup failed 0x{hr:X8}");
            }

            IMFSourceReader reader = null;

            try
            {
                reader = Open(path);

                reader.SetStreamSelection(AllStreams, false);
                reader.SetStreamSelection(FirstAudioStream, true);

                var channels = 2;
                var rate = 44100;

                ReadStreamFormat(reader, ref channels, ref rate);

                hr = MFCreateMediaType(out var pcmType);
                if (hr < 0)
                {
                    throw new Exception($"MFCreateMediaType failed 0x{hr:X8}");
                }

                try
                {
                    var majorKey = MF_MT_MAJOR_TYPE;
                    var majorValue = MFMediaType_Audio;
                    pcmType.SetGUID(ref majorKey, ref majorValue);

                    var subKey = MF_MT_SUBTYPE;
                    var subValue = MFAudioFormat_PCM;
                    pcmType.SetGUID(ref subKey, ref subValue);

                    var channelsKey = MF_MT_AUDIO_NUM_CHANNELS;
                    pcmType.SetUINT32(ref channelsKey, (uint)channels);

                    var rateKey = MF_MT_AUDIO_SAMPLES_PER_SECOND;
                    pcmType.SetUINT32(ref rateKey, (uint)rate);

                    var bitsKey = MF_MT_AUDIO_BITS_PER_SAMPLE;
                    pcmType.SetUINT32(ref bitsKey, 16);

                    var alignKey = MF_MT_AUDIO_BLOCK_ALIGNMENT;
                    pcmType.SetUINT32(ref alignKey, (uint)(channels * 2));

                    var bytesKey = MF_MT_AUDIO_AVG_BYTES_PER_SECOND;
                    pcmType.SetUINT32(ref bytesKey, (uint)(rate * channels * 2));

                    hr = reader.SetCurrentMediaType(FirstAudioStream, IntPtr.Zero, pcmType);
                }
                finally
                {
                    Release(pcmType);
                }

                if (hr < 0)
                {
                    throw new Exception($"SetCurrentMediaType(PCM) failed 0x{hr:X8}");
                }

                var bits = 16;
                ReadStreamFormat(reader, ref channels, ref rate, ref bits);

                var samples = new float[1 << 18];
                var count = 0;
                var buffer = new byte[1 << 16];
                var emptyReads = 0;

                while (true)
                {
                    hr = reader.ReadSample(FirstAudioStream, 0, out _, out var flags, out _, out var sample);
                    if (hr < 0)
                    {
                        throw new Exception($"ReadSample failed 0x{hr:X8}");
                    }

                    if ((flags & SourceReaderError) != 0)
                    {
                        throw new Exception("media source reader reported an error");
                    }

                    if (sample == null)
                    {
                        if ((flags & SourceReaderEndOfStream) != 0)
                        {
                            break;
                        }

                        if (++emptyReads > 100)
                        {
                            throw new Exception("decoder stalled without data");
                        }

                        continue;
                    }

                    emptyReads = 0;

                    try
                    {
                        if (sample.ConvertToContiguousBuffer(out var mediaBuffer) >= 0 && mediaBuffer != null)
                        {
                            try
                            {
                                if (mediaBuffer.Lock(out var ptr, out _, out var length) >= 0)
                                {
                                    try
                                    {
                                        if (length > 0)
                                        {
                                            if (buffer.Length < length)
                                            {
                                                buffer = new byte[length];
                                            }

                                            Marshal.Copy(ptr, buffer, 0, (int)length);
                                            AppendPcm(buffer, (int)length, bits, ref samples, ref count);
                                        }
                                    }
                                    finally
                                    {
                                        mediaBuffer.Unlock();
                                    }
                                }
                            }
                            finally
                            {
                                Release(mediaBuffer);
                            }
                        }
                    }
                    finally
                    {
                        Release(sample);
                    }

                    if ((flags & SourceReaderEndOfStream) != 0)
                    {
                        break;
                    }
                }

                if (count == 0)
                {
                    throw new Exception("decoder produced no samples");
                }

                count -= count % channels;

                var final = new float[count];
                Array.Copy(samples, final, count);

                result.Samples = final;
                result.Channels = channels;
                result.SampleRate = rate;
            }
            finally
            {
                Release(reader);
                MFShutdown();
            }
        }

        /// <summary>
        /// Builds the source reader for a file. A plain path is tried first: it
        /// is what the Media Foundation file scheme resolves without escaping,
        /// and the escaped form is what failed on a track whose name is not
        /// ASCII (0x80070002, file not found, for a file that is right there).
        /// The copy is the last resort, for a name the URL layer still cannot
        /// resolve; it is reused across sessions under the temp folder.
        /// </summary>
        private static IMFSourceReader Open(string path)
        {
            IMFSourceReader reader = null;

            var hr = MFCreateSourceReaderFromURL(path, null, out reader);
            if (hr >= 0 && reader != null)
            {
                return reader;
            }

            Release(reader);
            reader = null;

            string uri = null;
            try
            {
                uri = new Uri(path).AbsoluteUri;
            }
            catch
            {
                uri = null;
            }

            if (uri != null)
            {
                var byUri = MFCreateSourceReaderFromURL(uri, null, out reader);
                if (byUri >= 0 && reader != null)
                {
                    Diag.Once($"[SPTapes] opened {Path.GetFileName(path)} through its escaped URL");
                    return reader;
                }

                Release(reader);
                reader = null;
                hr = byUri;
            }

            var copy = AsciiCopy(path);
            if (copy != null)
            {
                var byCopy = MFCreateSourceReaderFromURL(copy, null, out reader);
                if (byCopy >= 0 && reader != null)
                {
                    Diag.Once(
                        $"[SPTapes] opened {Path.GetFileName(path)} from an ASCII copy: {copy}");
                    return reader;
                }

                Release(reader);
                reader = null;
                hr = byCopy;
            }

            throw new Exception($"MFCreateSourceReaderFromURL failed 0x{hr:X8} for '{path}'");
        }

        /// <summary>
        /// Copies the track under a hex name when its own path is not plain
        /// ASCII. Null when the copy could not be made, so the caller reports the
        /// original failure instead of a second one.
        /// </summary>
        private static string AsciiCopy(string path)
        {
            try
            {
                var copy = Path.Combine(
                    Path.Combine(Path.GetTempPath(), "sptapes"),
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        System.Text.Encoding.UTF8.GetBytes(path))).Substring(0, 16).ToLowerInvariant()
                    + Path.GetExtension(path));

                var source = new FileInfo(path);
                var target = new FileInfo(copy);

                if (!target.Exists || target.Length != source.Length)
                {
                    Directory.CreateDirectory(target.DirectoryName);
                    source.CopyTo(copy, true);
                }

                return copy;
            }
            catch
            {
                return null;
            }
        }

        private static void ReadStreamFormat(IMFSourceReader reader, ref int channels, ref int rate, ref int bits)
        {
            IMFMediaType type = null;

            try
            {
                if (reader.GetCurrentMediaType(FirstAudioStream, out type) < 0 || type == null)
                {
                    return;
                }

                if (TryGetU32(type, MF_MT_AUDIO_NUM_CHANNELS, out var c) && c > 0) channels = (int)c;
                if (TryGetU32(type, MF_MT_AUDIO_SAMPLES_PER_SECOND, out var r) && r > 0) rate = (int)r;
                if (TryGetU32(type, MF_MT_AUDIO_BITS_PER_SAMPLE, out var b) && b > 0) bits = (int)b;
            }
            finally
            {
                Release(type);
            }
        }

        private static void ReadStreamFormat(IMFSourceReader reader, ref int channels, ref int rate)
        {
            var bits = 0;
            ReadStreamFormat(reader, ref channels, ref rate, ref bits);
        }

        private static bool TryGetU32(IMFMediaType attributes, Guid key, out uint value)
        {
            var k = key;
            return attributes.GetUINT32(ref k, out value) >= 0;
        }

        private static void AppendPcm(byte[] b, int length, int bits, ref float[] samples, ref int count)
        {
            var bytesPerSample = bits / 8;
            if (bytesPerSample <= 0)
            {
                return;
            }

            var add = length / bytesPerSample;

            if (count + add > samples.Length)
            {
                var grown = samples.Length;
                while (grown < count + add)
                {
                    grown *= 2;
                }

                Array.Resize(ref samples, grown);
            }

            for (var i = 0; i < add; i++)
            {
                var p = i * bytesPerSample;

                switch (bits)
                {
                    case 8:
                        samples[count++] = (b[p] - 128) / 128f;
                        break;
                    case 16:
                        samples[count++] = BitConverter.ToInt16(b, p) / 32768f;
                        break;
                    case 24:
                        var v = b[p] | (b[p + 1] << 8) | (b[p + 2] << 16);
                        if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                        samples[count++] = v / 8388608f;
                        break;
                    case 32:
                        samples[count++] = BitConverter.ToInt32(b, p) / 2147483648f;
                        break;
                    default:
                        return;
                }
            }
        }

        private static void Release(object o)
        {
            if (o == null)
            {
                return;
            }

            try
            {
                Marshal.ReleaseComObject(o);
            }
            catch
            {
                // already released
            }
        }

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFStartup(int version, int flags);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFShutdown();

        [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int MFCreateSourceReaderFromURL(
            string url,
            IMFAttributes attributes,
            out IMFSourceReader reader);

        [DllImport("mfplat.dll", ExactSpelling = true)]
        private static extern int MFCreateMediaType(out IMFMediaType mediaType);

        [ComImport]
        [Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFAttributes
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] int GetItemType(ref Guid key, out int type);
            [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out int result);
            [PreserveSig] int Compare(IMFAttributes theirs, int matchType, out int result);
            [PreserveSig] int GetUINT32(ref Guid key, out uint value);
            [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
            [PreserveSig] int GetDouble(ref Guid key, out double value);
            [PreserveSig] int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] int GetStringLength(ref Guid key, out uint length);
            [PreserveSig] int GetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, IntPtr length);
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
            [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
            [PreserveSig] int GetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] buffer, uint size, IntPtr blobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buffer, out uint size);
            [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr obj);
            [PreserveSig] int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid key);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, uint value);
            [PreserveSig] int SetUINT64(ref Guid key, ulong value);
            [PreserveSig] int SetDouble(ref Guid key, double value);
            [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int SetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] buffer, uint size);
            [PreserveSig] int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object obj);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
            [PreserveSig] int CopyAllItems(IMFAttributes destination);
        }

        // IMFSourceReader derives from IUnknown only. Inheriting IMFAttributes here
        // would shift every slot and the calls would land on the wrong vtable entries.
        [ComImport]
        [Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSourceReader
        {
            [PreserveSig] int GetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] out bool selected);
            [PreserveSig] int SetStreamSelection(uint streamIndex, [MarshalAs(UnmanagedType.Bool)] bool selected);
            [PreserveSig] int GetNativeMediaType(uint streamIndex, uint mediaTypeIndex, out IMFMediaType mediaType);
            [PreserveSig] int GetCurrentMediaType(uint streamIndex, out IMFMediaType mediaType);
            [PreserveSig] int SetCurrentMediaType(uint streamIndex, IntPtr reserved, IMFMediaType mediaType);
            [PreserveSig] int SetCurrentPosition(ref Guid timeFormat, IntPtr position);
            [PreserveSig] int ReadSample(uint streamIndex, uint controlFlags, out uint actualStreamIndex, out uint streamFlags, out long timestamp, out IMFSample sample);
            [PreserveSig] int Flush(uint streamIndex);
            [PreserveSig] int GetServiceForStream(uint streamIndex, ref Guid service, ref Guid riid, out IntPtr obj);
            [PreserveSig] int GetPresentationAttribute(uint streamIndex, ref Guid attribute, IntPtr value);
        }

        // .NET's built-in COM interop computes a method's vtable slot from the
        // methods declared on the interface itself; inherited interface methods
        // are reached through a separately queried pointer. That is fine for
        // calling base methods (SetUINT32 etc.), but calling a *derived* method
        // through a `: IMFAttributes` declaration lands 30 slots early. So every
        // derived interface repeats the inherited block inline.
        [ComImport]
        [Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaType
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] int GetItemType(ref Guid key, out int type);
            [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out int result);
            [PreserveSig] int Compare(IMFAttributes theirs, int matchType, out int result);
            [PreserveSig] int GetUINT32(ref Guid key, out uint value);
            [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
            [PreserveSig] int GetDouble(ref Guid key, out double value);
            [PreserveSig] int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] int GetStringLength(ref Guid key, out uint length);
            [PreserveSig] int GetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, IntPtr length);
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
            [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
            [PreserveSig] int GetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] buffer, uint size, IntPtr blobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buffer, out uint size);
            [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr obj);
            [PreserveSig] int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid key);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, uint value);
            [PreserveSig] int SetUINT64(ref Guid key, ulong value);
            [PreserveSig] int SetDouble(ref Guid key, double value);
            [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int SetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] buffer, uint size);
            [PreserveSig] int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object obj);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
            [PreserveSig] int CopyAllItems(IMFAttributes destination);

            [PreserveSig] int GetMajorType(out Guid majorType);
            [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool compressed);
            [PreserveSig] int IsEqual(IMFMediaType mediaType, out uint flags);
            [PreserveSig] int GetRepresentation(Guid representation, out IntPtr value);
            [PreserveSig] int FreeRepresentation(Guid representation, IntPtr value);
        }

        [ComImport]
        [Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFSample
        {
            [PreserveSig] int GetItem(ref Guid key, IntPtr value);
            [PreserveSig] int GetItemType(ref Guid key, out int type);
            [PreserveSig] int CompareItem(ref Guid key, IntPtr value, out int result);
            [PreserveSig] int Compare(IMFAttributes theirs, int matchType, out int result);
            [PreserveSig] int GetUINT32(ref Guid key, out uint value);
            [PreserveSig] int GetUINT64(ref Guid key, out ulong value);
            [PreserveSig] int GetDouble(ref Guid key, out double value);
            [PreserveSig] int GetGUID(ref Guid key, out Guid value);
            [PreserveSig] int GetStringLength(ref Guid key, out uint length);
            [PreserveSig] int GetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value, uint size, IntPtr length);
            [PreserveSig] int GetAllocatedString(ref Guid key, out IntPtr value, out uint length);
            [PreserveSig] int GetBlobSize(ref Guid key, out uint size);
            [PreserveSig] int GetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] buffer, uint size, IntPtr blobSize);
            [PreserveSig] int GetAllocatedBlob(ref Guid key, out IntPtr buffer, out uint size);
            [PreserveSig] int GetUnknown(ref Guid key, ref Guid riid, out IntPtr obj);
            [PreserveSig] int SetItem(ref Guid key, IntPtr value);
            [PreserveSig] int DeleteItem(ref Guid key);
            [PreserveSig] int DeleteAllItems();
            [PreserveSig] int SetUINT32(ref Guid key, uint value);
            [PreserveSig] int SetUINT64(ref Guid key, ulong value);
            [PreserveSig] int SetDouble(ref Guid key, double value);
            [PreserveSig] int SetGUID(ref Guid key, ref Guid value);
            [PreserveSig] int SetString(ref Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
            [PreserveSig] int SetBlob(ref Guid key, [MarshalAs(UnmanagedType.LPArray)] byte[] buffer, uint size);
            [PreserveSig] int SetUnknown(ref Guid key, [MarshalAs(UnmanagedType.IUnknown)] object obj);
            [PreserveSig] int LockStore();
            [PreserveSig] int UnlockStore();
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
            [PreserveSig] int CopyAllItems(IMFAttributes destination);

            [PreserveSig] int GetSampleFlags(out uint flags);
            [PreserveSig] int SetSampleFlags(uint flags);
            [PreserveSig] int GetSampleTime(out long time);
            [PreserveSig] int SetSampleTime(long time);
            [PreserveSig] int GetSampleDuration(out long duration);
            [PreserveSig] int SetSampleDuration(long duration);
            [PreserveSig] int GetBufferCount(out uint count);
            [PreserveSig] int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);
            [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
            [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
            [PreserveSig] int RemoveBufferByIndex(uint index);
            [PreserveSig] int RemoveAllBuffers();
            [PreserveSig] int GetTotalLength(out uint length);
            [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
        }

        [ComImport]
        [Guid("045FA593-8799-42B8-BC8D-8968C6453507")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMFMediaBuffer
        {
            [PreserveSig] int Lock(out IntPtr buffer, out uint maxLength, out uint currentLength);
            [PreserveSig] int Unlock();
            [PreserveSig] int GetCurrentLength(out uint length);
            [PreserveSig] int SetCurrentLength(uint length);
            [PreserveSig] int GetMaxLength(out uint length);
        }
    }
}
