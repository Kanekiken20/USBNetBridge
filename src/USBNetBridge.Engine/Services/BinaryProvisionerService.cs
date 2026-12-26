using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

/// <summary>
/// Verifies bundled binaries in bin\ (adb.exe, AdbWinApi.dll, AdbWinUsbApi.dll,
/// gnirehtet.exe, gnirehtet.apk) against manifest.json SHA-256 hashes and auto-downloads
/// from official Google/GitHub sources if any file is missing or corrupted.
/// </summary>
public sealed class BinaryProvisionerService
{
    public const string PlatformToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
    public const string GnirehtetUrl = "https://github.com/Genymobile/gnirehtet/releases/download/v2.5.1/gnirehtet-rust-win64-v2.5.1.zip";

    public static readonly string[] RequiredFiles =
    {
        "adb.exe",
        "AdbWinApi.dll",
        "AdbWinUsbApi.dll",
        "gnirehtet.exe",
        "gnirehtet.apk"
    };

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly string _binDir;
    private readonly Action<LogLevel, string, string>? _log;

    public BinaryProvisionerService(string binDir, Action<LogLevel, string, string>? log = null)
    {
        _binDir = binDir;
        _log = log;
    }

    public string AdbPath => Path.Combine(_binDir, "adb.exe");
    public string GnirehtetExePath => Path.Combine(_binDir, "gnirehtet.exe");
    public string GnirehtetApkPath => Path.Combine(_binDir, "gnirehtet.apk");
    public string ManifestPath => Path.Combine(_binDir, "manifest.json");

    public (bool AllValid, string Detail) VerifyBinaries()
    {
        if (!Directory.Exists(_binDir))
        {
            return (false, $"Binary directory does not exist: {_binDir}");
        }

        var missing = new List<string>();
        foreach (var file in RequiredFiles)
        {
            var full = Path.Combine(_binDir, file);
            if (!File.Exists(full) || new FileInfo(full).Length < 1024)
            {
                missing.Add(file);
            }
        }

        if (missing.Count > 0)
        {
            return (false, $"Missing binaries in {_binDir}: {string.Join(", ", missing)}");
        }

        if (File.Exists(ManifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(ManifestPath));
                if (doc.RootElement.TryGetProperty("files", out var filesElem))
                {
                    foreach (var file in RequiredFiles)
                    {
                        if (!filesElem.TryGetProperty(file, out var entry) ||
                            !entry.TryGetProperty("sha256", out var expectedElem))
                        {
                            continue;
                        }

                        var expected = expectedElem.GetString();
                        if (string.IsNullOrWhiteSpace(expected)) continue;

                        var actual = ComputeSha256(Path.Combine(_binDir, file));
                        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        {
                            return (false, $"SHA-256 mismatch for {file} (expected {expected[..12]}..., actual {actual[..12]}...)");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                return (false, $"Manifest parse error: {ex.Message}");
            }
        }

        return (true, $"All 5 required binaries verified in {_binDir}");
    }

    public string? ReadBundledApkVersion()
    {
        if (!File.Exists(ManifestPath))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ManifestPath));
            if (doc.RootElement.TryGetProperty("gnirehtetApkVersion", out var apkVer))
            {
                var val = apkVer.GetString();
                if (!string.IsNullOrWhiteSpace(val)) return val;
            }
        }
        catch { }

        return null;
    }

    private bool IsFileValidAgainstManifest(string fileName, JsonElement? filesElem)
    {
        var full = Path.Combine(_binDir, fileName);
        if (!File.Exists(full) || new FileInfo(full).Length < 1024)
        {
            return false;
        }

        if (filesElem.HasValue &&
            filesElem.Value.TryGetProperty(fileName, out var entry) &&
            entry.TryGetProperty("sha256", out var expectedElem))
        {
            var expected = expectedElem.GetString();
            if (!string.IsNullOrWhiteSpace(expected))
            {
                var actual = ComputeSha256(full);
                return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            }
        }

        return true;
    }

    public async Task<OperationResult> EnsureBinariesAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var (valid, detail) = VerifyBinaries();
        if (valid)
        {
            return new OperationResult(true, detail);
        }

        try
        {
            Directory.CreateDirectory(_binDir);
            _log?.Invoke(LogLevel.Info, "Binaries", $"Provisioning missing/corrupt binaries: {detail}");

            JsonDocument? existingManifest = null;
            JsonElement? filesElem = null;
            string? preservedApkVersion = null;
            try
            {
                if (File.Exists(ManifestPath))
                {
                    existingManifest = JsonDocument.Parse(File.ReadAllText(ManifestPath));
                    if (existingManifest.RootElement.TryGetProperty("files", out var fe))
                    {
                        filesElem = fe;
                    }
                    if (existingManifest.RootElement.TryGetProperty("gnirehtetApkVersion", out var av))
                    {
                        preservedApkVersion = av.GetString();
                    }
                }
            }
            catch
            {
                existingManifest?.Dispose();
                existingManifest = null;
            }

            bool needAdb;
            bool needGnirehtetExe;
            bool needGnirehtetApk;
            try
            {
                needAdb = !IsFileValidAgainstManifest("adb.exe", filesElem) ||
                          !IsFileValidAgainstManifest("AdbWinApi.dll", filesElem) ||
                          !IsFileValidAgainstManifest("AdbWinUsbApi.dll", filesElem);

                needGnirehtetExe = !IsFileValidAgainstManifest("gnirehtet.exe", filesElem);
                needGnirehtetApk = !IsFileValidAgainstManifest("gnirehtet.apk", filesElem);
            }
            finally
            {
                existingManifest?.Dispose();
            }

            // If manifest itself was unparseable while all files exist, only rewrite manifest without overwriting patched APK.
            if (!needAdb && !needGnirehtetExe && !needGnirehtetApk)
            {
                WriteManifest(preservedApkVersion);
                var (repairedValid, repairedDetail) = VerifyBinaries();
                if (repairedValid)
                {
                    return new OperationResult(true, repairedDetail);
                }
            }

            var tempRoot = Path.Combine(Path.GetTempPath(), $"USBNetBridge_dl_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempRoot);
            try
            {
                if (needAdb)
                {
                    progress?.Report("Downloading Android Platform Tools (adb)...");
                    _log?.Invoke(LogLevel.Info, "Binaries", $"Downloading {PlatformToolsUrl}");
                    var zipPath = Path.Combine(tempRoot, "platform-tools.zip");
                    await DownloadFileAsync(PlatformToolsUrl, zipPath, ct).ConfigureAwait(false);
                    var extractDir = Path.Combine(tempRoot, "pt");
                    ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

                    foreach (var f in new[] { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" })
                    {
                        var found = FindFile(extractDir, f)
                            ?? throw new FileNotFoundException($"File {f} not found inside platform-tools archive.");
                        File.Copy(found, Path.Combine(_binDir, f), overwrite: true);
                    }
                }

                if (needGnirehtetExe || needGnirehtetApk)
                {
                    progress?.Report("Downloading Genymobile Gnirehtet v2.5.1 (Rust)...");
                    _log?.Invoke(LogLevel.Info, "Binaries", $"Downloading {GnirehtetUrl}");
                    var zipPath = Path.Combine(tempRoot, "gnirehtet.zip");
                    await DownloadFileAsync(GnirehtetUrl, zipPath, ct).ConfigureAwait(false);
                    var extractDir = Path.Combine(tempRoot, "gn");
                    ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

                    if (needGnirehtetExe)
                    {
                        var foundExe = FindFile(extractDir, "gnirehtet.exe")
                            ?? throw new FileNotFoundException("File gnirehtet.exe not found inside gnirehtet archive.");
                        File.Copy(foundExe, Path.Combine(_binDir, "gnirehtet.exe"), overwrite: true);
                    }

                    // NEVER overwrite a valid patched gnirehtet.apk that matches manifest.json!
                    if (needGnirehtetApk)
                    {
                        var foundApk = FindFile(extractDir, "gnirehtet.apk")
                            ?? throw new FileNotFoundException("File gnirehtet.apk not found inside gnirehtet archive.");
                        File.Copy(foundApk, Path.Combine(_binDir, "gnirehtet.apk"), overwrite: true);
                        preservedApkVersion = "2.5.1";
                    }
                }

                progress?.Report("Computing SHA-256 manifest...");
                WriteManifest(preservedApkVersion);

                var (postValid, postDetail) = VerifyBinaries();
                if (!postValid)
                {
                    return new OperationResult(false, "Downloaded binaries failed verification.", "BINARY_VERIFY_FAILED", postDetail);
                }

                _log?.Invoke(LogLevel.Info, "Binaries", postDetail);
                return new OperationResult(true, postDetail);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
        catch (Exception ex)
        {
            _log?.Invoke(LogLevel.Error, "Binaries", $"Auto-download failed: {ex.Message}");
            return new OperationResult(false, $"Failed to download binaries: {ex.Message}", "BINARY_DOWNLOAD_FAILED", ex.ToString());
        }
    }

    private void WriteManifest(string? apkVersion = null)
    {
        var files = new Dictionary<string, object>();
        foreach (var name in RequiredFiles)
        {
            var full = Path.Combine(_binDir, name);
            files[name] = new
            {
                sha256 = ComputeSha256(full),
                sizeBytes = new FileInfo(full).Length
            };
        }

        var manifest = new Dictionary<string, object?>
        {
            ["generatedAtUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["gnirehtetVersion"] = "gnirehtet 2.5.1 (rust-win64)",
            ["gnirehtetApkVersion"] = string.IsNullOrWhiteSpace(apkVersion) ? "2.5.1" : apkVersion,
            ["sources"] = new
            {
                gnirehtet = GnirehtetUrl,
                platformTools = PlatformToolsUrl
            },
            ["files"] = files
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(ManifestPath, json);
    }

    private static async Task DownloadFileAsync(string url, string destination, CancellationToken ct)
    {
        using var response = await SharedHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        await stream.CopyToAsync(fs, ct).ConfigureAwait(false);
    }

    private static string? FindFile(string dir, string fileName)
    {
        foreach (var file in Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories))
        {
            return file;
        }
        return null;
    }

    public static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("USBNetBridge/1.0");
        return client;
    }
}
