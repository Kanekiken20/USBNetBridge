using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.UI.Services;

/// <summary>
/// Launches USBNetBridge.Engine.Cli.exe with on-demand UAC elevation (Verb="runas")
/// only when an operation requires Administrator privileges (Metric Lock / Firewall rules)
/// and the UI process is running asInvoker.
/// </summary>
public static class ElevatedCliHelper
{
    public static async Task<OperationResult> RunElevatedCommandAsync(string arguments, CancellationToken ct = default)
    {
        string cliPath = Path.Combine(AppContext.BaseDirectory, "USBNetBridge.Engine.Cli.exe");
        if (!File.Exists(cliPath))
        {
            return new OperationResult(
                false,
                "Elevated helper (USBNetBridge.Engine.Cli.exe) was not found in the application directory.",
                "CLI_MISSING",
                cliPath);
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = cliPath,
                Arguments = arguments,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using Process? process = Process.Start(psi);
            if (process is null)
            {
                return new OperationResult(false, "Failed to start elevated helper process.", "ELEVATION_START_FAILED");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            return process.ExitCode == 0
                ? new OperationResult(true, "Elevated operation completed successfully.")
                : new OperationResult(false, $"Elevated command exited with code {process.ExitCode}.", "ELEVATION_EXIT_NONZERO");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new OperationResult(false, "Administrator permission was cancelled (UAC prompt declined).", "UAC_CANCELLED");
        }
        catch (OperationCanceledException)
        {
            return new OperationResult(false, "Elevated operation timed out or was cancelled.", "ELEVATION_TIMEOUT");
        }
        catch (Exception ex)
        {
            return new OperationResult(false, $"Elevated operation failed: {ex.Message}", "ELEVATION_ERROR");
        }
    }
}
