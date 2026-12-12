using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace OmenTrackpadGuard;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ResetMode
{
    CombinedOsAndI2c,
    HybridI2cReset,
    SurfaceSwitchOnly,
    InputModeCycle,
    OsToggleF24
}

public sealed class GuardConfig
{
    public bool AutoResetEnabled { get; set; } = true;
    public ResetMode Mode { get; set; } = ResetMode.CombinedOsAndI2c;

    public int FingerLiftDelayMs { get; set; } = 180;
    public int SettleDelayMs { get; set; } = 45;
    public int CooldownMs { get; set; } = 950;
    public int MinTouchDurationMs { get; set; } = 40;
    public bool FreezeWatchdogEnabled { get; set; } = true;
    public int FreezeWatchdogMs { get; set; } = 1800;
    public string PanicHotkey { get; set; } = "F9";
    public bool StartWithWindows { get; set; } = true;
    public int WebPort { get; set; } = 17510;

    public void Clamp()
    {
        FingerLiftDelayMs = Math.Clamp(FingerLiftDelayMs, 80, 3000);
        SettleDelayMs = Math.Clamp(SettleDelayMs, 15, 800);
        CooldownMs = Math.Clamp(CooldownMs, 250, 15000);
        MinTouchDurationMs = Math.Clamp(MinTouchDurationMs, 0, 3000);
        FreezeWatchdogMs = Math.Clamp(FreezeWatchdogMs, 600, 8000);
        WebPort = Math.Clamp(WebPort, 1024, 65535);
        if (string.IsNullOrWhiteSpace(PanicHotkey))
        {
            PanicHotkey = "None";
        }
    }
}

public static class ConfigStore
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string RunValueName = "OmenTrackpadGuard";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public static GuardConfig Load()
    {
        GuardConfig cfg = new();
        bool existed = File.Exists(ConfigPath);
        try
        {
            if (existed)
            {
                string json = File.ReadAllText(ConfigPath);
                var loaded = JsonSerializer.Deserialize<GuardConfig>(json, JsonOpts);
                if (loaded is not null)
                {
                    cfg = loaded;
                }
            }
        }
        catch { }

        if (existed)
        {
            cfg.StartWithWindows = IsStartupRegistered();
        }
        else
        {
            SetStartupRegistered(cfg.StartWithWindows);
            Save(cfg);
        }

        cfg.Clamp();
        return cfg;
    }

    public static void Save(GuardConfig cfg)
    {
        cfg.Clamp();
        SetStartupRegistered(cfg.StartWithWindows);
        string json = JsonSerializer.Serialize(cfg, JsonOpts);
        File.WriteAllText(ConfigPath, json);
    }

    public static bool IsStartupRegistered()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            bool hasRun = key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
            if (!hasRun) return false;

            using RegistryKey? saKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunPath, writable: false);
            if (saKey?.GetValue(RunValueName) is byte[] bytes && bytes.Length > 0 && (bytes[0] == 3 || bytes[0] == 1))
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void SetStartupRegistered(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            using RegistryKey? saKey = Registry.CurrentUser.CreateSubKey(StartupApprovedRunPath, writable: true);
            if (key is null) return;

            if (enable)
            {
                string exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "OmenTrackpadGuard.exe");
                key.SetValue(RunValueName, $"\"{exePath}\" --startup");
                byte[] enabledBytes = { 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
                saKey?.SetValue(RunValueName, enabledBytes, RegistryValueKind.Binary);
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
