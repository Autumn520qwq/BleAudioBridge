using System.IO;

namespace BleAudioBridge.Services;

/// <summary>配置与日志目录。设置 BLE_AUDIO_BRIDGE_DATA 环境变量可改到别处（便携/测试用）。</summary>
public static class AppPaths
{
    private static string? _override;

    private static string OverrideRoot
    {
        get
        {
            if (_override is not null) return _override;
            var env = Environment.GetEnvironmentVariable("BLE_AUDIO_BRIDGE_DATA");
            if (!string.IsNullOrWhiteSpace(env))
            {
                _override = env;
            }
            else
            {
                _override = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "蓝牙音桥");
            }
            return _override;
        }
    }

    public static string DataDir
    {
        get
        {
            var dir = OverrideRoot;
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }
    }

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string LogFile => Path.Combine(DataDir, "logs", "app.log");
}
