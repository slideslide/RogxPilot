using System.Text.Json;

namespace RogxPowerDaemon;

public sealed class DaemonStateSnapshot
{
    public string Version { get; set; } = "3.1.3";
    public int Protocol { get; set; } = PilotCommands.Protocol;
    public Guid InstanceId { get; set; }
    public long Revision { get; set; }
    public long ConfigRevision { get; set; }
    public object LastCommand { get; set; }
    public string[] Changed { get; set; }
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
    public string LocationSource { get; set; } = "";
    public long? NetworkRevision { get; set; }
    public int HomeSsidCount { get; set; }
    public bool HasEthernet { get; set; }
    public bool ConnectedWifiTrusted { get; set; }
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
    private readonly Dictionary<string, SceneSummary> _sceneSummaries;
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
    private long _revision;
    private DaemonStateSnapshot _previousSnapshot;
    private readonly BoostWindow _boost = new();
    private bool? _pptMatched;
    private DateTime? _pptReadUtc;
    private readonly CoreProfile _cores;
    private int? _preferredCcd;
    private readonly LiveFrames _frames;
    private PowerSample _sample;
    private readonly Endurance _endurance = new();
    private EnduranceResult _forecast;
    private long _guardUntil;
    private readonly MeterClock _meterClock = new();
    private int _resumePending;
    private readonly Efficiency _efficiency;
    private EfficiencyResult _frameDecision;
    private long _frameHoldUntil;
    private LoadTier _frameHold;
    private readonly FramePowerHistory _framePower = new();
    private long _continuity;
    private long _profileSince;
    private PilotOptions _frameOptions;
    private bool _reclaimPending;
    private LoadTier? _learnedTier;
    private LoadTier _requestedTier;
    private bool _waitingForPower;
    private PilotOptions _options = new();
    private long _nextActivity;
    private readonly Queue<TrendPoint> _history = new();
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
    private long _lastResumeMs = -1;
    private long? _lastSleepTriggerMs;
    private long? _awaySinceMs;
    private long? _acIdleSinceMs;
    private bool _ownershipChecked;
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
    private readonly ChargeLimitPolicy _charge = new();
    private int _sourceChanged;
    private string _lastTelemetry = "";
    private BatteryMeter _energy;

    public DaemonEngine(string baseDir)
    {
        _baseDir = baseDir;
        _configPath = Path.Combine(baseDir, "config.json");
        _cfg = DaemonConfig.Load(_configPath);
        _control = new PilotControl(Path.Combine(baseDir, "PilotData"), _lock, _cfg.GetConfiguredHomeSsids());
        _cores = CoreProfile.Load(Path.Combine(baseDir, "PilotData", "cores.json"));
        _efficiency = new Efficiency(Path.Combine(baseDir, "PilotData"));
        _frames = new LiveFrames(baseDir, () => Signal("frames"));
        _control.MarkTask = MarkTask;
        _control.ForgetApp = _efficiency.Forget;
        _control.ClearChart = _history.Clear;
        _statePath = Path.Combine(baseDir, "state.json");
        _blockFile = Path.Combine(baseDir, "per-core.disabled");
        _blocked = File.Exists(_blockFile);
        _sceneSummaries = SceneSummary.From(_cfg);
        if (!_cfg.HasLocationConfig)
            throw new InvalidDataException("请先配置家庭网络或位置判定模式");
        _smu = new SmuController(baseDir);
    }

    private bool Learning => _options.Learn && !_options.PausedApps.Contains(_foreground.AppId) && _efficiency.StorageAvailable;

    private bool CanMarkTask => Learning && _options.Enabled && _options.Mode == "manual" && _options.LearnMode != "frozen" &&
        _options.ManualTier == _targetTier.ToString() && _accepted && _pptMatched == true && !_acYielded && _lidKnown && _lidOpen &&
        Environment.TickCount64 >= _guardUntil && (_options.BoostUntilUtc == null || _options.BoostUntilUtc <= DateTime.UtcNow) && _sample is { Online: false, Battery: > 20 and <= 100 } &&
        _sample.Activity is { ProcessId: > 0, TaskProcessStartedUtc: > 0, AppBuild: > 0, BackgroundCritical: false };

    private static bool TargetAlive(ActivitySignal target)
    {
        try
        {
            using var app = System.Diagnostics.Process.GetProcessById(target.ProcessId);
            return !app.HasExited && app.StartTime.ToUniversalTime().Ticks == target.TaskProcessStartedUtc;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    private void MarkTask(string command)
    {
        // PilotControl holds the engine gate, including the fresh endpoint measurement.
        if (command == "cancel")
        {
            _efficiency.Mark(command, _sample, _targetTier, false);
            return;
        }
        var activity = _activity.Read();
        if (!CanMarkTask || _options != _control.Current || _sample.Activity.AppId != activity.AppId ||
            _sample.Activity.TaskProcessId != activity.TaskProcessId || _sample.Activity.TaskProcessStartedUtc != activity.TaskProcessStartedUtc ||
            activity.BackgroundCritical || !TargetAlive(_sample.Activity) || _smu.ReadLimits() != _batteryTarget)
            throw new InvalidOperationException();
        var meter = BatteryMeter.Read(false);
        if (meter?.Quality != "valid") throw new InvalidOperationException();
        var live = _sample with
        {
            NowMs = Environment.TickCount64, EnergySampleMs = meter.SampleMs,
            Watts = meter.Watts, RemainingWh = meter.RemainingWh, FullWh = meter.FullWh
        };
        _efficiency.Mark(command, live, _targetTier, true);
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
        Logger.Info($"DaemonEngine starting (AwayLidSleep={_cfg.AwayLidClosedSleepSeconds}s, AcIdleClose={_cfg.AcIdleCloseSeconds}s, DryRunSleep={_cfg.DryRunSleep})");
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
            // PilotCommands only invokes this callback for a new, successfully saved patch.
            if (_control.Commands.Last.Fields.Contains("ChargeLimit")) _charge.Reset();
            Signal("pilot");
        }, _cts.Token);
    }

    public void Stop()
    {
        _cts.Cancel();
        _wakeSignal.Set();
        _worker?.Join();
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
        Interlocked.Exchange(ref _sourceChanged, 1);
        Logger.Info($"Event: AC/DC source={source}");
        _dryRunLogged = false;
        Signal("source");
    }

    public void OnResume(string reason)
    {
        // The power callback can arrive while SuspendS0 is still on the worker stack.
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _lastResumeMs);
        if (previous >= 0 && now - previous < 3000) return;
        if (Interlocked.CompareExchange(ref _lastResumeMs, now, previous) != previous) return;
        Interlocked.Exchange(ref _resumePending, 1);
        Logger.Info($"Event: Resume ({reason}) -> {_cfg.WakeGraceSeconds}s wake grace, scheduling profile reapply");
        Signal("resume");
    }

    public void OnSuspend()
    {
        Logger.Info("Event: System suspending");
    }

    private void Reclaim(string action)
    {
        _charge.Reset();
        _reclaimPending = !_ac.ReclaimFromUser(_cfg, stop: _cts.Token);
        _ownershipChecked = true;
        _acYielded = _reclaimPending;
        _acIdleSinceMs = _reclaimPending ? Environment.TickCount64 : null;
        _forceReapply = true;
        _lastAction = _reclaimPending ? "OwnershipPending" : action;
    }

    private void Loop()
    {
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
            long started = Environment.TickCount64;
            bool resumed = Interlocked.Exchange(ref _resumePending, 0) != 0;
            if (Interlocked.Exchange(ref _sourceChanged, 0) != 0 || resumed) _charge.Reset();
            if (resumed)
            {
                _awaySinceMs = _acIdleSinceMs = null;
                _dryRunLogged = false;
                _forceReapply = true;
            }
            var (supply, batPct) = PowerNative.GetBatteryInfo();
            int? charger = AtkAcpi.DstsVal(AtkAcpi.IdChargerMode);
            if (!InputsConfirmed(_lidKnown, supply, charger, batPct))
            {
                HoldForPower();
                return;
            }
            bool online = supply.Value;
            var ui = _ac.ProbeUiState(_cfg.AcActiveMinRunningThreads);

            if (_cfg.ManageArmouryCrate)
            {
                if (ui.Running)
                {
                    _acIdleSinceMs = null;
                    if (!_acYielded || _reclaimPending)
                    {
                        _reclaimPending = false;
                        _acYielded = true;
                        _charge.Reset();
                        _ownershipChecked = true;
                        _ac.StartForUser(_cfg, _cts.Token);
                        _lastAction = $"YieldToAC(activeThreads={ui.ActiveThreads}/{ui.TotalThreads})";
                    }
                }
                else
                {
                    if (!_ownershipChecked) Reclaim("StartupReclaimAC");
                    else if (_acYielded)
                    {
                        if (_acIdleSinceMs == null)
                        {
                            _acIdleSinceMs = started;
                            Logger.Info($"Armoury Crate UI closed/suspended (threads={ui.ActiveThreads}/{ui.TotalThreads}); reclaiming in {_cfg.AcIdleCloseSeconds}s");
                        }
                        else if ((started - _acIdleSinceMs.Value) / 1000.0 >= _cfg.AcIdleCloseSeconds)
                        {
                            Reclaim("ReclaimedAC");
                        }
                    }
                    else
                    {
                        uint acSvcState = ScmNative.GetServiceState("ArmouryCrateService");
                        if (acSvcState == ScmNative.SERVICE_RUNNING)
                        {
                            Logger.Warn("ArmouryCrateService unexpectedly running while UI is inactive -> reclaiming");
                            Reclaim("ReclaimedStrayAC");
                        }
                    }
                }
            }

            if (_cts.IsCancellationRequested) return;
            // A slow handover can span a charger or lid transition. Re-sample before any write.
            if (Environment.TickCount64 - started >= 1000)
            {
                Signal("handover");
                return;
            }
            if (_waitingForPower)
            {
                _waitingForPower = false;
                resumed = _forceReapply = true;
            }
            int chargerRaw = charger ?? 0;
            string powerSource = !online ? "BAT" : (chargerRaw == 2 ? "PD" : "AC");
            long tick = Environment.TickCount64;
            _options = _control.Commands.GetEffectiveOptions(_boost, DateTime.UtcNow, tick);
            string[] ssids = WifiNative.GetConnectedSsids();
            string ssid = ssids.Length > 0 ? ssids[0] : "";
            bool hasEthernet = _cfg.HomeOnEthernet && WifiNative.HasWiredEthernet();
            _control.Commands.ObserveNetworks(ssids);
            var trustedSsids = _options.HomeNetworks(_cfg.GetConfiguredHomeSsids());
            var (isHome, locationSource) = _cfg.ResolveLocation(ssids, hasEthernet, _options.LocationMode, _options.ExtraHomeSsids, _options.ExcludedHomeSsids);
            bool wifiTrusted = ssid.Length > 0 && trustedSsids.Contains(ssid, StringComparer.Ordinal);
            int? tabletMode = AtkAcpi.DstsVal(AtkAcpi.IdTabletMode);
            bool lidOpen = _lidOpen;

            bool awayConfirmed;
            double? awaySec = null;
            if (isHome)
            {
                _awaySinceMs = null;
                _dryRunLogged = false;
                awayConfirmed = false;
            }
            else
            {
                if (_awaySinceMs == null)
                {
                    _awaySinceMs = started;
                    Logger.Info($"Left Home location (Source={locationSource}, Lid={(lidOpen ? "OPEN" : "CLOSED")}, Power={powerSource}) -> starting {_cfg.AwayLidClosedSleepSeconds}s grace");
                }
                awaySec = (started - _awaySinceMs.Value) / 1000.0;
                awayConfirmed = awaySec.Value >= _cfg.AwayLidClosedSleepSeconds;
            }

            string key = BatteryPolicy.Scenario(awayConfirmed, powerSource, lidOpen);
            if (!_cfg.Scenarios.TryGetValue(key, out var profile))
            {
                key = BatteryPolicy.Scenario(awayConfirmed, powerSource == "PD" ? "AC" : powerSource, lidOpen);
                profile = _cfg.Scenarios[key];
            }

            _foreground = _activity.Read();
            if (_options.Corrections.TryGetValue(_foreground.AppId, out string category))
                _foreground = _foreground with { Category = category };
            bool adaptive = _cfg.AdaptiveBattery && !_acYielded && !online && _lidKnown && lidOpen;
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
            if (_sampler == null && !_acYielded && _awaySinceMs == null) _pollMs = 5000;
            if (_quietSince.HasValue && tick - _quietSince >= 20000) _pollMs = 5000;
            _decision = adaptive ? "按 CPU、3D 与计算负载调节" : "按供电和开合盖选择固定档";
            bool automatic = adaptive && _options.Enabled && _options.Mode == "auto";
            var schedule = _meterClock.Step(tick, DateTime.UtcNow, powerSource, resumed);
            if (schedule.Reset)
            {
                _history.Clear();
                _endurance.Reset();
                _forecast = null;
                _quietSince = null;
                // A wall-clock correction must not shorten an active monotonic thermal hold.
                _burstUntil = _nextBurst = 0;
                if (_efficiency.Measuring) _efficiency.CheckTask(_sample, LoadTier.Fixed, false);
                _frames.Read(0, false);
                ResetFeedback();
            }
            if (schedule.Due)
            {
                _lastTelemetry = _smu.ReadTelemetrySummary();
                _energy = BatteryMeter.Read(online);
                tick = Environment.TickCount64;
            }
            var sensors = _smu.Sensors;
            var validMeter = _energy?.Quality == "valid" ? _energy : null;
            var sample = new PowerSample(tick, online, powerSource == "PD", lidOpen, !_acYielded, batPct,
                validMeter?.Watts, validMeter?.RemainingWh, validMeter?.FullWh, _cpuBusy, _gpuBusy, _sampler?.ComputeBusy,
                _sampler?.VideoBusy, sensors?.CoreWatts, sensors?.PackageWatts, sensors?.Cc6, sensors?.Temp, null, _foreground)
            {
                EnergySampleMs = validMeter?.SampleMs,
                SensorSampleMs = sensors?.SampleMs
            };
            _preferredCcd = automatic ? _cores?.Suggest(sample, _options) : null;
            _sample = sample with { Activity = _foreground with
            {
                Kind = $"task-{_options.TaskSeries}-{_foreground.AppBuild}", ProcessId = _foreground.TaskProcessId
            } };
            if (schedule.Due || _wakeSource == "pilot")
                _forecast = _endurance.Update(sample, _options.TargetMinutes,
                    _options.ChargeLimit == 0 ? null : _options.ChargeLimit, !awayConfirmed,
                    tabletMode == 1, validMeter?.ChargeWatts, null);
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
            _requestedTier = tier;
            _learnedTier = null;
            if (automatic && Learning && bias == 0 && !_foreground.BackgroundCritical && batPct > 20 && _foreground.ProcessId > 0 &&
                _foreground.Category is "browser" or "office" or "other" && _efficiency.PreferLower(_sample, tier))
            {
                _learnedTier = tier - 1;
                if (_options.LearnMode != "observe")
                {
                    tier = _learnedTier.Value;
                    _decision = "本机同组任务中，低一档耗电少于当前档的 92%，耗时增幅在 5% 内";
                }
            }
            if (adaptive && schedule.Due && sensors?.Temp != null && _forecast?.ThermalGuard == true)
                _guardUntil = tick + 30000;
            bool release = _options.BoostUntilUtc.HasValue && adaptive && _options.Enabled && batPct is > 20 and <= 100;
            tier = FrameFeedback(sample, tier, automatic, release);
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
            if (release)
            {
                tier = LoadTier.Graphics;
                _decision = "限时性能释放";
            }
            if (adaptive && tick < _guardUntil && tier > LoadTier.Work)
            {
                tier = LoadTier.Work;
                _decision = tabletMode == 1 ? "平板模式温升保护" : "温升保护，限制持续负载";
            }
            if (_acYielded) _decision = _reclaimPending ? "等待奥创服务停止，已暂停写入" : "奥创持有电源控制权";
            else if (adaptive && batPct is >= 0 and <= 20) _decision += " · 低电量封顶";
            _targetTier = tier;
            if (schedule.Due)
            {
                if (_history.Count == 60) _history.Dequeue();
                _history.Enqueue(new TrendPoint(_energy?.SampledUtc ?? DateTime.UtcNow, _energy?.SampleMs ?? tick,
                    powerSource, online ? null : validMeter?.Watts, tier.ToString(), validMeter?.RemainingWh, validMeter?.FullWh));
            }
            profile = BatteryPolicy.Resolve(profile, tier, batPct);
            if (automatic && Math.Abs(bias) == 2 && batPct > 20)
                profile.Epp = Math.Clamp(profile.Epp - 3 * Math.Sign(bias), 60, 90);
            if (!_acYielded)
            {
                bool full = _forceReapply || key != _lastScenario;
                bool retry = !_accepted && tick >= _nextRetry;
                if (full || retry || (_accepted && _lastTier != (tier, profile.Epp)))
                {
                    _forceReapply = false;
                    _accepted = ApplyScenario(key, profile, !online, !full && !retry);
                    _profileSince = Environment.TickCount64;
                    _frameDecision = null;
                    _framePower.Reset();
                    _efficiency.ResetFrames();
                    _lastScenario = key;
                    _lastTier = (tier, profile.Epp);
                    _nextRetry = tick + 30000;
                    _batteryTarget = !online && _cfg.AdaptiveBattery ? (Math.Min(profile.SplW, 27), Math.Min(profile.SpptW, 31)) : null;
                    _pptMatched = null;
                    _pptReadUtc = null;
                    _verifyAt = tick;
                    _retries = 0;
                }
                if (_batteryTarget is { } target && tick >= _verifyAt)
                {
                    _verifyAt = tick + 10000;
                    var observed = _smu.ReadLimits();
                    _pptMatched = observed.HasValue ? observed == target : null;
                    _pptReadUtc = DateTime.UtcNow;
                    if (observed.HasValue && observed != target && _retries < 3)
                    {
                        bool matched = _smu.LimitBattery(target.Slow, target.Fast);
                        _pptMatched = matched;
                        _retries++;
                        Logger.Info($"Battery PPT slow/fast target={target.Slow}/{target.Fast}W readbackMatch={matched} attempt={_retries}");
                        if (_retries == 1) _verifyAt = tick + 2000;
                    }
                }
                _panel.Update(online, lidOpen, _cfg.BatteryBrightnessCap, tick);
            }
            if (_efficiency.Measuring) _efficiency.CheckTask(_sample, tier, CanMarkTask && TargetAlive(_sample.Activity));

            if (_acYielded || Volatile.Read(ref _sourceChanged) != 0 || Volatile.Read(ref _resumePending) != 0)
                _charge.Reset();
            else
                _charge.Update(ChargeLimitPolicy.Resolve(_cfg, _options.ChargeLimit, awayConfirmed),
                    powerSource, Environment.TickCount64, _energy, WriteChargeLimit);

            long resumeTime = Interlocked.Read(ref _lastResumeMs);
            bool wakeGracePassed = resumeTime < 0 || tick - resumeTime >= 1000L * _cfg.WakeGraceSeconds;
            bool sleepCooldownPassed = !_lastSleepTriggerMs.HasValue || tick - _lastSleepTriggerMs.Value >= 60000;
            if (!_acYielded && awayConfirmed && !lidOpen && !_lidOpen && wakeGracePassed && sleepCooldownPassed && Volatile.Read(ref _resumePending) == 0)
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
                    _lastSleepTriggerMs = tick;
                    _lastAction = $"TriggerSleep({key})";
                    WriteSnapshot(ui, lidOpen, powerSource, chargerRaw, batPct, ssid, isHome, locationSource, trustedSsids.Length, hasEthernet, wifiTrusted, awaySec, tabletMode, key, profile);
                    PowerNative.SuspendS0();
                    return;
                }
            }

            WriteSnapshot(ui, lidOpen, powerSource, chargerRaw, batPct, ssid, isHome, locationSource, trustedSsids.Length, hasEthernet, wifiTrusted, awaySec, tabletMode, key, profile);
        }
    }

    private static int WriteChargeLimit(int limit)
    {
        int response = AtkAcpi.Devs(AtkAcpi.IdBatteryLimit, (uint)limit);
        if (response == 1) Logger.Info($"BatteryLimit request {limit}% accepted by driver");
        else Logger.Warn($"BatteryLimit request {limit}% failed (DEVS={response})");
        return response;
    }

    internal static bool InputsConfirmed(bool lidKnown, bool? online, int? charger, int battery) =>
        lidKnown && (online switch
        {
            true => charger is 1 or 2,
            false => battery is >= 0 and <= 100,
            _ => false
        });

    private void HoldForPower()
    {
        _charge.Reset();
        _waitingForPower = true;
        _awaySinceMs = null;
        _pollMs = 1500;
        _accepted = false;
        _pptMatched = null;
        _frames.Read(0, false);
        ResetFeedback();
        if (_efficiency.Measuring) _efficiency.CheckTask(_sample, LoadTier.Fixed, false);
        Publish(new DaemonStateSnapshot
        {
            InstanceId = _control.Commands.InstanceId, Revision = ++_revision,
            ConfigRevision = _control.Commands.ConfigRevision, LastCommand = _control.Commands.Last,
            Options = _control.Current.ForSnapshot(), Diagnostics = new { ControlReady = false },
            UpdatedAt = DateTime.Now, PowerSource = "UNKNOWN", OwnerMode = "Waiting",
            LidKnown = _lidKnown, LidOpen = _lidOpen, IsHomeWifi = false, PollMs = _pollMs,
            Decision = _lidKnown ? "等待供电状态确认，已暂停调节" : "等待开合盖状态确认，已暂停调节"
        });
    }

    private void ResetFeedback()
    {
        _continuity = _frames.Continuity;
        _frameOptions = _options;
        _frameHoldUntil = 0;
        _frameDecision = null;
        _efficiency.ResetFrames();
        _framePower.Reset();
    }

    private LoadTier FrameFeedback(PowerSample sample, LoadTier tier, bool automatic, bool release)
    {
        bool capture = automatic && (_options.AdaptiveFrames || _options.ObserveFrames) &&
            _foreground is { Category: "game", BackgroundCritical: false, ProcessId: > 0 } &&
            _foreground.AppId.Length == 32 && sample.Battery is > 20 and <= 100;
        _frames.Read(_foreground.ProcessId, capture, _options.TargetFps);
        if (_continuity != _frames.Continuity || !ReferenceEquals(_frameOptions, _options))
            ResetFeedback();
        if (!capture)
        {
            if (_frameHoldUntil > 0 || _frameDecision != null) ResetFeedback();
            return tier;
        }
        _pollMs = Math.Min(_pollMs, 1500);
        if (release || _options.ObserveFrames || !_frames.CanControl || _targetTier == LoadTier.Fixed ||
            !_accepted || _pptMatched != true || sample.NowMs < _guardUntil)
        {
            if (_frameDecision != null || _frameHoldUntil > 0) ResetFeedback();
            return tier;
        }
        bool learn = Learning && _foreground.AppBuild > 0;
        bool record = learn && _options.LearnMode != "frozen";
        if (record) _framePower.Read(sample.NowMs, _energy);
        else _framePower.Reset();
        if (_frames.NewSamples.Count > 0)
        {
            // No decision from an earlier batch can re-arm a hold after a profile transition.
            _frameDecision = null;
            var activity = _foreground with { Kind = $"frames-{_options.TargetFps}-{_foreground.DisplayHz}-{_foreground.AppBuild}" };
            for (int i = 0; i < _frames.NewSamples.Count; i++)
            {
                var observation = _frames.NewSamples[i];
                if (observation.AtMs - observation.DurationMs < _profileSince) continue;
                var meter = _framePower.At(observation.AtMs, _profileSince);
                var frame = sample with
                {
                    NowMs = observation.AtMs, FrameMs = observation.DurationMs, Activity = activity,
                    Watts = meter?.Watts, EnergySampleMs = meter?.SampleMs
                };
                _frameDecision = _efficiency.Update(frame, _targetTier, _options.TargetFps, learn, record, i == _frames.NewSamples.Count - 1);
            }
            if (_frameDecision != null && _frameDecision.Suggested != _targetTier && sample.NowMs >= _frameHoldUntil &&
                (_frameDecision.Suggested > _targetTier || _options.LearnMode != "observe"))
            {
                _frameHold = _frameDecision.Suggested;
                _frameHoldUntil = sample.NowMs + 10000;
            }
        }
        if (sample.NowMs >= _frameHoldUntil) return tier;
        _decision = "帧时间反馈，暂时保持 " + _frameHold;
        return _frameHold;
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
        string ssid, bool isHome, string locationSource, int homeSsidCount, bool hasEthernet, bool wifiTrusted, double? awaySec, int? tabletMode,
        string key, ScenarioProfile p)
    {
        var snap = new DaemonStateSnapshot
        {
            InstanceId = _control.Commands.InstanceId,
            Revision = ++_revision,
            ConfigRevision = _control.Commands.ConfigRevision,
            LastCommand = _control.Commands.Last,
            UpdatedAt = DateTime.Now,
            PollMs = _pollMs,
            WakeSource = _wakeSource,
            Sensors = _smu.Sensors,
            Energy = _energy,
            History = _history,
            MinutesLeft = _forecast?.MinutesLeft,
            Options = _options.ForSnapshot(),
            Diagnostics = new {
                _foreground.BackgroundCritical, _foreground.Fullscreen, Blocked = _blocked,
                ChargeLimit = _charge.Accepted, ChargeTarget = _charge.Target, ChargeStatus = _charge.Status,
                ControlReady = _control.Ready, Runtime = Environment.Version.ToString(),
                ServiceBuild = typeof(DaemonEngine).Assembly.ManifestModule.ModuleVersionId,
                _foreground.ProbeVersion, _foreground.ProbeBuild, _foreground.ProbeRuntime,
                DisplayHz = _foreground.DisplayFresh(Environment.TickCount64) ? _foreground.DisplayHz : null,
                _foreground.DisplaySampleMs, _foreground.DisplayStatus,
                HardwareSource = "ZenStates / ATKACPI", HardwareVersion = _smu.AdapterVersion,
                PptReadUtc = _acYielded ? null : _pptReadUtc,
                PptMatched = _acYielded ? null : _pptMatched,
                SceneProfiles = _sceneSummaries,
                PreferredCcd = _preferredCcd, CoreProfile = _cores,
                Frames = _frames.Status, Efficiency = _frameDecision, Endurance = _forecast, TaskStatus = _efficiency.TaskStatus,
                Learning = _efficiency.Describe(_sample, _targetTier, CanMarkTask),
                RuleTier = _requestedTier.ToString(), LearnedTier = _learnedTier?.ToString(),
                FrameHoldMs = Math.Max(0, _frameHoldUntil - Environment.TickCount64),
                ThermalHold = powerSource == "BAT" && lidOpen && !_acYielded && Environment.TickCount64 < _guardUntil
            },
            VideoBusyPercent = _sampler?.VideoBusy,
            OwnerMode = _reclaimPending ? "Waiting" : _acYielded ? "AcActive" : "DaemonOwned",
            LidOpen = lidOpen,
            PowerSource = powerSource,
            ChargerModeRaw = chargerRaw,
            BatteryPercent = batPct,
            WifiSsid = ssid,
            IsHomeWifi = isHome,
            LocationSource = locationSource,
            NetworkRevision = _control.Commands.NetworkRevision,
            HomeSsidCount = homeSsidCount,
            HasEthernet = hasEthernet,
            ConnectedWifiTrusted = wifiTrusted,
            AwaySeconds = awaySec.HasValue ? Math.Round(awaySec.Value, 1) : null,
            AcIdleSeconds = _acIdleSinceMs.HasValue ? Math.Round((Environment.TickCount64 - _acIdleSinceMs.Value) / 1000.0, 1) : null,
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
            AppliedCoreOffsets = _acYielded ? null : _coreOffsets,
            ActiveScenarioLabel = p.Label,
            AppliedCo = _acYielded || _lastAppliedCo == int.MinValue ? null : _lastAppliedCo,
            AppliedCoStatus = _acYielded ? "" : _lastCoStatus,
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
        Publish(snap);
    }

    private void Publish(DaemonStateSnapshot snap)
    {
        try
        {
            snap.Changed = ChangedGroups(_previousSnapshot, snap);
            SnapshotFile.Publish(_statePath, JsonSerializer.SerializeToUtf8Bytes(snap, SnapshotFormat));
            _previousSnapshot = snap;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Snapshot unavailable: {ex.GetType().Name} (0x{ex.HResult:X8}, revision {snap.Revision})");
        }
    }

    private static readonly JsonSerializerOptions SnapshotFormat = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string[] ChangedGroups(DaemonStateSnapshot old, DaemonStateSnapshot next)
    {
        if (old == null || old.InstanceId != next.InstanceId || next.Revision != old.Revision + 1) return new[] { "all" };
        var changes = new List<string>();
        if (old.ConfigRevision != next.ConfigRevision) changes.Add("options");
        if (old.OwnerMode != next.OwnerMode || old.ActiveScenario != next.ActiveScenario || old.Decision != next.Decision ||
            old.LoadTier != next.LoadTier || old.ProfileAccepted != next.ProfileAccepted || old.AppliedCoStatus != next.AppliedCoStatus ||
            old.LocationSource != next.LocationSource || old.ConnectedWifiTrusted != next.ConnectedWifiTrusted ||
            old.NetworkRevision != next.NetworkRevision || old.HomeSsidCount != next.HomeSsidCount || old.HasEthernet != next.HasEthernet)
            changes.Add("policy");
        if (old.PowerSource != next.PowerSource || old.BatteryPercent != next.BatteryPercent ||
            !ReferenceEquals(old.Energy, next.Energy) || old.MinutesLeft != next.MinutesLeft) changes.Add("energy");
        if (!ReferenceEquals(old.Sensors, next.Sensors)) changes.Add("sensors");
        if (old.AppId != next.AppId || old.Category != next.Category || old.InputKind != next.InputKind) changes.Add("activity");
        if (old.CpuBusyPercent != next.CpuBusyPercent || old.GpuBusyPercent != next.GpuBusyPercent ||
            old.ComputeBusyPercent != next.ComputeBusyPercent || old.VideoBusyPercent != next.VideoBusyPercent) changes.Add("load");
        return changes.ToArray();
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
