namespace AgyClip.Models;

public sealed class AppSettings
{
    public DockEdge DefaultDockEdge { get; set; } = DockEdge.Right;
    public WindowDisplayMode DisplayMode { get; set; } = WindowDisplayMode.CompactVertical;
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "glass-dark";
    public bool AutoHideWhenDocked { get; set; } = false;
    public bool CompactStripAutoHideAsPet { get; set; } = true;
    public bool AirDropEnabled { get; set; } = true;
    public string? AirDropDeviceId { get; set; }
    public string? AirDropDeviceName { get; set; }
    public string? AirDropSaveDirectory { get; set; }
    public int AirDropMaxStreams { get; set; }
    public List<string> AirDropTrustedDeviceIds { get; set; } = new();
    public bool RemoteDesktopAllowBackgroundStandby { get; set; }
    public RemoteQualityPreset RemoteDesktopQualityPreset { get; set; } = RemoteQualityPreset.SmartHybrid;
    public int RemoteDesktopBitrateMbps { get; set; } // 0 = Auto by resolution (Moonlight-style high LAN bitrate)
    public bool RemoteDesktopClipboardSync { get; set; } = true;
    public bool RemoteDesktopLiveSubtitlesEnabled { get; set; } = true;
    public bool RemoteDesktopSubtitleLowCpuMode { get; set; } = true;
    public bool AgentCliEnabled { get; set; } = true;
    public List<RemoteAuthorizedDevice> RemoteDesktopAuthorizedDevices { get; set; } = new();
    public bool KvmEnabled { get; set; }
    public string? KvmPairedDeviceId { get; set; }
    public string? KvmPairedDeviceName { get; set; }
    public KvmScreenEdge KvmPeerEdge { get; set; } = KvmScreenEdge.Right;
    public bool KvmClipboardSync { get; set; } = true;
    public List<RemoteAuthorizedDevice> KvmAuthorizedDevices { get; set; } = new();
    public bool IsHiddenToTray { get; set; }
    public DockEdge? CompactPetDockEdge { get; set; }
    public double? CompactPetDockLeft { get; set; }
    public double? CompactPetDockTop { get; set; }
    public int CollapseDelayMs { get; set; } = 350;
    public int ExpandDelayMs { get; set; } = 80;
    public int EdgeStripThickness { get; set; } = 14;
    public double WindowOpacity { get; set; } = 0.96;
    public double WindowWidth { get; set; } = 344;
    public double WindowHeight { get; set; } = 590;
    public double CompactHorizontalWidth { get; set; } = 520;
    public double CompactVerticalHeight { get; set; } = 440;
    public double? LastLeft { get; set; }
    public double? LastTop { get; set; }
    public double? CompactHorizontalLeft { get; set; }
    public double? CompactHorizontalTop { get; set; }
    public double? CompactVerticalLeft { get; set; }
    public double? CompactVerticalTop { get; set; }
    public bool AutoCaptureClipboard { get; set; }
    public bool AutoPasteOnClick { get; set; }
    public bool EnablePetSparkleEffect { get; set; } = true;
    public bool EnableEdgeGlowEffect { get; set; } = true;
    public bool AutoFollowForegroundApp { get; set; } = true;
    public bool ShowTopmostBorder { get; set; } = true;
    public bool UnpinWindowsOnExit { get; set; } = true;
    public int MaxHistoryPerApp { get; set; } = 150;
    public int MaxGlobalHistory { get; set; } = 1500;
    public int MaxItemSizeMb { get; set; } = 50;
    public bool EnableScreenshotCache { get; set; } = true;
    public int ScreenshotCacheMaxMb { get; set; } = 100;
    public string GripPetId { get; set; } = "pixel-cat";
    public string? AppIconPetId { get; set; }
    public bool RunAtStartup { get; set; }
    public uint HotkeyModifiers { get; set; } = 0x0001; // MOD_ALT
    public uint HotkeyVirtualKey { get; set; } = 0x56;  // 'V'
    public uint QuickSaveHotkeyModifiers { get; set; } = 0x0001; // MOD_ALT
    public uint QuickSaveHotkeyVirtualKey { get; set; } = 0x53;  // 'S'
    public uint ScreenshotHotkeyModifiers { get; set; } = 0x0001; // MOD_ALT
    public uint ScreenshotHotkeyVirtualKey { get; set; } = 0x41;  // 'A'
    public uint PinWindowHotkeyModifiers { get; set; } = 0x0001; // MOD_ALT
    public uint PinWindowHotkeyVirtualKey { get; set; } = 0x54;  // 'T'
    public bool TranslateUseDoubleAlt { get; set; } = true;
    public uint TranslateHotkeyModifiers { get; set; } = 0x0001; // MOD_ALT
    public uint TranslateHotkeyVirtualKey { get; set; } = 0x44;  // 'D'
    public bool TranslationUseCustomApi { get; set; }
    public string? TranslationApiBaseUrl { get; set; } = "https://api.deepseek.com/v1";
    public string? TranslationApiKey { get; set; }
    public string? TranslationApiModel { get; set; } = "deepseek-chat";
    public List<string> IgnoredProcesses { get; set; } = new()
    {
        "explorer.exe",
        "keepass.exe",
        "keepassxc.exe",
        "1password.exe",
        "bitwarden.exe",
        "lastpass.exe"
    };
    public bool ExplorerDefaultIgnoreMigrated { get; set; }
    public bool RemoteClipboardSyncDefaultMigrated { get; set; }
    public Dictionary<string, string> AppGroupMappings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, AppStripPlacement> FullscreenStripPlacements { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, WindowDisplayMode> FullscreenPreferredStripModes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> SystemShellExcludedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe",
        "searchhost.exe",
        "searchapp.exe",
        "startmenuexperiencehost.exe",
        "shellexperiencehost.exe",
        "applicationframehost.exe",
        "lockapp.exe"
    };

    public static bool IsSystemShellExcluded(string? appKey) =>
        !string.IsNullOrWhiteSpace(appKey) && SystemShellExcludedProcesses.Contains(appKey!.Trim());

    public bool IsFullscreenPlacementExcluded(string? appKey) =>
        string.IsNullOrWhiteSpace(appKey) ||
        string.Equals(appKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase) ||
        IsSystemShellExcluded(appKey) ||
        IsProcessIgnored(appKey);

    public static string? BuildFullscreenPlacementKey(string? appKey, WindowDisplayMode mode)
    {
        if (string.IsNullOrWhiteSpace(appKey) ||
            string.Equals(appKey, AppProfile.GlobalKey, StringComparison.OrdinalIgnoreCase) ||
            IsSystemShellExcluded(appKey))
        {
            return null;
        }

        if (mode is not (WindowDisplayMode.CompactHorizontal or WindowDisplayMode.CompactVertical))
            return null;

        return $"{appKey!.Trim().ToLowerInvariant()}|{(int)mode}";
    }

    public string ResolveProfileKey(string appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey))
            return AppProfile.GlobalKey;

        var normalized = appKey.Trim().ToLowerInvariant();
        if (AppGroupMappings.TryGetValue(normalized, out var mapped) && !string.IsNullOrWhiteSpace(mapped))
            return mapped.Trim().ToLowerInvariant();

        return normalized;
    }

    public bool IsProcessIgnored(string? appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey))
            return false;

        var normalized = appKey.Trim().ToLowerInvariant();
        return IgnoredProcesses.Any(p => string.Equals(p.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
    }
}

public sealed class AppStripPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double? Length { get; set; }
}
