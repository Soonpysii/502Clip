using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgyClip.Models;
using Windows.Devices.WiFiDirect;
using Windows.Foundation;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace AgyClip.Services;

/// <summary>
/// Safe dual-mode hotspot host/join service for 502Clip LAN AirDrop:
/// - Online (active physical Wi-Fi/Ethernet): uses Windows native NetworkOperatorTetheringManager
///   to avoid crashing Wi-Fi 7 / MLO drivers (Intel BE201 Netwaw18 5002/5005) and snapshots/restores
///   the user's Mobile Hotspot configuration on stop.
/// - Truly offline (no connected physical network): uses typed WiFiDirectAdvertisementPublisher
///   with awaited Stopped transition, full COM release, and DNS resolver cache flush on teardown.
/// </summary>
public sealed class AirDropWifiDirectService : IDisposable
{
    public const string DefaultPassword = "88888888";

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DnsFlushResolverCache();

    private readonly object _sync = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private NetworkOperatorTetheringManager? _tetheringManager;
    private bool _usingNativeTethering;
    private bool _attachedExistingHotspot;
    private string? _savedOrigSsid;
    private string? _savedOrigPass;
    private TetheringWiFiBand _savedOrigBand = TetheringWiFiBand.Auto;
    private bool _hasSavedOrigConfig;

    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectAdvertisement? _publisherAdv;
    private WiFiDirectLegacySettings? _publisherLegacy;
    private TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs>? _publisherStatusHandler;

    private bool _disposed;

    public bool IsRunning { get; private set; }
    public bool ReusedExistingHotspot { get; private set; }
    public string? CurrentSsid { get; private set; }
    public string? CurrentPassword { get; private set; }
    public static string? LastConnectedPreviousSsid { get; private set; }
    public static string? LastJoinedHotspotSsid { get; private set; }

    public event Action<string>? StatusMessageChanged;

    public static bool IsSupported => true;

    public static string GenerateSsid(string? deviceName = null)
    {
        string suffix = GenerateHexSuffix();
        // Windows Wi-Fi Direct Legacy AP requires SSID prefix "DIRECT-xx"
        string clean = SanitizeAsciiSsidTag(deviceName);
        string candidate = string.IsNullOrEmpty(clean)
            ? $"DIRECT-50-502Clip-{suffix}"
            : $"DIRECT-50-502Clip-{clean}-{suffix}";
        return candidate.Length > 32 ? candidate.Substring(0, 32) : candidate;
    }

    public static string GenerateNativeHotspotSsid(string? deviceName = null)
    {
        string suffix = GenerateHexSuffix();
        string clean = SanitizeAsciiSsidTag(deviceName);
        string candidate = string.IsNullOrEmpty(clean)
            ? $"502Clip-{suffix}"
            : $"502Clip-{clean}-{suffix}";
        return candidate.Length > 32 ? candidate.Substring(0, 32) : candidate;
    }

    private static string GenerateHexSuffix()
    {
        byte[] rnd = new byte[2];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(rnd);
        return BitConverter.ToString(rnd).Replace("-", string.Empty);
    }

    private static string SanitizeAsciiSsidTag(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var sb = new StringBuilder(8);
        foreach (char c in input!)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
            {
                sb.Append(c);
                if (sb.Length >= 8) break;
            }
        }
        return sb.ToString();
    }

    public static bool IsPhysicalHostProfile(string? profileName, uint ianaInterfaceType, int connectivityLevel)
    {
        if (connectivityLevel <= 0) return false;
        // 6 = Ethernet, 71 = IEEE 802.11 Wi-Fi; reject 53 (PropVirtual/TUN), 131 (Tunnel), 24 (Loopback), etc.
        if (ianaInterfaceType != 6 && ianaInterfaceType != 71) return false;

        string name = profileName ?? string.Empty;
        if (ContainsAny(name,
                "clash", "mihomo", "wintun", "sing-box", "shadowsocks", "v2ray",
                "wireguard", "tailscale", "zerotier", "tap-windows", "openvpn",
                "vmware", "vethernet", "hyper-v", "wsl", "docker", "bluetooth",
                "vpn", "utun", "tun0", "tun ", " tun"))
            return false;

        return !ContainsWord(name, "meta");
    }

    public static bool HasActiveTunOrVpnAdapter()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                bool hasIpv4 = nic.GetIPProperties().UnicastAddresses
                    .Any(u => u.Address.AddressFamily == AddressFamily.InterNetwork);
                if (!hasIpv4) continue;

                if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    return true;

                string combined = $"{nic.Name} {nic.Description}";
                if (ContainsAny(combined,
                        "clash", "mihomo", "wintun", "sing-box", "shadowsocks", "v2ray",
                        "wireguard", "tailscale", "openvpn", "tap-windows") ||
                    ContainsWord(combined, "meta"))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public static string? ParseCurrentConnectedSsid(string? netshOutput)
    {
        if (string.IsNullOrWhiteSpace(netshOutput)) return null;
        foreach (Match m in Regex.Matches(netshOutput, @"^\s*SSID\s*:\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            string val = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(val))
                return val;
        }
        return null;
    }

    public static bool Is502ClipHotspotSsid(string? ssid)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return false;
        string s = ssid!.Trim();
        return s.StartsWith("502Clip-", StringComparison.OrdinalIgnoreCase) ||
               (s.StartsWith("DIRECT-", StringComparison.OrdinalIgnoreCase) &&
                s.IndexOf("502Clip", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private static bool ContainsAny(string? text, params string[] keywords)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var kw in keywords)
        {
            if (text!.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    private static bool ContainsWord(string text, string word)
    {
        int idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
            int end = idx + word.Length;
            bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk) return true;
            idx = end;
        }
        return false;
    }

    private static void FlushDnsCache()
    {
        try { DnsFlushResolverCache(); } catch { }
    }

    public async Task<AirDropWifiHotspotStartResult> StartAsync(string? deviceName, CancellationToken ct)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);

            var physicalProfile = FindBestPhysicalHostProfile();
            if (physicalProfile is not null)
                return await StartNativeTetheringAsync(physicalProfile, deviceName, ct).ConfigureAwait(false);

            return await StartOfflineWifiDirectAsync(deviceName, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static ConnectionProfile? FindBestPhysicalHostProfile()
    {
        try
        {
            var candidates = new List<(ConnectionProfile Profile, int Score)>();
            void TryAdd(ConnectionProfile? p)
            {
                if (p?.NetworkAdapter is null) return;
                uint iana = p.NetworkAdapter.IanaInterfaceType;
                int level = (int)p.GetNetworkConnectivityLevel();
                if (!IsPhysicalHostProfile(p.ProfileName, iana, level)) return;
                int score = level * 100 + (iana == 6 ? 20 : 10);
                candidates.Add((p, score));
            }

            try { TryAdd(NetworkInformation.GetInternetConnectionProfile()); } catch { }
            try
            {
                foreach (var p in NetworkInformation.GetConnectionProfiles())
                    TryAdd(p);
            }
            catch { }

            return candidates.OrderByDescending(c => c.Score).Select(c => c.Profile).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private async Task<AirDropWifiHotspotStartResult> StartNativeTetheringAsync(
        ConnectionProfile profile,
        string? deviceName,
        CancellationToken ct)
    {
        NetworkOperatorTetheringManager? mgr = null;
        bool configuredModified = false;
        string? origSsid = null;
        string? origPass = null;
        TetheringWiFiBand origBand = TetheringWiFiBand.Auto;

        try
        {
            var cap = NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile);
            if (cap != TetheringCapability.Enabled)
                return new AirDropWifiHotspotStartResult { Success = false, Error = $"{AppLocalization.T("Str_AirDrop_WifiErrGeneric")}: {cap}" };

            mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
            if (mgr.TetheringOperationalState == TetheringOperationalState.On)
            {
                var existing = mgr.GetCurrentAccessPointConfiguration();
                lock (_sync)
                {
                    _tetheringManager = mgr;
                    _usingNativeTethering = true;
                    _attachedExistingHotspot = true;
                    _hasSavedOrigConfig = false;
                    CurrentSsid = existing.Ssid;
                    CurrentPassword = existing.Passphrase;
                    ReusedExistingHotspot = true;
                    IsRunning = true;
                }
                string? existingIp = await WaitForHotspotIpv4Async(ct).ConfigureAwait(false);
                return new AirDropWifiHotspotStartResult
                {
                    Success = true,
                    Ssid = existing.Ssid,
                    Password = existing.Passphrase,
                    LocalIp = existingIp
                };
            }

            var origCfg = mgr.GetCurrentAccessPointConfiguration();
            origSsid = origCfg.Ssid;
            origPass = origCfg.Passphrase;
            origBand = origCfg.Band;

            string ssid = GenerateNativeHotspotSsid(deviceName);
            string password = DefaultPassword;

            // Keep user's existing band (typically Auto) so Windows picks a safe concurrent channel
            var newCfg = new NetworkOperatorTetheringAccessPointConfiguration
            {
                Ssid = ssid,
                Passphrase = password,
                Band = origBand
            };
            await mgr.ConfigureAccessPointAsync(newCfg).AsTask(ct).ConfigureAwait(false);
            configuredModified = true;

            var startRes = await mgr.StartTetheringAsync().AsTask(ct).ConfigureAwait(false);
            if (startRes.Status != TetheringOperationStatus.Success)
            {
                await RestoreTetheringConfigSafeAsync(mgr, origSsid, origPass, origBand).ConfigureAwait(false);
                string detail = !string.IsNullOrWhiteSpace(startRes.AdditionalErrorMessage)
                    ? startRes.AdditionalErrorMessage
                    : startRes.Status.ToString();
                return new AirDropWifiHotspotStartResult
                {
                    Success = false,
                    Error = TranslateTetheringError(startRes.Status, detail)
                };
            }

            lock (_sync)
            {
                _tetheringManager = mgr;
                _usingNativeTethering = true;
                _attachedExistingHotspot = false;
                _savedOrigSsid = origSsid;
                _savedOrigPass = origPass;
                _savedOrigBand = origBand;
                _hasSavedOrigConfig = true;
                CurrentSsid = ssid;
                CurrentPassword = password;
                ReusedExistingHotspot = false;
                IsRunning = true;
            }

            string? ip = await WaitForHotspotIpv4Async(ct).ConfigureAwait(false);
            return new AirDropWifiHotspotStartResult
            {
                Success = true,
                Ssid = ssid,
                Password = password,
                LocalIp = ip
            };
        }
        catch (OperationCanceledException)
        {
            if (configuredModified && mgr is not null)
                await RestoreTetheringConfigSafeAsync(mgr, origSsid, origPass, origBand).ConfigureAwait(false);
            return new AirDropWifiHotspotStartResult { Success = false, Error = AppLocalization.T("Str_Cancel") };
        }
        catch (Exception ex)
        {
            if (configuredModified && mgr is not null)
                await RestoreTetheringConfigSafeAsync(mgr, origSsid, origPass, origBand).ConfigureAwait(false);
            return new AirDropWifiHotspotStartResult
            {
                Success = false,
                Error = ex.InnerException?.Message ?? ex.Message
            };
        }
    }

    private async Task<AirDropWifiHotspotStartResult> StartOfflineWifiDirectAsync(string? deviceName, CancellationToken ct)
    {
        string ssid = GenerateSsid(deviceName);
        string password = DefaultPassword;
        var statusTcs = new TaskCompletionSource<(WiFiDirectAdvertisementPublisherStatus Status, WiFiDirectError Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            var publisher = new WiFiDirectAdvertisementPublisher();
            var adv = publisher.Advertisement;
            adv.IsAutonomousGroupOwnerEnabled = true;
            adv.ListenStateDiscoverability = WiFiDirectAdvertisementListenStateDiscoverability.Normal;

            var legacy = adv.LegacySettings;
            legacy.IsEnabled = true;
            legacy.Ssid = ssid;
            legacy.Passphrase.Password = password;

            TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs> handler =
                (_, args) =>
                {
                    if (args.Status is WiFiDirectAdvertisementPublisherStatus.Started or WiFiDirectAdvertisementPublisherStatus.Aborted)
                        statusTcs.TrySetResult((args.Status, args.Error));
                    if (args.Status is WiFiDirectAdvertisementPublisherStatus.Stopped or WiFiDirectAdvertisementPublisherStatus.Aborted)
                    {
                        IsRunning = false;
                        RaiseStatus(args.Status == WiFiDirectAdvertisementPublisherStatus.Aborted
                            ? TranslateError(args.Error.ToString())
                            : string.Empty);
                    }
                };
            publisher.StatusChanged += handler;

            lock (_sync)
            {
                _publisher = publisher;
                _publisherAdv = adv;
                _publisherLegacy = legacy;
                _publisherStatusHandler = handler;
                _usingNativeTethering = false;
                ReusedExistingHotspot = false;
                CurrentSsid = ssid;
                CurrentPassword = password;
            }

            publisher.Start();

            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var winner = await Task.WhenAny(statusTcs.Task, Task.Delay(5000, timeoutCts.Token)).ConfigureAwait(false);
                if (winner != statusTcs.Task)
                {
                    await StopCoreAsync().ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return new AirDropWifiHotspotStartResult { Success = false, Error = AppLocalization.T("Str_AirDrop_WifiErrRadio") };
                }
                timeoutCts.Cancel();
            }

            var outcome = await statusTcs.Task.ConfigureAwait(false);
            if (outcome.Status != WiFiDirectAdvertisementPublisherStatus.Started)
            {
                await StopCoreAsync().ConfigureAwait(false);
                return new AirDropWifiHotspotStartResult { Success = false, Error = TranslateError(outcome.Error.ToString()) };
            }

            IsRunning = true;
            string? ip = await WaitForHotspotIpv4Async(ct).ConfigureAwait(false);
            return new AirDropWifiHotspotStartResult
            {
                Success = true,
                Ssid = ssid,
                Password = password,
                LocalIp = ip
            };
        }
        catch (OperationCanceledException)
        {
            await StopCoreAsync().ConfigureAwait(false);
            return new AirDropWifiHotspotStartResult { Success = false, Error = AppLocalization.T("Str_Cancel") };
        }
        catch (Exception ex)
        {
            await StopCoreAsync().ConfigureAwait(false);
            return new AirDropWifiHotspotStartResult { Success = false, Error = ex.InnerException?.Message ?? ex.Message };
        }
    }

    private static async Task<string?> WaitForHotspotIpv4Async(CancellationToken ct)
    {
        for (int i = 0; i < 8 && !ct.IsCancellationRequested; i++)
        {
            string? ip = FindWifiDirectIpv4();
            if (!string.IsNullOrEmpty(ip)) return ip;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return null;
    }

    private static string TranslateTetheringError(TetheringOperationStatus status, string detail) => status switch
    {
        TetheringOperationStatus.WiFiDeviceOff => AppLocalization.T("Str_AirDrop_WifiErrRadio"),
        TetheringOperationStatus.OperationInProgress => AppLocalization.T("Str_AirDrop_WifiErrBusy"),
        _ => string.IsNullOrWhiteSpace(detail)
            ? AppLocalization.T("Str_AirDrop_WifiErrGeneric")
            : $"{AppLocalization.T("Str_AirDrop_WifiErrGeneric")}: {detail}"
    };

    private static string TranslateError(string errorCode) => errorCode?.ToUpperInvariant() switch
    {
        "RADIONOTAVAILABLE" => AppLocalization.T("Str_AirDrop_WifiErrRadio"),
        "RESOURCEINUSE" => AppLocalization.T("Str_AirDrop_WifiErrBusy"),
        _ => string.IsNullOrEmpty(errorCode)
            ? AppLocalization.T("Str_AirDrop_WifiErrGeneric")
            : $"{AppLocalization.T("Str_AirDrop_WifiErrGeneric")}: {errorCode}"
    };

    private static async Task RestoreTetheringConfigSafeAsync(
        NetworkOperatorTetheringManager mgr,
        string? ssid,
        string? pass,
        TetheringWiFiBand band)
    {
        if (string.IsNullOrWhiteSpace(ssid)) return;
        try
        {
            var restore = new NetworkOperatorTetheringAccessPointConfiguration
            {
                Ssid = ssid,
                Passphrase = pass ?? string.Empty,
                Band = band
            };
            await Task.WhenAny(mgr.ConfigureAccessPointAsync(restore).AsTask(), Task.Delay(3000)).ConfigureAwait(false);
        }
        catch { }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        NetworkOperatorTetheringManager? mgr;
        bool usingNative;
        bool attachedExisting;
        bool hasOrig;
        string? origSsid;
        string? origPass;
        TetheringWiFiBand origBand;

        WiFiDirectAdvertisementPublisher? pub;
        WiFiDirectAdvertisement? adv;
        WiFiDirectLegacySettings? legacy;
        TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs>? handler;

        lock (_sync)
        {
            mgr = _tetheringManager;
            usingNative = _usingNativeTethering;
            attachedExisting = _attachedExistingHotspot;
            hasOrig = _hasSavedOrigConfig;
            origSsid = _savedOrigSsid;
            origPass = _savedOrigPass;
            origBand = _savedOrigBand;

            pub = _publisher;
            adv = _publisherAdv;
            legacy = _publisherLegacy;
            handler = _publisherStatusHandler;

            _tetheringManager = null;
            _usingNativeTethering = false;
            _attachedExistingHotspot = false;
            _hasSavedOrigConfig = false;
            _savedOrigSsid = null;
            _savedOrigPass = null;
            _publisher = null;
            _publisherAdv = null;
            _publisherLegacy = null;
            _publisherStatusHandler = null;
            ReusedExistingHotspot = false;
            IsRunning = false;
        }

        bool touchedAny = false;

        if (usingNative && mgr is not null)
        {
            touchedAny = true;
            if (!attachedExisting)
            {
                try
                {
                    if (mgr.TetheringOperationalState != TetheringOperationalState.Off)
                        await Task.WhenAny(mgr.StopTetheringAsync().AsTask(), Task.Delay(6000)).ConfigureAwait(false);

                    for (int i = 0; i < 8 && mgr.TetheringOperationalState != TetheringOperationalState.Off; i++)
                        await Task.Delay(250).ConfigureAwait(false);
                }
                catch { }

                if (hasOrig)
                    await RestoreTetheringConfigSafeAsync(mgr, origSsid, origPass, origBand).ConfigureAwait(false);
            }
        }

        if (pub is not null)
        {
            touchedAny = true;
            var stoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TypedEventHandler<WiFiDirectAdvertisementPublisher, WiFiDirectAdvertisementPublisherStatusChangedEventArgs> stopWaiter =
                (_, args) =>
                {
                    if (args.Status is WiFiDirectAdvertisementPublisherStatus.Stopped or WiFiDirectAdvertisementPublisherStatus.Aborted)
                        stoppedTcs.TrySetResult(true);
                };

            try { pub.StatusChanged += stopWaiter; } catch { }
            try
            {
                if (pub.Status is WiFiDirectAdvertisementPublisherStatus.Started or WiFiDirectAdvertisementPublisherStatus.Created)
                {
                    pub.Stop();
                    await Task.WhenAny(stoppedTcs.Task, Task.Delay(3000)).ConfigureAwait(false);
                }
            }
            catch { }

            try { pub.StatusChanged -= stopWaiter; } catch { }
            if (handler is not null) { try { pub.StatusChanged -= handler; } catch { } }

            ReleaseComQuietly(legacy);
            ReleaseComQuietly(adv);
            ReleaseComQuietly(pub);
        }

        if (touchedAny)
            FlushDnsCache();
    }

    private static void ReleaseComQuietly(object? obj)
    {
        if (obj is null) return;
        try
        {
            if (Marshal.IsComObject(obj))
                Marshal.FinalReleaseComObject(obj);
        }
        catch { }
    }

    public void Stop()
    {
        try
        {
            if (!_usingNativeTethering && _publisher is null && _tetheringManager is null) return;
            Task.Run(StopAsync).Wait(4500);
        }
        catch { }
    }

    public static string? FindWifiDirectIpv4()
    {
        try
        {
            string? fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                string desc = nic.Description ?? string.Empty;
                string name = nic.Name ?? string.Empty;
                bool isDirect = desc.IndexOf("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                name.IndexOf("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                desc.IndexOf("Hosted Network", StringComparison.OrdinalIgnoreCase) >= 0;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (isDirect) return ip;
                    if (ip.StartsWith("192.168.137.", StringComparison.Ordinal))
                        fallback ??= ip;
                }
            }
            return fallback;
        }
        catch { }
        return null;
    }

    public static async Task<List<AirDropWifiNetworkEntry>> ScanNearbyHotspotsAsync(CancellationToken ct)
    {
        string output = await RunNetshAsync("wlan show networks", ct).ConfigureAwait(false);
        return ParseNetshNetworksOutput(output);
    }

    public static List<AirDropWifiNetworkEntry> ParseNetshNetworksOutput(string? output)
    {
        var results = new List<AirDropWifiNetworkEntry>();
        if (string.IsNullOrWhiteSpace(output)) return results;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in Regex.Matches(output, @"^\s*SSID\s+\d+\s*:\s*(.+?)\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
        {
            string ssid = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(ssid) || !seen.Add(ssid)) continue;
            results.Add(new AirDropWifiNetworkEntry { Ssid = ssid, Is502Clip = Is502ClipHotspotSsid(ssid) });
        }

        return results
            .OrderByDescending(x => x.Is502Clip)
            .ThenBy(x => x.Ssid, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string BuildWlanProfileXml(string? ssid, string? password)
    {
        string safeSsid = SecurityElement.Escape(ssid ?? string.Empty) ?? string.Empty;
        string safePass = SecurityElement.Escape(password ?? string.Empty) ?? string.Empty;
        return
            "<?xml version=\"1.0\"?>" +
            "<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">" +
            $"<name>{safeSsid}</name>" +
            "<SSIDConfig><SSID>" +
            $"<name>{safeSsid}</name>" +
            "</SSID></SSIDConfig>" +
            "<connectionType>ESS</connectionType>" +
            "<connectionMode>manual</connectionMode>" +
            "<MSM><security><authEncryption>" +
            "<authentication>WPA2PSK</authentication>" +
            "<encryption>AES</encryption>" +
            "<useOneX>false</useOneX>" +
            "</authEncryption><sharedKey>" +
            "<keyType>passPhrase</keyType>" +
            "<protected>false</protected>" +
            $"<keyMaterial>{safePass}</keyMaterial>" +
            "</sharedKey></security></MSM>" +
            "</WLANProfile>";
    }

    public static async Task<(bool Ok, string Value)> ConnectToHotspotAsync(string? ssid, string? password, CancellationToken ct)
    {
        string s = (ssid ?? string.Empty).Trim();
        string p = (password ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(p)) p = DefaultPassword;
        if (string.IsNullOrEmpty(s)) return (false, AppLocalization.T("Str_AirDrop_WifiErrNoSsid"));
        if (p.Length < 8 || p.Length > 63) return (false, AppLocalization.T("Str_AirDrop_WifiErrPassLen"));

        try
        {
            string ifaceOut = await RunNetshAsync("wlan show interfaces", ct).ConfigureAwait(false);
            string? current = ParseCurrentConnectedSsid(ifaceOut);
            if (!string.IsNullOrWhiteSpace(current) && !Is502ClipHotspotSsid(current))
                LastConnectedPreviousSsid = current;
        }
        catch { }

        string tempXml = Path.Combine(Path.GetTempPath(), $"502clip-wlan-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXml, BuildWlanProfileXml(s, p), new UTF8Encoding(false));
            string addOut = await RunNetshAsync($"wlan add profile filename=\"{tempXml}\" user=current", ct).ConfigureAwait(false);
            if (addOut.IndexOf("added", StringComparison.OrdinalIgnoreCase) < 0 &&
                addOut.IndexOf("已添加", StringComparison.Ordinal) < 0 &&
                addOut.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return (false, addOut.Trim());
            }

            string safeSsid = s.Replace("\"", string.Empty);
            string connOut = await RunNetshAsync($"wlan connect name=\"{safeSsid}\"", ct).ConfigureAwait(false);
            if (connOut.IndexOf("completed successfully", StringComparison.OrdinalIgnoreCase) < 0 &&
                connOut.IndexOf("成功", StringComparison.Ordinal) < 0 &&
                connOut.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return (false, connOut.Trim());
            }

            LastJoinedHotspotSsid = safeSsid;
            FlushDnsCache();

            for (int i = 0; i < 20 && !ct.IsCancellationRequested; i++)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                string? wlanIp = FindActiveWifiIpv4();
                if (!string.IsNullOrEmpty(wlanIp))
                    return (true, wlanIp!);
            }
            return (true, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return (false, AppLocalization.T("Str_Cancel"));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    public static async Task<(bool Ok, string Message)> DisconnectAndRestoreWifiAsync(
        string? hotspotSsid,
        string? previousSsid,
        CancellationToken ct)
    {
        try
        {
            await RunNetshAsync("wlan disconnect", ct).ConfigureAwait(false);

            string targetProfile = (hotspotSsid ?? LastJoinedHotspotSsid ?? string.Empty).Trim().Replace("\"", string.Empty);
            if (Is502ClipHotspotSsid(targetProfile))
                await RunNetshAsync($"wlan delete profile name=\"{targetProfile}\"", ct).ConfigureAwait(false);

            LastJoinedHotspotSsid = null;
            string prev = (previousSsid ?? LastConnectedPreviousSsid ?? string.Empty).Trim().Replace("\"", string.Empty);
            if (!string.IsNullOrWhiteSpace(prev))
            {
                await RunNetshAsync($"wlan connect name=\"{prev}\"", ct).ConfigureAwait(false);
                FlushDnsCache();
                return (true, prev);
            }

            FlushDnsCache();
            return (true, string.Empty);
        }
        catch (Exception ex)
        {
            FlushDnsCache();
            return (false, ex.Message);
        }
    }

    private static string? FindActiveWifiIpv4()
    {
        try
        {
            string? fallback = null;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                              (nic.Name ?? string.Empty).IndexOf("wi-fi", StringComparison.OrdinalIgnoreCase) >= 0 ||
                              (nic.Description ?? string.Empty).IndexOf("wireless", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isWifi) continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("192.168.137.", StringComparison.Ordinal)) return ip;
                    fallback ??= ip;
                }
            }
            return fallback;
        }
        catch { return null; }
    }

    private static Task<string> RunNetshAsync(string arguments, CancellationToken ct) =>
        Task.Run(() =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.Default,
                StandardErrorEncoding = Encoding.Default
            };
            using var proc = Process.Start(psi);
            if (proc is null) return string.Empty;
            using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(); } catch { } }))
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(8000);
                return string.IsNullOrEmpty(stderr) ? stdout : stdout + "\n" + stderr;
            }
        }, ct);

    private void RaiseStatus(string msg)
    {
        try { StatusMessageChanged?.Invoke(msg); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _lifecycleLock.Dispose();
    }
}
