# ROGX Pilot 3.0 客户端与验证

## 入口与控制

用 .NET 7 SDK 发布 win-x64 框架依赖版本。交互用户登录时启动 Pilot.exe 与 RogxPower.UserProbe.exe。服务在独立会话运行。托盘图标左键打开快捷面板，右键打开控制中心、组件和重复任务计量。关闭面板后保留托盘。退出托盘后服务继续调度。

双击组件打开控制中心，按住拖动，右键调整 65–150% 缩放、主题或鼠标穿透，托盘可以恢复点击。展开右上角进入极简，按 Esc 收起。Tab 或方向键移动焦点，Enter 选择。光感随参考图保留，月蚀按电量调受光范围，最近最多五个放电样本调光晕。极简隐藏操作，详细增加历史、温度、CC6、场景和分项功率。组件每 8 秒检查快照，面板每秒检查。前台窗口完全覆盖时跳过读取，锁屏或熄屏时暂停刷新。隐藏时无周期绘制定时器。

## 共享状态与请求

读取 C:/ProgramData/RogxPowerDaemon/state.json。18 秒未更新时界面清空遥测。Sensors.CoreWatts、CorePower、CoreCc6、PackageWatts、Temp、GfxMHz 来自服务。Energy.Watts 为电池整机放电，MinutesLeft 依赖有效的离电窗口。独立核显和 SoC 功耗缺测。AppliedCoreOffsets 表示请求的逐核值，接受状态见 AppliedCoStatus。

每次通过命名管道 RogxPilot.v3 发送一行 UTF-8 JSON 补丁，等待 Ok 和 Error。只允许配置的本地交互用户和服务账户操作。PilotData、服务及其可执行依赖只允许管理员和 SYSTEM 写入。AppId 使用可执行路径哈希的前 16 字节，仅传十六进制标识和分类。探针传输入空闲时间和活动类别，触屏与普通输入合并处理。

- Enabled、Mode、ManualTier、Bias、Scene 和 SceneBias 控制离电开盖调档。固定场景可保存偏置。加强与减弱两档分别叠加 EPP 调节。BoostMinutes 接受 0、5、15、30、60。低电量与热保护仍生效。
- TargetMinutes 为 0–720，ChargeLimit 为 0 或 60–100，RefreshHz 为 0、60、180，0 表示自动。TargetFps 为 30–180。Feedback 搭配 AppId 纠正分类。PlacementApp 配合 AllowPlacement 和 SoftPlacement 作双重授权。EcoBackground 限当前用户后台 HYPHelper。
- AdaptiveFrames 使用本地受保护的 PilotApps/Frames/PresentMon-2.6.1-x64.exe，部署前按 LiveFrames 校验版本和散列。Learn 使用本地存储。Task 按 start、complete、cancel 单独发送。离电开盖时锁定手动档，在同一应用重复同一工作量，每次至少 30 秒。每档至少三份有效样本，低档单位能耗下降超过 8% 且时长增加至多 5% 才参与自动调整。帧能耗窗口独立比较。ResetPerCore 单独发送，触发逐核保护回退。

## 复测

- 在非交互的会话 0 执行 `Pilot.exe --selftest 目录` 检查各页和设计样本。`--benchmark widget 24` 与 `--benchmark center 24` 用于离屏重画压力检查，可从外部读取进程时间。
- 在可见桌面单独启动 `Pilot.exe --compare`。已有托盘时先退出。保持电池、开盖及固定显示设置。7 个阶段各预热 8 秒并观察 32 秒，在用户 LocalAppData/RogxPowerDaemon 的时间目录保存 comparison.json 和组件渲染图。另采电池状态对齐时间。energy-test 独立测试，`--replay 路径` 可将旧版无符号放电值重新解码至标准输出。
- 2026-12-28 以 175% DPI、60 Hz、45% 亮度试测，托盘三段均值 18.38 W，常驻两段 18.96 W，展开两段 18.37 W。后台计算不同，托盘三段均值相差 3.37 W。组件增量低于 0.1 W 和控制中心低于 0.5 W 仍待验收，默认仅常驻托盘。普通托盘工作集 42.9 MiB，约 48 秒进程 CPU 计时增量为 0。打开组件后的进程工作集达到 62–70 MiB。
- Orbit 快捷面板改用 430 × 460 DIP 初始尺寸、居中图标布局、212 DIP 操作符号行和交互时说明。
