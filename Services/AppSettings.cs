using System.IO;
using System.Text.Json;

namespace BleAudioBridge.Services;

/// <summary>用户偏好，存到 %APPDATA%\蓝牙音桥\settings.json。</summary>
public sealed class AppSettings
{
    /// <summary>开机自动启动（登录后后台运行）。</summary>
    public bool AutoStart { get; set; }

    /// <summary>点关闭按钮时：true = 最小化到托盘继续接收；false = 直接退出。</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>主题：light / dark / system。</summary>
    public string Theme { get; set; } = "system";

    /// <summary>强调色，形如 #0067C0。</summary>
    public string AccentColor { get; set; } = "#0067C0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return new AppSettings();
            var json = File.ReadAllText(AppPaths.SettingsFile);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            return loaded.Normalized();
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取设置失败，使用默认值：{ex.Message}");
            return new AppSettings();
        }
    }

    private AppSettings Normalized()
    {
        if (Theme is not ("light" or "dark" or "system")) Theme = "system";
        if (!IsHexColor(AccentColor)) AccentColor = "#0067C0";
        return this;
    }

    public static bool IsHexColor(string? value)
    {
        if (value is null || value.Length != 7 || value[0] != '#') return false;
        for (var i = 1; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i])) return false;
        }
        return true;
    }

    /// <summary>保存设置；返回 false 表示配置目录不可写，设置只在本次运行有效。</summary>
    public bool Save()
    {
        var path = AppPaths.SettingsFile;
        var temp = path + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存设置失败：{ex.Message}");
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            return false;
        }
    }
}
