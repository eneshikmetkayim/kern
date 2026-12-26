using System.ComponentModel;
using System.Diagnostics;

namespace SentinelDriver.Core.Services;

public enum ElevationRelaunchOutcome
{
    AlreadyElevated,
    Launched,
    CancelledByUser,
    Failed
}

public sealed record ElevationRelaunchResult(
    ElevationRelaunchOutcome Outcome,
    int? LaunchedProcessId = null,
    int? NativeErrorCode = null,
    string? ErrorMessage = null)
{
    public bool DidLaunch => Outcome == ElevationRelaunchOutcome.Launched;
    public bool WasCancelledByUser => Outcome == ElevationRelaunchOutcome.CancelledByUser;
}

/// <summary>
/// Abstraction around ShellExecute "runas" process launch so elevation handoff and UAC cancellation
/// (Win32 ERROR_CANCELLED = 1223) can be deterministically verified in unit tests.
/// </summary>
public interface IElevatedProcessStarter
{
    /// <summary>
    /// Attempts to start an elevated process.
    /// Returns a positive PID ONLY when a live elevated process handle was returned by the OS;
    /// returns null if Process.Start returned null or exited immediately.
    /// Throws Win32Exception (NativeErrorCode == 1223) when the user declines Windows UAC.
    /// </summary>
    int? StartElevatedProcess(ProcessStartInfo startInfo);
}

public sealed class DefaultElevatedProcessStarter : IElevatedProcessStarter
{
    public static DefaultElevatedProcessStarter Instance { get; } = new();

    public int? StartElevatedProcess(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo);
        if (process == null)
            return null;

        try
        {
            if (process.HasExited)
                return null;
            return process.Id > 0 ? process.Id : null;
        }
        catch (Win32Exception)
        {
            // When a standard-integrity process launches an elevated child via ShellExecute "runas",
            // querying HasExited on the higher-integrity process handle can throw Win32Exception (Access Denied)
            // even though the elevated process genuinely launched. The PID remains valid on the handle.
            try
            {
                return process.Id > 0 ? process.Id : null;
            }
            catch
            {
                return null;
            }
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// Safe UAC elevation relaunch coordinator.
/// Guarantees that the running standard-mode KERN window is NEVER shut down when the user declines
/// Windows UAC (ERROR_CANCELLED = 1223), when Process.Start returns null, or when any launch error occurs.
/// </summary>
public sealed class ElevationRelaunchService
{
    public const int Win32ErrorCancelled = 1223;

    public static ElevationRelaunchService Default { get; } = new();

    private readonly Func<bool> _isElevated;
    private readonly Func<string?> _getProcessPath;
    private readonly IElevatedProcessStarter _processStarter;

    public ElevationRelaunchService(
        Func<bool>? isElevated = null,
        Func<string?>? getProcessPath = null,
        IElevatedProcessStarter? processStarter = null)
    {
        _isElevated = isElevated ?? AdminHelper.IsElevated;
        _getProcessPath = getProcessPath ?? (() => Environment.ProcessPath);
        _processStarter = processStarter ?? DefaultElevatedProcessStarter.Instance;
    }

    public ElevationRelaunchResult TryRelaunchAsAdministrator(
        Action? shutdownCurrentProcess,
        string? arguments = null)
    {
        if (_isElevated())
            return new ElevationRelaunchResult(ElevationRelaunchOutcome.AlreadyElevated);

        string? exePath = _getProcessPath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new ElevationRelaunchResult(
                ElevationRelaunchOutcome.Failed,
                ErrorMessage: "Executable path could not be resolved.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments ?? string.Empty,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            UseShellExecute = true,
            Verb = "runas"
        };

        try
        {
            int? pid = _processStarter.StartElevatedProcess(psi);
            if (!pid.HasValue || pid.Value <= 0)
            {
                return new ElevationRelaunchResult(
                    ElevationRelaunchOutcome.Failed,
                    ErrorMessage: "Elevated launch did not return a live process handle.");
            }

            // ONLY shut down the current standard-mode instance AFTER the elevated process genuinely started!
            shutdownCurrentProcess?.Invoke();
            return new ElevationRelaunchResult(ElevationRelaunchOutcome.Launched, LaunchedProcessId: pid.Value);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Win32ErrorCancelled)
        {
            // User clicked "No" / Cancel on the Windows UAC consent prompt — keep standard mode open and focused!
            return new ElevationRelaunchResult(
                ElevationRelaunchOutcome.CancelledByUser,
                NativeErrorCode: ex.NativeErrorCode,
                ErrorMessage: ex.Message);
        }
        catch (Win32Exception ex)
        {
            return new ElevationRelaunchResult(
                ElevationRelaunchOutcome.Failed,
                NativeErrorCode: ex.NativeErrorCode,
                ErrorMessage: ex.Message);
        }
        catch (Exception ex)
        {
            return new ElevationRelaunchResult(
                ElevationRelaunchOutcome.Failed,
                ErrorMessage: ex.Message);
        }
    }
}
