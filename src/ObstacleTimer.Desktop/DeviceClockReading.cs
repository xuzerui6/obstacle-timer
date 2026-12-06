namespace ObstacleTimer.Desktop;

public sealed record DeviceClockReading(string DeviceId, string ConnectionId,
    long DeviceTimeUs, long HostUs, string Raw, string Source, string Id = "", string SessionId = "");
