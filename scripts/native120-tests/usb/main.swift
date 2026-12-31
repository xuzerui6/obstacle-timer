import Foundation
let tunnel = DirectUsb()
tunnel.start()
for _ in 0..<250 {
    if let ports = tunnel.identity {
        let data = try JSONSerialization.data(withJSONObject: ports)
        FileHandle.standardOutput.write(data + Data([10]))
        let trigger = Thread {
            if readLine() == "probe" {
                for _ in 0..<50 {
                    if tunnel.probe(token: "fixture", session: "session", epoch: "epoch", id: "probe", reply: { bytes, received in
                        if bytes.first == 123 && received > 0 {
                            FileHandle.standardOutput.write(Data("reply-ok\n".utf8))
                        }
                    }) != nil { break }
                    Thread.sleep(forTimeInterval: 0.05)
                }
            }
        }
        trigger.start()
        dispatchMain()
    }
    Thread.sleep(forTimeInterval: 0.04)
}
fatalError("USB loopback listeners did not start")
