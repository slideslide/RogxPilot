# ROGX Pilot

面向华硕 ROG Flow Z13 GZ302EA（Ryzen AI Max+ 395）的 Windows 电源管理项目。守护进程结合供电来源、键盘盖、家庭 Wi-Fi、用户活动和负载选择功耗策略。桌面客户端通过状态快照展示决策和遥测。

## 3.0 桌面设计

默认启动托盘。左键打开快捷面板，右键进入控制中心或显示桌面组件。月蚀光感 35%，光弦 38%，可从组件右键菜单缩放并切换布局。下图为设计示例。[设计基准](Pilot/design/README.md) · [客户端接口与实测范围](Pilot/INTEGRATION.md)

![月蚀常驻组件设计稿](Pilot/design/eclipse-compact.png)

## 当前范围

3.0 从 2.4 的 12 场景策略升级。`src/` 处理家中和外出的 12 种供电与开合盖组合，支持电池负载分档、短时交互加速、SMU 读回、逐核 CO 及故障回退。`userprobe/` 在交互会话中采集前台应用类别和输入活动，通过 `RogxPower.Activity.v1` 发送给服务。

| 目录 | 内容与接入状态 |
| --- | --- |
| `Pilot/` | WinForms 托盘、控制中心和可选桌面组件。通过 `RogxPilot.v3` 向守护进程提交设置。见[客户端接口](Pilot/INTEGRATION.md) |
| `modules/` | Endurance、Efficiency 同时供服务及专项回放使用。FrameSource 和 Placement 用于离线验证。实机走 src 内的 LiveFrames、CoreProfile 和用户探针 |
| `check/` 和 `*-test/` | 场景与各模块的离线测试 |
| `CO/` | 逐个物理核心的计算校验工具。需要在指定硬件接电时单独运行 |

实机已验证 Windows ML 的 Vitis AI 提供程序可用，预测模型和静态 CNN 需要 CPU 参与。日常策略使用 CPU 规则。NPU 净收益和桌面组件的增量功耗仍待可重复的对照测试。

## 构建与离线验证

使用 Windows x64、.NET 7 SDK 和对应的桌面运行时。在项目根目录运行以下 PowerShell 命令。首次构建从 NuGet 还原 `System.Management` 等依赖。

```powershell
dotnet build RogxPilot.sln -c Release
dotnet run --project check -c Release --no-build -- ./check/bin/test-config.json
dotnet run --project efficiency-test -c Release --no-build
dotnet run --project endurance-test -c Release --no-build
dotnet run --project frame-test -c Release --no-build
dotnet run --project placement-test -c Release --no-build -- --self-test
```

以上检查使用独立测试数据。`placement-test` 的 `--self-test` 仅检查停用状态下的行为。常规性能测量和 CO 筛查需要目标机器。

## 硬件运行边界

默认先构建并执行离线检查。服务的 `install`、`apply-once` 等命令会修改 Windows 服务或电源设置。目标机需要兼容的 ASUS ATKACPI 环境，SMU 遥测与 CO 还需要本地提供匹配的 ZenStates-Core、PawnIO 及运行时依赖。桌面客户端默认读取 `C:/ProgramData/RogxPowerDaemon/state.json`。

在构建产物目录运行 `RogxPowerDaemon.exe status` 可生成缺失的 `config.json` 并读取当前服务状态。部署前在本机填写 `HomeWifiSsid`、检查 12 个场景和 Armoury Crate 的管理选项，并备份现有服务与电源计划。仓库默认 `EnableCo=false`，逐核数组为空。每颗芯片都需要单独验证偏移与稳定性。

控制通道需要在服务目录的 `PilotData/operator.sid` 中配置允许操作的 Windows 用户 SID。仅管理员和服务账户应有权写入服务目录。启动服务后在对应用户会话分别运行 `RogxPower.UserProbe.exe` 和 `Pilot.exe`。3.0 默认启用自动调档。帧反馈、软调度、后台 EcoQoS 和本地学习可独立开启。

运行时配置、状态、硬件报告、个人学习数据和驱动文件保留在本机。源代码快照与实际部署分别管理。
