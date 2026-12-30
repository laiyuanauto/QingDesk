using System;
using System.Threading;
using QingDesk.Services;

internal static class SystemUsageChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var reader = new SystemUsage();
        const ulong gib = 1UL << 30;
        var first = reader.Sample((100, 140, 60), 32 * gib, 12 * gib);
        check(first.CpuPercent == null && first.UsedBytes == 20 * gib && first.TotalBytes == 32 * gib
            && first.MemoryPercent == 62.5, "CPU waits for a baseline while physical memory is immediately available");
        check(reader.Sample((160, 210, 90), 10, 10) is { CpuPercent: 40, MemoryPercent: 0 },
            "CPU subtracts idle once from elapsed kernel and user time");
        check(reader.Sample((170, 220, 90), 10, 0) is { CpuPercent: 0, MemoryPercent: 100 }
            && reader.Sample((170, 220, 100), 0, 0) is { CpuPercent: 100, MemoryPercent: null },
            "Idle, fully busy and unavailable memory readings remain distinct");
        check(reader.Sample((170, 220, 100), 5, 6) is { CpuPercent: null, MemoryPercent: null, UsedBytes: 0 }
            && reader.Sample((10, 20, 30), 1, 0).CpuPercent == null
            && reader.Sample((15, 25, 35), 1, 0).CpuPercent == 50,
            "Repeated samples and counter rollback do not underflow or poison subsequent reads");
        check(reader.Sample((25, 26, 40), 1, 0).CpuPercent == null
            && reader.Sample((25, ulong.MaxValue, ulong.MaxValue), 1, 0).CpuPercent == null,
            "Inconsistent idle time and overflowing counters produce no CPU reading");
        check(reader.Sample(null, 8, 4) is { CpuPercent: null, MemoryPercent: 50 }
            && reader.Sample((30, 40, 50), 8, 4).CpuPercent == null,
            "A failed CPU read clears its baseline without interrupting memory");
        reader.Reset();
        check(reader.Sample((40, 60, 70), 8, 4).CpuPercent == null, "Resuming the card discards hidden time");

        if (Environment.GetEnvironmentVariable("QINGDESK_TEST_HARDWARE") != "1") return;
        reader.Reset();
        var baseline = reader.Read();
        Thread.Sleep(250);
        var live = reader.Read();
        check(baseline.CpuPercent == null && live.CpuPercent is >= 0 and <= 100
            && live.MemoryPercent is >= 0 and <= 100 && live.TotalBytes > 0,
            "Windows supplies live system CPU and physical memory counters");
    }
}
