using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace MyNotch.Services;

/// <summary>
/// H.264 writer for NV12 frames on Media Foundation's sink writer. With <see cref="RecordingEncodeStep.Hardware"/>
/// the sink writer selects a hardware MFT (NVENC, AMF or QuickSync) when one accepts the type; otherwise the
/// Microsoft software H.264 encoder is used. Time stamps and durations are in 100 ns units.
/// </summary>
internal sealed class H264SinkWriter : IDisposable
{
    private const uint H264ProfileHigh = 100;
    private const uint H264LevelFour2 = 42;
    private const uint H264LevelFive1 = 51;
    private const uint H264LevelFive2 = 52;
    private const int EFail = unchecked((int)0x80004005);

    private readonly MfNative.IMFSinkWriter _writer;
    private readonly uint _streamIndex;
    private bool _disposed;

    private H264SinkWriter(MfNative.IMFSinkWriter writer, uint streamIndex)
    {
        _writer = writer;
        _streamIndex = streamIndex;
    }

    public static int TryCreate(string path, RecordingEncodeStep step, out H264SinkWriter? sink)
    {
        sink = null;
        MfNative.IMFAttributes? attributes = null;
        MfNative.IMFSinkWriter? writer = null;
        MfNative.IMFMediaType? outputType = null;
        MfNative.IMFMediaType? inputType = null;
        try
        {
            int hr = MfNative.MFCreateAttributes(out attributes, 2);
            if (hr < 0 || attributes is null)
            {
                return hr < 0 ? hr : EFail;
            }

            Guid hwKey = MfNative.MfReadWriteEnableHardwareTransforms;
            Guid throttleKey = MfNative.MfSinkWriterDisableThrottling;
            attributes.SetUINT32(ref hwKey, step.Hardware ? 1u : 0u);
            attributes.SetUINT32(ref throttleKey, 1u);

            hr = MfNative.MFCreateSinkWriterFromURL(path, 0, attributes, out writer);
            if (hr < 0 || writer is null)
            {
                return hr < 0 ? hr : EFail;
            }

            hr = MfNative.MFCreateMediaType(out outputType);
            if (hr < 0 || outputType is null)
            {
                return hr < 0 ? hr : EFail;
            }

            var outputAttributes = (MfNative.IMFAttributes)outputType;
            ConfigureVideoType(outputAttributes, MfNative.MfVideoFormatH264, step);
            Guid bitrateKey = MfNative.MfMtAvgBitrate;
            Guid profileKey = MfNative.MfMtMpeg2Profile;
            Guid levelKey = MfNative.MfMtMpeg2Level;
            outputAttributes.SetUINT32(ref bitrateKey, (uint)Math.Min(step.Bitrate, uint.MaxValue));
            outputAttributes.SetUINT32(ref profileKey, H264ProfileHigh);
            outputAttributes.SetUINT32(ref levelKey, SelectH264Level(step));

            hr = writer.AddStream(outputType, out uint streamIndex);
            if (hr < 0)
            {
                return hr;
            }

            hr = MfNative.MFCreateMediaType(out inputType);
            if (hr < 0 || inputType is null)
            {
                return hr < 0 ? hr : EFail;
            }

            ConfigureVideoType((MfNative.IMFAttributes)inputType, MfNative.MfVideoFormatNv12, step);
            hr = writer.SetInputMediaType(streamIndex, inputType, 0);
            if (hr < 0)
            {
                return hr;
            }

            hr = writer.BeginWriting();
            if (hr < 0)
            {
                return hr;
            }

            sink = new H264SinkWriter(writer, streamIndex);
            writer = null;
            return 0;
        }
        finally
        {
            if (inputType is not null) Marshal.ReleaseComObject(inputType);
            if (outputType is not null) Marshal.ReleaseComObject(outputType);
            if (writer is not null) Marshal.ReleaseComObject(writer);
            if (attributes is not null) Marshal.ReleaseComObject(attributes);
        }
    }

    private static uint SelectH264Level(RecordingEncodeStep step)
    {
        if (step.Width <= 1920 && step.Height <= 1080 && step.Fps <= 60)
        {
            return H264LevelFour2;
        }

        long macroblocksPerSec = (long)((step.Width + 15) / 16) * ((step.Height + 15) / 16) * step.Fps;
        return macroblocksPerSec <= 983_040 ? H264LevelFive1 : H264LevelFive2;
    }

    private static void ConfigureVideoType(MfNative.IMFAttributes attributes, Guid subtype, RecordingEncodeStep step)
    {
        Guid majorKey = MfNative.MfMtMajorType;
        Guid videoGuid = MfNative.MfMediaTypeVideo;
        Guid subKey = MfNative.MfMtSubtype;
        Guid subValue = subtype;
        Guid sizeKey = MfNative.MfMtFrameSize;
        Guid rateKey = MfNative.MfMtFrameRate;
        Guid parKey = MfNative.MfMtPixelAspectRatio;
        Guid interlaceKey = MfNative.MfMtInterlaceMode;
        Guid matrixKey = MfNative.MfMtYuvMatrix;
        Guid rangeKey = MfNative.MfMtVideoNominalRange;
        Guid primariesKey = MfNative.MfMtVideoPrimaries;
        Guid transferKey = MfNative.MfMtTransferFunction;
        ulong frameSize = ((ulong)(uint)step.Width << 32) | (uint)step.Height;
        ulong frameRate = ((ulong)(uint)step.Fps << 32) | 1u;
        ulong aspect = (1UL << 32) | 1u;

        attributes.SetGUID(ref majorKey, ref videoGuid);
        attributes.SetGUID(ref subKey, ref subValue);
        attributes.SetUINT64(ref sizeKey, frameSize);
        attributes.SetUINT64(ref rateKey, frameRate);
        attributes.SetUINT64(ref parKey, aspect);
        attributes.SetUINT32(ref interlaceKey, 2u); // MFVideoInterlace_Progressive
        attributes.SetUINT32(ref matrixKey, 1u); // MFVideoTransferMatrix_BT709
        attributes.SetUINT32(ref rangeKey, 2u); // MFNominalRange_16_235
        attributes.SetUINT32(ref primariesKey, 2u); // MFVideoPrimaries_BT709
        attributes.SetUINT32(ref transferKey, 5u); // MFVideoTransFunc_709
    }

    /// <summary>Writes one NV12 buffer as a sample. Returns an HRESULT; the caller keeps ownership of <paramref name="buffer"/>.</summary>
    public int WriteFrame(MfNative.IMFMediaBuffer buffer, long timeHns, long durationHns)
    {
        if (_disposed)
        {
            return EFail;
        }

        int hr = MfNative.MFCreateSample(out MfNative.IMFSample? sample);
        if (hr < 0 || sample is null)
        {
            return hr < 0 ? hr : EFail;
        }

        try
        {
            hr = sample.AddBuffer(buffer);
            if (hr < 0)
            {
                return hr;
            }

            sample.SetSampleTime(timeHns);
            sample.SetSampleDuration(durationHns);
            return _writer.WriteSample(_streamIndex, sample);
        }
        finally
        {
            Marshal.ReleaseComObject(sample);
        }
    }

    /// <summary>Flushes the encoder and writes the MP4 index so the file is playable. Call once, after the last frame.</summary>
    public int FinishWriting() => _disposed ? EFail : _writer.Finalize();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Marshal.ReleaseComObject(_writer);
    }
}

/// <summary>
/// Injects a standards-compliant ISO/IEC 14496-12 <c>colr</c> (<c>nclx</c>) BT.709 limited-range atom into
/// <c>moov/trak/mdia/minf/stbl/stsd/avc1</c> after <see cref="H264SinkWriter.FinishWriting"/>, because Windows
/// Media Foundation's MP4 sink does not emit <c>colr</c> atoms from <c>IMFMediaType</c> attributes.
/// </summary>
internal static class Mp4ColorMetadata
{
    private const uint FourCcMdat = 0x6D646174; // mdat
    private const uint FourCcMoov = 0x6D6F6F76; // moov
    private const uint FourCcTrak = 0x7472616B; // trak
    private const uint FourCcMdia = 0x6D646961; // mdia
    private const uint FourCcMinf = 0x6D696E66; // minf
    private const uint FourCcStbl = 0x7374626C; // stbl
    private const uint FourCcStsd = 0x73747364; // stsd
    private const uint FourCcAvc1 = 0x61766331; // avc1
    private const uint FourCcColr = 0x636F6C72; // colr
    private const int MaxMoovBytes = 32 * 1024 * 1024;
    private const int VisualSampleEntryFixedBytes = 78;

    private readonly record struct BoxRef(int Offset, long Size, int HeaderSize);

    public static bool TryInjectBt709Limited(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            long fileLen = stream.Length;
            if (fileLen < 16)
            {
                return false;
            }

            long mdatPos = -1;
            long moovPos = -1;
            long moovSize = 0;
            Span<byte> hdr = stackalloc byte[16];
            long pos = 0;
            while (pos + 8 <= fileLen)
            {
                stream.Position = pos;
                if (stream.Read(hdr[..8]) != 8)
                {
                    break;
                }

                uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
                uint type = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..8]);
                int hdrSize = 8;
                long size = size32;
                if (size32 == 1)
                {
                    if (pos + 16 > fileLen || stream.Read(hdr[8..16]) != 8)
                    {
                        break;
                    }

                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr[8..16]);
                    hdrSize = 16;
                }
                else if (size32 == 0)
                {
                    size = fileLen - pos;
                }

                if (size < hdrSize || pos + size > fileLen)
                {
                    break;
                }

                if (type == FourCcMdat && mdatPos < 0)
                {
                    mdatPos = pos;
                }
                else if (type == FourCcMoov)
                {
                    moovPos = pos;
                    moovSize = size;
                }

                pos += size;
            }

            // Only patch when moov sits after mdat so stco/co64 chunk offsets remain untouched.
            if (moovPos < 0 || mdatPos < 0 || moovPos <= mdatPos || moovSize <= 8 || moovSize > MaxMoovBytes)
            {
                return false;
            }

            long tailLen = fileLen - moovPos;
            if (tailLen > MaxMoovBytes)
            {
                return false;
            }

            byte[] tail = new byte[(int)tailLen];
            stream.Position = moovPos;
            stream.ReadExactly(tail);

            var ancestors = new List<BoxRef>(7);
            if (!FindAvc1Path(tail, 0, (int)moovSize, ancestors) || ancestors.Count != 7)
            {
                return false;
            }

            BoxRef avc1 = ancestors[^1];
            int avc1ChildrenStart = avc1.Offset + avc1.HeaderSize + VisualSampleEntryFixedBytes;
            int avc1End = avc1.Offset + (int)avc1.Size;
            if (avc1ChildrenStart > avc1End || HasChildBox(tail, avc1ChildrenStart, avc1End, FourCcColr))
            {
                return true;
            }

            ReadOnlySpan<byte> colrBox =
            [
                0x00, 0x00, 0x00, 0x13,
                (byte)'c', (byte)'o', (byte)'l', (byte)'r',
                (byte)'n', (byte)'c', (byte)'l', (byte)'x',
                0x00, 0x01,
                0x00, 0x01,
                0x00, 0x01,
                0x00
            ];

            foreach (BoxRef box in ancestors)
            {
                if (box.HeaderSize == 8 && box.Size + colrBox.Length > uint.MaxValue)
                {
                    return false;
                }
            }

            byte[] updated = new byte[tail.Length + colrBox.Length];
            Buffer.BlockCopy(tail, 0, updated, 0, avc1End);
            colrBox.CopyTo(updated.AsSpan(avc1End));
            Buffer.BlockCopy(tail, avc1End, updated, avc1End + colrBox.Length, tail.Length - avc1End);

            foreach (BoxRef box in ancestors)
            {
                long newSize = box.Size + colrBox.Length;
                if (box.HeaderSize == 8)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(updated.AsSpan(box.Offset, 4), (uint)newSize);
                }
                else
                {
                    BinaryPrimitives.WriteUInt64BigEndian(updated.AsSpan(box.Offset + 8, 8), (ulong)newSize);
                }
            }

            stream.Position = moovPos;
            stream.Write(updated, 0, updated.Length);
            stream.Flush();
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("Screen recording color metadata", ex);
            return false;
        }
    }

    private static bool FindAvc1Path(ReadOnlySpan<byte> buf, int moovStart, int moovEnd, List<BoxRef> ancestors)
    {
        if (!TryReadBox(buf, moovStart, moovEnd, out BoxRef moov, out uint moovType) || moovType != FourCcMoov)
        {
            return false;
        }

        ancestors.Add(moov);
        int trakPos = moov.Offset + moov.HeaderSize;
        while (TryReadBox(buf, trakPos, moovEnd, out BoxRef trak, out uint trakType))
        {
            int trakEnd = trak.Offset + (int)trak.Size;
            if (trakType == FourCcTrak)
            {
                int savedCount = ancestors.Count;
                ancestors.Add(trak);
                if (FindChild(buf, trak.Offset + trak.HeaderSize, trakEnd, FourCcMdia, out BoxRef mdia))
                {
                    ancestors.Add(mdia);
                    int mdiaEnd = mdia.Offset + (int)mdia.Size;
                    if (FindChild(buf, mdia.Offset + mdia.HeaderSize, mdiaEnd, FourCcMinf, out BoxRef minf))
                    {
                        ancestors.Add(minf);
                        int minfEnd = minf.Offset + (int)minf.Size;
                        if (FindChild(buf, minf.Offset + minf.HeaderSize, minfEnd, FourCcStbl, out BoxRef stbl))
                        {
                            ancestors.Add(stbl);
                            int stblEnd = stbl.Offset + (int)stbl.Size;
                            if (FindChild(buf, stbl.Offset + stbl.HeaderSize, stblEnd, FourCcStsd, out BoxRef stsd))
                            {
                                ancestors.Add(stsd);
                                int stsdEnd = stsd.Offset + (int)stsd.Size;
                                int entriesStart = stsd.Offset + stsd.HeaderSize + 8;
                                if (entriesStart < stsdEnd && FindChild(buf, entriesStart, stsdEnd, FourCcAvc1, out BoxRef avc1))
                                {
                                    ancestors.Add(avc1);
                                    return true;
                                }
                            }
                        }
                    }
                }

                ancestors.RemoveRange(savedCount, ancestors.Count - savedCount);
            }

            trakPos = trakEnd;
        }

        return false;
    }

    private static bool FindChild(ReadOnlySpan<byte> buf, int start, int end, uint targetType, out BoxRef found)
    {
        int pos = start;
        while (TryReadBox(buf, pos, end, out BoxRef box, out uint type))
        {
            if (type == targetType)
            {
                found = box;
                return true;
            }

            pos = box.Offset + (int)box.Size;
        }

        found = default;
        return false;
    }

    private static bool HasChildBox(ReadOnlySpan<byte> buf, int start, int end, uint targetType) =>
        FindChild(buf, start, end, targetType, out _);

    private static bool TryReadBox(ReadOnlySpan<byte> buf, int pos, int end, out BoxRef box, out uint type)
    {
        box = default;
        type = 0;
        if (pos < 0 || pos + 8 > end)
        {
            return false;
        }

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos, 4));
        type = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(pos + 4, 4));
        int hdrSize = 8;
        long size = size32;
        if (size32 == 1)
        {
            if (pos + 16 > end)
            {
                return false;
            }

            size = (long)BinaryPrimitives.ReadUInt64BigEndian(buf.Slice(pos + 8, 8));
            hdrSize = 16;
        }
        else if (size32 == 0)
        {
            size = end - pos;
        }

        if (size < hdrSize || pos + size > end)
        {
            return false;
        }

        box = new BoxRef(pos, size, hdrSize);
        return true;
    }
}

internal static class MfNative
{
    internal static readonly Guid MfReadWriteEnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    internal static readonly Guid MfSinkWriterDisableThrottling = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");
    internal static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    internal static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    internal static readonly Guid MfMtAvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    internal static readonly Guid MfMtInterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    internal static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    internal static readonly Guid MfMtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    internal static readonly Guid MfMtPixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    internal static readonly Guid MfMtMpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    internal static readonly Guid MfMtMpeg2Level = new("96f66574-11c5-4015-8666-bff516436da7");
    internal static readonly Guid MfMtYuvMatrix = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    internal static readonly Guid MfMtVideoNominalRange = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    internal static readonly Guid MfMtVideoPrimaries = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    internal static readonly Guid MfMtTransferFunction = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    internal static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    internal static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    internal static readonly Guid MfVideoFormatNv12 = new("3231564E-0000-0010-8000-00AA00389B71");

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, nint Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out nint ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFMediaType { }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out nint ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSample
    {
        [PreserveSig] int GetItem(ref Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, nint Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out nint ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, nint pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, nint pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(int dwStreamIndex, nint pvContext);
        [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int Finalize();
    }

    [DllImport("mfplat.dll")] internal static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] internal static extern int MFShutdown();
    [DllImport("mfplat.dll")] internal static extern int MFCreateAttributes(out IMFAttributes? ppMFAttributes, uint cInitialSize);
    [DllImport("mfplat.dll")] internal static extern int MFCreateMediaType(out IMFMediaType? ppMFType);
    [DllImport("mfplat.dll")] internal static extern int MFCreateSample(out IMFSample? ppIMFSample);
    [DllImport("mfplat.dll")] internal static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer? ppBuffer);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] internal static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, nint pByteStream, IMFAttributes? pAttributes, out IMFSinkWriter? ppSinkWriter);
}
