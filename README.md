![ROGX Pilot · 幻 X 的本地电源调度器，适用于 ROG Flow Z13 GZ302EA](Pilot/design/hero.png)

<p align="center">
  <strong><a href="https://github.com/slideslide/RogxPilot/releases/download/v3.1.3/RogxPilot-v3.1.3-win-x64.zip">下载 v3.1.3 · Windows x64</a></strong> &nbsp; · &nbsp;
  <a href="https://github.com/slideslide/RogxPilot/releases/download/v3.1.3/SHA256SUMS.txt">SHA-256</a> &nbsp; · &nbsp;
  <a href="GUIDE.md#安装升级与恢复">安装与升级</a> &nbsp; · &nbsp;
  <a href="Pilot/INTEGRATION.md">客户端手册</a> &nbsp; · &nbsp;
  <a href="https://github.com/slideslide/RogxPilot/issues">反馈问题</a>
</p>

**ROGX Pilot** 是为 ROG 幻 X（GZ302EA）打造的 Windows 电源调度器。连上家里的 Wi-Fi、换用 PD 充电器或拔电出门时，Pilot 会按位置、供电和开合盖状态切换策略。所有设置和学习记录都留在本机。

## 从托盘开始

左键打开快捷面板。选叶片偏向续航，选双波保持均衡，选闪电优先性能。右键打开**主题**，在月蚀、光弦和极光之间切换。

![极光主题下的控制中心，当前电量 78%，充电上限 92%](Pilot/design/aurora.png)

**极光**把电量画在地平线上。亮星是当前电量，星上方的闪电表示正在充电。接电时，白色三角标出驱动已接受的目标。打开**控制中心 → 概览**，拖动右侧滑杆，松手后提交。再次点选相同的上限可重新下发。看「正在充电」旁的瓦数确认电池是否在充电。点「恢复自动」跟随当前场景。

## 先试用，再安装

下载并校验 ZIP，解压后在该目录运行下面的命令。预览使用演示数据，只需 Windows x64 与 [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
.\Pilot\Pilot.exe --preview quick
```

把 `quick` 换成 `widget`、`center` 或 `networks` 可直达桌面组件、控制中心或家庭网络。右键托盘退出预览。

> **硬件控制** 适用于 GZ302EA · Ryzen AI Max+ 395。需 ASUS System Control Interface、PawnIO 与匹配的 ZenStates-Core。发布包未签名，硬件依赖需单独准备。[首装与升级](GUIDE.md#安装升级与恢复)

## 哪些 Wi-Fi 算在家？

**右键托盘 → 家庭网络**，也可以从 **控制中心 → 场景配置** 进入。图中为演示名单。

![托盘第三项“家庭网络”打开名单，示例中已绑定 Orbit 5G 与 Orbit Studio](Pilot/design/networks.png)

- **正在连接**　点当前网络旁的 ＋。想提前加另一个频段，输入完整 SSID 后按 Enter。
- **自动匹配**　连上任一已绑定的名字即可。区分大小写，保留空格，同名的两个频段只需录一次。
- **移出名单**　点垃圾桶，核对名称后点 ✓。安装时添加的网络也能移出和恢复。

首次安装可用 `-ConfigureWifiLater`，之后从托盘添加。自动模式下，空名单且有线判定关闭时会按外出处理，首次合盖前请确认当前判定。[位置优先级、容量与隐私](GUIDE.md#家庭网络)

## 调度与诊断

| 功能 | 能看到什么 |
| --- | --- |
| **12 个场景** | 在家或外出 × 原装电源、PD 或电池 × 开盖或合盖。可对单个场景预览并调整功耗偏置 |
| **功耗与休眠** | 整机放电、APU FAST、逐核功率与硬件 CC6。查看目标值、固件读回与当前控制权 |
| **应用策略** | 纠正应用分类，记录固定任务的能耗。学习、帧反馈、后台节能和软调度按需开启 |
| **稳定性** | 查看逐核 CO 请求、温度保护与异常回退。逐核调校默认关闭，需按芯片验证 |

服务负责硬件控制，普通用户探针提供活动信息，原生 WinForms 客户端通过本地管道提交设置。欢迎附上版本、机型、供电方式和复现步骤来[报告问题](https://github.com/slideslide/RogxPilot/issues)。分享截图前请遮盖网络名称。

[开发指南](https://github.com/slideslide/RogxPilot/blob/main/DEVELOPMENT.md) · [示例配置](config.example.json) · [主题与图例](Pilot/design/README.md) · [MIT](LICENSE)
