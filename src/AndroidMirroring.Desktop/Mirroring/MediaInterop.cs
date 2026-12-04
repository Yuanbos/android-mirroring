using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AndroidMirroring.Desktop.Mirroring;

internal sealed class MediaDecoder : IDisposable
{
    private const string LibraryName = "AndroidMirroring.Media.dll";
    private const int NeedInput = 1;
    private const int DrainFirst = 2;
    private const uint KeyFramePacket = 2u;
    private const int MaxFrameBytes = 8192 * 8192 * 4;
    private const uint SearchDllDirectory = 0x00000100;
    private const uint SearchSystem32 = 0x00000800;
    private static readonly Lazy<(IntPtr Handle, string? Error)> NativeModule = new(LoadNativeModule);

    private readonly object sync = new();
    private readonly DecoderHandle decoder;
    private long videoPacketsReceived;
    private long decodedHardwareFrames;
    private long decodedSoftwareFrames;

    static MediaDecoder()
    {
        NativeLibrary.SetDllImportResolver(typeof(MediaDecoder).Assembly, ResolveNativeLibrary);
    }

    public MediaDecoder(bool preferHardware)
    {
        if (!IsAvailable)
        {
            throw new DllNotFoundException(NativeModule.Value.Error);
        }

        decoder = new DecoderHandle(CreateNative(preferHardware ? 1 : 0));
        if (decoder.IsInvalid)
        {
            decoder.Dispose();
            throw new InvalidOperationException("无法创建 H.264 解码器。");
        }
    }

    public static bool IsAvailable => NativeModule.Value.Handle != IntPtr.Zero;

    internal long VideoPacketsReceived => Volatile.Read(ref videoPacketsReceived);
    internal long DecodedHardwareFrames => Volatile.Read(ref decodedHardwareFrames);
    internal long DecodedSoftwareFrames => Volatile.Read(ref decodedSoftwareFrames);

    public unsafe IReadOnlyList<DeviceFrame> Decode(ReadOnlySpan<byte> data, long ptsUs, uint flags)
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(decoder.IsClosed, this);
            // 同一输入包可能因解码器要求先清空输出而提交多次，只在入口计数。
            if (data.Length is > 0 and <= ScrcpyProtocol.MaxPacketSize && flags is 0 or KeyFramePacket)
                Interlocked.Increment(ref videoPacketsReceived);
            List<DeviceFrame>? frames = null;
            fixed (byte* bytes = data)
            {
                int status;
                do
                {
                    status = SendPacket(decoder, bytes, data.Length, ptsUs, flags);
                    if (status == DrainFirst && !ReadFrames(ref frames))
                    {
                        throw new InvalidDataException("解码器要求先读取帧，但没有可读取的帧。");
                    }
                } while (status == DrainFirst);

                if (status != 0)
                {
                    throw new InvalidDataException($"提交 H.264 数据包失败（状态 {status}）。");
                }
            }

            ReadFrames(ref frames);
            return frames is null ? Array.Empty<DeviceFrame>() : frames;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            decoder.Dispose();
        }
    }

    private bool ReadFrames(ref List<DeviceFrame>? frames)
    {
        bool receivedFrame = false;
        while (true)
        {
            var status = ReceiveFrame(decoder, out var frame);
            if (status == NeedInput)
            {
                return receivedFrame;
            }

            if (status != 0)
            {
                throw new InvalidDataException($"读取 H.264 视频帧失败（状态 {status}）。");
            }

            try
            {
                if (frame.Data == IntPtr.Zero || frame.Width <= 0 || frame.Height <= 0 ||
                    frame.Stride < frame.Width * 4L || frame.DataSize != (long)frame.Stride * frame.Height ||
                    frame.DataSize > MaxFrameBytes)
                {
                    throw new InvalidDataException("媒体模块返回了无效的视频帧。");
                }

                var pixels = GC.AllocateUninitializedArray<byte>(frame.DataSize);
                Marshal.Copy(frame.Data, pixels, 0, pixels.Length);
                bool isHardware = frame.IsHardware != 0;
                (frames ??= []).Add(new DeviceFrame(frame.Width, frame.Height, frame.Stride, pixels, isHardware));
                if (isHardware)
                    Interlocked.Increment(ref decodedHardwareFrames);
                else
                    Interlocked.Increment(ref decodedSoftwareFrames);
                receivedFrame = true;
            }
            finally
            {
                ReleaseFrame(ref frame);
            }
        }
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibraryName)
        {
            return IntPtr.Zero;
        }

        var module = NativeModule.Value;
        return module.Handle != IntPtr.Zero ? module.Handle : throw new DllNotFoundException(module.Error);
    }

    private static (IntPtr Handle, string? Error) LoadNativeModule()
    {
        var configuredPath = Environment.GetEnvironmentVariable("ANDROID_MIRRORING_MEDIA");
        if (!string.IsNullOrWhiteSpace(configuredPath) && !Path.IsPathFullyQualified(configuredPath))
        {
            return (IntPtr.Zero, "ANDROID_MIRRORING_MEDIA 必须使用绝对路径。");
        }

        var path = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(AppContext.BaseDirectory, LibraryName)
            : Directory.Exists(configuredPath) ? Path.Combine(configuredPath, LibraryName) : configuredPath;
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            return (IntPtr.Zero, $"未找到媒体模块 {path}。");
        }

        // 原生库和 FFmpeg 依赖只从已指定目录和系统目录加载。
        var module = LoadLibraryExW(path, IntPtr.Zero, SearchDllDirectory | SearchSystem32);
        if (module == IntPtr.Zero)
        {
            return (IntPtr.Zero, $"加载媒体模块失败。{new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }

        foreach (var export in new[]
        {
            "am_decoder_create", "am_decoder_destroy", "am_decoder_send_packet",
            "am_decoder_receive_frame", "am_frame_release"
        })
        {
            if (!NativeLibrary.TryGetExport(module, export, out _))
            {
                NativeLibrary.Free(module);
                return (IntPtr.Zero, $"媒体模块缺少接口 {export}。");
            }
        }

        return (module, null);
    }

    private sealed class DecoderHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public DecoderHandle(IntPtr value) : base(true)
        {
            SetHandle(value);
        }

        protected override bool ReleaseHandle()
        {
            DestroyNative(handle);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFrame
    {
        public IntPtr Data;
        public int Width;
        public int Height;
        public int Stride;
        public int DataSize;
        public long PtsUs;
        public int IsHardware;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

    [DllImport(LibraryName, EntryPoint = "am_decoder_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr CreateNative(int preferHardware);

    [DllImport(LibraryName, EntryPoint = "am_decoder_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void DestroyNative(IntPtr handle);

    [DllImport(LibraryName, EntryPoint = "am_decoder_send_packet", CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int SendPacket(DecoderHandle handle, byte* data, int length, long ptsUs, uint flags);

    [DllImport(LibraryName, EntryPoint = "am_decoder_receive_frame", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ReceiveFrame(DecoderHandle handle, out NativeFrame frame);

    [DllImport(LibraryName, EntryPoint = "am_frame_release", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ReleaseFrame(ref NativeFrame frame);
}
