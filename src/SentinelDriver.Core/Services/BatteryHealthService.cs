using System.Management;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Safe, read-only laptop battery health reader (Win32_Battery + root\WMI BatteryStaticData /
/// BatteryFullChargedCapacity / BatteryCycleCount). Returns IsPresent=false cleanly on desktops.
/// </summary>
public sealed class BatteryHealthService
{
    public Task<BatteryHealthInfo> InspectBatteryAsync(CancellationToken ct = default)
        => Task.Run(() => InspectBatteryInternal(ct), ct);

    private BatteryHealthInfo InspectBatteryInternal(CancellationToken ct)
    {
        try
        {
            string name = string.Empty;
            int chargePct = 0;
            bool onAc = false;
            uint? designCap = null;
            bool found = false;

            using (var s = new ManagementObjectSearcher("SELECT Name, BatteryStatus, EstimatedChargeRemaining, DesignCapacity FROM Win32_Battery"))
            using (var col = s.Get())
            {
                foreach (ManagementBaseObject item in col)
                {
                    using (item)
                    {
                        ct.ThrowIfCancellationRequested();
                        found = true;
                        name = item["Name"]?.ToString()?.Trim() ?? "Primary Battery";
                        if (item["EstimatedChargeRemaining"] != null)
                            chargePct = Convert.ToInt32(item["EstimatedChargeRemaining"]);
                        if (item["BatteryStatus"] != null)
                        {
                            int st = Convert.ToInt32(item["BatteryStatus"]);
                            onAc = st is 2 or 6 or 7 or 8 or 9;
                        }
                        if (item["DesignCapacity"] != null)
                        {
                            uint dc = Convert.ToUInt32(item["DesignCapacity"]);
                            if (dc > 0) designCap = dc;
                        }
                        break;
                    }
                }
            }

            if (!found)
                return new BatteryHealthInfo { IsPresent = false };

            uint? fullCharged = null;
            uint? cycleCount = null;

            try
            {
                var wmiScope = new ManagementScope(@"\\.\root\WMI");
                wmiScope.Connect();

                if (!designCap.HasValue)
                    designCap = ReadWmiUInt32(wmiScope, "SELECT DesignedCapacity FROM BatteryStaticData", "DesignedCapacity");

                fullCharged = ReadWmiUInt32(wmiScope, "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", "FullChargedCapacity");
                cycleCount = ReadWmiUInt32(wmiScope, "SELECT CycleCount FROM BatteryCycleCount", "CycleCount");
            }
            catch { }

            double? healthPct = (designCap.HasValue && designCap.Value > 0 && fullCharged.HasValue && fullCharged.Value > 0)
                ? Math.Round(Math.Clamp(fullCharged.Value * 100.0 / designCap.Value, 1.0, 105.0), 1)
                : null;

            string status = BuildBatterySummary(chargePct, onAc, healthPct, fullCharged, designCap, cycleCount);

            return new BatteryHealthInfo
            {
                IsPresent = true,
                DeviceName = name,
                ChargePercent = chargePct,
                IsOnAcPower = onAc,
                DesignCapacityMwh = designCap,
                FullChargedCapacityMwh = fullCharged,
                HealthPercent = healthPct,
                CycleCount = cycleCount,
                StatusText = status
            };
        }
        catch
        {
            return new BatteryHealthInfo { IsPresent = false };
        }
    }

    public static string BuildBatterySummary(
        int chargePercent,
        bool isOnAc,
        double? healthPercent,
        uint? fullChargedMwh,
        uint? designMwh,
        uint? cycleCount)
    {
        var parts = new List<string>
        {
            $"Şarj: %{chargePercent} ({(isOnAc ? "Prizde" : "Pilde")})"
        };
        if (healthPercent.HasValue)
            parts.Add($"Pil Sağlığı: %{healthPercent.Value:F1}");
        if (fullChargedMwh.HasValue && fullChargedMwh.Value > 0)
        {
            parts.Add(designMwh.HasValue && designMwh.Value > 0
                ? $"Kapasite: {fullChargedMwh.Value:N0} / {designMwh.Value:N0} mWh"
                : $"Tam Şarj Kapasitesi: {fullChargedMwh.Value:N0} mWh");
        }
        if (cycleCount.HasValue)
            parts.Add($"Döngü: {cycleCount.Value}");

        return string.Join(" · ", parts);
    }

    private static uint? ReadWmiUInt32(ManagementScope scope, string query, string propertyName)
    {
        try
        {
            using var s = new ManagementObjectSearcher(scope, new ObjectQuery(query));
            using var col = s.Get();
            foreach (ManagementBaseObject item in col)
            {
                using (item)
                {
                    if (item[propertyName] != null)
                        return Convert.ToUInt32(item[propertyName]);
                }
            }
        }
        catch { }
        return null;
    }
}
