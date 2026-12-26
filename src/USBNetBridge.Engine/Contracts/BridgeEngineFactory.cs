using System;
using System.IO;

namespace USBNetBridge.Engine.Contracts;

public static class BridgeEngineFactory
{
    public static IBridgeEngine Create(EnginePaths? paths = null)
    {
        var resolved = paths ?? ResolveDefaultPaths();
        return new BridgeEngine(resolved);
    }

    public static EnginePaths ResolveDefaultPaths(string? appBaseDir = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(appBaseDir)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(appBaseDir);

        var binDir = ResolveBinDir(baseDir);
        var stateDir = ResolveWritableStateDir(baseDir);
        return new EnginePaths(binDir, stateDir);
    }

    private static string ResolveBinDir(string baseDir)
    {
        var localBin = Path.Combine(baseDir, "bin");
        if (File.Exists(Path.Combine(localBin, "adb.exe")) &&
            File.Exists(Path.Combine(localBin, "gnirehtet.exe")))
        {
            return localBin;
        }

        // Packaged app directory: prefer <AppRoot>\bin even if binaries must be auto-downloaded
        if (File.Exists(Path.Combine(baseDir, "USBNetBridge.exe")) &&
            !baseDir.Contains($"{Path.DirectorySeparatorChar}src{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            return localBin;
        }

        // Dev/test run inside repo: walk up to locate assets\bin
        var current = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && current != null; i++)
        {
            var candidate = Path.Combine(current.FullName, "assets", "bin");
            if (Directory.Exists(candidate) &&
                File.Exists(Path.Combine(candidate, "adb.exe")))
            {
                return candidate;
            }
            current = current.Parent;
        }

        return localBin;
    }

    private static string ResolveWritableStateDir(string baseDir)
    {
        var localState = Path.Combine(baseDir, "state");
        if (TryProbeWritable(localState))
        {
            return localState;
        }

        var appDataState = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "USBNetBridge",
            "state");

        TryProbeWritable(appDataState);
        return appDataState;
    }

    private static bool TryProbeWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".write_probe_{Environment.ProcessId}_{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
