using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using BleAudioBridge.Services;
using Microsoft.Win32;

namespace BleAudioBridge;

public partial class App : Application
{
    private const string MutexName = @"Local\BleAudioBridge_SingleInstance";
    private const string ShowEventName = @"Local\BleAudioBridge_ShowWindow";

    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _listenerCts;
    private AppSettings _settings = new();
    private bool _demoMode;
    private bool _startHidden;
    private bool _showingError;
    private DateTime _lastErrorShown = DateTime.MinValue;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppLog.Write($"OnStartup 开始 args=[{string.Join(" ", e.Args)}] exe=[{Environment.ProcessPath}]");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            AppLog.Write($"AppDomain 未处理异常：{args.ExceptionObject}");
        };

        base.OnStartup(e);

        _demoMode = e.Args.Any(a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase));
        _startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        // 受限启动（Low 完整性，实测 S-1-16-4096）会让 ms-settings: 协议、UWP 设置应用和
        // 部分蓝牙建链全部失效；而签名 MSIX 应用（如 Bleam）运行在 Medium 完整性所以一切正常。
        // 这里在首次启动检测到日志降级时，自动以 runas 提权重启自身一次，恢复到正常权限。
        // 提权失败（用户取消 UAC 或标准用户无密码）则继续以受限模式运行，保留原有兜底逻辑。
        if (!_demoMode &&
            !e.Args.Any(a => a.Equals("--elevated", StringComparison.OrdinalIgnoreCase)) &&
            AppLog.CurrentFile != AppPaths.LogFile)
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) &&
                string.Equals(Path.GetFileNameWithoutExtension(exe), "蓝牙音桥", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var elevated = Process.Start(new ProcessStartInfo(exe)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        Arguments = "--elevated",
                        WorkingDirectory = AppContext.BaseDirectory,
                    });
                    if (elevated is not null)
                    {
                        AppLog.Write("检测到受限启动，已请求提权重启为正常权限");
                        Shutdown();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Write($"自动提权重启失败，继续以受限模式运行：{ex.Message}");
                }
            }
        }

        // 开发诊断：输出当前系统音频端点 / 拓扑 / 会话，用于定位每设备音量绑定。
        if (e.Args.Any(a => a.Equals("--dump-audio", StringComparison.OrdinalIgnoreCase)))
        {
            AppLog.Write("====== 音频拓扑诊断开始 ======");
            var dump = DeviceVolumeService.DumpTopology();
            AppLog.Write(dump);
            AppLog.Write("====== 音频拓扑诊断结束 ======");
            Shutdown();
            return;
        }

        // 开发诊断：按设备名试绑定音量并验证读/写，验证后恢复原值。
        var probeArg = e.Args.FirstOrDefault(a => a.StartsWith("--probe-volume=", StringComparison.OrdinalIgnoreCase));
        if (probeArg is not null)
        {
            var name = probeArg["--probe-volume=".Length..];
            var probe = new DeviceVolumeService();
            if (probe.TryDiscover("probe-device", name))
            {
                probe.TryGetVolume("probe-device", out var before);
                var wrote = probe.SetVolume("probe-device", 0.5f);
                probe.TryGetVolume("probe-device", out var after);
                probe.SetVolume("probe-device", before);
                AppLog.Write($"音量探针结果：before={before:F2} wrote={wrote} after={after:F2}");
            }
            else AppLog.Write("音量探针结果：未绑定");
            Shutdown();
            return;
        }

        // 开发/测试用：--screenshot=<png> 离屏渲染界面；--page=settings 打开设置页；
        // --theme=light|dark|system、--accent=#RRGGBB 临时覆盖外观（不写回配置）。
        string? screenshotPath = null;
        string? startPage = null;
        string? overrideTheme = null;
        string? overrideAccent = null;
        foreach (var arg in e.Args)
        {
            if (arg.StartsWith("--screenshot=", StringComparison.OrdinalIgnoreCase))
                screenshotPath = arg["--screenshot=".Length..].Trim('"');
            else if (arg.StartsWith("--page=", StringComparison.OrdinalIgnoreCase))
                startPage = arg["--page=".Length..].Trim('"');
            else if (arg.StartsWith("--theme=", StringComparison.OrdinalIgnoreCase))
                overrideTheme = arg["--theme=".Length..];
            else if (arg.StartsWith("--accent=", StringComparison.OrdinalIgnoreCase))
                overrideAccent = arg["--accent=".Length..];
        }

        _mutex = new Mutex(true, MutexName, out _ownsMutex);

        if (!_ownsMutex && !_demoMode)
        {
            // 已经有一个实例在跑（多半缩在托盘里）：不弹框，直接叫它把窗口亮出来，然后自己退出。
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
                {
                    existing.Set();
                    existing.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"通知已有实例失败：{ex.Message}");
            }
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            _settings = AppSettings.Load();
            if (overrideTheme is not null) _settings.Theme = overrideTheme;
            if (overrideAccent is not null && AppSettings.IsHexColor(overrideAccent)) _settings.AccentColor = overrideAccent;

            // 以注册表 Run 项为准校准开机自启状态：
            // 配置文件丢失、换过安装目录、或用户手动改过 Run 项时，界面开关与实际行为保持一致。
            if (!_demoMode)
            {
                var runEnabled = StartupManager.IsEnabled();
                if (_settings.AutoStart != runEnabled)
                {
                    _settings.AutoStart = runEnabled;
                    _settings.Save();
                }
                if (runEnabled) StartupManager.SetEnabled(true); // 顺带修正 exe 路径
            }

            ThemeManager.Apply(_settings.Theme, _settings.AccentColor);
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

            var window = new MainWindow(_settings, _demoMode, _startHidden, screenshotPath, startPage);
            MainWindow = window;
            if (!_startHidden)
            {
                window.Show();
            }

            // 监听「第二次启动」的通知：把已经存在的窗口叫出来。
            if (_ownsMutex)
            {
                _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                _listenerCts = new CancellationTokenSource();
                var token = _listenerCts.Token;
                var listener = new Thread(() =>
                {
                    try
                    {
                        while (!token.IsCancellationRequested)
                        {
                            if (_showEvent.WaitOne(500))
                            {
                                Dispatcher.BeginInvoke(() => (MainWindow as MainWindow)?.ShowFromTray());
                            }
                        }
                    }
                    catch
                    {
                        // 退出时事件被释放，忽略。
                    }
                })
                { IsBackground = true, Name = "SingleInstanceListener" };
                listener.Start();
            }

            AppLog.Write($"启动完成 demo={_demoMode} tray={_startHidden} screenshot={screenshotPath is not null}");
        }
        catch (Exception ex)
        {
            AppLog.Write($"启动失败：{ex}");
            MessageBox.Show($"启动失败：{ex.Message}\n\n日志：{AppLog.CurrentFile}", "蓝牙音桥",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_settings.Theme != "system") return;
        // 系统主题变了：重新应用「跟随系统」。
        Dispatcher.BeginInvoke(() => ThemeManager.Apply(_settings.Theme, _settings.AccentColor));
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Write($"未处理异常：{e.Exception}");

        // 防止同一秒刷出一堆框（某个回调反复抛异常、或者 MessageBox 重入时）。
        if (_showingError || DateTime.UtcNow - _lastErrorShown < TimeSpan.FromSeconds(5))
        {
            e.Handled = true;
            return;
        }

        _showingError = true;
        _lastErrorShown = DateTime.UtcNow;
        try
        {
            var msg = e.Exception.InnerException?.Message ?? e.Exception.Message;
            MessageBox.Show($"程序遇到错误：{msg}\n\n详情已写入日志：\n{AppLog.CurrentFile}", "蓝牙音桥",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _showingError = false;
        }
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        try { _listenerCts?.Cancel(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        if (_ownsMutex)
        {
            try { _mutex?.ReleaseMutex(); } catch { }
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
