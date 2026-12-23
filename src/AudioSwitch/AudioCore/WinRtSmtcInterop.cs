using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AudioSwitch.AudioCore;

internal enum SmtcPlaybackStatus
{
    Closed = 0,
    Opened = 1,
    Changing = 2,
    Stopped = 3,
    Playing = 4,
    Paused = 5
}

internal enum AudioConnectionOpenStatus
{
    Success = 0,
    RequestTimedOut = 1,
    DeniedBySystem = 2,
    UnknownFailure = 3
}

/// <summary>
/// Minimal direct WinRT COM / HSTRING interop replacing the 25 MB Microsoft.Windows.SDK.NET.dll
/// projection assembly while targeting plain net8.0-windows.
/// All interface GUIDs and vtable slot offsets match Windows 10/11 SDK (10.0.19041.0).
/// </summary>
internal static class WinRtSmtcInterop
{
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidIAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");
    private static readonly Guid IidIAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IidAsyncActionCompletedHandler = new("a4ed5c81-76c9-40bd-8be6-b1d90fb20ae7");
    private static readonly Guid IidIPropertyValue = new("4bd682dd-7554-40e9-9a9b-82654ede7e62");

    private static readonly Guid IidSmtcManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid IidAudioConnectionStatics = new("e60963a2-69e6-5ffc-9e13-824a85213daf");
    private static readonly Guid IidDeviceInformationStatics = new("c17f100e-3a46-4a78-8013-769dc9b97390");
    private static readonly Guid IidDataReaderFactory = new("d7527847-57da-4e15-914c-06806699a098");
    private static readonly Guid IidRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");

    private static readonly Guid WinRtNamespace = new("11f47ad5-7b73-42c0-abae-878b1e16adee");
    private const string GenericAsyncOpCompletedGuid = "{fcdcf02c-e5d8-4478-915a-4d90b74b83a5}";
    private const string GenericTypedEventGuid = "{9de1c534-6ae1-11e0-84e1-18a905bcc53f}";
    private const string GenericVectorViewGuid = "{bbe1fa4c-b0e3-4583-baef-1f1b2e483e56}";

    private const string SigManager = "rc(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;{cace8eac-e86e-504a-ab31-5ff8ff1bce49})";
    private const string SigSession = "rc(Windows.Media.Control.GlobalSystemMediaTransportControlsSession;{7148c835-9b14-5ae2-ab85-dc9b1c14e1a8})";
    private const string SigMediaProps = "rc(Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties;{68856cf6-adb4-54b2-ac16-05837907acb6})";
    private const string SigOpenResult = "rc(Windows.Media.Audio.AudioPlaybackConnectionOpenResult;{4e656aef-39f9-5fc9-a519-a5bbfd9fe921})";
    private const string SigStreamWithContentType = "{cc254827-4b3d-438f-9232-10c76bc7e038}";
    private const string SigDeviceInfo = "rc(Windows.Devices.Enumeration.DeviceInformation;{aba0fb95-4398-489d-8e44-e6130927011f})";

    private static readonly Guid PiidAsyncBoolCompleted = ComputePInterface(GenericAsyncOpCompletedGuid, "b1");
    private static readonly Guid PiidAsyncUInt32Completed = ComputePInterface(GenericAsyncOpCompletedGuid, "u4");
    private static readonly Guid PiidAsyncManagerCompleted = ComputePInterface(GenericAsyncOpCompletedGuid, SigManager);
    private static readonly Guid PiidAsyncMediaPropsCompleted = ComputePInterface(GenericAsyncOpCompletedGuid, SigMediaProps);
    private static readonly Guid PiidAsyncStreamCompleted = ComputePInterface(GenericAsyncOpCompletedGuid, SigStreamWithContentType);
    private static readonly Guid PiidAsyncOpenResultCompleted = ComputePInterface(GenericAsyncOpCompletedGuid, SigOpenResult);
    private static readonly Guid PiidAsyncDeviceInfoCollectionCompleted = ComputePInterface(
        GenericAsyncOpCompletedGuid,
        $"rc(Windows.Devices.Enumeration.DeviceInformationCollection;pinterface({GenericVectorViewGuid};{SigDeviceInfo}))");

    internal static readonly Guid PiidMgrCurrentSessionChanged = ComputePInterface(
        GenericTypedEventGuid,
        SigManager,
        "rc(Windows.Media.Control.CurrentSessionChangedEventArgs;{6969cb39-0bfa-5fe0-8d73-09cc5e5408e1})");

    internal static readonly Guid PiidMgrSessionsChanged = ComputePInterface(
        GenericTypedEventGuid,
        SigManager,
        "rc(Windows.Media.Control.SessionsChangedEventArgs;{bbf0cd32-42c4-5a58-b317-f34bbfbd26e0})");

    internal static readonly Guid PiidSessionTimelineChanged = ComputePInterface(
        GenericTypedEventGuid,
        SigSession,
        "rc(Windows.Media.Control.TimelinePropertiesChangedEventArgs;{29033a2f-c923-5a77-bcaf-055ff415ad32})");

    internal static readonly Guid PiidSessionPlaybackChanged = ComputePInterface(
        GenericTypedEventGuid,
        SigSession,
        "rc(Windows.Media.Control.PlaybackInfoChangedEventArgs;{786756c2-bc0d-50a5-8807-054291fef139})");

    internal static readonly Guid PiidSessionMediaPropsChanged = ComputePInterface(
        GenericTypedEventGuid,
        SigSession,
        "rc(Windows.Media.Control.MediaPropertiesChangedEventArgs;{7d3741cb-adf0-5cef-91ba-cfabcdd77678})");

    private static Guid ComputePInterface(string genericGuidWithBraces, params string[] typeArgs)
    {
        string sig = $"pinterface({genericGuidWithBraces};{string.Join(";", typeArgs)})";
        byte[] nsBytes = ToBigEndianGuidBytes(WinRtNamespace);
        byte[] sigBytes = Encoding.UTF8.GetBytes(sig);
        byte[] combined = new byte[nsBytes.Length + sigBytes.Length];
        Buffer.BlockCopy(nsBytes, 0, combined, 0, nsBytes.Length);
        Buffer.BlockCopy(sigBytes, 0, combined, nsBytes.Length, sigBytes.Length);

        byte[] hash = SHA1.HashData(combined);
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

        byte[] guidBytes = new byte[16];
        Buffer.BlockCopy(hash, 0, guidBytes, 0, 16);
        SwapGuidEndianness(guidBytes);
        return new Guid(guidBytes);
    }

    private static byte[] ToBigEndianGuidBytes(Guid g)
    {
        byte[] b = g.ToByteArray();
        SwapGuidEndianness(b);
        return b;
    }

    private static void SwapGuidEndianness(byte[] b)
    {
        (b[0], b[3]) = (b[3], b[0]);
        (b[1], b[2]) = (b[2], b[1]);
        (b[4], b[5]) = (b[5], b[4]);
        (b[6], b[7]) = (b[7], b[6]);
    }

    private static unsafe IntPtr GetVtblSlot(IntPtr obj, int slot) => (*(IntPtr**)obj)[slot];

    internal static unsafe void ReleaseCom(IntPtr obj)
    {
        if (obj == IntPtr.Zero) return;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtblSlot(obj, 2);
        fn(obj);
    }

    internal static unsafe IntPtr QueryInterfaceCom(IntPtr obj, Guid iid)
    {
        if (obj == IntPtr.Zero) return IntPtr.Zero;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtblSlot(obj, 0);
        IntPtr res = IntPtr.Zero;
        int hr = fn(obj, &iid, &res);
        return hr == 0 ? res : IntPtr.Zero;
    }

    private static unsafe IntPtr CreateHString(string value)
    {
        fixed (char* p = value)
        {
            int hr = WindowsCreateString(p, (uint)value.Length, out IntPtr hstr);
            Marshal.ThrowExceptionForHR(hr);
            return hstr;
        }
    }

    private static unsafe string ReadAndFreeHString(IntPtr hstr)
    {
        if (hstr == IntPtr.Zero) return string.Empty;
        try
        {
            char* buf = WindowsGetStringRawBuffer(hstr, out uint len);
            return buf == null || len == 0 ? string.Empty : new string(buf, 0, (int)len);
        }
        finally
        {
            WindowsDeleteString(hstr);
        }
    }

    private static IntPtr GetActivationFactory(string activatableClassId, Guid iid)
    {
        IntPtr hClass = CreateHString(activatableClassId);
        try
        {
            int hr = RoGetActivationFactory(hClass, ref iid, out IntPtr factory);
            Marshal.ThrowExceptionForHR(hr);
            return factory;
        }
        finally
        {
            WindowsDeleteString(hClass);
        }
    }

    private static unsafe IntPtr InvokeOutPtr(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtblSlot(obj, slot);
        IntPtr res = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(obj, &res));
        return res;
    }

    private static unsafe IntPtr InvokeHStringInOutPtr(IntPtr obj, int slot, IntPtr hstr)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)GetVtblSlot(obj, slot);
        IntPtr res = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(obj, hstr, &res));
        return res;
    }

    private static unsafe IntPtr InvokeLongInOutPtr(IntPtr obj, int slot, long arg)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, IntPtr*, int>)GetVtblSlot(obj, slot);
        IntPtr res = IntPtr.Zero;
        if (fn(obj, arg, &res) != 0) return IntPtr.Zero;
        return res;
    }

    private static unsafe IntPtr InvokeUIntInOutPtr(IntPtr obj, int slot, uint arg)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtblSlot(obj, slot);
        IntPtr res = IntPtr.Zero;
        Marshal.ThrowExceptionForHR(fn(obj, arg, &res));
        return res;
    }

    private static unsafe void InvokePutCompleted(IntPtr op, IntPtr handler)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)GetVtblSlot(op, 6);
        Marshal.ThrowExceptionForHR(fn(op, handler));
    }

    private static unsafe byte InvokeGetResultsByte(IntPtr op)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)GetVtblSlot(op, 8);
        byte result = 0;
        Marshal.ThrowExceptionForHR(fn(op, &result));
        return result;
    }

    private static unsafe uint InvokeGetResultsUInt(IntPtr op)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)GetVtblSlot(op, 8);
        uint result = 0;
        Marshal.ThrowExceptionForHR(fn(op, &result));
        return result;
    }

    private static unsafe void InvokeGetResultsVoid(IntPtr action)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(action, 8);
        Marshal.ThrowExceptionForHR(fn(action));
    }

    private static unsafe void CloseAsyncInfo(IntPtr op)
    {
        IntPtr info = QueryInterfaceCom(op, IidIAsyncInfo);
        if (info == IntPtr.Zero) return;
        try
        {
            var closeFn = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtblSlot(info, 10);
            closeFn(info);
        }
        catch { }
        finally
        {
            ReleaseCom(info);
        }
    }

    private static Task AwaitAsyncRaw(IntPtr op, Guid completedHandlerIid)
    {
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        IntPtr handler = ComDelegateBox.Create(completedHandlerIid, (_, statusIntPtr) =>
        {
            tcs.TrySetResult((int)(long)statusIntPtr);
        });

        try
        {
            InvokePutCompleted(op, handler);
            return tcs.Task;
        }
        finally
        {
            ReleaseCom(handler);
        }
    }

    private static async Task<IntPtr> AwaitOpPtrAsync(IntPtr op, Guid handlerIid)
    {
        try
        {
            await AwaitAsyncRaw(op, handlerIid).ConfigureAwait(false);
            return InvokeOutPtr(op, 8);
        }
        finally
        {
            CloseAsyncInfo(op);
            ReleaseCom(op);
        }
    }

    private static async Task<bool> AwaitOpBoolAsync(IntPtr op)
    {
        try
        {
            await AwaitAsyncRaw(op, PiidAsyncBoolCompleted).ConfigureAwait(false);
            return InvokeGetResultsByte(op) != 0;
        }
        finally
        {
            CloseAsyncInfo(op);
            ReleaseCom(op);
        }
    }

    private static async Task<uint> AwaitOpUIntAsync(IntPtr op)
    {
        try
        {
            await AwaitAsyncRaw(op, PiidAsyncUInt32Completed).ConfigureAwait(false);
            return InvokeGetResultsUInt(op);
        }
        finally
        {
            CloseAsyncInfo(op);
            ReleaseCom(op);
        }
    }

    private static async Task AwaitActionAsync(IntPtr action)
    {
        try
        {
            await AwaitAsyncRaw(action, IidAsyncActionCompletedHandler).ConfigureAwait(false);
            InvokeGetResultsVoid(action);
        }
        finally
        {
            CloseAsyncInfo(action);
            ReleaseCom(action);
        }
    }

    public static async Task<SmtcSessionManager?> RequestManagerAsync()
    {
        IntPtr statics = GetActivationFactory(
            "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager",
            IidSmtcManagerStatics);
        try
        {
            IntPtr op = InvokeOutPtr(statics, 6);
            if (op == IntPtr.Zero) return null;

            IntPtr mgr = await AwaitOpPtrAsync(op, PiidAsyncManagerCompleted).ConfigureAwait(false);
            return mgr != IntPtr.Zero ? new SmtcSessionManager(mgr) : null;
        }
        finally
        {
            ReleaseCom(statics);
        }
    }

    public static async Task<(bool Success, string Message)> TryConnectBluetoothAudioAsync(string deviceNameHint)
    {
        try
        {
            IntPtr connStatics = GetActivationFactory(
                "Windows.Media.Audio.AudioPlaybackConnection",
                IidAudioConnectionStatics);
            IntPtr devStatics = IntPtr.Zero;
            IntPtr collection = IntPtr.Zero;
            try
            {
                IntPtr hSelector = InvokeOutPtr(connStatics, 6);
                devStatics = GetActivationFactory(
                    "Windows.Devices.Enumeration.DeviceInformation",
                    IidDeviceInformationStatics);

                IntPtr findOp;
                try
                {
                    findOp = InvokeHStringInOutPtr(devStatics, 10, hSelector);
                }
                finally
                {
                    WindowsDeleteString(hSelector);
                }

                collection = await AwaitOpPtrAsync(findOp, PiidAsyncDeviceInfoCollectionCompleted).ConfigureAwait(false);
                if (collection == IntPtr.Zero)
                {
                    return (false, "No Bluetooth audio sink devices found.");
                }

                var (matchedId, matchedName, firstId, firstName) = FindMatchingDeviceInCollection(collection, deviceNameHint);
                if (firstId == null && matchedId == null)
                {
                    return (false, "No Bluetooth audio sink devices found.");
                }

                string? chosenId = matchedId ?? firstId;
                string chosenName = matchedName ?? firstName ?? "Bluetooth Headset";
                if (string.IsNullOrWhiteSpace(chosenId))
                {
                    return (false, "Matching Bluetooth device not found.");
                }

                IntPtr connection;
                IntPtr hChosenId = CreateHString(chosenId);
                try
                {
                    connection = InvokeHStringInOutPtr(connStatics, 7, hChosenId);
                }
                finally
                {
                    WindowsDeleteString(hChosenId);
                }

                if (connection == IntPtr.Zero)
                {
                    return (false, $"Could not initialize audio connection for {chosenName}.");
                }

                try
                {
                    IntPtr startAction = InvokeOutPtr(connection, 7);
                    if (startAction != IntPtr.Zero)
                    {
                        await AwaitActionAsync(startAction).ConfigureAwait(false);
                    }

                    IntPtr openOp = InvokeOutPtr(connection, 11);
                    IntPtr openRes = IntPtr.Zero;
                    if (openOp != IntPtr.Zero)
                    {
                        var openTask = AwaitOpPtrAsync(openOp, PiidAsyncOpenResultCompleted);
                        var completed = await Task.WhenAny(openTask, Task.Delay(12000)).ConfigureAwait(false);
                        if (completed != openTask)
                        {
                            _ = openTask.ContinueWith(
                                t => { if (t.IsCompletedSuccessfully && t.Result != IntPtr.Zero) ReleaseCom(t.Result); },
                                TaskScheduler.Default);
                            return (false, $"Timed out connecting to {chosenName}. Make sure the headset is powered on.");
                        }
                        openRes = await openTask.ConfigureAwait(false);
                    }

                    if (openRes != IntPtr.Zero)
                    {
                        try
                        {
                            int status = InvokeOutInt32(openRes, 6);
                            if (status == (int)AudioConnectionOpenStatus.Success)
                            {
                                return (true, $"Connected to {chosenName}.");
                            }
                            return (false, $"Could not connect to {chosenName} ({(AudioConnectionOpenStatus)status}). Make sure the headset is powered on.");
                        }
                        finally
                        {
                            ReleaseCom(openRes);
                        }
                    }

                    return (false, $"Could not connect to {chosenName}. Make sure the headset is powered on.");
                }
                finally
                {
                    ReleaseCom(connection);
                }
            }
            finally
            {
                if (collection != IntPtr.Zero) ReleaseCom(collection);
                if (devStatics != IntPtr.Zero) ReleaseCom(devStatics);
                ReleaseCom(connStatics);
            }
        }
        catch (Exception ex)
        {
            return (false, $"Bluetooth connect failed: {ex.Message}");
        }
    }

    private static unsafe (string? MatchedId, string? MatchedName, string? FirstId, string? FirstName)
        FindMatchingDeviceInCollection(IntPtr collection, string deviceNameHint)
    {
        var getSize = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)GetVtblSlot(collection, 7);
        uint count = 0;
        Marshal.ThrowExceptionForHR(getSize(collection, &count));

        var getAt = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtblSlot(collection, 6);
        string? firstId = null, firstName = null;

        for (uint i = 0; i < count; i++)
        {
            IntPtr item = IntPtr.Zero;
            Marshal.ThrowExceptionForHR(getAt(collection, i, &item));
            if (item == IntPtr.Zero) continue;
            try
            {
                string id = ReadAndFreeHString(InvokeOutPtr(item, 6));
                string name = ReadAndFreeHString(InvokeOutPtr(item, 7));

                firstId ??= id;
                firstName ??= name;

                if (!string.IsNullOrWhiteSpace(deviceNameHint)
                    && (name.Contains(deviceNameHint, StringComparison.OrdinalIgnoreCase)
                        || deviceNameHint.Contains(name, StringComparison.OrdinalIgnoreCase)))
                {
                    return (id, name, firstId, firstName);
                }
            }
            finally
            {
                ReleaseCom(item);
            }
        }

        return (null, null, firstId, firstName);
    }

    private static unsafe int InvokeOutInt32(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)GetVtblSlot(obj, slot);
        int val = 0;
        Marshal.ThrowExceptionForHR(fn(obj, &val));
        return val;
    }

    private static unsafe uint InvokeOutUInt32(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)GetVtblSlot(obj, slot);
        uint val = 0;
        Marshal.ThrowExceptionForHR(fn(obj, &val));
        return val;
    }

    private static unsafe ulong InvokeOutUInt64(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong*, int>)GetVtblSlot(obj, slot);
        ulong val = 0;
        Marshal.ThrowExceptionForHR(fn(obj, &val));
        return val;
    }

    private static unsafe long InvokeOutInt64(IntPtr obj, int slot)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long*, int>)GetVtblSlot(obj, slot);
        long val = 0;
        fn(obj, &val);
        return val;
    }

    private static unsafe bool InvokeTryOutPtr(IntPtr obj, int slot, out IntPtr res)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetVtblSlot(obj, slot);
        IntPtr ptr = IntPtr.Zero;
        bool ok = fn(obj, &ptr) == 0 && ptr != IntPtr.Zero;
        res = ptr;
        return ok;
    }

    private static unsafe long InvokeAddEvent(IntPtr obj, int slot, IntPtr handler)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)GetVtblSlot(obj, slot);
        long token = 0;
        return fn(obj, handler, &token) == 0 ? token : 0;
    }

    private static unsafe void InvokeRemoveEvent(IntPtr obj, int slot, long token)
    {
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)GetVtblSlot(obj, slot);
        fn(obj, token);
    }

    internal sealed class SmtcSessionManager : IDisposable
    {
        private IntPtr _ptr;
        private IntPtr _curSessionHandler;
        private long _curSessionToken;
        private IntPtr _sessionsHandler;
        private long _sessionsToken;
        private bool _disposed;

        public event Action? CurrentSessionChanged;
        public event Action? SessionsChanged;

        internal SmtcSessionManager(IntPtr ptr)
        {
            _ptr = ptr;
            HookEvents();
        }

        private void HookEvents()
        {
            _curSessionHandler = ComDelegateBox.Create(PiidMgrCurrentSessionChanged, (_, _) => CurrentSessionChanged?.Invoke());
            _curSessionToken = InvokeAddEvent(_ptr, 8, _curSessionHandler);

            _sessionsHandler = ComDelegateBox.Create(PiidMgrSessionsChanged, (_, _) => SessionsChanged?.Invoke());
            _sessionsToken = InvokeAddEvent(_ptr, 10, _sessionsHandler);
        }

        public SmtcSession? GetCurrentSession()
        {
            if (_disposed || _ptr == IntPtr.Zero) return null;
            return InvokeTryOutPtr(_ptr, 6, out IntPtr s) ? new SmtcSession(s) : null;
        }

        public unsafe IReadOnlyList<SmtcSession> GetSessions()
        {
            if (_disposed || _ptr == IntPtr.Zero) return Array.Empty<SmtcSession>();
            if (!InvokeTryOutPtr(_ptr, 7, out IntPtr vec)) return Array.Empty<SmtcSession>();

            try
            {
                var getSize = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)GetVtblSlot(vec, 7);
                uint count = 0;
                if (getSize(vec, &count) != 0 || count == 0) return Array.Empty<SmtcSession>();

                var getAt = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtblSlot(vec, 6);
                var list = new List<SmtcSession>((int)count);
                for (uint i = 0; i < count; i++)
                {
                    IntPtr s = IntPtr.Zero;
                    if (getAt(vec, i, &s) == 0 && s != IntPtr.Zero)
                    {
                        list.Add(new SmtcSession(s));
                    }
                }
                return list;
            }
            finally
            {
                ReleaseCom(vec);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ptr != IntPtr.Zero)
            {
                if (_curSessionToken != 0)
                {
                    try { InvokeRemoveEvent(_ptr, 9, _curSessionToken); } catch { }
                }
                if (_sessionsToken != 0)
                {
                    try { InvokeRemoveEvent(_ptr, 11, _sessionsToken); } catch { }
                }
                ReleaseCom(_ptr);
                _ptr = IntPtr.Zero;
            }
            if (_curSessionHandler != IntPtr.Zero) { ReleaseCom(_curSessionHandler); _curSessionHandler = IntPtr.Zero; }
            if (_sessionsHandler != IntPtr.Zero) { ReleaseCom(_sessionsHandler); _sessionsHandler = IntPtr.Zero; }
        }
    }

    internal sealed class SmtcSession : IDisposable
    {
        private IntPtr _ptr;
        private string? _appId;
        private IntPtr _timelineHandler;
        private long _timelineToken;
        private IntPtr _playbackHandler;
        private long _playbackToken;
        private IntPtr _mediaPropsHandler;
        private long _mediaPropsToken;
        private bool _eventsHooked;
        private bool _disposed;

        public event Action<SmtcSession>? TimelinePropertiesChanged;
        public event Action<SmtcSession>? PlaybackInfoChanged;
        public event Action<SmtcSession>? MediaPropertiesChanged;

        internal SmtcSession(IntPtr ptr)
        {
            _ptr = ptr;
        }

        public string SourceAppUserModelId
        {
            get
            {
                if (_appId != null) return _appId;
                if (_disposed || _ptr == IntPtr.Zero) return string.Empty;
                _appId = InvokeTryOutPtr(_ptr, 6, out IntPtr hstr) ? ReadAndFreeHString(hstr) : string.Empty;
                return _appId;
            }
        }

        public bool IsSameSession(SmtcSession? other)
        {
            if (other == null || _disposed || other._disposed || _ptr == IntPtr.Zero || other._ptr == IntPtr.Zero)
            {
                return false;
            }
            if (_ptr == other._ptr) return true;
            IntPtr u1 = QueryInterfaceCom(_ptr, IidIUnknown);
            IntPtr u2 = QueryInterfaceCom(other._ptr, IidIUnknown);
            try
            {
                return u1 != IntPtr.Zero && u1 == u2;
            }
            finally
            {
                if (u1 != IntPtr.Zero) ReleaseCom(u1);
                if (u2 != IntPtr.Zero) ReleaseCom(u2);
            }
        }

        public void HookEvents()
        {
            if (_disposed || _ptr == IntPtr.Zero || _eventsHooked) return;
            _eventsHooked = true;

            _timelineHandler = ComDelegateBox.Create(PiidSessionTimelineChanged, (_, _) => TimelinePropertiesChanged?.Invoke(this));
            _timelineToken = InvokeAddEvent(_ptr, 25, _timelineHandler);

            _playbackHandler = ComDelegateBox.Create(PiidSessionPlaybackChanged, (_, _) => PlaybackInfoChanged?.Invoke(this));
            _playbackToken = InvokeAddEvent(_ptr, 27, _playbackHandler);

            _mediaPropsHandler = ComDelegateBox.Create(PiidSessionMediaPropsChanged, (_, _) => MediaPropertiesChanged?.Invoke(this));
            _mediaPropsToken = InvokeAddEvent(_ptr, 29, _mediaPropsHandler);
        }

        public void UnhookEvents()
        {
            if (!_eventsHooked || _ptr == IntPtr.Zero) return;
            _eventsHooked = false;

            if (_timelineToken != 0) { try { InvokeRemoveEvent(_ptr, 26, _timelineToken); } catch { } _timelineToken = 0; }
            if (_playbackToken != 0) { try { InvokeRemoveEvent(_ptr, 28, _playbackToken); } catch { } _playbackToken = 0; }
            if (_mediaPropsToken != 0) { try { InvokeRemoveEvent(_ptr, 30, _mediaPropsToken); } catch { } _mediaPropsToken = 0; }

            if (_timelineHandler != IntPtr.Zero) { ReleaseCom(_timelineHandler); _timelineHandler = IntPtr.Zero; }
            if (_playbackHandler != IntPtr.Zero) { ReleaseCom(_playbackHandler); _playbackHandler = IntPtr.Zero; }
            if (_mediaPropsHandler != IntPtr.Zero) { ReleaseCom(_mediaPropsHandler); _mediaPropsHandler = IntPtr.Zero; }
        }

        public unsafe (SmtcPlaybackStatus PlaybackStatus, double? PlaybackRate) GetPlaybackInfo()
        {
            if (_disposed || _ptr == IntPtr.Zero) return (SmtcPlaybackStatus.Closed, null);
            if (!InvokeTryOutPtr(_ptr, 9, out IntPtr pb)) return (SmtcPlaybackStatus.Closed, null);

            try
            {
                var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)GetVtblSlot(pb, 7);
                int status = 0;
                getStatus(pb, &status);

                double? rate = null;
                if (InvokeTryOutPtr(pb, 10, out IntPtr refPtr))
                {
                    try
                    {
                        IntPtr pv = QueryInterfaceCom(refPtr, IidIPropertyValue);
                        if (pv != IntPtr.Zero)
                        {
                            try
                            {
                                var getDbl = (delegate* unmanaged[Stdcall]<IntPtr, double*, int>)GetVtblSlot(pv, 16);
                                double v = 1.0;
                                if (getDbl(pv, &v) == 0) rate = v;
                            }
                            finally
                            {
                                ReleaseCom(pv);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseCom(refPtr);
                    }
                }

                return ((SmtcPlaybackStatus)status, rate);
            }
            finally
            {
                ReleaseCom(pb);
            }
        }

        public (TimeSpan StartTime, TimeSpan EndTime, TimeSpan Position, DateTimeOffset LastUpdatedTime)? GetTimelineProperties()
        {
            if (_disposed || _ptr == IntPtr.Zero) return null;
            if (!InvokeTryOutPtr(_ptr, 8, out IntPtr tl)) return null;

            try
            {
                long s = InvokeOutInt64(tl, 6);
                long e = InvokeOutInt64(tl, 7);
                long p = InvokeOutInt64(tl, 10);
                long u = InvokeOutInt64(tl, 11);

                DateTimeOffset updated = u > 0 ? DateTimeOffset.FromFileTime(u) : DateTimeOffset.MinValue;
                return (TimeSpan.FromTicks(s), TimeSpan.FromTicks(e), TimeSpan.FromTicks(p), updated);
            }
            finally
            {
                ReleaseCom(tl);
            }
        }

        public async Task<(string Title, string Artist, string Album, byte[]? ThumbnailBytes)?> TryGetMediaPropertiesAsync()
        {
            if (_disposed || _ptr == IntPtr.Zero) return null;
            if (!InvokeTryOutPtr(_ptr, 7, out IntPtr op)) return null;

            IntPtr props = await AwaitOpPtrAsync(op, PiidAsyncMediaPropsCompleted).ConfigureAwait(false);
            if (props == IntPtr.Zero) return null;

            try
            {
                string title = InvokeTryOutPtr(props, 6, out IntPtr hTitle) ? ReadAndFreeHString(hTitle) : string.Empty;
                string artist = InvokeTryOutPtr(props, 9, out IntPtr hArtist) ? ReadAndFreeHString(hArtist) : string.Empty;
                string album = InvokeTryOutPtr(props, 10, out IntPtr hAlbum) ? ReadAndFreeHString(hAlbum) : string.Empty;

                byte[]? thumbBytes = null;
                if (InvokeTryOutPtr(props, 15, out IntPtr thumbRef))
                {
                    try
                    {
                        thumbBytes = await ReadThumbnailBytesAsync(thumbRef).ConfigureAwait(false);
                    }
                    finally
                    {
                        ReleaseCom(thumbRef);
                    }
                }

                return (title, artist, album, thumbBytes);
            }
            finally
            {
                ReleaseCom(props);
            }
        }

        public Task<bool> TryPlayAsync() => InvokeSimpleBoolAsync(10);
        public Task<bool> TryPauseAsync() => InvokeSimpleBoolAsync(11);
        public Task<bool> TrySkipNextAsync() => InvokeSimpleBoolAsync(16);
        public Task<bool> TrySkipPreviousAsync() => InvokeSimpleBoolAsync(17);
        public Task<bool> TryTogglePlayPauseAsync() => InvokeSimpleBoolAsync(20);

        public Task<bool> TryChangePlaybackPositionAsync(long requestedTicks)
        {
            if (_disposed || _ptr == IntPtr.Zero) return Task.FromResult(false);
            IntPtr op = InvokeLongInOutPtr(_ptr, 24, requestedTicks);
            return op == IntPtr.Zero ? Task.FromResult(false) : AwaitOpBoolAsync(op);
        }

        private Task<bool> InvokeSimpleBoolAsync(int slot)
        {
            if (_disposed || _ptr == IntPtr.Zero) return Task.FromResult(false);
            return InvokeTryOutPtr(_ptr, slot, out IntPtr op) ? AwaitOpBoolAsync(op) : Task.FromResult(false);
        }

        private static async Task<byte[]?> ReadThumbnailBytesAsync(IntPtr streamRef)
        {
            if (!InvokeTryOutPtr(streamRef, 6, out IntPtr openOp)) return null;

            IntPtr rasWithCt = await AwaitOpPtrAsync(openOp, PiidAsyncStreamCompleted).ConfigureAwait(false);
            if (rasWithCt == IntPtr.Zero) return null;

            IntPtr ras = IntPtr.Zero;
            IntPtr inputStream = IntPtr.Zero;
            IntPtr drFactory = IntPtr.Zero;
            IntPtr reader = IntPtr.Zero;
            try
            {
                ras = QueryInterfaceCom(rasWithCt, IidRandomAccessStream);
                if (ras == IntPtr.Zero) return null;

                ulong size = InvokeOutUInt64(ras, 6);
                if (size == 0 || size > 10 * 1024 * 1024) return null;

                inputStream = InvokeGetInputStreamAt0(ras);
                if (inputStream == IntPtr.Zero) return null;

                drFactory = GetActivationFactory("Windows.Storage.Streams.DataReader", IidDataReaderFactory);
                reader = InvokeCreateDataReader(drFactory, inputStream);
                if (reader == IntPtr.Zero) return null;

                IntPtr loadOp = InvokeUIntInOutPtr(reader, 29, (uint)size);
                if (loadOp == IntPtr.Zero) return null;

                uint loaded = await AwaitOpUIntAsync(loadOp).ConfigureAwait(false);
                if (loaded == 0) return null;

                byte[] buf = new byte[loaded];
                return InvokeReadBytes(reader, loaded, buf) ? buf : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (reader != IntPtr.Zero) ReleaseCom(reader);
                if (drFactory != IntPtr.Zero) ReleaseCom(drFactory);
                if (inputStream != IntPtr.Zero) ReleaseCom(inputStream);
                if (ras != IntPtr.Zero) ReleaseCom(ras);
                ReleaseCom(rasWithCt);
            }
        }

        private static unsafe IntPtr InvokeGetInputStreamAt0(IntPtr ras)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, ulong, IntPtr*, int>)GetVtblSlot(ras, 8);
            IntPtr inputStream = IntPtr.Zero;
            return fn(ras, 0, &inputStream) == 0 ? inputStream : IntPtr.Zero;
        }

        private static unsafe IntPtr InvokeCreateDataReader(IntPtr factory, IntPtr inputStream)
        {
            var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)GetVtblSlot(factory, 6);
            IntPtr reader = IntPtr.Zero;
            return fn(factory, inputStream, &reader) == 0 ? reader : IntPtr.Zero;
        }

        private static unsafe bool InvokeReadBytes(IntPtr reader, uint loaded, byte[] buf)
        {
            fixed (byte* pBuf = buf)
            {
                var readBytes = (delegate* unmanaged[Stdcall]<IntPtr, uint, byte*, int>)GetVtblSlot(reader, 14);
                return readBytes(reader, loaded, pBuf) == 0;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnhookEvents();
            if (_ptr != IntPtr.Zero)
            {
                ReleaseCom(_ptr);
                _ptr = IntPtr.Zero;
            }
        }
    }

    private struct ComDelegateBlock
    {
        public IntPtr VtblPtr;
        public int RefCount;
        public Guid HandlerIid;
        public IntPtr CallbackHandle;
    }

    private static unsafe class ComDelegateBox
    {
        private static readonly IntPtr* SharedVtbl = AllocateVtbl();

        private static IntPtr* AllocateVtbl()
        {
            IntPtr* vtbl = (IntPtr*)NativeMemory.Alloc(4, (nuint)sizeof(IntPtr));
            vtbl[0] = (IntPtr)(delegate* unmanaged[Stdcall]<ComDelegateBlock*, Guid*, IntPtr*, int>)&QueryInterface;
            vtbl[1] = (IntPtr)(delegate* unmanaged[Stdcall]<ComDelegateBlock*, uint>)&AddRef;
            vtbl[2] = (IntPtr)(delegate* unmanaged[Stdcall]<ComDelegateBlock*, uint>)&Release;
            vtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<ComDelegateBlock*, IntPtr, IntPtr, int>)&Invoke;
            return vtbl;
        }

        public static IntPtr Create(Guid handlerIid, Action<IntPtr, IntPtr> callback)
        {
            var block = (ComDelegateBlock*)NativeMemory.AllocZeroed((nuint)sizeof(ComDelegateBlock));
            block->VtblPtr = (IntPtr)SharedVtbl;
            block->RefCount = 1;
            block->HandlerIid = handlerIid;
            block->CallbackHandle = GCHandle.ToIntPtr(GCHandle.Alloc(callback));
            return (IntPtr)block;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static int QueryInterface(ComDelegateBlock* self, Guid* riid, IntPtr* ppv)
        {
            if (ppv == null) return unchecked((int)0x80004003);
            if (*riid == IidIUnknown || *riid == IidIAgileObject || *riid == self->HandlerIid)
            {
                Interlocked.Increment(ref self->RefCount);
                *ppv = (IntPtr)self;
                return 0;
            }
            *ppv = IntPtr.Zero;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static uint AddRef(ComDelegateBlock* self) =>
            (uint)Interlocked.Increment(ref self->RefCount);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static uint Release(ComDelegateBlock* self)
        {
            int count = Interlocked.Decrement(ref self->RefCount);
            if (count == 0)
            {
                if (self->CallbackHandle != IntPtr.Zero)
                {
                    GCHandle.FromIntPtr(self->CallbackHandle).Free();
                    self->CallbackHandle = IntPtr.Zero;
                }
                NativeMemory.Free(self);
            }
            return (uint)count;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static int Invoke(ComDelegateBlock* self, IntPtr arg1, IntPtr arg2)
        {
            try
            {
                if (self->CallbackHandle != IntPtr.Zero)
                {
                    var cb = (Action<IntPtr, IntPtr>)GCHandle.FromIntPtr(self->CallbackHandle).Target!;
                    cb(arg1, arg2);
                }
            }
            catch { }
            return 0;
        }
    }

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll")]
    private static unsafe extern int WindowsCreateString(char* sourceString, uint length, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll")]
    private static unsafe extern char* WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
