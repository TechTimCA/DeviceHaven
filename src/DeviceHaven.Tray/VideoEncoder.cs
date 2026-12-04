using System.Diagnostics;
using System.Runtime.InteropServices;
using DeviceHaven.Shared;

namespace DeviceHaven.Tray;

/// <summary>
/// H.264 for the remote screen, made by Media Foundation (part of Windows, nothing to install): the PC's graphics
/// card when it has an encoder Windows can use, otherwise Microsoft's own encoder on the processor. Low-latency
/// settings, no B-frames, one picture out for every picture in. Every call is checked; anything unexpected throws
/// <see cref="VideoUnavailableException"/>, and the caller goes back to pictures (JPEG and exact pixels).
/// COM is called through its function tables, as the rest of the tray does, so it stays Native AOT friendly.
/// </summary>
internal sealed unsafe partial class H264Encoder : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public bool Hardware { get; }
    public string Name { get; }
    public uint Bitrate { get; private set; }

    private nint _activate, _transform, _codecApi, _events, _outputType;
    private readonly uint _inId, _outId;
    private readonly bool _async;
    private readonly bool _providesSamples;
    private readonly uint _outputBytes;
    private int _needInput;
    private readonly long _start = Stopwatch.GetTimestamp();
    private byte[]? _sequenceHeader;

    private H264Encoder(nint activate, nint transform, int width, int height, bool hardware, string name, uint bitrate)
    {
        (_activate, _transform, Width, Height, Hardware, Name, Bitrate) = (activate, transform, width, height, hardware, name, bitrate);
        try
        {
            Check(Unknown.QueryInterface(transform, IID_ICodecAPI, out _codecApi), "ICodecAPI", optional: true);

            // Asynchronous (graphics card) encoders have to be unlocked first, and are driven by their events.
            nint attributes = 0;
            if (Transform.GetAttributes(transform, &attributes) >= 0 && attributes != 0)
            {
                uint isAsync = 0;
                _async = Attributes.GetUInt32(attributes, MF_TRANSFORM_ASYNC, &isAsync) >= 0 && isAsync != 0;
                if (_async) Check(Attributes.SetUInt32(attributes, MF_TRANSFORM_ASYNC_UNLOCK, 1), "unlock");
                Attributes.SetUInt32(attributes, MF_LOW_LATENCY, 1);
                Unknown.Release(attributes);
            }
            if (_async) Check(Unknown.QueryInterface(transform, IID_IMFMediaEventGenerator, out _events), "events");

            uint inId = 0, outId = 0;
            if (Transform.GetStreamIDs(transform, 1, &inId, 1, &outId) < 0) (inId, outId) = (0, 0);
            (_inId, _outId) = (inId, outId);

            // Settings before the formats: some encoders only read them then.
            SetCodec(CODECAPI_AVLowLatencyMode, true);
            SetCodec(CODECAPI_AVEncCommonRateControlMode, 0u /* CBR */);
            SetCodec(CODECAPI_AVEncCommonMeanBitRate, bitrate);
            SetCodec(CODECAPI_AVEncMPVDefaultBPictureCount, 0u);
            SetCodec(CODECAPI_AVEncMPVGOPSize, 900u);
            SetCodec(CODECAPI_AVEncCommonQualityVsSpeed, 30u);

            _outputType = VideoType(MFVideoFormat_H264, width, height);
            Check(Attributes.SetUInt32(_outputType, MF_MT_AVG_BITRATE, bitrate), "bitrate");
            Check(Attributes.SetUInt32(_outputType, MF_MT_MPEG2_PROFILE, 77 /* Main */), "profile");
            Check(Transform.SetOutputType(transform, _outId, _outputType, 0), "output format");

            var input = VideoType(MFVideoFormat_NV12, width, height);
            try
            {
                Check(Attributes.SetUInt32(input, MF_MT_DEFAULT_STRIDE, (uint)width), "stride");
                Check(Transform.SetInputType(transform, _inId, input, 0), "input format");
            }
            finally { Unknown.Release(input); }

            MFT_OUTPUT_STREAM_INFO info;
            Check(Transform.GetOutputStreamInfo(transform, _outId, &info), "output info");
            _providesSamples = (info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            _outputBytes = Math.Max(info.cbSize, (uint)(width * height * 2));

            Check(Transform.ProcessMessage(transform, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0), "begin streaming");
            Check(Transform.ProcessMessage(transform, MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0), "start of stream");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// The best encoder for a picture of this size (even numbers): the graphics card's, then Microsoft's.
    /// Null when this Windows has none (some Windows Server installs, N editions without the media pack).
    /// </summary>
    public static H264Encoder? TryCreate(int width, int height, bool allowHardware, out string detail)
    {
        detail = "";
        if (width <= 0 || height <= 0 || (width & 1) != 0 || (height & 1) != 0 || width > RemoteVideo.MaxWidth || height > RemoteVideo.MaxHeight)
        {
            detail = $"unsupported size {width}x{height}";
            return null;
        }
        if (!Started.Value)
        {
            detail = "Media Foundation isn't available";
            return null;
        }
        // COM on this thread (the capture thread of each session); "already initialised" is fine.
        CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
        var bitrate = DefaultBitrate(width, height);
        var tried = new List<string>();
        foreach (var hardware in allowHardware ? new[] { true, false } : [false])
        {
            var found = Find(hardware);
            for (var i = 0; i < found.Count; i++)
            {
                var (activate, name) = found[i];
                nint transform = 0;
                try
                {
                    var iid = IID_IMFTransform;
                    if (Activate.ActivateObject(activate, &iid, &transform) < 0 || transform == 0)
                    {
                        tried.Add($"{name}: couldn't start");
                        Activate.Shutdown(activate);
                        Unknown.Release(activate);
                        continue;
                    }
                    var encoder = new H264Encoder(activate, transform, width, height, hardware, name, bitrate);
                    for (var rest = i + 1; rest < found.Count; rest++) Unknown.Release(found[rest].Activate);
                    detail = name;
                    return encoder;
                }
                catch (VideoUnavailableException ex)
                {
                    // The constructor released the transform and activation.
                    tried.Add($"{name}: {ex.Message}");
                }
            }
        }
        detail = tried.Count == 0 ? "no H.264 encoder on this PC" : string.Join("; ", tried);
        return null;
    }

    /// <summary>A starting bit rate for this size: about 0.1 bit per pixel at 30 pictures a second (6 Mbit/s for 1080p).</summary>
    public static uint DefaultBitrate(int width, int height) => (uint)Math.Clamp((long)width * height * 3, 1_000_000L, 20_000_000L);

    /// <summary>
    /// Encodes one NV12 picture and returns its H.264 (Annex B, with SPS and PPS before key frames), or throws.
    /// <paramref name="key"/> asks for a key frame; <paramref name="isKey"/> says whether it is one.
    /// </summary>
    public byte[] Encode(ReadOnlySpan<byte> nv12, bool key, out bool isKey)
    {
        if (_transform == 0) throw new VideoUnavailableException("closed");
        if (key) SetCodec(CODECAPI_AVEncVideoForceKeyFrame, 1u);
        var time = (Stopwatch.GetTimestamp() - _start) * 10_000_000 / Stopwatch.Frequency;

        nint buffer = 0, sample = 0;
        try
        {
            Check(MFCreateMemoryBuffer((uint)nv12.Length, out buffer), "buffer");
            byte* p;
            uint max, current;
            Check(Buffer.Lock(buffer, &p, &max, &current), "lock");
            nv12.CopyTo(new Span<byte>(p, nv12.Length));
            Buffer.Unlock(buffer);
            Check(Buffer.SetCurrentLength(buffer, (uint)nv12.Length), "length");
            Check(MFCreateSample(out sample), "sample");
            Check(Sample.AddBuffer(sample, buffer), "add buffer");
            Check(Sample.SetSampleTime(sample, time), "time");
            Check(Sample.SetSampleDuration(sample, 333_333), "duration");

            var output = new List<byte[]>();
            if (_async)
            {
                Pump(output, () => _needInput > 0, "the encoder didn't ask for a picture");
                _needInput--;
                Check(Transform.ProcessInput(_transform, _inId, sample, 0), "input");
                // Some encoders hand SPS and PPS over on their own first: wait for the picture itself.
                Pump(output, () => HasPicture(output), "the encoder didn't give the picture back in time");
            }
            else
            {
                Check(Transform.ProcessInput(_transform, _inId, sample, 0), "input");
                Drain(output);
                if (!HasPicture(output)) throw new VideoUnavailableException("the encoder held the picture back");
            }

            var data = output.Count == 1 ? output[0] : output.SelectMany(o => o).ToArray();
            isKey = RemoteVideo.IsKeyFrame(data);
            if (isKey && !RemoteVideo.HasParameterSets(data))
            {
                // Some encoders keep SPS and PPS in the format only; the browser needs them in the stream.
                var header = SequenceHeader();
                if (header is null) throw new VideoUnavailableException("no SPS/PPS for the key frame");
                data = [.. header, .. data];
            }
            return data;
        }
        finally
        {
            if (sample != 0) Unknown.Release(sample);
            if (buffer != 0) Unknown.Release(buffer);
        }
    }

    private static bool HasPicture(List<byte[]> output) =>
        output.Exists(o => RemoteVideo.NalTypes(o).Exists(t => t is 1 or 5));

    /// <summary>A new bit rate, while encoding (the caller lowers it when the console falls behind).</summary>
    public void SetBitrate(uint bitrate)
    {
        if (bitrate == Bitrate) return;
        if (SetCodec(CODECAPI_AVEncCommonMeanBitRate, bitrate)) Bitrate = bitrate;
    }

    /// <summary>Handles the encoder's events until <paramref name="done"/>, for a quarter second at most.</summary>
    private void Pump(List<byte[]> output, Func<bool> done, string timeout)
    {
        var started = Stopwatch.GetTimestamp();
        var spins = 0;
        while (!done())
        {
            nint ev = 0;
            var hr = EventGenerator.GetEvent(_events, MF_EVENT_FLAG_NO_WAIT, &ev);
            if (hr == MF_E_NO_EVENTS_AVAILABLE)
            {
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 250) throw new VideoUnavailableException(timeout);
                if (++spins < 50) Thread.Yield(); else Thread.Sleep(1);
                continue;
            }
            Check(hr, "event");
            try
            {
                uint type;
                Check(MediaEvent.GetType(ev, &type), "event type");
                int status;
                if (MediaEvent.GetStatus(ev, &status) >= 0 && status < 0) throw new VideoUnavailableException($"encoder error 0x{status:X8}");
                if (type == METransformNeedInput) _needInput++;
                else if (type == METransformHaveOutput) OutputOnce(output);
            }
            finally { Unknown.Release(ev); }
        }
    }

    /// <summary>Takes every picture the (synchronous) encoder has ready.</summary>
    private void Drain(List<byte[]> output)
    {
        for (var i = 0; i < 8; i++)
            if (!OutputOnce(output)) return;
    }

    /// <summary>One ProcessOutput. False when the encoder has nothing more for now.</summary>
    private bool OutputOnce(List<byte[]> output)
    {
        nint mine = 0, buffer = 0;
        try
        {
            if (!_providesSamples)
            {
                Check(MFCreateSample(out mine), "output sample");
                Check(MFCreateMemoryBuffer(_outputBytes, out buffer), "output buffer");
                Check(Sample.AddBuffer(mine, buffer), "output add buffer");
            }
            var data = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = _outId, pSample = mine };
            uint status;
            var hr = Transform.ProcessOutput(_transform, 0, 1, &data, &status);
            if (data.pEvents != 0) Unknown.Release(data.pEvents);
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return false;
            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                Check(Transform.SetOutputType(_transform, _outId, _outputType, 0), "output format again");
                _sequenceHeader = null;
                return true;
            }
            Check(hr, "output");
            var produced = data.pSample;
            if (produced == 0) return false;
            try
            {
                nint contiguous;
                Check(Sample.ConvertToContiguousBuffer(produced, &contiguous), "output data");
                try
                {
                    byte* p;
                    uint max, length;
                    Check(Buffer.Lock(contiguous, &p, &max, &length), "output lock");
                    try { if (length > 0) output.Add(new ReadOnlySpan<byte>(p, (int)length).ToArray()); }
                    finally { Buffer.Unlock(contiguous); }
                }
                finally { Unknown.Release(contiguous); }
            }
            finally
            {
                if (produced != mine) Unknown.Release(produced);
            }
            return true;
        }
        finally
        {
            if (buffer != 0) Unknown.Release(buffer);
            if (mine != 0) Unknown.Release(mine);
        }
    }

    /// <summary>SPS and PPS from the output format (Annex B), when the encoder puts them there.</summary>
    private byte[]? SequenceHeader()
    {
        if (_sequenceHeader is not null) return _sequenceHeader;
        nint type = 0;
        if (Transform.GetOutputCurrentType(_transform, _outId, &type) < 0 || type == 0) return null;
        try
        {
            uint size;
            if (Attributes.GetBlobSize(type, MF_MT_MPEG_SEQUENCE_HEADER, &size) < 0 || size == 0 || size > 4096) return null;
            var blob = new byte[size];
            fixed (byte* b = blob)
                if (Attributes.GetBlob(type, MF_MT_MPEG_SEQUENCE_HEADER, b, size, &size) < 0) return null;
            return _sequenceHeader = RemoteVideo.HasParameterSets(blob) ? blob : null;
        }
        finally { Unknown.Release(type); }
    }

    private bool SetCodec(Guid api, uint value)
    {
        if (_codecApi == 0) return false;
        var v = new VARIANT { vt = VT_UI4, ui4 = value };
        return CodecApi.SetValue(_codecApi, api, &v) >= 0;
    }

    private bool SetCodec(Guid api, bool value)
    {
        if (_codecApi == 0) return false;
        var v = new VARIANT { vt = VT_BOOL, ui4 = value ? 0xFFFFu : 0u };
        return CodecApi.SetValue(_codecApi, api, &v) >= 0;
    }

    private static nint VideoType(Guid subtype, int width, int height)
    {
        Check(MFCreateMediaType(out var type), "format");
        try
        {
            Check(Attributes.SetGuid(type, MF_MT_MAJOR_TYPE, MFMediaType_Video), "major type");
            Check(Attributes.SetGuid(type, MF_MT_SUBTYPE, subtype), "subtype");
            Check(Attributes.SetUInt64(type, MF_MT_FRAME_SIZE, ((ulong)width << 32) | (uint)height), "frame size");
            Check(Attributes.SetUInt64(type, MF_MT_FRAME_RATE, (30UL << 32) | 1), "frame rate");
            Check(Attributes.SetUInt64(type, MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1), "pixel shape");
            Check(Attributes.SetUInt32(type, MF_MT_INTERLACE_MODE, 2 /* progressive */), "progressive");
            // BT.709 at video range, which is what RemoteVideo.ToNv12 makes; written into the stream for the browser.
            Attributes.SetUInt32(type, MF_MT_YUV_MATRIX, 1);
            Attributes.SetUInt32(type, MF_MT_VIDEO_PRIMARIES, 2);
            Attributes.SetUInt32(type, MF_MT_TRANSFER_FUNCTION, 5);
            Attributes.SetUInt32(type, MF_MT_VIDEO_NOMINAL_RANGE, 2);
            return type;
        }
        catch
        {
            Unknown.Release(type);
            throw;
        }
    }

    /// <summary>H.264 encoders that take NV12, best first, with their names.</summary>
    private static List<(nint Activate, string Name)> Find(bool hardware)
    {
        var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_NV12 };
        var output = new MFT_REGISTER_TYPE_INFO { guidMajorType = MFMediaType_Video, guidSubtype = MFVideoFormat_H264 };
        var flags = MFT_ENUM_FLAG_SORTANDFILTER | (hardware ? MFT_ENUM_FLAG_HARDWARE : MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_LOCALMFT);
        nint* list = null;
        uint count = 0;
        var found = new List<(nint, string)>();
        if (MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, &input, &output, &list, &count) < 0 || list == null) return found;
        try
        {
            for (var i = 0; i < count; i++)
            {
                char* name = null;
                uint length;
                var text = Activate.GetAllocatedString(list[i], MFT_FRIENDLY_NAME_Attribute, &name, &length) >= 0 && name != null
                    ? new string(name, 0, (int)length) : hardware ? "graphics card encoder" : "Microsoft H.264 encoder";
                if (name != null) CoTaskMemFree((nint)name);
                found.Add((list[i], text));
            }
        }
        finally { CoTaskMemFree((nint)list); }
        return found;
    }

    public void Dispose()
    {
        if (_transform != 0)
        {
            Transform.ProcessMessage(_transform, MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            Transform.ProcessMessage(_transform, MFT_MESSAGE_COMMAND_FLUSH, 0);
        }
        if (_events != 0) Unknown.Release(_events);
        if (_codecApi != 0) Unknown.Release(_codecApi);
        if (_outputType != 0) Unknown.Release(_outputType);
        if (_transform != 0) Unknown.Release(_transform);
        (_events, _codecApi, _outputType, _transform) = (0, 0, 0, 0);
        if (_activate != 0)
        {
            Activate.Shutdown(_activate);
            Unknown.Release(_activate);
            _activate = 0;
        }
    }

    private static void Check(int hr, string what, bool optional = false)
    {
        if (hr < 0 && !optional) throw new VideoUnavailableException($"{what} failed (0x{hr:X8})");
    }

    private static readonly Lazy<bool> Started = new(() =>
    {
        try { return MFStartup(0x00020070 /* MF_VERSION */, 1 /* MFSTARTUP_LITE */) >= 0; }
        catch (DllNotFoundException) { return false; }   // Windows without the media features
        catch (EntryPointNotFoundException) { return false; }
    });

    // ---------- COM function tables ----------

    private static class Unknown
    {
        public static int QueryInterface(nint p, Guid iid, out nint result)
        {
            nint r = 0;
            var hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(p, 0))(p, &iid, &r);
            result = hr >= 0 ? r : 0;
            return hr;
        }

        public static uint Release(nint p) => ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(p, 2))(p);
    }

    /// <summary>IMFAttributes, and so IMFMediaType, IMFSample, IMFActivate and IMFMediaEvent too.</summary>
    private static class Attributes
    {
        public static int GetUInt32(nint p, Guid key, uint* value) => ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(p, 7))(p, &key, value);
        public static int GetBlobSize(nint p, Guid key, uint* size) => ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Slot(p, 14))(p, &key, size);
        public static int GetBlob(nint p, Guid key, byte* buffer, uint size, uint* written) => ((delegate* unmanaged[Stdcall]<nint, Guid*, byte*, uint, uint*, int>)Slot(p, 15))(p, &key, buffer, size, written);
        public static int SetUInt32(nint p, Guid key, uint value) => ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Slot(p, 21))(p, &key, value);
        public static int SetUInt64(nint p, Guid key, ulong value) => ((delegate* unmanaged[Stdcall]<nint, Guid*, ulong, int>)Slot(p, 22))(p, &key, value);
        public static int SetGuid(nint p, Guid key, Guid value) => ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Slot(p, 24))(p, &key, &value);
    }

    private static class Activate
    {
        public static int GetAllocatedString(nint p, Guid key, char** value, uint* length) => ((delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint*, int>)Slot(p, 13))(p, &key, value, length);
        public static int ActivateObject(nint p, Guid* iid, nint* result) => ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(p, 33))(p, iid, result);
        public static int Shutdown(nint p) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(p, 34))(p);
    }

    private static class Sample
    {
        public static int SetSampleTime(nint p, long time) => ((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(p, 36))(p, time);
        public static int SetSampleDuration(nint p, long duration) => ((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(p, 38))(p, duration);
        public static int ConvertToContiguousBuffer(nint p, nint* buffer) => ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(p, 41))(p, buffer);
        public static int AddBuffer(nint p, nint buffer) => ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(p, 42))(p, buffer);
    }

    private static class Buffer
    {
        public static int Lock(nint p, byte** data, uint* max, uint* current) => ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)Slot(p, 3))(p, data, max, current);
        public static int Unlock(nint p) => ((delegate* unmanaged[Stdcall]<nint, int>)Slot(p, 4))(p);
        public static int SetCurrentLength(nint p, uint length) => ((delegate* unmanaged[Stdcall]<nint, uint, int>)Slot(p, 6))(p, length);
    }

    private static class Transform
    {
        public static int GetStreamIDs(nint p, uint inSize, uint* inIds, uint outSize, uint* outIds) => ((delegate* unmanaged[Stdcall]<nint, uint, uint*, uint, uint*, int>)Slot(p, 5))(p, inSize, inIds, outSize, outIds);
        public static int GetOutputStreamInfo(nint p, uint id, MFT_OUTPUT_STREAM_INFO* info) => ((delegate* unmanaged[Stdcall]<nint, uint, MFT_OUTPUT_STREAM_INFO*, int>)Slot(p, 7))(p, id, info);
        public static int GetAttributes(nint p, nint* attributes) => ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(p, 8))(p, attributes);
        public static int SetInputType(nint p, uint id, nint type, uint flags) => ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(p, 15))(p, id, type, flags);
        public static int SetOutputType(nint p, uint id, nint type, uint flags) => ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(p, 16))(p, id, type, flags);
        public static int GetOutputCurrentType(nint p, uint id, nint* type) => ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(p, 18))(p, id, type);
        public static int ProcessMessage(nint p, uint message, nuint param) => ((delegate* unmanaged[Stdcall]<nint, uint, nuint, int>)Slot(p, 23))(p, message, param);
        public static int ProcessInput(nint p, uint id, nint sample, uint flags) => ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(p, 24))(p, id, sample, flags);
        public static int ProcessOutput(nint p, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* buffers, uint* status) => ((delegate* unmanaged[Stdcall]<nint, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)Slot(p, 25))(p, flags, count, buffers, status);
    }

    private static class EventGenerator
    {
        public static int GetEvent(nint p, uint flags, nint* ev) => ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(p, 3))(p, flags, ev);
    }

    private static class MediaEvent
    {
        public static int GetType(nint p, uint* type) => ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(p, 33))(p, type);
        public static int GetStatus(nint p, int* status) => ((delegate* unmanaged[Stdcall]<nint, int*, int>)Slot(p, 35))(p, status);
    }

    private static class CodecApi
    {
        public static int SetValue(nint p, Guid api, VARIANT* value) => ((delegate* unmanaged[Stdcall]<nint, Guid*, VARIANT*, int>)Slot(p, 9))(p, &api, value);
    }

    private static void* Slot(nint p, int index) => (*(void***)p)[index];

    // ---------- Structures, numbers and names from the Windows SDK ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public nint pSample;
        public uint dwStatus;
        public nint pEvents;
    }

    /// <summary>A VARIANT holding a number or a yes/no (x64: 24 bytes, the value at 8).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint ui4;
    }

    private const ushort VT_BOOL = 11, VT_UI4 = 19;
    private const uint MFT_ENUM_FLAG_SYNCMFT = 0x1, MFT_ENUM_FLAG_HARDWARE = 0x4, MFT_ENUM_FLAG_LOCALMFT = 0x10, MFT_ENUM_FLAG_SORTANDFILTER = 0x40;
    private const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x100, MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x200;
    private const uint MFT_MESSAGE_COMMAND_FLUSH = 0, MFT_MESSAGE_NOTIFY_BEGIN_STREAMING = 0x10000000,
        MFT_MESSAGE_NOTIFY_END_STREAMING = 0x10000001, MFT_MESSAGE_NOTIFY_START_OF_STREAM = 0x10000003;
    private const uint MF_EVENT_FLAG_NO_WAIT = 1, METransformNeedInput = 601, METransformHaveOutput = 602;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);
    private const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);

    private static readonly Guid IID_IMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid IID_ICodecAPI = new("901db4c7-31ce-41a2-85dc-8fa0bf41b8da");
    private static readonly Guid IID_IMFMediaEventGenerator = new("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D");
    private static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("f79eac7d-e545-4387-bdee-d647d7bde42a");
    private static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314ffbae-5b41-4c95-9c19-4e7d586face3");
    private static readonly Guid MF_TRANSFORM_ASYNC = new("f81a699a-649a-497d-8c73-29f8fed6ad7a");
    private static readonly Guid MF_TRANSFORM_ASYNC_UNLOCK = new("e5666d6b-3422-4eb6-a421-da7db1f8e207");
    private static readonly Guid MF_LOW_LATENCY = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_MT_MPEG_SEQUENCE_HEADER = new("3c036de7-3ad0-4c9e-9216-ee6d6ac21cb3");
    private static readonly Guid MF_MT_YUV_MATRIX = new("3e23d450-2c75-4d25-a00e-b91670d12327");
    private static readonly Guid MF_MT_VIDEO_PRIMARIES = new("dbfbe4d7-0740-4ee0-8192-850ab0e21935");
    private static readonly Guid MF_MT_TRANSFER_FUNCTION = new("5fb0fce9-be5c-4935-a811-ec838f8eed93");
    private static readonly Guid MF_MT_VIDEO_NOMINAL_RANGE = new("c21b8ee5-b956-4071-8daf-325edf5cab11");
    private static readonly Guid CODECAPI_AVLowLatencyMode = new("9c27891a-ed7a-40e1-88e8-b22727a024ee");
    private static readonly Guid CODECAPI_AVEncCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CODECAPI_AVEncCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CODECAPI_AVEncCommonQualityVsSpeed = new("98332df8-03cd-476b-89fa-3f9e442dec9f");
    private static readonly Guid CODECAPI_AVEncMPVGOPSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CODECAPI_AVEncMPVDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");
    private static readonly Guid CODECAPI_AVEncVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");

    [LibraryImport("mfplat.dll")]
    private static partial int MFStartup(uint version, uint flags);

    [LibraryImport("mfplat.dll")]
    private static partial int MFTEnumEx(Guid category, uint flags, MFT_REGISTER_TYPE_INFO* input, MFT_REGISTER_TYPE_INFO* output, nint** activates, uint* count);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMediaType(out nint type);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateSample(out nint sample);

    [LibraryImport("mfplat.dll")]
    private static partial int MFCreateMemoryBuffer(uint maxLength, out nint buffer);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoTaskMemFree(nint p);
}

/// <summary>Video can't be used on this PC (or stopped working); the remote screen goes back to pictures.</summary>
internal sealed class VideoUnavailableException(string message) : Exception(message);
