using System.Runtime.InteropServices;
using System.Text;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

public enum PowerPlanKind
{
    Unknown = 0,
    Balanced = 1,
    HighPerformance = 2,
    PowerSaver = 3,
    UltimatePerformance = 4,
    CustomOrOem = 5
}

public sealed record ActivePowerPlanInfo(
    SystemProbeStatus ProbeStatus,
    Guid? SchemeGuid,
    string FriendlyName,
    PowerPlanKind Kind)
{
    public string GuidString => SchemeGuid?.ToString("D") ?? string.Empty;
    public bool IsConfirmed => ProbeStatus == SystemProbeStatus.Confirmed && SchemeGuid.HasValue;

    public static ActivePowerPlanInfo Unavailable() =>
        new(SystemProbeStatus.Unavailable, null, string.Empty, PowerPlanKind.Unknown);
}

public interface IPowerPlanProvider
{
    ActivePowerPlanInfo GetActivePowerPlan();
    IReadOnlyList<PowerPlanInfo> EnumeratePowerPlans();
}

/// <summary>
/// Culture-independent Windows Power Plan inspector using Win32 powrprof.dll
/// (PowerGetActiveScheme, PowerReadFriendlyName, PowerEnumerate) + LocalFree.
/// Classifies standard Windows power plans strictly by stable Windows Power Scheme GUIDs
/// (~0.1 ms, zero child process, immune to Turkish/German/Arabic/CJK OS localization).
/// </summary>
public sealed class PowerPlanService : IPowerPlanProvider
{
    // Stable Windows Power Scheme GUIDs (documented Microsoft standard GUIDs)
    public static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid PowerSaverGuid = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid UltimatePerformanceGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    private const uint ErrorSuccess = 0;
    private const uint ErrorMoreData = 234;
    private const uint ErrorNoMoreItems = 259;
    private const uint AccessScheme = 16;

    public static PowerPlanService Default { get; } = new();

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", SetLastError = false)]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        IntPtr buffer,
        ref uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    /// <summary>
    /// Classifies a Windows Power Scheme strictly by its stable GUID (never by localized display text).
    /// </summary>
    public static PowerPlanKind ClassifySchemeGuid(Guid schemeGuid)
    {
        if (schemeGuid == Guid.Empty) return PowerPlanKind.Unknown;
        if (schemeGuid == BalancedGuid) return PowerPlanKind.Balanced;
        if (schemeGuid == HighPerformanceGuid) return PowerPlanKind.HighPerformance;
        if (schemeGuid == PowerSaverGuid) return PowerPlanKind.PowerSaver;
        if (schemeGuid == UltimatePerformanceGuid) return PowerPlanKind.UltimatePerformance;
        return PowerPlanKind.CustomOrOem;
    }

    public static PowerPlanKind ClassifySchemeGuid(string? guidText)
    {
        if (string.IsNullOrWhiteSpace(guidText)) return PowerPlanKind.Unknown;
        return Guid.TryParse(guidText.Trim().Trim('{', '}'), out var parsed)
            ? ClassifySchemeGuid(parsed)
            : PowerPlanKind.Unknown;
    }

    public static string FormatKindLabel(PowerPlanKind kind) => kind switch
    {
        PowerPlanKind.Balanced => "Balanced",
        PowerPlanKind.HighPerformance => "HighPerformance",
        PowerPlanKind.PowerSaver => "PowerSaver",
        PowerPlanKind.UltimatePerformance => "UltimatePerformance",
        PowerPlanKind.CustomOrOem => "Custom/OEM",
        _ => "Unknown"
    };

    public ActivePowerPlanInfo GetActivePowerPlan()
    {
        IntPtr guidPtr = IntPtr.Zero;
        try
        {
            uint res = PowerGetActiveScheme(IntPtr.Zero, out guidPtr);
            if (res != ErrorSuccess || guidPtr == IntPtr.Zero)
                return ActivePowerPlanInfo.Unavailable();

            Guid activeGuid = Marshal.PtrToStructure<Guid>(guidPtr);
            if (activeGuid == Guid.Empty)
                return ActivePowerPlanInfo.Unavailable();

            string friendlyName = ReadFriendlyName(activeGuid);
            var kind = ClassifySchemeGuid(activeGuid);
            return new ActivePowerPlanInfo(SystemProbeStatus.Confirmed, activeGuid, friendlyName, kind);
        }
        catch
        {
            return ActivePowerPlanInfo.Unavailable();
        }
        finally
        {
            if (guidPtr != IntPtr.Zero)
                LocalFree(guidPtr);
        }
    }

    public IReadOnlyList<PowerPlanInfo> EnumeratePowerPlans()
    {
        var list = new List<PowerPlanInfo>();
        var active = GetActivePowerPlan();

        try
        {
            uint guidSize = (uint)Marshal.SizeOf<Guid>();
            IntPtr buffer = Marshal.AllocHGlobal((int)guidSize);
            try
            {
                for (uint index = 0; index < 128; index++)
                {
                    uint size = guidSize;
                    uint res = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                    if (res == ErrorNoMoreItems)
                        break;
                    if (res != ErrorSuccess)
                        break;

                    Guid schemeGuid = Marshal.PtrToStructure<Guid>(buffer);
                    string name = ReadFriendlyName(schemeGuid);
                    if (string.IsNullOrWhiteSpace(name))
                        name = FormatKindLabel(ClassifySchemeGuid(schemeGuid));

                    list.Add(new PowerPlanInfo
                    {
                        Guid = schemeGuid.ToString("D"),
                        Name = name,
                        IsActive = active.SchemeGuid.HasValue && active.SchemeGuid.Value == schemeGuid
                    });
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch { }

        return list;
    }

    private static string ReadFriendlyName(Guid schemeGuid)
    {
        try
        {
            uint size = 0;
            uint queryRes = PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
            if ((queryRes != ErrorSuccess && queryRes != ErrorMoreData) || size == 0 || size > 65536)
                return string.Empty;

            IntPtr buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                uint readRes = PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref size);
                if (readRes != ErrorSuccess || size == 0)
                    return string.Empty;

                byte[] bytes = new byte[size];
                Marshal.Copy(buffer, bytes, 0, (int)size);
                return Encoding.Unicode.GetString(bytes).TrimEnd('\0').Trim();
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return string.Empty;
        }
    }
}
