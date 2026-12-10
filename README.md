<div align="center">

# Obstacle Timer · 障碍竞速计时

**Timy3 共同起跑 · iPhone 120fps 录像 · 电脑人工逐帧判读**

[![自动化检查](https://github.com/xuzerui6/obstacle-timer/actions/workflows/regression.yml/badge.svg)](https://github.com/xuzerui6/obstacle-timer/actions/workflows/regression.yml)
![Windows 0.7.13](https://img.shields.io/badge/Windows-0.7.13-C0F069?labelColor=14202B)
![iPhone 0.5.5](https://img.shields.io/badge/iPhone-0.5.5-ADBFCC?labelColor=14202B)

[开始使用](docs/操作指南.md) · [安装与构建](docs/安装与构建.md) · [全部文档](docs/README.md) · [版本记录](CHANGELOG.md) · [反馈问题](https://github.com/xuzerui6/obstacle-timer/issues/new/choose)

</div>

面向多人集体出发的障碍竞速现场。Timy3 记录共同起跑，手机在选手接近终点时手动录像；裁判在电脑选择每人的撞线画面、匹配号码并确认成绩。无需自动躯干检测，也无需云端账户。

## 现场界面

![现场计时：四个列表、找人和批量勾选](docs/images/field-timing.png)

*界面预览使用100名虚构测试选手，无真实比赛记录。*

0.7.13配合手机0.5.5实现插USB自动连接，不需要扫码或选择连接模式，详见[USB自动连接](docs/USB自动连接-0.7.13.md)。继续支持[光电定位](docs/光电定位修复-0.7.12.md)、[赛后备份匹配](docs/赛后光电门备份匹配-0.7.11.md)、组次编辑与批量删除恢复。自动对时保留可复算依据；未知USB和相机固定延迟仍未校准，未宣称达到10ms，详见[精度说明](docs/自动对时与精度改进-0.7.10.md)。旧手机仍兼容备用连接；自动USB连接需要覆盖安装0.5.5。

## 能做什么

| 工作 | 操作 |
| --- | --- |
| 多人共同起跑 | 勾选本组人员，收到一次 Timy3 START 后共同计时 |
| 录像与监看 | iPhone 原生120fps采集，软件内实时监看，停录后自动补传原片 |
| 人工判读 | 可调终点线，拖动与逐帧回放，全屏保留操作和时间 |
| 时间计算 | 选定基准帧并固定历史 Timy3 时间，再按原片实际时间间隔计算后续帧 |
| 成绩管理 | 按号码确认成绩、排名、导出、保留更正历史，支持未出发／未完成／取消资格 |
| 光电备份 | 独立保存终点事件，裁判明确确认后才采用备份成绩 |

## 一组比赛怎样完成

1. **连接**：Timy3 通过USB接电脑，手机App扫描电脑当前二维码配对。手机可用USB有线网络，也可用同一局域网；无需互联网。
2. **准备**：在「现场计时」找人并勾选，核对小数位与取整方式，准备整组、进入待发令。
3. **起跑与录像**：Timy3 START共同起跑；选手接近终点时，手机手动开启相机，整组连续录像。
4. **选帧**：停录并同步后，在「录像回放」选定开始画面，再逐人选择撞线画面、保存判读。
5. **确认**：核对号码和用时，确认成绩计入排名。未处理记录可保留待复核，继续下一组。

完整步骤见[操作指南](docs/操作指南.md)。

## 计时精度的当前状态

**视频计时精度尚未通过端到端验收，不宣称已达到0.01秒。** 120fps每帧约8.33ms，仍需计入相机、同步、USB和选帧误差。当前没有实测达标配置，视频自动确认保持关闭；模拟成绩不进入正式排名。

人工视频时间采用 **基准帧对应的历史电计时间＋原片实际时间差**，不以网络消息到达或监看画面的延迟计时。光电备份保留独立来源。详见[固定基准视频计时](docs/固定基准视频计时-0.6.0.md)与[精度验证](docs/精度验证.md)。

## 安装、源码与开发

| 部分 | 当前实现 |
| --- | --- |
| 电脑 | Windows x64、C#、WPF、.NET10、SQLite |
| Timy3 接收 | 独立 .NET Framework4.8 x64 进程，官方USB库 |
| 手机 | iPhone 原生App0.5.5，AVFoundation采集与原片时间戳 |
| 通信 | 本地HTTPS／WebSocket，USB连接可由Apple设备以太网承载 |
| 数据 | 本机保存原片、截图、起跑记录、判读和成绩历史 |

[安装与构建说明](docs/安装与构建.md)列明安装包获取现状、开发环境、Timy3 SDK导入、测试与打包步骤。仓库提供源码与构建脚本，**尚未发布公开的Windows安装包**。

自动化覆盖核心计时、SQLite／HTTP、WPF列表与操作、内嵌监看、浏览器原片判读和iOS构建。自动化通过不等于真机现场与10ms精度验收；各版本验证范围见[版本记录](CHANGELOG.md)及[文档目录](docs/README.md)。

旧的 `mobile/android` 与 `mobile/ios/FinishCamera` 为早期参考实现；当前iPhone客户端位于 [Native120Probe](mobile/ios/Native120Probe)。
