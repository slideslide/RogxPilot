![ROGX Pilot · 幻 X 的本地电源调度器，适用于 ROG Flow Z13 GZ302EA](Pilot/design/hero.png)

<p align="center">
  <strong><a href="https://github.com/slideslide/RogxPilot/releases/download/v3.1.1/RogxPilot-v3.1.1-win-x64.zip">下载 v3.1.1 · Windows x64</a></strong> &nbsp; · &nbsp;
  <a href="https://github.com/slideslide/RogxPilot/releases/download/v3.1.1/SHA256SUMS.txt">SHA-256</a> &nbsp; · &nbsp;
  <a href="GUIDE.md#安装升级与恢复">安装与升级</a> &nbsp; · &nbsp;
  <a href="Pilot/INTEGRATION.md">客户端手册</a> &nbsp; · &nbsp;
  <a href="https://github.com/slideslide/RogxPilot/issues">反馈问题</a>
</p>

回到家，连上 Wi-Fi，插上原装电源。出门，拔电，合盖。**ROGX Pilot** 用位置、供电和开合盖状态选择 12 种场景。打开托盘能改偏好，进控制中心能追到一次调度的原因、请求值和硬件读回。

## 先在桌面试一下

下载并校验 ZIP，解压后在目录里运行。预览使用模拟数据和内存设置，只需 Windows x64 与 [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
.\Pilot\Pilot.exe --preview networks
```

把 `networks` 换成 `quick`、`center` 或 `widget`，可直接进入快捷面板、控制中心或桌面组件。右键托盘退出预览。

> **实机控制** 已验证幻 X GZ302EA · Ryzen AI Max+ 395。首装需 ASUS System Control Interface、PawnIO 与匹配的 ZenStates-Core。发布包未签名，硬件驱动需单独准备。请先阅读[首装步骤与回退方法](GUIDE.md#安装升级与恢复)。

## 哪些 Wi-Fi 算在家？

**右键托盘 → 家庭网络**，也可以从 **控制中心 → 场景配置** 进入。图中为演示名单。

![托盘第三项“家庭网络”打开名单，示例中已绑定 Orbit 5G 与 Orbit Studio](Pilot/design/networks.png)

- **正在连接**　点当前网络旁的 ＋。想提前加另一个频段，输入完整 SSID 后按 Enter。
- **自动匹配**　连上任一已绑定的名字即可。区分大小写，保留空格，同名的两个频段只需录一次。
- **移出名单**　点垃圾桶，核对名称后点 ✓。安装时添加的网络也能移出和恢复。

首次安装可用 `-ConfigureWifiLater`，之后从托盘添加。自动模式下，空名单且有线判定关闭时会按外出处理，首次合盖前请确认当前判定。[位置优先级、容量与隐私](GUIDE.md#家庭网络)

## 调度器里有什么

| 入口 | 可以观察和控制的内容 |
| --- | --- |
| **Orbit** · 托盘与桌面 | 月蚀或光弦。静息看弧长与选中点，悬停、触控或键盘聚焦读准确数值。组件按需启用 |
| **场景** · 2 × 3 × 2 | 在家和外出，原装电源、PD 和电池，开盖与合盖。可预览单个场景，再提交偏置 |
| **核心与电池** | 逐核 CO、硬件 CC6、APU FAST、整机放电与续航趋势。逐核调校默认关闭，需按芯片验证 |
| **应用与历史** | 纠正应用分类、计量固定任务、检查热保护和回退。学习、帧反馈、后台节能及软调度需主动开启 |

## 从源码复现

服务负责硬件写入，普通用户探针报告前台活动，WinForms 客户端通过本地管道提交带版本号的配置更改。可以单独回放场景决策，或在隔离数据下检查 175% 缩放的界面。

```powershell
dotnet build RogxPilot.sln -c Release
dotnet run --project check -c Release --no-build -- ./check/bin/test-config.json
dotnet run --project ui-test -c Release --no-build -- ./ui-test/bin/inspect175 175
```

提问题时请附版本、机型、供电状态与复现步骤，截图遮盖网络名。能效对照请记录亮度、刷新率、负载和采样时长，注明是整机放电还是单一功率域。

[源码地图](GUIDE.md#源码地图) · [构建与回放](GUIDE.md#构建与离线验证) · [电池测量](GUIDE.md#电池测量) · [示例配置](config.example.json) · [MIT](LICENSE)
