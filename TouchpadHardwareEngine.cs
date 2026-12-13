using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace OmenTrackpadGuard;

public sealed record ResetEventEntry(
    string Timestamp,
    string Reason,
    string Mode,
    double DurationMs,
    bool Success,
    bool ReadbackVerified,
    string Detail
);

public sealed record ResetResult(
    bool Success,
    double DurationMs,
    string Mode,
    bool ReadbackVerified,
    string Detail
);

public sealed class TouchpadHardwareEngine : IDisposable
{
    // Lock out resets while typing and for 1.5s after last keystroke so typing NEVER lags or drops keys
    private const int TypingQuietGuardMs = 1500;
    private const int EmergencyStaticCooldownMs = 450;
    private const int EmergencyLiftDelayMs = 130;
    private const int ContaminatedWakeWindowMs = 110;
    private const int AnomalyEscalationWindowMs = 20_000;
    private const int MultiFingerLiftDelayMs = 420;
    private const int ContaminatedWakeLiftDelayMs = 320;
    private const int LowConfidenceEscalationMs = 60;
    private const int LowConfidenceEscalationFrames = 3;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _resetLock = new(1, 1);
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly ConcurrentDictionary<IntPtr, string> _deviceNames = new();
    private readonly ConcurrentDictionary<IntPtr, IntPtr> _preparsedCache = new();
    private readonly LinkedList<ResetEventEntry> _recentEvents = new();
    private readonly CancellationTokenSource _cts = new();

    // Reusable UI-thread buffers to guarantee zero per-packet GC allocations
    private IntPtr _rawInputBuffer = Marshal.AllocHGlobal(1024);
    private int _rawInputBufferSize = 1024;
    private byte[] _reportScratch = new byte[128];
    private readonly ushort[] _usagesScratch = new ushort[16];

    private GuardConfig _config;
    private IntPtr _sinkHwnd;
    private SynchronizationContext? _uiSync;
    private bool _rawInputRegistered;
    private int _rawInputLastError;

    private string _col03Path = "";
    private string _col04Path = "";
    private string _col01Path = "";
    private string _elanAcpiInstanceId = "";
    private bool _hardwareFound;

    private int _activeFingers;
    private int _prevFingers;
    private uint _lastX;
    private uint _lastY;
    private long _prevCoordTick;
    private uint _maxX = 3600;
    private uint _maxY = 2200;

    private long _touchpadPackets;
    private long _externalMousePackets;
    private long _totalResets;
    private double _lastResetDurationMs;
    private string _lastResetReason = "None yet";
    private string _lastResetTime = "Never";
    private volatile bool _isResetting;

    private long _lastKeyboardTick;
    private long _touchSessionStartTick;
    private long _accumulatedTouchMs;
    private long _lastPacketTick;
    private long _lastTouchpadActivityTick;
    private long _lastFingerLiftTick;
    private long _lastResetTick;
    private bool _wasTouching;
    private bool _armedForLiftReset;
    private bool _staticAnomalyDetected;
    private bool _contaminatedWake;
    private bool _handoffResetPending;
    private bool _handoffCleanedSinceLastTouchpad = true;
    private int _extMouseStreak;
    private int _consecutiveAnomalyResets;
    private long _lastAnomalyResetTick;
    private long _lowConfidenceStreakStartTick;
    private int _lowConfidenceConsecutiveFrames;
    private string _staticAnomalySource = "";
    private bool _wakeRecalibrationPending;
    private int _lastEscalationTier;
    private bool _multiFingerSession;
    private uint _lastSingleContactId = uint.MaxValue;

    // UI-thread Microsoft PTP Hybrid-Mode multi-contact frame accumulator
    private int _frameExpectedContacts;
    private int _frameReceivedContacts;
    private uint _frameScanTime;
    private int _frameActiveTips;
    private bool _frameLowConfidence;
    private uint? _frameFirstX;
    private uint? _frameFirstY;
    private uint _frameFirstContactId;
    private bool _frameHasFirstContact;

    private bool _mustRestoreOsEnabled;
    private long _postResetGuardUntilTick;
    private long _wakeVerifyAtTick;
    private long _lastCol04GuardCheckTick;
    private long _lastDeviceChangeTick;
    private volatile bool _systemSuspended;

    public event Action? StateChanged;

    public TouchpadHardwareEngine(GuardConfig initialConfig)
    {
        _config = initialConfig;
        long now = Environment.TickCount64;
        _lastKeyboardTick = now - 10_000;
        _lastPacketTick = now;
        _lastFingerLiftTick = now;
        _lastResetTick = now - 60_000;
        _lastAnomalyResetTick = now - 60_000;

        DiscoverElanDevices();
        AddEvent("Startup", "EngineInit", 0, _hardwareFound, _hardwareFound,
            _hardwareFound
                ? "Armed: Fast Sub-100ms Zero-Handle D3 + UIPI-Safe Self-Heal + Sleep/Wake Guard"
                : "ELAN0751 HID interface not found; will retry automatically");

        _ = Task.Run(() => MonitorLoopAsync(_cts.Token));
    }

    private void WakeMonitor()
    {
        if (_wakeSignal.CurrentCount == 0)
        {
            try { _wakeSignal.Release(); } catch { }
        }
    }

    public static void TrimMemoryFootprint()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            using Process proc = Process.GetCurrentProcess();
            NativeMethods.EmptyWorkingSet(proc.Handle);
        }
        catch { }
    }

    public GuardConfig GetConfig()
    {
        lock (_stateLock) return _config;
    }

    public (bool Enabled, ResetMode Mode, int LiftMs, long Resets, string LastTime) GetQuickSummary()
    {
        lock (_stateLock)
        {
            return (_config.AutoResetEnabled, _config.Mode, _config.FingerLiftDelayMs, _totalResets, _lastResetTime);
        }
    }

    public void UpdateConfig(GuardConfig updated)
    {
        updated.Clamp();
        lock (_stateLock)
        {
            _config = updated;
            if (!updated.AutoResetEnabled)
            {
                _armedForLiftReset = false;
                _staticAnomalyDetected = false;
                _contaminatedWake = false;
                _handoffResetPending = false;
                _lowConfidenceStreakStartTick = 0;
                _lowConfidenceConsecutiveFrames = 0;
                _staticAnomalySource = "";
                _multiFingerSession = false;
                _lastSingleContactId = uint.MaxValue;
            }
        }
        ConfigStore.Save(updated);
        WakeMonitor();
        StateChanged?.Invoke();
    }

    public void AttachSinkWindow(IntPtr hwnd, SynchronizationContext uiSync)
    {
        _sinkHwnd = hwnd;
        _uiSync = uiSync;
        RegisterRawInputOnUiThread(enableTouchpadAndMouse: true, enableKeyboardGuard: true);
        lock (_stateLock)
        {
            _wakeVerifyAtTick = Environment.TickCount64 + 150;
        }
        WakeMonitor();
    }

    private void ResetHybridFrameAccumulator()
    {
        _frameExpectedContacts = 0;
        _frameReceivedContacts = 0;
        _frameScanTime = 0;
        _frameActiveTips = 0;
        _frameLowConfidence = false;
        _frameFirstX = null;
        _frameFirstY = null;
        _frameFirstContactId = 0;
        _frameHasFirstContact = false;
    }

    private void ClearDeviceCachesOnUiThread()
    {
        ResetHybridFrameAccumulator();
        _deviceNames.Clear();
        foreach (var kv in _preparsedCache)
        {
            if (kv.Value != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(kv.Value);
            }
        }
        _preparsedCache.Clear();
    }

    public void OnPowerSuspend()
    {
        _systemSuspended = true;
        ResetHybridFrameAccumulator();
        lock (_stateLock)
        {
            _activeFingers = 0;
            _prevFingers = 0;
            _wasTouching = false;
            _armedForLiftReset = false;
            _staticAnomalyDetected = false;
            _contaminatedWake = false;
            _handoffResetPending = false;
            _accumulatedTouchMs = 0;
            _lowConfidenceStreakStartTick = 0;
            _lowConfidenceConsecutiveFrames = 0;
            _staticAnomalySource = "";
            _wakeRecalibrationPending = false;
            _multiFingerSession = false;
            _lastSingleContactId = uint.MaxValue;
        }
        EnsureHardwareRestoredSynchronously();
    }

    public void OnPowerResume()
    {
        _systemSuspended = false;
        lock (_stateLock)
        {
            _wakeRecalibrationPending = true;
            _wakeVerifyAtTick = Environment.TickCount64 + 1200;
        }
        WakeMonitor();
    }

    public void OnDeviceChange()
    {
        bool shouldWake = false;
        lock (_stateLock)
        {
            long now = Environment.TickCount64;
            if ((now - _lastDeviceChangeTick) < 2000) return;
            _lastDeviceChangeTick = now;

            if (!_systemSuspended && !_isResetting && string.IsNullOrEmpty(_col04Path))
            {
                _wakeVerifyAtTick = now + 500;
                shouldWake = true;
            }
        }
        if (shouldWake)
        {
            WakeMonitor();
        }
    }

    private void RegisterRawInputOnUiThread(bool enableTouchpadAndMouse, bool enableKeyboardGuard)
    {
        if (_sinkHwnd == IntPtr.Zero) return;
        if (!enableTouchpadAndMouse)
        {
            ResetHybridFrameAccumulator();
        }

        var devices = new List<NativeMethods.RAWINPUTDEVICE>(3)
        {
            // ELAN0751 Col03 Precision Touchpad Digitizer
            new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x000D,
                usUsage = 0x0005,
                dwFlags = enableTouchpadAndMouse ? NativeMethods.RIDEV_INPUTSINK : NativeMethods.RIDEV_REMOVE,
                hwndTarget = enableTouchpadAndMouse ? _sinkHwnd : IntPtr.Zero
            },
            // External Mouse + ELAN0751 Col01 Mouse Fallback (also unregistered during reset so Col01 has 0 handles!)
            new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x0001,
                usUsage = 0x0002,
                dwFlags = enableTouchpadAndMouse ? NativeMethods.RIDEV_INPUTSINK : NativeMethods.RIDEV_REMOVE,
                hwndTarget = enableTouchpadAndMouse ? _sinkHwnd : IntPtr.Zero
            }
        };

        if (enableKeyboardGuard)
        {
            devices.Add(new NativeMethods.RAWINPUTDEVICE
            {
                usUsagePage = 0x0001,
                usUsage = 0x0006,
                dwFlags = NativeMethods.RIDEV_INPUTSINK,
                hwndTarget = _sinkHwnd
            });
        }

        bool ok = NativeMethods.RegisterRawInputDevices(
            devices.ToArray(),
            (uint)devices.Count,
            (uint)Marshal.SizeOf<NativeMethods.RAWINPUTDEVICE>());

        if (enableTouchpadAndMouse)
        {
            _rawInputRegistered = ok;
            _rawInputLastError = ok ? 0 : Marshal.GetLastWin32Error();
        }
    }

    private Task RunOnUiThreadAsync(Action action)
    {
        if (_uiSync is null)
        {
            action();
            return Task.CompletedTask;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiSync.Post(_ =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        }, null);
        return tcs.Task;
    }

    public void DiscoverElanDevices()
    {
        string foundCol01 = "";
        string foundCol03 = "";
        string foundCol04 = "";

        NativeMethods.HidD_GetHidGuid(out Guid hidGuid);
        IntPtr infoSet = NativeMethods.SetupDiGetClassDevs(
            ref hidGuid,
            IntPtr.Zero,
            IntPtr.Zero,
            NativeMethods.DIGCF_PRESENT | NativeMethods.DIGCF_DEVICEINTERFACE);

        if (infoSet != IntPtr.Zero && infoSet != new IntPtr(-1))
        {
            try
            {
                uint index = 0;
                var ifaceData = new NativeMethods.SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf<NativeMethods.SP_DEVICE_INTERFACE_DATA>()
                };

                while (NativeMethods.SetupDiEnumDeviceInterfaces(infoSet, IntPtr.Zero, ref hidGuid, index, ref ifaceData))
                {
                    index++;
                    NativeMethods.SetupDiGetDeviceInterfaceDetail(infoSet, ref ifaceData, IntPtr.Zero, 0, out uint reqSize, IntPtr.Zero);
                    if (reqSize == 0 || reqSize > 4096) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        if (NativeMethods.SetupDiGetDeviceInterfaceDetail(infoSet, ref ifaceData, detailBuf, reqSize, out _, IntPtr.Zero))
                        {
                            string? devPath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                            if (!string.IsNullOrEmpty(devPath) && devPath.Contains("ELAN0751", StringComparison.OrdinalIgnoreCase))
                            {
                                InspectElanCollection(devPath, ref foundCol01, ref foundCol03, ref foundCol04);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuf);
                    }
                }
            }
            finally
            {
                NativeMethods.SetupDiDestroyDeviceInfoList(infoSet);
            }
        }

        string foundAcpi = FindElanAcpiNodeId();

        lock (_stateLock)
        {
            _col01Path = foundCol01;
            _col03Path = foundCol03;
            _col04Path = foundCol04;
            _elanAcpiInstanceId = foundAcpi;
            _hardwareFound = !string.IsNullOrEmpty(_col04Path);
        }
    }

    private static string FindElanAcpiNodeId()
    {
        try
        {
            if (NativeMethods.CM_Get_Device_ID_List_SizeW(out uint len, null, NativeMethods.CM_GETIDLIST_FILTER_PRESENT) != 0 || len == 0)
                return "";
            char[] buf = new char[len];
            if (NativeMethods.CM_Get_Device_ID_ListW(null, buf, len, NativeMethods.CM_GETIDLIST_FILTER_PRESENT) != 0)
                return "";
            string all = new string(buf);
            foreach (string id in all.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (id.StartsWith("ACPI\\ELAN0751\\", StringComparison.OrdinalIgnoreCase))
                    return id;
            }
        }
        catch { }
        return "";
    }

    public static int GetAcpiDevicePowerState(string instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return -1;
        try
        {
            if (NativeMethods.CM_Locate_DevNodeW(out uint devInst, instanceId, 0) != 0)
                return -1;
            var key = NativeMethods.DEVPKEY_Device_PowerData;
            byte[] buf = new byte[64];
            uint size = (uint)buf.Length;
            uint cr = NativeMethods.CM_Get_DevNode_PropertyW(devInst, ref key, out _, buf, ref size, 0);
            if (cr != 0 || size < 8)
                return -1;
            return BitConverter.ToInt32(buf, 4);
        }
        catch
        {
            return -1;
        }
    }

    public static string FormatPowerState(int state) => state switch
    {
        1 => "D0",
        2 => "D1",
        3 => "D2",
        4 => "D3",
        _ => "Unknown"
    };

    public static int ComputeEscalationTier(
        bool isAuto,
        bool isAnomaly,
        int prevConsecutiveAnomalies,
        long msSinceLastAnomaly,
        int escalationWindowMs = AnomalyEscalationWindowMs)
    {
        bool withinWindow = msSinceLastAnomaly >= 0 && msSinceLastAnomaly <= escalationWindowMs;
        if (!isAuto)
        {
            return (withinWindow && prevConsecutiveAnomalies >= 2) ? 3 : 2;
        }
        if (isAnomaly)
        {
            int streak = withinWindow ? prevConsecutiveAnomalies + 1 : 1;
            return Math.Clamp(streak, 1, 3);
        }
        return 0;
    }

    public static int ComputeLiftDelayMs(
        int configLiftDelayMs,
        bool staticAnomaly,
        bool contaminatedWake,
        bool multiFingerSession)
    {
        if (staticAnomaly)
            return Math.Min(configLiftDelayMs, EmergencyLiftDelayMs);

        int delay = configLiftDelayMs;
        if (multiFingerSession)
            delay = Math.Max(delay, MultiFingerLiftDelayMs);
        if (contaminatedWake)
            delay = Math.Max(delay, ContaminatedWakeLiftDelayMs);
        return delay;
    }

    public static (int HoldMs, int SoakMs) GetDeepTierTimings(int escalationTier) => escalationTier switch
    {
        <= 0 => (45, 0),
        1 => (120, 80),
        2 => (260, 140),
        _ => (450, 220)
    };

    public static bool ShouldEscalateLowConfidence(int consecutiveFrames, long streakMs) =>
        consecutiveFrames >= LowConfidenceEscalationFrames && streakMs >= LowConfidenceEscalationMs;

    private static void InspectElanCollection(string devPath, ref string col01, ref string col03, ref string col04)
    {
        using SafeFileHandle h = NativeMethods.CreateFile(
            devPath,
            0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (h.IsInvalid) return;

        if (NativeMethods.HidD_GetPreparsedData(h, out IntPtr ppd))
        {
            try
            {
                if (NativeMethods.HidP_GetCaps(ppd, out NativeMethods.HIDP_CAPS caps) == NativeMethods.HIDP_STATUS_SUCCESS)
                {
                    if (caps.UsagePage == 0x0D && caps.Usage == 0x05)
                        col03 = devPath;
                    else if (caps.UsagePage == 0x0D && caps.Usage == 0x0E)
                        col04 = devPath;
                    else if (caps.UsagePage == 0x01 && caps.Usage == 0x02)
                        col01 = devPath;
                }
            }
            finally
            {
                NativeMethods.HidD_FreePreparsedData(ppd);
            }
        }
    }

    public void ProcessWmInput(IntPtr lParam)
    {
        if (_isResetting) return;

        uint dwSize = 0;
        uint headerSize = (uint)Marshal.SizeOf<NativeMethods.RAWINPUTHEADER>();
        if (NativeMethods.GetRawInputData(lParam, NativeMethods.RID_INPUT, IntPtr.Zero, ref dwSize, headerSize) != 0 || dwSize == 0 || dwSize > 65536)
            return;

        if ((int)dwSize > _rawInputBufferSize)
        {
            Marshal.FreeHGlobal(_rawInputBuffer);
            _rawInputBufferSize = Math.Max((int)dwSize, _rawInputBufferSize * 2);
            _rawInputBuffer = Marshal.AllocHGlobal(_rawInputBufferSize);
        }

        if (NativeMethods.GetRawInputData(lParam, NativeMethods.RID_INPUT, _rawInputBuffer, ref dwSize, headerSize) != dwSize)
            return;

        var header = Marshal.PtrToStructure<NativeMethods.RAWINPUTHEADER>(_rawInputBuffer);

        if (header.dwType == NativeMethods.RIM_TYPEKEYBOARD)
        {
            if ((int)headerSize + 8 <= (int)dwSize)
            {
                ushort vKey = (ushort)Marshal.ReadInt16(_rawInputBuffer, (int)headerSize + 6);
                if (vKey != NativeMethods.VK_F24)
                {
                    lock (_stateLock)
                    {
                        _lastKeyboardTick = Environment.TickCount64;
                        _armedForLiftReset = false;
                        _staticAnomalyDetected = false;
                        _handoffResetPending = false;
                        _accumulatedTouchMs = 0;
                        _lowConfidenceStreakStartTick = 0;
                        _lowConfidenceConsecutiveFrames = 0;
                        _staticAnomalySource = "";
                        _multiFingerSession = false;
                        _lastSingleContactId = uint.MaxValue;
                    }
                }
            }
            return;
        }

        if (header.dwType == NativeMethods.RIM_TYPEMOUSE)
        {
            string mouseDev = GetDeviceName(header.hDevice);
            if (mouseDev.Contains("ELAN0751", StringComparison.OrdinalIgnoreCase))
            {
                // ELAN0751 fell out of PTP Mode 3 into legacy Col01 Mouse Mode 0! Trigger fast recovery on lift.
                long now = Environment.TickCount64;
                Interlocked.Increment(ref _touchpadPackets);
                bool wake = false;
                lock (_stateLock)
                {
                    if ((now - _lastKeyboardTick) >= TypingQuietGuardMs)
                    {
                        _lastPacketTick = now;
                        _lastTouchpadActivityTick = now;
                        _lastFingerLiftTick = now;
                        _handoffCleanedSinceLastTouchpad = false;
                        _staticAnomalyDetected = true;
                        _staticAnomalySource = "Col01";
                        _armedForLiftReset = true;
                        wake = true;
                    }
                }
                if (wake) WakeMonitor();
            }
            else
            {
                // External USB / Bluetooth mouse — never interrupted, and revives a frozen trackpad once on handoff!
                Interlocked.Increment(ref _externalMousePackets);
                long now = Environment.TickCount64;
                bool wake = false;
                lock (_stateLock)
                {
                    if (_config.AutoResetEnabled &&
                        !_isResetting &&
                        !_handoffCleanedSinceLastTouchpad &&
                        _activeFingers == 0 &&
                        _lastTouchpadActivityTick > 0 &&
                        (now - _lastTouchpadActivityTick) <= 300_000 &&
                        (now - _lastPacketTick) >= 900 &&
                        (now - _lastKeyboardTick) >= TypingQuietGuardMs &&
                        (now - _lastResetTick) >= 8_000)
                    {
                        _extMouseStreak++;
                        if (_extMouseStreak >= 18)
                        {
                            _handoffCleanedSinceLastTouchpad = true;
                            _handoffResetPending = true;
                            _extMouseStreak = 0;
                            wake = true;
                        }
                    }
                }
                if (wake) WakeMonitor();
            }
            return;
        }

        if (header.dwType != NativeMethods.RIM_TYPEHID)
            return;

        string devName = GetDeviceName(header.hDevice);
        if (devName.Contains("ELAN0751", StringComparison.OrdinalIgnoreCase))
        {
            ParseElanHidInput(header.hDevice, _rawInputBuffer, (int)headerSize, (int)dwSize);
        }
    }

    private void ParseElanHidInput(IntPtr hDevice, IntPtr rawBuffer, int headerSize, int totalSize)
    {
        if (headerSize + 8 > totalSize) return;

        uint sizeHid = (uint)Marshal.ReadInt32(rawBuffer, headerSize);
        uint count = (uint)Marshal.ReadInt32(rawBuffer, headerSize + 4);
        if (sizeHid == 0 || sizeHid > 4096 || count == 0) return;

        IntPtr ppd = GetPreparsedDataForHandle(hDevice);
        if (ppd == IntPtr.Zero) return;

        if (_reportScratch.Length < (int)sizeHid)
        {
            _reportScratch = new byte[sizeHid];
        }

        int offset = headerSize + 8;
        for (uint i = 0; i < count; i++)
        {
            if (offset + sizeHid > totalSize) break;
            Marshal.Copy(IntPtr.Add(rawBuffer, offset), _reportScratch, 0, (int)sizeHid);
            offset += (int)sizeHid;

            // ELAN0751 Col03 uses Microsoft PTP Hybrid Mode (1 contact per 12-byte Link 1 report, ContactCount on packet 1).
            uint usageLen = (uint)_usagesScratch.Length;
            Array.Clear(_usagesScratch);
            bool hasTip = false;
            bool hasConfidence = false;
            if (NativeMethods.HidP_GetUsages(NativeMethods.HidP_Input, 0x0D, 1, _usagesScratch, ref usageLen, ppd, _reportScratch, sizeHid) == NativeMethods.HIDP_STATUS_SUCCESS)
            {
                for (int u = 0; u < usageLen; u++)
                {
                    if (_usagesScratch[u] == 0x42) hasTip = true;
                    else if (_usagesScratch[u] == 0x47) hasConfidence = true;
                }
            }

            bool hasContactId = NativeMethods.HidP_GetUsageValue(NativeMethods.HidP_Input, 0x0D, 1, 0x51, out uint contactId, ppd, _reportScratch, sizeHid) == NativeMethods.HIDP_STATUS_SUCCESS;
            bool hasX = NativeMethods.HidP_GetUsageValue(NativeMethods.HidP_Input, 0x01, 1, 0x30, out uint x, ppd, _reportScratch, sizeHid) == NativeMethods.HIDP_STATUS_SUCCESS;
            bool hasY = NativeMethods.HidP_GetUsageValue(NativeMethods.HidP_Input, 0x01, 1, 0x31, out uint y, ppd, _reportScratch, sizeHid) == NativeMethods.HIDP_STATUS_SUCCESS;
            NativeMethods.HidP_GetUsageValue(NativeMethods.HidP_Input, 0x0D, 0, 0x54, out uint contactCount, ppd, _reportScratch, sizeHid);
            bool hasScanTime = NativeMethods.HidP_GetUsageValue(NativeMethods.HidP_Input, 0x0D, 0, 0x56, out uint scanTime, ppd, _reportScratch, sizeHid) == NativeMethods.HIDP_STATUS_SUCCESS;

            if (contactCount > 0)
            {
                if (_frameReceivedContacts > 0)
                {
                    EmitHybridFrame();
                }
                _frameExpectedContacts = (int)contactCount;
                _frameReceivedContacts = 0;
                _frameScanTime = hasScanTime ? scanTime : 0;
                _frameActiveTips = 0;
                _frameLowConfidence = false;
                _frameFirstX = null;
                _frameFirstY = null;
                _frameFirstContactId = 0;
                _frameHasFirstContact = false;
            }
            else
            {
                if (hasScanTime && _frameReceivedContacts > 0 && scanTime != _frameScanTime)
                {
                    EmitHybridFrame();
                }
                if (_frameExpectedContacts == 0)
                {
                    _frameExpectedContacts = 1;
                    _frameReceivedContacts = 0;
                    _frameScanTime = hasScanTime ? scanTime : 0;
                    _frameActiveTips = 0;
                    _frameLowConfidence = false;
                    _frameFirstX = null;
                    _frameFirstY = null;
                    _frameFirstContactId = 0;
                    _frameHasFirstContact = false;
                }
            }

            _frameReceivedContacts++;
            if (hasTip)
            {
                _frameActiveTips++;
                if (!hasConfidence)
                {
                    _frameLowConfidence = true;
                }
                if (!_frameHasFirstContact)
                {
                    _frameHasFirstContact = true;
                    _frameFirstX = hasX ? x : null;
                    _frameFirstY = hasY ? y : null;
                    _frameFirstContactId = hasContactId ? contactId : 0;
                }
            }

            if (_frameReceivedContacts >= _frameExpectedContacts)
            {
                EmitHybridFrame();
            }
        }
    }

    private void EmitHybridFrame()
    {
        bool tipSwitch = _frameActiveTips > 0;
        int fingerCount = tipSwitch ? _frameActiveTips : 0;
        bool isMulti = _frameExpectedContacts >= 2 || _frameActiveTips >= 2;
        uint? cid = _frameHasFirstContact ? _frameFirstContactId : null;
        uint? fx = _frameFirstX;
        uint? fy = _frameFirstY;
        bool lowConf = _frameLowConfidence;

        ResetHybridFrameAccumulator();
        UpdateTouchState(tipSwitch, fingerCount, fx, fy, lowConf, isSimulated: false, contactId: cid, isMultiContactFrame: isMulti);
    }

    public void UpdateTouchState(
        bool tipSwitch,
        int rawContactCount,
        uint? x,
        uint? y,
        bool lowConfidenceBlob = false,
        bool isSimulated = false,
        uint? contactId = null,
        bool isMultiContactFrame = false)
    {
        long now = Environment.TickCount64;
        Interlocked.Increment(ref _touchpadPackets);
        bool shouldWake = false;

        lock (_stateLock)
        {
            if (!isSimulated)
            {
                _lastTouchpadActivityTick = now;
                _handoffCleanedSinceLastTouchpad = false;
                _handoffResetPending = false;
                _extMouseStreak = 0;
            }

            // Strict keyboard typing guard: ignore palm touches while typing or within 1.5s of last keystroke
            if (!isSimulated && (now - _lastKeyboardTick) < TypingQuietGuardMs)
            {
                _activeFingers = 0;
                _prevFingers = 0;
                _wasTouching = false;
                _armedForLiftReset = false;
                _staticAnomalyDetected = false;
                _lowConfidenceStreakStartTick = 0;
                _lowConfidenceConsecutiveFrames = 0;
                _staticAnomalySource = "";
                _multiFingerSession = false;
                _lastSingleContactId = uint.MaxValue;
                return;
            }

            _lastPacketTick = now;
            int fingers = tipSwitch ? Math.Max(1, rawContactCount) : 0;
            _activeFingers = fingers;

            if (fingers > 0)
            {
                if (fingers >= 2 || isMultiContactFrame)
                {
                    _multiFingerSession = true;
                }

                // Detect if user's finger touched the pad right as ELAN0751 woke up from a reset (contaminating its zero baseline!)
                if (!isSimulated && (now - _lastResetTick) < ContaminatedWakeWindowMs)
                {
                    _contaminatedWake = true;
                    _armedForLiftReset = true;
                }

                if (!_wasTouching)
                {
                    _wasTouching = true;
                    _touchSessionStartTick = now;
                    shouldWake = true;
                }

                // Detect single-frame capacitive centroid teleport jump (>1500 logical units in <=40ms for the SAME single finger)
                if (!isSimulated &&
                    fingers == 1 &&
                    _prevFingers == 1 &&
                    !isMultiContactFrame &&
                    x.HasValue &&
                    y.HasValue &&
                    (now - _prevCoordTick) <= 40 &&
                    (!contactId.HasValue || contactId.Value == _lastSingleContactId))
                {
                    long jump = Math.Abs((long)x.Value - _lastX) + Math.Abs((long)y.Value - _lastY);
                    if (jump > 1500)
                    {
                        _staticAnomalyDetected = true;
                        _staticAnomalySource = "Jump";
                        _armedForLiftReset = true;
                    }
                }

                if (fingers == 1 && !isMultiContactFrame && contactId.HasValue)
                {
                    _lastSingleContactId = contactId.Value;
                }
                else
                {
                    _lastSingleContactId = uint.MaxValue;
                }

                if (lowConfidenceBlob)
                {
                    if (_lowConfidenceStreakStartTick == 0)
                    {
                        _lowConfidenceStreakStartTick = now;
                        shouldWake = true;
                    }
                    _lowConfidenceConsecutiveFrames++;
                    _armedForLiftReset = true;
                    if (ShouldEscalateLowConfidence(_lowConfidenceConsecutiveFrames, now - _lowConfidenceStreakStartTick))
                    {
                        _staticAnomalyDetected = true;
                        if (string.IsNullOrEmpty(_staticAnomalySource))
                        {
                            _staticAnomalySource = "LowConf";
                        }
                    }
                }
                else
                {
                    _lowConfidenceStreakStartTick = 0;
                    _lowConfidenceConsecutiveFrames = 0;
                }

                if (x.HasValue)
                {
                    _lastX = x.Value;
                    if (x.Value > _maxX) _maxX = x.Value;
                }
                if (y.HasValue)
                {
                    _lastY = y.Value;
                    if (y.Value > _maxY) _maxY = y.Value;
                }
                if (x.HasValue && y.HasValue)
                {
                    _prevCoordTick = now;
                }

                long currentHold = now - _touchSessionStartTick;
                if (_accumulatedTouchMs + currentHold >= _config.MinTouchDurationMs)
                {
                    _armedForLiftReset = true;
                }
            }
            else
            {
                _lowConfidenceStreakStartTick = 0;
                _lowConfidenceConsecutiveFrames = 0;
                _lastSingleContactId = uint.MaxValue;
                if (_wasTouching)
                {
                    long heldMs = Math.Max(0, now - _touchSessionStartTick);
                    _accumulatedTouchMs += heldMs;
                    if (_accumulatedTouchMs >= _config.MinTouchDurationMs || _staticAnomalyDetected || _contaminatedWake)
                    {
                        _armedForLiftReset = true;
                    }
                    _wasTouching = false;
                    _lastFingerLiftTick = now;
                    shouldWake = true;
                }
            }

            _prevFingers = fingers;
        }

        if (shouldWake)
        {
            WakeMonitor();
        }
    }

    private async Task MonitorLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            string? triggerReason = null;
            int waitTimeoutMs = -1;
            long now = Environment.TickCount64;

            if (_systemSuspended)
            {
                try { await _wakeSignal.WaitAsync(500, token); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            bool needWakeVerify = false;
            long wakeVerifyRemaining = 0;
            bool runPostGuard = false;
            long postGuardUntil = 0;
            bool mustRestoreSnapshot = false;
            string col04Snapshot = "";
            bool canCheckCol04Now = false;

            lock (_stateLock)
            {
                if (_wakeVerifyAtTick > 0)
                {
                    if (now >= _wakeVerifyAtTick)
                    {
                        _wakeVerifyAtTick = 0;
                        needWakeVerify = true;
                    }
                    else
                    {
                        wakeVerifyRemaining = _wakeVerifyAtTick - now;
                    }
                }

                postGuardUntil = _postResetGuardUntilTick;
                mustRestoreSnapshot = _mustRestoreOsEnabled;
                runPostGuard = (mustRestoreSnapshot || now < postGuardUntil) && !_isResetting;
                col04Snapshot = _col04Path;
                if (runPostGuard && (now - _lastCol04GuardCheckTick) >= 250)
                {
                    _lastCol04GuardCheckTick = now;
                    canCheckCol04Now = true;
                }
            }

            if (needWakeVerify)
            {
                await HandleWakeOrStartupVerificationAsync();
                continue;
            }

            if (runPostGuard)
            {
                int osEnabled = GetOsTouchpadEnabled();
                if (osEnabled == 0)
                {
                    if (!IsAnyKeyboardKeyDown() && !IsForegroundWindowElevated() && !_systemSuspended)
                    {
                        await RestoreOsAndHardwareAsync("Auto: Self-Heal Re-Enable Touchpad");
                        continue;
                    }
                    try { await _wakeSignal.WaitAsync(120, token); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                if (canCheckCol04Now)
                {
                    bool col04Active = !string.IsNullOrEmpty(col04Snapshot) && IsCol04Active(col04Snapshot, out _, out _);
                    if (!col04Active && !string.IsNullOrEmpty(col04Snapshot))
                    {
                        await RestoreOsAndHardwareAsync("Auto: Self-Heal Col04 Surface");
                        continue;
                    }

                    lock (_stateLock)
                    {
                        _mustRestoreOsEnabled = false;
                        if (Environment.TickCount64 >= _postResetGuardUntilTick)
                        {
                            _postResetGuardUntilTick = 0;
                        }
                    }
                }
                else if (!mustRestoreSnapshot && now >= postGuardUntil)
                {
                    lock (_stateLock)
                    {
                        if (Environment.TickCount64 >= _postResetGuardUntilTick && !_mustRestoreOsEnabled)
                        {
                            _postResetGuardUntilTick = 0;
                        }
                    }
                }
            }

            now = Environment.TickCount64;
            lock (_stateLock)
            {
                long sinceTyping = now - _lastKeyboardTick;
                bool urgentAnomaly = _staticAnomalyDetected;
                int effectiveCooldown = urgentAnomaly
                    ? Math.Min(_config.CooldownMs, EmergencyStaticCooldownMs)
                    : _config.CooldownMs;

                if (!_config.AutoResetEnabled || _isResetting)
                {
                    waitTimeoutMs = -1;
                }
                else if (sinceTyping < TypingQuietGuardMs)
                {
                    _armedForLiftReset = _contaminatedWake;
                    _staticAnomalyDetected = false;
                    _lowConfidenceConsecutiveFrames = 0;
                    _staticAnomalySource = "";
                    _handoffResetPending = false;
                    waitTimeoutMs = _contaminatedWake
                        ? (int)Math.Clamp(TypingQuietGuardMs - sinceTyping, 50, 2000)
                        : -1;
                }
                else if (_handoffResetPending && _activeFingers == 0)
                {
                    _handoffResetPending = false;
                    triggerReason = "Auto: External-Mouse Handoff Recovery";
                }
                else if (_activeFingers > 0)
                {
                    if (_config.FreezeWatchdogEnabled)
                    {
                        long sincePacket = now - _lastPacketTick;
                        long blobMs = _lowConfidenceStreakStartTick > 0 ? (now - _lowConfidenceStreakStartTick) : 0;
                        long cdRem = effectiveCooldown - (now - _lastResetTick);
                        if ((sincePacket >= _config.FreezeWatchdogMs || blobMs >= _config.FreezeWatchdogMs) && cdRem <= 0)
                        {
                            _activeFingers = 0;
                            _prevFingers = 0;
                            _wasTouching = false;
                            _lowConfidenceStreakStartTick = 0;
                            _staticAnomalyDetected = true;
                            triggerReason = sincePacket >= _config.FreezeWatchdogMs
                                ? $"Watchdog: Stream Stall ({sincePacket}ms)"
                                : $"Watchdog: Persistent Static Blob ({blobMs}ms)";
                        }
                        else
                        {
                            long untilStall = _config.FreezeWatchdogMs - sincePacket;
                            long untilBlob = _lowConfidenceStreakStartTick > 0
                                ? (_config.FreezeWatchdogMs - blobMs)
                                : long.MaxValue;
                            long untilWatchdog = Math.Max(Math.Min(untilStall, untilBlob), cdRem);
                            waitTimeoutMs = (int)Math.Clamp(untilWatchdog, 25, 5000);
                        }
                    }
                    else
                    {
                        waitTimeoutMs = -1;
                    }
                }
                else if (_armedForLiftReset || _contaminatedWake)
                {
                    int targetLift = ComputeLiftDelayMs(
                        _config.FingerLiftDelayMs,
                        _staticAnomalyDetected,
                        _contaminatedWake,
                        _multiFingerSession);

                    long liftRem = targetLift - (now - _lastFingerLiftTick);
                    long cdRem = effectiveCooldown - (now - _lastResetTick);
                    long neededMs = Math.Max(liftRem, cdRem);

                    if (neededMs <= 0)
                    {
                        long idleMs = now - _lastFingerLiftTick;
                        string srcTag = string.IsNullOrEmpty(_staticAnomalySource) ? "" : $" [{_staticAnomalySource}]";
                        triggerReason = _staticAnomalyDetected
                            ? $"Auto: Static Glitch Recovery{srcTag} ({idleMs}ms idle)"
                            : _contaminatedWake
                                ? $"Auto: Re-Clean Contaminated Wake ({idleMs}ms idle)"
                                : $"Auto: Finger-Lift ({idleMs}ms idle)";
                    }
                    else
                    {
                        waitTimeoutMs = (int)Math.Clamp(neededMs, 15, 5000);
                    }
                }
                else
                {
                    waitTimeoutMs = -1;
                }

                if (wakeVerifyRemaining > 0)
                {
                    int wv = (int)Math.Clamp(wakeVerifyRemaining, 25, 1500);
                    waitTimeoutMs = waitTimeoutMs < 0 ? wv : Math.Min(waitTimeoutMs, wv);
                }
                if (_mustRestoreOsEnabled || now < _postResetGuardUntilTick)
                {
                    waitTimeoutMs = waitTimeoutMs < 0 ? 200 : Math.Min(waitTimeoutMs, 200);
                }
            }

            if (triggerReason is not null)
            {
                await ExecuteResetAsync(triggerReason, isAuto: true);
                continue;
            }

            try
            {
                if (waitTimeoutMs < 0)
                {
                    await _wakeSignal.WaitAsync(token);
                }
                else
                {
                    await _wakeSignal.WaitAsync(waitTimeoutMs, token);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task SimulateTouchAndLiftAsync()
    {
        uint[] xs = { 900, 1350, 1850, 2350, 2750 };
        uint[] ys = { 1300, 1180, 1040, 920, 820 };
        for (int i = 0; i < xs.Length; i++)
        {
            UpdateTouchState(tipSwitch: true, rawContactCount: 1, x: xs[i], y: ys[i], lowConfidenceBlob: false, isSimulated: true);
            await Task.Delay(55);
        }
        UpdateTouchState(tipSwitch: false, rawContactCount: 0, x: 2750, y: 820, lowConfidenceBlob: false, isSimulated: true);
    }

    public async Task<ResetResult> ExecuteResetAsync(string reason, bool isAuto)
    {
        if (!await _resetLock.WaitAsync(0))
        {
            return new ResetResult(false, 0, "Busy", false, "Reset already in progress");
        }

        try
        {
            GuardConfig cfg;
            string col04;
            string acpiNode;
            bool isAnomaly;
            int escalationTier;
            lock (_stateLock)
            {
                if (isAuto)
                {
                    if (_activeFingers > 0)
                    {
                        return new ResetResult(false, 0, _config.Mode.ToString(), true, "Aborted: finger re-touched pad");
                    }
                    if ((Environment.TickCount64 - _lastKeyboardTick) < TypingQuietGuardMs || IsAnyKeyboardKeyDown())
                    {
                        _armedForLiftReset = _contaminatedWake;
                        _staticAnomalyDetected = false;
                        _lowConfidenceConsecutiveFrames = 0;
                        _staticAnomalySource = "";
                        return new ResetResult(false, 0, _config.Mode.ToString(), true, "Aborted: user is typing");
                    }
                }
                long nowTick = Environment.TickCount64;
                cfg = _config;
                col04 = _col04Path;
                acpiNode = _elanAcpiInstanceId;
                isAnomaly = _staticAnomalyDetected ||
                            reason.StartsWith("Watchdog", StringComparison.Ordinal) ||
                            reason.StartsWith("Auto: External-Mouse", StringComparison.Ordinal) ||
                            reason.StartsWith("Auto: Static", StringComparison.Ordinal);
                escalationTier = ComputeEscalationTier(isAuto, isAnomaly, _consecutiveAnomalyResets, nowTick - _lastAnomalyResetTick);
                _isResetting = true;
            }

            StateChanged?.Invoke();

            if (string.IsNullOrEmpty(col04) || string.IsNullOrEmpty(acpiNode))
            {
                DiscoverElanDevices();
                lock (_stateLock)
                {
                    col04 = _col04Path;
                    acpiNode = _elanAcpiInstanceId;
                }
            }

            int i2cSettleMs = escalationTier <= 0
                ? cfg.SettleDelayMs
                : Math.Max(cfg.SettleDelayMs, GetDeepTierTimings(escalationTier).HoldMs);

            // Release BOTH Col03 (Touchpad) and Col01 (Mouse) sinks so ELAN0751 has ZERO open handles during D3 sleep
            await RunOnUiThreadAsync(() => RegisterRawInputOnUiThread(enableTouchpadAndMouse: false, enableKeyboardGuard: true));

            ResetResult result;
            try
            {
                result = cfg.Mode switch
                {
                    ResetMode.CombinedOsAndI2c => await RunConfirmedFullPowerCycleAsync(col04, acpiNode, cfg.SettleDelayMs, escalationTier, !isAuto),
                    ResetMode.HybridI2cReset => await RunZeroHandleI2cResetAsync(col04, cycleSurface: true, cycleMode: true, i2cSettleMs),
                    ResetMode.SurfaceSwitchOnly => await RunZeroHandleI2cResetAsync(col04, cycleSurface: true, cycleMode: false, i2cSettleMs),
                    ResetMode.InputModeCycle => await RunZeroHandleI2cResetAsync(col04, cycleSurface: false, cycleMode: true, i2cSettleMs),
                    ResetMode.OsToggleF24 => await RunConfirmedFullPowerCycleAsync(col04, acpiNode, cfg.SettleDelayMs, escalationTier, !isAuto),
                    _ => await RunConfirmedFullPowerCycleAsync(col04, acpiNode, cfg.SettleDelayMs, escalationTier, !isAuto)
                };
            }
            finally
            {
                await RunOnUiThreadAsync(() => RegisterRawInputOnUiThread(enableTouchpadAndMouse: true, enableKeyboardGuard: true));
            }

            long doneTick = Environment.TickCount64;
            bool needPostGuardWake;
            lock (_stateLock)
            {
                _lastResetTick = doneTick;
                _armedForLiftReset = false;
                _staticAnomalyDetected = false;
                _contaminatedWake = false;
                _handoffResetPending = false;
                _accumulatedTouchMs = 0;
                _lowConfidenceStreakStartTick = 0;
                _lowConfidenceConsecutiveFrames = 0;
                _staticAnomalySource = "";
                _multiFingerSession = false;
                _lastSingleContactId = uint.MaxValue;
                _lastEscalationTier = escalationTier;
                if (isAnomaly)
                {
                    _consecutiveAnomalyResets = (doneTick - _lastAnomalyResetTick <= AnomalyEscalationWindowMs)
                        ? Math.Min(_consecutiveAnomalyResets + 1, 5)
                        : 1;
                    _lastAnomalyResetTick = doneTick;
                }
                else if (!isAuto)
                {
                    _consecutiveAnomalyResets = Math.Max(_consecutiveAnomalyResets, 2);
                    _lastAnomalyResetTick = doneTick;
                }
                else if (result.Success)
                {
                    _consecutiveAnomalyResets = 0;
                }
                if (result.Success)
                {
                    _totalResets++;
                    _lastResetDurationMs = Math.Round(result.DurationMs, 1);
                    _lastResetReason = reason;
                    _lastResetTime = DateTime.Now.ToString("HH:mm:ss.fff");
                }
                _isResetting = false;
                needPostGuardWake = _mustRestoreOsEnabled || doneTick < _postResetGuardUntilTick;
            }

            AddEvent(reason, result.Mode, result.DurationMs, result.Success, result.ReadbackVerified, result.Detail);
            if (needPostGuardWake)
            {
                WakeMonitor();
            }
            StateChanged?.Invoke();
            return result;
        }
        finally
        {
            _isResetting = false;
            _resetLock.Release();
        }
    }

    private async Task HandleWakeOrStartupVerificationAsync()
    {
        await _resetLock.WaitAsync();
        string col04;
        bool doWakeRecalibrate = false;
        bool autoEnabled = false;
        try
        {
            lock (_stateLock)
            {
                _isResetting = true;
            }
            StateChanged?.Invoke();

            await RunOnUiThreadAsync(() =>
            {
                RegisterRawInputOnUiThread(enableTouchpadAndMouse: false, enableKeyboardGuard: true);
                ClearDeviceCachesOnUiThread();
            });

            DiscoverElanDevices();

            await RunOnUiThreadAsync(() =>
            {
                RegisterRawInputOnUiThread(enableTouchpadAndMouse: true, enableKeyboardGuard: true);
            });

            lock (_stateLock)
            {
                col04 = _col04Path;
                _isResetting = false;
                doWakeRecalibrate = _wakeRecalibrationPending;
                _wakeRecalibrationPending = false;
                autoEnabled = _config.AutoResetEnabled;
            }
        }
        finally
        {
            _isResetting = false;
            _resetLock.Release();
        }

        bool needsRestore = GetOsTouchpadEnabled() == 0;
        if (!needsRestore && !string.IsNullOrEmpty(col04))
        {
            needsRestore = !IsCol04Active(col04, out byte m, out byte s) || m != 0x03 || s != 0x03;
        }

        if (needsRestore)
        {
            lock (_stateLock)
            {
                _mustRestoreOsEnabled = true;
                _postResetGuardUntilTick = Environment.TickCount64 + 2500;
            }
            WakeMonitor();
        }
        else if (doWakeRecalibrate && autoEnabled && !_systemSuspended)
        {
            await ExecuteResetAsync("Auto: Post-Sleep Wake Recalibration", isAuto: true);
        }
        StateChanged?.Invoke();
    }

    private async Task RestoreOsAndHardwareAsync(string reason)
    {
        if (!await _resetLock.WaitAsync(0))
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        bool sentF24 = false;
        string col04;
        try
        {
            lock (_stateLock)
            {
                col04 = _col04Path;
                _isResetting = true;
            }
            StateChanged?.Invoke();

            if (string.IsNullOrEmpty(col04))
            {
                DiscoverElanDevices();
                lock (_stateLock) col04 = _col04Path;
            }

            if (GetOsTouchpadEnabled() == 0 && !IsAnyKeyboardKeyDown() && !IsForegroundWindowElevated() && !_systemSuspended)
            {
                if (SendCtrlWinF24() > 0)
                {
                    sentF24 = true;
                    for (int w = 0; w < 40; w++)
                    {
                        if (GetOsTouchpadEnabled() == 1) break;
                        await Task.Delay(5);
                    }
                }
            }

            bool osOn = GetOsTouchpadEnabled() == 1;
            bool col04Ok = false;
            string colErr = "";
            if (!string.IsNullOrEmpty(col04))
            {
                if (osOn || !IsCol04Active(col04, out _, out _))
                {
                    col04Ok = WriteCol04OnAndVerify(col04, cycleSurface: true, cycleMode: true, out colErr);
                }
                else
                {
                    col04Ok = IsCol04Active(col04, out _, out _);
                }
            }

            sw.Stop();
            bool success = osOn && col04Ok;
            string detail = success
                ? "Self-Heal restored OS Touchpad=ON + I2C Col04 (Mode=3, Surf=3)"
                : $"Partial/Deferred Self-Heal: osOn={osOn}, col04Ok={col04Ok} ({colErr})";

            long doneTick = Environment.TickCount64;
            lock (_stateLock)
            {
                if (success)
                {
                    _totalResets++;
                    _lastResetDurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                    _lastResetReason = reason;
                    _lastResetTime = DateTime.Now.ToString("HH:mm:ss.fff");
                }
                _lastResetTick = doneTick;
                _armedForLiftReset = false;
                _staticAnomalyDetected = false;
                _contaminatedWake = false;
                _handoffResetPending = false;
                _accumulatedTouchMs = 0;
                _lowConfidenceStreakStartTick = 0;
                _lowConfidenceConsecutiveFrames = 0;
                _staticAnomalySource = "";
                _multiFingerSession = false;
                _lastSingleContactId = uint.MaxValue;
                if (sentF24 || !success)
                {
                    _postResetGuardUntilTick = doneTick + 2000;
                }
                _mustRestoreOsEnabled = !osOn || !col04Ok;
                _isResetting = false;
            }

            AddEvent(reason, "SelfHeal", sw.Elapsed.TotalMilliseconds, success, col04Ok && osOn, detail);
            StateChanged?.Invoke();
        }
        finally
        {
            _isResetting = false;
            _resetLock.Release();
        }
    }

    private async Task<ResetResult> RunConfirmedFullPowerCycleAsync(
        string col04Path,
        string acpiNodeId,
        int settleMs,
        int escalationTier,
        bool isManual)
    {
        var sw = Stopwatch.StartNew();
        bool confirmedOff = false;
        bool f24Sent = false;
        bool hwD3Confirmed = false;
        long d3EntryMs = 0;
        int d3SoakMs = 0;
        int lastPowerState = -1;

        // Give manual hotkey triggers (e.g. F9 WM_HOTKEY on keydown) a short release grace window so key-down doesn't block F24
        if (isManual)
        {
            for (int k = 0; k < 24; k++)
            {
                if (!IsAnyKeyboardKeyDown() || _systemSuspended) break;
                await Task.Delay(15);
            }
        }

        bool typingSafe;
        lock (_stateLock)
        {
            typingSafe = isManual || (Environment.TickCount64 - _lastKeyboardTick) >= TypingQuietGuardMs;
        }

        bool canUseF24 = typingSafe && !IsAnyKeyboardKeyDown() && !IsForegroundWindowElevated() && !_systemSuspended;

        // 1. Always cycle both Surface=0 and InputMode=0 so ELAN0751 firmware actually re-initializes PTP Mode 3 even when ETDService keeps ACPI in D0
        bool offOk = WriteCol04OffAndClose(col04Path, cycleSurface: true, cycleMode: true, out string offErr);

        // 2. Toggle OS Precision Touchpad OFF only if safe from UIPI & typing drops
        if (canUseF24)
        {
            if (GetOsTouchpadEnabled() == 1)
            {
                lock (_stateLock)
                {
                    _mustRestoreOsEnabled = true;
                }
                f24Sent = SendCtrlWinF24() > 0;
            }

            if (f24Sent)
            {
                for (int w = 0; w < 40; w++)
                {
                    if (GetOsTouchpadEnabled() == 0)
                    {
                        confirmedOff = true;
                        break;
                    }
                    await Task.Delay(4);
                }
            }
        }

        // 3. Hold ELAN0751 with ZERO open handles; on deep tiers, poll ACPI\ELAN0751 every 50ms up to bounded targetHoldMs
        var holdSw = Stopwatch.StartNew();
        if (escalationTier <= 0)
        {
            int fastHoldMs = Math.Clamp(settleMs, 15, 600);
            await Task.Delay(fastHoldMs);
        }
        else
        {
            (int targetHoldMs, int soakMs) = GetDeepTierTimings(escalationTier);
            d3SoakMs = soakMs;

            if (confirmedOff && !string.IsNullOrEmpty(acpiNodeId))
            {
                while (holdSw.ElapsedMilliseconds < targetHoldMs)
                {
                    lastPowerState = GetAcpiDevicePowerState(acpiNodeId);
                    if (lastPowerState == NativeMethods.PowerDeviceD3)
                    {
                        hwD3Confirmed = true;
                        d3EntryMs = holdSw.ElapsedMilliseconds;
                        break;
                    }
                    int stepMs = Math.Min(50, (int)Math.Max(1, targetHoldMs - holdSw.ElapsedMilliseconds));
                    await Task.Delay(stepMs);
                }

                if (hwD3Confirmed)
                {
                    await Task.Delay(d3SoakMs);
                }
            }
            else
            {
                await Task.Delay(targetHoldMs);
            }
        }
        long totalSleepMs = holdSw.ElapsedMilliseconds;

        // 4. Toggle OS Precision Touchpad back ON and poll fast (4ms) until Windows confirms Status\Enabled == 1
        if (f24Sent || GetOsTouchpadEnabled() == 0)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (GetOsTouchpadEnabled() == 1) break;
                if (!IsAnyKeyboardKeyDown() && !IsForegroundWindowElevated() && !_systemSuspended)
                {
                    SendCtrlWinF24();
                    for (int w = 0; w < 30; w++)
                    {
                        await Task.Delay(4);
                        if (GetOsTouchpadEnabled() == 1) break;
                    }
                }
                else
                {
                    await Task.Delay(25);
                }
            }
        }

        // Allow ELAN0751 firmware a short post-D3 wake stabilization before forcing Col04 feature reports
        if (escalationTier >= 2 || hwD3Confirmed)
        {
            await Task.Delay(40);
        }

        // 5. Re-open Col04, enforce PTP Mode 3 + Surface ON, verify BOTH Report 0x03 & Report 0x05 readbacks, and close handle
        bool onVerified = WriteCol04OnAndVerify(col04Path, cycleSurface: true, cycleMode: true, out string onErr);

        sw.Stop();
        bool osOn = GetOsTouchpadEnabled() == 1;
        lock (_stateLock)
        {
            _postResetGuardUntilTick = Environment.TickCount64 + 2500;
            _mustRestoreOsEnabled = !osOn || !onVerified;
        }

        bool ok = offOk && onVerified && osOn;
        string detail;
        if (!ok)
        {
            detail = $"offOk={offOk} ({offErr}), onVerified={onVerified} ({onErr}), osOn={osOn}";
        }
        else if (escalationTier >= 1 && hwD3Confirmed)
        {
            detail = $"Deep Tier {escalationTier}: HW D3 confirmed in {d3EntryMs}ms + {d3SoakMs}ms soak (OS 1->0->1 + PTP=3, Surf=3)";
        }
        else if (escalationTier >= 1 && confirmedOff)
        {
            detail = $"Deep Tier {escalationTier}: OS 1->0->1 + Mode 0->3 {totalSleepMs}ms hold (ACPI={FormatPowerState(lastPowerState)}; PTP=3, Surf=3)";
        }
        else if (confirmedOff)
        {
            detail = $"Confirmed Zero-Handle D3 ({totalSleepMs}ms sleep, OS 1->0->1 + PTP=3, Surf=3)";
        }
        else if (f24Sent)
        {
            detail = $"OS F24 + {totalSleepMs}ms Zero-Handle I2C verified (OS=ON, PTP=3, Surf=3)";
        }
        else
        {
            detail = $"Silent {totalSleepMs}ms Zero-Handle I2C (skipped F24: elevated/typing guard; PTP=3, Surf=3)";
        }

        return new ResetResult(ok, sw.Elapsed.TotalMilliseconds, "CombinedOsAndI2c", onVerified && osOn, detail);
    }

    private static async Task<ResetResult> RunZeroHandleI2cResetAsync(
        string col04Path,
        bool cycleSurface,
        bool cycleMode,
        int settleMs)
    {
        string modeName = (cycleSurface && cycleMode)
            ? "HybridI2cReset"
            : cycleSurface ? "SurfaceSwitchOnly" : "InputModeCycle";

        var sw = Stopwatch.StartNew();
        bool offOk = WriteCol04OffAndClose(col04Path, cycleSurface, cycleMode, out string offErr);

        // Zero handles held open on Col04 across the settle interval!
        await Task.Delay(settleMs);

        bool verified = WriteCol04OnAndVerify(col04Path, cycleSurface, cycleMode, out string onErr);
        sw.Stop();

        bool fullSuccess = offOk && verified;
        string detail = fullSuccess
            ? $"Zero-Handle I2C Col04 ({settleMs}ms settle) verified active (PTP Mode=3)"
            : $"offOk={offOk} ({offErr}), verified={verified} ({onErr})";

        return new ResetResult(fullSuccess, sw.Elapsed.TotalMilliseconds, modeName, verified, detail);
    }

    private static bool WriteCol04OffAndClose(string col04Path, bool cycleSurface, bool cycleMode, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(col04Path))
        {
            error = "Col04 path empty";
            return false;
        }

        using SafeFileHandle h4 = NativeMethods.CreateFile(
            col04Path,
            0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (h4.IsInvalid)
        {
            error = $"Win32={Marshal.GetLastWin32Error()}";
            return false;
        }

        bool ok = true;
        if (cycleSurface)
        {
            byte[] surfOff = { 0x05, 0x00, 0x00 };
            ok &= NativeMethods.HidD_SetFeature(h4, surfOff, surfOff.Length);
        }
        if (cycleMode)
        {
            byte[] modeMouse = { 0x03, 0x00, 0x00 };
            ok &= NativeMethods.HidD_SetFeature(h4, modeMouse, modeMouse.Length);
        }
        return ok;
    }

    private static bool WriteCol04OnAndVerify(string col04Path, bool cycleSurface, bool cycleMode, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(col04Path))
        {
            error = "Col04 path empty";
            return false;
        }

        for (int attempt = 0; attempt < 4; attempt++)
        {
            using SafeFileHandle h4 = NativeMethods.CreateFile(
                col04Path,
                0,
                NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
                IntPtr.Zero,
                NativeMethods.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (h4.IsInvalid)
            {
                error = $"Win32={Marshal.GetLastWin32Error()}";
                Thread.Sleep(15);
                continue;
            }

            bool stepOk = true;
            if (cycleMode)
            {
                byte[] modePtp = { 0x03, 0x03, 0x00 };
                stepOk &= NativeMethods.HidD_SetFeature(h4, modePtp, modePtp.Length);
            }
            if (cycleSurface)
            {
                byte[] surfOn = { 0x05, 0x03, 0x00 };
                stepOk &= NativeMethods.HidD_SetFeature(h4, surfOn, surfOn.Length);
            }

            byte[] check3 = { 0x03, 0x00, 0x00 };
            byte[] check5 = { 0x05, 0x00, 0x00 };
            bool got3 = NativeMethods.HidD_GetFeature(h4, check3, check3.Length);
            bool got5 = !cycleSurface || NativeMethods.HidD_GetFeature(h4, check5, check5.Length);
            if (stepOk && got3 && check3[1] == 0x03 && (!cycleSurface || (got5 && check5[1] == 0x03)))
            {
                return true;
            }

            error = $"stepOk={stepOk}, got3={got3}, mode={check3[1]}, got5={got5}, surf={check5[1]}";
            Thread.Sleep(15);
        }

        return false;
    }

    private static bool IsCol04Active(string col04Path, out byte mode, out byte surf)
    {
        mode = 0;
        surf = 0;
        if (string.IsNullOrEmpty(col04Path)) return false;

        using SafeFileHandle h4 = NativeMethods.CreateFile(
            col04Path,
            0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero,
            NativeMethods.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (h4.IsInvalid) return false;

        byte[] r3 = { 0x03, 0x00, 0x00 };
        byte[] r5 = { 0x05, 0x00, 0x00 };
        bool g3 = NativeMethods.HidD_GetFeature(h4, r3, r3.Length);
        bool g5 = NativeMethods.HidD_GetFeature(h4, r5, r5.Length);
        mode = r3[1];
        surf = r5[1];
        return g3 && g5 && mode == 0x03 && surf == 0x03;
    }

    private static bool IsForegroundWindowElevated()
    {
        IntPtr hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return true;

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return true;

        IntPtr hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == IntPtr.Zero) return true;

        try
        {
            if (!NativeMethods.OpenProcessToken(hProc, NativeMethods.TOKEN_QUERY, out IntPtr hTok))
                return true;

            try
            {
                uint needed = 0;
                NativeMethods.GetTokenInformation(hTok, NativeMethods.TokenIntegrityLevel, IntPtr.Zero, 0, out needed);
                if (needed == 0 || needed > 4096) return true;

                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!NativeMethods.GetTokenInformation(hTok, NativeMethods.TokenIntegrityLevel, buf, needed, out _))
                        return true;

                    IntPtr sid = Marshal.ReadIntPtr(buf);
                    if (sid == IntPtr.Zero) return true;

                    IntPtr countPtr = NativeMethods.GetSidSubAuthorityCount(sid);
                    if (countPtr == IntPtr.Zero) return true;
                    byte cnt = Marshal.ReadByte(countPtr);
                    if (cnt == 0) return true;

                    IntPtr ridPtr = NativeMethods.GetSidSubAuthority(sid, (uint)(cnt - 1));
                    if (ridPtr == IntPtr.Zero) return true;
                    uint rid = (uint)Marshal.ReadInt32(ridPtr);
                    return rid >= NativeMethods.SECURITY_MANDATORY_HIGH_RID;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hTok);
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    private static bool IsAnyKeyboardKeyDown()
    {
        for (int vk = 0x08; vk <= 0xFE; vk++)
        {
            if (vk == NativeMethods.VK_F24) continue;
            if ((NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0)
                return true;
        }
        return false;
    }

    private static uint SendCtrlWinF24()
    {
        static NativeMethods.INPUT Key(ushort vk, bool up)
        {
            var inp = new NativeMethods.INPUT { type = NativeMethods.INPUT_KEYBOARD };
            inp.u.ki.wVk = vk;
            inp.u.ki.dwFlags = up ? NativeMethods.KEYEVENTF_KEYUP : 0;
            return inp;
        }

        NativeMethods.INPUT[] inputs =
        {
            Key(NativeMethods.VK_LCONTROL, false),
            Key(NativeMethods.VK_LWIN, false),
            Key(NativeMethods.VK_F24, false),
            Key(NativeMethods.VK_F24, true),
            Key(NativeMethods.VK_LWIN, true),
            Key(NativeMethods.VK_LCONTROL, true)
        };

        return NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    private static int GetOsTouchpadEnabled()
    {
        try
        {
            using RegistryKey? k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status");
            return k?.GetValue("Enabled") is int v ? v : 1;
        }
        catch
        {
            return 1;
        }
    }

    public void EnsureHardwareRestoredSynchronously()
    {
        string col04;
        lock (_stateLock) col04 = _col04Path;
        if (!string.IsNullOrEmpty(col04))
        {
            try
            {
                WriteCol04OnAndVerify(col04, cycleSurface: true, cycleMode: true, out _);
            }
            catch { }
        }

        if (GetOsTouchpadEnabled() == 0 && !IsAnyKeyboardKeyDown() && !IsForegroundWindowElevated())
        {
            SendCtrlWinF24();
        }
    }

    private string GetDeviceName(IntPtr hDevice)
    {
        if (_deviceNames.TryGetValue(hDevice, out string? cached))
            return cached;

        uint chars = 0;
        NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_DEVICENAME, (StringBuilder?)null, ref chars);
        if (chars == 0) return "";

        var sb = new StringBuilder((int)chars + 2);
        NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_DEVICENAME, sb, ref chars);
        string name = sb.ToString();
        _deviceNames[hDevice] = name;
        return name;
    }

    private IntPtr GetPreparsedDataForHandle(IntPtr hDevice)
    {
        if (_preparsedCache.TryGetValue(hDevice, out IntPtr cached))
            return cached;

        uint byteSize = 0;
        NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, IntPtr.Zero, ref byteSize);
        if (byteSize == 0 || byteSize > 65536) return IntPtr.Zero;

        IntPtr buf = Marshal.AllocHGlobal((int)byteSize);
        if (NativeMethods.GetRawInputDeviceInfo(hDevice, NativeMethods.RIDI_PREPARSEDDATA, buf, ref byteSize) == unchecked((uint)-1))
        {
            Marshal.FreeHGlobal(buf);
            return IntPtr.Zero;
        }

        if (!_preparsedCache.TryAdd(hDevice, buf))
        {
            Marshal.FreeHGlobal(buf);
            return _preparsedCache[hDevice];
        }
        return buf;
    }

    private void AddEvent(string reason, string mode, double durationMs, bool success, bool verified, string detail)
    {
        var entry = new ResetEventEntry(
            DateTime.Now.ToString("HH:mm:ss.fff"),
            reason,
            mode,
            Math.Round(durationMs, 1),
            success,
            verified,
            detail);

        lock (_recentEvents)
        {
            _recentEvents.AddFirst(entry);
            while (_recentEvents.Count > 30)
            {
                _recentEvents.RemoveLast();
            }
        }
    }

    public object GetTelemetrySnapshot()
    {
        long now = Environment.TickCount64;
        GuardConfig cfg;
        bool hw;
        string c3, c4, acpiId;
        int fingers, streak, lastTier;
        uint x, y, mx, my;
        long tpPkts = Interlocked.Read(ref _touchpadPackets);
        long extPkts = Interlocked.Read(ref _externalMousePackets);
        long resets;
        double lastDur;
        string lastReason, lastTime;
        bool resetting, armed;
        long sinceLiftMs, cooldownRemMs;
        string statusState;

        lock (_stateLock)
        {
            cfg = _config;
            hw = _hardwareFound;
            c3 = _col03Path;
            c4 = _col04Path;
            acpiId = _elanAcpiInstanceId;
            fingers = _activeFingers;
            streak = _consecutiveAnomalyResets;
            lastTier = _lastEscalationTier;
            x = _lastX;
            y = _lastY;
            mx = _maxX;
            my = _maxY;
            resets = _totalResets;
            lastDur = _lastResetDurationMs;
            lastReason = _lastResetReason;
            lastTime = _lastResetTime;
            resetting = _isResetting;
            armed = _armedForLiftReset || _contaminatedWake;
            bool urgent = _staticAnomalyDetected || _contaminatedWake;
            int effCd = urgent ? Math.Min(cfg.CooldownMs, EmergencyStaticCooldownMs) : cfg.CooldownMs;

            sinceLiftMs = fingers > 0 ? 0 : Math.Max(0, now - _lastFingerLiftTick);
            cooldownRemMs = Math.Max(0, effCd - (now - _lastResetTick));

            if (!cfg.AutoResetEnabled)
                statusState = "Paused";
            else if (resetting)
                statusState = "Recalibrating";
            else if ((now - _lastKeyboardTick) < TypingQuietGuardMs)
                statusState = "TypingGuard";
            else if (fingers > 0)
                statusState = "Touching";
            else if (armed)
                statusState = cooldownRemMs > 0 ? "WaitingCooldown" : "PendingLiftReset";
            else
                statusState = "ArmedIdle";
        }

        ResetEventEntry[] eventsCopy;
        lock (_recentEvents)
        {
            eventsCopy = _recentEvents.ToArray();
        }

        return new
        {
            laptopModel = "HP OMEN 16 (ELAN0751)",
            controllerName = "ELAN0751 I2C Precision Touchpad",
            hardwareConnected = hw,
            rawInputRegistered = _rawInputRegistered,
            rawInputLastError = _rawInputLastError,
            osTouchpadEnabled = GetOsTouchpadEnabled() == 1,
            acpiPowerState = FormatPowerState(GetAcpiDevicePowerState(acpiId)),
            consecutiveAnomalies = streak,
            lastEscalationTier = lastTier,
            col03Connected = !string.IsNullOrEmpty(c3),
            col04Connected = !string.IsNullOrEmpty(c4),
            statusState,
            activeFingers = fingers,
            armedForLiftReset = armed,
            lastX = x,
            lastY = y,
            maxX = mx,
            maxY = my,
            touchpadPackets = tpPkts,
            externalMousePackets = extPkts,
            totalResets = resets,
            lastResetDurationMs = lastDur,
            lastResetReason = lastReason,
            lastResetTime = lastTime,
            sinceLiftMs,
            cooldownRemainingMs = cooldownRemMs,
            config = cfg,
            recentEvents = eventsCopy
        };
    }

    public void Dispose()
    {
        _cts.Cancel();
        WakeMonitor();
        EnsureHardwareRestoredSynchronously();
        if (_rawInputBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_rawInputBuffer);
            _rawInputBuffer = IntPtr.Zero;
        }
        foreach (var kv in _preparsedCache)
        {
            if (kv.Value != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(kv.Value);
            }
        }
        _preparsedCache.Clear();
        _resetLock.Dispose();
        _wakeSignal.Dispose();
        _cts.Dispose();
    }
}
