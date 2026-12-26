using System.Diagnostics;
using System.Runtime.InteropServices;
using ExamPlatform.BuildingBlocks.Abstractions;

namespace ExamPlatform.BuildingBlocks.Observability;

/// <summary>
/// Captures real operating system and .NET runtime health metrics.
/// Computes real CPU delta utilization across samples without fabricated values.
/// </summary>
public sealed class SystemHealthService : ISystemHealthProvider
{
    private static readonly DateTime ProcessStartUtc = DateTime.UtcNow;
    private readonly object _cpuLock = new();
    private DateTime _lastSampleTimeUtc = DateTime.UtcNow;
    private TimeSpan _lastTotalProcessorTime = TryGetProcessorTime();

    public SystemHealthMetrics CaptureMetrics()
    {
        var now = DateTime.UtcNow;
        var proc = Process.GetCurrentProcess();
        var processorCount = Math.Max(1, Environment.ProcessorCount);

        double? cpuPct = null;
        try
        {
            var currentCpuTime = proc.TotalProcessorTime;
            lock (_cpuLock)
            {
                var elapsedWallMs = (now - _lastSampleTimeUtc).TotalMilliseconds;
                if (elapsedWallMs >= 100)
                {
                    var cpuDeltaMs = (currentCpuTime - _lastTotalProcessorTime).TotalMilliseconds;
                    var rawPct = (cpuDeltaMs / (elapsedWallMs * processorCount)) * 100.0;
                    cpuPct = Math.Round(Math.Clamp(rawPct, 0.0, 100.0), 2);
                    _lastSampleTimeUtc = now;
                    _lastTotalProcessorTime = currentCpuTime;
                }
            }
        }
        catch
        {
            cpuPct = null;
        }

        double workingSetMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 2);
        double gcHeapMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2);
        double? totalMemMb = null;
        double? memUsagePct = null;
        try
        {
            var gcInfo = GC.GetGCMemoryInfo();
            if (gcInfo.TotalAvailableMemoryBytes > 0)
            {
                totalMemMb = Math.Round(gcInfo.TotalAvailableMemoryBytes / (1024.0 * 1024.0), 1);
                memUsagePct = Math.Round(Math.Clamp((workingSetMb / totalMemMb.Value) * 100.0, 0.0, 100.0), 2);
            }
        }
        catch
        {
            totalMemMb = null;
        }

        double? diskUsedGb = null;
        double? diskTotalGb = null;
        double? diskFreeGb = null;
        double? diskUsagePct = null;
        try
        {
            var root = Path.GetPathRoot(AppContext.BaseDirectory);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.TotalSize > 0)
                {
                    const double gb = 1024.0 * 1024.0 * 1024.0;
                    diskTotalGb = Math.Round(drive.TotalSize / gb, 2);
                    diskFreeGb = Math.Round(drive.AvailableFreeSpace / gb, 2);
                    diskUsedGb = Math.Round((drive.TotalSize - drive.AvailableFreeSpace) / gb, 2);
                    diskUsagePct = Math.Round(Math.Clamp((diskUsedGb.Value / diskTotalGb.Value) * 100.0, 0.0, 100.0), 2);
                }
            }
        }
        catch
        {
            // Leave null if sandboxed container restricts drive info
        }

        ThreadPool.GetAvailableThreads(out var availWorker, out var availIo);
        ThreadPool.GetMaxThreads(out var maxWorker, out var maxIo);

        return new SystemHealthMetrics(
            CapturedAtUtc: now,
            UptimeSeconds: Math.Max(0, (long)(now - ProcessStartUtc).TotalSeconds),
            CpuUsagePct: cpuPct,
            ProcessorCount: processorCount,
            MemoryWorkingSetMb: workingSetMb,
            MemoryGcHeapMb: gcHeapMb,
            MemoryTotalSystemMb: totalMemMb,
            MemoryUsagePct: memUsagePct,
            DiskUsedGb: diskUsedGb,
            DiskTotalGb: diskTotalGb,
            DiskFreeGb: diskFreeGb,
            DiskUsagePct: diskUsagePct,
            ThreadPoolWorkerThreads: Math.Max(0, maxWorker - availWorker),
            ThreadPoolIoThreads: Math.Max(0, maxIo - availIo),
            PendingWorkItemCount: ThreadPool.PendingWorkItemCount,
            OsDescription: RuntimeInformation.OSDescription,
            FrameworkDescription: RuntimeInformation.FrameworkDescription,
            MachineName: Environment.MachineName);
    }

    private static TimeSpan TryGetProcessorTime()
    {
        try { return Process.GetCurrentProcess().TotalProcessorTime; }
        catch { return TimeSpan.Zero; }
    }
}
