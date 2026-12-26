using System.Security;
using Microsoft.Win32;

namespace SentinelDriver.Core.Services;

/// <summary>
/// Explicit state of a Windows Registry value lookup so absent keys/values (OS default applies)
/// are strictly distinguished from explicit Present(0) values, and errors are NEVER silently
/// coerced into 0 or valid configuration defaults.
/// </summary>
public enum RegistryReadState
{
    Present,
    Missing,
    AccessDenied,
    InvalidType,
    ReadError
}

/// <summary>
/// Explicit state of a non-registry system-state probe (bcdedit, powercfg, WMI/CIM, fsutil).
/// </summary>
public enum SystemProbeStatus
{
    Confirmed,
    ElevationRequired,
    Unavailable,
    ParseError
}

public sealed record RegistryReadResult<T>
{
    public RegistryReadState State { get; init; } = RegistryReadState.Missing;
    public T? Value { get; init; }
    public RegistryValueKind? RawKind { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;

    public bool IsPresent => State == RegistryReadState.Present;
    public bool IsMissing => State == RegistryReadState.Missing;
    public bool IsConfirmed => State is RegistryReadState.Present or RegistryReadState.Missing;
    public bool IsUnreadable => State is RegistryReadState.AccessDenied or RegistryReadState.InvalidType or RegistryReadState.ReadError;

    public static RegistryReadResult<T> Present(T value, RegistryValueKind? kind = null) =>
        new() { State = RegistryReadState.Present, Value = value, RawKind = kind };

    public static RegistryReadResult<T> Missing() =>
        new() { State = RegistryReadState.Missing };

    public static RegistryReadResult<T> AccessDenied(string message = "") =>
        new() { State = RegistryReadState.AccessDenied, ErrorMessage = message };

    public static RegistryReadResult<T> InvalidType(RegistryValueKind? kind = null, string message = "") =>
        new() { State = RegistryReadState.InvalidType, RawKind = kind, ErrorMessage = message };

    public static RegistryReadResult<T> ReadError(string message = "") =>
        new() { State = RegistryReadState.ReadError, ErrorMessage = message };
}

public interface IRegistryStateReader
{
    RegistryReadResult<int> ReadDword(RegistryHive hive, string subKeyPath, string valueName);
    RegistryReadResult<string> ReadString(RegistryHive hive, string subKeyPath, string valueName);
    RegistryReadResult<bool> SubKeyExists(RegistryHive hive, string subKeyPath);
}

/// <summary>
/// Hardened read-only Windows Registry reader that preserves exact lookup states
/// (Present, Missing, AccessDenied, InvalidType, ReadError) and never mutates system state.
/// </summary>
public sealed class WindowsRegistryStateReader : IRegistryStateReader
{
    public static WindowsRegistryStateReader Default { get; } = new();

    private static RegistryKey OpenBaseKey(RegistryHive hive) => hive switch
    {
        RegistryHive.CurrentUser => Registry.CurrentUser,
        RegistryHive.LocalMachine => Registry.LocalMachine,
        _ => RegistryKey.OpenBaseKey(hive, RegistryView.Default)
    };

    public RegistryReadResult<int> ReadDword(RegistryHive hive, string subKeyPath, string valueName)
    {
        try
        {
            var root = OpenBaseKey(hive);
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            if (key == null)
                return RegistryReadResult<int>.Missing();

            object? raw = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw == null)
                return RegistryReadResult<int>.Missing();

            var kind = key.GetValueKind(valueName);
            if (kind == RegistryValueKind.DWord && raw is int intVal)
                return RegistryReadResult<int>.Present(intVal, kind);

            return RegistryReadResult<int>.InvalidType(kind, $"Expected REG_DWORD for '{valueName}', found {kind}.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return RegistryReadResult<int>.AccessDenied(ex.Message);
        }
        catch (SecurityException ex)
        {
            return RegistryReadResult<int>.AccessDenied(ex.Message);
        }
        catch (Exception ex)
        {
            return RegistryReadResult<int>.ReadError(ex.Message);
        }
    }

    public RegistryReadResult<string> ReadString(RegistryHive hive, string subKeyPath, string valueName)
    {
        try
        {
            var root = OpenBaseKey(hive);
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            if (key == null)
                return RegistryReadResult<string>.Missing();

            object? raw = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (raw == null)
                return RegistryReadResult<string>.Missing();

            var kind = key.GetValueKind(valueName);
            if ((kind is RegistryValueKind.String or RegistryValueKind.ExpandString) && raw is string strVal)
                return RegistryReadResult<string>.Present(strVal, kind);

            return RegistryReadResult<string>.InvalidType(kind, $"Expected REG_SZ/REG_EXPAND_SZ for '{valueName}', found {kind}.");
        }
        catch (UnauthorizedAccessException ex)
        {
            return RegistryReadResult<string>.AccessDenied(ex.Message);
        }
        catch (SecurityException ex)
        {
            return RegistryReadResult<string>.AccessDenied(ex.Message);
        }
        catch (Exception ex)
        {
            return RegistryReadResult<string>.ReadError(ex.Message);
        }
    }

    public RegistryReadResult<bool> SubKeyExists(RegistryHive hive, string subKeyPath)
    {
        try
        {
            var root = OpenBaseKey(hive);
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            return key != null
                ? RegistryReadResult<bool>.Present(true)
                : RegistryReadResult<bool>.Missing();
        }
        catch (UnauthorizedAccessException ex)
        {
            return RegistryReadResult<bool>.AccessDenied(ex.Message);
        }
        catch (SecurityException ex)
        {
            return RegistryReadResult<bool>.AccessDenied(ex.Message);
        }
        catch (Exception ex)
        {
            return RegistryReadResult<bool>.ReadError(ex.Message);
        }
    }
}
