using System.Runtime.InteropServices;

namespace RogxPowerDaemon;

internal sealed record SensorSample(double CoreWatts, double PackageWatts, double Cc6,
    double[] CoreCc6, double[] CorePower, double GfxMHz, double Temp, double C0, double C1,
    DateTime SampledUtc)
{
    // ZenMaster sensors.py (0x64), RyzenAdj api.c (0x64020C). PackageWatts is FAST PPT.
    public static SensorSample Parse(float[] table, uint revision)
    {
        if (revision != 0x64020C || table.Length != 0x1028 / 4) return null;
        double[] Read(int offset) => table.Skip(offset / 4).Take(16).Select(x => Math.Round((double)x, 4)).ToArray();
        var power = Read(0xB90);
        var active = Read(0xCD0);
        var light = Read(0xD10);
        var deep = Read(0xD50);
        for (int i = 0; i < 16; i++)
        {
            if (!(power[i] >= 0 && power[i] <= 100 && active[i] >= 0 && light[i] >= 0 &&
                deep[i] >= 0 && deep[i] <= 100.5 && Math.Abs(active[i] + light[i] + deep[i] - 100) <= 1)) return null;
        }
        if (!(table[3] is > 0 and < 300 && table[0x558 / 4] is >= 0 and < 5000 && table[19] is > 0 and < 125)) return null;
        return new(Math.Round(power.Sum(), 3), Math.Round(table[3], 3), Math.Round(deep.Average(), 2), deep, power,
            Math.Round(table[0x558 / 4], 1), Math.Round(table[19], 1), Math.Round(active.Average(), 2),
            Math.Round(light.Average(), 2), DateTime.UtcNow);
    }
}

internal sealed record BatteryMeter(double? Watts, double RemainingWh, double FullWh, double? ChargeWatts, DateTime SampledUtc)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BatteryState
    {
        public byte Online, Present, Charging, Discharging;
        public uint Spare, Full, Remaining;
        public int Rate;
        public uint Time, AlertOne, AlertTwo;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int info, IntPtr input, int length, out BatteryState state, int outputLength);

    public static BatteryMeter Read(bool online)
    {
        if (CallNtPowerInformation(5, IntPtr.Zero, 0, out var state, Marshal.SizeOf<BatteryState>()) != 0 ||
            state.Present == 0 || state.Full is < 1000 or > 150000 || state.Remaining > state.Full ||
            (state.Online != 0) != online) return null;
        double? watts = Math.Abs((double)state.Rate) / 1000;
        if (watts is < 0.01 or > 250) watts = null;
        return new(state.Discharging != 0 ? watts : null, state.Remaining / 1000.0, state.Full / 1000.0,
            state.Charging != 0 ? watts : null, DateTime.UtcNow);
    }
}
