using System.Buffers.Binary;
using System.Text;

namespace AndroidMirroring.Desktop;

internal static class ScrcpyProtocol
{
    internal const string Version = "5.0.1";
    internal const string ServerHash = "764EB6F79811D5211FE9DF341120882BA9994C7A61B897D7BF3FB662E53BC536";
    internal const int MaxPacketSize = 16 * 1024 * 1024;
    private const ulong SessionFlag = 1UL << 63;
    private const ulong ConfigFlag = 1UL << 62;
    private const ulong KeyFlag = 1UL << 61;

    internal readonly record struct PacketHeader(int Length, long PtsUs, uint Flags, int Width, int Height)
    {
        internal bool IsSession => Width > 0;
    }

    internal static PacketHeader ParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length != 12)
            throw new InvalidDataException("视频包头长度错误。");
        var metadata = BinaryPrimitives.ReadUInt64BigEndian(data);
        if ((metadata & SessionFlag) != 0)
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
            var height = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
            if (width is < 1 or > 8192 || height is < 1 or > 8192)
                throw new InvalidDataException("手机返回的视频尺寸超出范围。");
            return new(0, 0, 0, width, height);
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
        if (length is < 1 or > MaxPacketSize)
            throw new InvalidDataException("手机返回的视频包大小超出范围。");
        var flags = ((metadata & ConfigFlag) != 0 ? 1u : 0u) | ((metadata & KeyFlag) != 0 ? 2u : 0u);
        return new(length, (long)(metadata & (KeyFlag - 1)), flags, 0, 0);
    }

    internal static byte[] Key(int keyCode)
    {
        if (keyCode is < 0 or > 500)
            throw new ArgumentOutOfRangeException(nameof(keyCode), "Android 按键编号无效。");
        var data = new byte[28];
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(2), keyCode);
        data[15] = 1;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(16), keyCode);
        return data;
    }

    internal static byte[] Touch(MouseAction action, int x, int y, int width, int height, long pointerId = -2)
    {
        if (width is < 1 or > ushort.MaxValue || height is < 1 or > ushort.MaxValue ||
            x < 0 || y < 0 || x >= width || y >= height)
            throw new ArgumentException("触控坐标超出当前视频范围。");
        var data = new byte[32];
        data[0] = 2;
        data[1] = (byte)action;
        BinaryPrimitives.WriteInt64BigEndian(data.AsSpan(2), pointerId);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(10), x);
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(14), y);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(18), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(20), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(22), action == MouseAction.Up ? (ushort)0 : ushort.MaxValue);
        return data;
    }

    internal static byte[] DisplayPower(bool on) => [10, on ? (byte)1 : (byte)0];

    internal static byte[] NotificationPanel(bool expanded) => [expanded ? (byte)5 : (byte)7];

    internal static byte[] Paste(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > 24 * 1024)
            throw new ArgumentException("要粘贴的文本过长。");
        var data = new byte[14 + bytes.Length];
        data[0] = 9;
        data[9] = 1;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(10), bytes.Length);
        bytes.CopyTo(data.AsSpan(14));
        return data;
    }
}
