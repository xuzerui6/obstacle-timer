// One decoder operation at a time, plus only the newest pending scrub target.
// Completion order must never relabel an old picture as the slider's new frame.
struct NativeFrameSeek {
    private(set) var busy = false
    private var pending: Int?
    mutating func request(_ index: Int) -> Int? {
        if busy { pending = index; return nil }
        busy = true; return index
    }
    mutating func finished() -> Int? {
        if let next = pending { pending = nil; return next }
        busy = false; return nil
    }
}
