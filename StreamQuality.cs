namespace LanCast;

public sealed record StreamQuality
{
    private StreamQuality(string name, int width, int height, int framesPerSecond, int videoBitrateKbps)
    {
        Name = name;
        MaximumWidth = width;
        MaximumHeight = height;
        FramesPerSecond = framesPerSecond;
        VideoBitrateKbps = videoBitrateKbps;
    }

    public string Name { get; }
    public int MaximumWidth { get; }
    public int MaximumHeight { get; }
    public int FramesPerSecond { get; }
    public int VideoBitrateKbps { get; }
    public int TransportBitrateKbps => VideoBitrateKbps + 2000;
    public int KeyFrameInterval => FramesPerSecond / 2;
    public string DisplayName => $"{Name} · {VideoBitrateKbps / 1000} Mbps";

    public static StreamQuality Hd60 { get; } = new("720p · 60 fps", 1280, 720, 60, 10000);
    public static StreamQuality FullHd30 { get; } = new("1080p · 30 fps", 1920, 1080, 30, 10000);
    public static StreamQuality FullHd60 { get; } = new("1080p · 60 fps", 1920, 1080, 60, 10000);
    public static IReadOnlyList<StreamQuality> Presets { get; } = Array.AsReadOnly(new[] { Hd60, FullHd30, FullHd60 });
}
