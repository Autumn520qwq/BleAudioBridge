using System.Runtime.InteropServices;
using System.Text;

namespace BleAudioBridge.Services;

/// <summary>
/// 每台蓝牙接收设备的独立音量。
///
/// Windows 10/11 的 A2DP Sink 链路里，每个连上的手机在系统里会有一个「捕获端点」
/// ({0.0.1.00000000}.{guid})；音频服务把它接到某个输出端点上。可调控音量的位置有两种，
/// 不同 Windows 版本 / 蓝牙驱动呈现的不一样：
///   A. 捕获端点自身的 IAudioEndpointVolume（部分机器直接支持，最稳）；
///   B. 输出端点上对应的回环会话 ISimpleAudioVolume（会话标识里带捕获端点的 {guid}）。
/// 这里先通过设备拓扑把捕获端点和 AudioPlaybackConnection 的设备 ID 对上号，
/// 再依次尝试 A、B 两条路径，找到哪条用哪条。
/// </summary>
public sealed class DeviceVolumeService
{
    private const int ERender = 0;
    private const int ECapture = 1;
    private const int DeviceStateActive = 1;
    private const int DeviceStateAll = 0xF;
    private const uint ClsctxAll = 0x17;
    private const string CaptureEndpointPrefix = "{0.0.1.00000000}.";
    private const string NullGuid = "{00000000-0000-0000-0000-000000000000}";

    private static readonly PROPERTYKEY PkeyDeviceFriendlyName = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14,
    };

    private static readonly PROPERTYKEY PkeyDeviceDesc = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 3,
    };

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr pvar);

    private enum Backend { EndpointVolume, SessionVolume }

    private sealed class Binding
    {
        public required string CaptureEndpointId { get; init; }
        public required string EndpointTag { get; init; }
        public required Backend Backend { get; init; }
        public string DeviceName { get; init; } = string.Empty;
        public string RenderEndpointId { get; set; } = string.Empty;
    }

    private readonly Dictionary<string, Binding> _bindings = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedDiscoveryFailure = new(StringComparer.Ordinal);
    private int _setLogCount;

    public bool HasBinding(string deviceId) => _bindings.ContainsKey(deviceId);

    public void Forget(string deviceId)
    {
        _bindings.Remove(deviceId);
        _loggedDiscoveryFailure.Remove(deviceId);
    }

    public void Clear()
    {
        _bindings.Clear();
        _loggedDiscoveryFailure.Clear();
    }

    /// <summary>找到这台设备对应的 A2DP Sink 捕获端点并绑定音量，找到返回 true。</summary>
    public bool TryDiscover(string deviceId, string? deviceName = null)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? captures = null;
        IMMDeviceCollection? renders = null;
        var a2dpCaptures = new List<(string Id, string Guid, string Name, string ConnectedTo, int EndpointVolHr)>();
        var sessionSamples = new List<string>();
        var activeNames = new List<string>();
        var totalCaptures = 0;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

            // 1) 枚举活动捕获端点，找出 A2DP Sink 的回环捕获端点。
            //    Windows 11 上它的 FriendlyName 形如「线路 (手机名 A2DP SNK)」，
            //    拓扑 GetDeviceIdConnectedTo 通常为空，所以按名称 + 拓扑双重识别。
            if (enumerator.EnumAudioEndpoints(ECapture, DeviceStateActive, out captures) == 0 && captures is not null)
            {
                captures.GetCount(out var captureCount);
                totalCaptures = captureCount;
                for (var i = 0; i < captureCount; i++)
                {
                    IMMDevice? capture = null;
                    try
                    {
                        if (captures.Item(i, out capture) != 0 || capture == null) continue;
                        if (capture.GetId(out var capId) != 0 || string.IsNullOrEmpty(capId)) continue;
                        var name = EndpointName(capture) ?? string.Empty;
                        var connectedTo = ConnectedDeviceId(capture) ?? string.Empty;
                        if (activeNames.Count < 8) activeNames.Add(name);
                        var isA2dp = name.Contains("A2DP", StringComparison.OrdinalIgnoreCase)
                                  || connectedTo.EndsWith(deviceId, StringComparison.OrdinalIgnoreCase);
                        if (!isA2dp) continue;

                        var guid = GuidOfEndpointId(capId) ?? string.Empty;
                        TryGetEndpointVolume(capture, out var epVol, out var volHr);
                        a2dpCaptures.Add((capId, guid, name, connectedTo, volHr));
                        Release(epVol);
                    }
                    finally { Release(capture); }
                }
            }

            // 2) 拓扑优先；其次按设备名匹配；只剩一台 A2DP 捕获端点时兜底。
            var chosen = a2dpCaptures.FirstOrDefault(c =>
                c.ConnectedTo.EndsWith(deviceId, StringComparison.OrdinalIgnoreCase));
            if (chosen.Id is null && !string.IsNullOrEmpty(deviceName))
                chosen = a2dpCaptures.FirstOrDefault(c => DeviceNameMatches(c.Name, deviceName));
            if (chosen.Id is null && a2dpCaptures.Count == 1)
                chosen = a2dpCaptures[0];

            if (chosen.Id is not null)
            {
                var hr = TryGetEndpointVolumeByPath(enumerator, chosen.Id, out var epVol);
                if (hr == 0 && epVol is not null)
                {
                    // 以原值回写一次做权限自检（不改变实际音量），确认当前进程能否写入端点音量。
                    var selfCheck = -1;
                    var current = 0f;
                    if (epVol.GetMasterVolumeLevelScalar(out current) == 0)
                        selfCheck = epVol.SetMasterVolumeLevelScalar(current, IntPtr.Zero);
                    Release(epVol);
                    _bindings[deviceId] = new Binding
                    {
                        CaptureEndpointId = chosen.Id,
                        EndpointTag = chosen.Guid,
                        Backend = Backend.EndpointVolume,
                        DeviceName = deviceName ?? string.Empty,
                    };
                    AppLog.Write($"设备音量已绑定（A2DP 捕获端点）：{captureIdForLog(deviceId)} name=[{chosen.Name}] tag={ShortGuid(chosen.Guid)} 音量={current:F2} 写入自检=0x{selfCheck:X8}");
                    return true;
                }
                AppLog.Write($"A2DP 捕获端点不支持端点音量：name=[{chosen.Name}] hr=0x{hr:X8}");
            }

            // 3) 退路：在输出端点上找标识里带捕获端点 GUID 的回环会话。
            if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out renders) == 0 && renders is not null)
            {
                renders.GetCount(out var renderCount);
                for (var i = 0; i < renderCount; i++)
                {
                    IMMDevice? render = null;
                    try
                    {
                        if (renders.Item(i, out render) != 0 || render == null) continue;
                        var renderId = string.Empty;
                        if (render.GetId(out var rid) == 0 && rid != null) renderId = rid;

                        var matchedTag = string.Empty;
                        var matched = false;
                        ForEachSession(render, (control, sessionId, displayName) =>
                        {
                            if (sessionSamples.Count < 5)
                                sessionSamples.Add($"{displayName} [{sessionId[^Math.Min(70, sessionId.Length)..]}]");
                            foreach (var cap in a2dpCaptures)
                            {
                                if (string.IsNullOrEmpty(cap.Guid)) continue;
                                if (sessionId.IndexOf(cap.Guid, StringComparison.OrdinalIgnoreCase) < 0) continue;
                                if (control is not ISimpleAudioVolume) continue;
                                matchedTag = cap.Guid;
                                matched = true;
                                return true;
                            }
                            return false;
                        });

                        if (matched)
                        {
                            _bindings[deviceId] = new Binding
                            {
                                CaptureEndpointId = a2dpCaptures.First(c => c.Guid == matchedTag).Id,
                                EndpointTag = matchedTag,
                                Backend = Backend.SessionVolume,
                                DeviceName = deviceName ?? string.Empty,
                                RenderEndpointId = renderId,
                            };
                            AppLog.Write($"设备音量已绑定（回环会话）：{captureIdForLog(deviceId)} tag={ShortGuid(matchedTag)}");
                            return true;
                        }
                    }
                    finally { Release(render); }
                }
            }

            if (_loggedDiscoveryFailure.Add(deviceId))
            {
                var caps = string.Join(" | ", a2dpCaptures.Select(c =>
                    $"[{c.Name}] epVol=0x{c.EndpointVolHr:X8}"));
                AppLog.Write($"未找到设备音量控制：{captureIdForLog(deviceId)} name=[{deviceName}]；活动捕获端点共 {totalCaptures} 个，名称样本=[{string.Join(" | ", activeNames)}]；A2DP 候选=[{caps}]；输出会话样本=[{string.Join(" | ", sessionSamples)}]");
            }
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Write($"查找设备音量会话失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            Release(renders);
            Release(captures);
            Release(enumerator);
        }
    }

    /// <summary>判断 A2DP 捕获端点的友好名称是否对应这台蓝牙设备。</summary>
    private static bool DeviceNameMatches(string endpointName, string deviceName)
    {
        var target = NormalizeName(deviceName);
        if (target.Length < 2) return false;

        var open = endpointName.IndexOf('(');
        var close = endpointName.LastIndexOf(')');
        var inner = open >= 0 && close > open
            ? endpointName[(open + 1)..close]
            : endpointName;

        foreach (var noise in new[] { "A2DP SNK", "A2DP SINK", "A2DP", "LINE", "线路", "MICROPHONE", "麦克风" })
        {
            inner = inner.Replace(noise, string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        var candidate = NormalizeName(inner);
        if (candidate.Length < 2) return false;

        return endpointName.Contains(deviceName, StringComparison.OrdinalIgnoreCase)
            || candidate.Contains(target, StringComparison.OrdinalIgnoreCase)
            || (target.Length >= 4 && target.Contains(candidate, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeName(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (!char.IsWhiteSpace(c) && c != '～' && c != '~' && c != '-' && c != '_')
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public bool TryGetVolume(string deviceId, out float volume)
    {
        var ok = Operate(deviceId, VolumeOp.Get, out var vol, out _);
        volume = vol;
        return ok;
    }

    public bool SetVolume(string deviceId, float volume)
    {
        return Operate(deviceId, VolumeOp.SetVolume, out _, out _, Math.Clamp(volume, 0f, 1f));
    }

    public bool TryGetMute(string deviceId, out bool muted)
    {
        var ok = Operate(deviceId, VolumeOp.Get, out _, out var m);
        muted = m;
        return ok;
    }

    public bool SetMute(string deviceId, bool muted)
    {
        return Operate(deviceId, VolumeOp.SetMute, out _, out _, mutedValue: muted);
    }

    private enum VolumeOp { Get, SetVolume, SetMute }

    private bool Operate(string deviceId, VolumeOp op, out float volume, out bool muted,
        float? setVolume = null, bool? mutedValue = null)
    {
        volume = 0;
        muted = false;
        if (!_bindings.TryGetValue(deviceId, out var binding)) return false;

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();

            // A) A2DP 捕获端点自身的音量（手机未播放时也能调，Windows 呈现为「线路 (xxx A2DP SNK)」）
            var endpointOk = false;
            var endpointHr = 0;
            if (binding.Backend == Backend.EndpointVolume)
            {
                endpointHr = TryGetEndpointVolumeByPath(enumerator, binding.CaptureEndpointId, out var epVol);
                if (endpointHr == 0 && epVol is not null)
                {
                    try
                    {
                        if (op == VolumeOp.SetVolume)
                            endpointOk = epVol.SetMasterVolumeLevelScalar(setVolume!.Value, IntPtr.Zero) == 0;
                        else if (op == VolumeOp.SetMute)
                            endpointOk = epVol.SetMute(mutedValue!.Value, IntPtr.Zero) == 0;
                        else
                        {
                            var vOk = epVol.GetMasterVolumeLevelScalar(out var v) == 0;
                            var mOk = epVol.GetMute(out var m) == 0;
                            volume = vOk ? v : 0;
                            muted = mOk ? m : false;
                            endpointOk = vOk;
                        }
                    }
                    finally { Release(epVol); }
                }
            }

            // B) 输出端点上属于这台设备的回环会话（手机播放时真正进混音器的那一路）。
            //    两条路径同时读写，避免 Windows 不同版本只认其中一条导致「滑块动了但声音不变」。
            var sessionOk = ApplyToSessions(enumerator, binding, op, setVolume, mutedValue,
                out var sessionHits, out var sessionHr, out var sessionVolume, out var sessionMuted);

            if (op == VolumeOp.Get)
            {
                if (sessionOk)
                {
                    volume = sessionVolume;
                    muted = sessionMuted;
                    return true;
                }
                return endpointOk;
            }

            if (op == VolumeOp.SetVolume && _setLogCount < 8)
            {
                _setLogCount++;
                AppLog.Write($"音量写入诊断：{captureIdForLog(deviceId)} 目标={setVolume!.Value:F2} " +
                    $"端点hr=0x{endpointHr:X8} 端点ok={endpointOk} 会话命中={sessionHits} 会话hr=0x{sessionHr:X8} 会话ok={sessionOk}");
            }
            return endpointOk || sessionOk;
        }
        catch (Exception ex)
        {
            AppLog.Write($"访问设备音量会话失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally { Release(enumerator); }
    }

    /// <summary>在活动输出端点上读写属于指定设备的回环会话音量。</summary>
    private static bool ApplyToSessions(IMMDeviceEnumerator enumerator, Binding binding, VolumeOp op,
        float? setVolume, bool? mutedValue, out int hits, out int lastHr,
        out float readVolume, out bool readMuted)
    {
        var hitCount = 0;
        var hr = 0;
        var volValue = 0f;
        var mutValue = false;
        var ok = false;

        IMMDeviceCollection? renders = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out renders) != 0 || renders == null)
                return false;
            renders.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                IMMDevice? render = null;
                try
                {
                    if (renders.Item(i, out render) != 0 || render == null) continue;
                    ForEachSession(render, (control, sessionId, displayName) =>
                    {
                        if (!SessionMatches(binding, sessionId, displayName)) return false;
                        hitCount++;
                        if (control is not ISimpleAudioVolume vol) return false;

                        if (op == VolumeOp.SetVolume)
                        {
                            hr = vol.SetMasterVolume(setVolume!.Value, IntPtr.Zero);
                            if (hr == 0) ok = true;
                        }
                        else if (op == VolumeOp.SetMute)
                        {
                            hr = vol.SetMute(mutedValue!.Value ? 1 : 0, IntPtr.Zero);
                            if (hr == 0) ok = true;
                        }
                        else
                        {
                            var vOk = vol.GetMasterVolume(out var v) == 0;
                            var mOk = vol.GetMute(out var m) == 0;
                            volValue = vOk ? v : 0;
                            mutValue = mOk && m != 0;
                            if (vOk) ok = true;
                        }
                        return false;
                    });
                }
                finally { Release(render); }
            }
            return ok;
        }
        catch { return false; }
        finally
        {
            Release(renders);
            hits = hitCount;
            lastHr = hr;
            readVolume = volValue;
            readMuted = mutValue;
        }
    }

    private static bool SessionMatches(Binding binding, string sessionId, string displayName)
    {
        if (!string.IsNullOrEmpty(binding.EndpointTag) &&
            sessionId.IndexOf(binding.EndpointTag, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if (!string.IsNullOrEmpty(binding.DeviceName))
        {
            var target = NormalizeName(binding.DeviceName);
            if (target.Length >= 2 &&
                (NormalizeName(displayName).Contains(target, StringComparison.OrdinalIgnoreCase) ||
                 NormalizeName(sessionId).Contains(target, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static void ForEachSession(IMMDevice render,
        Func<IAudioSessionControl2, string, string, bool> visitor)
    {
        object? managerObj = null;
        try
        {
            var iid = typeof(IAudioSessionManager2).GUID;
            if (render.Activate(ref iid, ClsctxAll, IntPtr.Zero, out managerObj) != 0 ||
                managerObj is not IAudioSessionManager2 manager)
                return;

            if (manager.GetSessionEnumerator(out var sessions) != 0 || sessions == null) return;
            try
            {
                if (sessions.GetCount(out var count) != 0) return;
                for (var i = 0; i < count; i++)
                {
                    IAudioSessionControl? control = null;
                    try
                    {
                        if (sessions.GetSession(i, out control) != 0 || control == null) continue;
                        if (control is IAudioSessionControl2 control2 &&
                            control2.GetSessionIdentifier(out var identifier) == 0 &&
                            !string.IsNullOrEmpty(identifier))
                        {
                            var displayName = control2.GetDisplayName(out var name) == 0 ? name ?? string.Empty : string.Empty;
                            if (visitor(control2, identifier, displayName)) return;
                        }
                    }
                    finally { Release(control); }
                }
            }
            finally { Release(sessions); }
        }
        catch
        {
            // 某个端点枚举失败不影响其它端点。
        }
        finally { Release(managerObj); }
    }

    /// <summary>遍历所有连接器，找出该端点在拓扑上连到的设备 ID。</summary>
    private static string? ConnectedDeviceId(IMMDevice endpoint)
    {
        object? topologyObj = null;
        try
        {
            var iid = typeof(IDeviceTopology).GUID;
            if (endpoint.Activate(ref iid, ClsctxAll, IntPtr.Zero, out topologyObj) != 0 ||
                topologyObj is not IDeviceTopology topology)
                return null;

            for (var idx = 0; idx < 8; idx++)
            {
                IConnector? connector = null;
                try
                {
                    if (topology.GetConnector(idx, out connector) != 0 || connector == null) break;
                    if (connector.GetDeviceIdConnectedTo(out var ptr) != 0 || ptr == IntPtr.Zero) continue;
                    try
                    {
                        var connectedTo = Marshal.PtrToStringUni(ptr);
                        if (!string.IsNullOrEmpty(connectedTo)) return connectedTo;
                    }
                    finally { Marshal.FreeCoTaskMem(ptr); }
                }
                finally { Release(connector); }
            }
            return null;
        }
        catch { return null; }
        finally { Release(topologyObj); }
    }

    private static int TryGetEndpointVolumeByPath(IMMDeviceEnumerator enumerator, string endpointId,
        out IAudioEndpointVolume? volume)
    {
        volume = null;
        IMMDevice? endpoint = null;
        try
        {
            var hr = enumerator.GetDevice(endpointId, out endpoint);
            if (hr != 0 || endpoint == null) return hr == 0 ? -1 : hr;
            return TryGetEndpointVolume(endpoint, out volume, out hr) ? 0 : hr;
        }
        finally { Release(endpoint); }
    }

    private static bool TryGetEndpointVolume(IMMDevice endpoint, out IAudioEndpointVolume? volume, out int hr)
    {
        volume = null;
        object? obj = null;
        try
        {
            var iid = typeof(IAudioEndpointVolume).GUID;
            hr = endpoint.Activate(ref iid, ClsctxAll, IntPtr.Zero, out obj);
            if (hr != 0 || obj is not IAudioEndpointVolume epVol) return false;
            if (epVol.GetMasterVolumeLevelScalar(out _) != 0) return false;
            volume = epVol;
            return true;
        }
        catch (Exception ex)
        {
            hr = ex.HResult;
            return false;
        }
        finally
        {
            if (volume is null) Release(obj);
        }
    }

    private static string? GetPropertyString(IMMDevice device, PROPERTYKEY key)
    {
        object? storeObj = null;
        IntPtr pv = IntPtr.Zero;
        IntPtr storePtr = IntPtr.Zero;
        try
        {
            var openHr = device.OpenPropertyStore(0, out storePtr); // STGM_READ
            if (openHr != 0 || storePtr == IntPtr.Zero) return null;
            storeObj = Marshal.GetObjectForIUnknown(storePtr);
            var store = storeObj as IPropertyStore;
            if (store is null) return null;
            pv = Marshal.AllocHGlobal(32);
            for (var i = 0; i < 32; i++) Marshal.WriteByte(pv, i, 0);
            if (store.GetValue(ref key, pv) != 0) return null;
            if (Marshal.ReadInt16(pv) != 31) return null; // VT_LPWSTR
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(pv, 8));
        }
        catch { return null; }
        finally
        {
            if (pv != IntPtr.Zero)
            {
                try { PropVariantClear(pv); } catch { }
                Marshal.FreeHGlobal(pv);
            }
            Release(storeObj);
            if (storePtr != IntPtr.Zero) Marshal.Release(storePtr);
        }
    }

    private static string? EndpointName(IMMDevice device)
        => GetPropertyString(device, PkeyDeviceFriendlyName)
           ?? GetPropertyString(device, PkeyDeviceDesc);

    private static string? GuidOfEndpointId(string endpointId)
    {
        var start = endpointId.LastIndexOf('{');
        if (start < 0 || start + 38 > endpointId.Length) return null;
        var guid = endpointId.Substring(start, 38);
        return guid[^1] == '}' && !guid.Equals(NullGuid, StringComparison.OrdinalIgnoreCase) ? guid : null;
    }

    /// <summary>输出当前系统音频拓扑（--dump-audio 用），用于定位音量绑定问题。</summary>
    public static string DumpTopology()
    {
        var sb = new StringBuilder();
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            foreach (var (flow, label) in new[] { (ERender, "RENDER"), (ECapture, "CAPTURE") })
            {
                sb.AppendLine($"=== {label} ===");
                if (enumerator.EnumAudioEndpoints(flow, DeviceStateAll, out var collection) != 0 || collection == null)
                {
                    sb.AppendLine("  EnumAudioEndpoints failed");
                    continue;
                }
                try
                {
                    collection.GetCount(out var count);
                    sb.AppendLine($"  count={count}");
                    for (var i = 0; i < count; i++)
                    {
                        IMMDevice? dev = null;
                        try
                        {
                            if (collection.Item(i, out dev) != 0 || dev == null) continue;
                            dev.GetId(out var id);
                            dev.GetState(out var state);
                            var conn = ConnectedDeviceId(dev) ?? "-";
                            var name = EndpointName(dev) ?? "-";
                            TryGetEndpointVolume(dev, out var epVol, out var epHr);
                            var epVal = string.Empty;
                            if (epVol is not null)
                            {
                                epVol.GetMasterVolumeLevelScalar(out var v);
                                epVol.GetMute(out var m);
                                epVal = $" vol={v:F2} mute={m}";
                                Release(epVol);
                            }
                            sb.AppendLine($"  [{i}] state={state} id={id}");
                            sb.AppendLine($"      name=[{name}] connectedTo={conn}");
                            sb.AppendLine($"      endpointVolume={(epVol is not null ? "YES" : "NO(hr=0x" + epHr.ToString("X8") + ")")}{epVal}");

                            if (flow != ERender) continue;
                            ForEachSession(dev, (control, sessionId, displayName) =>
                            {
                                var vol = control as ISimpleAudioVolume;
                                var vText = "-";
                                if (vol is not null && vol.GetMasterVolume(out var v) == 0) vText = v.ToString("F2");
                                control.GetState(out var st);
                                sb.AppendLine($"      session state={st} name=[{displayName}] vol={vText}");
                                sb.AppendLine($"        id={sessionId}");
                                return false;
                            });
                        }
                        finally { Release(dev); }
                    }
                }
                finally { Release(collection); }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"EXCEPTION: {ex}");
            AppLog.Write($"dump EXCEPTION: {ex}");
        }
        finally { Release(enumerator); }
        return sb.ToString();
    }

    private static void Release(object? value)
    {
        if (value is null || !Marshal.IsComObject(value)) return;
        try { Marshal.ReleaseComObject(value); } catch { }
    }

    private static string ShortGuid(string guid) => guid.Length >= 8 ? guid[..8] : guid;
    private static string captureIdForLog(string deviceId) => deviceId.Length <= 24 ? deviceId : deviceId[..24] + "…";
}
