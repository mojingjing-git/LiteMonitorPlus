using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LiteMonitor.src.SystemServices.NetworkTraffic;

/// <summary>
/// 载荷读取器契约，供值类型读取器实现，在不产生堆分配的前提下共享同一套解码逻辑。
/// </summary>
internal interface ITrafficPayloadReader
{
    int Length { get; }
    uint ReadUInt32(int offset, bool littleEndian);
    ulong ReadUInt64(int offset, bool littleEndian);
    ushort ReadUInt16(int offset, bool littleEndian);
}

/// <summary>原生内存读取器（零拷贝值类型路径）。</summary>
internal readonly struct NativePayloadReader : ITrafficPayloadReader
{
    private readonly IntPtr _pointer;
    private readonly int _length;

    public NativePayloadReader(IntPtr pointer, int length)
    {
        _pointer = pointer;
        _length = length;
    }

    public int Length => _length;

    public uint ReadUInt32(int offset, bool littleEndian)
    {
        uint raw = unchecked((uint)Marshal.ReadInt32(_pointer, offset));
        return littleEndian == BitConverter.IsLittleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
    }

    public ulong ReadUInt64(int offset, bool littleEndian)
    {
        ulong raw = unchecked((ulong)Marshal.ReadInt64(_pointer, offset));
        return littleEndian == BitConverter.IsLittleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
    }

    public ushort ReadUInt16(int offset, bool littleEndian)
    {
        ushort raw = unchecked((ushort)Marshal.ReadInt16(_pointer, offset));
        return littleEndian == BitConverter.IsLittleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
    }
}

/// <summary>托管字节数组读取器（回退路径与单元测试）。</summary>
internal readonly struct ArrayPayloadReader : ITrafficPayloadReader
{
    private readonly byte[] _data;

    public ArrayPayloadReader(byte[] data)
    {
        _data = data;
    }

    public int Length => _data.Length;

    public uint ReadUInt32(int offset, bool littleEndian)
    {
        uint raw = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(offset, 4));
        return littleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
    }

    public ulong ReadUInt64(int offset, bool littleEndian)
    {
        ulong raw = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(offset, 8));
        return littleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
    }

    public ushort ReadUInt16(int offset, bool littleEndian)
    {
        ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(offset, 2));
        return littleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw);
    }
}
