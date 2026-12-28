# ROGX Pilot 3.0.1 客户端与验证

## 入口

登录时由普通用户启动 Pilot.exe 和 RogxPower.UserProbe.exe，守护服务独立运行。默认只有托盘。左键进入快捷面板，右键打开控制中心、切换桌面组件、恢复鼠标操作或计量任务。关闭窗口回到托盘。退出界面后守护服务继续调度。界面与桌面艺术细节见[Orbit 设计基准](design/README.md)。

| 入口 | 操作 |
|---|---|
| 快捷面板 | 顶部秒表打开限时释放，滑杆打开设置，四格打开概览。圆盘悬停、点按或聚焦显示读数。下方叶片、双波、闪电改变偏好，亮点跟随已确认的偏好 |
| 桌面组件 | 拖动定位，双击圆盘打开控制中心。右键切换极简、标准、详细，选择月蚀 35% 或光弦 38%，缩放 65–150%。穿透后用托盘菜单恢复。主题、布局、缩放和位置存于当前用户 LocalAppData 下的 RogxPowerDaemon/widget.json |
| 概览 | 接电看电量、供电与充电上限。离电看整机放电、预测和趋势。通过“查看来源”进入功率域、时间与调度详情 |
| 运行控制 | 调节离电开盖时的自动、手动、暂停、偏好与限时释放。也可配置目标续航、充电上限、刷新率、目标帧率与帧采集模式 |
| 场景 | 在家或外出、开盖或合盖、交流或 PD 或电池共 12 格。预览所选场景后提交偏置，固定档场景保存偏好 |
| 应用 | 纠正分类，控制后台节能、软调度、学习、任务组、按应用暂停与删除。重复工作应在同一版本、同一应用、同一工作量下计量 |
| 历史与诊断 | 查看放电历史、逐核请求、CC6、实际版本与异常。清除历史、删除应用样本和逐核回退需独立确认。导出前核对本地报告范围 |

Ctrl + Tab 和 Ctrl + Shift + Tab 切页，Tab 与方向键移动焦点，Enter 或空格确认，Esc 逐层收起。键盘弧线和实际选中点分开绘制。服务失联、版本未知或回执不匹配时先核对状态再继续操作。

## 数据来源与开销

客户端读取 C:/ProgramData/RogxPowerDaemon/state.json。服务以临时文件替换快照。InstanceId 标识服务进程，Revision 递增，Changed 标出变化组。面板打开先读全量，可见时合并文件通知，并以 1 秒计时复核。文件替换通知至少等 35 毫秒，常规突发读取间隔至少 200 毫秒，发送命令时优先。若系统暂时独占文件，在 100 毫秒后补读一次。保留的上一份数据按原时间过期。只有当前页更新。纯托盘没有周期快照读取，单独可见组件以 8 秒检查，图形签名一致时跳过提交。锁屏或熄屏停计时，隐藏和最小化跳过刷新。快捷面板失去焦点时隐藏以便复用。窗口关闭时先释放托盘对窗口的引用，再核对可见窗口，全部关闭后停止计时与订阅。完全遮挡采用前台窗口矩形判定，多窗口组合与透明窗口需另测。

服务快照按 UpdatedAt 判断，超过 18 秒或超前超过 5 秒时停用。电池和传感器另验 SampledUtc、SampleMs、有效窗口与方向。数据丢失时保留缺测原因。Energy.Watts 是电池端整机放电，MinutesLeft 依赖有效离电窗口。Sensors.CoreWatts 是 16 核合计，PackageWatts 是 APU FAST，CoreCc6 是相应物理核心的硬件驻留率。上述功率域相互包含。独立 SoC 缺少可信来源，表 0x64020C 的 0x54C 有功率和电压映射冲突，故核显功率标记待核实。CO 偏移可核对驱动受理结果，固件独立读回尚缺。

概览的“查看来源”在接电时显示充电或电池辅助供电，切到电池后恢复放电和预测。调节详情和场景页并列显示控制请求与固件慢、快上限。上限仅读取有效的 ZenStates.PowerTable 瓦数及其年龄，实际功率另看整机放电或 APU FAST。合盖接电时可见请求 35/45/55 W，固件采样上限慢、快各 15 W。电池目标匹配另用带时间的控制回读。CO 回执独立显示。

CPU 与 GPU 风扇采用华硕设备 0x00110013、0x00110014 的低 16 位，每格 100 rpm。保留有效零值，越界和缺失显示横线。换算可查 Linux v6.14 的[设备编号](https://github.com/torvalds/linux/blob/v6.14/include/linux/platform_data/x86/asus-wmi.h#L94)和 [asus-wmi 转速读取](https://github.com/torvalds/linux/blob/v6.14/drivers/platform/x86/asus-wmi.c#L2689)。

## 控制协议

控制端仅经命名管道 RogxPilot.v3 发送一行 UTF-8 JSON。服务账户和 PilotData/operator.sid 指定的本地用户可用。服务目录与依赖仅管理员和 SYSTEM 可写。探针报告前台应用分类、本地匿名标识、目标进程与启动时间、输入活动时间和类型。触摸与一般输入共用活动分类。原始快照含本机环境，分享时使用客户端提供的脱敏导出。

协议 2 写请求包含 Protocol、InstanceId、RequestId、ExpectedRevision 和 Patch。每次生成新的请求 GUID，ExpectedRevision 来自最新 ConfigRevision。服务检查版本和字段，记录最近 64 个受理请求。断线后客户端用同一实例和请求号查询一次，查询省略 Patch。收到 accepted 后复核 LastCommand、请求号及版本，分别显示配置保存、驱动受理、等待回读或被更高优先级保护覆盖。重启或版本冲突时刷新并由用户重新确认。旧版 3.0 的兼容请求走原有单行补丁，界面限制新功能。

- Enabled、Mode、ManualTier、Bias、Scene 和 SceneBias 控制策略。BoostMinutes 取 0、5、15、30、60，0 为取消。低电量和温度保护优先。
- TargetMinutes 为 0–720，ChargeLimit 为 0 或 60–100，RefreshHz 为 0、60、180，0 表示自动。TargetFps 为 30–180。Feedback 搭配 AppId 纠正分类。PlacementApp 配合 AllowPlacement 和 SoftPlacement 授权。EcoBackground 限符合条件的当前用户后台 HYPHelper。
- ObserveFrames 和 AdaptiveFrames 互斥，分别对应只采集与反馈。同时关闭时停用采集。可选依赖 PilotApps/Frames/PresentMon-2.6.1-x64.exe 由 LiveFrames 校验。核对实际显示帧、丢弃、覆盖与采集空窗。
- Learn 开启后可选 observe、adaptive 或 frozen。TaskSeries 取 1–3。LearningApp 与 PauseLearning 配合使用。Task 单独发送 start、complete 或 cancel。离电开盖并锁定手动档，保持同一任务至少 30 秒。每档至少三份有效样本，低档单位能量下降超过 8% 且时长增加至多 5% 才满足内部选档条件。对外节能结论还需独立留出集。ForgetApp、ClearChart、ResetPerCore 均单独提交。

## 诊断与恢复

| 现象 | 处理 |
|---|---|
| 快照过期或时间超前 | 查看历史与诊断中的上次有效时间。确认服务正在运行、系统时间正常、快照继续更新。单个读数过期只停用相应读数和依赖它的预测 |
| 设置已变更或服务已重启 | 打开相应页面核对当前值。命令以最新实例和配置版本为准。收到等待确认提示时先查状态，尤其是清除、回退和任务完成操作 |
| 当前由奥创管理 | 退出奥创并等待服务接管后核对生效条件。暂停自动调档、低电量和热保护均会改变最终档位 |
| 硬件回读缺失 | 核对供电、开合盖、场景与驱动。离电开盖时查功率限额回读。逐核回退会设置保护标记，重新启用前须单独进行稳定性验证 |
| 诊断导出 | 历史与诊断中确认后将白名单字段及最多 60 个趋势点保存在当前用户 LocalAppData 下的 RogxPowerDaemon/Reports。每份限 64 KiB，五份轮换。预览模式仅演示 |

## 复测

交互预览可用 `Pilot.exe --preview quick`，最后一个参数也可用 center 或 widget。独立互斥量、合成状态和内存设置避免访问真实控制管道。测试输出选用独立新目录。

```powershell
Pilot.exe --selftest .\preview175 --preview 175
dotnet run --project ui-test -c Release --no-build -- .\inspect175 175
dotnet run --project ui-test -c Release --no-build -- .\inspect-native native
dotnet run --project ui-test -c Release --no-build -- .\stress-native native stress
dotnet run --project ui-test -c Release --no-build -- .\life-native native lifecycle
```

- 自检生成 16 张客户区与组件图及 layout.json。真实状态自检仅允许在会话 0 执行。Inspect 使用隔离数据和非激活窗口，覆盖快捷四页、中心五页、来源、菜单、确认、错误、回执、键盘、组件与 UIA。100 / 125 / 150 / 175 / 200 是指定缩放，native 跟随系统。stress 记录 100 轮延迟、分配、GC 和句柄。lifecycle 记录托盘内真实窗口打开、失焦、关闭和 10 秒静置后的计时器及资源状态，使用隔离预览和非激活窗口。运行时屏幕需点亮，才可覆盖启用后停表。UIA 测试依赖只在 Inspect 项目内。
- 3.0.1 目标机 175% 检查 5,403 项，103 个自动化元素，快捷客户区 686 × 732，控制中心 1876 × 1200。100 轮首轮单列，余下 99 轮快捷、偏好反馈、控制中心与切页 P95 分别为 63.0、7.4、113.3、152.4 毫秒。第 10 和第 100 轮 GDI 与 USER 对象计数分别为 49 和 11。该测试计时到程序内刷新，实际 DWM 合成、真实触控、跨屏与离电成本需分别实测。
- 管理机隔离验证每种路径三轮，每轮 22 秒、15 次原子替换，包含连发。文件轮询、合并通知、管道通知均带一秒兜底，最终修订全部送达。已收到修订的读取延迟 P95 分别为 970.2、152.9、12.8 毫秒。程序采用可见时订阅文件的方案，保留旧服务兼容性。管道通知为实验原型，测试未计入桌面合成和整机唤醒成本。
- `--benchmark widget 24` 和 `--benchmark center 24` 测离屏渲染。旧 `--compare` 在可见桌面交替显示组件，7 阶段各预热 8 秒、采样 32 秒，只适合短时检查。此前托盘三段均值相差 3.37 W。需要长时间、相同条件的完整配对来验收组件增量 < 0.1 W 和控制中心 < 0.5 W。
