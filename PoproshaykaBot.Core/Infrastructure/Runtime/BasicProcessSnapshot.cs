using System.Buffers;
using System.Runtime.InteropServices;

namespace PoproshaykaBot.Core.Infrastructure.Runtime;

internal static class BasicProcessSnapshot
{
    // Windows SDK 10.0.26100, winternl.h. Упрощённый снимок не собирает времена и потоки процессов.
    private const int SystemBasicProcessInformation = 252;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    internal delegate int Query(int informationClass, [Out] byte[]? buffer, int capacity, out int length);

    public static Dictionary<int, int>? TryRead()
    {
        if (!NativeLibrary.TryLoad("ntdll.dll", typeof(BasicProcessSnapshot).Assembly, DllImportSearchPath.System32, out var library))
        {
            return null;
        }

        try
        {
            return NativeLibrary.TryGetExport(library, "NtQuerySystemInformation", out var entry)
                ? TryRead(Marshal.GetDelegateForFunctionPointer<Query>(entry))
                : null;
        }
        finally
        {
            NativeLibrary.Free(library);
        }
    }

    internal static Dictionary<int, int>? TryRead(Query query)
    {
        var status = query(SystemBasicProcessInformation, null, 0, out var length);
        var capacity = 0;

        while (status == StatusInfoLengthMismatch && length > capacity && length <= Array.MaxLength)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(length);

            try
            {
                capacity = buffer.Length;
                status = query(SystemBasicProcessInformation, buffer, capacity, out length);

                if (status == 0 && length > 0 && length <= capacity)
                {
                    return Parse(buffer.AsSpan(0, length));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }

        return null;
    }

    private static Dictionary<int, int>? Parse(ReadOnlySpan<byte> data)
    {
        var parents = new Dictionary<int, int>();
        var headerSize = Marshal.SizeOf<ProcessHeader>();

        while (MemoryMarshal.TryRead<ProcessHeader>(data, out var entry))
        {
            if (entry.ProcessId > int.MaxValue || entry.ParentId > int.MaxValue
                || !parents.TryAdd((int)entry.ProcessId, (int)entry.ParentId))
            {
                return null;
            }

            var offset = entry.NextEntryOffset;
            if (offset == 0)
            {
                return parents.ContainsKey(Environment.ProcessId) ? parents : null;
            }

            if (offset < headerSize || offset >= data.Length || offset % IntPtr.Size != 0)
            {
                return null;
            }

            data = data[(int)offset..];
        }

        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessHeader
    {
        public uint NextEntryOffset;
        public nuint ProcessId;
        public nuint ParentId;
        public ulong SequenceNumber;
        public ushort ImageLength;
        public ushort ImageCapacity;
        public IntPtr ImageBuffer;
    }
}
