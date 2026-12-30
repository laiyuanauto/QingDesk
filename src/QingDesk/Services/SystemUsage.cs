using System.Runtime.InteropServices;

namespace QingDesk.Services;

internal readonly record struct UsageSnapshot(double? CpuPercent, ulong UsedBytes, ulong TotalBytes)
{
    internal double? MemoryPercent => TotalBytes == 0 || UsedBytes > TotalBytes
        ? null : 100d * UsedBytes / TotalBytes;
}

internal sealed class SystemUsage
{
    private (ulong Idle, ulong Kernel, ulong User)? _previous;

    internal void Reset() => _previous = null;

    internal UsageSnapshot Read()
    {
        var hasTimes = GetSystemTimes(out var idle, out var kernel, out var user);
        var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory)) memory = default;
        return Sample(hasTimes ? (idle, kernel, user) : null, memory.TotalPhys, memory.AvailPhys);
    }

    internal UsageSnapshot Sample((ulong Idle, ulong Kernel, ulong User)? times, ulong total, ulong available)
    {
        double? cpu = null;
        if (times is { } current && _previous is { } last &&
            current.Idle >= last.Idle && current.Kernel >= last.Kernel && current.User >= last.User)
        {
            // GetSystemTimes includes idle time in kernel time.
            var idle = current.Idle - last.Idle;
            var kernel = current.Kernel - last.Kernel;
            var user = current.User - last.User;
            if (idle <= kernel && kernel <= ulong.MaxValue - user && kernel + user > 0)
                cpu = 100d * (kernel + user - idle) / (kernel + user);
        }
        _previous = times;
        return available <= total ? new(cpu, total - available, total) : new(cpu, 0, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    // shortcut: GetSystemTimes samples one processor group, aggregate groups on hosts with more than 64 logical CPUs.
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
}
