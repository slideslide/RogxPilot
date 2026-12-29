using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.Win32.SafeHandles;

namespace RogxPowerDaemon;

public static class AtkAcpi
{
    private const string DevicePath = @"\\.\ATKACPI";
    private const uint IOCTL_ATK = 0x0022240C;
    private const uint DSTS = 0x53545344;
    private const uint DEVS = 0x53564544;

    public const uint IdPerfMode = 0x00120075;
    public const uint IdChargerMode = 0x0012006C;
    public const uint IdBatteryLimit = 0x00120057;
    public const uint IdPptSpl = 0x001200A3;
    public const uint IdPptSppt = 0x001200A0;
    public const uint IdPptFppt = 0x001200C1;
    public const uint IdCpuFanRpm = 0x00110013;
    public const uint IdGpuFanRpm = 0x00110014;
    public const uint IdCpuTemp = 0x00120094;
    public const uint IdTabletMode = 0x00060077;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[] lpInBuffer, uint nInBufferSize,
        byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    public static int? Dsts(uint deviceId)
    {
        try
        {
            using var handle = CreateFile(DevicePath, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            byte[] inBuf = new byte[16];
            byte[] outBuf = new byte[16];
            BitConverter.GetBytes(DSTS).CopyTo(inBuf, 0);
            BitConverter.GetBytes(8u).CopyTo(inBuf, 4);
            BitConverter.GetBytes(deviceId).CopyTo(inBuf, 8);
            if (!DeviceIoControl(handle, IOCTL_ATK, inBuf, 16, outBuf, 16, out _, IntPtr.Zero))
                return null;
            return BitConverter.ToInt32(outBuf, 0);
        }
        catch
        {
            return null;
        }
    }

    public static int? DstsVal(uint deviceId)
    {
        int? raw = Dsts(deviceId);
        if (raw == null || (raw.Value & 0x10000) == 0) return null;
        return raw.Value & 0xFFFF;
    }

    public static int Devs(uint deviceId, uint value)
    {
        try
        {
            using var handle = CreateFile(DevicePath, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid) return -Marshal.GetLastWin32Error();
            byte[] inBuf = new byte[16];
            byte[] outBuf = new byte[16];
            BitConverter.GetBytes(DEVS).CopyTo(inBuf, 0);
            BitConverter.GetBytes(8u).CopyTo(inBuf, 4);
            BitConverter.GetBytes(deviceId).CopyTo(inBuf, 8);
            BitConverter.GetBytes(value).CopyTo(inBuf, 12);
            if (!DeviceIoControl(handle, IOCTL_ATK, inBuf, 16, outBuf, 16, out _, IntPtr.Zero))
                return -Marshal.GetLastWin32Error();
            return BitConverter.ToInt32(outBuf, 0);
        }
        catch (Exception ex)
        {
            Logger.Warn($"ATKACPI DEVS 0x{deviceId:X8}={value} error: {ex.Message}");
            return -1;
        }
    }
}

public sealed partial class SmuController : IDisposable
{
    private readonly object _lock = new();
    private readonly string _libDir;
    private object _cpu;
    private object _smu;
    private MethodInfo _sendMp1;
    private MethodInfo _refreshPt;
    private object _pt;
    private PropertyInfo _tableProp;
    private long? _lastInitMs;
    private bool _resolving;
    internal string AdapterVersion { get; private set; }

    private Assembly ResolveDependency(AssemblyLoadContext context, AssemblyName name)
    {
        string candidate = Path.Combine(_libDir, name.Name + ".dll");
        return File.Exists(candidate) ? context.LoadFromAssemblyPath(candidate) : null;
    }

    public SmuController(string libDir)
    {
        _libDir = libDir;
    }

    private bool EnsureInit()
    {
        if (_cpu != null) return true;
        long now = Environment.TickCount64;
        if (_lastInitMs.HasValue && now - _lastInitMs.Value < 30000) return false;
        _lastInitMs = now;
        try
        {
            string zPath = Path.Combine(_libDir, "ZenStates-Core.dll");
            if (!File.Exists(zPath))
            {
                Logger.Warn($"ZenStates-Core.dll not found at {zPath}");
                return false;
            }
            if (!_resolving)
            {
                AssemblyLoadContext.Default.Resolving += ResolveDependency;
                _resolving = true;
            }
            var prevDir = Environment.CurrentDirectory;
            Environment.CurrentDirectory = _libDir;
            try
            {
                var zasm = AssemblyLoadContext.Default.LoadFromAssemblyPath(zPath);
                var cpuType = zasm.GetType("ZenStates.Core.Cpu");
                var settingsType = zasm.GetType("ZenStates.Core.CpuInitSettings");
                _cpu = Activator.CreateInstance(cpuType!, new object[] { Activator.CreateInstance(settingsType!) });
                _smu = cpuType!.GetField("smu")!.GetValue(_cpu);
                _sendMp1 = _smu!.GetType().GetMethod("SendMp1Command", new[] { typeof(uint), typeof(uint[]).MakeByRefType() });
                _refreshPt = cpuType.GetMethod("RefreshPowerTable");
                _pt = cpuType.GetField("powerTable")!.GetValue(_cpu);
                _tableProp = _pt!.GetType().GetProperty("Table");
                if (_sendMp1 == null || _refreshPt == null || _tableProp == null) throw new MissingMemberException("ZenStates adapter");
                AdapterVersion = zasm.GetName().Version?.ToString();
                Logger.Info("SMU initialized via ZenStates-Core + PawnIO");
                return true;
            }
            finally
            {
                Environment.CurrentDirectory = prevDir;
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"SMU init failed: {ex.InnerException?.ToString() ?? ex.ToString()}");
            DisposeInternal();
            return false;
        }
    }

    public bool SetCoAll(int offset, out string statusText)
    {
        int clamped = Math.Clamp(offset, -40, 0);
        lock (_lock)
        {
            if (!EnsureInit())
            {
                statusText = "SMU_UNAVAILABLE";
                return false;
            }
            try
            {
                uint encoded = clamped < 0 ? (uint)(0x100000 - (uint)(-clamped)) : (uint)clamped;
                uint[] args = new uint[] { encoded, 0, 0, 0, 0, 0 };
                object[] inv = new object[] { 0x4Cu, args };
                var st = _sendMp1.Invoke(_smu, inv);
                statusText = st?.ToString() ?? "NULL";
                bool ok = statusText == "OK";
                if (!ok) Logger.Warn($"MP1 0x4C CO={clamped} returned {statusText}");
                return ok;
            }
            catch (Exception ex)
            {
                statusText = ex.Message;
                Logger.Error($"MP1 0x4C CO={clamped} exception: {ex.Message}");
                return false;
            }
        }
    }

    private void SetCore(int core, int offset)
    {
        if (core is < 0 or >= 16 || offset is < -35 or > 0)
            throw new ArgumentOutOfRangeException();
        // Strix Halo, two fully populated CCDs. ZenStates uses the MP1
        // single-core command with a CCD/core mask and signed low 16 bits.
        var type = _cpu.GetType();
        var method = type.GetMethod("SetPsmMarginSingleCore", new[] { typeof(uint), typeof(uint), typeof(uint), typeof(int) });
        var args = new object[] { (uint)(core % 8), (uint)(core / 8), 0u, offset };
        if (method?.Invoke(_cpu, args) is not true)
            throw new InvalidOperationException($"Core {core} rejected CO {offset}");
    }

    internal static bool SupportedProcessor => System.Runtime.Intrinsics.X86.X86Base.IsSupported &&
        System.Runtime.Intrinsics.X86.X86Base.CpuId(1, 0).Eax == 0xB70F00 && Environment.ProcessorCount == 32;

    public bool SetOpenOffsets(int[] offsets, out string status)
    {
        lock (_lock)
        {
            status = "SMU_UNAVAILABLE";
            if (!EnsureInit()) return false;
            if (!SupportedProcessor || offsets.Length != 16 || offsets.Any(x => x is < -35 or > 0))
            {
                status = "UNSUPPORTED_PROFILE";
                return false;
            }
            try
            {
                for (int i = 0; i < offsets.Length; i++) SetCore(i, offsets[i]);
                status = "MP1_ACCEPTED_16_NO_READBACK";
                return true;
            }
            catch (Exception ex)
            {
                status = ex.GetBaseException().Message;
                Logger.Warn($"Per-core CO rejected: {status}");
                return false;
            }
        }
    }

    public (int Slow, int Fast)? ReadLimits()
    {
        lock (_lock)
        {
            if (!EnsureInit()) return null;
            try
            {
                if (_refreshPt.Invoke(_cpu, null)?.ToString() != "OK") return null;
                var table = (float[])_tableProp.GetValue(_pt);
                if (_smu.GetType().GetProperty("TableVersion")?.GetValue(_smu) is not uint revision ||
                    !SensorSample.Supported(table, revision) || table[4] is not (>= 1 and <= 300) ||
                    table[2] is not (>= 1 and <= 300)) return null;
                return ((int)Math.Round(table[4]), (int)Math.Round(table[2]));
            }
            catch (Exception ex)
            {
                Logger.Warn($"PPT read failed: {ex.Message}");
                return null;
            }
        }
    }

    // GZ302EA on battery mirrors FAST into STAPM. Use the measured slow/fast
    // controls and retain the firmware's observed battery ceilings.
    public bool LimitBattery(int slow, int fast)
    {
        lock (_lock)
        {
            if (!EnsureInit() || slow is < 10 or > 27 || fast < slow || fast > 31) return false;
            bool Send(uint message, int watts)
            {
                if (PowerNative.GetBatteryInfo().Online != false) return false;
                uint[] args = { (uint)(watts * 1000), 0, 0, 0, 0, 0 };
                return _sendMp1.Invoke(_smu, new object[] { message, args })?.ToString() == "OK";
            }
            try
            {
                var current = ReadLimits();
                if (!current.HasValue || current.Value.Slow < 10 || current.Value.Fast < 10) return false;
                if (current.Value.Fast < fast && !Send(0x15, fast)) return false;
                if (current.Value.Slow != slow && !Send(0x16, slow)) return false;
                if (current.Value.Fast > fast && !Send(0x15, fast)) return false;
                Thread.Sleep(250);
                return ReadLimits() == (slow, fast);
            }
            catch (Exception ex)
            {
                Logger.Warn($"PPT update failed: {ex.Message}");
                return false;
            }
        }
    }

    internal SensorSample Sensors { get; private set; }

    public string ReadTelemetrySummary()
    {
        lock (_lock)
        {
            Sensors = null;
            if (!EnsureInit()) return "SMU_UNAVAILABLE";
            try
            {
                var status = _refreshPt.Invoke(_cpu, null);
                if (status?.ToString() != "OK") return "TABLE_UNAVAILABLE";
                var t = (float[])_tableProp.GetValue(_pt);
                if (_smu.GetType().GetProperty("TableVersion")?.GetValue(_smu) is not uint revision)
                    return "TABLE_VERSION_UNKNOWN";
                Sensors = SensorSample.Parse(t, revision);
                if (Sensors == null) return $"TABLE_UNSUPPORTED {revision:X} {t?.Length * sizeof(float)}B";
                string Number(float value, int max = 300) => value >= 0 && value <= max ? value.ToString("F1") : "?";
                return $"STAPM {Number(t[1])}/{Number(t[0])}W FAST {Sensors.PackageWatts:F1}/{Sensors.FastLimitW:F0}W " +
                    $"SLOW {Number(t[5])}/{Sensors.SlowLimitW:F0}W Tctl {Sensors.Temp:F1}/{Number(t[18], 125)}C GFX {Sensors.GfxTempC:F1}C";
            }
            catch (Exception ex)
            {
                return "ERR:" + ex.Message;
            }
        }
    }

    private void DisposeInternal()
    {
        if (_cpu is IDisposable d)
        {
            try { d.Dispose(); } catch { }
        }
        AdapterVersion = null;
        _cpu = _pt = _smu = null;
        _sendMp1 = _refreshPt = null;
        _tableProp = null;
        if (_resolving) AssemblyLoadContext.Default.Resolving -= ResolveDependency;
        _resolving = false;
    }

    public void Dispose()
    {
        lock (_lock) DisposeInternal();
    }
}

public static class PowerNative
{
    private static readonly Guid SubButtons = new("4f971e89-eebd-4455-a8de-9e59040e7347");
    private static readonly Guid SettingLidAction = new("5ca83367-6e45-459f-a27b-476b1d01c936");
    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid SettingBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid SettingEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    private static readonly Guid SubSleep = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid SettingStandbyIdle = new("29f6c1db-86da-48c5-9fdb-f2b67b1f44da");

    private static readonly Guid BalancedScheme = new(DaemonConfig.DefaultBalancedSchemeGuid);
    private static readonly HashSet<Guid> MissingSchemesWarned = new();

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerWriteDCValueIndex(
        IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveOverlayScheme(ref Guid overlaySchemeGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetSuspendState(
        [MarshalAs(UnmanagedType.Bool)] bool hibernate,
        [MarshalAs(UnmanagedType.Bool)] bool forceCritical,
        [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle, bool disableAllPrivileges, ref TOKEN_PRIVILEGES newState,
        uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    private static bool EnableShutdownPrivilege()
    {
        const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        const uint TOKEN_QUERY = 0x0008;
        const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
            return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out LUID luid))
                return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    public static bool SuspendS0()
    {
        bool priv = EnableShutdownPrivilege();
        bool ok = SetSuspendState(false, false, false);
        if (!ok)
            Logger.Error($"SetSuspendState failed: err={Marshal.GetLastWin32Error()} (SeShutdownPrivilege={priv})");
        return ok;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemPowerStatus(out SystemPowerStatus sps);

    [StructLayout(LayoutKind.Sequential)]
    public struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    private static Guid? TryGetActiveScheme()
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
                return Marshal.PtrToStructure<Guid>(ptr);
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero) LocalFree(ptr);
        }
        return null;
    }

    public static bool ApplyProfile(ScenarioProfile p, bool isBattery, bool tierOnly)
    {
        Guid scheme = BalancedScheme;
        if (!string.IsNullOrWhiteSpace(p.PowerSchemeGuid))
        {
            if (!Guid.TryParse(p.PowerSchemeGuid, out scheme))
            {
                Logger.Warn($"Invalid PowerSchemeGuid: {p.PowerSchemeGuid}");
                return false;
            }
        }

        uint res = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        if (res == 2 && scheme != BalancedScheme)
        {
            if (MissingSchemesWarned.Add(scheme))
                Logger.Warn($"Power scheme {scheme} not found on this machine; falling back to Balanced.");
            scheme = BalancedScheme;
            res = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        }
        if (res == 2)
        {
            var current = TryGetActiveScheme();
            if (current.HasValue)
            {
                scheme = current.Value;
                res = 0;
            }
        }
        if (res != 0) Logger.Warn($"PowerSetActiveScheme({scheme}) failed: {res}");

        bool ok = true;
        void Write(Guid sub, Guid setting, int value)
        {
            uint rc = isBattery
                ? PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value)
                : PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, (uint)value);
            if (rc == 0) return;
            ok = false;
            Logger.Warn($"Power write {setting} failed: {rc}");
        }
        if (!tierOnly)
        {
            Write(SubButtons, SettingLidAction, Math.Clamp(p.LidAction, 0, 3));
            Write(SubProcessor, SettingBoostMode, Math.Clamp(p.BoostMode, 0, 6));
            Write(SubSleep, SettingStandbyIdle, Math.Max(0, p.StandbyIdleSec));
        }
        Write(SubProcessor, SettingEpp, Math.Clamp(p.Epp, 0, 100));

        if (!tierOnly && Guid.TryParse(p.OverlayGuid, out Guid overlay))
        {
            uint ores = PowerSetActiveOverlayScheme(ref overlay);
            if (ores != 0) Logger.Warn($"PowerSetActiveOverlayScheme({overlay}) failed: {ores}");
            ok &= ores == 0;
        }
        return ok && res == 0;
    }

    public static (bool? Online, int Percent) GetBatteryInfo() =>
        GetSystemPowerStatus(out var status) ? BatteryInfo(status) : (null, -1);

    internal static (bool? Online, int Percent) BatteryInfo(SystemPowerStatus status) =>
        (status.ACLineStatus switch { 0 => false, 1 => true, _ => null },
            status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : -1);
}

public static class WifiNative
{
    private const uint WLAN_INTF_OPCODE_CURRENT_CONNECTION = 7;
    private const uint WLAN_INTERFACE_STATE_CONNECTED = 1;

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(
        IntPtr clientHandle, ref Guid interfaceGuid, uint opCode, IntPtr reserved,
        out uint dataSize, out IntPtr data, out uint opcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Description;
        public uint State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid
    {
        public uint SsidLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Ssid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionAttributes
    {
        public uint IsState;
        public uint ConnectionMode;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;
        public Dot11Ssid Dot11Ssid;
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    public static string[] GetConnectedSsids()
    {
        IntPtr handle = IntPtr.Zero;
        IntPtr listPtr = IntPtr.Zero;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<string>();
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out handle) != 0)
                return Array.Empty<string>();
            if (WlanEnumInterfaces(handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                return Array.Empty<string>();
            int count = Marshal.ReadInt32(listPtr, 0);
            int infoSize = Marshal.SizeOf<WlanInterfaceInfo>();
            IntPtr cur = IntPtr.Add(listPtr, 8);
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WlanInterfaceInfo>(cur);
                cur = IntPtr.Add(cur, infoSize);
                if (info.State != WLAN_INTERFACE_STATE_CONNECTED) continue;
                IntPtr attrPtr = IntPtr.Zero;
                try
                {
                    Guid g = info.InterfaceGuid;
                    if (WlanQueryInterface(handle, ref g, WLAN_INTF_OPCODE_CURRENT_CONNECTION, IntPtr.Zero, out _, out attrPtr, out _) == 0 && attrPtr != IntPtr.Zero)
                    {
                        var attr = Marshal.PtrToStructure<WlanConnectionAttributes>(attrPtr);
                        if (attr.Dot11Ssid.SsidLength is 0 or > 32) continue;
                        string ssid;
                        try { ssid = StrictUtf8.GetString(attr.Dot11Ssid.Ssid, 0, (int)attr.Dot11Ssid.SsidLength); }
                        catch (System.Text.DecoderFallbackException) { continue; }
                        if (DaemonConfig.IsValidSsid(ssid) && seen.Add(ssid))
                            results.Add(ssid);
                    }
                }
                finally
                {
                    if (attrPtr != IntPtr.Zero) WlanFreeMemory(attrPtr);
                }
            }
            return results.ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
        finally
        {
            if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
            if (handle != IntPtr.Zero) WlanCloseHandle(handle, IntPtr.Zero);
        }
    }

    public static string GetConnectedSsid() => GetConnectedSsids().FirstOrDefault() ?? "";

    public static bool HasWiredEthernet()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (IsPhysicalEthernet(nic.NetworkInterfaceType, nic.Name, nic.Description))
                    return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool IsPhysicalEthernet(NetworkInterfaceType type, string? name, string? description)
    {
        if (type is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.Ethernet3Megabit))
            return false;
        string combined = $"{name} {description}";
        string[] virtualTokens =
        {
            "virtual", "hyper-v", "vethernet", "wsl", "vmware", "virtualbox", "vbox",
            "vpn", "wintun", "wireguard", "tailscale", "zerotier", "tap-", "tap ", "tun ",
            "bluetooth", "loopback", "npcap", "miniport", "pseudo", "teredo", "isatap",
            "cisco anyconnect", "openconnect", "sing-box", "clash", "mihomo", "hamachi"
        };
        foreach (string token in virtualTokens)
            if (combined.Contains(token, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }
}
