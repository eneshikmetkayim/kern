using System.Buffers.Binary;
using System.Management;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SentinelDriver.Core.Models;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Driverless S.M.A.R.T. and Storage Health reader (ZERO kernel drivers / ZERO WinRing0).
/// - Primary NVMe path: native Win32 IOCTL_STORAGE_QUERY_PROPERTY (ProtocolTypeNvme, Log Page 0x02).
/// - Fallback & SATA/HDD path: root\Microsoft\Windows\Storage MSFT_PhysicalDisk + MSFT_StorageReliabilityCounter.
/// </summary>
public sealed class StorageHealthService
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;

    private const uint StorageDeviceProtocolSpecificProperty = 49;
    private const uint PropertyStandardQuery = 0;
    private const uint ProtocolTypeNvme = 3;
    private const uint NvmeDataTypeLogPage = 2;
    private const uint NvmeLogPageHealthInfo = 0x02;

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROTOCOL_SPECIFIC_DATA
    {
        public uint ProtocolType;
        public uint DataType;
        public uint ProtocolDataRequestValue;
        public uint ProtocolDataRequestSubValue;
        public uint ProtocolDataOffset;
        public uint ProtocolDataLength;
        public uint FixedProtocolReturnData;
        public uint ProtocolDataRequestSubValue2;
        public uint ProtocolDataRequestSubValue3;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY_PROTOCOL
    {
        public uint PropertyId;
        public uint QueryType;
        public STORAGE_PROTOCOL_SPECIFIC_DATA ProtocolSpecific;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[] lpInBuffer,
        int nInBufferSize,
        byte[] lpOutBuffer,
        int nOutBufferSize,
        out int lpBytesReturned,
        IntPtr lpOverlapped);

    public sealed record NvmeSmartLogParsed(
        byte CriticalWarning,
        int CompositeTemperatureC,
        int AvailableSparePercent,
        int AvailableSpareThresholdPercent,
        int PercentageUsed,
        int RemainingLifePercent,
        ulong DataUnitsRead,
        ulong DataUnitsWritten,
        double TotalBytesReadTb,
        double TotalBytesWrittenTb,
        ulong PowerCycles,
        ulong PowerOnHours,
        ulong UnsafeShutdowns,
        ulong MediaErrors);

    /// <summary>
    /// Pure NVMe 1.4 SMART / Health Information Log Page (02h) 512-byte binary parser (100% unit-testable).
    /// </summary>
    public static NvmeSmartLogParsed ParseNvmeSmartLogPage02(ReadOnlySpan<byte> logPage)
    {
        if (logPage.Length < 176)
            throw new ArgumentException($"NVMe Log Page 02h en az 176 bayt olmalıdır (alınan: {logPage.Length}).");

        byte criticalWarning = logPage[0];
        ushort tempKelvin = BinaryPrimitives.ReadUInt16LittleEndian(logPage.Slice(1, 2));
        int tempC = tempKelvin >= 200 ? tempKelvin - 273 : 0;
        int availSpare = logPage[3];
        int spareThresh = logPage[4];
        int pctUsed = logPage[5];
        int remainingLife = Math.Clamp(100 - pctUsed, 0, 100);

        BigInteger unitsReadBig = ReadUInt128LE(logPage.Slice(32, 16));
        BigInteger unitsWrittenBig = ReadUInt128LE(logPage.Slice(48, 16));
        BigInteger powerCyclesBig = ReadUInt128LE(logPage.Slice(112, 16));
        BigInteger powerOnHoursBig = ReadUInt128LE(logPage.Slice(128, 16));
        BigInteger unsafeShutdownsBig = ReadUInt128LE(logPage.Slice(144, 16));
        BigInteger mediaErrorsBig = ReadUInt128LE(logPage.Slice(160, 16));

        // NVMe spec: 1 Data Unit = 1,000 * 512 bytes = 512,000 bytes
        double readTb = Math.Round((double)unitsReadBig * 512000.0 / 1_000_000_000_000.0, 2);
        double writtenTb = Math.Round((double)unitsWrittenBig * 512000.0 / 1_000_000_000_000.0, 2);

        return new NvmeSmartLogParsed(
            CriticalWarning: criticalWarning,
            CompositeTemperatureC: tempC,
            AvailableSparePercent: availSpare,
            AvailableSpareThresholdPercent: spareThresh,
            PercentageUsed: pctUsed,
            RemainingLifePercent: remainingLife,
            DataUnitsRead: ClampToUInt64(unitsReadBig),
            DataUnitsWritten: ClampToUInt64(unitsWrittenBig),
            TotalBytesReadTb: readTb,
            TotalBytesWrittenTb: writtenTb,
            PowerCycles: ClampToUInt64(powerCyclesBig),
            PowerOnHours: ClampToUInt64(powerOnHoursBig),
            UnsafeShutdowns: ClampToUInt64(unsafeShutdownsBig),
            MediaErrors: ClampToUInt64(mediaErrorsBig));
    }

    public Task<IReadOnlyList<DiskHealthInfo>> InspectDisksAsync(
        int tempWarningCelsius = 65,
        int wearWarningPercent = 80,
        CancellationToken ct = default)
        => Task.Run(() => InspectDisksInternal(tempWarningCelsius, wearWarningPercent, ct), ct);

    private IReadOnlyList<DiskHealthInfo> InspectDisksInternal(
        int tempWarningCelsius,
        int wearWarningPercent,
        CancellationToken ct)
    {
        var results = new List<DiskHealthInfo>();
        try
        {
            var scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Storage");
            scope.Connect();

            using var searcher = new ManagementObjectSearcher(
                scope,
                new ObjectQuery("SELECT DeviceId, FriendlyName, MediaType, BusType, HealthStatus, Size, ObjectId FROM MSFT_PhysicalDisk"));
            using var collection = searcher.Get();

            foreach (ManagementBaseObject item in collection)
            {
                using (item)
                {
                    ct.ThrowIfCancellationRequested();
                    if (item is not ManagementObject diskObj) continue;

                    int busType = Convert.ToInt32(diskObj["BusType"] ?? 0);
                    if (busType == 15) continue; // Skip File-Backed Virtual Disks (e.g., WSL/VHDX)

                    int deviceId = int.TryParse(diskObj["DeviceId"]?.ToString(), out int idx) ? idx : -1;
                    string friendlyName = diskObj["FriendlyName"]?.ToString()?.Trim() ?? $"Disk {deviceId}";
                    int mediaType = Convert.ToInt32(diskObj["MediaType"] ?? 0);
                    int healthCode = Convert.ToInt32(diskObj["HealthStatus"] ?? 0);
                    ulong sizeBytes = Convert.ToUInt64(diskObj["Size"] ?? 0UL);
                    double sizeGb = Math.Round(sizeBytes / 1_000_000_000.0, 0);

                    var mediaClass = ResolveMediaClass(busType, mediaType);
                    string busLabel = busType switch
                    {
                        17 => "NVMe",
                        11 => "SATA",
                        7 => "USB",
                        10 => "SAS",
                        _ => mediaClass.ToString()
                    };

                    string baseHealth = healthCode switch
                    {
                        0 => "Sağlıklı",
                        1 => "Uyarı",
                        2 => "Sorunlu",
                        _ => "Bilinmiyor"
                    };

                    // 1. Try native NVMe IOCTL_STORAGE_QUERY_PROPERTY (Log Page 0x02) for NVMe drives
                    NvmeSmartLogParsed? nvmeSmart = null;
                    if (mediaClass == StorageMediaClass.NVMe && deviceId >= 0)
                        nvmeSmart = TryReadNvmeSmartLogPage02(deviceId);

                    if (nvmeSmart != null)
                    {
                        var (isWarn, warnReason) = EvaluateDiskWarning(
                            nvmeSmart.CriticalWarning,
                            nvmeSmart.PercentageUsed,
                            nvmeSmart.CompositeTemperatureC,
                            healthCode,
                            tempWarningCelsius,
                            wearWarningPercent);

                        results.Add(new DiskHealthInfo
                        {
                            DeviceIndex = deviceId,
                            FriendlyName = friendlyName,
                            MediaClass = mediaClass,
                            BusTypeLabel = busLabel,
                            SizeGb = sizeGb,
                            HealthStatus = isWarn ? "Uyarı" : baseHealth,
                            TelemetrySource = "NVMe Native IOCTL (Log 02h)",
                            TemperatureC = nvmeSmart.CompositeTemperatureC,
                            WearPercent = nvmeSmart.PercentageUsed,
                            RemainingLifePercent = nvmeSmart.RemainingLifePercent,
                            AvailableSparePercent = nvmeSmart.AvailableSparePercent,
                            AvailableSpareThresholdPercent = nvmeSmart.AvailableSpareThresholdPercent,
                            DataUnitsRead = nvmeSmart.DataUnitsRead,
                            DataUnitsWritten = nvmeSmart.DataUnitsWritten,
                            TotalBytesReadTb = nvmeSmart.TotalBytesReadTb,
                            TotalBytesWrittenTb = nvmeSmart.TotalBytesWrittenTb,
                            PowerOnHours = nvmeSmart.PowerOnHours,
                            PowerCycles = nvmeSmart.PowerCycles,
                            UnsafeShutdowns = nvmeSmart.UnsafeShutdowns,
                            MediaErrors = nvmeSmart.MediaErrors,
                            CriticalWarningFlags = nvmeSmart.CriticalWarning,
                            IsWarning = isWarn,
                            StatusBadge = isWarn ? "Uyarı" : $"Sağlıklı · %{nvmeSmart.RemainingLifePercent}",
                            WarningReason = warnReason
                        });
                        continue;
                    }

                    // 2. CIM Fallback (MSFT_StorageReliabilityCounter via association — works for SATA/HDD and non-admin NVMe)
                    var cim = TryReadCimReliabilityCounter(scope, diskObj["ObjectId"]?.ToString(), deviceId);
                    int? remLife = cim.Wear.HasValue ? Math.Clamp(100 - cim.Wear.Value, 0, 100) : null;
                    var (cimWarn, cimWarnReason) = EvaluateDiskWarning(0, cim.Wear, cim.TempC, healthCode, tempWarningCelsius, wearWarningPercent);

                    string badge = cimWarn
                        ? "Uyarı"
                        : (remLife.HasValue ? $"Sağlıklı · %{remLife.Value}" : baseHealth);

                    results.Add(new DiskHealthInfo
                    {
                        DeviceIndex = deviceId,
                        FriendlyName = friendlyName,
                        MediaClass = mediaClass,
                        BusTypeLabel = busLabel,
                        SizeGb = sizeGb,
                        HealthStatus = cimWarn ? "Uyarı" : baseHealth,
                        TelemetrySource = cim.HasData ? "Windows Storage CIM" : "Windows PhysicalDisk (Temel)",
                        TemperatureC = cim.TempC,
                        TemperatureMaxC = cim.TempMaxC,
                        WearPercent = cim.Wear,
                        RemainingLifePercent = remLife,
                        PowerOnHours = cim.PowerOnHours,
                        MediaErrors = cim.Errors,
                        IsWarning = cimWarn,
                        StatusBadge = badge,
                        WarningReason = cimWarnReason
                    });
                }
            }
        }
        catch { }

        return results.OrderBy(d => d.DeviceIndex).ToList();
    }

    public static (bool IsWarning, string Reason) EvaluateDiskWarning(
        byte criticalWarning,
        int? wearPercent,
        int? tempC,
        int windowsHealthStatusCode,
        int tempWarningCelsius = 65,
        int wearWarningPercent = 80)
    {
        var reasons = new List<string>();
        if (criticalWarning != 0)
            reasons.Add($"NVMe Kritik Uyarı Bayrağı (0x{criticalWarning:X2})");
        if (wearPercent.HasValue && wearPercent.Value >= wearWarningPercent)
            reasons.Add($"Yüksek aşınma (%{wearPercent.Value} >= %{wearWarningPercent})");
        if (tempC.HasValue && tempC.Value >= tempWarningCelsius)
            reasons.Add($"Yüksek sıcaklık ({tempC.Value} °C >= {tempWarningCelsius} °C)");
        if (windowsHealthStatusCode != 0)
            reasons.Add($"Windows disk sağlık uyarısı (Kod {windowsHealthStatusCode})");

        return (reasons.Count > 0, string.Join(" · ", reasons));
    }

    private static NvmeSmartLogParsed? TryReadNvmeSmartLogPage02(int physicalDriveIndex)
    {
        try
        {
            string path = $@"\\.\PhysicalDrive{physicalDriveIndex}";
            // Request minimal access first (0 = query attributes/IOCTL metadata where permitted, fallback GENERIC_READ)
            using var handle = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid)
                return null;

            int protoSize = Marshal.SizeOf<STORAGE_PROTOCOL_SPECIFIC_DATA>();
            int queryHeaderSize = Marshal.SizeOf<STORAGE_PROPERTY_QUERY_PROTOCOL>();
            int totalBufferSize = queryHeaderSize + 512;

            var query = new STORAGE_PROPERTY_QUERY_PROTOCOL
            {
                PropertyId = StorageDeviceProtocolSpecificProperty,
                QueryType = PropertyStandardQuery,
                ProtocolSpecific = new STORAGE_PROTOCOL_SPECIFIC_DATA
                {
                    ProtocolType = ProtocolTypeNvme,
                    DataType = NvmeDataTypeLogPage,
                    ProtocolDataRequestValue = NvmeLogPageHealthInfo,
                    ProtocolDataRequestSubValue = 0,
                    ProtocolDataOffset = (uint)protoSize,
                    ProtocolDataLength = 512
                }
            };

            byte[] buffer = new byte[totalBufferSize];
            IntPtr tmp = Marshal.AllocHGlobal(queryHeaderSize);
            try
            {
                Marshal.StructureToPtr(query, tmp, false);
                Marshal.Copy(tmp, buffer, 0, queryHeaderSize);
            }
            finally
            {
                Marshal.FreeHGlobal(tmp);
            }

            if (!DeviceIoControl(handle, IOCTL_STORAGE_QUERY_PROPERTY, buffer, buffer.Length, buffer, buffer.Length, out int bytesReturned, IntPtr.Zero))
                return null;

            if (bytesReturned < 8 + protoSize + 176)
                return null;

            // STORAGE_PROTOCOL_DATA_DESCRIPTOR: Version (4) + Size (4) + STORAGE_PROTOCOL_SPECIFIC_DATA (40)
            // ProtocolDataOffset is at byte 8 + 16 = 24, relative to the start of STORAGE_PROTOCOL_SPECIFIC_DATA (offset 8)
            uint returnedDataOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8 + 16, 4));
            uint returnedDataLength = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(8 + 20, 4));
            int payloadStart = 8 + (int)returnedDataOffset;

            if (payloadStart < 8 || returnedDataLength < 176 || payloadStart + 176 > buffer.Length)
                return null;

            return ParseNvmeSmartLogPage02(buffer.AsSpan(payloadStart, (int)Math.Min(returnedDataLength, (uint)(buffer.Length - payloadStart))));
        }
        catch
        {
            return null;
        }
    }

    private static (bool HasData, int? TempC, int? TempMaxC, int? Wear, ulong? PowerOnHours, ulong? Errors)
        TryReadCimReliabilityCounter(ManagementScope scope, string? objectId, int deviceId)
    {
        try
        {
            string query = !string.IsNullOrWhiteSpace(objectId)
                ? $"ASSOCIATORS OF {{MSFT_PhysicalDisk.ObjectId='{objectId.Replace("'", "''")}'}} WHERE ResultClass=MSFT_StorageReliabilityCounter"
                : $"SELECT * FROM MSFT_StorageReliabilityCounter WHERE DeviceId='{deviceId}'";

            using var s = new ManagementObjectSearcher(scope, new ObjectQuery(query));
            using var col = s.Get();
            foreach (ManagementBaseObject item in col)
            {
                using (item)
                {
                    int? temp = TryNullableInt(item["Temperature"]);
                    int? tempMax = TryNullableInt(item["TemperatureMax"]);
                    int? wear = TryNullableInt(item["Wear"]);
                    ulong? poh = TryNullableUlong(item["PowerOnHours"]);
                    ulong? err = TryNullableUlong(item["ReadErrorsTotal"]) ?? TryNullableUlong(item["WriteErrorsTotal"]);
                    bool hasAny = temp.HasValue || wear.HasValue || poh.HasValue;
                    return (hasAny, temp, tempMax, wear, poh, err);
                }
            }
        }
        catch { }

        return (false, null, null, null, null, null);
    }

    private static StorageMediaClass ResolveMediaClass(int busType, int mediaType)
    {
        if (busType == 15) return StorageMediaClass.Virtual;
        if (busType == 17) return StorageMediaClass.NVMe;
        if (mediaType == 4) return StorageMediaClass.SataSsd;
        if (mediaType == 3) return StorageMediaClass.Hdd;
        return StorageMediaClass.Unknown;
    }

    private static BigInteger ReadUInt128LE(ReadOnlySpan<byte> bytes16) =>
        new(bytes16, isUnsigned: true, isBigEndian: false);

    private static ulong ClampToUInt64(BigInteger val) =>
        val <= ulong.MaxValue ? (ulong)val : ulong.MaxValue;

    private static int? TryNullableInt(object? val)
    {
        if (val == null) return null;
        try { return Convert.ToInt32(val); } catch { return null; }
    }

    private static ulong? TryNullableUlong(object? val)
    {
        if (val == null) return null;
        try { return Convert.ToUInt64(val); } catch { return null; }
    }
}
