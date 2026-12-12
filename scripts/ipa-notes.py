"""Write installation notes from the exact unsigned IPA delivered by CI."""
from pathlib import Path
import plistlib
import sys
from zipfile import ZipFile

ipa = Path(sys.argv[1])
with ZipFile(ipa) as archive:
    info = plistlib.loads(archive.read('Payload/Native120Probe.app/Info.plist'))
version = info['CFBundleShortVersionString']
build = info['CFBundleVersion']
if not all(isinstance(value, str) and value.strip() and value.isprintable()
           for value in (version, build)):
    raise ValueError('Missing or invalid IPA version or build')

ipa.with_name('READ-BEFORE-INSTALL.txt').write_text(f"""Native120Probe v{version} (build {build})
未签名 IPA。核对 SHA256.txt 后，使用原签名身份覆盖安装。不要卸载旧应用，以免丢失原片和补传队列。
USB 自动连接需要 Windows 0.7.13 或更高版本的完整包。打开两端软件，插入已信任的 USB 线，保持 Apple USB 以太网可用。正常连接无需扫码或选择模式。
请按系统提示解锁、信任电脑并允许本地网络访问。插线无法启动已关闭的手机应用。
断线重连会保留原片并标记中断的对时证据。请连接原电脑补传，已有成绩和固定基准不变。
120fps 采集、实际拔插重连与 10ms 端到端计时精度需分别进行真机验证。
""", encoding='utf-8')
