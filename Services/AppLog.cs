using System.IO;
using System.Text;

namespace BleAudioBridge.Services;

/// <summary>
/// 极简运行日志：平时写 %APPDATA%\蓝牙音桥\logs\app.log；
/// 若该目录不可写（受限启动等），依次退到 exe 旁边的 logs\app.log、%TEMP%\蓝牙音桥\logs\app.log。
/// 写不进去也不影响主流程。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static string? _fallbackFile;
    private static bool _loggedFallbackReason;

    public static string CurrentFile => _fallbackFile ?? AppPaths.LogFile;

    public static void Write(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
        lock (Gate)
        {
            if (_fallbackFile is not null)
            {
                if (TryAppend(_fallbackFile, line, out _)) return;
                _fallbackFile = null;
            }

            var mainPath = AppPaths.LogFile;
            if (TryAppend(mainPath, line, out var mainError)) return;

            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "logs", "app.log"),
                Path.Combine(Path.GetTempPath(), "蓝牙音桥", "logs", "app.log"),
            };
            foreach (var candidate in candidates)
            {
                if (TryAppend(candidate, line, out _))
                {
                    _fallbackFile = candidate;
                    if (!_loggedFallbackReason)
                    {
                        _loggedFallbackReason = true;
                        TryAppend(candidate,
                            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 主日志不可写：{mainPath}；原因：{mainError}{Environment.NewLine}",
                            out _);
                    }
                    return;
                }
            }
        }
    }

    private static bool TryAppend(string path, string line, out string error)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 超过 1 MB 就滚到旧文件，避免无限长。
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 1024 * 1024)
            {
                File.Copy(path, path + ".old", overwrite: true);
                File.WriteAllText(path, string.Empty, Encoding.UTF8);
            }
            File.AppendAllText(path, line, Encoding.UTF8);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}
