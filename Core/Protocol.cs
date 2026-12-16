using System.Buffers.Binary;

namespace RideLite;

public static class Protocol
{
    public static (int? Power, int? Cadence) Bike(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return (null, null);
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        int offset = 2 + ((flags & 1) == 0 ? 2 : 0) + ((flags & 2) != 0 ? 2 : 0);
        int? cadence = null;
        if ((flags & 4) != 0)
        {
            if (bytes.Length < offset + 2) return (null, null);
            cadence = BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]) / 2;
            offset += 2;
        }
        if ((flags & 8) != 0) offset += 2;
        if ((flags & 16) != 0) offset += 3;
        if ((flags & 32) != 0) offset += 2;
        int? watts = null;
        if ((flags & 64) != 0 && bytes.Length >= offset + 2) watts = BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]);
        return (watts is >= 0 and <= 3000 ? watts : null, cadence <= 250 ? cadence : null);
    }

    public static int? Heart(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2) return null;
        int value = (bytes[0] & 1) == 0 ? bytes[1] : bytes.Length < 3 ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(bytes[1..]);
        return value is > 0 and < 255 ? value : null;
    }

    public static byte[] Power(int watts) => watts is >= 30 and <= 300
        ? [5, (byte)watts, (byte)(watts >> 8)] : throw new ArgumentOutOfRangeException(nameof(watts), "测试版仅允许 30–300 W");
}
