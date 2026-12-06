# 原生120fps验机包

独立测试App，仅验证设备原生120fps采集。不会配对Timy3、不提交成绩、不提供电脑实时预览，也不替换Windows计时程序。旧FinishCamera仍为v1参考，不作为v4正式客户端。

## 为什么先验机

用户的iPhone 17 Pro在当前网页中60fps可开启、120fps请求被拒绝或卡住。硬件原生录像能力与Safari采集接口不同。此包通过AVFoundation查询支持格式，只显示120fps模式并固定min/max帧间隔为1/120；不降到60fps，也不插帧。

原片由AVAssetWriter实时编码，保存实际文件PTS、CoreMedia时间对应、掉帧计数。停止后按原片PTS报告平均帧率、P95和最大间隔。至少1200帧、无已报告掉帧、平均120±2.4fps、P95≤9.5ms且最大间隔≤10ms才显示采集检查通过。**通过仅指这段原片的采集检查，不证明Timy3同步或10ms计时准确度。**

## 没有Mac时的构建

仓库中的[iOS云构建](../../../.github/workflows/ios-native120.yml)使用GitHub标准macOS runner，先运行9项纯时间戳统计回归，再用Xcode构建iPhone App。产物`Native120Probe-unsigned.ipa`与SHA256保存在Actions附件中；没有签名，不能直接点击安装。云端不需要Apple密码、证书或比赛数据。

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
5. 先确认真实原片达到120fps；后续才能将原生采集接入v4多人组次、手机/电脑时间映射、实时预览和复核。此验机包不完成这些比赛功能，也不创建达标配置。

官方依据：[iPhone 17 Pro规格](https://support.apple.com/en-us/125090)、[AVFoundation帧间隔](https://developer.apple.com/documentation/avfoundation/avcapturedevice/activevideominframeduration)、[GitHub标准runner](https://docs.github.com/en/actions/reference/runners/github-hosted-runners)、[Sideloadly安装与签名说明](https://sideloadly.io/faq)。
