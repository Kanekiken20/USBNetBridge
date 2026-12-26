using System;
using System.IO;
using Microsoft.Win32;

namespace USBNetBridge.UI.Services;

/// <summary>
/// Manages the Windows Current User Run registry entry so USBNetBridge launches
/// automatically and silently in the system tray when Windows turns on.
/// </summary>
public sealed class StartupService
{
    public const string DefaultRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultValueName = "USBNetBridge";
    public const string StartupArgument = "--startup";

    private readonly string _runKeyPath;
    private readonly string _valueName;

    public StartupService(string? runKeyPath = null, string? valueName = null)
    {
        _runKeyPath = string.IsNullOrWhiteSpace(runKeyPath) ? DefaultRunKeyPath : runKeyPath;
        _valueName = string.IsNullOrWhiteSpace(valueName) ? DefaultValueName : valueName;
    }

    public string RunKeyPath => _runKeyPath;
    public string ValueName => _valueName;

    public static string BuildCommandLine(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            throw new ArgumentException("Executable path cannot be empty.", nameof(exePath));
        }

        string fullPath = Path.GetFullPath(exePath);
        return $"\"{fullPath}\" {StartupArgument}";
    }

    public static string ResolveCurrentExecutablePath()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            Path.GetFileName(processPath).Equals("USBNetBridge.exe", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(processPath);
        }

        string candidate = Path.Combine(AppContext.BaseDirectory, "USBNetBridge.exe");
        if (File.Exists(candidate))
        {
            return Path.GetFullPath(candidate);
        }

        return Path.GetFullPath(processPath ?? candidate);
    }

    public string? GetRegisteredCommand()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
            return key?.GetValue(_valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    public bool IsEnabled()
    {
        string? cmd = GetRegisteredCommand();
        return !string.IsNullOrWhiteSpace(cmd);
    }

    public (bool Success, string Message) SetEnabled(bool enabled, string? exePath = null)
    {
        try
        {
            if (enabled)
            {
                string resolvedExe = string.IsNullOrWhiteSpace(exePath)
                    ? ResolveCurrentExecutablePath()
                    : Path.GetFullPath(exePath);
                string command = BuildCommandLine(resolvedExe);

                using RegistryKey? key = Registry.CurrentUser.CreateSubKey(_runKeyPath, writable: true);
                if (key is null)
                {
                    return (false, $@"Unable to open HKCU\{_runKeyPath} for writing.");
                }

                key.SetValue(_valueName, command, RegistryValueKind.String);
                return (true, $"Windows startup enabled: {command}");
            }
            else
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: true);
                key?.DeleteValue(_valueName, throwOnMissingValue: false);
                return (true, "Windows startup disabled.");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Failed to update Windows startup registry entry: {ex.Message}");
        }
    }

    public (bool Success, string Message) Sync(bool desiredEnabled, string? exePath = null)
    {
        if (!desiredEnabled)
        {
            return IsEnabled()
                ? SetEnabled(false)
                : (true, "Windows startup already disabled.");
        }

        string resolvedExe = string.IsNullOrWhiteSpace(exePath)
            ? ResolveCurrentExecutablePath()
            : Path.GetFullPath(exePath);

        string expectedCommand = BuildCommandLine(resolvedExe);
        string? existingCommand = GetRegisteredCommand();

        if (string.Equals(existingCommand, expectedCommand, StringComparison.OrdinalIgnoreCase))
        {
            return (true, $"Windows startup verified: {expectedCommand}");
        }

        // If another valid packaged USBNetBridge.exe is already registered and we are running a non-USBNetBridge host (e.g. test runner), keep it.
        if (!Path.GetFileName(resolvedExe).Equals("USBNetBridge.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(existingCommand))
        {
            return (true, $"Windows startup preserved: {existingCommand}");
        }

        return SetEnabled(true, resolvedExe);
    }
}
