using System.Text.Json;

namespace RogxPowerDaemon;

public sealed class DaemonStateSnapshot
{
    public string Version { get; set; } = "3.0";
    public object Options { get; set; }
    public object Diagnostics { get; set; }
    public object History { get; set; }
    public double? MinutesLeft { get; set; }
    public string Decision { get; set; }
    public string Category { get; set; }
    public string AppId { get; set; }
    public string InputKind { get; set; }
    public long? IdleMs { get; set; }
    public int PollMs { get; set; }
    public string WakeSource { get; set; }
    public object Sensors { get; set; }
    public object Energy { get; set; }
    public double? VideoBusyPercent { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string OwnerMode { get; set; } = "DaemonOwned";
    public bool LidOpen { get; set; } = true;
    public string PowerSource { get; set; } = "AC";
    public int ChargerModeRaw { get; set; } = 0;
    public int BatteryPercent { get; set; } = -1;
    public string WifiSsid { get; set; } = "";
    public bool IsHomeWifi { get; set; } = true;
    public double? AwaySeconds { get; set; }
    public double? AcIdleSeconds { get; set; }
    public int AcActiveThreads { get; set; }
    public int AcTotalThreads { get; set; }
    public string ActiveScenario { get; set; } = "";
    public string ActiveScenarioLabel { get; set; } = "";
    public int? AppliedCo { get; set; }
    public string AppliedCoStatus { get; set; } = "";
    public int AppliedPerfMode { get; set; }
    public string AppliedPpt { get; set; } = "";
    public string LoadTier { get; set; }
    public double? CpuBusyPercent { get; set; }
    public double? GpuBusyPercent { get; set; }
    public double? ComputeBusyPercent { get; set; }
    public string BatteryPptTarget { get; set; }
    public int TargetEpp { get; set; }
    public bool ProfileAccepted { get; set; }
    public bool LidKnown { get; set; }
    public int[] AppliedCoreOffsets { get; set; }
    public int? CpuTempC { get; set; }
    public int? CpuFanRpm100 { get; set; }
    public int? GpuFanRpm100 { get; set; }
    public int? TabletMode { get; set; }
    public string Telemetry { get; set; } = "";
    public Dictionary<string, string> AcServices { get; set; } = new();
    public string LastAction { get; set; } = "";
}

public sealed class DaemonEngine : IDisposable
{
    private readonly string _baseDir;
    private readonly string _configPath;
    private readonly string _statePath;
    private readonly DaemonConfig _cfg;
    private readonly SmuController _smu;
    private readonly ArmouryCrateManager _ac = new();
    private readonly object _lock = new();
    private readonly AutoResetEvent _wakeSignal = new(false);
    private volatile string _wakeReason = "start";
    private string _wakeSource;
    private int _pollMs = 2000;
    private long? _quietSince;
    private readonly ActivityBridge _activity = new();
    private ActivitySignal _foreground;
    private long _burstUntil, _nextBurst;
    private LoadTier _targetTier;
    private readonly PilotControl _control;
    private readonly CoreProfile _cores;
    private int? _preferredCcd;
    private readonly LiveFrames _frames;
    private PowerSample _sample;
    private readonly Endurance _endurance = new();
    private EnduranceResult _forecast;
    private long _guardUntil;
    private string _meterSource;
    private readonly Efficiency _efficiency;
    private EfficiencyResult _frameDecision;
    private long _frameHoldUntil;
    private LoadTier _frameHold;
    private string _frameApp = "";
    private PilotOptions _options = new();
    private long _nextActivity;
    private readonly Queue<BatteryMeter> _history = new();
    private string _decision;

    private void Signal(string reason)
    {
        if (_cts.IsCancellationRequested) return;
        _wakeReason = reason;
        _wakeSignal.Set();
    }
    private readonly CancellationTokenSource _cts = new();
    private Thread _worker;

    private volatile bool _lidOpen = true;
    private volatile bool _lidKnown = false;
    private volatile bool _forceReapply = true;
    private volatile bool _pendingResumeReapply = false;
    private DateTime _lastResumeUtc = DateTime.MinValue;
    private DateTime _lastSleepTriggerUtc = DateTime.MinValue;
    private DateTime? _awaySinceUtc = null;
    private DateTime? _acIdleSinceUtc = null;
    private bool _acYielded = false;
    private bool _dryRunLogged = false;
    private string _lastScenario = "";
    private readonly BatteryPolicy _battery = new();
    private readonly PanelBrightness _panel = new();
    private LoadSampler _sampler;
    private double? _cpuBusy, _gpuBusy;
    private (int Slow, int Fast)? _batteryTarget;
    private long _verifyAt;
    private int _retries;
    private int[] _coreOffsets;
    private volatile bool _blocked;
    private readonly string _blockFile;
    private System.Diagnostics.Eventing.Reader.EventLogWatcher _whea;
    private (LoadTier Tier, int Epp) _lastTier;
    private bool _accepted;
    private long _nextRetry;
    private int _lastAppliedCo = int.MinValue;
    private string _lastCoStatus = "";
    private string _lastAction = "Starting";
    private int? _lastBatteryLimitSet = null;
    private DateTime _lastTelemetryUtc = DateTime.MinValue;
    private string _lastTelemetry = "";
    private BatteryMeter _energy;
    private int _consecutiveAcActiveTicks = 0;

    public DaemonEngine(string baseDir)
    {
        _baseDir = baseDir;
        _control = new PilotControl(Path.Combine(baseDir, "PilotData"));
        _cores = CoreProfile.Load(Path.Combine(baseDir, "PilotData", "cores.json"));
        _efficiency = new Efficiency(Path.Combine(baseDir, "PilotData"));
        _frames = new LiveFrames(baseDir);
        _control.MarkTask = command =>
        {
            lock (_lock)
            {
                var meter = BatteryMeter.Read(false);
                var live = meter == null || _sample == null ? null : _sample with
                {
                    NowMs = Environment.TickCount64, RemainingWh = meter.RemainingWh
                };
                _efficiency.Mark(command, live, _targetTier, _options.Learn && _accepted);
            }
        };
        _configPath = Path.Combine(baseDir, "config.json");
        _statePath = Path.Combine(baseDir, "state.json");
        _blockFile = Path.Combine(baseDir, "per-core.disabled");
        _blocked = File.Exists(_blockFile);
        _cfg = DaemonConfig.LoadOrCreate(_configPath);
        _smu = new SmuController(baseDir);
    }

    public DaemonConfig Config => _cfg;

    public void Start()
    {
        if (!_blocked && _cfg.EnableCo && _cfg.OpenCoreOffsets?.Length > 0)
        {
            try
            {
                var query = new System.Diagnostics.Eventing.Reader.EventLogQuery("System",
                    System.Diagnostics.Eventing.Reader.PathType.LogName,
                    "*[System[Provider[@Name='Microsoft-Windows-WHEA-Logger'] and (EventID=18 or EventID=19)]]");
                var boot = new System.Diagnostics.Eventing.Reader.EventLogQuery("System",
                    System.Diagnostics.Eventing.Reader.PathType.LogName,
                    "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41]]") { ReverseDirection = true };
                using var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(boot);
                using var lastCrash = reader.ReadEvent();
                if (lastCrash?.TimeCreated?.ToUniversalTime() >= File.GetLastWriteTimeUtc(_configPath))
                    BlockPerCore("Unexpected power loss after profile installation");
                _whea = new System.Diagnostics.Eventing.Reader.EventLogWatcher(query);
                _whea.EventRecordWritten += (_, e) =>
                {
                    using var record = e.EventRecord;
                    BlockPerCore(record == null ? "WHEA watcher error" : $"WHEA event {record.Id}");
                    _forceReapply = true;
                    _wakeSignal.Set();
                };
                _whea.Enabled = true;
                Logger.Info("WHEA 18/19 monitor enabled");
            }
            catch (Exception ex)
            {
                BlockPerCore(ex.Message);
            }
        }
        Logger.Info($"DaemonEngine starting (HomeSSID='{_cfg.HomeWifiSsid}', AwayLidSleep={_cfg.AwayLidClosedSleepSeconds}s, AcIdleClose={_cfg.AcIdleCloseSeconds}s, DryRunSleep={_cfg.DryRunSleep})");
        _worker = new Thread(Loop) { IsBackground = true, Name = "RogxPowerWorker" };
        _worker.Start();
        _activity.Start(() =>
        {
            long tick = Environment.TickCount64;
            if (tick < _nextActivity) return;
            _nextActivity = tick + 1200;
            Signal("activity");
        });
        _ = _control.Listen(reset =>
        {
            if (reset)
            {
                lock (_lock)
                {
                    BlockPerCore("Pilot manual fallback");
                    _forceReapply = true;
                }
            }
            Signal("pilot");
        }, _cts.Token);
    }

    public void Stop()
    {
        _cts.Cancel();
        _wakeSignal.Set();
        _worker?.Join(5000);
    }

    private void BlockPerCore(string reason)
    {
        _blocked = true;
        Logger.Warn($"Disabling per-core CO: {reason}");
        try { File.WriteAllText(_blockFile, $"{DateTime.Now:s} {reason}"); }
        catch (Exception ex) { Logger.Error(ex.Message); }
    }

    public void OnLidChanged(bool isOpen)
    {
        bool changed = !_lidKnown || _lidOpen != isOpen;
        _lidOpen = isOpen;
        _lidKnown = true;
        if (changed)
        {
            Logger.Info($"Event: Lid={(isOpen ? "OPEN" : "CLOSED")}");
            _dryRunLogged = false;
            Signal("lid");
        }
    }

    public void OnPowerSourceChanged(int source)
    {
        Logger.Info($"Event: AC/DC source={source}");
        _dryRunLogged = false;
        Signal("source");
    }

    public void OnResume(string reason)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastResumeUtc).TotalSeconds < 3)
            return;
        Logger.Info($"Event: Resume ({reason}) -> resetting away timer, starting {_cfg.WakeGraceSeconds}s wake grace, scheduling CO/profile reapply");
        _lastResumeUtc = now;
        _awaySinceUtc = null;
        _dryRunLogged = false;
        _pendingResumeReapply = true;
        _forceReapply = true;
        Signal("resume");
    }

    public void OnSuspend()
    {
        Logger.Info("Event: System suspending");
    }

    private void Loop()
    {
        if (_cfg.ManageArmouryCrate)
        {
            var ui = _ac.ProbeUiState(_cfg.AcActiveMinRunningThreads);
            if (!ui.Running)
            {
                _ac.ReclaimFromUser(_cfg, setManual: true);
                _acYielded = false;
                _lastAction = "StartupReclaimAC";
            }
            else
            {
                _acYielded = true;
                _acIdleSinceUtc = null;
                _ac.StartForUser(_cfg);
                _lastAction = "StartupYieldAC";
            }
        }

        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _wakeSource = _wakeReason;
                Tick();
            }
            catch (Exception ex)
            {
                Logger.Error($"Tick error: {ex.Message}");
            }
            if (!_wakeSignal.WaitOne(_pollMs)) _wakeReason = "timer";
        }
    }

    public void Tick()
    {
        lock (_lock)
        {
            var now = DateTime.UtcNow;
            var ui = _ac.ProbeUiState(_cfg.AcActiveMinRunningThreads);

            if (_cfg.ManageArmouryCrate)
            {
                if (ui.Running)
                {
                    _consecutiveAcActiveTicks++;
                    _acIdleSinceUtc = null;
                    if (!_acYielded && _consecutiveAcActiveTicks >= 1)
                    {
                        _acYielded = true;
                        _lastBatteryLimitSet = null;
                        _ac.StartForUser(_cfg);
                        _lastAction = $"YieldToAC(activeThreads={ui.ActiveThreads}/{ui.TotalThreads})";
                    }
                }
                else
                {
                    _consecutiveAcActiveTicks = 0;
                    if (_acYielded)
                    {
                        if (_acIdleSinceUtc == null)
                        {
                            _acIdleSinceUtc = now;
                            Logger.Info($"Armoury Crate UI closed/suspended (threads={ui.ActiveThreads}/{ui.TotalThreads}); reclaiming in {_cfg.AcIdleCloseSeconds}s");
                        }
                        else if ((now - _acIdleSinceUtc.Value).TotalSeconds >= _cfg.AcIdleCloseSeconds)
                        {
                            _ac.ReclaimFromUser(_cfg, setManual: true);
                            _acYielded = false;
                            _acIdleSinceUtc = null;
                            _forceReapply = true;
                            _lastAction = "ReclaimedAC";
                        }
                    }
                    else
                    {
                        uint acSvcState = ScmNative.GetServiceState("ArmouryCrateService");
                        if (acSvcState == ScmNative.SERVICE_RUNNING)
                        {
                            Logger.Warn("ArmouryCrateService unexpectedly running while UI is inactive -> reclaiming");
                            _ac.ReclaimFromUser(_cfg, setManual: true);
                            _forceReapply = true;
                            _lastAction = "ReclaimedStrayAC";
                        }
                    }
                }
            }

            var (online, batPct) = PowerNative.GetBatteryInfo();
            int chargerRaw = AtkAcpi.DstsVal(AtkAcpi.IdChargerMode) ?? 0;
            string powerSource = !online ? "BAT" : (chargerRaw == 2 ? "PD" : "AC");
            string ssid = WifiNative.GetConnectedSsid();
            bool isHome = string.Equals(ssid, _cfg.HomeWifiSsid, StringComparison.Ordinal);
            int? tabletMode = AtkAcpi.DstsVal(AtkAcpi.IdTabletMode);
            bool lidOpen = _lidOpen;

            bool awayConfirmed;
            double? awaySec = null;
            if (isHome)
            {
                _awaySinceUtc = null;
                _dryRunLogged = false;
                awayConfirmed = false;
            }
            else
            {
                if (_awaySinceUtc == null)
                {
                    _awaySinceUtc = now;
                    Logger.Info($"Left Home WiFi '{_cfg.HomeWifiSsid}' (current='{ssid}', Lid={(lidOpen ? "OPEN" : "CLOSED")}, Power={powerSource}) -> starting {_cfg.AwayLidClosedSleepSeconds}s grace");
                }
                awaySec = (now - _awaySinceUtc.Value).TotalSeconds;
                awayConfirmed = awaySec.Value >= _cfg.AwayLidClosedSleepSeconds;
            }

            string key = BatteryPolicy.Scenario(awayConfirmed, powerSource, lidOpen);
            if (!_cfg.Scenarios.TryGetValue(key, out var profile))
            {
                key = BatteryPolicy.Scenario(awayConfirmed, powerSource == "PD" ? "AC" : powerSource, lidOpen);
                profile = _cfg.Scenarios[key];
            }

            long tick = Environment.TickCount64;
            _options = _control.Current;
            _foreground = _activity.Read();
            if (_options.Corrections.TryGetValue(_foreground.AppId, out string category))
                _foreground = _foreground with { Category = category };
            bool adaptive = _cfg.AdaptiveBattery && !_acYielded && !online && lidOpen;
            if (adaptive)
            {
                _sampler ??= new LoadSampler();
                _cpuBusy = _sampler.ReadCpu();
                _gpuBusy = _sampler.ReadGpu();
            }
            else if (_sampler != null)
            {
                _sampler.Dispose();
                _sampler = null;
                _cpuBusy = _gpuBusy = null;
            }
            var tier = _battery.Select(adaptive, _cpuBusy, _gpuBusy, tick, _sampler?.ComputeBusy);
            bool quiet = adaptive && _cpuBusy is < 6 && _gpuBusy is < 6 && _sampler?.ComputeBusy is < 8
                && _sampler.VideoBusy is < 4 && _smu.Sensors?.Cc6 is >= 88 && tier <= LoadTier.Light;
            _quietSince = quiet ? _quietSince ?? tick : null;
            _pollMs = Math.Clamp(_cfg.PollIntervalSeconds, 1, 5) * 1000;
            if (_sampler == null && !_acYielded && _awaySinceUtc == null) _pollMs = 5000;
            if (_quietSince.HasValue && tick - _quietSince >= 20000) _pollMs = 5000;
            _decision = adaptive ? "按 CPU、3D 与计算负载调节" : "按供电和开合盖选择固定档";
            bool automatic = adaptive && _options.Enabled && _options.Mode == "auto";
            bool fresh = (now - _lastTelemetryUtc).TotalSeconds >= 10 || _meterSource != powerSource;
            if (fresh)
            {
                _lastTelemetry = _smu.ReadTelemetrySummary();
                _energy = BatteryMeter.Read(online);
                if (_energy != null)
                {
                    if (_history.Count == 60) _history.Dequeue();
                    _history.Enqueue(_energy);
                }
                _meterSource = powerSource;
                _lastTelemetryUtc = now;
            }
            var sensors = _smu.Sensors;
            var sample = new PowerSample(tick, online, powerSource == "PD", lidOpen, !_acYielded, batPct,
                _energy?.Watts, _energy?.RemainingWh, _energy?.FullWh, _cpuBusy, _gpuBusy, _sampler?.ComputeBusy,
                _sampler?.VideoBusy, sensors?.CoreWatts, sensors?.PackageWatts, sensors?.Cc6, sensors?.Temp, null, _foreground);
            _preferredCcd = automatic ? _cores?.Suggest(sample, _options) : null;
            _sample = sample with { Activity = _foreground with { Kind = "task" } };
            if (fresh)
                _forecast = _endurance.Update(sample, _options.TargetMinutes,
                    _options.ChargeLimit == 0 ? null : _options.ChargeLimit, !awayConfirmed,
                    tabletMode == 1, _energy?.ChargeWatts, null);
            if (!automatic) _burstUntil = 0;
            int bias = Math.Clamp(_options.Bias + _options.SceneBiases.GetValueOrDefault(key), -2, 2);
            if (automatic)
            {
                if (_foreground.Category is "remote" or "development" || _foreground.BackgroundCritical)
                {
                    bias = Math.Max(0, bias);
                    _decision = "保护远程、开发或持续后台任务";
                }
                else if (_sampler.VideoBusy >= 5 && _gpuBusy < 15 && _sampler.ComputeBusy < 15 && tier < LoadTier.Work)
                {
                    tier = LoadTier.Light;
                    _decision = "视频引擎活动，保留解码余量";
                }
                if (bias != 0)
                {
                    tier = (LoadTier)Math.Clamp((int)tier + Math.Sign(bias), 1, 5);
                    _decision += $" · 倾向 {bias:+#;-#}";
                }
            }
            else if (adaptive)
            {
                tier = _options.Enabled ? Enum.Parse<LoadTier>(_options.ManualTier)
                    : _targetTier == LoadTier.Fixed ? LoadTier.Work : _targetTier;
                _decision = _options.Enabled ? "手动电池档" : "暂停自动调档";
            }
            if (automatic && _options.TargetMinutes > 0 && _forecast?.Save == true && !_foreground.BackgroundCritical
                && _foreground.Category is not ("remote" or "development" or "game") && tier is LoadTier.Work or LoadTier.Light)
            {
                tier--;
                _decision = "预测续航低于目标，轻载降一档";
            }
            if (automatic && _options.Learn && bias == 0 && !_foreground.BackgroundCritical && batPct > 20
                && _foreground.Category is "browser" or "office" or "other" && _efficiency.PreferLower(_sample, tier))
            {
                tier--;
                _decision = "本机标记任务对照，低一档节能超过 8%，耗时增幅在 5% 内";
            }
            bool frameEnabled = automatic && _options.AdaptiveFrames && _foreground.Category == "game"
                && !_foreground.BackgroundCritical && batPct > 20 && _foreground.AppId.Length == 32;
            if (frameEnabled) _pollMs = Math.Min(_pollMs, 1000);
            _frames.Read(_foreground.ProcessId, frameEnabled);
            if (_frameApp != _foreground.AppId || !frameEnabled)
            {
                _frameApp = _foreground.AppId;
                _frameHoldUntil = 0;
                _frameDecision = null;
            }
            if (_frames.NewFrames.Count > 0 && _targetTier != LoadTier.Fixed && _accepted)
            {
                double cursor = tick - _frames.NewFrames.Sum();
                foreach (var duration in _frames.NewFrames)
                {
                    cursor += duration;
                    var frame = sample with { NowMs = (long)cursor, FrameMs = duration,
                        Activity = _foreground with { Kind = "frames-" + _options.TargetFps } };
                    _frameDecision = _efficiency.Update(frame, _targetTier, _options.TargetFps, _options.Learn);
                }
                if (_frameDecision.Suggested != _targetTier && tick >= _frameHoldUntil)
                {
                    _frameHold = _frameDecision.Suggested;
                    _frameHoldUntil = tick + 10000;
                }
                if (tick < _frameHoldUntil)
                {
                    tier = _frameHold;
                    _decision = "帧时间反馈，暂时保持 " + tier;
                }
            }
            bool interactive = _foreground.Launched || (_foreground.Kind == "input" && _foreground.IdleMs < 450);
            if (automatic && interactive && tick >= _nextBurst && batPct is > 20 and <= 100)
            {
                _burstUntil = tick + (_foreground.Launched ? 3000 : 1200);
                _nextBurst = tick + 5500;
            }
            if (tick < _burstUntil && tier < LoadTier.Compute)
            {
                tier = LoadTier.Compute;
                _decision = "交互或应用启动短时加速";
                _pollMs = Math.Min(_pollMs, (int)(_burstUntil - tick));
            }
            if (adaptive && _options.Enabled && _options.BoostUntilUtc > now && batPct is > 20 and <= 100)
            {
                tier = LoadTier.Graphics;
                _decision = "限时性能释放";
            }
            if (adaptive && _forecast?.ThermalGuard == true) _guardUntil = tick + 30000;
            if (adaptive && tick < _guardUntil && tier > LoadTier.Work)
            {
                tier = LoadTier.Work;
                _decision = tabletMode == 1 ? "平板模式温升保护" : "温升保护，限制持续负载";
            }
            if (_acYielded) _decision = "奥创持有电源控制权";
            else if (adaptive && batPct is >= 0 and <= 20) _decision += " · 低电量封顶";
            _targetTier = tier;
            _efficiency.CheckTask(_sample, tier, _options.Learn && _accepted);
            profile = BatteryPolicy.Resolve(profile, tier, batPct);
            if (automatic && Math.Abs(bias) == 2 && batPct > 20)
                profile.Epp = Math.Clamp(profile.Epp - 3 * Math.Sign(bias), 60, 90);
            if (!_acYielded)
            {
                bool full = _forceReapply || _pendingResumeReapply || key != _lastScenario;
                bool retry = !_accepted && tick >= _nextRetry;
                if (full || retry || (_accepted && _lastTier != (tier, profile.Epp)))
                {
                    _forceReapply = false;
                    _pendingResumeReapply = false;
                    _accepted = ApplyScenario(key, profile, !online, !full && !retry);
                    _lastScenario = key;
                    _lastTier = (tier, profile.Epp);
                    _nextRetry = tick + 30000;
                    _lastTelemetryUtc = DateTime.MinValue;
                    _batteryTarget = !online && _cfg.AdaptiveBattery ? (Math.Min(profile.SplW, 27), Math.Min(profile.SpptW, 31)) : null;
                    _verifyAt = tick;
                    _retries = 0;
                }
                if (_batteryTarget is { } target && tick >= _verifyAt && _retries < 3)
                {
                    _verifyAt = tick + 10000;
                    if (_smu.ReadLimits() != target)
                    {
                        bool matched = _smu.LimitBattery(target.Slow, target.Fast);
                        _retries++;
                        Logger.Info($"Battery PPT slow/fast target={target.Slow}/{target.Fast}W readbackMatch={matched} attempt={_retries}");
                        _lastTelemetryUtc = DateTime.MinValue;
                        if (_retries == 1) _verifyAt = tick + 2000;
                    }
                }
                _panel.Update(online, lidOpen, _cfg.BatteryBrightnessCap, tick);
            }

            if (!_acYielded && _cfg.AwayAcBatteryLimit.HasValue)
            {
                int targetLimit = (awayConfirmed && online) ? Math.Clamp(_cfg.AwayAcBatteryLimit.Value, 60, 100) : 80;
                if (_options.ChargeLimit != 0) targetLimit = _options.ChargeLimit;
                if (_lastBatteryLimitSet != targetLimit)
                {
                    if (AtkAcpi.Devs(AtkAcpi.IdBatteryLimit, (uint)targetLimit) == 1)
                    {
                        _lastBatteryLimitSet = targetLimit;
                        Logger.Info($"BatteryLimit set to {targetLimit}%");
                    }
                }
            }

            bool wakeGracePassed = (now - _lastResumeUtc).TotalSeconds >= _cfg.WakeGraceSeconds;
            bool sleepCooldownPassed = (now - _lastSleepTriggerUtc).TotalSeconds >= 60;
            if (awayConfirmed && !lidOpen && wakeGracePassed && sleepCooldownPassed)
            {
                if (_cfg.DryRunSleep)
                {
                    if (!_dryRunLogged)
                    {
                        Logger.Warn($"DRY_RUN: would trigger S0 sleep (scenario={key}, away={awaySec:F0}s)");
                        _dryRunLogged = true;
                    }
                }
                else
                {
                    Logger.Warn($"Triggering S0 sleep (scenario={key}, away={awaySec:F0}s, power={powerSource}, bat={batPct}%)");
                    _lastSleepTriggerUtc = now;
                    _lastAction = $"TriggerSleep({key})";
                    WriteSnapshot(ui, lidOpen, powerSource, chargerRaw, batPct, ssid, isHome, awaySec, tabletMode, key, profile);
                    PowerNative.SuspendS0();
                    return;
                }
            }

            WriteSnapshot(ui, lidOpen, powerSource, chargerRaw, batPct, ssid, isHome, awaySec, tabletMode, key, profile);
        }
    }

    private bool ApplyScenario(string key, ScenarioProfile p, bool isBattery, bool tierOnly)
    {
        int spl = Math.Clamp(p.SplW, 10, 93);
        int sppt = Math.Clamp(p.SpptW, 10, 93);
        int fppt = Math.Clamp(p.FpptW, 10, 93);
        int co = Math.Clamp(p.CoAll, -40, 0);

        int pmRes = 1;
        if (!tierOnly)
        {
            pmRes = AtkAcpi.Devs(AtkAcpi.IdPerfMode, (uint)p.PerfMode);
            Thread.Sleep(350);
        }
        int a3Res = AtkAcpi.Devs(AtkAcpi.IdPptSpl, (uint)spl);
        int a0Res = AtkAcpi.Devs(AtkAcpi.IdPptSppt, (uint)sppt);
        int c1Res = AtkAcpi.Devs(AtkAcpi.IdPptFppt, (uint)fppt);

        bool powerOk = PowerNative.ApplyProfile(p, isBattery, tierOnly);

        bool coOk = true;
        if (_cfg.EnableCo && !tierOnly)
        {
            _coreOffsets = null;
            if (!_blocked && _whea != null && _cfg.OpenCoreOffsets?.Length > 0 && key.EndsWith("_Open"))
            {
                if (_smu.SetOpenOffsets(_cfg.OpenCoreOffsets, out _lastCoStatus))
                    _coreOffsets = _cfg.OpenCoreOffsets;
                else
                    BlockPerCore(_lastCoStatus);
            }
            if (_coreOffsets == null || _blocked)
            {
                _coreOffsets = null;
                coOk = _smu.SetCoAll(co, out _lastCoStatus);
                _lastAppliedCo = coOk ? co : int.MinValue;
            }
            else _lastAppliedCo = int.MinValue;
        }

        bool ok = powerOk && coOk && pmRes == 1 && a3Res == 1 && a0Res == 1 && c1Res == 1;
        string coText = _coreOffsets == null ? co.ToString() : string.Join(",", _coreOffsets);
        _lastAction = $"{(ok ? "Applied" : "Incomplete")} {key} {_targetTier}";
        Logger.Info($"{_lastAction} | Power={powerOk} PM={p.PerfMode}({pmRes}) SPL={spl}({a3Res}) sPPT={sppt}({a0Res}) fPPT={fppt}({c1Res}) CO={coText}({_lastCoStatus}) Boost={p.BoostMode} EPP={p.Epp} LidAct={p.LidAction}");
        return ok;
    }

    private void WriteSnapshot(
        (bool Running, int ActiveThreads, int TotalThreads, int Pid) ui,
        bool lidOpen, string powerSource, int chargerRaw, int batPct,
        string ssid, bool isHome, double? awaySec, int? tabletMode,
        string key, ScenarioProfile p)
    {
        var snap = new DaemonStateSnapshot
        {
            UpdatedAt = DateTime.Now,
            PollMs = _pollMs,
            WakeSource = _wakeSource,
            Sensors = _smu.Sensors,
            Energy = _energy,
            History = _history,
            MinutesLeft = _forecast?.MinutesLeft,
            Options = _options,
            Diagnostics = new {
                _foreground.BackgroundCritical, _foreground.Fullscreen, ChargeLimit = _lastBatteryLimitSet, Blocked = _blocked,
                PreferredCcd = _preferredCcd, CoreProfile = _cores,
                Frames = _frames.Status, Efficiency = _frameDecision, Endurance = _forecast, TaskStatus = _efficiency.TaskStatus,
                ThermalHold = powerSource == "BAT" && lidOpen && !_acYielded && Environment.TickCount64 < _guardUntil
            },
            VideoBusyPercent = _sampler?.VideoBusy,
            OwnerMode = _acYielded ? "AcActive" : "DaemonOwned",
            LidOpen = lidOpen,
            PowerSource = powerSource,
            ChargerModeRaw = chargerRaw,
            BatteryPercent = batPct,
            WifiSsid = ssid,
            IsHomeWifi = isHome,
            AwaySeconds = awaySec.HasValue ? Math.Round(awaySec.Value, 1) : null,
            AcIdleSeconds = _acIdleSinceUtc.HasValue ? Math.Round((DateTime.UtcNow - _acIdleSinceUtc.Value).TotalSeconds, 1) : null,
            AcActiveThreads = ui.ActiveThreads,
            AcTotalThreads = ui.TotalThreads,
            ActiveScenario = key,
            LidKnown = _lidKnown,
            LoadTier = _targetTier.ToString(),
            Decision = _decision,
            Category = _foreground?.Category,
            AppId = _foreground?.AppId,
            IdleMs = _foreground?.Kind == "unknown" ? null : _foreground?.IdleMs,
            InputKind = _foreground?.Kind,
            CpuBusyPercent = _cpuBusy.HasValue ? Math.Round(_cpuBusy.Value, 2) : null,
            GpuBusyPercent = _gpuBusy.HasValue ? Math.Round(_gpuBusy.Value, 2) : null,
            ComputeBusyPercent = _sampler?.ComputeBusy is double compute ? Math.Round(compute, 2) : null,
            BatteryPptTarget = _batteryTarget is { } target && !_acYielded ? $"{target.Slow}/{target.Fast}W" : null,
            TargetEpp = p.Epp,
            ProfileAccepted = !_acYielded && _accepted,
            AppliedCoreOffsets = _coreOffsets,
            ActiveScenarioLabel = p.Label,
            AppliedCo = _lastAppliedCo == int.MinValue ? null : _lastAppliedCo,
            AppliedCoStatus = _lastCoStatus,
            AppliedPerfMode = p.PerfMode,
            AppliedPpt = _accepted && !_acYielded ? $"{p.SplW}/{p.SpptW}/{p.FpptW}W" : "",
            CpuTempC = AtkAcpi.DstsVal(AtkAcpi.IdCpuTemp),
            CpuFanRpm100 = AtkAcpi.DstsVal(AtkAcpi.IdCpuFanRpm),
            GpuFanRpm100 = AtkAcpi.DstsVal(AtkAcpi.IdGpuFanRpm),
            TabletMode = tabletMode,
            Telemetry = _lastTelemetry,
            AcServices = _ac.GetServiceStates(_cfg),
            LastAction = _lastAction
        };
        try
        {
            string tmp = _statePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            if (File.Exists(_statePath))
                File.Replace(tmp, _statePath, null);
            else
                File.Move(tmp, _statePath);
        }
        catch { }
    }

    public void Dispose()
    {
        _whea?.Dispose();
        Stop();
        _activity.Dispose();
        _frames.Dispose();
        _sampler?.Dispose();
        _smu.Dispose();
        _wakeSignal.Dispose();
        _cts.Dispose();
    }
}
