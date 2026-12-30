# 安装与使用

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
$zip = 'RogxPilot-v3.1.3-win-x64.zip'
$expected = ((Get-Content .\SHA256SUMS.txt -Raw) -split '\s+')[0]
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $expected) { throw '校验失败' }
Expand-Archive -LiteralPath $zip -DestinationPath .\Pilot-3.1.3
Set-Location .\Pilot-3.1.3
.\Pilot\Pilot.exe --preview networks
```

### 首次安装

硬件控制支持幻 X GZ302EA、Ryzen AI Max+ 395。需 Windows x64、.NET 8 桌面运行时 x64 和 ASUS System Control Interface（ATKACPI）。准备好下列硬件依赖和电源计划备份，用管理员 PowerShell 从解压目录运行。默认服务目录为 `C:\ProgramData\RogxPowerDaemon`。首次安装前将本机匹配的 ZenStates-Core 及其依赖放在该目录，并安装 PawnIO。驱动和第三方硬件组件由用户按各自许可准备。

```powershell
.\scripts\Install-RogxPilot.ps1 -ConfigureWifiLater -WhatIf
.\scripts\Install-RogxPilot.ps1 -ConfigureWifiLater
```

选择稍后配置时，开盖完成首装，在托盘绑定 Wi-Fi 后再合盖。也可在安装时直接填入名单，例如 `.\scripts\Install-RogxPilot.ps1 -HomeSsids 'Orbit 5G','Orbit Studio' -HomeBatteryLimit 80`。可加 `-HomeOnEthernet`、`-BatteryBrightnessCap 0`（关闭亮度上限）。通过另一个管理员账户安装时用 `-OperatorSid` 指定日常操作用户。预检失败会停止注册，按提示补齐依赖再运行。成功后重新登录，或在任务计划程序启动 RogxPower-Activity 与 RogxPower-Pilot。

脚本默认保留已有配置，仅用显式参数更新对应项。若正从旧版本升级，先按下方步骤停用相应进程并备份，核对程序目录和任务路径。回退到 3.0.1 时，旧程序使用旧版位置逻辑。回退到 3.1.0 时，基础名单的移出记录会失去作用，需核对家庭模式后再合盖。

### 从 3.1.1 或 3.1.2 升级

修复充电上限需要同时更新守护服务和客户端。3.1.3 压缩包内的用户探针仍为 3.1.1。

1. 保持接电、开盖，按下方恢复说明备份。查看 Windows 服务 `RogxPowerDaemon` 和任务 `RogxPower-Pilot` 的实际运行路径。右键托盘选择「退出界面 · 服务继续运行」。
2. 在管理员 PowerShell 中执行 `Stop-Service RogxPowerDaemon`。确认服务已停止后，将新版 `daemon` 内的程序及其运行依赖一起更新到原服务目录，保留已有配置、数据与硬件库。执行 `Start-Service RogxPowerDaemon`，检查服务状态。
3. 将新版 `Pilot` 中的 `Pilot.exe`、`Pilot.dll`、`Pilot.deps.json`、`Pilot.runtimeconfig.json` 一起复制到原客户端目录，在任务计划程序中启动 `RogxPower-Pilot`。在控制中心的诊断页核对服务和客户端版本。
4. 接电时在「概览」核对目标上限与实际充电功率。若低于目标却长时间未充电，点一下滑杆上的目标重新下发，再核对电池保养模式与供电。参见[充电操作](Pilot/INTEGRATION.md#调整充电上限)。

### 完整升级与恢复

更新服务前，保存原包、任务定义、目录权限、配置、`PilotData`、电源计划和回退标记。请先接电并保持开盖。依次更新探针、服务与界面，每步确认对应进程只有一个实例。服务需停止后再替换配套文件。必要时按备份恢复整套程序及任务。

首装默认关闭逐核 CO、学习、帧反馈、后台节能和软调度。逐核偏移需要独立验证。游戏采集另需放置通过散列校验的 `PilotApps/Frames/PresentMon-2.6.1-x64.exe`。

在管理员 PowerShell 的服务目录执行 `.\RogxPowerDaemon.exe preflight` 检查机型、权限、配置、硬件接口与操作用户。确认 `ReadyToInstall` 为真且退出码为 0。运行 `.\RogxPowerDaemon.exe status` 检查服务状态，打开控制中心核对控制者、场景和硬件读回。

### 卸载

从发行包目录用管理员 PowerShell 运行 `.\scripts\Uninstall-RogxPilot.ps1 -WhatIf` 检查操作范围，确认后去掉 `-WhatIf` 执行。脚本默认保留配置、学习记录和日志。自定义安装路径请传入对应的 `-InstallDir`。
