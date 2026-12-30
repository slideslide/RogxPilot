# ROGX Pilot 开发指南

[项目首页](README.md) · [安装与升级](GUIDE.md) · [客户端手册](Pilot/INTEGRATION.md)

## 源码地图

`src/` 处理家中和外出的 12 种供电与开合盖组合，支持多 SSID 与位置判定、电池负载分档、短时交互加速、SMU 读回、逐核 CO 及故障回退。`userprobe/` 在交互会话中采集前台应用类别和输入活动，通过 `RogxPower.Activity.v1` 发送给服务。

| 目录 | 内容与接入状态 |
| --- | --- |
| `Pilot/` | WinForms 托盘、控制中心和可选桌面组件。通过 `RogxPilot.v3` 向守护进程提交设置。见[客户端手册](Pilot/INTEGRATION.md) |
| `modules/` | Endurance、Efficiency 同时供服务及专项回放使用。FrameSource 和 Placement 用于离线验证。实机走 src 内的 LiveFrames、CoreProfile 和用户探针 |
| `scripts/` | 发布打包脚本与支持 `-WhatIf` 的安装、卸载引导脚本 |
| `check/` 和 `*-test/` | 场景与各模块的离线测试 |
| `CO/` | 逐个物理核心的计算校验工具。需要在指定硬件接电时单独运行 |

## 构建与离线验证

在 Windows x64 上使用 .NET SDK 构建。项目目标为 `net7.0-windows`，通过 `RollForward=Major` 支持兼容的新运行时。程序使用 Windows 桌面框架，依赖从 NuGet 还原。测试时使用独立的输出目录。

```powershell
dotnet build RogxPilot.sln -c Release --no-incremental
dotnet run --project check -c Release --no-build -- ./check/bin/test-config.json
dotnet run --project efficiency-test -c Release --no-build
dotnet run --project endurance-test -c Release --no-build
dotnet run --project frame-test -c Release --no-build
dotnet run --project placement-test -c Release --no-build -- --self-test
dotnet run --project probe-test -c Release --no-build
dotnet run --project ui-test -c Release --no-build -- ./ui-test/bin/inspect native
python -B energy-test/test_analysis.py
```

check 在给定路径创建独立示例，复用时读取该文件。placement-test 自检覆盖停用路径。probe-test 仅在自身进程验证 EcoQoS 和恢复，32 个逻辑处理器时再验证软调度。界面测试使用合成数据。Python 3.9 及以上版本配合 SciPy 可运行配对分析。已有本地短测报告可通过 `dotnet run --project energy-test -c Release --no-build -- --replay .\report.json` 复核有符号放电读数。

打包使用 `.\scripts\Package-Release.ps1 -Version 3.1.3`。发行包只带运行程序、安装与卸载脚本、文档及示例配置。专项工具从源码构建。

打包脚本关闭调试符号并检查本地路径。公开图片取自预览模式。提交前核对 ZIP 内的文件清单、示例配置与校验和，排除机器配置、网络名、驱动和采集输出。

## 数据来源与开销

客户端读取 C:/ProgramData/RogxPowerDaemon/state.json。服务以临时文件替换快照。InstanceId 标识服务进程，Revision 递增，Changed 标出变化组。面板打开先读全量，可见时合并文件通知，并以 1 秒计时复核。文件替换通知至少等 35 毫秒，常规突发读取间隔至少 200 毫秒，发送命令时优先。若系统暂时独占文件，在 100 毫秒后补读一次。保留的上一份数据按原时间过期。只有当前页更新。纯托盘没有周期快照读取，单独可见组件以 8 秒检查，图形签名一致时跳过提交。锁屏或熄屏停计时，隐藏和最小化跳过刷新。快捷面板失去焦点时隐藏以便复用。窗口关闭时先释放托盘对窗口的引用，再核对可见窗口，全部关闭后停止计时与订阅。完全遮挡采用前台窗口矩形判定，多窗口组合与透明窗口需另测。

服务快照按 UpdatedAt 判断，超过 18 秒或超前超过 5 秒时停用。电池和传感器另验 SampledUtc、SampleMs、有效窗口与方向。数据丢失时保留缺测原因。Energy.Watts 是电池端整机放电，MinutesLeft 依赖有效离电窗口。Sensors.CoreWatts 是 16 核合计，PackageWatts 是 APU FAST，CoreCc6 是相应物理核心的硬件驻留率。上述功率域相互包含。独立 SoC 缺少可信来源，表 0x64020C 的 0x54C 有功率和电压映射冲突，故核显功率标记待核实。CO 偏移可核对驱动受理结果，固件独立读回尚缺。

概览的“查看来源”在接电时显示充电或电池辅助供电，切到电池后恢复放电和预测。调节详情和场景页并列显示控制请求与固件慢、快上限。上限仅读取有效的 ZenStates.PowerTable 瓦数及其年龄，实际功率另看整机放电或 APU FAST。电池目标匹配另用带时间的控制回读。CO 回执独立显示。

CPU 与 GPU 风扇采用华硕设备 0x00110013、0x00110014 的低 16 位，每格 100 rpm。保留有效零值，越界和缺失显示横线。换算可查 Linux v6.14 的[设备编号](https://github.com/torvalds/linux/blob/v6.14/include/linux/platform_data/x86/asus-wmi.h#L94)和 [asus-wmi 转速读取](https://github.com/torvalds/linux/blob/v6.14/drivers/platform/x86/asus-wmi.c#L2689)。

## 控制协议

控制端仅经命名管道 RogxPilot.v3 发送一行 UTF-8 JSON。服务账户和 PilotData/operator.sid 指定的本地用户可用。服务目录与依赖仅管理员和 SYSTEM 可写。探针报告前台应用分类、本地匿名标识、目标进程与启动时间、输入活动时间和类型。触摸与一般输入共用活动分类。原始快照含本机环境，分享时使用客户端提供的脱敏导出。

协议 2 写请求包含 Protocol、InstanceId、RequestId、ExpectedRevision 和 Patch。每次生成新的请求 GUID，ExpectedRevision 来自最新 ConfigRevision。服务检查版本和字段，记录最近 64 个受理请求。管道断开、回复截断或缺少有效结果时，客户端使用同一服务实例和请求号查询一次，查询省略 Patch。明确拒绝时直接提示。收到 accepted 后复核 LastCommand、请求号及版本，分别显示配置保存、驱动受理、等待回读或被更高优先级保护覆盖。重启或版本冲突时刷新并由用户重新确认。旧版 3.0 的兼容请求走原有单行补丁，界面限制新功能。

- Enabled、Mode、ManualTier、Bias、Scene 和 SceneBias 控制策略。BoostMinutes 取 0、5、15、30、60，0 为取消。低电量和温度保护优先。
- TargetMinutes 为 0–720，ChargeLimit 为 0 或 60–100，RefreshHz 为 0、60、180，0 表示自动。TargetFps 为 30–180。Feedback 搭配 AppId 纠正分类。PlacementApp 配合 AllowPlacement 和 SoftPlacement 授权。EcoBackground 限符合条件的当前用户后台 HYPHelper。
- 充电链路按 `Options.ChargeLimit`（用户覆盖）、`Diagnostics.ChargeTarget`（本次策略目标）、`Diagnostics.ChargeLimit`（本次供电与控制周期内的 DEVS 受理值）、`Energy.ChargeWatts`（有效充电功率）核对。DEVS 返回 1 只能确认驱动受理。自动策略按位置选择 HomeBatteryLimit 或 AwayAcBatteryLimit。后者为 null 时停用自动写入，仍可手动设置。
- 离电仅保存目标。重新接电、AC 与 PD 切换、唤醒、接管和新请求均使此前的确认失效。相同请求号重放沿用回执。驱动失败后分别等待 10、30 秒再尝试，连续三次失败后暂停。电池电量距目标至少 3 个百分点且有效在线静止读数连续覆盖 60 秒，按相同目标补发一次。沿用已有电池采样，不计入辅助放电、缺测或过期时间。
- ObserveFrames 和 AdaptiveFrames 互斥，分别对应只采集与反馈。同时关闭时停用采集。可选依赖 PilotApps/Frames/PresentMon-2.6.1-x64.exe 由 LiveFrames 校验。核对实际显示帧、丢弃、覆盖与采集空窗。
- Learn 开启后可选 observe、adaptive 或 frozen。TaskSeries 取 1–3。LearningApp 与 PauseLearning 配合使用。Task 单独发送 start、complete 或 cancel。离电开盖并锁定手动档，保持同一任务至少 30 秒。每档至少三份有效样本，低档单位能量下降超过 8% 且时长增加至多 5% 才满足内部选档条件。对外节能结论还需独立留出集。ForgetApp、ClearChart、ResetPerCore 均单独提交。
- LocationMode 可选 auto、home 或 away，支持单步撤销。HomeWifiSsid 与 TrustWifi 成对提交。新增网络写入 ExtraHomeSsids（最多 16 个），移出基础网络时写入 ExcludedHomeSsids。重新添加基础网络可恢复绑定。移出需二次确认。
- 「场景配置」通过 `{"ReadHomeNetworks":true}` 按需读取名单。以 InstanceId、ConfigRevision、NetworkRevision 核对响应。单次管道交换超时为 3 秒。超时或版本不符时可重试，旧服务缺少网络修订时提示升级。常规快照只带当前连接名称和计数，完整名单留在本机，诊断导出排除网络名。

## 服务控制权与命令回执

```mermaid
stateDiagram-v2
    [*] --> Waiting
    Waiting --> AcActive : 奥创正在接管
    Waiting --> DaemonOwned : 供电与开合盖已知且成功接管
    DaemonOwned --> AcActive : 奥创前台接管
    AcActive --> DaemonOwned : 奥创退出并完成交还
    AcActive --> Waiting : 交还未完成或供电未确认
    DaemonOwned --> Waiting : 输入未确认或接管失败
```

- 在运行控制看当前控制者。Waiting 时查看等待原因。AcActive 时交给奥创。DaemonOwned 时继续核对模式、供电、当前场景与限制。自动动态档位还要求已启用离电策略、使用电池且开盖。固定场景也可以保存偏好。
- 先看「配置已接受」，再查档位。ProfileAccepted 来自本次控制请求。AppliedPpt 中三项依次为 SPL、慢、快，单位 W。Diagnostics.PptMatched 仅在目标与回读都存在时有可比值，结合 PptReadUtc 看时间。CO 受理、当前上限与实际用电各有自己的读数。

```mermaid
stateDiagram-v2
    [*] --> 静息托盘
    静息托盘 --> 可见 : 打开面板或显示组件
    可见 --> 静息托盘 : 关闭最后一个可见入口
    可见 --> 过期 : 快照超时或时间异常
    过期 --> 可见 : 重新读取有效快照
    可见 --> 等待回执 : 发送一次设置
    等待回执 --> 核对状态 : accepted
    等待回执 --> 可见 : rejected
    等待回执 --> 补查 : 回复中断或不完整
    补查 --> 核对状态 : 同一请求号有记录
    补查 --> 可见 : 未查到或服务已换实例
    核对状态 --> 可见 : 最新快照确认或被更新覆盖
```

### 错误和恢复

| 信号 | 下一步 |
|---|---|
| 命令行返回 0 | 按子命令检查结果。status 可在服务处于停止状态时成功。核实 Running、最新 UpdatedAt 和有效来源后再判断工作状态 |
| 命令行返回 1 或 2 | 1 表示操作失败或状态未知，查看错误类型及 Windows 代码。2 表示用法有误。预检失败时逐项核对设备、管理员权限、硬件接口、配置和操作用户。PresentMonOptional 为假只影响可选帧采集 |
| 协议 rejected | 核对 Error。配置修订不一致时刷新，确认新值后再操作。配置保存失败时检查数据目录与可用空间 |
| 协议 superseded | 同一请求已有回执，后续设置改变了配置修订。以最新快照为准，旧撤销失效 |
| 请求无记录 | 先看当前值、任务状态和最近回执。服务换实例或超过 64 条记录可能导致无法补查。清除、回退与结束任务前重新确认 |
| partial 或 out_of_range_or_missing | 只采用有有效值且在时限内的分项。等下一次采样再核对。有效零读数与缺测分别显示 |
| ambiguous_mapping 或 no_verified_domain | 核显映射或 SoC 功耗域待验证。可以查看核心、APU 或电池各自的有效读数 |
| invalid_rate 或 missing_direction | 该电池样本退出放电与续航估算。核对供电、方向和采样时间，恢复后等待有效窗口 |

## 调度与测量

自动策略按供电与开合盖选档。已启用自动策略的离电开盖场景会根据负载、短时交互与温度调整目标。低电量、热保护、控制权交接和写入失败会限制调度。默认学习、帧反馈、软调度和后台 EcoQoS 关闭。升级保留原选择。逐核 MP1 驱动回执表示请求已受理，仍需计算校验与 WHEA 监测。出现新的 WHEA、驱动重置或数据异常时停止候选验证，保留发生时间、场景、固件和回退材料。逐核保护触发后检查 `per-core.disabled`，通过历史与诊断页执行确认过的回退。

| 操作 | 数据与边界 |
|---|---|
| 核对功率 | 电池端整机放电、16 核合计和 APU FAST 分域展示。硬件 CC6 与系统逻辑空闲状态分开。0x54C 存在功率 / 电压映射冲突，独立 GPU、SoC 功率缺少可靠依据 |
| 观察帧时间 | `frame-test --csv 文件 PID` 读取同格式记录。`--observe 服务目录 PID 秒数 新文件` 在目标机短期开启采集，限 4–300 秒。先确认没有同目标采集。采用显示时刻与主交换链。真实游戏 1% low 与 J / 帧需独立验证 |
| 核对任务能耗 | 离电手动档中选择同一应用、版本与任务组，确认输出相同后结束。受热保护、背景关键任务或控制权切换影响的样本需单独核查。学习建议、NPU 和软调度按独立留出任务比较 |
| 控制器失联 | 快照超过 18 秒或服务实例改变时先核对连接。保留本地配置与历史文件，确认服务、操作用户和文件权限。供电或盖状态未知时等待新通知，PPT 反复不匹配时查看只读保护状态 |

## 电池测量

独立运行发布后的 EnergyTest.exe，输出使用新路径。`--record 路径 秒数 间隔秒 配对号 A或B 快照路径` 只读取白名单字段，末项为 `-` 时仅记录电池。`--step cpu 路径 快照路径` 或 `--step memory 路径 快照路径` 各跑 90 秒，中间 30 秒为单线程校验负载。静置采样需要用户已开盖、亮屏、离电，电量大于 40% 且至多 80%。

```powershell
EnergyTest.exe --record-static runA.jsonl 480 5 pair01 A C:/ProgramData/RogxPowerDaemon/state.json
python -B energy-test/analyze.py runA.jsonl
```

静置测量固定预热 120 秒，采样 480–900 秒，间隔 1–5 秒。仅在已亮屏且满足条件时临时维持亮屏，结束时释放。接电、合盖、检测到输入、温控或控制权异常将终止。保留全部中断记录。用时间差对相邻有效放电区间积分，另用容量差交叉核对，记录更新延迟与驱动量化。独立核实后在同名 `.meta.json` 登记 sha256、resolutionMWh、edgeSeconds、brightness、brightnessAfter、displayStable、workloadMatched、stableBeforeSeconds、conditionKey 和 healthVerified。缺记录时只输出探索数据。

预先固定比较对象、排除规则、平衡顺序和独立配对数。用 `--planned-pairs 6 --budget-w 0.1` 分析多轮文件，至少 6 个独立有效配对才判增量上限。输出 B 减 A 的差值、95% 区间和检测能力。上界加边界误差仍低于预算才通过。驱动报告的容量粒度、短时波动或条件差异可能使结果无法判定。运行时配置、原始轨迹、硬件报告、个人学习数据和驱动文件留在本机。

### 按原始记录复算

1. 按实例、供电和连续时间段分组。同一来源的 SampleId 只计一次。SampleMs 是本机单调毫秒，SampledUtc 是采样时间，UpdatedAt 是发布时刻。常规电池及传感器读数按至少 10 秒间隔调度，切换供电、恢复及异常时钟会重置。帧反馈另有短窗口读数。
2. 按[电池测量](#电池测量)的命令保留完整 JSONL 及元数据。对同一段内相邻两次有效放电采样，用前一点的负有符号速率取相反数，从 mW 除以 1000 得 W，乘间隔秒得 J。以总 J 除有效秒数算平均 W，除以 3600 算 Wh。再次用起止容量差的 mWh 除以 1000 交叉核对。按采样缺口、粒度和边界误差判断能否比较。
3. 比较前指定 A、B 条件与配对数，固定亮度、刷新率、负载、供电和观察器。归档成对差值、区间、剔除理由和版本。应用任务还要核对产物与耗时。游戏按显示间隔另算尾延迟和 1% low。
