using System;
using USBNetBridge.Engine.Contracts;

namespace USBNetBridge.Engine.Services;

/// <summary>
/// Thread-safe state machine governing persistent auto-start reverse tethering when an
/// authorized phone with gnirehtet.apk installed is plugged in over USB.
/// Retries every <see cref="RetryInterval"/> until <see cref="ConnectionState.Tethered"/> is reached,
/// while honoring manual Stop until the user clicks Start/Reconnect or unplugs and replugs the phone.
/// </summary>
public sealed class AutoStartController
{
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromMilliseconds(2500);
    public static readonly TimeSpan DefaultVpnPendingRetryInterval = TimeSpan.FromSeconds(10);

    private readonly object _sync = new();
    private readonly TimeSpan _retryInterval;
    private readonly TimeSpan _vpnPendingRetryInterval;

    private bool _manualStopPaused;
    private string? _pausedSerial;
    private int _attemptCount;
    private DateTimeOffset _nextAttemptUtc = DateTimeOffset.MinValue;
    private DateTimeOffset? _vpnPendingSinceUtc;

    public AutoStartController(
        TimeSpan? retryInterval = null,
        TimeSpan? vpnPendingRetryInterval = null)
    {
        _retryInterval = retryInterval ?? DefaultRetryInterval;
        _vpnPendingRetryInterval = vpnPendingRetryInterval ?? DefaultVpnPendingRetryInterval;
    }

    public bool ManualStopPaused
    {
        get { lock (_sync) return _manualStopPaused; }
    }

    public int AttemptCount
    {
        get { lock (_sync) return _attemptCount; }
    }

    public void OnManualStartOrReconnect()
    {
        lock (_sync)
        {
            _manualStopPaused = false;
            _pausedSerial = null;
            _attemptCount = 0;
            _nextAttemptUtc = DateTimeOffset.MinValue;
            _vpnPendingSinceUtc = null;
        }
    }

    public void OnManualStop(string? currentSerial)
    {
        lock (_sync)
        {
            _manualStopPaused = true;
            _pausedSerial = string.IsNullOrWhiteSpace(currentSerial) ? null : currentSerial;
            _attemptCount = 0;
            _nextAttemptUtc = DateTimeOffset.MinValue;
            _vpnPendingSinceUtc = null;
        }
    }

    public void OnPhoneDisconnected()
    {
        lock (_sync)
        {
            _manualStopPaused = false;
            _pausedSerial = null;
            _attemptCount = 0;
            _nextAttemptUtc = DateTimeOffset.MinValue;
            _vpnPendingSinceUtc = null;
        }
    }

    public void OnTethered()
    {
        lock (_sync)
        {
            _attemptCount = 0;
            _nextAttemptUtc = DateTimeOffset.MinValue;
            _vpnPendingSinceUtc = null;
        }
    }

    public void OnAttemptFinished(bool reachedTethered, bool vpnPending, DateTimeOffset nowUtc)
    {
        lock (_sync)
        {
            if (reachedTethered)
            {
                _attemptCount = 0;
                _nextAttemptUtc = DateTimeOffset.MinValue;
                _vpnPendingSinceUtc = null;
            }
            else if (vpnPending)
            {
                _vpnPendingSinceUtc ??= nowUtc;
                _nextAttemptUtc = nowUtc + _vpnPendingRetryInterval;
            }
            else
            {
                _vpnPendingSinceUtc = null;
                _nextAttemptUtc = nowUtc + _retryInterval;
            }
        }
    }

    public bool ShouldAttemptAutoStart(
        DateTimeOffset nowUtc,
        BridgeConfig config,
        TelemetrySnapshot snapshot,
        bool isAttemptInProgress,
        out int attemptNumber)
    {
        attemptNumber = 0;

        lock (_sync)
        {
            var phone = snapshot.Phone;

            // If no phone is attached at all, clear any prior manual-stop pause so next plug-in auto-starts immediately.
            if (phone.AdbState == AdbDeviceState.None && !phone.IsConnected)
            {
                _manualStopPaused = false;
                _pausedSerial = null;
                _attemptCount = 0;
                _nextAttemptUtc = DateTimeOffset.MinValue;
                _vpnPendingSinceUtc = null;
                return false;
            }

            if (!config.AutoStartOnPlugIn || isAttemptInProgress)
            {
                return false;
            }

            if (phone.AdbState != AdbDeviceState.Authorized || !phone.GnirehtetInstalled)
            {
                return false;
            }

            // If a different phone serial was plugged in, reset manual-stop pause for the new device.
            if (_manualStopPaused &&
                !string.IsNullOrWhiteSpace(_pausedSerial) &&
                !string.IsNullOrWhiteSpace(phone.Serial) &&
                !string.Equals(_pausedSerial, phone.Serial, StringComparison.OrdinalIgnoreCase))
            {
                _manualStopPaused = false;
                _pausedSerial = null;
                _attemptCount = 0;
                _nextAttemptUtc = DateTimeOffset.MinValue;
            }

            if (_manualStopPaused)
            {
                return false;
            }

            if (snapshot.State == ConnectionState.Tethered)
            {
                _attemptCount = 0;
                _nextAttemptUtc = DateTimeOffset.MinValue;
                _vpnPendingSinceUtc = null;
                return false;
            }

            if (snapshot.State == ConnectionState.Connecting)
            {
                if (snapshot.SubState == BridgeSubState.WaitingForVpnApproval)
                {
                    if (_vpnPendingSinceUtc is null)
                    {
                        _vpnPendingSinceUtc = nowUtc;
                        _nextAttemptUtc = nowUtc + _vpnPendingRetryInterval;
                        return false;
                    }

                    if (nowUtc < _nextAttemptUtc)
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            if (nowUtc < _nextAttemptUtc)
            {
                return false;
            }

            _attemptCount++;
            _nextAttemptUtc = nowUtc + _retryInterval;
            attemptNumber = _attemptCount;
            return true;
        }
    }
}
