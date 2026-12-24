using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace BleAudioBridge.Models;

/// <summary>列表里的一台蓝牙音频接收设备（手机 / 平板 / 另一台电脑）。</summary>
public sealed class DeviceItem : INotifyPropertyChanged
{
    private bool _isConnected;
    private bool _isBusy;
    private bool _hasVolumeSession;
    private bool _isMuted;
    private double _volume = 100;
    private string _statusText = "未连接";

    public DeviceItem(string id, string name, bool isDemo = false)
    {
        Id = id;
        Name = name;
        IsDemo = isDemo;
    }

    public string Id { get; }
    public string Name { get; }
    public bool IsDemo { get; }

    /// <summary>用户动过音量滑块（重新绑定混音通道时优先采用用户的值）。</summary>
    public bool VolumeTouched { get; set; }

    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (Set(ref _isConnected, value))
            {
                OnPropertyChanged(nameof(ConnectButtonText));
                OnPropertyChanged(nameof(StatusKind));
                OnPropertyChanged(nameof(MixerHint));
            }
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (Set(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanToggle));
                OnPropertyChanged(nameof(ConnectButtonText));
                OnPropertyChanged(nameof(StatusKind));
            }
        }
    }

    public bool CanToggle => !IsBusy;

    public string ConnectButtonText => IsBusy ? "连接中…" : IsConnected ? "断开" : "连接";

    /// <summary>正在连接 / 已连接 / 失败 / 空闲——界面用它决定状态点的颜色。</summary>
    public string StatusKind
    {
        get
        {
            if (IsBusy) return "busy";
            if (IsConnected) return "connected";
            if (StatusText.StartsWith("连接失败", StringComparison.Ordinal)) return "error";
            return "idle";
        }
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            if (Set(ref _statusText, value)) OnPropertyChanged(nameof(StatusKind));
        }
    }

    /// <summary>是否已经和 Windows 混音器里这台设备的独立音频会话对上号。</summary>
    public bool HasVolumeSession
    {
        get => _hasVolumeSession;
        set
        {
            if (Set(ref _hasVolumeSession, value)) OnPropertyChanged(nameof(MixerHint));
        }
    }

    public string MixerHint
    {
        get
        {
            if (!IsConnected) return string.Empty;
            return HasVolumeSession ? "独立音量" : "等待手机播放音频…";
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            var clamped = Math.Clamp(value, 1, 100);
            if (Set(ref _volume, clamped)) OnPropertyChanged(nameof(VolumeText));
        }
    }

    public string VolumeText => $"{Math.Round(Volume):0}%";

    public bool IsMuted
    {
        get => _isMuted;
        set => Set(ref _isMuted, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
