using System.Runtime.InteropServices;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// On-demand Windows RAM / Standby Cache inspector and smart Standby List purge service.
/// Strictly NO periodic background timer — only invoked explicitly by the user.
/// </summary>
public sealed class MemoryOptimizationService
{
    private const int SystemMemoryListInformation = 80;
    private const int MemoryPurgeStandbyListCommand = 4;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public UIntPtr CommitTotal;
        public UIntPtr CommitLimit;
        public UIntPtr CommitPeak;
        public UIntPtr PhysicalTotal;
        public UIntPtr PhysicalAvailable;
        public UIntPtr SystemCache;
        public UIntPtr KernelTotal;
        public UIntPtr KernelPaged;
        public UIntPtr KernelNonpaged;
        public UIntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_MEMORY_LIST_INFORMATION
    {
        public UIntPtr ZeroPageCount;
        public UIntPtr FreePageCount;
        public UIntPtr ModifiedPageCount;
        public UIntPtr ModifiedNoWritePageCount;
        public UIntPtr BadPageCount;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public ulong[] PageCountByPriority;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public ulong[] RepurposedPagesByPriority;
        public UIntPtr ModifiedPageCountPageFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int infoClass, ref int systemInformation, int systemInformationLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static MemoryStatusSnapshot ReadMemoryStatus(
        StorageMediaClass storageClass = StorageMediaClass.NVMe,
        double lowFreeRamWarningMb = 1024.0)
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref mem);

        double totalMb = mem.ullTotalPhys / (1024.0 * 1024.0);
        double availMb = mem.ullAvailPhys / (1024.0 * 1024.0);
        double usedMb = Math.Max(0, totalMb - availMb);
        double freeMb = availMb;
        double standbyMb = 0;
        double modifiedMb = 0;

        // Try exact page-list query via NtQuerySystemInformation(SystemMemoryListInformation)
        bool gotExactLists = TryQueryMemoryLists(out double exactFreeMb, out double exactStandbyMb, out double exactModifiedMb);
        if (gotExactLists)
        {
            freeMb = exactFreeMb;
            standbyMb = exactStandbyMb;
            modifiedMb = exactModifiedMb;
            usedMb = Math.Max(0, totalMb - (freeMb + standbyMb));
        }
        else if (GetPerformanceInfo(out var perf, (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>()))
        {
            // Non-admin fallback approximation via SystemCache
            double pageMb = (double)perf.PageSize / (1024.0 * 1024.0);
            double cacheMb = (double)perf.SystemCache * pageMb;
            standbyMb = Math.Clamp(Math.Min(cacheMb, availMb * 0.85), 0, availMb);
            freeMb = Math.Max(0, availMb - standbyMb);
        }

        double standbyPct = totalMb > 0 ? Math.Round(standbyMb * 100.0 / totalMb, 1) : 0;
        var (shouldRec, recText) = EvaluatePurgeRecommendation(totalMb, freeMb, standbyMb, storageClass, lowFreeRamWarningMb);

        return new MemoryStatusSnapshot
        {
            TotalMb = Math.Round(totalMb, 1),
            UsedMb = Math.Round(usedMb, 1),
            StandbyMb = Math.Round(standbyMb, 1),
            ModifiedMb = Math.Round(modifiedMb, 1),
            FreeMb = Math.Round(freeMb, 1),
            MemoryLoadPercent = (int)mem.dwMemoryLoad,
            StandbyPercent = standbyPct,
            ShouldRecommendPurge = shouldRec,
            RecommendationText = recText,
            CapturedAt = DateTimeOffset.Now
        };
    }

    /// <summary>
    /// Pure threshold policy (100% unit-testable):
    /// Recommends Standby Purge ONLY when Free RAM &lt; 1024 MB AND Standby &gt; 30% on SSD/NVMe.
    /// Never recommends purge on HDD-only systems due to disk reload penalty.
    /// </summary>
    public static (bool ShouldRecommend, string Reason) EvaluatePurgeRecommendation(
        double totalMb,
        double freeMb,
        double standbyMb,
        StorageMediaClass storageClass,
        double lowFreeRamWarningMb = 1024.0)
    {
        if (storageClass == StorageMediaClass.Hdd)
        {
            return (false, "HDD sistemde Standby önbelleğini temizlemek uygulamaların yavaş yeniden yüklenmesine yol açar — önerilmez.");
        }

        double standbyRatio = totalMb > 0 ? standbyMb / totalMb : 0;
        if (freeMb < lowFreeRamWarningMb && standbyRatio > 0.30)
        {
            return (true, $"Boş RAM eşik altında ({freeMb:F0} MB < {lowFreeRamWarningMb:F0} MB) ve Standby önbelleği yüksek (%{standbyRatio * 100:F0}) — oyun/ağır iş öncesi tek tıkla temizlik önerilir.");
        }

        return (false, "Bellek önbelleği sağlıklı (şu an temizlik gerekmiyor; isterseniz manuel olarak çalıştırabilirsiniz).");
    }

    public Task<(bool Success, MemoryStatusSnapshot Before, MemoryStatusSnapshot After, string Message)> PurgeStandbyListAsync(
        StorageMediaClass storageClass = StorageMediaClass.NVMe,
        LiveConsoleLogger? console = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var before = ReadMemoryStatus(storageClass);

            if (!AdminHelper.IsElevated())
            {
                string msg = "Standby önbelleğini temizlemek için Yönetici (UAC) yetkisi gereklidir.";
                console?.Log(ConsoleLogLevel.Warning, "MEMORY", msg);
                return (false, before, before, msg);
            }

            console?.Log(ConsoleLogLevel.Info, "MEMORY", $"Standby önbelleği temizleniyor (Önce: Boş {before.FreeMb:F0} MB, Standby {before.StandbyMb:F0} MB)...");
            if (!TryEnableProfileSingleProcessPrivilege())
            {
                string msg = "SeProfileSingleProcessPrivilege yetkisi etkinleştirilemedi.";
                console?.Log(ConsoleLogLevel.Error, "MEMORY", msg);
                return (false, before, before, msg);
            }

            int command = MemoryPurgeStandbyListCommand;
            int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
            if (status != 0)
            {
                string msg = $"NtSetSystemInformation başarısız (NTSTATUS=0x{status:X8}).";
                console?.Log(ConsoleLogLevel.Error, "MEMORY", msg);
                return (false, before, before, msg);
            }

            var after = ReadMemoryStatus(storageClass);
            double freedMb = Math.Max(0, before.StandbyMb - after.StandbyMb);
            string okMsg = $"Standby önbelleği temizlendi: {freedMb:F0} MB serbest bırakıldı (Boş RAM: {before.FreeMb:F0} MB → {after.FreeMb:F0} MB).";
            console?.Log(ConsoleLogLevel.Success, "MEMORY", okMsg);
            return (true, before, after, okMsg);
        }, ct);
    }

    private static bool TryQueryMemoryLists(out double freeMb, out double standbyMb, out double modifiedMb)
    {
        freeMb = standbyMb = modifiedMb = 0;
        int structSize = Marshal.SizeOf<SYSTEM_MEMORY_LIST_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(structSize);
        try
        {
            int status = NtQuerySystemInformation(SystemMemoryListInformation, ptr, structSize, out _);
            if (status != 0) return false;

            var info = Marshal.PtrToStructure<SYSTEM_MEMORY_LIST_INFORMATION>(ptr);
            double pageMb = Environment.SystemPageSize / (1024.0 * 1024.0);

            ulong standbyPages = 0;
            if (info.PageCountByPriority != null)
            {
                for (int i = 0; i < info.PageCountByPriority.Length; i++)
                    standbyPages += info.PageCountByPriority[i];
            }

            ulong freePages = (ulong)info.ZeroPageCount + (ulong)info.FreePageCount;
            ulong modPages = (ulong)info.ModifiedPageCount + (ulong)info.ModifiedNoWritePageCount;

            freeMb = freePages * pageMb;
            standbyMb = standbyPages * pageMb;
            modifiedMb = modPages * pageMb;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static bool TryEnableProfileSingleProcessPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
            return false;

        try
        {
            if (!LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out LUID luid))
                return false;

            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SE_PRIVILEGE_ENABLED
            };

            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }
}
