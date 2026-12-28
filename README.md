# Obstacle Timer · 障碍竞速计时台

## Windows 0.7.21

- 计时台和实时观赛页统一使用 OT 秒表标识。金色数字表示现场走时，设备时钟单独显示。现场走时仅供参考，以确认成绩为准。
- 现场计时的成绩表固定号码、姓名等前列。小窗口向右滚动查看判读与光电记录，也可放大列表。
- 保留 0.7.20 热点恢复和微信自动补传。iPhone 原生应用、计时协议及比赛规则不变。

[![Windows 与手机回归](https://github.com/xuzerui6/obstacle-timer/actions/workflows/regression.yml/badge.svg?branch=main)](https://github.com/xuzerui6/obstacle-timer/actions/workflows/regression.yml)
![Windows x64](https://img.shields.io/badge/Windows_x64-.NET_10-174CC8)
![iPhone](https://img.shields.io/badge/iPhone-120_fps-14775A)

在一台 Windows 电脑上管理赛事、计时和判读。资格赛直接使用 Timy3，PK 赛和混合团体赛通过 iPhone 原片逐帧核对终点。比赛数据保存在本机。

### 上一版下载与说明

> **v0.7.20** 改进微信观赛断网补传。热点恢复后，计时台会自动重新连接并上传最新已确认成绩。最新源码与测试步骤见[开发交接](docs/开发交接.md)。

[下载 Windows x64 安装包](https://github.com/xuzerui6/obstacle-timer/releases/download/v0.7.20/ObstacleTimer-Setup-0.7.20-win-x64.exe) · [下载 iPhone 0.5.16 未签名 IPA](https://github.com/xuzerui6/obstacle-timer/releases/download/v0.7.19/Native120Probe-0.5.16-build26-unsigned.ipa) · [单人比赛流程](docs/单人比赛测试.md) · [现场操作](docs/操作指南.md) · [安装与构建](docs/安装与构建.md) · [开发交接](docs/开发交接.md) · [文档目录](docs/README.md) · [更新记录](CHANGELOG.md) · [反馈问题](https://github.com/xuzerui6/obstacle-timer/issues/new/choose)

混合团体可在「现场计时」停止录像后选择「本组重跑」。保留原录像和成绩，排名只计新组。iPhone 升级请沿用原签名身份覆盖安装，先备份，勿卸载。

## 微信扫码观赛

在「赛事设置」预览成绩，确认后开启「微信扫码观赛」。首次上传成功后可保存二维码。在原电脑、原账号打开同一赛事会沿用该码，断网时照常计时，恢复后自动同步最新结果。需要部署观赛服务并为发布电脑配置凭据，未配置时仍可本机预览。

观众可查看出发名单、已确认成绩、混合团体晋级和 PK 对阵树，点号码追踪选手。默认只公开号码，获准公开姓名后可在二维码窗口勾选。详见[现场操作与断网恢复](docs/live-results-rehearsal.md)。

## 按比赛阶段操作

| 阶段 | 计时与判读 | 在哪里看结果 |
| --- | --- | --- |
| 资格赛 | 每组一人，用 Timy3 记录起终点，无需手机 | 「现场计时」查看总排名。「成绩与历史」可勾选「只看晋级名单」 |
| PK 赛 | 只录像，按过线顺序点选本组选手，不生成用时 | 确认后自动推进，对阵树可查看完整排名 |
| 单板混合团体 | Timy3 起跑，录像逐帧判定终点。先男子后女子 | 两人成绩相加，前四队确认后重新计时决赛 |

### 资格赛排名与自动晋级

下载模板并导入选手，优先沿用公示表组别，按小项一键抽签。单板两轮取最佳，双板一轮。软件按有效人数推荐签表，赛事方核对并列和种子顺序后确认晋级。可选小决赛，默认关闭。

![资格赛榜单，20 人的示例中前 16 名以绿色标为晋级](docs/images/qualification-standings.png)

<details>
<summary>查看现场计时四格界面与常用操作</summary>

![现场计时的选手、组员、终点记录和成绩四格视图](docs/images/field-timing.png)

- 在「赛事设置」核对当前赛事与目录，在「选手与队伍」核对号码。
- 在「现场计时」选择已抽签的小项、核对 Timy3 精度与取整方式，再准备出发。
- 点击「放大列表」检查名单。按 `Esc` 或点击「返回四格」恢复布局。
- 在「成绩与历史」导出记录、备份赛事。两张截图均使用自动化测试生成的虚构选手与示例数据。

</details>

### 混合团体终点判读

1. 连接 [iPhone 客户端](mobile/ios/Native120Probe)，核对组次与原片同步状态。
2. 在「现场计时」将光电或手动 STOP 记录匹配给选手。进入「终点判读」选择本组录像和选手。
3. 点击「光电定位」或「手动 STOP 定位」，也可按 `G`。用 `←` / `→` 逐帧核对，按住 `Shift` 每次跳十帧。
4. 核对开始画面、撞线帧、号码和用时，再确认成绩。手动 STOP 只提供定位参考，定位操作不会自动采用备份成绩。

**精度说明**　120 fps 的标称帧间隔约为 8.33 毫秒。视频用时按[原片时间戳与历史计时基准](docs/固定基准视频计时-0.6.0.md)计算。系统尚未通过 0.01 秒端到端[实测验收](docs/精度验证.md)。

## 安装与参与开发

- **现场人员**　请从团队取得对应安装包或查看 [Releases](https://github.com/xuzerui6/obstacle-timer/releases)。GitHub 源码 ZIP 不含可直接运行的安装包和 Timy3 官方库。升级前请离线备份整个赛事目录。
- **开发人员**　先看[开发交接](docs/开发交接.md)。桌面端采用 WPF、.NET 10、SQLite 和 WebView2，Timy3 由独立的 .NET Framework 4.8 进程接收。开发环境、SDK 导入和打包步骤见[安装与构建](docs/安装与构建.md)。
- **版本识别**　Windows 0.7.20，iOS 工程为 0.5.16 (26)。复现问题时请附提交号、比赛阶段和操作步骤，避免上传真实赛事库、原片或配对信息。
