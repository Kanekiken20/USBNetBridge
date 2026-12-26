using System.IO;
using System.Text.Json;

namespace USBNetBridge.UI.Services;

public sealed class UiSettings
{
    public bool FirstRunShown { get; set; }
    public bool StartWithWindows { get; set; } = true;
    public bool AutoStartOnPlugIn { get; set; } = true;
    public bool AutoReconnect { get; set; } = true;
    public bool StrictEthernetOnly { get; set; } = true;
    public string DnsPreset { get; set; } = "EthernetAutoPlusCloudflare";
    public bool MinimizeToTrayWhenActive { get; set; } = true;
    public bool LogsExpanded { get; set; }
}

public sealed class UiSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string StateDir { get; }
    public string SettingsPath => Path.Combine(StateDir, "settings.json");

    public UiSettingsService(string stateDir)
    {
        StateDir = stateDir;
    }

    public static string ResolveWritableStateDir()
    {
        string preferred = Path.Combine(AppContext.BaseDirectory, "state");
        if (TryEnsureWritable(preferred))
        {
            return preferred;
        }

        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "USBNetBridge",
            "state");

        TryEnsureWritable(fallback);
        return fallback;
    }

    public UiSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                UiSettings? loaded = JsonSerializer.Deserialize<UiSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt or unreadable settings file.
        }

        return new UiSettings();
    }

    public void Save(UiSettings settings)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            string tempPath = SettingsPath + ".tmp";
            string json = JsonSerializer.Serialize(settings, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);
        }
        catch
        {
            // Best-effort persistence; never crash UI on settings write failure.
        }
    }

    private static bool TryEnsureWritable(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probeFile = Path.Combine(directory, $".write-probe-{Environment.ProcessId}.tmp");
            File.WriteAllText(probeFile, "ok");
            File.Delete(probeFile);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
