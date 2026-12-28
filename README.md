# ROGX Pilot

面向华硕 ROG Flow Z13 GZ302EA（Ryzen AI Max+ 395）的 Windows 电源管理项目。守护进程结合供电来源、键盘盖、家庭 Wi-Fi、用户活动和负载选择功耗策略。桌面客户端通过状态快照展示决策和遥测。

## 3.0 桌面设计

默认主题选定「月蚀 · Eclipse」，适配纯黑桌面。图形光感为 35%。[设计基准与验收方法](Pilot/design/README.md) 收录展开、常驻两种尺寸及「光弦」备选稿。下图使用演示数据，客户端实现与实机功耗待验收。

![月蚀常驻组件设计稿](Pilot/design/eclipse-compact.png)

## 当前范围

本次导入以守护进程 2.4 为基线。`src/` 处理家中和外出的 12 种供电与开合盖组合，支持电池负载分档、短时交互加速、SMU 读回、逐核 CO 及故障回退。`userprobe/` 在交互会话中采集前台应用类别和输入活动，通过 `RogxPower.Activity.v1` 发送给服务。

| 目录 | 内容与接入状态 |
| --- | --- |
| `Pilot/` | WinForms 托盘、控制中心和可选桌面组件。通过 `RogxPilot.v3` 向守护进程提交设置。见[客户端接口](Pilot/INTEGRATION.md) |
| `modules/` | 核心放置、帧时间、续航及能效学习模块，由各自的测试项目独立编译。接入守护进程的工作仍在进行 |
| `check/` 和 `*-test/` | 场景与各模块的离线测试 |
| `CO/` | 逐个物理核心的计算校验工具。需要在指定硬件接电时单独运行 |

后续计划比较 CPU 规则、CPU 模型和 NPU 按需推理的**整机净能耗**，同时评估响应延迟与空闲驻留率。NPU 支持和桌面组件的增量功耗仍待实机验证。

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

控制通道需要在服务目录的 `PilotData/operator.sid` 中配置允许操作的 Windows 用户 SID。仅管理员和服务账户应有权写入服务目录。启动服务后在对应用户会话分别运行 `RogxPower.UserProbe.exe` 和 `Pilot.exe`。2.4 会保存目标续航、帧率、学习和软调度选项，相关独立模块尚待接入。

运行时配置、状态、硬件报告、个人学习数据和驱动文件保留在本机。源代码快照与实际部署分别管理。
