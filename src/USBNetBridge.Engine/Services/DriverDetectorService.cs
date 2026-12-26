using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace USBNetBridge.Engine.Services;

public sealed record DriverProbeResult(
    bool SamsungDriverInstalled,
    bool SamsungUsbPresent,
    bool SamsungAdbInterfacePresent,
    bool AppleDevicePresent,
    string Detail);

/// <summary>
/// Fast, zero-WMI USB &amp; driver probe using Win32 cfgmgr32.dll (live present USB devices)
/// and HKLM driver service registry keys.
/// </summary>
public sealed class DriverDetectorService
{
    private const uint CR_SUCCESS = 0;
    private const uint CM_GETIDLIST_FILTER_PRESENT = 0x00000100;
    private const uint CM_GETIDLIST_FILTER_ENUMERATOR = 0x00000001;

    public DriverProbeResult Probe()
    {
        bool samsungDriverReg = HasSamsungDriverInRegistry();
        var liveUsbIds = GetPresentUsbDeviceIds();

        bool samsungUsbPresent = false;
        bool samsungAdbPresent = false;
        bool applePresent = false;

        foreach (var id in liveUsbIds)
        {
            if (id.Contains("VID_04E8", StringComparison.OrdinalIgnoreCase))
            {
                samsungUsbPresent = true;
                if (id.Contains("ADB", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("PID_6860", StringComparison.OrdinalIgnoreCase))
                {
                    // Check specifically for ADB interface instance or bound driver
                    if (id.Contains("ADB", StringComparison.OrdinalIgnoreCase))
                    {
                        samsungAdbPresent = true;
                    }
                }
            }
            else if (id.Contains("VID_05AC", StringComparison.OrdinalIgnoreCase))
            {
                applePresent = true;
            }
        }

        bool samsungDriverInstalled = samsungDriverReg || samsungAdbPresent || HasSamsungAdbServiceBinding();
        var detail = $"SamsungDriver={samsungDriverInstalled}, SamsungUsb={samsungUsbPresent}, SamsungAdb={samsungAdbPresent}, AppleUsb={applePresent}";
        return new DriverProbeResult(
            samsungDriverInstalled,
            samsungUsbPresent,
            samsungAdbPresent,
            applePresent,
            detail);
    }

    private static bool HasSamsungDriverInRegistry()
    {
        string[] serviceNames =
        {
            @"SYSTEM\CurrentControlSet\Services\ssudbus",
            @"SYSTEM\CurrentControlSet\Services\dg_ssudbus",
            @"SYSTEM\CurrentControlSet\Services\ssudmdm",
            @"SYSTEM\CurrentControlSet\Services\ssudqcfilter",
            @"SYSTEM\CurrentControlSet\Services\SamsungMobileUsb"
        };

        foreach (var path in serviceNames)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path);
                if (key != null) return true;
            }
            catch
            {
                // Ignore permission errors on individual keys
            }
        }
        return false;
    }

    private static bool HasSamsungAdbServiceBinding()
    {
        try
        {
            using var usbKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            if (usbKey == null) return false;

            foreach (var subName in usbKey.GetSubKeyNames())
            {
                if (!subName.StartsWith("VID_04E8", StringComparison.OrdinalIgnoreCase)) continue;
                if (subName.Contains("ADB", StringComparison.OrdinalIgnoreCase))
                {
                    using var devKey = usbKey.OpenSubKey(subName);
                    if (devKey == null) continue;
                    foreach (var inst in devKey.GetSubKeyNames())
                    {
                        using var instKey = devKey.OpenSubKey(inst);
                        var svc = instKey?.GetValue("Service") as string;
                        if (!string.IsNullOrWhiteSpace(svc))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch
        {
            // Best effort
        }
        return false;
    }

    private static List<string> GetPresentUsbDeviceIds()
    {
        var result = new List<string>();
        try
        {
            uint flags = CM_GETIDLIST_FILTER_PRESENT | CM_GETIDLIST_FILTER_ENUMERATOR;
            if (CM_Get_Device_ID_List_SizeW(out uint charLen, "USB", flags) != CR_SUCCESS || charLen == 0)
            {
                return result;
            }

            var buffer = new char[charLen];
            if (CM_Get_Device_ID_ListW("USB", buffer, charLen, flags) != CR_SUCCESS)
            {
                return result;
            }

            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] == '\0')
                {
                    if (i > start)
                    {
                        result.Add(new string(buffer, start, i - start));
                    }
                    else
                    {
                        break; // double NUL terminator
                    }
                    start = i + 1;
                }
            }
        }
        catch
        {
            // Fallback empty
        }
        return result;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string? pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string? pszFilter, [Out] char[] Buffer, uint BufferLen, uint ulFlags);
}
