namespace LanCast;

public sealed record DlnaRenderer(string Id, string Name, Uri Location, Uri ControlUrl, string ServiceType,
    Uri? ConnectionManagerControlUrl = null, string? ConnectionManagerServiceType = null,
    IReadOnlyList<string>? SinkProtocols = null);
