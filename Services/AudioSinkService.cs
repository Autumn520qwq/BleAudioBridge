using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Media.Audio;

namespace BleAudioBridge.Services;

public enum SinkConnectionState
{
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Removed,
}

public sealed record SinkConnectionChange(string DeviceId, SinkConnectionState State, string? Detail = null);

/// <summary>
/// 封装 Windows 的蓝牙 A2DP Sink（AudioPlaybackConnection）。
/// 台台设备各有各的连接对象，可以同时开着；连接动作串行执行（系统并发建链会互相干扰）。
///
/// 两条铁律（参考社区实测踩过的坑）：
/// 1. AudioPlaybackConnection 一旦 Dispose 就绝不能再读 State，会野指针崩溃（0xC0000005）。
/// 2. 所有对 _live 的读写以及「取对象 + 读 State」都必须在 _gate 里完成。
/// </summary>
public sealed class AudioSinkService : IDisposable
{
    private sealed class Session
    {
        public required string Id { get; init; }
        public required AudioPlaybackConnection Connection { get; init; }
        public TypedEventHandler<AudioPlaybackConnection, object>? Handler { get; set; }
        public bool Released { get; set; }
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _openGate = new(1, 1);
    private readonly Dictionary<string, Session> _live = new();
    private readonly Dictionary<string, string> _names = new();
    private readonly HashSet<string> _restoring = new();
    private DeviceWatcher? _watcher;
    private bool _disposed;
    private bool _disconnectingAll;

    public event Action<string, string>? DeviceFound;
    public event Action<string>? DeviceLost;
    public event Action<SinkConnectionChange>? ConnectionChanged;
    public event Action? EnumerationCompleted;
    public event Action<string>? Error;

    public void Start()
    {
        if (_disposed) return;
        try
        {
            var selector = AudioPlaybackConnection.GetDeviceSelector();
            _watcher = DeviceInformation.CreateWatcher(selector);
            _watcher.Added += OnAdded;
            _watcher.Removed += OnRemoved;
            _watcher.EnumerationCompleted += OnEnumerationCompleted;
            _watcher.Start();
            AppLog.Write("设备监听已启动");
        }
        catch (Exception ex)
        {
            AppLog.Write($"设备监听启动失败：{ex.GetType().Name}: {ex.Message}");
            Error?.Invoke($"无法启动蓝牙设备扫描：{ex.Message}");
        }
    }

    /// <summary>刷新设备列表：只重建「发现设备」的监听，不动已经建立的连接。</summary>
    public void Refresh()
    {
        if (_disposed) return;
        StopWatcher();
        Start();
    }

    private void StopWatcher()
    {
        var watcher = _watcher;
        if (watcher is null) return;
        _watcher = null;
        try
        {
            watcher.Added -= OnAdded;
            watcher.Removed -= OnRemoved;
            watcher.EnumerationCompleted -= OnEnumerationCompleted;
            watcher.Stop();
        }
        catch (Exception ex)
        {
            AppLog.Write($"停止设备监听失败：{ex.Message}");
        }
    }

    public bool IsConnected(string deviceId)
    {
        lock (_gate) return _live.ContainsKey(deviceId);
    }

    public async Task<bool> ConnectAsync(string deviceId)
    {
        if (_disposed) return false;
        await _openGate.WaitAsync();
        try
        {
            return await ConnectCoreAsync(deviceId);
        }
        finally
        {
            _openGate.Release();
        }
    }

    private async Task<bool> ConnectCoreAsync(string deviceId)
    {
        if (_disposed) return false;

        Session? existing = null;
        string? existingState = null;
        lock (_gate)
        {
            if (_live.TryGetValue(deviceId, out existing))
            {
                existingState = ReadState(existing);
            }
        }

        if (existing is not null)
        {
            if (string.Equals(existingState, "Opened", StringComparison.OrdinalIgnoreCase))
            {
                ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Connected));
                return true;
            }
            Drop(deviceId);
        }

        AppLog.Write($"连接开始：{Display(deviceId)}");
        ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Connecting));

        // 首次建链经常只是「冷启动」：StartAsync 刚启用接收角色，手机端还没协商好 A2DP，
        // 第一次 OpenAsync 会超时；实测重建连接后第二次几乎瞬间成功。
        // 因此这里自动重试一次，用户只点一次按钮就能连上，UI 也不会闪一下「连接失败」。
        string? lastFailure = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var timeout = TimeSpan.FromSeconds(attempt == 1 ? 5 : 7);
            AudioPlaybackConnection? connection;
            try
            {
                connection = AudioPlaybackConnection.TryCreateFromId(deviceId);
            }
            catch (Exception ex)
            {
                AppLog.Write($"创建连接对象失败：{ex.Message}");
                ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Failed, $"系统拒绝了该设备：{ex.Message}"));
                return false;
            }

            if (connection is null)
            {
                const string msg = "该设备不支持向电脑发送音频（A2DP Sink 不可用）";
                AppLog.Write($"连接失败：{Display(deviceId)} - {msg}");
                ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Failed, msg));
                return false;
            }

            var session = new Session { Id = deviceId, Connection = connection };
            session.Handler = (_, _) => HandleStateChanged(deviceId);
            connection.StateChanged += session.Handler;

            lock (_gate)
            {
                if (_disposed)
                {
                    connection.StateChanged -= session.Handler;
                    TryDispose(connection);
                    return false;
                }
                _live[deviceId] = session;
            }

            try
            {
                // 两步：先启用接收角色，再真正建立连接。
                await connection.StartAsync();

                var openTask = connection.OpenAsync().AsTask();
                if (await Task.WhenAny(openTask, Task.Delay(timeout)) != openTask)
                {
                    // 观察后续异常，避免被丢弃的 Task 触发 UnobservedTaskException。
                    _ = openTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                    AppLog.Write($"连接超时（{timeout.TotalSeconds:0} 秒，第 {attempt} 次）：{Display(deviceId)}");
                    Drop(deviceId);
                    lastFailure = "连接超时：手机未响应。请解锁手机，在手机蓝牙设置里点一下本电脑，再点「连接」";
                }
                else
                {
                    var result = await openTask;
                    if (result.Status == AudioPlaybackConnectionOpenResultStatus.Success)
                    {
                        AppLog.Write($"连接成功（第 {attempt} 次）：{Display(deviceId)}");
                        ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Connected));
                        return true;
                    }

                    lastFailure = DescribeFailure(result);
                    AppLog.Write($"连接失败（第 {attempt} 次）：{Display(deviceId)} - {lastFailure}");
                    Drop(deviceId);
                }
            }
            catch (Exception ex)
            {
                lastFailure = $"{ex.GetType().Name}: {ex.Message}";
                AppLog.Write($"连接异常（第 {attempt} 次）：{Display(deviceId)} - {lastFailure}");
                Drop(deviceId);
            }

            if (attempt == 1)
            {
                AppLog.Write($"自动重试连接：{Display(deviceId)}");
                await Task.Delay(250);
            }
        }

        ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Failed, lastFailure ?? "连接失败"));
        return false;
    }

    /// <summary>断开一台设备。返回值反映真实结果：Dispose 抛异常说明连接可能还在。</summary>
    public bool Disconnect(string deviceId, out string detail)
    {
        Session? session;
        List<string> othersOpened;

        lock (_gate)
        {
            if (!_live.Remove(deviceId, out session))
            {
                detail = "已断开";
                ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Disconnected));
                return true;
            }

            // 只在 Dispose 之前读状态。记下此刻还开着的其它设备：系统可能把它们一起报成 Closed。
            var _ = ReadState(session);
            othersOpened = _live
                .Where(pair => string.Equals(ReadState(pair.Value), "Opened", StringComparison.OrdinalIgnoreCase))
                .Select(pair => pair.Key)
                .ToList();
            session.Released = true;
        }

        if (session.Handler is not null)
        {
            try { session.Connection.StateChanged -= session.Handler; } catch { }
        }

        if (!_disconnectingAll && othersOpened.Count > 0)
        {
            lock (_gate)
            {
                foreach (var id in othersOpened) _restoring.Add(id);
            }
        }

        string? error = null;
        try
        {
            // WinRT 的 IClosable.Close() 在 C# 投影里就是 Dispose()。
            session.Connection.Dispose();
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }

        AppLog.Write($"断开：{Display(deviceId)} error={error ?? "-"}");

        if (!_disconnectingAll && othersOpened.Count > 0)
        {
            _ = RestoreCascadeQuietlyAsync(othersOpened);
        }

        if (error is not null)
        {
            detail = $"断开时出错，连接可能仍在：{error}";
            ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Connected, detail));
            return false;
        }

        detail = "已断开";
        ConnectionChanged?.Invoke(new(deviceId, SinkConnectionState.Disconnected));
        return true;
    }

    public int DisconnectAll()
    {
        List<string> ids;
        lock (_gate) ids = _live.Keys.ToList();

        _disconnectingAll = true;
        try
        {
            var closed = 0;
            foreach (var id in ids)
            {
                if (Disconnect(id, out _)) closed++;
            }
            return closed;
        }
        finally
        {
            _disconnectingAll = false;
            lock (_gate) _restoring.Clear();
        }
    }

    private async Task RestoreCascadeQuietlyAsync(List<string> ids)
    {
        try
        {
            await RestoreCascadeAsync(ids);
        }
        catch (Exception ex)
        {
            AppLog.Write($"级联恢复失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 断开一台会把同一适配器上其它设备的连接状态一起报成 Closed（系统行为，另一台的流不一定停）。
    /// 这里把被牵连的设备重新打开，恢复成有效句柄。
    /// </summary>
    private async Task RestoreCascadeAsync(List<string> ids)
    {
        await Task.Delay(700);

        foreach (var id in ids)
        {
            if (_disconnectingAll) return;

            bool opened;
            bool alive;
            lock (_gate)
            {
                alive = _live.TryGetValue(id, out var session);
                opened = alive && string.Equals(ReadState(session!), "Opened", StringComparison.OrdinalIgnoreCase);
                _restoring.Remove(id);
            }

            if (!alive) continue;

            if (opened)
            {
                ConnectionChanged?.Invoke(new(id, SinkConnectionState.Connected));
                continue;
            }

            AppLog.Write($"级联恢复：{Display(id)}");
            Drop(id);
            await ConnectAsync(id);
        }
    }

    private static string ReadState(Session session)
    {
        if (session.Released) return "Released";
        try
        {
            return session.Connection.State.ToString();
        }
        catch (Exception ex)
        {
            return $"Error:{ex.GetType().Name}";
        }
    }

    private void Drop(string deviceId)
    {
        Session? session;
        lock (_gate)
        {
            if (!_live.Remove(deviceId, out session)) return;
            session.Released = true;
        }

        if (session.Handler is not null)
        {
            try { session.Connection.StateChanged -= session.Handler; } catch { }
        }
        TryDispose(session.Connection);
    }

    private static void TryDispose(AudioPlaybackConnection connection)
    {
        try { connection.Dispose(); }
        catch (Exception ex) { AppLog.Write($"释放连接对象失败：{ex.Message}"); }
    }

    private void HandleStateChanged(string deviceId)
    {
        if (_disposed) return;

        string state;
        lock (_gate)
        {
            if (!_live.TryGetValue(deviceId, out var session))
            {
                return; // 已经被本程序释放，绝不再读 State
            }
            state = ReadState(session);
        }

        bool restoring;
        lock (_gate) restoring = _restoring.Contains(deviceId);
        if (restoring)
        {
            AppLog.Write($"状态回调（级联中，忽略）：{Display(deviceId)} -> {state}");
            return;
        }

        var opened = string.Equals(state, "Opened", StringComparison.OrdinalIgnoreCase);
        AppLog.Write($"状态变化：{Display(deviceId)} -> {state}");
        ConnectionChanged?.Invoke(new(deviceId, opened ? SinkConnectionState.Connected : SinkConnectionState.Disconnected));
    }

    private static string DescribeFailure(AudioPlaybackConnectionOpenResult result) => result.Status switch
    {
        AudioPlaybackConnectionOpenResultStatus.RequestTimedOut => "请求超时：手机没有响应，解锁手机后在蓝牙设置里点一下电脑再试",
        AudioPlaybackConnectionOpenResultStatus.DeniedBySystem => "被系统拒绝：请确认蓝牙已打开，且电脑蓝牙支持音频接收（A2DP Sink）",
        AudioPlaybackConnectionOpenResultStatus.UnknownFailure => result.ExtendedError is { } err
            ? (err.HResult == unchecked((int)0x8007001F)
                ? "设备没有响应（0x8007001F）：请确认手机/平板在附近、蓝牙已打开并已和电脑配对；解锁手机，在手机蓝牙设置里点一下电脑，再回来点「连接」"
                : $"未知失败：{err.Message}（HRESULT=0x{err.HResult:X8}）")
            : "未知失败",
        var other => $"连接失败：{other}",
    };

    private void OnAdded(DeviceWatcher sender, DeviceInformation device)
    {
        var name = string.IsNullOrWhiteSpace(device.Name) ? "蓝牙设备" : device.Name.Trim();
        lock (_gate) _names[device.Id] = name;
        DeviceFound?.Invoke(device.Id, name);
    }

    private void OnRemoved(DeviceWatcher sender, DeviceInformationUpdate update)
    {
        AppLog.Write($"系统移除设备：{Display(update.Id)}");
        Drop(update.Id);
        DeviceLost?.Invoke(update.Id);
        ConnectionChanged?.Invoke(new(update.Id, SinkConnectionState.Removed));
    }

    private void OnEnumerationCompleted(DeviceWatcher sender, object args)
    {
        EnumerationCompleted?.Invoke();
    }

    private static string Display(string id)
    {
        var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..6];
        return $"dev#{tag}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatcher();

        List<string> ids;
        lock (_gate) ids = _live.Keys.ToList();
        foreach (var id in ids) Drop(id);
    }
}
