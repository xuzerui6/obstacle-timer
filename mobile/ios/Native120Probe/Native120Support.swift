import Foundation
import CoreMedia

func monoUs() -> Int64 { Int64((CMTimeGetSeconds(CMClockGetTime(CMClockGetHostTimeClock())) * 1_000_000).rounded()) }
func newID() -> String { UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased() }
func int64(_ value: Any?) -> Int64 { (value as? NSNumber)?.int64Value ?? 0 }
func readJSON(_ file: URL) throws -> [String: Any] { try JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any] ?? [:] }
func saveJSON(_ file: URL, _ value: Any) throws { try JSONSerialization.data(withJSONObject: value, options: [.sortedKeys]).write(to: file, options: .atomic) }
func failure(_ message: String) -> NSError { NSError(domain: "Native120Probe", code: 1, userInfo: [NSLocalizedDescriptionKey: message]) }
