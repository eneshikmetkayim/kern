using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace SentinelDriver.Core.Services;

public static class MemoryTrimService
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Releases transient managed heap allocations (including LOH compaction) and asks Windows
    /// to trim unused pages from the process working set.
    /// </summary>
    public static void TrimWorkingSet(bool aggressiveCompact = true)
    {
        try
        {
            if (aggressiveCompact)
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            }

            using var proc = Process.GetCurrentProcess();
            IntPtr handle = proc.Handle;
            if (!SetProcessWorkingSetSize(handle, -1, -1))
            {
                EmptyWorkingSet(handle);
            }
        }
        catch { }
    }
}
