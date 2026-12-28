using System.Runtime.InteropServices;

// Used only for explicitly requested, time-limited, screen-on battery measurements.
// The first notification must say the screen is already on before requesting idle inhibition.
internal sealed class StaticScreen : IDisposable
{
    private const uint Continuous = 0x80000000;
    private const uint DisplayRequired = 2;
    private const uint SystemRequired = 1;
    private const uint SettingChanged = 0x8013;
    private static readonly Guid DisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private readonly Notification _callback;
    private readonly IntPtr _subscription;
    private uint _previous;
    private volatile int _state = -1;
    private volatile bool _interrupted;

    public bool? DisplayOn => _state < 0 ? null : _state == 1 && !_interrupted;

    public StaticScreen()
    {
        _callback = Notify;
        var recipient = new Recipient { Callback = Marshal.GetFunctionPointerForDelegate(_callback) };
        const uint callbackMode = 2;
        if (PowerSettingRegisterNotification(in DisplayState, callbackMode, in recipient, out var handle) != 0) return;
        _subscription = handle;
        for (int attempt = 0; _state < 0 && attempt < 40; attempt++) Thread.Sleep(50);
    }

    private uint Notify(IntPtr context, uint type, IntPtr setting)
    {
        if (type == SettingChanged && setting != IntPtr.Zero && Marshal.PtrToStructure<Guid>(setting) == DisplayState &&
            Marshal.ReadInt32(setting, 16) == sizeof(int))
        {
            int state = Marshal.ReadInt32(setting, 20);
            if (state != 1) _interrupted = true;
            _state = state;
        }
        return 0;
    }

    public bool Hold()
    {
        if (DisplayOn != true) return false;
        if (_previous == 0) _previous = SetThreadExecutionState(Continuous | SystemRequired | DisplayRequired);
        return _previous != 0;
    }

    // The recorder uses a single synchronous thread. The request is also scoped to that thread's lifetime.
    public void Dispose()
    {
        if (_previous != 0) SetThreadExecutionState(_previous | Continuous);
        if (_subscription != IntPtr.Zero) PowerSettingUnregisterNotification(_subscription);
        GC.KeepAlive(_callback);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Recipient { public IntPtr Callback, Context; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint Notification(IntPtr context, uint type, IntPtr setting);
    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(in Guid setting, uint flags, in Recipient recipient, out IntPtr handle);
    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint state);
}
