namespace AgyClip.Models;

public sealed class AppProfile
{
    public const string GlobalKey = "__global__";

    public string AppKey { get; set; } = GlobalKey;
    public string DisplayName { get; set; } = "全局通用";
    public string? ExePath { get; set; }
    public byte[]? IconPng { get; set; }
    public string ProfileKey { get; set; } = GlobalKey;
    public long LastSeenAtUtc { get; set; }
}
