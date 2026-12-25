using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AudioSwitch.NativeUi;

/// <summary>
/// Single-threaded Win32 UI message loop, SynchronizationContext, and timer manager
/// replacing WPF Application / Dispatcher with near-zero memory overhead.
/// </summary>
internal static class Win32AppLoop
{
    public const int WmApp = 0x8000;
    public const int WmUiInvoke = WmApp + 1;
    private const int WmTimer = 0x0113;
    private const int WmQuit = 0x0012;
    private const int DpiAwarenessContextPerMonitorAwareV2 = -4;

    private static readonly ConcurrentQueue<Action> _queue = new();
    private static readonly Dictionary<nuint, UiTimer> _timers = new();
    private static nuint _nextTimerId = 100;
    private static IntPtr _dispatchHwnd;
    private static int _uiThreadId;
    private static WndProcDelegate? _dispatchProc;
    private static bool _exitRequested;

    public static UiDispatcher Dispatcher { get; } = new();
    public static IntPtr DispatchHwnd => _dispatchHwnd;

    public static void EnsureDpiAwareness()
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(DpiAwarenessContextPerMonitorAwareV2)); }
        catch
        {
            try { SetProcessDPIAware(); } catch { }
        }
    }

    public static void Initialize()
    {
        if (_dispatchHwnd != IntPtr.Zero) return;

        EnsureDpiAwareness();

        _uiThreadId = GetCurrentThreadId();
        SynchronizationContext.SetSynchronizationContext(new UiSynchronizationContext());

        _dispatchProc = DispatchWndProc;
        string clsName = "AuxHop_UiDispatch_" + Environment.ProcessId;
        var wc = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_dispatchProc),
            hInstance = GetModuleHandleW(null),
            lpszClassName = clsName
        };
        RegisterClassExW(ref wc);

        // Message-only window handles UiDispatcher marshaling and coalesced Win32 timers.
        _dispatchHwnd = CreateWindowExW(
            0, clsName, "AuxHopUiDispatch", 0,
            0, 0, 0, 0,
            new IntPtr(-3), // HWND_MESSAGE
            IntPtr.Zero, wc.hInstance, IntPtr.Zero);
    }

    public static bool CheckAccess() => GetCurrentThreadId() == _uiThreadId;

    public static void BeginInvoke(Action action)
    {
        if (action == null) return;
        _queue.Enqueue(action);
        if (_dispatchHwnd != IntPtr.Zero)
        {
            PostMessageW(_dispatchHwnd, WmUiInvoke, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public static Task InvokeAsync(Func<Task> asyncAction)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(async () =>
        {
            try
            {
                await asyncAction();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public static Task InvokeAsync(Action action)
    {
        if (CheckAccess())
        {
            try
            {
                action();
                return Task.CompletedTask;
            }
            catch (Exception ex)
            {
                return Task.FromException(ex);
            }
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public static int Run()
    {
        Initialize();
        DrainQueue();

        while (!_exitRequested && GetMessageW(out Msg msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        return 0;
    }

    public static void Shutdown(int exitCode = 0)
    {
        _exitRequested = true;
        foreach (var timer in _timers.Values.ToArray())
        {
            timer.Stop();
        }
        PostQuitMessage(exitCode);
    }

    public static double GetDpiScale(IntPtr hwnd)
    {
        try
        {
            if (hwnd != IntPtr.Zero)
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi >= 96) return dpi / 96.0;
            }
        }
        catch { }

        IntPtr dc = GetDC(IntPtr.Zero);
        try
        {
            int dpiX = GetDeviceCaps(dc, 88); // LOGPIXELSX
            return dpiX >= 96 ? dpiX / 96.0 : 1.0;
        }
        finally
        {
            if (dc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, dc);
        }
    }

    internal static nuint RegisterTimer(UiTimer timer, uint intervalMs)
    {
        nuint id = ++_nextTimerId;
        _timers[id] = timer;
        if (_dispatchHwnd != IntPtr.Zero)
        {
            SetTimer(_dispatchHwnd, id, Math.Max(10u, intervalMs), IntPtr.Zero);
        }
        return id;
    }

    internal static void UnregisterTimer(nuint id)
    {
        if (id == 0) return;
        _timers.Remove(id);
        if (_dispatchHwnd != IntPtr.Zero)
        {
            KillTimer(_dispatchHwnd, id);
        }
    }

    private static IntPtr DispatchWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmUiInvoke)
        {
            DrainQueue();
            return IntPtr.Zero;
        }

        if (msg == WmTimer)
        {
            nuint timerId = unchecked((nuint)(long)wParam);
            if (_timers.TryGetValue(timerId, out var timer))
            {
                timer.Fire();
            }
            return IntPtr.Zero;
        }

        if (msg == WmQuit)
        {
            _exitRequested = true;
            return IntPtr.Zero;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void DrainQueue()
    {
        while (_queue.TryDequeue(out var work))
        {
            try { work(); } catch { }
        }
    }

    internal sealed class UiDispatcher
    {
        public bool CheckAccess() => Win32AppLoop.CheckAccess();
        public void BeginInvoke(Action action) => Win32AppLoop.BeginInvoke(action);
        public Task InvokeAsync(Func<Task> asyncAction) => Win32AppLoop.InvokeAsync(asyncAction);
        public Task InvokeAsync(Action action) => Win32AppLoop.InvokeAsync(action);
    }

    private sealed class UiSynchronizationContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => BeginInvoke(() => d(state));

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (CheckAccess())
            {
                d(state);
                return;
            }
            using var mre = new ManualResetEventSlim(false);
            Exception? captured = null;
            BeginInvoke(() =>
            {
                try { d(state); }
                catch (Exception ex) { captured = ex; }
                finally { mre.Set(); }
            });
            mre.Wait();
            if (captured != null) throw captured;
        }
    }

    public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PointNative
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Msg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public PointNative pt;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(IntPtr hWnd, nuint nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool KillTimer(IntPtr hWnd, nuint uIDEvent);
}

internal sealed class WndProcInstanceMap
{
    private readonly Dictionary<IntPtr, object> _map = new();
    public void Register(IntPtr hwnd, object instance) => _map[hwnd] = instance;
    public void Unregister(IntPtr hwnd) => _map.Remove(hwnd);
    public bool TryGet<T>(IntPtr hwnd, out T? instance) where T : class
    {
        if (_map.TryGetValue(hwnd, out var raw) && raw is T typed)
        {
            instance = typed;
            return true;
        }
        instance = null;
        return false;
    }
}

internal sealed class UiTimer : IDisposable
{
    private nuint _timerId;
    private TimeSpan _interval = TimeSpan.FromMilliseconds(100);
    private bool _running;

    public int IntervalMs
    {
        get => (int)Math.Round(_interval.TotalMilliseconds);
        set => Interval = TimeSpan.FromMilliseconds(value);
    }

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            _interval = value;
            if (_running)
            {
                Stop();
                Start();
            }
        }
    }

    public bool IsEnabled => _running;

    public event EventHandler? Tick;

    public void Start()
    {
        if (_running) return;
        _running = true;
        uint ms = (uint)Math.Clamp((long)Math.Round(_interval.TotalMilliseconds), 10, int.MaxValue);
        _timerId = Win32AppLoop.RegisterTimer(this, ms);
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        if (_timerId != 0)
        {
            Win32AppLoop.UnregisterTimer(_timerId);
            _timerId = 0;
        }
    }

    internal void Fire()
    {
        if (!_running) return;
        Tick?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Stop();
}
