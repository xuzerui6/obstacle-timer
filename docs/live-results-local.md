# 实时成绩网页 · 本机版

## 操作

1. 在新版 Windows 计时台中打开赛事，进入「赛事设置」，点击「打开实时成绩网页」。
2. 浏览器显示本机已同步后，可以选小项、按号码查找、查看成绩与对阵。在计时台照常确认，无需在网页操作。
3. 需要更正时使用计时台原来的撤销、改判、重赛流程。已用于晋级的成绩仍受竞赛引擎限制。
4. 切换赛事或重启计时台后，从赛事设置再次打开。每次启动使用新的本机地址。旧页面标示更新中断时不再代表当前结果。

## 发布范围

只在 127.0.0.1 随机端口提供只读网页。地址仅用于本机，不能发给其他手机。不要转发计时台的配对地址或把设备服务映射到公网。默认只显示号码。计时台启用姓名公开后，本机预览也显示姓名。单位字段、内部备注、录像和设备标识不会随成绩发布。赛事、组次与小项标题按现场填写的文本显示，避免在标题中录入个人信息。

- 出发顺序按确认的编排显示。实时资格赛复用 QualificationPlace.Calculate 和 Display。正式晋级依据 Seeds。PK 顺序按 ConfirmOrder 提交的结果显示，最终排名复用 Division.Standings。
- 混合团体依照 MixedRace.Results，分项封组且选手有有效确认记录后才有成绩。总用时沿用微秒精度。成绩来源为模拟信号时沿用引擎的限制。
- 只读独立连接从 timing.sqlite 的同一事务取数。网页前台每 1.5 秒核对一次，切回前台立即刷新。服务用 SQLite data_version 检测变化，用 ETag 避免重复下发未变化的公开数据。临时失败保留上次结果并提示。数据库本身保存最新状态，重启直接重建当前结果，不回放过期版本。
- 以上为本机预览流程。固定微信二维码及云端续传见 [现场操作](live-results-rehearsal.md)。web/live/index.html 为演示入口，实际网页通过嵌入程序的 board.html 和 board.js 提供。

## 回归

使用项目 .NET 10 SDK，在仓库根目录运行 dotnet run --project tests/ObstacleTimer.Live.Tests -c Release。浏览器验收需要 Node 24、Chrome 和 web/phone 的 Playwright 依赖。完成 Release 构建后运行 node tests/ObstacleTimer.Live.Tests/browser.cjs。均使用隔离测试库。

本机辅助进程模式支持 ObstacleTimer.Live.exe "赛事目录" --parent 计时台进程号 --open，用于不退出旧版计时台时只读查看该目录。辅助进程只跟随指定目录，切换赛事后请用新版入口。