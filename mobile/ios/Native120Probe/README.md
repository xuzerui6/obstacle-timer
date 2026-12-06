# 原生120fps与Timy3时间对齐

0.2.0在原验机App中增加协议v4配对、持续时间采样、Timy3设备时间锚点和原生逐帧人工复核。沿用原Bundle ID和签名身份覆盖安装，保留既有原片。兼容Windows 0.5.7，无需替换正在运行的电脑程序。旧FinishCamera仍为v1参考，不作为v4正式客户端。

这版保存本机判读和时间依据，可导出或USB取回；不提交电脑正式成绩，不提供电脑实时预览。软件对齐尚未校准USB和相机曝光延迟，不能宣称达到10ms。

## 0.2.0 时间对齐使用

1. 结束旧网页绑定的组次并关闭旧相机网页，保留手机USB网络。电脑保持Timy3在线。
2. 在App点「扫码连接电脑」，扫描电脑「设备与配对」当前二维码。也可粘贴完整配对链接。首次出现iOS本地网络提示时，由用户允许。HTTP设置页二维码会转换到电脑对应HTTPS端口；使用系统证书验证，不绕过证书信任。
3. 等待「电脑已连接」、Timy3最新USB读数及对齐估算时间更新。RTT和偏差波动只表示网络采样状态，不代表计时准确度。
4. 在电脑准备组次、进入待发令并按Timy3 START。手机靠近冲线时手动开始120fps录像；也可提前录像。录像绑定开始时看到的组次，后来的组次不能替换它的起跑事件。
5. 手机手动停止后，用时间轴和上一帧/下一帧选择实际撞线画面。显示该帧估算Timy3时间和相对本组START的用时。没有组次START、有效同步、USB锚点或帧时钟核验时，相应时间留空。
6. 输入号码并点「保存此帧时间与截图」，为每人另存UUID记录和截图，同组共用原片。不会覆盖既有判读或修改电脑排名。电脑结束组次不会代替手机停录。

帧时钟来自CoreMedia转换的逐帧采集时间；MP4轨道使用1,000,000 ticks/s，避免默认600 ticks/s造成约±833μs量化偏差。封装后逐帧核对相对PTS，无法对应则不生成视频用时。不是用录像按钮时间或帧数除以标称帧率。

每段录像保存`frames.json`、`capture-session.json`、`timy-alignment.json`：原始同步四时刻、电脑HMAC样本凭据、映射版本、会话、原始USB时间、设备连接、组次START与逐帧采集时钟。连接恢复持续重新采样；每帧只用附近5秒内的映射及3秒内的USB锚点，RTT>100ms或样本偏差波动>20ms时保留待处理。电脑重启、USB重连、设备时钟回拨或跨午夜使该段时间映射待核验；不自动改用另一时钟。旧录像不套用当前会话的时间。

配对token保存在系统Keychain，二维码密钥不保存到录像或报告；不通过互联网发送原片。自动确认正式视频成绩继续关闭。

## 为什么先验机

用户的iPhone 17 Pro在当前网页中60fps可开启、120fps请求被拒绝或卡住。硬件原生录像能力与Safari采集接口不同。此包通过AVFoundation查询支持格式，只显示120fps模式并固定min/max帧间隔为1/120；不降到60fps，也不插帧。

原片由AVAssetWriter实时编码，保存实际文件PTS、CoreMedia时间对应、掉帧计数。停止后按原片PTS报告平均帧率、P95和最大间隔。至少1200帧、无已报告掉帧、平均120±2.4fps、P95≤9.5ms且最大间隔≤10ms才显示采集检查通过。**通过仅指这段原片的采集检查，不证明Timy3同步或10ms计时准确度。**

## 没有Mac时的构建

仓库中的[iOS云构建](../../../.github/workflows/ios-native120.yml)使用GitHub标准macOS runner，先运行11项帧率统计检查、无效时间戳崩溃复现、实际MP4编码/读取及微秒PTS对应、时间映射/会话隔离回归，再用本地TLS测试服务验证真实原生HTTP配对和v4文本WebSocket同步，最后用Xcode构建iPhone App。产物`Native120Probe-unsigned.ipa`、符号和SHA256保存在Actions附件中；没有签名，不能直接点击安装。云端不需要Apple密码、证书或比赛数据。

本地Mac也可执行：

```sh
xcodebuild -project mobile/ios/Native120Probe.xcodeproj -scheme Native120Probe -configuration Release -sdk iphoneos -destination 'generic/platform=iOS' -derivedDataPath artifacts/ios-120 CODE_SIGNING_ALLOWED=NO build
```

## Windows安装前仍需要完成

需要选择签名安装方式。Sideloadly等Windows工具可用用户自己的Apple账号签名IPA，通常还依赖Apple设备支持组件；应核对其官方要求，不自动替换当前可用的USB驱动。账号、密码、验证码由用户自己在所选择的可信工具输入，不进入源码或GitHub。

免费账号签名通常7天需续签；这条路线先用于验机，不能把未签名包或云编译成功说成已安装/已验证120fps。安装第三方签名软件及账号登录应在明确选择后进行。

## 实机测试

1. 关闭网页及其他App相机，安装签名后的验机包。
2. 打开「120帧验机」，允许相机权限，选择实际列出的120fps模式，点击开始。
3. 固定手机、在充足光线下连续录制至少10秒，再停止并读取原片报告。不要在录像中切到后台。
4. 用「导出原片与逐帧报告」保存三个文件，或通过Apple Devices的USB文件共享取回`Native120Runs`目录。所有测试原片保留，不覆盖先前录像。
5. 现场已接受约119.86fps、存在少量掉帧的采集表现，本版保留原始掉帧提示。采集表现接受不代表Timy3端到端时间精度已验收；本版不创建达标配置。

官方依据：[iPhone 17 Pro规格](https://support.apple.com/en-us/125090)、[AVFoundation帧间隔](https://developer.apple.com/documentation/avfoundation/avcapturedevice/activevideominframeduration)、[GitHub标准runner](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)、[Sideloadly安装与签名说明](https://sideloadly.io/faq)。

## 0.1.1 停录修复

两份实机崩溃均为读取原片PTS时的Swift数值转换陷阱。改用有校验的CoreMedia有理数转换；零帧结束标记不当作画面，多帧缓冲区逐样本读取。真实画面的无效时间戳报可恢复错误，不伪造时间或删除原片。封装后先保存采集计数，再建立索引；重复点停录不会重复处理。

「恢复上次原片报告」不打开相机，可读取旧版闪退后留下的最新原片。旧版没有保存的丢帧计数显示未知，不据此宣告采集通过，不重建或估算计时时钟。更新须使用原签名身份覆盖安装，勿卸载原App。

2026-12-06通过USB取回的两段1080×1920原片，按实际MP4样本PTS测得：2228帧、平均119.785fps、P95间隔8.333ms、最大33.333ms；3097帧、平均119.760fps、P95间隔8.333ms、最大50ms。证明原生高帧率采集已经发生，但两段均存在帧间隔缺口，不能宣告稳定120fps验收或10ms计时精度达标。原片与崩溃日志仅留本地，不提交仓库。
