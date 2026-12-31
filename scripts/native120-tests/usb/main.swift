import Foundation
let tunnel = DirectUsb()
tunnel.start()
for _ in 0..<250 {
    if let ports = tunnel.identity {
        let data = try JSONSerialization.data(withJSONObject: ports)
        FileHandle.standardOutput.write(data + Data([10]))
        dispatchMain()
    }
    Thread.sleep(forTimeInterval: 0.04)
}
fatalError("USB loopback listeners did not start")
