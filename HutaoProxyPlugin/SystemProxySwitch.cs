using Microsoft.Win32;

namespace HutaoProxyPlugin;

internal static class SystemProxySwitch
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    public const int ListenPort = 8888;

    // PAC whitelist mode: the helper serves its own PAC at /proxy.pac and the
    // system proxy is configured through AutoConfigURL instead of a static
    // ProxyServer. Only the miHoYo/HoYoLAB families route through the helper;
    // everything else stays DIRECT. When the helper stops, PAC-honoring
    // clients fall back to DIRECT, so a stopped helper can never take the
    // whole machine offline. The PAC URL scheme must be http/https - .NET and
    // WinINET do not evaluate file:// PAC scripts.
    public static readonly string PacUrl = $"http://127.0.0.1:{ListenPort}/proxy.pac";

    private static bool IsOurPac(string? autoConfigUrl)
        => autoConfigUrl != null && autoConfigUrl.Contains($":{ListenPort}/proxy.pac", StringComparison.Ordinal);

    private static bool IsOurStatic(string? server)
        => server != null && server.Contains($":{ListenPort}", StringComparison.Ordinal);

    public static void Enable()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        if (key == null) return;
        // PAC replaces the static proxy. ProxyEnable must stay 0: keeping a
        // static proxy alongside the PAC would reintroduce a machine-wide
        // black hole when the helper stops (WinINET falls back to the static
        // proxy while the PAC cannot be fetched).
        key.SetValue("AutoConfigURL", PacUrl, RegistryValueKind.String);
        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        TryNotify();
    }

    public static void Disable()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        if (key == null) return;
        string? auto = key.GetValue("AutoConfigURL") as string;
        string? server = key.GetValue("ProxyServer") as string;
        // Only disable if the settings still belong to us - don't clobber
        // other tools' PAC or static proxy configuration.
        if (IsOurPac(auto))
        {
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            TryNotify();
        }
        else if (IsOurStatic(server))
        {
            key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
            TryNotify();
        }
    }

    public static void EnableIfUnowned()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true);
        if (key == null) return;
        var auto = key.GetValue("AutoConfigURL") as string;
        var enable = key.GetValue("ProxyEnable");
        var server = key.GetValue("ProxyServer") as string;
        // Missing values mean the proxy is effectively off. A foreign PAC URL
        // or a non-zero ProxyEnable pointing at a foreign server is genuinely
        // owned by another tool, so we leave it alone. Everything else (off,
        // or our own PAC / static leftovers from earlier versions) is ours to
        // assert - static setups migrate to PAC automatically.
        bool foreignPac = auto != null && !IsOurPac(auto);
        bool foreignStatic = enable is int v && v != 0 && server != null && !IsOurStatic(server);
        if (foreignPac || foreignStatic)
        {
            Logger.Write($"proxy owned by others ({auto ?? server ?? "none"}), not asserting");
        }
        else
        {
            Enable();
        }
    }

    // ---- Machine scope (used by the SYSTEM service at boot) ----
    // HKLM proxy + ProxySettingsPerUser=0 makes the proxy apply to every user
    // session, independent of per-user logon.

    public static void EnableMachine()
    {
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
            policy?.SetValue("ProxySettingsPerUser", 0, RegistryValueKind.DWord);
        }
        catch { }
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
        if (key == null) return;
        key.SetValue("AutoConfigURL", PacUrl, RegistryValueKind.String);
        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
    }

    public static void DisableMachine()
    {
        using RegistryKey? key = Registry.LocalMachine.OpenSubKey(KeyPath, writable: true);
        if (key == null) return;
        string? auto = key.GetValue("AutoConfigURL") as string;
        if (IsOurPac(auto))
        {
            key.DeleteValue("AutoConfigURL", throwOnMissingValue: false);
        }
        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
    }

    private static void TryNotify()
    {
        try
        {
            _ = WinInetNotify.InternetSetOption(default, 39, default, 0);
            _ = WinInetNotify.InternetSetOption(default, 37, default, 0);
        }
        catch
        {
        }
    }
}

internal static class WinInetNotify
{
    [System.Runtime.InteropServices.DllImport("wininet.dll", SetLastError = true)]
    public static extern bool InternetSetOption(nint hInternet, int dwOption, nint lpBuffer, int dwBufferLength);
}
