# Obstacle Timer · 障碍竞速计时台

[![Windows 与手机回归](https://github.com/xuzerui6/obstacle-timer/actions/workflows/regression.yml/badge.svg?branch=main)](https://github.com/xuzerui6/obstacle-timer/actions/workflows/regression.yml)
![Windows x64](https://img.shields.io/badge/Windows_x64-.NET_10-174CC8)
![iPhone](https://img.shields.io/badge/iPhone-120_fps-14775A)

在一台 Windows 电脑上管理赛事、计时和判读。资格赛直接使用 Timy3，PK 赛和混合团体赛通过 iPhone 原片逐帧核对终点。比赛数据保存在本机。

[现场操作](docs/操作指南.md) · [安装与构建](docs/安装与构建.md) · [开发交接](docs/开发交接.md) · [文档目录](docs/README.md) · [更新记录](CHANGELOG.md) · [反馈问题](https://github.com/xuzerui6/obstacle-timer/issues/new/choose)

## 按比赛阶段操作

| 阶段 | 计时与判读 | 在哪里看结果 |
| --- | --- | --- |
| 资格赛 | 每组一人，用 Timy3 记录起终点，无需手机 | 「现场计时」查看总排名。「成绩与历史」可勾选「只看晋级名单」 |
| PK 赛 | Timy3 共同起跑，按选手判读录像。匹配终点记录后按 `G` 定位 | 「终点判读」核对当前帧、选手与采用成绩 |
| 混合团体 | 支持按组录像和终点判读 | 团队名单、棒次和晋级编排仍处于预览阶段 |

### 资格赛排名

默认取前 16 名，可以调整名额。同一号码取最好有效成绩。若两人并列争夺最后一个名额，系统显示「并列待裁定」，由裁判处理。排名会随确认或更正更新，**暂不会自动创建下一轮 PK 组次**。

![资格赛榜单，20 人的示例中前 16 名以绿色标为晋级](docs/images/qualification-standings.png)

<details>
<summary>查看现场计时四格界面与常用操作</summary>

![现场计时的选手、组员、终点记录和成绩四格视图](docs/images/field-timing.png)

- 在「赛事设置」核对当前赛事与目录，在「选手与队伍」核对号码。
- 在「现场计时」选择阶段、勾选人员、核对 Timy3 精度与取整方式，再准备出发。
- 点击「放大列表」检查名单。按 `Esc` 或点击「返回四格」恢复布局。
- 在「成绩与历史」导出记录、备份赛事。两张截图均使用自动化测试生成的虚构选手与示例数据。

</details>

### 终点判读

1. 连接 [iPhone 客户端](mobile/ios/Native120Probe)，核对组次与原片同步状态。
2. 在「现场计时」将光电或手动 STOP 记录匹配给选手。进入「终点判读」选择本组录像和选手。
3. 点击「光电定位」或「手动 STOP 定位」，也可按 `G`。用 `←` / `→` 逐帧核对，按住 `Shift` 每次跳十帧。
4. 核对开始画面、撞线帧、号码和用时，再确认成绩。手动 STOP 只提供定位参考，定位操作不会自动采用备份成绩。

**精度说明**　120 fps 的标称帧间隔约为 8.33 毫秒。视频用时按[原片时间戳与历史计时基准](docs/固定基准视频计时-0.6.0.md)计算。系统尚未通过 0.01 秒端到端[实测验收](docs/精度验证.md)。

## 安装与参与开发

- **现场人员**　请从团队取得对应安装包或查看 [Releases](https://github.com/xuzerui6/obstacle-timer/releases)。GitHub 源码 ZIP 不含可直接运行的安装包和 Timy3 官方库。升级前请离线备份整个赛事目录。
- **开发人员**　先看[开发交接](docs/开发交接.md)。桌面端采用 WPF、.NET 10、SQLite 和 WebView2，Timy3 由独立的 .NET Framework 4.8 进程接收。开发环境、SDK 导入和打包步骤见[安装与构建](docs/安装与构建.md)。
- **版本识别**　当前 Windows 工程版本仍为 `0.7.15`，iOS 工程为 `0.5.6 (16)`。本次主线更新未另发安装包，复现问题时请附提交号、比赛阶段和操作步骤，避免上传真实赛事库、原片或配对信息。
