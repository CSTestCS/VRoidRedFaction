using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace VRoidMasonSwap.Core.IO;

/// <summary>Little-endian helpers for reading and patching byte arrays in place.</summary>
public static class Bin
{
    public static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
    public static short I16(byte[] b, int o) => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o));
    public static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    public static int I32(byte[] b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));
    public static float F32(byte[] b, int o) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o));
    public static Vector3 V3(byte[] b, int o) => new(F32(b, o), F32(b, o + 4), F32(b, o + 8));

    public static void W16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
    public static void W16(byte[] b, int o, short v) => BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(o), v);
    public static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
    public static void W32(byte[] b, int o, int v) => BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(o), v);
    public static void WF(byte[] b, int o, float v) => BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), v);
    public static void WV3(byte[] b, int o, Vector3 v) { WF(b, o, v.X); WF(b, o + 4, v.Y); WF(b, o + 8, v.Z); }

    public static string CStr(byte[] b, int o)
    {
        var end = o;
        while (end < b.Length && b[end] != 0) end++;
        return Encoding.ASCII.GetString(b, o, end - o);
    }

    public static long Align(long v, long alignment) => alignment <= 1 ? v : (v + alignment - 1) / alignment * alignment;
    public static int Align(int v, int alignment) => alignment <= 1 ? v : (v + alignment - 1) / alignment * alignment;

    public static void Require(bool condition, string message)
    {
        if (!condition) throw new FormatException(message);
    }
}
