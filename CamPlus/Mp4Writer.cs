using System.Runtime.InteropServices;

namespace CamPlus;

/// <summary>
/// Writes H.264 + AAC .mp4 files with the encoders built into Windows (Media Foundation sink writer),
/// so saving a video needs nothing extra installed. Feed top-down BGRA frames and 48 kHz stereo audio.
/// </summary>
public sealed unsafe class Mp4Writer : IDisposable
{
    readonly IMFSinkWriter _w;
    readonly int _vs, _as, _width, _height;
    readonly long _frameDur;            // 100 ns units
    long _frames, _samples;
    bool _done;

    public Mp4Writer(string path, int width, int height, int fpsN, int fpsD, int videoKbps = 8000, int sampleRate = 48000)
    {
        _width = width; _height = height;
        _frameDur = (long)Math.Round(10_000_000.0 * fpsD / fpsN);
        Check(MFStartup(0x00020070, 0));
        if (File.Exists(path)) File.Delete(path);
        Check(MFCreateAttributes(out var attr, 2));
        attr.SetUINT32(G.ReadWriteEnableHardwareTransforms, 1);
        Check(MFCreateSinkWriterFromURL(path, IntPtr.Zero, attr, out _w));

        // video: H.264 High, progressive, square pixels
        var vOut = MediaType();
        vOut.SetGUID(G.MajorType, G.Video); vOut.SetGUID(G.SubType, G.H264);
        vOut.SetUINT32(G.AvgBitrate, videoKbps * 1000); vOut.SetUINT32(G.InterlaceMode, 2);
        vOut.SetUINT32(G.Mpeg2Profile, 100);
        vOut.SetUINT64(G.FrameSize, Pack(width, height)); vOut.SetUINT64(G.FrameRate, Pack(fpsN, fpsD)); vOut.SetUINT64(G.PixelAspect, Pack(1, 1));
        Check(_w.AddStream(vOut, out _vs));
        var vIn = MediaType();
        vIn.SetGUID(G.MajorType, G.Video); vIn.SetGUID(G.SubType, G.Rgb32);
        vIn.SetUINT32(G.InterlaceMode, 2);
        vIn.SetUINT64(G.FrameSize, Pack(width, height)); vIn.SetUINT64(G.FrameRate, Pack(fpsN, fpsD)); vIn.SetUINT64(G.PixelAspect, Pack(1, 1));
        vIn.SetUINT32(G.DefaultStride, width * 4);                 // positive stride = top-down rows
        Check(_w.SetInputMediaType(_vs, vIn, null));

        // audio: AAC-LC 192 kbps from 16-bit stereo PCM
        var aOut = MediaType();
        aOut.SetGUID(G.MajorType, G.Audio); aOut.SetGUID(G.SubType, G.Aac);
        aOut.SetUINT32(G.AudioBits, 16); aOut.SetUINT32(G.AudioRate, sampleRate); aOut.SetUINT32(G.AudioChannels, 2);
        aOut.SetUINT32(G.AudioAvgBytes, 24000); aOut.SetUINT32(G.AacPayload, 0);
        Check(_w.AddStream(aOut, out _as));
        var aIn = MediaType();
        aIn.SetGUID(G.MajorType, G.Audio); aIn.SetGUID(G.SubType, G.Pcm);
        aIn.SetUINT32(G.AudioBits, 16); aIn.SetUINT32(G.AudioRate, sampleRate); aIn.SetUINT32(G.AudioChannels, 2);
        aIn.SetUINT32(G.AudioBlockAlign, 4); aIn.SetUINT32(G.AudioAvgBytes, sampleRate * 4);
        Check(_w.SetInputMediaType(_as, aIn, null));
        Check(_w.BeginWriting());
        _rate = sampleRate;
    }
    readonly int _rate;

    /// <summary>One top-down BGRA frame (stride = width*4).</summary>
    public void WriteFrame(byte[] bgra)
    {
        int len = _width * _height * 4;
        Check(MFCreateMemoryBuffer(len, out var buf));
        Check(buf.Lock(out var p, out _, out _));
        Marshal.Copy(bgra, 0, p, len);
        buf.Unlock(); buf.SetCurrentLength(len);
        Check(MFCreateSample(out var s));
        s.AddBuffer(buf);
        s.SetSampleTime(_frames * _frameDur); s.SetSampleDuration(_frameDur);
        Check(_w.WriteSample(_vs, s));
        _frames++;
        Marshal.ReleaseComObject(s); Marshal.ReleaseComObject(buf);
    }

    /// <summary>Interleaved stereo 16-bit PCM (count = sample frames).</summary>
    public void WriteAudio(short[] interleaved, int offset, int frames)
    {
        int len = frames * 4;
        Check(MFCreateMemoryBuffer(len, out var buf));
        Check(buf.Lock(out var p, out _, out _));
        Marshal.Copy(interleaved, offset * 2, p, frames * 2);
        buf.Unlock(); buf.SetCurrentLength(len);
        Check(MFCreateSample(out var s));
        s.AddBuffer(buf);
        s.SetSampleTime(_samples * 10_000_000L / _rate); s.SetSampleDuration(frames * 10_000_000L / _rate);
        Check(_w.WriteSample(_as, s));
        _samples += frames;
        Marshal.ReleaseComObject(s); Marshal.ReleaseComObject(buf);
    }

    public double VideoSeconds => _frames * _frameDur / 1e7;
    public double AudioSeconds => _samples / (double)_rate;

    public void Finish()
    {
        if (_done) return;
        _done = true;
        Check(_w.Finalize_());
    }

    public void Dispose()
    {
        try { Finish(); } catch { }
        Marshal.ReleaseComObject(_w);
        MFShutdown();
    }

    static IMFAttributes MediaType() { Check(MFCreateMediaType(out var t)); return t; }
    static long Pack(int hi, int lo) => ((long)hi << 32) | (uint)lo;
    static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    // ------------------------------------------------------------ interop
    static class G
    {
        public static Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f"), SubType = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
        public static Guid AvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e"), InterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
        public static Guid FrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d"), FrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
        public static Guid PixelAspect = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6"), DefaultStride = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
        public static Guid Mpeg2Profile = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
        public static Guid Video = new("73646976-0000-0010-8000-00AA00389B71"), Audio = new("73647561-0000-0010-8000-00AA00389B71");
        public static Guid H264 = new("34363248-0000-0010-8000-00AA00389B71"), Rgb32 = new("00000016-0000-0010-8000-00AA00389B71");
        public static Guid Aac = new("00001610-0000-0010-8000-00AA00389B71"), Pcm = new("00000001-0000-0010-8000-00AA00389B71");
        public static Guid AudioChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a"), AudioRate = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
        public static Guid AudioBits = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669"), AudioAvgBytes = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
        public static Guid AudioBlockAlign = new("322de230-9eeb-43bd-ab7a-ff412251541d"), AacPayload = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
        public static Guid ReadWriteEnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    }

    [DllImport("mfplat.dll")] static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateAttributes(out IMFAttributes attr, int size);
    [DllImport("mfplat.dll")] static extern int MFCreateMediaType(out IMFAttributes type);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(int max, out IMFMediaBuffer buf);
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out IMFSample sample);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] static extern int MFCreateSinkWriterFromURL(string url, IntPtr byteStream, IMFAttributes attr, out IMFSinkWriter writer);

    // IMFAttributes: only the setters are used; the rest are placeholders that keep the vtable order.
    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFAttributes
    {
        void _GetItem(); void _GetItemType(); void _CompareItem(); void _Compare(); void _GetUINT32(); void _GetUINT64(); void _GetDouble();
        void _GetGUID(); void _GetStringLength(); void _GetString(); void _GetAllocatedString(); void _GetBlobSize(); void _GetBlob();
        void _GetAllocatedBlob(); void _GetUnknown(); void _SetItem(); void _DeleteItem(); void _DeleteAllItems();
        [PreserveSig] int SetUINT32([In] in Guid key, int value);
        [PreserveSig] int SetUINT64([In] in Guid key, long value);
        void _SetDouble();
        [PreserveSig] int SetGUID([In] in Guid key, [In] in Guid value);
        void _SetString(); void _SetBlob(); void _SetUnknown(); void _LockStore(); void _UnlockStore(); void _GetCount(); void _GetItemByIndex(); void _CopyAllItems();
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSample
    {
        void _GetItem(); void _GetItemType(); void _CompareItem(); void _Compare(); void _GetUINT32(); void _GetUINT64(); void _GetDouble();
        void _GetGUID(); void _GetStringLength(); void _GetString(); void _GetAllocatedString(); void _GetBlobSize(); void _GetBlob();
        void _GetAllocatedBlob(); void _GetUnknown(); void _SetItem(); void _DeleteItem(); void _DeleteAllItems(); void _SetUINT32(); void _SetUINT64();
        void _SetDouble(); void _SetGUID(); void _SetString(); void _SetBlob(); void _SetUnknown(); void _LockStore(); void _UnlockStore(); void _GetCount();
        void _GetItemByIndex(); void _CopyAllItems();
        void _GetSampleFlags(); void _SetSampleFlags(); void _GetSampleTime();
        [PreserveSig] int SetSampleTime(long time);
        void _GetSampleDuration();
        [PreserveSig] int SetSampleDuration(long duration);
        void _GetBufferCount(); void _GetBufferByIndex(); void _ConvertToContiguousBuffer();
        [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
    }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr buffer, out int maxLength, out int currentLength);
        [PreserveSig] int Unlock();
        void _GetCurrentLength();
        [PreserveSig] int SetCurrentLength(int length);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFAttributes targetType, out int streamIndex);
        [PreserveSig] int SetInputMediaType(int streamIndex, IMFAttributes inputType, IMFAttributes? encodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(int streamIndex, IMFSample sample);
        void _SendStreamTick(); void _PlaceMarker(); void _NotifyEndOfSegment(); void _Flush();
        [PreserveSig] int Finalize_();
    }
}
