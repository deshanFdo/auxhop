using System.Runtime.InteropServices;

namespace AudioSwitch.AudioCore;

internal static class AudioLevelHelper
{
    /// <summary>
    /// Converts a Windows scalar [0..1] endpoint volume to an integer percentage [0..100].
    /// </summary>
    public static int NormalizeVolumePercent(float volumeScalar)
    {
        if (float.IsNaN(volumeScalar) || float.IsInfinity(volumeScalar)) return 0;
        return (int)Math.Round(Math.Clamp(volumeScalar, 0f, 1f) * 100f);
    }

    /// <summary>
    /// Applies endpoint master volume &amp; mute attenuation to raw pre-fader WASAPI peak levels so
    /// visual sound waves and meters shrink when volume is turned down or muted via hardware keys.
    /// </summary>
    public static float ScalePeakByVolume(float rawPeak, float volumeScalar, bool isMuted)
    {
        if (isMuted
            || float.IsNaN(rawPeak) || float.IsInfinity(rawPeak)
            || float.IsNaN(volumeScalar) || float.IsInfinity(volumeScalar))
        {
            return 0f;
        }

        float clampedPeak = Math.Clamp(rawPeak, 0f, 1f);
        float clampedVol = Math.Clamp(volumeScalar, 0f, 1f);
        if (clampedPeak <= 0.0001f || clampedVol <= 0.001f)
        {
            return 0f;
        }

        // Gentle perceptual curve keeps the Dynamic Island bars responsive even at low 10-20% volumes.
        float perceptualGain = MathF.Pow(clampedVol, 0.45f);
        return Math.Clamp(clampedPeak * perceptualGain, 0f, 1f);
    }
}

internal sealed class AudioRouterService : IMMNotificationClient, IDisposable
{
    private static readonly Guid EventContextGuid = new("D9B8B46E-4D1F-4A2D-9E71-0A3B7D3A2101");

    private sealed class EndpointVolumeListener : IAudioEndpointVolumeCallback, IDisposable
    {
        private readonly AudioRouterService _owner;
        private readonly string _deviceId;
        private readonly IAudioEndpointVolume _endpointVolume;
        private bool _disposed;

        public EndpointVolumeListener(AudioRouterService owner, string deviceId, IAudioEndpointVolume endpointVolume)
        {
            _owner = owner;
            _deviceId = deviceId;
            _endpointVolume = endpointVolume;
            int hr = _endpointVolume.RegisterControlChangeNotify(this);
            if (hr != 0)
            {
                try { Marshal.ReleaseComObject(_endpointVolume); } catch { }
                throw Marshal.GetExceptionForHR(hr) ?? new COMException("RegisterControlChangeNotify failed", hr);
            }
        }

        public int OnNotify(IntPtr pNotifyData)
        {
            if (_disposed || pNotifyData == IntPtr.Zero) return 0;
            try
            {
                var data = Marshal.PtrToStructure<AudioVolumeNotificationData>(pNotifyData);
                if (data.guidEventContext == EventContextGuid) return 0;
                _owner.NotifyEndpointVolumeChanged(_deviceId, data.fMasterVolume, data.bMuted);
            }
            catch
            {
                // Ignore malformed or teardown COM notification payloads
            }
            return 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _endpointVolume.UnregisterControlChangeNotify(this); } catch { }
            try { Marshal.ReleaseComObject(_endpointVolume); } catch { }
        }
    }

    private readonly IMMDeviceEnumerator _enumerator;
    private readonly PolicyConfigClient _policyConfig = new();
    private readonly Dictionary<string, (EndpointVolumeListener Listener, EDataFlow Flow)> _volumeListeners = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _volumeListenerLock = new();
    private readonly object _lock = new();
    private bool _disposed;

    public event Action? AudioStateChanged;
    public event Action<string, int, bool>? EndpointVolumeChanged;

    internal int RegisteredRenderListenerCount
    {
        get
        {
            lock (_volumeListenerLock)
            {
                return _volumeListeners.Values.Count(v => v.Flow == EDataFlow.Render);
            }
        }
    }

    internal int RegisteredCaptureListenerCount
    {
        get
        {
            lock (_volumeListenerLock)
            {
                return _volumeListeners.Values.Count(v => v.Flow == EDataFlow.Capture);
            }
        }
    }

    internal static List<string> FindStaleListenerIds(
        IReadOnlyDictionary<string, EDataFlow> existing,
        EDataFlow scopeFlow,
        IReadOnlySet<string> desiredIdsForScope)
    {
        var stale = new List<string>();
        foreach (var kv in existing)
        {
            if (kv.Value == scopeFlow && !desiredIdsForScope.Contains(kv.Key))
            {
                stale.Add(kv.Key);
            }
        }
        return stale;
    }

    public AudioRouterService()
    {
        _enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        _enumerator.RegisterEndpointNotificationCallback(this);
    }

    public IReadOnlyList<AudioEndpointInfo> GetRenderEndpoints() => GetEndpoints(EDataFlow.Render);

    public IReadOnlyList<AudioEndpointInfo> GetCaptureEndpoints() => GetEndpoints(EDataFlow.Capture);

    private IReadOnlyList<AudioEndpointInfo> GetEndpoints(EDataFlow dataFlow)
    {
        var list = new List<AudioEndpointInfo>();

        string? defaultPrimaryId = GetDefaultEndpointId(dataFlow, ERole.Multimedia)
                                   ?? GetDefaultEndpointId(dataFlow, ERole.Console);
        string? defaultCommsId = GetDefaultEndpointId(dataFlow, ERole.Communications);

        int hr = _enumerator.EnumAudioEndpoints(
            dataFlow,
            DeviceState.Active | DeviceState.Disabled | DeviceState.Unplugged,
            out IMMDeviceCollection? collection);

        if (hr != 0 || collection == null)
        {
            return list;
        }

        try
        {
            collection.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out IMMDevice? dev) != 0 || dev == null)
                {
                    continue;
                }

                try
                {
                    var info = ReadEndpointInfo(dev, dataFlow, defaultPrimaryId, defaultCommsId);
                    if (info != null)
                    {
                        list.Add(info);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(dev);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(collection);
        }

        SyncVolumeListeners(list.Where(e => e.IsActive).Select(e => e.Id), dataFlow);
        return list;
    }

    private void SyncVolumeListeners(IEnumerable<string> activeDeviceIds, EDataFlow dataFlow)
    {
        lock (_lock)
        {
            if (_disposed) return;
        }

        var desired = new HashSet<string>(activeDeviceIds, StringComparer.OrdinalIgnoreCase);
        lock (_volumeListenerLock)
        {
            var flowSnapshot = _volumeListeners.ToDictionary(kv => kv.Key, kv => kv.Value.Flow, StringComparer.OrdinalIgnoreCase);
            foreach (string id in FindStaleListenerIds(flowSnapshot, dataFlow, desired))
            {
                if (_volumeListeners.Remove(id, out var old))
                {
                    old.Listener.Dispose();
                }
            }

            foreach (string id in desired)
            {
                if (_volumeListeners.ContainsKey(id)) continue;
                try
                {
                    if (_enumerator.GetDevice(id, out IMMDevice? dev) != 0 || dev == null) continue;
                    try
                    {
                        Guid iid = ComIds.IID_IAudioEndpointVolume;
                        if (dev.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out object? obj) == 0 && obj != null)
                        {
                            _volumeListeners[id] = (new EndpointVolumeListener(this, id, (IAudioEndpointVolume)obj), dataFlow);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(dev);
                    }
                }
                catch
                {
                    // Ignore inaccessible endpoints during hot-plug transitions
                }
            }
        }
    }

    public (bool Success, int HResult, string Message) SwitchToEndpoint(
        string targetDeviceId,
        IEnumerable<string>? endpointsToMute = null,
        bool unmuteTarget = true)
    {
        int hr = _policyConfig.SetDefaultEndpoint(targetDeviceId);
        if (hr != 0)
        {
            return (false, hr, $"Failed to switch default audio device (0x{hr:X8}).");
        }

        if (unmuteTarget)
        {
            SetMute(targetDeviceId, false);
        }

        if (endpointsToMute != null)
        {
            foreach (var id in endpointsToMute)
            {
                if (!string.Equals(id, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    SetMute(id, true);
                }
            }
        }

        return (true, 0, "Switched default audio device.");
    }

    public (bool Success, int HResult, string Message) SetEndpointVisibility(string deviceId, bool visible)
    {
        int hr = _policyConfig.SetEndpointVisibility(deviceId, visible);
        if (hr == 0)
        {
            return (true, 0, visible ? "Endpoint enabled in Windows." : "Endpoint disabled in Windows.");
        }

        if (hr == unchecked((int)0x80070005))
        {
            return (false, hr, "Windows requires Administrator rights to hard-disable an endpoint. Using mute + route instead.");
        }

        return (false, hr, $"SetEndpointVisibility failed (0x{hr:X8}).");
    }

    public bool SetMute(string deviceId, bool mute)
    {
        return WithEndpointVolume(deviceId, vol =>
        {
            var ctx = EventContextGuid;
            return vol.SetMute(mute, ref ctx) == 0;
        });
    }

    public bool SetVolume(string deviceId, int percent)
    {
        float scalar = Math.Clamp(percent, 0, 100) / 100f;
        return WithEndpointVolume(deviceId, vol =>
        {
            var ctx = EventContextGuid;
            return vol.SetMasterVolumeLevelScalar(scalar, ref ctx) == 0;
        });
    }

    public float GetPeakLevel(string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return 0f;

        try
        {
            if (_enumerator.GetDevice(deviceId, out IMMDevice? dev) != 0 || dev == null)
            {
                return 0f;
            }

            try
            {
                Guid iid = ComIds.IID_IAudioMeterInformation;
                if (dev.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out object? obj) != 0 || obj == null)
                {
                    return 0f;
                }

                try
                {
                    var meter = (IAudioMeterInformation)obj;
                    return meter.GetPeakValue(out float peak) == 0 ? Math.Clamp(peak, 0f, 1f) : 0f;
                }
                finally
                {
                    Marshal.ReleaseComObject(obj);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(dev);
            }
        }
        catch
        {
            return 0f;
        }
    }

    public Task<(bool Success, string Message)> TryConnectBluetoothAudioAsync(string deviceNameHint) =>
        WinRtSmtcInterop.TryConnectBluetoothAudioAsync(deviceNameHint);

    private string? GetDefaultEndpointId(EDataFlow dataFlow, ERole role)
    {
        if (_enumerator.GetDefaultAudioEndpoint(dataFlow, role, out IMMDevice? dev) != 0 || dev == null)
        {
            return null;
        }

        try
        {
            return dev.GetId(out string id) == 0 ? id : null;
        }
        finally
        {
            Marshal.ReleaseComObject(dev);
        }
    }

    private AudioEndpointInfo? ReadEndpointInfo(
        IMMDevice dev,
        EDataFlow dataFlow,
        string? defaultPrimaryId,
        string? defaultCommsId)
    {
        if (dev.GetId(out string id) != 0 || string.IsNullOrEmpty(id))
        {
            return null;
        }

        dev.GetState(out DeviceState state);

        string friendlyName = id;
        string deviceDesc = string.Empty;
        string adapterName = string.Empty;
        string enumeratorName = string.Empty;
        EndpointFormFactor formFactor = EndpointFormFactor.UnknownFormFactor;

        if (dev.OpenPropertyStore(ComIds.STGM_READ, out IPropertyStore? props) == 0 && props != null)
        {
            try
            {
                friendlyName = GetStringProperty(props, PropertyKey.FriendlyName) ?? id;
                deviceDesc = GetStringProperty(props, PropertyKey.DeviceDesc) ?? friendlyName;
                adapterName = GetStringProperty(props, PropertyKey.InterfaceFriendlyName) ?? string.Empty;
                enumeratorName = GetStringProperty(props, PropertyKey.EnumeratorName) ?? string.Empty;

                uint? ff = GetUIntProperty(props, PropertyKey.AudioEndpointFormFactor);
                if (ff.HasValue && Enum.IsDefined(typeof(EndpointFormFactor), ff.Value))
                {
                    formFactor = (EndpointFormFactor)ff.Value;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(props);
            }
        }

        bool isHandsFree = enumeratorName.Equals("BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                           || friendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase);

        bool isVirtual = enumeratorName.Equals("ROOT", StringComparison.OrdinalIgnoreCase) ||
                         adapterName.Contains("Steam", StringComparison.OrdinalIgnoreCase) ||
                         adapterName.Contains("DroidCam", StringComparison.OrdinalIgnoreCase) ||
                         adapterName.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) ||
                         friendlyName.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase);

        AudioCategory category = ClassifyEndpoint(dataFlow, friendlyName, adapterName, enumeratorName, formFactor, isVirtual);

        int volumePercent = 0;
        bool isMuted = false;

        if (state == DeviceState.Active)
        {
            WithEndpointVolume(dev, vol =>
            {
                if (vol.GetMasterVolumeLevelScalar(out float scalar) == 0)
                {
                    volumePercent = (int)Math.Round(scalar * 100f);
                }
                if (vol.GetMute(out bool muted) == 0)
                {
                    isMuted = muted;
                }
                return true;
            });
        }

        string shortName = BuildCleanShortName(dataFlow, category, friendlyName, deviceDesc, adapterName);

        return new AudioEndpointInfo
        {
            Id = id,
            DataFlow = dataFlow,
            FriendlyName = friendlyName,
            ShortName = shortName,
            AdapterName = adapterName,
            EnumeratorName = enumeratorName,
            State = state,
            FormFactor = formFactor,
            Category = category,
            IsHandsFree = isHandsFree,
            IsVirtual = isVirtual,
            IsDefaultPlayback = string.Equals(id, defaultPrimaryId, StringComparison.OrdinalIgnoreCase),
            IsDefaultCommunications = string.Equals(id, defaultCommsId, StringComparison.OrdinalIgnoreCase),
            VolumePercent = volumePercent,
            IsMuted = isMuted
        };
    }

    private static string BuildCleanShortName(
        EDataFlow dataFlow,
        AudioCategory category,
        string friendlyName,
        string deviceDesc,
        string adapterName)
    {
        if (category == AudioCategory.AuxWired)
        {
            return dataFlow == EDataFlow.Capture ? "AUX Mic" : "AUX";
        }
        if (category == AudioCategory.BuiltInSpeakers)
        {
            return "Speakers";
        }
        if (category == AudioCategory.BuiltInMic)
        {
            return "Laptop Mic";
        }

        if (category == AudioCategory.Bluetooth)
        {
            string fromFriendly = CleanEndpointDisplayName(friendlyName);
            if (!string.IsNullOrWhiteSpace(fromFriendly) &&
                !fromFriendly.Equals("Headphones", StringComparison.OrdinalIgnoreCase) &&
                !fromFriendly.Equals("Headset", StringComparison.OrdinalIgnoreCase) &&
                !fromFriendly.Equals("Bluetooth", StringComparison.OrdinalIgnoreCase))
            {
                return fromFriendly;
            }

            string fromAdapter = CleanEndpointDisplayName(adapterName);
            if (!string.IsNullOrWhiteSpace(fromAdapter) &&
                !fromAdapter.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
            {
                return fromAdapter;
            }
        }

        string candidate = !string.IsNullOrWhiteSpace(adapterName) &&
                           !friendlyName.Contains(adapterName, StringComparison.OrdinalIgnoreCase)
            ? friendlyName
            : deviceDesc;

        if (string.IsNullOrWhiteSpace(candidate))
        {
            candidate = friendlyName;
        }

        return CleanEndpointDisplayName(candidate);
    }

    public static string CleanEndpointDisplayName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim()
            .Replace("(Disconnected)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Hands-Free AG Audio", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Hands-Free", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim();

        string[] prefixes = ["Headphones (", "Headset (", "Earphones (", "Earbuds (", "Speakers ("];
        foreach (string prefix in prefixes)
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.EndsWith(')'))
            {
                s = s.Substring(prefix.Length, s.Length - prefix.Length - 1).Trim();
                break;
            }
        }

        s = s.Replace(" Stereo", string.Empty, StringComparison.OrdinalIgnoreCase)
             .Trim(' ', '-', '(', ')');

        return string.IsNullOrWhiteSpace(s) ? raw.Trim() : s;
    }

    private static AudioCategory ClassifyEndpoint(
        EDataFlow dataFlow,
        string friendlyName,
        string adapterName,
        string enumeratorName,
        EndpointFormFactor formFactor,
        bool isVirtual)
    {
        if (enumeratorName.StartsWith("BTH", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
            adapterName.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCategory.Bluetooth;
        }

        if (isVirtual || formFactor == EndpointFormFactor.DigitalAudioDisplayDevice || formFactor == EndpointFormFactor.Spdif)
        {
            return AudioCategory.Other;
        }

        if (dataFlow == EDataFlow.Capture)
        {
            if (friendlyName.Contains("Microphone Array", StringComparison.OrdinalIgnoreCase) ||
                friendlyName.Contains("Internal", StringComparison.OrdinalIgnoreCase))
            {
                return AudioCategory.BuiltInMic;
            }

            if (formFactor is EndpointFormFactor.Microphone or EndpointFormFactor.Headset or EndpointFormFactor.LineLevel)
            {
                return AudioCategory.AuxWired;
            }

            return AudioCategory.Other;
        }

        if (formFactor is EndpointFormFactor.Headphones or EndpointFormFactor.Headset or EndpointFormFactor.LineLevel)
        {
            return AudioCategory.AuxWired;
        }

        if (friendlyName.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("AUX", StringComparison.OrdinalIgnoreCase) ||
            friendlyName.Contains("Line Out", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCategory.AuxWired;
        }

        if (formFactor == EndpointFormFactor.Speakers ||
            friendlyName.Contains("Speakers", StringComparison.OrdinalIgnoreCase))
        {
            return AudioCategory.BuiltInSpeakers;
        }

        return AudioCategory.Other;
    }

    private bool WithEndpointVolume(string deviceId, Func<IAudioEndpointVolume, bool> action)
    {
        if (_enumerator.GetDevice(deviceId, out IMMDevice? dev) != 0 || dev == null)
        {
            return false;
        }

        try
        {
            return WithEndpointVolume(dev, action);
        }
        finally
        {
            Marshal.ReleaseComObject(dev);
        }
    }

    private static bool WithEndpointVolume(IMMDevice dev, Func<IAudioEndpointVolume, bool> action)
    {
        Guid iid = ComIds.IID_IAudioEndpointVolume;
        if (dev.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out object? obj) != 0 || obj == null)
        {
            return false;
        }

        try
        {
            return action((IAudioEndpointVolume)obj);
        }
        finally
        {
            Marshal.ReleaseComObject(obj);
        }
    }

    private static string? GetStringProperty(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out PropVariant pv) != 0)
        {
            return null;
        }

        try
        {
            return pv.GetStringValue();
        }
        finally
        {
            PropVariant.PropVariantClear(ref pv);
        }
    }

    private static uint? GetUIntProperty(IPropertyStore store, PropertyKey key)
    {
        if (store.GetValue(ref key, out PropVariant pv) != 0)
        {
            return null;
        }

        try
        {
            return pv.GetUIntValue();
        }
        finally
        {
            PropVariant.PropVariantClear(ref pv);
        }
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => NotifyChanged();
    public void OnDeviceAdded(string pwstrDeviceId) => NotifyChanged();
    public void OnDeviceRemoved(string deviceId) => NotifyChanged();
    public void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId) => NotifyChanged();
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    private void NotifyChanged()
    {
        lock (_lock)
        {
            if (_disposed) return;
        }
        AudioStateChanged?.Invoke();
    }

    private void NotifyEndpointVolumeChanged(string deviceId, float volumeScalar, bool isMuted)
    {
        lock (_lock)
        {
            if (_disposed) return;
        }
        int pct = AudioLevelHelper.NormalizeVolumePercent(volumeScalar);
        EndpointVolumeChanged?.Invoke(deviceId, pct, isMuted);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        lock (_volumeListenerLock)
        {
            foreach (var entry in _volumeListeners.Values)
            {
                entry.Listener.Dispose();
            }
            _volumeListeners.Clear();
        }

        try
        {
            _enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch
        {
            // Ignore shutdown COM races
        }

        Marshal.ReleaseComObject(_enumerator);
    }
}

/// <summary>
/// Samples peak audio levels on a background MTA thread with cached IAudioMeterInformation
/// so the WPF UI animation thread never blocks on COM activation or device queries.
/// </summary>
internal sealed class BackgroundPeakSampler : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly ManualResetEventSlim _wakeGate = new(false);
    private readonly Task _task;

    private string? _targetOutId;
    private string? _targetMicId;
    private volatile bool _active;
    private volatile bool _monitorLowPower;
    private volatile bool _hasRecentOutAudio;
    private volatile float _rawOutPeak;
    private volatile float _outPeak;
    private volatile float _micPeak;
    private long _lastOutAudioTicks;

    public float LatestOutPeak => _outPeak;
    public float LatestMicPeak => _micPeak;
    public bool HasRecentOutAudio => _hasRecentOutAudio;
    public event Action? OutputAudioActivityChanged;

    public BackgroundPeakSampler()
    {
        _task = Task.Factory.StartNew(
            SampleLoop,
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public void SetTargets(string? outputDeviceId, string? micDeviceId, bool enabled, bool monitorLowPower = false)
    {
        Volatile.Write(ref _targetOutId, outputDeviceId);
        Volatile.Write(ref _targetMicId, micDeviceId);
        _active = enabled;
        _monitorLowPower = monitorLowPower;
        if (enabled || monitorLowPower)
        {
            _wakeGate.Set();
        }
        else
        {
            _wakeGate.Reset();
            _hasRecentOutAudio = false;
            _rawOutPeak = 0f;
            _outPeak = 0f;
            _micPeak = 0f;
        }
    }

    public void ApplyVolumeHint(string deviceId, float volumeScalar, bool isMuted)
    {
        if (!string.Equals(deviceId, Volatile.Read(ref _targetOutId), StringComparison.OrdinalIgnoreCase)) return;
        float scaled = AudioLevelHelper.ScalePeakByVolume(_rawOutPeak, volumeScalar, isMuted);
        _outPeak = scaled;
        if ((isMuted || volumeScalar <= 0.001f) && _hasRecentOutAudio)
        {
            _hasRecentOutAudio = false;
            OutputAudioActivityChanged?.Invoke();
        }
    }

    private void SampleLoop()
    {
        IMMDeviceEnumerator? enumerator = null;
        string? cachedOutId = null;
        IAudioMeterInformation? cachedOutMeter = null;
        IAudioEndpointVolume? cachedOutVol = null;
        string? cachedMicId = null;
        IAudioMeterInformation? cachedMicMeter = null;

        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            var token = _cts.Token;

            while (!token.IsCancellationRequested)
            {
                if (!_active && !_monitorLowPower)
                {
                    // Park completely with 0% CPU until needed
                    _wakeGate.Wait(token);
                    continue;
                }

                string? outId = Volatile.Read(ref _targetOutId);
                string? micId = _active ? Volatile.Read(ref _targetMicId) : null;

                float rawPeak = ReadOutPeakAndVolumeCached(
                    enumerator,
                    outId,
                    ref cachedOutId,
                    ref cachedOutMeter,
                    ref cachedOutVol,
                    out float volScalar,
                    out bool isMuted);

                _rawOutPeak = rawPeak;
                float peak = AudioLevelHelper.ScalePeakByVolume(rawPeak, volScalar, isMuted);
                _outPeak = peak;
                _micPeak = _active ? ReadPeakCached(enumerator, micId, ref cachedMicId, ref cachedMicMeter) : 0f;

                long now = Environment.TickCount64;
                // Check raw pre-fader peak too so low-volume audio (10-20%) triggers sound reactivity reliably.
                bool audible = !isMuted && volScalar > 0.002f && (rawPeak > 0.002f || peak > 0.002f);
                if (audible)
                {
                    Volatile.Write(ref _lastOutAudioTicks, now);
                    if (!_hasRecentOutAudio)
                    {
                        _hasRecentOutAudio = true;
                        OutputAudioActivityChanged?.Invoke();
                    }
                }
                else if (_hasRecentOutAudio && ((isMuted || volScalar <= 0.001f) || (now - Volatile.Read(ref _lastOutAudioTicks) > 1500)))
                {
                    _hasRecentOutAudio = false;
                    OutputAudioActivityChanged?.Invoke();
                }

                bool fast = _active || _hasRecentOutAudio;
                Thread.Sleep(fast ? 24 : 250);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch
        {
            // Ignore shutdown COM races
        }
        finally
        {
            ReleaseCachedOut(ref cachedOutId, ref cachedOutMeter, ref cachedOutVol);
            ReleaseCached(ref cachedMicId, ref cachedMicMeter);
            if (enumerator != null)
            {
                Marshal.ReleaseComObject(enumerator);
            }
        }
    }

    private static float ReadOutPeakAndVolumeCached(
        IMMDeviceEnumerator enumerator,
        string? targetId,
        ref string? cachedId,
        ref IAudioMeterInformation? cachedMeter,
        ref IAudioEndpointVolume? cachedVol,
        out float volumeScalar,
        out bool isMuted)
    {
        volumeScalar = 1f;
        isMuted = false;

        if (string.IsNullOrEmpty(targetId))
        {
            ReleaseCachedOut(ref cachedId, ref cachedMeter, ref cachedVol);
            return 0f;
        }

        if (!string.Equals(targetId, cachedId, StringComparison.OrdinalIgnoreCase) || cachedMeter == null)
        {
            ReleaseCachedOut(ref cachedId, ref cachedMeter, ref cachedVol);
            if (enumerator.GetDevice(targetId, out IMMDevice? dev) == 0 && dev != null)
            {
                try
                {
                    Guid meterIid = ComIds.IID_IAudioMeterInformation;
                    if (dev.Activate(ref meterIid, ComIds.CLSCTX_ALL, IntPtr.Zero, out object? meterObj) == 0 && meterObj != null)
                    {
                        cachedMeter = (IAudioMeterInformation)meterObj;
                    }

                    Guid volIid = ComIds.IID_IAudioEndpointVolume;
                    if (dev.Activate(ref volIid, ComIds.CLSCTX_ALL, IntPtr.Zero, out object? volObj) == 0 && volObj != null)
                    {
                        cachedVol = (IAudioEndpointVolume)volObj;
                    }

                    if (cachedMeter != null)
                    {
                        cachedId = targetId;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(dev);
                }
            }
        }

        if (cachedVol != null)
        {
            try
            {
                if (cachedVol.GetMasterVolumeLevelScalar(out float scalar) == 0) volumeScalar = Math.Clamp(scalar, 0f, 1f);
                if (cachedVol.GetMute(out bool muted) == 0) isMuted = muted;
            }
            catch
            {
                try { Marshal.ReleaseComObject(cachedVol); } catch { }
                cachedVol = null;
            }
        }

        if (cachedMeter == null) return 0f;

        try
        {
            return cachedMeter.GetPeakValue(out float peak) == 0 ? Math.Clamp(peak, 0f, 1f) : 0f;
        }
        catch
        {
            ReleaseCachedOut(ref cachedId, ref cachedMeter, ref cachedVol);
            return 0f;
        }
    }

    private static void ReleaseCachedOut(
        ref string? id,
        ref IAudioMeterInformation? meter,
        ref IAudioEndpointVolume? vol)
    {
        ReleaseCached(ref id, ref meter);
        if (vol != null)
        {
            try { Marshal.ReleaseComObject(vol); } catch { }
            vol = null;
        }
    }

    private static float ReadPeakCached(
        IMMDeviceEnumerator enumerator,
        string? targetId,
        ref string? cachedId,
        ref IAudioMeterInformation? cachedMeter)
    {
        if (string.IsNullOrEmpty(targetId))
        {
            ReleaseCached(ref cachedId, ref cachedMeter);
            return 0f;
        }

        if (!string.Equals(targetId, cachedId, StringComparison.OrdinalIgnoreCase) || cachedMeter == null)
        {
            ReleaseCached(ref cachedId, ref cachedMeter);
            if (enumerator.GetDevice(targetId, out IMMDevice? dev) == 0 && dev != null)
            {
                try
                {
                    Guid iid = ComIds.IID_IAudioMeterInformation;
                    if (dev.Activate(ref iid, ComIds.CLSCTX_ALL, IntPtr.Zero, out object? obj) == 0 && obj != null)
                    {
                        cachedMeter = (IAudioMeterInformation)obj;
                        cachedId = targetId;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(dev);
                }
            }
        }

        if (cachedMeter == null) return 0f;

        try
        {
            return cachedMeter.GetPeakValue(out float peak) == 0 ? Math.Clamp(peak, 0f, 1f) : 0f;
        }
        catch
        {
            ReleaseCached(ref cachedId, ref cachedMeter);
            return 0f;
        }
    }

    private static void ReleaseCached(ref string? id, ref IAudioMeterInformation? meter)
    {
        id = null;
        if (meter != null)
        {
            try { Marshal.ReleaseComObject(meter); } catch { }
            meter = null;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _wakeGate.Set();
        try { _task.Wait(300); } catch { }
        _wakeGate.Dispose();
        _cts.Dispose();
    }
}
