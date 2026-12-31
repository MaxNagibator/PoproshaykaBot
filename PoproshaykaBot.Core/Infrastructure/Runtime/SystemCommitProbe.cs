using System.Runtime.InteropServices;

namespace PoproshaykaBot.Core.Infrastructure.Runtime;

internal static class SystemCommitProbe
{
    public static (long? AvailableBytes, int? ProcessCount) Read()
    {
        if (!OperatingSystem.IsWindows() || !GetPerformanceInfo(out var info, (uint)Marshal.SizeOf<PerformanceInformation>()))
        {
            return (null, null);
        }

        var availablePages = Math.Max(0, (long)info.CommitLimit - (long)info.CommitTotal);
        return (availablePages * (long)info.PageSize, (int)info.ProcessCount);
    }

    [DllImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation information, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }
}
