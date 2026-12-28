using System.Management;

namespace RogxPowerDaemon;

// The user can adjust brightness after the one-time battery transition.
internal sealed class PanelBrightness
{
    private int? _before;
    private int? _applied;
    private bool _handled;
    private long _nextRead;

    public void Update(bool online, bool open, int cap, long now)
    {
        if (!open || cap is < 1 or > 100) return;
        try
        {
            if (online)
            {
                if (_handled && _before.HasValue && _applied.HasValue && Read() == _applied)
                    Set(_before.Value);
                _handled = false;
                _applied = null;
                if (now >= _nextRead)
                {
                    _nextRead = now + 60000;
                    _before = Read();
                }
            }
            else if (!_handled)
            {
                _handled = true;
                int? current = Read();
                if (current > cap)
                {
                    _before ??= current;
                    Set(cap);
                    _applied = cap;
                }
            }
        }
        catch (Exception ex)
        {
            _applied = null;
            Logger.Warn($"Panel brightness: {ex.Message}");
        }
    }

    private static int? Read()
    {
        using var query = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");
        using var list = query.Get();
        foreach (ManagementObject panel in list)
            using (panel) return Convert.ToInt32(panel["CurrentBrightness"]);
        return null;
    }

    private static void Set(int percent)
    {
        using var query = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active=TRUE");
        using var list = query.Get();
        foreach (ManagementObject panel in list)
        {
            using (panel)
            {
                var rc = panel.InvokeMethod("WmiSetBrightness", new object[] { 0u, (byte)percent });
                Logger.Info($"Panel brightness request {percent}% result={rc}");
                return;
            }
        }
    }
}
