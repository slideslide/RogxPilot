# ROGX Pilot 使用与开发手册

[首页](README.md) · [桌面操作](Pilot/INTEGRATION.md) · [设计](Pilot/design/README.md) · [示例配置](config.example.json)

## 家庭网络

右键托盘 → **家庭网络**，或打开控制中心 → **场景配置**（太阳图标）。左侧首张卡片会显示当前判定、已连接的 Wi-Fi 和已保存的家庭网络。窗口变窄时卡片移到最上方。

| 想做什么 | 操作 |
| --- | --- |
| 把当前 Wi-Fi 设为在家 | 在标有“当前 · 加入”的行点 ＋。已绑定的网络会标出“当前 · 已绑定” |
| 录入另一个路由器或频段 | 在“添加 SSID”右侧输入完整网络名，按 Enter 或点 ＋。每个名字单独添加，支持中文、逗号和空格 |
| 移除网络 | 点对应行的垃圾桶，核对完整名称后点 ✓。点 × 或按 Esc 取消。可以移出离线网络和首装时配置的网络 |
| 取消手动位置 | 在位置模式行点环形箭头。房子强制在家，右箭头强制外出。判断结果与当前生效场景分开显示 |
| 连接多个无线网卡 | 所有已连接名称排在前面。任一名称精确匹配就算命中，多于三项时用左右箭头翻页 |

名称按 UTF-8 计 1–32 字节，区分大小写，保留首尾空格。全空白、控制字符及占位值 `YOUR_HOME_SSID` 会被拒绝。两个频段使用同一个名字时只需绑定一次。只填写网络名，避开 Wi-Fi 密码。同名热点也会触发同一场景，位置判断仅用于电源策略。

**自动判定顺序**　先看客户端手动位置，再看管理员的固定模式、可选的有线连接、家庭 Wi-Fi 名单。默认未匹配时判定为外出，等待 `AwayLidClosedSleepSeconds`（默认 30 秒）才切入外出场景。期间重新匹配会取消计时。移出最后一项也遵循这个规则。外出合盖可能触发睡眠。

**两处存储**　安装时的基础名单在 `config.json`，旧版 `HomeWifiSsid` 与数组 `HomeWifiSsids` 合计最多 32 个。托盘添加的网络保存在 `PilotData/options.json` 的 `ExtraHomeSsids`，最多再加 16 个。移出基础网络时记录 `ExcludedHomeSsids`，重新添加即可恢复，恢复基础项也可在额外名额用满时操作。客户端修改经服务确认后生效，重启后保留。定位固定时先切回自动，并核实基础模式为 `wifi`。

**管理员工具**　服务目录下的 `.\RogxPowerDaemon.exe home-wifi list` 列出基础配置。`add [SSID]`、`remove <SSID>`、`mode wifi|always_home|always_away` 和 `ethernet on|off` 用于修改基础配置，重启服务后加载。托盘里检查最终名单。需要绑定第二个家庭网络时直接在界面添加即可。打开有线判定后，任意符合过滤条件的有线连接都会视为在家。默认关闭。

**隐私**　网络名保存在本机。完整名单经当前操作账户的受控管道按需读取。常规状态快照仍含当前连接名称，状态、配置、命令行输出和日志都可能包含个人信息。反馈问题时只附检查过的白名单报告和遮盖网络名的截图。

## 安装、升级与恢复

下载同版 ZIP 与 SHA256SUMS.txt，先在下载目录校验。解压后在新的目录运行客户端预览，退出预览可用托盘菜单。

```powershell
$zip = 'RogxPilot-v3.1.1-win-x64.zip'
$expected = ((Get-Content .\SHA256SUMS.txt -Raw) -split '\s+')[0]
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $expected) { throw '校验失败' }
Expand-Archive -LiteralPath $zip -DestinationPath .\Pilot-3.1.1
Set-Location .\Pilot-3.1.1
.\Pilot\Pilot.exe --preview networks
```

### 在目标设备上首装

使用 Windows x64 和 .NET Desktop Runtime x64。实测环境采用 .NET 8.0.22。准备好下列硬件依赖和电源计划备份，用管理员 PowerShell 从解压目录运行。默认服务目录为 `C:\ProgramData\RogxPowerDaemon`。首次安装前将本机匹配的 ZenStates-Core 及其依赖放在该目录，并安装 PawnIO。驱动和第三方硬件组件由用户按各自许可准备。

```powershell
.\scripts\Install-RogxPilot.ps1 -ConfigureWifiLater -WhatIf
.\scripts\Install-RogxPilot.ps1 -ConfigureWifiLater
```

选择稍后配置时，开盖完成首装，在托盘绑定 Wi-Fi 后再合盖。也可在安装时直接填入名单，例如 `.\scripts\Install-RogxPilot.ps1 -HomeSsids 'Orbit 5G','Orbit Studio' -HomeBatteryLimit 80`。可加 `-HomeOnEthernet`、`-BatteryBrightnessCap 0`（关闭亮度上限）。通过另一个管理员账户安装时用 `-OperatorSid` 指定日常操作用户。预检失败会停止注册，按提示补齐依赖再运行。成功后重新登录，或在任务计划程序启动 RogxPower-Activity 与 RogxPower-Pilot。

脚本默认保留已有配置，仅用显式参数更新对应项。若正从旧版本升级，先按下方步骤停用相应进程并备份，核对程序目录和任务路径。回退到 3.0.1 时，旧程序使用旧版位置逻辑。回退到 3.1.0 时，基础名单的移出记录会失去作用，需核对家庭模式后再合盖。

### 手动安装与版本切换

1. 在桌面运行 `Pilot.exe --preview quick` 即可试用隔离界面。实机适配范围为 GZ302EA、Ryzen AI Max+ 395、Windows x64，验证环境为 BIOS 311、系统构建 26300、Radeon 8060S 驱动 32.0.12079.1014。电源写入需要可用的 ASUS System Control Interface、ATKACPI、PawnIO 和本机匹配的 ZenStates-Core 及依赖。游戏采集另需通过散列校验的 `PilotApps/Frames/PresentMon-2.6.1-x64.exe`。依赖由用户按厂商来源与许可单独准备。
2. 分别对 src、userprobe 和 Pilot 执行 `dotnet publish <项目目录> -c Release -r win-x64 --self-contained false`，将三个发布目录分开保存。服务安装目录为 `C:/ProgramData/RogxPowerDaemon`。仅管理员和 SYSTEM 可写服务文件与 PilotData，普通操作用户按运行需要读取。核对本机软件来源与 SHA-256。当前构建未签名，散列用于核对传输和备份完整性。
3. 首装在服务目录运行 `RogxPowerDaemon.exe init-config` 生成示例。已有配置会保留。填写 HomeWifiSsid 或配置 HomeWifiSsids，核对电源计划、12 个场景、离电亮度上限和奥创接管范围。旧八场景缺 PD 项时沿用 AC。把获准控制的本地交互用户 SID 写入 `PilotData/operator.sid`。默认 EnableCo=false，逐核数组为空。每颗芯片单独验证，保留 WHEA 事件和回退标记。
4. 以管理员执行 `RogxPowerDaemon.exe preflight`，也可以从候选包指定 `preflight 现行服务目录`。它读取机型、权限、硬件接口、配置、操作用户、运行库元数据和可选帧采集工具。ReadyToInstall 为真且进程退出码为 0 后再启用。`status` 只读服务状态与快照，输出包含本机信息。`apply-once` 会拒绝执行，场景切换依赖服务的开合盖通知和持续保护。
5. 接电后由 `RogxPowerDaemon.exe install` 注册并启动服务。已运行或同名异路径时先核查。以普通交互用户分别设置 RogxPower.UserProbe.exe 和 Pilot.exe 登录启动。确认服务和两个用户进程各一份，UpdatedAt 持续更新，协议版本、实际控制者、场景、回执与读回一致。确认托盘可打开，实测另见[客户端手册](Pilot/INTEGRATION.md)。
6. 更新前保存原包、任务 XML、ACL、配置、PilotData、电源计划、回退标记和文件散列。先在独立目录构建、回放、预检，再逐个更换探针、服务与界面。服务需先停止旧实例，核对运行时与依赖后切换完整匹配的一组文件，启动后检查快照实例、操作用户、硬件读回和 WHEA。异常时先停候选，按散列恢复上个包和任务，保留本地数据副本。升级期间只有一个硬件写入者。
7. `uninstall` 停止本目录服务，按接管配置恢复奥创，成功后移除 SCM 注册，保留配置、学习数据和日志。另行停用本次安装创建的登录任务。卸载前一并保存任务和电源计划。奥创恢复失败需核实服务和配置后重试，`restore-ac` 仅在守护服务已停止并且配置允许时执行。

## 源码地图

3.1.1 延续 12 场景策略。`src/` 处理家中和外出的 12 种供电与开合盖组合，支持多 SSID 与位置判定、电池负载分档、短时交互加速、SMU 读回、逐核 CO 及故障回退。`userprobe/` 在交互会话中采集前台应用类别和输入活动，通过 `RogxPower.Activity.v1` 发送给服务。

| 目录 | 内容与接入状态 |
| --- | --- |
| `Pilot/` | WinForms 托盘、控制中心和可选桌面组件。通过 `RogxPilot.v3` 向守护进程提交设置。见[客户端接口](Pilot/INTEGRATION.md) |
| `modules/` | Endurance、Efficiency 同时供服务及专项回放使用。FrameSource 和 Placement 用于离线验证。实机走 src 内的 LiveFrames、CoreProfile 和用户探针 |
| `scripts/` | 发布打包脚本与支持 `-WhatIf` 的安装、卸载引导脚本 |
| `check/` 和 `*-test/` | 场景与各模块的离线测试 |
| `CO/` | 逐个物理核心的计算校验工具。需要在指定硬件接电时单独运行 |

实机已验证 Windows ML 的 Vitis AI 提供程序可用，预测模型和静态 CNN 需要 CPU 参与。日常策略使用 CPU 规则。NPU 净收益和桌面组件的增量功耗仍待可重复的对照测试。

## 构建与离线验证

当前 3.1.1 以 Windows x64、.NET SDK 7.0.203、net7.0-windows 和 RollForward=Major 复现。默认构建从 NuGet 还原 System.Management 7.0.0 等依赖。目标机上三个进程实际加载 8.0.22。Major 允许向上选取兼容版本。另在隔离 SDK 10.0.405 中验证了 .NET 10 的回放和界面渲染。旧目标框架已结束支持，硬件互操作与整机能耗仍需在新运行时下分阶段验收。

复现已有服务时先核对其依赖清单和哈希。已有环境的一次原位升级复用了目标机的 System.Management.dll（文件版本 6.0.21.52210）。在隔离目录中用 `dotnet publish src -c Release -r win-x64 --self-contained false -p:RogxManagementPath="$verifiedManagementDll"` 指定已核对的本地副本绝对路径，保持同一套依赖。该构建路径仅适用于已有匹配依赖的机器。旧 apphost 的文件版本可能与服务程序集不同，用 DLL 哈希、快照版本和构建号识别运行版本。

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

打包使用 `.\scripts\Package-Release.ps1 -Version 3.1.1`。发行包只带运行程序、安装与卸载脚本、文档及示例配置。专项工具从源码构建。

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
