using Microsoft.Win32;
using SentinelDriver.Core.Models;
using SentinelDriver.Core.Services;
using Xunit;

namespace SentinelDriver.Tests;

public sealed class MsiModeAndRegistryBackupTests
{
    private sealed class InMemoryRegistryAccessor : IRegistryAccessor
    {
        private readonly Dictionary<string, (RegistryValueKind Kind, object Value)> _store = new(StringComparer.OrdinalIgnoreCase);
        public List<string> DeletedKeys { get; } = new();

        private static string KeyOf(string hive, string path, string name) => $"{hive}\\{path}::{name}";

        public void Seed(string hive, string path, string name, object value, RegistryValueKind kind)
            => _store[KeyOf(hive, path, name)] = (kind, value);

        public (bool Existed, RegistryValueKind Kind, object? Value) ReadValue(string hive, string subKeyPath, string valueName)
        {
            if (_store.TryGetValue(KeyOf(hive, subKeyPath, valueName), out var entry))
                return (true, entry.Kind, entry.Value);
            return (false, RegistryValueKind.Unknown, null);
        }

        public void WriteValue(string hive, string subKeyPath, string valueName, object value, RegistryValueKind kind)
            => _store[KeyOf(hive, subKeyPath, valueName)] = (kind, value);

        public void DeleteValue(string hive, string subKeyPath, string valueName)
        {
            string k = KeyOf(hive, subKeyPath, valueName);
            DeletedKeys.Add(k);
            _store.Remove(k);
        }
    }

    [Theory]
    [InlineData("AMD USB 3.10 eXtensible Host Controller", "VEN_1022&DEV_15E0", "PCI\\VEN_1022&DEV_15E0&CC_0C0330", "USB", "USBXHCI", "1022", "15E0", "0C0330")]
    [InlineData("ASMedia USB 3.1 eXtensible Host Controller", "VEN_1B21&DEV_43D5", "PCI\\VEN_1B21&DEV_43D5&CC_0C0330", "USB", "USBXHCI", "1B21", "43D5", "0C0330")]
    [InlineData("AMD AM4 USB 3.10 Host Controller", "VEN_1022&DEV_145C", "PCI\\VEN_1022&DEV_145C", "USB", "USBXHCI", "1022", "145C", "0C0330")]
    [InlineData("Standard Keyboard Class", "DEV_0001", "kbdclass", "Keyboard", "kbdclass", "0000", "0001", "0900")]
    public void ClassifyDeviceRisk_LocksHighRiskUsbXhciAsmediaAmdAm4AndKbdclass(
        string name, string hwKey, string combined, string cls, string svc, string ven, string dev, string cc)
    {
        var (risk, _, reason) = MsiModeService.ClassifyDeviceRisk(name, hwKey, combined, cls, svc, ven, dev, cc);

        Assert.Equal(MsiRiskLevel.HighRiskLocked, risk);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4070 Laptop GPU", "VEN_10DE&DEV_2820", "PCI\\VEN_10DE&DEV_2820&CC_030000", "Display", "nvlddmkm", "10DE", "2820", "030000")]
    [InlineData("Realtek PCIe GbE Family Controller", "VEN_10EC&DEV_8168", "PCI\\VEN_10EC&DEV_8168&CC_020000", "Net", "rtcx21x64", "10EC", "8168", "020000")]
    [InlineData("Standard NVM Express Controller", "VEN_144D&DEV_A80A", "PCI\\VEN_144D&DEV_A80A&CC_010802", "SCSIAdapter", "stornvme", "144D", "A80A", "010802")]
    public void ClassifyDeviceRisk_MarksDiscreteGpuNicAndNvmeAsSafeRecommended(
        string name, string hwKey, string combined, string cls, string svc, string ven, string dev, string cc)
    {
        var (risk, _, _) = MsiModeService.ClassifyDeviceRisk(name, hwKey, combined, cls, svc, ven, dev, cc);
        Assert.Equal(MsiRiskLevel.SafeRecommended, risk);
    }

    [Theory]
    [InlineData("AMD Radeon(TM) 780M Graphics", "VEN_1002&DEV_15BF", "PCI\\VEN_1002&DEV_15BF&CC_030000", "Display", "amdwddmg", "1002", "15BF", "030000")]
    [InlineData("High Definition Audio Controller", "VEN_1022&DEV_15E3", "PCI\\VEN_1022&DEV_15E3&CC_040300", "System", "HDAudBus", "1022", "15E3", "040300")]
    public void ClassifyDeviceRisk_MarksIntegratedGpuAndAudioAsCaution(
        string name, string hwKey, string combined, string cls, string svc, string ven, string dev, string cc)
    {
        var (risk, _, _) = MsiModeService.ClassifyDeviceRisk(name, hwKey, combined, cls, svc, ven, dev, cc);
        Assert.Equal(MsiRiskLevel.Caution, risk);
    }

    [Fact]
    public void RegistryBackupService_RollbackDeletesNewlyCreatedValuesWhenExistedIsFalseAndRestoresPreviousValues()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SentinelDriverTests_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var fakeReg = new InMemoryRegistryAccessor();
            // Seed an existing value (SystemResponsiveness = 20), leave DevicePriority ABSENT (existed == false)
            fakeReg.Seed("HKLM", @"SOFTWARE\Test\MMCSS", "SystemResponsiveness", 20, RegistryValueKind.DWord);

            var backupSvc = new RegistryBackupService(fakeReg, tempDir);

            var snap = backupSvc.ApplyWithAtomicBackup("Unit Test Atomic Snapshot", new[]
            {
                new RegistryBackupService.PendingRegistryWrite("HKLM", @"SOFTWARE\Test\MMCSS", "SystemResponsiveness", 10, RegistryValueKind.DWord),
                new RegistryBackupService.PendingRegistryWrite("HKLM", @"SYSTEM\Test\PCI\Affinity Policy", "DevicePriority", 3, RegistryValueKind.DWord)
            });

            Assert.Equal(2, snap.RegistryChanges.Count);
            Assert.True(snap.RegistryChanges[0].Existed);
            Assert.Equal("20", snap.RegistryChanges[0].PreviousValue);
            Assert.False(snap.RegistryChanges[1].Existed);
            Assert.Null(snap.RegistryChanges[1].PreviousValue);

            // Confirm writes were applied
            Assert.Equal(10, fakeReg.ReadValue("HKLM", @"SOFTWARE\Test\MMCSS", "SystemResponsiveness").Value);
            Assert.True(fakeReg.ReadValue("HKLM", @"SYSTEM\Test\PCI\Affinity Policy", "DevicePriority").Existed);

            // Rollback!
            var rolled = backupSvc.RollbackSnapshot(snap);
            Assert.True(rolled.IsRolledBack);

            // Existing value must be restored to 20
            var restored = fakeReg.ReadValue("HKLM", @"SOFTWARE\Test\MMCSS", "SystemResponsiveness");
            Assert.True(restored.Existed);
            Assert.Equal(20, restored.Value);

            // Previously non-existent value MUST be deleted (not left behind!)
            var deleted = fakeReg.ReadValue("HKLM", @"SYSTEM\Test\PCI\Affinity Policy", "DevicePriority");
            Assert.False(deleted.Existed);
            Assert.Contains(@"HKLM\SYSTEM\Test\PCI\Affinity Policy::DevicePriority", fakeReg.DeletedKeys);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
