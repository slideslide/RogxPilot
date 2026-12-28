using System.Runtime.InteropServices;

// Read the current mode of the one active built-in panel. A manual override
// belongs to its original GDI source, resolution and orientation only.
internal sealed class InternalDisplay
{
    private const uint ActivePaths = 2;
    private const uint TestOnly = 2;
    private const int EmbeddedDisplayPort = 11;
    private const int Internal = unchecked((int)0x80000000);
    private sealed record Baseline(string Device, int Width, int Height, int Orientation, int Hz);
    private Baseline? _baseline;
    private int? _lastAppliedHz;
    private int? _requestedHz;
    private bool _online;
    private long _nextCheck;
    private bool _externalChange;
    private readonly Action<string> _log;

    public InternalDisplay(Action<string> log) => _log = log;
    public int? Hz { get; private set; }
    public long? SampleMs { get; private set; }
    public string Status { get; private set; } = "pending";

    public void Update(int? request, bool online)
    {
        long now = Environment.TickCount64;
        bool changed = request != _requestedHz || online != _online;
        if (request != _requestedHz) _externalChange = false;
        _online = online;
        _requestedHz = request;
        if (request is null && _baseline is null)
        {
            Hz = null;
            SampleMs = null;
            Status = "inactive";
            return;
        }
        if (!changed && now < _nextCheck) return;
        _nextCheck = now + 10000;
        if (!TryRead(out var device, out var current, out var reason))
        {
            Hz = null;
            SampleMs = null;
            Status = reason;
            return;
        }
        Observe(current);
        if (_baseline is { } saved && (device != saved.Device || current.PelsWidth != saved.Width ||
            current.PelsHeight != saved.Height || current.DisplayOrientation != saved.Orientation ||
            current.DisplayFrequency != _lastAppliedHz))
        {
            ClearOverride();
            _externalChange = true;
        }
        if (_externalChange)
        {
            Status = "changed-externally";
            return;
        }
        bool restore = request is not (60 or 180);
        if (restore && _baseline is null) return;
        int targetHz = restore ? _baseline!.Hz : request!.Value;
        if (current.DisplayFrequency == targetHz)
        {
            if (restore) ClearOverride();
            return;
        }
        if (!TryFindMode(device, current, targetHz, out var target))
        {
            Status = "unsupported";
            return;
        }
        int result = ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, TestOnly, IntPtr.Zero);
        if (result == 0) result = ChangeDisplaySettingsEx(device, ref target, IntPtr.Zero, 0, IntPtr.Zero);
        if (result != 0)
        {
            Status = "rejected";
            _log($"Refresh change to {targetHz} Hz rejected ({result})");
            return;
        }
        _baseline ??= new(device, current.PelsWidth, current.PelsHeight, current.DisplayOrientation, current.DisplayFrequency);
        _lastAppliedHz = targetHz;
        // A successful mode request alone does not establish the actual refresh rate.
        Hz = null;
        SampleMs = null;
        Status = "pending";
        _nextCheck = now + 1200;
        if (TryRead(out string active, out var confirmed, out _) && active == device && confirmed.DisplayFrequency == targetHz)
        {
            Observe(confirmed);
            if (restore) ClearOverride();
        }
    }

    public void Release() => Update(null, false);

    private void Observe(DevMode mode)
    {
        Hz = mode.DisplayFrequency;
        SampleMs = Environment.TickCount64;
        Status = "verified";
    }

    private void ClearOverride()
    {
        _baseline = null;
        _lastAppliedHz = null;
    }

    internal static object Inspect()
    {
        bool ok = TryRead(out string device, out var current, out string reason);
        return new
        {
            ModeBytes = Marshal.SizeOf<DisplayConfigModeInfo>(), PathBytes = Marshal.SizeOf<DisplayConfigPathInfo>(),
            DevModeBytes = Marshal.SizeOf<DevMode>(), SourceBytes = Marshal.SizeOf<SourceName>(),
            Valid = ok, Reason = reason, Width = current.PelsWidth, Height = current.PelsHeight,
            Hz = current.DisplayFrequency, Supports60 = ok && TryFindMode(device, current, 60, out _),
            Supports180 = ok && TryFindMode(device, current, 180, out _)
        };
    }

    private static bool TryRead(out string device, out DevMode current, out string status)
    {
        device = "";
        current = NewDevMode();
        status = "unavailable";
        if (Marshal.SizeOf<DisplayConfigModeInfo>() != 64 || Marshal.SizeOf<DisplayConfigPathInfo>() != 72 ||
            Marshal.SizeOf<DevMode>() != 220 || Marshal.SizeOf<SourceName>() != 84) return false;
        if (GetDisplayConfigBufferSizes(ActivePaths, out uint pathCount, out uint modeCount) != 0 ||
            pathCount is 0 or > 256 || modeCount is 0 or > 1024) return false;
        var paths = new DisplayConfigPathInfo[pathCount];
        var modes = new DisplayConfigModeInfo[modeCount];
        if (QueryDisplayConfig(ActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0) return false;
        status = "topology";
        if (pathCount != 1 || paths[0].Target.TargetAvailable == 0 ||
            paths[0].Target.OutputTechnology is not (Internal or EmbeddedDisplayPort)) return false;
        var source = new SourceName { Header = new DisplayConfigDeviceInfoHeader
            { Type = 1, Size = Marshal.SizeOf<SourceName>(), AdapterId = paths[0].Source.AdapterId, Id = paths[0].Source.Id } };
        status = "unavailable";
        if (DisplayConfigGetDeviceInfo(ref source) != 0 || string.IsNullOrEmpty(source.DeviceName)) return false;
        device = source.DeviceName;
        if (!EnumDisplaySettingsEx(device, uint.MaxValue, ref current, 0) || current.DisplayFrequency is < 20 or > 500) return false;
        status = "verified";
        return true;
    }

    private static bool TryFindMode(string device, DevMode current, int hz, out DevMode mode)
    {
        for (uint index = 0; index < 512; index++)
        {
            var candidate = NewDevMode();
            if (!EnumDisplaySettingsEx(device, index, ref candidate, 0)) break;
            if (candidate.PelsWidth == current.PelsWidth && candidate.PelsHeight == current.PelsHeight &&
                candidate.BitsPerPel == current.BitsPerPel && candidate.DisplayOrientation == current.DisplayOrientation &&
                candidate.DisplayFrequency == hz)
            {
                mode = candidate;
                return true;
            }
        }
        mode = NewDevMode();
        return false;
    }

    private static DevMode NewDevMode() => new() { Size = (short)Marshal.SizeOf<DevMode>() };
    // wingdi.h: 16-byte header followed by a 48-byte union (DISPLAYCONFIG_TARGET_MODE).
    [StructLayout(LayoutKind.Sequential, Size = 64)] private struct DisplayConfigModeInfo { }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
    }
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceName request);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct DevMode { [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName; public short SpecVersion, DriverVersion, Size, DriverExtra; public int Fields; public int PositionX, PositionY, DisplayOrientation, DisplayFixedOutput; public short Color, Duplex, YResolution, TTOption, Collate; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName; public short LogPixels; public int BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency, ICMMethod, ICMIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight; }
    [StructLayout(LayoutKind.Sequential)] struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] struct Rational { public uint Numerator, Denominator; }
    [StructLayout(LayoutKind.Sequential)] struct DisplayConfigPathSource { public Luid AdapterId; public uint Id, ModeInfoIdx, StatusFlags; }
    [StructLayout(LayoutKind.Sequential)] struct DisplayConfigPathTarget { public Luid AdapterId; public uint Id, ModeInfoIdx; public int OutputTechnology; public uint Rotation, Scaling; public Rational RefreshRate; public uint ScanLineOrdering; public int TargetAvailable; public uint StatusFlags; }
    [StructLayout(LayoutKind.Sequential)] struct DisplayConfigPathInfo { public DisplayConfigPathSource Source; public DisplayConfigPathTarget Target; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct DisplayConfigDeviceInfoHeader { public int Type, Size; public Luid AdapterId; public uint Id; }
    [DllImport("user32.dll", SetLastError = true)] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll", SetLastError = true)] static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayConfigPathInfo[] pathArray, ref uint modes, [Out] DisplayConfigModeInfo[] modeArray, IntPtr topology);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool EnumDisplaySettingsEx(string device, uint mode, ref DevMode devMode, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern int ChangeDisplaySettingsEx(string device, ref DevMode devMode, IntPtr window, uint flags, IntPtr param);
}
