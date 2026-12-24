using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BleAudioBridge.Interop;
using BleAudioBridge.Models;
using BleAudioBridge.Services;
using Button = System.Windows.Controls.Button;
using RadioButton = System.Windows.Controls.RadioButton;
using Slider = System.Windows.Controls.Slider;
using ToggleButton = System.Windows.Controls.Primitives.ToggleButton;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace BleAudioBridge;

public partial class MainWindow : Window
{
    /// <summary>滑块量程 1~100，直接对应百分比；100 对应系统音量 100%（WASAPI 上限）。</summary>
    private const double MaxVolume = 100.0;

    /// <summary>作者 B 站主页默认地址；也支持用 %APPDATA%\蓝牙音桥\bilibili.txt 覆盖，无需重编译。</summary>
    private const string DefaultBilibiliUrl = "https://space.bilibili.com/525320018";

    /// <summary>检查更新用的 GitHub 仓库（owner/repo）；支持用 %APPDATA%\蓝牙音桥\update-repo.txt 覆盖。</summary>
    private const string DefaultUpdateRepo = "Autumn520qwq/BleAudioBridge";

    private readonly AppSettings _settings;
    private readonly bool _restricted;
    private readonly bool _demo;
    private readonly bool _startHidden;
    private readonly string? _screenshotPath;
    private readonly string? _startPage;
    private readonly ObservableCollection<DeviceItem> _devices = new();
    private readonly AudioSinkService? _sink;
    private readonly DeviceVolumeService _volume = new();
    private readonly DispatcherTimer _mixerTimer;
    private readonly HashSet<string> _draggingIds = new();
    private readonly Dictionary<string, int> _mixerMisses = new();
    private readonly Dictionary<string, DateTime> _lastUserVolumeChange = new(StringComparer.Ordinal);
    private int _volumeWriteLogCount;

    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _trayDisconnectItem;
    private bool _initializing = true;
    private bool _reallyExit;
    private bool _trayTipShown;
    private bool _scanning;
    private bool _syncingVolume;
    private bool _syncingMute;
    private string? _fatalNotice;
    private bool _checkingUpdate;

    public MainWindow(AppSettings settings, bool demo, bool startHidden, string? screenshotPath = null, string? startPage = null)
    {
        _settings = settings;
        _demo = demo;
        _startHidden = startHidden;
        _screenshotPath = screenshotPath;
        _startPage = startPage;

        InitializeComponent();
        // AppLog 在 App.OnStartup 第一行就判定了日志落点；落到降级路径说明进程受限。
        _restricted = !string.Equals(AppLog.CurrentFile, AppPaths.LogFile, StringComparison.OrdinalIgnoreCase);
        DeviceList.ItemsSource = _devices;

        if (_screenshotPath is not null)
        {
            // 离屏截图：不显示在任务栏，也不创建托盘图标，窗口挪到屏幕外。
            ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -20000;
            Top = -20000;
        }

        InitSettingsUi();
        LoadAvatar();
        AboutLogPath.Text = AppLog.CurrentFile;
        if (_screenshotPath is null) InitTray();
        if (string.Equals(_startPage, "about", StringComparison.OrdinalIgnoreCase)) NavAbout.IsChecked = true;
        else if (string.Equals(_startPage, "settings", StringComparison.OrdinalIgnoreCase)) NavSettings.IsChecked = true;

        if (_demo)
        {
            DemoBadge.Visibility = Visibility.Visible;
            PopulateDemoDevices();
        }
        else
        {
            _sink = new AudioSinkService();
            _sink.DeviceFound += OnDeviceFound;
            _sink.DeviceLost += OnDeviceLost;
            _sink.ConnectionChanged += OnConnectionChanged;
            _sink.EnumerationCompleted += OnEnumerationCompleted;
            _sink.Error += OnSinkError;
            _scanning = true;
            _sink.Start();
        }

        _mixerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _mixerTimer.Tick += MixerTimer_Tick;
        _mixerTimer.Start();

        ThemeManager.Changed += OnThemeChanged;
        SourceInitialized += (_, _) => DwmHelper.ApplyDarkTitleBar(this, ThemeManager.IsDark);

        _initializing = false;
        UpdateSummary();
        UpdateEmptyState();

        if (_restricted && _screenshotPath is null)
        {
            ShowNotice(
                "当前是受限方式启动：Windows 设置打不开，蓝牙连接也可能失败。请右键托盘退出本程序，" +
                "再按 Ctrl+Shift+Esc 打开任务管理器 →「文件」→「运行新任务」，粘贴 exe 完整路径重新打开。",
                isError: true);
        }

        // 全屏游戏（无边框全屏）会把普通窗口压在底下，看起来像「点了没反应」。
        // 启动时临时置顶 6 秒让它露出来，到期用定时器强制取消，避免窗口永久浮在最上层。
        if (!_startHidden && _screenshotPath is null)
        {
            Loaded += (_, _) =>
            {
                Topmost = true;
                Activate();
                var graceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
                graceTimer.Tick += (_, _) =>
                {
                    graceTimer.Stop();
                    Topmost = false;
                };
                graceTimer.Start();
            };
        }

        if (_screenshotPath is not null)
        {
            Loaded += async (_, _) =>
            {
                await Task.Delay(500);
                try
                {
                    CaptureScreenshot(_screenshotPath);
                }
                catch (Exception ex)
                {
                    AppLog.Write($"离屏截图失败：{ex}");
                }
                _reallyExit = true;
                Close();
            };
        }
    }

    /// <summary>把当前界面渲染成 PNG（开发/测试用，--screenshot=路径）。</summary>
    private void CaptureScreenshot(string path)
    {
        if (Content is not FrameworkElement root) return;
        root.UpdateLayout();
        var width = (int)Math.Ceiling(root.ActualWidth);
        var height = (int)Math.Ceiling(root.ActualHeight);
        if (width <= 0 || height <= 0) return;

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var fs = File.Create(full);
        encoder.Save(fs);
        AppLog.Write($"离屏截图已保存：{full} ({width}x{height})");
    }

    // ==================== 初始化 ====================

    private void InitSettingsUi()
    {
        _initializing = true;
        ThemeLightRadio.IsChecked = _settings.Theme == "light";
        ThemeDarkRadio.IsChecked = _settings.Theme == "dark";
        ThemeSystemRadio.IsChecked = _settings.Theme == "system";
        AutoStartToggle.IsChecked = _settings.AutoStart;
        CloseToTrayRadio.IsChecked = _settings.CloseToTray;
        DirectCloseRadio.IsChecked = !_settings.CloseToTray;
        foreach (var rb in SwatchPanel.Children.OfType<RadioButton>())
        {
            rb.IsChecked = string.Equals(rb.Tag as string, _settings.AccentColor, StringComparison.OrdinalIgnoreCase);
        }
        UpdateAccentPreview();
        _initializing = false;
    }

    private void PopulateDemoDevices()
    {
        _devices.Add(new DeviceItem("demo-phone", "楠秋的手机（演示）", isDemo: true)
        {
            IsConnected = true,
            StatusText = "已连接",
            HasVolumeSession = true,
            Volume = 72,
        });
        _devices.Add(new DeviceItem("demo-tablet", "平板电脑（演示）", isDemo: true)
        {
            StatusText = "未连接",
            Volume = 68,
        });
        _devices.Add(new DeviceItem("demo-laptop", "另一台电脑（演示）", isDemo: true)
        {
            StatusText = "未连接",
            Volume = 100,
        });
        UpdateSummary();
        UpdateEmptyState();
    }

    private void OnThemeChanged()
    {
        void Apply() => DwmHelper.ApplyDarkTitleBar(this, ThemeManager.IsDark);
        if (Dispatcher.CheckAccess()) Apply();
        else Dispatcher.BeginInvoke(Apply);
    }

    // ==================== 托盘 ====================

    private void InitTray()
    {
        try
        {
            _tray = new Forms.NotifyIcon { Visible = true, Text = "蓝牙音桥" };
            var stream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
            if (stream is not null)
            {
                using (stream)
                {
                    _tray.Icon = new Drawing.Icon(stream);
                }
            }
            else
            {
                _tray.Icon = Drawing.SystemIcons.Application;
            }

            var menu = new Forms.ContextMenuStrip { Font = new Drawing.Font("Microsoft YaHei UI", 9f) };
            var openItem = new Forms.ToolStripMenuItem("显示主界面");
            openItem.Click += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);

            _trayDisconnectItem = new Forms.ToolStripMenuItem("全部断开") { Enabled = false };
            _trayDisconnectItem.Click += (_, _) => Dispatcher.BeginInvoke(DisconnectAllFromTray);

            var exitItem = new Forms.ToolStripMenuItem("退出");
            exitItem.Click += (_, _) => Dispatcher.BeginInvoke(() =>
            {
                _reallyExit = true;
                Close();
            });

            menu.Items.Add(openItem);
            menu.Items.Add(_trayDisconnectItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(exitItem);

            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);
            _tray.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(ShowFromTray);
        }
        catch (Exception ex)
        {
            AppLog.Write($"托盘初始化失败：{ex.Message}");
        }
    }

    public void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_reallyExit && _settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayTipShown && _tray is not null)
            {
                _trayTipShown = true;
                _tray.ShowBalloonTip(2500, "蓝牙音桥", "仍在后台运行并继续接收音频。右键托盘图标可以退出。",
                    Forms.ToolTipIcon.Info);
            }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _mixerTimer.Stop();
        ThemeManager.Changed -= OnThemeChanged;

        if (_sink is not null)
        {
            _sink.DeviceFound -= OnDeviceFound;
            _sink.DeviceLost -= OnDeviceLost;
            _sink.ConnectionChanged -= OnConnectionChanged;
            _sink.EnumerationCompleted -= OnEnumerationCompleted;
            _sink.Error -= OnSinkError;
            _sink.Dispose();
        }

        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
            _tray = null;
        }

        _settings.Save();
        AppLog.Write("程序退出");
        base.OnClosed(e);
    }

    // ==================== 页面导航 ====================

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (DevicesScroll is null || SettingsScroll is null || AboutScroll is null) return;
        var showSettings = NavSettings?.IsChecked == true;
        var showAbout = NavAbout?.IsChecked == true;
        SettingsScroll.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        AboutScroll.Visibility = showAbout ? Visibility.Visible : Visibility.Collapsed;
        DevicesScroll.Visibility = (!showSettings && !showAbout) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>加载作者头像：外置自定义图片（AppData / 程序目录）优先，其次程序内置头像，最后显示文字占位。</summary>
    private void LoadAvatar()
    {
        var candidates = new[]
        {
            Path.Combine(AppPaths.DataDir, "avatar.png"),
            Path.Combine(AppPaths.DataDir, "avatar.jpg"),
            Path.Combine(AppContext.BaseDirectory, "avatar.png"),
            Path.Combine(AppContext.BaseDirectory, "Assets", "avatar.png"),
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            if (TryLoadAvatar(new Uri(path, UriKind.Absolute))) return;
        }

        // 内置头像随程序集打包，不依赖外部文件
        if (TryLoadAvatar(new Uri("pack://application:,,,/Assets/avatar.png", UriKind.Absolute))) return;

        AboutAvatar.Source = null;
        AboutAvatar.Visibility = Visibility.Collapsed;
        AboutAvatarInitial.Visibility = Visibility.Visible;
    }

    private bool TryLoadAvatar(Uri source)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = source;
            image.EndInit();
            image.Freeze();
            AboutAvatar.Source = image;
            AboutAvatar.Visibility = Visibility.Visible;
            AboutAvatarInitial.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"加载头像失败：{source} - {ex.Message}");
            return false;
        }
    }

    private static bool IsSafeHttpUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>读取作者 B 站主页：优先数据目录 / 程序目录的 bilibili.txt，其次内置默认地址。</summary>
    private string? GetBilibiliUrl()
    {
        var candidates = new[]
        {
            Path.Combine(AppPaths.DataDir, "bilibili.txt"),
            Path.Combine(AppContext.BaseDirectory, "bilibili.txt"),
        };
        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                var text = File.ReadAllText(path).Trim();
                if (IsSafeHttpUrl(text)) return text;
                AppLog.Write($"bilibili.txt 中的链接无效：{path}");
            }
            catch (Exception ex)
            {
                AppLog.Write($"读取 {path} 失败：{ex.Message}");
            }
        }
        return IsSafeHttpUrl(DefaultBilibiliUrl) ? DefaultBilibiliUrl : null;
    }

    private void OpenBilibili_Click(object sender, RoutedEventArgs e)
    {
        var url = GetBilibiliUrl();
        if (url is null)
        {
            ShowNotice("还没有设置 B 站主页链接，把空间地址发给我，或写入 %APPDATA%\\蓝牙音桥\\bilibili.txt。", isError: false);
            return;
        }
        try
        {
            if (Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }) is not null)
            {
                AppLog.Write($"已打开 B 站主页：{url}");
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开 B 站主页失败：{ex.Message}");
        }
        try { Clipboard.SetText(url); } catch { /* 剪贴板不可用时忽略 */ }
        ShowNotice($"暂时打不开浏览器，已复制链接 {url}，粘贴到浏览器即可。", isError: false);
    }

    // ==================== 检查更新 ====================

    private static string CurrentVersion
    {
        get
        {
            var v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
            return v is null ? "1.0.1" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
        }
    }

    /// <summary>读取 GitHub 仓库（owner/repo），可用 update-repo.txt 覆盖，无需重编译。</summary>
    private string GetUpdateRepo()
    {
        foreach (var path in new[]
        {
            Path.Combine(AppPaths.DataDir, "update-repo.txt"),
            Path.Combine(AppContext.BaseDirectory, "update-repo.txt"),
        })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var text = File.ReadAllText(path).Trim();
                var parts = text.Split('/');
                if (parts.Length == 2 &&
                    parts.All(p => p.Length > 0 && p.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')))
                    return text;
                AppLog.Write($"update-repo.txt 格式无效（应为 owner/repo）：{path}");
            }
            catch (Exception ex) { AppLog.Write($"读取 {path} 失败：{ex.Message}"); }
        }
        return DefaultUpdateRepo;
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "检查中…";
        try
        {
            var repo = GetUpdateRepo();
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("BleAudioBridge/" + CurrentVersion);
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            var json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            var page = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? string.Empty : $"https://github.com/{repo}/releases";
            var title = root.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;

            var hasNew = Version.TryParse(tag.TrimStart('v', 'V'), out var latest) &&
                         Version.TryParse(CurrentVersion, out var current) && latest > current;
            AppLog.Write($"检查更新：当前={CurrentVersion} 最新={tag} 仓库={repo} 有新版本={hasNew}");

            if (!hasNew)
            {
                MessageBox.Show($"当前已是最新版本（{CurrentVersion}）。", "检查更新",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var label = string.IsNullOrWhiteSpace(title) || title == tag ? tag : $"{tag}（{title}）";
            var answer = MessageBox.Show(
                $"发现新版本 {label}\n当前版本 {CurrentVersion}。\n\n是否打开发布页下载？",
                "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (answer != System.Windows.MessageBoxResult.Yes) return;

            try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true }); }
            catch (Exception ex)
            {
                AppLog.Write($"打开发布页失败：{ex.Message}");
                try { Clipboard.SetText(page); } catch { }
                ShowNotice($"暂时打不开浏览器，已复制链接 {page}，粘贴到浏览器即可。", isError: false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"检查更新失败：{ex.GetType().Name}: {ex.Message}");
            ShowNotice($"检查更新失败：{ex.Message}（仅在点击时联网，不影响正常使用）", isError: true);
        }
        finally
        {
            _checkingUpdate = false;
            CheckUpdateButton.IsEnabled = true;
            CheckUpdateButton.Content = "检查更新";
        }
    }

    // ==================== 蓝牙服务事件 ====================

    private void RunOnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.BeginInvoke(action);
    }

    private DeviceItem? FindDevice(string id) => _devices.FirstOrDefault(d => d.Id == id);

    private void OnDeviceFound(string id, string name)
    {
        RunOnUi(() =>
        {
            if (FindDevice(id) is not null) return;
            _devices.Add(new DeviceItem(id, name));
            UpdateSummary();
            UpdateEmptyState();
        });
    }

    private void OnDeviceLost(string id)
    {
        RunOnUi(() =>
        {
            var item = FindDevice(id);
            if (item is null) return;
            _devices.Remove(item);
            _volume.Forget(id);
            _mixerMisses.Remove(id);
            UpdateSummary();
            UpdateEmptyState();
        });
    }

    private void OnEnumerationCompleted()
    {
        RunOnUi(() =>
        {
            _scanning = false;
            UpdateSummary();
            UpdateEmptyState();
        });
    }

    private void OnSinkError(string message)
    {
        RunOnUi(() =>
        {
            _scanning = false;
            _fatalNotice = message;
            ShowNotice(message, isError: true);
            UpdateSummary();
            UpdateEmptyState();
        });
    }

    private void OnConnectionChanged(SinkConnectionChange change)
    {
        RunOnUi(() =>
        {
            var item = FindDevice(change.DeviceId);
            if (item is null)
            {
                item = new DeviceItem(change.DeviceId, "蓝牙设备");
                _devices.Add(item);
            }

            switch (change.State)
            {
                case SinkConnectionState.Connecting:
                    item.IsBusy = true;
                    item.StatusText = "正在连接…";
                    break;

                case SinkConnectionState.Connected:
                    item.IsBusy = false;
                    item.IsConnected = true;
                    item.StatusText = "已连接";
                    if (!string.IsNullOrEmpty(change.Detail))
                    {
                        item.StatusText = "已连接（断开时出错）";
                        ShowNotice(change.Detail, isError: true);
                    }
                    else if (_sink is not null && _volume.TryDiscover(item.Id, item.Name))
                    {
                        item.HasVolumeSession = true;
                        SyncFromSession(item);
                    }
                    else
                    {
                        // Windows 有时在连接成功后 1~3 秒才创建 A2DP 捕获端点，
                        // 连接瞬间这一下往往太早，补一次短延迟探测，避免干等定时器。
                        var id = item.Id;
                        var name = item.Name;
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(900);
                            _ = Dispatcher.BeginInvoke(() =>
                            {
                                if (!_volume.HasBinding(id) &&
                                    _devices.FirstOrDefault(d => d.Id == id) is { IsConnected: true } connected &&
                                    _volume.TryDiscover(id, name))
                                {
                                    connected.HasVolumeSession = true;
                                    if (connected.VolumeTouched)
                                        _volume.SetVolume(id, (float)(connected.Volume / MaxVolume));
                                    SyncFromSession(connected);
                                }
                            });
                        });
                    }
                    break;

                case SinkConnectionState.Disconnected:
                    item.IsBusy = false;
                    item.IsConnected = false;
                    item.HasVolumeSession = false;
                    item.StatusText = "未连接";
                    _volume.Forget(item.Id);
                    _mixerMisses.Remove(item.Id);
                    break;

                case SinkConnectionState.Failed:
                    item.IsBusy = false;
                    item.IsConnected = false;
                    item.HasVolumeSession = false;
                    item.StatusText = "连接失败：" + (change.Detail ?? "未知原因");
                    _volume.Forget(item.Id);
                    _mixerMisses.Remove(item.Id);
                    if (_restricted)
                    {
                        ShowNotice("当前是受限方式启动，蓝牙建链可能被系统拒绝。请右键托盘退出本程序，" +
                                   "再用任务管理器「文件」→「运行新任务」重新打开后重试。", isError: true);
                    }
                    break;

                case SinkConnectionState.Removed:
                    _devices.Remove(item);
                    _volume.Forget(change.DeviceId);
                    _mixerMisses.Remove(change.DeviceId);
                    break;
            }

            UpdateSummary();
            UpdateEmptyState();
        });
    }

    // ==================== 主界面操作 ====================

    private void UpdateAccentPreview()
    {
        AccentPreviewText.Text = $"当前强调色 {_settings.AccentColor.ToUpperInvariant()}";
    }

    private void ShowNotice(string text, bool isError)
    {
        NoticeText.Text = text;
        NoticeBar.Style = (Style)FindResource(isError ? "NoticeErrorStyle" : "NoticeNormalStyle");
        NoticeBar.Visibility = Visibility.Visible;
    }

    private void DismissNotice_Click(object sender, RoutedEventArgs e)
    {
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    private void SaveSettings()
    {
        if (!_settings.Save())
        {
            ShowNotice("设置无法保存：当前程序没有写入配置目录的权限，关闭后设置会丢失。", isError: true);
        }
    }

    private void UpdateSummary()
    {
        var connected = _devices.Count(d => d.IsConnected);
        SidebarConnectedText.Text = $"已连接 {connected} 台";
        DeviceCountText.Text = $"{_devices.Count} 台";
        DisconnectAllButton.Visibility = connected > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_tray is not null) _tray.Text = $"蓝牙音桥 · 已连接 {connected} 台";
        if (_trayDisconnectItem is not null) _trayDisconnectItem.Enabled = connected > 0;

        SidebarStatusText.Text = _demo
            ? "演示模式（不传输真实音频）"
            : _fatalNotice is not null
                ? "蓝牙不可用"
                : _scanning
                    ? "正在扫描设备…"
                    : "正在监听蓝牙设备";
    }

    private void UpdateEmptyState()
    {
        var empty = _devices.Count == 0;
        EmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (!empty) return;

        if (!_demo && _fatalNotice is not null)
        {
            EmptyTitle.Text = "无法访问蓝牙设备";
            EmptyHint.Text = $"{_fatalNotice}\n请确认电脑有蓝牙适配器并已打开蓝牙，然后点「刷新」。";
        }
        else
        {
            EmptyTitle.Text = "还没有发现已配对的蓝牙设备";
            EmptyHint.Text =
                "先在「蓝牙设置」里把手机和电脑配对，配对完成后回到这里点「刷新」。\n" +
                "连接成功后，在手机上播放音频，声音就会从电脑的耳机里出来。\n" +
                "如果设备都已配对却仍看不到，可能是电脑蓝牙驱动不支持 A2DP Sink（音频接收）角色。";
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DeviceItem item }) return;

        if (_demo)
        {
            await DemoConnectAsync(item);
            return;
        }

        if (_sink is null) return;

        if (item.IsConnected)
        {
            item.IsBusy = true;
            item.StatusText = "正在断开…";
            var ok = _sink.Disconnect(item.Id, out var detail);
            if (!ok)
            {
                ShowNotice(detail, isError: true);
            }
            if (item.IsBusy) item.IsBusy = false;
            UpdateSummary();
            UpdateEmptyState();
            return;
        }

        item.IsBusy = true;
        item.StatusText = "正在连接…";
        var connected = await _sink.ConnectAsync(item.Id);
        if (connected)
        {
            // 混音会话可能要等手机开始播放才出现，定时器会继续重试绑定。
            if (_volume.TryDiscover(item.Id, item.Name))
            {
                item.HasVolumeSession = true;
                SyncFromSession(item);
            }
        }
        else if (item.IsBusy)
        {
            item.IsBusy = false;
        }
        UpdateSummary();
        UpdateEmptyState();
    }

    private async Task DemoConnectAsync(DeviceItem item)
    {
        item.IsBusy = true;
        if (item.IsConnected)
        {
            item.StatusText = "正在断开…";
            await Task.Delay(320);
            item.IsConnected = false;
            item.HasVolumeSession = false;
            item.StatusText = "未连接";
        }
        else
        {
            item.StatusText = "正在连接…";
            await Task.Delay(620);
            item.IsConnected = true;
            item.HasVolumeSession = true;
            item.StatusText = "已连接";
        }
        item.IsBusy = false;
        UpdateSummary();
        UpdateEmptyState();
    }

    private void DisconnectAllFromTray()
    {
        if (_demo)
        {
            foreach (var item in _devices)
            {
                item.IsBusy = false;
                item.IsConnected = false;
                item.HasVolumeSession = false;
                item.StatusText = "未连接";
            }
            UpdateSummary();
            UpdateEmptyState();
            return;
        }

        _sink?.DisconnectAll();
        UpdateSummary();
        UpdateEmptyState();
    }

    private void DisconnectAll_Click(object sender, RoutedEventArgs e)
    {
        DisconnectAllFromTray();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_demo)
        {
            ShowNotice("演示模式：列表里是示例设备，不代表真实蓝牙设备。", isError: false);
            return;
        }

        if (_sink is null) return;

        // 清掉未连接的旧条目，保留正在连接的设备，然后重新扫描。
        foreach (var item in _devices.Where(d => !d.IsConnected && !d.IsBusy).ToList())
        {
            _devices.Remove(item);
            _volume.Forget(item.Id);
            _mixerMisses.Remove(item.Id);
        }

        _fatalNotice = null;
        NoticeBar.Visibility = Visibility.Collapsed;
        _scanning = true;
        _sink.Refresh();
        UpdateSummary();
        UpdateEmptyState();
    }

    private void OpenBluetoothSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenUri("ms-settings:bluetooth", "蓝牙设置", @"C:\Windows\System32\control.exe", "bthprops.cpl");
    }

    private void OpenSoundSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenUri("ms-settings:sound", "声音设置", @"C:\Windows\System32\control.exe", "mmsys.cpl");
    }

    private static bool TryStart(string file, string? args = null, bool elevate = false)
    {
        try
        {
            var dir = Path.GetDirectoryName(file);
            var psi = new ProcessStartInfo(file)
            {
                UseShellExecute = true,
                WorkingDirectory = string.IsNullOrEmpty(dir) ? @"C:\Windows\System32" : dir,
            };
            // 协议 URI 不能指定 Verb，否则 ShellExecute 会报「没有应用程序与此操作关联」。
            if (elevate) psi.Verb = "runas";
            if (!string.IsNullOrEmpty(args)) psi.Arguments = args;
            return Process.Start(psi) is not null;
        }
        catch (Exception ex)
        {
            AppLog.Write($"启动 {file} {args} 失败：{ex.Message}");
            return false;
        }
    }

    private void OpenUri(string uri, string what, string classicExe, string classicArgs)
    {
        // 首选：直接走系统默认协议处理器打开对应设置页，成功则静默返回、不弹提示条。
        try
        {
            if (!_restricted && Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }) is not null)
            {
                AppLog.Write($"已打开{what}");
                return;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"直接打开{what}失败：{ex.Message}");
        }

        if (_restricted)
            AppLog.Write($"受限启动，改用经典面板打开{what}");
        else
            AppLog.Write($"直接打开{what}失败，改用经典面板");

        // 协议打不开时的兜底：经典控制面板（Win32 程序，不依赖协议处理器）。
        try { Clipboard.SetText(uri); } catch { }

        if (File.Exists(classicExe))
        {
            if (TryStart(classicExe, classicArgs))
            {
                AppLog.Write($"已打开经典面板：{classicExe} {classicArgs}");
                return;
            }
            if (TryStart(classicExe, classicArgs, elevate: true))
            {
                AppLog.Write($"已提权打开经典面板：{classicExe} {classicArgs}");
                return;
            }
        }

        // 最后再尝试打开 Windows「设置」主界面。
        var settingsExe = @"C:\Windows\ImmersiveControlPanel\SystemSettings.exe";
        if (File.Exists(settingsExe) && TryStart(settingsExe, elevate: true))
        {
            AppLog.Write($"已打开 Windows「设置」主界面");
            return;
        }

        // 全部失败时才提示手动路径，且用普通提示样式而不是红色错误条。
        ShowNotice(
            $"暂时打不开{what}。已把 {uri} 复制到剪贴板，按 Win+R 粘贴回车即可直达，也可以按 Win+I 手动进入「设置」。",
            isError: false);
    }

    // ==================== 每设备音量 ====================

    private void VolumeSlider_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider { Tag: DeviceItem item })
        {
            _draggingIds.Add(item.Id);
            _lastUserVolumeChange[item.Id] = DateTime.UtcNow;
        }
    }

    private void VolumeSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider { Tag: DeviceItem item }) _draggingIds.Remove(item.Id);
    }

    private void VolumeSlider_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (sender is Slider { Tag: DeviceItem item }) _draggingIds.Remove(item.Id);
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing || _syncingVolume) return;
        if (sender is not Slider { Tag: DeviceItem item }) return;

        // 程序回填已被 _syncingVolume 挡住，其余 ValueChanged 一律视为用户操作。
        // 早期版本靠 IsMouseCaptureWithin / IsKeyboardFocusWithin 判断是否用户拖动，
        // 首次点击轨道时这些标志有时还没置位，导致第一次写入被吞、随后被定时器弹回。
        item.VolumeTouched = true;
        _lastUserVolumeChange[item.Id] = DateTime.UtcNow;
        if (_demo || _sink is null || !item.IsConnected) return;

        var target = (float)(e.NewValue / MaxVolume);
        var ok = _volume.SetVolume(item.Id, target);
        if (!ok && _volumeWriteLogCount < 8)
        {
            _volumeWriteLogCount++;
            AppLog.Write($"滑块写入失败：{item.Name} 值={Math.Round(e.NewValue):0}/{MaxVolume:0}");
        }
    }

    private void Mute_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing || _syncingMute) return;
        if (sender is not ToggleButton { Tag: DeviceItem item }) return;
        if (_demo || _sink is null || !item.IsConnected) return;
        _volume.SetMute(item.Id, item.IsMuted);
    }

    private void MixerTimer_Tick(object? sender, EventArgs e)
    {
        if (_demo || _sink is null) return;

        foreach (var item in _devices.ToList())
        {
            if (!item.IsConnected) continue;

            if (!_volume.HasBinding(item.Id))
            {
                if (_volume.TryDiscover(item.Id, item.Name))
                {
                    item.HasVolumeSession = true;
                    _mixerMisses.Remove(item.Id);
                    if (item.VolumeTouched)
                    {
                        // 用户之前调过滑块（当时混音会话还没出现），先把他的值写进去。
                        _volume.SetVolume(item.Id, (float)(item.Volume / MaxVolume));
                    }
                    SyncFromSession(item);
                }
                else
                {
                    item.HasVolumeSession = false;
                }
                continue;
            }

            if (!_volume.TryGetVolume(item.Id, out var v))
            {
                var misses = _mixerMisses.GetValueOrDefault(item.Id) + 1;
                _mixerMisses[item.Id] = misses;
                if (misses >= 8)
                {
                    // 会话确实不在了（设备可能已重新连接），下次重新绑定。
                    _volume.Forget(item.Id);
                    _mixerMisses.Remove(item.Id);
                    item.HasVolumeSession = false;
                }
                continue;
            }

            _mixerMisses.Remove(item.Id);
            item.HasVolumeSession = true;

            // 刚出现回环会话时系统默认是 100%，若用户此前调过音量，立刻把用户值补写进去。
            if (item.VolumeTouched &&
                _lastUserVolumeChange.TryGetValue(item.Id, out var lastChange) &&
                DateTime.UtcNow - lastChange < TimeSpan.FromSeconds(10))
            {
                var expected = (float)(item.Volume / MaxVolume);
                if (Math.Abs(v - expected) > 0.02f)
                {
                    _volume.SetVolume(item.Id, expected);
                    if (_volume.TryGetVolume(item.Id, out var retry)) v = retry;
                }
            }

            SyncVolumeValue(item, v);

            if (_volume.TryGetMute(item.Id, out var muted) && item.IsMuted != muted)
            {
                _syncingMute = true;
                try { item.IsMuted = muted; }
                finally { _syncingMute = false; }
            }
        }
    }

    private void SyncFromSession(DeviceItem item)
    {
        if (_volume.TryGetVolume(item.Id, out var v)) SyncVolumeValue(item, v);
        if (_volume.TryGetMute(item.Id, out var muted))
        {
            _syncingMute = true;
            try { item.IsMuted = muted; }
            finally { _syncingMute = false; }
        }
    }

    private void SyncVolumeValue(DeviceItem item, float sessionVolume)
    {
        if (_draggingIds.Contains(item.Id)) return;
        // 用户刚拖完滑块时不要被定时器的读回值弹回去。
        if (_lastUserVolumeChange.TryGetValue(item.Id, out var lastChange) &&
            DateTime.UtcNow - lastChange < TimeSpan.FromSeconds(3)) return;

        var percent = Math.Round(Math.Clamp(sessionVolume, 0f, 1f) * MaxVolume);
        if (Math.Abs(item.Volume - percent) < 0.5) return;

        _syncingVolume = true;
        try { item.Volume = percent; }
        finally { _syncingVolume = false; }
    }

    // ==================== 设置页 ====================

    private void AutoStartToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var on = AutoStartToggle.IsChecked == true;
        if (!StartupManager.SetEnabled(on))
        {
            _initializing = true;
            try { AutoStartToggle.IsChecked = !on; }
            finally { _initializing = false; }
            ShowNotice("没能修改开机启动项（可能被系统策略限制）。", isError: true);
            return;
        }
        _settings.AutoStart = on;
        SaveSettings();
    }

    private void CloseBehavior_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.CloseToTray = CloseToTrayRadio.IsChecked == true;
        SaveSettings();
    }

    private void ThemeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (sender is not RadioButton { Tag: string theme }) return;
        _settings.Theme = theme;
        ApplyTheme();
        SaveSettings();
    }

    private void AccentSwatch_Checked(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        if (sender is not RadioButton { Tag: string hex }) return;
        ApplyAccent(hex);
    }

    private void CustomAccent_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.ColorDialog { FullOpen = true, AllowFullOpen = true, AnyColor = true };
        var current = ThemeManager.ParseColor(_settings.AccentColor, System.Windows.Media.Color.FromRgb(0x00, 0x67, 0xC0));
        dialog.Color = Drawing.Color.FromArgb(current.R, current.G, current.B);
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;

        var hex = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        ApplyAccent(hex);
    }

    private void ApplyAccent(string hex)
    {
        _settings.AccentColor = hex.ToUpperInvariant();
        _initializing = true;
        try
        {
            foreach (var rb in SwatchPanel.Children.OfType<RadioButton>())
            {
                rb.IsChecked = string.Equals(rb.Tag as string, _settings.AccentColor, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            _initializing = false;
        }
        ApplyTheme();
        UpdateAccentPreview();
        SaveSettings();
    }

    private void ApplyTheme()
    {
        ThemeManager.Apply(_settings.Theme, _settings.AccentColor);
        DwmHelper.ApplyDarkTitleBar(this, ThemeManager.IsDark);
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        AppLog.Write("用户打开日志目录");
        var path = AppLog.CurrentFile;
        var dir = Path.GetDirectoryName(path) ?? AppPaths.DataDir;

        // AppData 不可写 = 这次是受限启动，拉起 explorer 会以 0xc0000142 失败弹系统错误框。
        // 这时不启动 explorer，只把日志路径复制给用户。
        if (!string.Equals(AppLog.CurrentFile, AppPaths.LogFile, StringComparison.OrdinalIgnoreCase))
        {
            try { Clipboard.SetText(path); } catch { }
            ShowNotice($"当前进程权限受限，打不开资源管理器。日志路径已复制到剪贴板：{path}", isError: true);
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            try { Clipboard.SetText(path); } catch { }
            ShowNotice($"打不开日志目录：{ex.Message}。日志路径已复制：{path}", isError: true);
        }
    }
}
