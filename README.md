# ROGX Pilot 3.1.0

面向华硕 ROG Flow Z13 GZ302EA（Ryzen AI Max+ 395）的 Windows 电源管理项目。守护进程结合供电来源、键盘盖、家庭 Wi-Fi、用户活动和负载选择功耗策略。桌面客户端通过状态快照展示决策和遥测。

## 3.1.0 新增与便携化设计

- **多家庭 Wi-Fi SSID**：`config.json` 支持主 `HomeWifiSsid` 与额外 `HomeWifiSsids`（去重后上限 32 个），同时兼容旧版单 SSID 配置。客户端还可在“场景 · 位置判定”卡片中把当前连接的 Wi-Fi 加入或移出运行期信任列表（最多 16 个，存于 `options.json` 的 `ExtraHomeSsids`）。
- **多种位置判定模式**：支持 `wifi`（默认按家庭网络判定）、`always_home`（固定在家，适合桌面常驻）和 `always_away`（固定外出），并支持 `HomeOnEthernet` 将物理有线网卡视作在家（过滤 Virtual / Hyper-V / WSL / VPN / WinTun / TAP 等虚拟网卡）。客户端提供自动、手动在家和手动外出覆写。
- **便携默认配置与引导脚本**：默认场景统一使用 Windows 标准平衡电源方案 GUID，不再硬编码单机 GUID。缺失电源方案时自动回退至平衡方案或当前活动方案。新增 `config.example.json`、`LICENSE`（MIT）与 `scripts/Install-RogxPilot.ps1`、`scripts/Uninstall-RogxPilot.ps1`、`scripts/Package-Release.ps1`。
- **可控 CLI**：新增 `home-wifi [list|add [ssid]|remove <ssid>|mode <wifi|always_home|always_away>|ethernet <on|off>]` 与 `set-operator [sid]`。`HomeBatteryLimit` 可配置在家充电上限（60–100%），`BatteryBrightnessCap` 允许设为 `0` 关闭离电亮度上限。
- **隐私边界**：仓库与 Release 压缩包不包含真实配置、SSID、个人日志或第三方驱动二进制。客户端白名单导出不输出明文 SSID。

## 桌面设计

默认启动托盘。左键打开快捷面板，右键进入控制中心或显示桌面组件。月蚀光感 35%，光弦 38%，可从组件右键菜单缩放并切换布局。下图为 3.0.1 在目标机 175% 缩放下使用合成数据渲染的快捷面板。[设计基准](Pilot/design/README.md) · [客户端接口与实测范围](Pilot/INTEGRATION.md)

![月蚀快捷面板静息态](Pilot/design/orbit-quick.png)

在快捷设置或运行控制中，折返箭头可改回最近一次已确认的常用设置。场景页保留每个场景的上一次调整，并新增“位置判定”卡片。历史与诊断中可按设置、保护、连接筛选本次看到的调度变化。撤销和记录保留在当前客户端进程内。

## 当前范围

3.1.0 延续 12 场景策略。`src/` 处理家中和外出的 12 种供电与开合盖组合，支持多 SSID 与位置判定、电池负载分档、短时交互加速、SMU 读回、逐核 CO 及故障回退。`userprobe/` 在交互会话中采集前台应用类别和输入活动，通过 `RogxPower.Activity.v1` 发送给服务。

| 目录 | 内容与接入状态 |
| --- | --- |
| `Pilot/` | WinForms 托盘、控制中心和可选桌面组件。通过 `RogxPilot.v3` 向守护进程提交设置。见[客户端接口](Pilot/INTEGRATION.md) |
| `modules/` | Endurance、Efficiency 同时供服务及专项回放使用。FrameSource 和 Placement 用于离线验证。实机走 src 内的 LiveFrames、CoreProfile 和用户探针 |
| `scripts/` | 发布打包脚本与支持 `-WhatIf` 的安装、卸载引导脚本 |
| `check/` 和 `*-test/` | 场景与各模块的离线测试 |
| `CO/` | 逐个物理核心的计算校验工具。需要在指定硬件接电时单独运行 |

实机已验证 Windows ML 的 Vitis AI 提供程序可用，预测模型和静态 CNN 需要 CPU 参与。日常策略使用 CPU 规则。NPU 净收益和桌面组件的增量功耗仍待可重复的对照测试。

## 构建与离线验证

当前 3.1.0 以 Windows x64、.NET SDK 7.0.203、net7.0-windows 和 RollForward=Major 复现。默认构建从 NuGet 还原 System.Management 7.0.0 等依赖。目标机上三个进程实际加载 8.0.22。Major 允许向上选取兼容版本。另在隔离 SDK 10.0.405 中验证了 .NET 10 的回放和界面渲染。旧目标框架已结束支持，硬件互操作与整机能耗仍需在新运行时下分阶段验收。

复现已有服务时先核对其依赖清单和哈希。此次原位升级复用了目标机的 System.Management.dll（文件版本 6.0.21.52210）。在隔离目录中用 `dotnet publish src -c Release -r win-x64 --self-contained false -p:RogxManagementPath="$verifiedManagementDll"` 指定已核对的本地副本绝对路径，保持同一套依赖。该构建路径仅适用于已有匹配依赖的机器。旧 apphost 的文件版本可能与服务程序集不同，用 DLL 哈希、快照版本和构建号识别运行版本。

在项目根目录运行 PowerShell 命令。输出目录用新名字。

```powershell
dotnet build RogxPilot.sln -c Release --no-incremental
dotnet run --project check -c Release --no-build -- ./check/bin/test-config.json
dotnet run --project efficiency-test -c Release --no-build
dotnet run --project endurance-test -c Release --no-build
dotnet run --project frame-test -c Release --no-build
dotnet run --project placement-test -c Release --no-build -- --self-test
dotnet run --project probe-test -c Release --no-build
dotnet run --project ui-test -c Release --no-build -- ./ui-test/bin/inspect175 175
python -B energy-test/test_analysis.py
```

check 在给定路径创建独立示例，复用时读取该文件。placement-test 自检覆盖停用路径。probe-test 仅在自身进程验证 EcoQoS 和恢复，32 个逻辑处理器时再验证软调度。界面测试使用合成数据。Python 3.9 及以上版本配合 SciPy 可运行配对分析。已有本地短测报告可通过 `dotnet run --project energy-test -c Release --no-build -- --replay .\report.json` 复核有符号放电读数。

## 安装、升级与恢复

使用 GitHub Release 压缩包时，可解压后先运行只读演练，再在管理员 PowerShell 中按需安装。示例中的 `YOUR_SSID_1` 与 `YOUR_SSID_2` 需替换为实际家庭 Wi-Fi 名称。

```powershell
.\scripts\Install-RogxPilot.ps1 -HomeSsids 'YOUR_SSID_1','YOUR_SSID_2' -HomeOnEthernet -WhatIf
.\scripts\Install-RogxPilot.ps1 -HomeSsids 'YOUR_SSID_1','YOUR_SSID_2' -HomeOnEthernet -HomeBatteryLimit 80
.\scripts\Uninstall-RogxPilot.ps1
```

`scripts/Package-Release.ps1` 用于从源码生成脱敏 ZIP 与 `SHA256SUMS.txt`。脚本会自动剔除 `.pdb`，并校验不存在真实配置、日志或第三方驱动二进制。

手动安装或原地升级步骤如下。

1. 在桌面运行 `Pilot.exe --preview quick` 即可试用隔离界面。实机适配范围为 GZ302EA、Ryzen AI Max+ 395、Windows x64，验证环境为 BIOS 311、系统构建 26300、Radeon 8060S 驱动 32.0.12079.1014。电源写入需要可用的 ASUS System Control Interface、ATKACPI、PawnIO 和本机匹配的 ZenStates-Core 及依赖。游戏采集另需通过散列校验的 `PilotApps/Frames/PresentMon-2.6.1-x64.exe`。依赖由用户按厂商来源与许可单独准备。
2. 分别对 src、userprobe 和 Pilot 执行 `dotnet publish <项目目录> -c Release -r win-x64 --self-contained false`，将三个发布目录分开保存。服务安装目录为 `C:/ProgramData/RogxPowerDaemon`。仅管理员和 SYSTEM 可写服务文件与 PilotData，普通操作用户按运行需要读取。核对本机软件来源与 SHA-256。当前构建未签名，散列用于核对传输和备份完整性。
3. 首装在服务目录运行 `RogxPowerDaemon.exe init-config` 生成示例。已有配置会保留。填写 HomeWifiSsid，核对电源计划、12 个场景、离电亮度上限和奥创接管范围。旧八场景缺 PD 项时沿用 AC。把获准控制的本地交互用户 SID 写入 `PilotData/operator.sid`。默认 EnableCo=false，逐核数组为空。每颗芯片单独验证，保留 WHEA 事件和回退标记。
4. 以管理员执行 `RogxPowerDaemon.exe preflight`，也可以从候选包指定 `preflight 现行服务目录`。它读取机型、权限、硬件接口、配置、操作用户、运行库元数据和可选帧采集工具。ReadyToInstall 为真且进程退出码为 0 后再启用。`status` 只读服务状态与快照，输出包含本机信息。`apply-once` 会拒绝执行，场景切换依赖服务的开合盖通知和持续保护。
5. 接电后由 `RogxPowerDaemon.exe install` 注册并启动服务。已运行或同名异路径时先核查。以普通交互用户分别设置 RogxPower.UserProbe.exe 和 Pilot.exe 登录启动。确认服务和两个用户进程各一份，UpdatedAt 持续更新，协议版本、实际控制者、场景、回执与读回一致。确认托盘可打开，实测另见[客户端手册](Pilot/INTEGRATION.md)。
6. 更新前保存原包、任务 XML、ACL、配置、PilotData、电源计划、回退标记和文件散列。先在独立目录构建、回放、预检，再逐个更换探针、服务与界面。服务需先停止旧实例，核对运行时与依赖后切换完整匹配的一组文件，启动后检查快照实例、操作用户、硬件读回和 WHEA。异常时先停候选，按散列恢复上个包和任务，保留本地数据副本。升级期间只有一个硬件写入者。
7. `uninstall` 停止本目录服务，按接管配置恢复奥创，成功后移除 SCM 注册，保留配置、学习数据和日志。另行停用本次安装创建的登录任务。卸载前一并保存任务和电源计划。奥创恢复失败需核实服务和配置后重试，`restore-ac` 仅在守护服务已停止并且配置允许时执行。

## 当前行为与复测边界

自动策略按供电与开合盖选档。已启用自动策略的离电开盖场景会根据负载、短时交互与温度调整目标。低电量、热保护、控制权交接和写入失败会限制调度。默认学习、帧反馈、软调度和后台 EcoQoS 关闭。升级保留原选择。逐核 MP1 驱动回执表示请求已受理，仍需计算校验与 WHEA 监测。出现新的 WHEA、驱动重置或数据异常时停止候选验证，保留发生时间、场景、固件和回退材料。逐核保护触发后检查 `per-core.disabled`，通过历史与诊断页执行确认过的回退。

| 操作 | 数据与边界 |
|---|---|
| 核对功率 | 电池端整机放电、16 核合计和 APU FAST 分域展示。硬件 CC6 与系统逻辑空闲状态分开。0x54C 存在功率 / 电压映射冲突，独立 GPU、SoC 功率缺少可靠依据 |
| 观察帧时间 | `frame-test --csv 文件 PID` 读取同格式记录。`--observe 服务目录 PID 秒数 新文件` 在目标机短期开启采集，限 4–300 秒。先确认没有同目标采集。采用显示时刻与主交换链，实测透明夹具可恢复采集。真实游戏 1% low 与 J / 帧需独立验证 |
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
