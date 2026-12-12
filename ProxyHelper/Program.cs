using System.Diagnostics;
using System.IO;
using HutaoProxyPlugin;
using Microsoft.Win32;
using System.Security.Cryptography.X509Certificates;

// ProxyHelper: resident reverse-proxy process managed by the Hutao plugin.
// Modes:
//   console (default): --port 8888 --ca-dir <dir> [--reassert] [--token t] [--upstream h]
//     - WMI fallback: with no CLI args, config is read from ProxyHelper.args.json
//   --machine: run with machine-scope proxy (HKLM + ProxySettingsPerUser=0).
//     Used by the "HutaoProxyHelper" scheduled task (SYSTEM, at system startup)
//     so the proxy is up for every user session, independent of user logon.

return ProxyHelperMain.Run(args);

public static class ProxyHelperMain
{
    private static EmbeddedProxy? proxy;
    private static int port = 8888;
    private static string caDir = "";
    private static bool reassert = false;
    private static string proxyToken = "";
    private static string upstreamHost = "";
    private static bool machineScope;

    public static int Run(string[] args)
    {
    try
    {
    Logger.Write("Run entered");
        if (args.Length == 0)
        Logger.Write("step: parsed config");
        {
            try
            {
                string cfgPath = Path.Combine(AppContext.BaseDirectory, "ProxyHelper.args.json");
                if (File.Exists(cfgPath))
                {
                    var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath)).RootElement;
                    if (json.TryGetProperty("Port", out var p)) port = p.GetInt32();
                    if (json.TryGetProperty("CaDir", out var d)) caDir = d.GetString() ?? "";
                    if (json.TryGetProperty("Token", out var t)) proxyToken = t.GetString() ?? "";
                    if (json.TryGetProperty("UpstreamHost", out var u)) upstreamHost = u.GetString() ?? "";
                    if (json.TryGetProperty("Reassert", out var r)) reassert = r.GetBoolean();
                    if (json.TryGetProperty("Machine", out var m)) machineScope = m.GetBoolean();
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("config read failed: " + ex.Message); }
        }
        for (int i = 0; i < args.Length; i++)
        {
        Logger.Write("step: cli parse done");
            if (args[i] == "--port" && i + 1 < args.Length) port = int.Parse(args[++i]);
            else if (args[i] == "--ca-dir" && i + 1 < args.Length) caDir = args[++i];
            else if (args[i] == "--reassert") reassert = true;
            else if (args[i] == "--token" && i + 1 < args.Length) proxyToken = args[++i];
            else if (args[i] == "--upstream" && i + 1 < args.Length) upstreamHost = args[++i];
            else if (args[i] == "--machine") machineScope = true;
        }
        if (caDir == null)
        {
            Console.Error.WriteLine("--ca-dir required");
            return 2;
        }

        var mutex = new Mutex(true, "HutaoProxyPluginHelper", out bool createdNew);
        if (!createdNew)
        {
            return 0; // already running
        }
        Logger.Write("step: mutex acquired");

        X509Certificate2 ca = LoadCaWaitingForUserKeys(caDir);

        X509Certificate2 caPublicOnly = new X509Certificate2(ca.Export(X509ContentType.Cert)); // no private key
        var storeLocation = machineScope ? StoreLocation.LocalMachine : StoreLocation.CurrentUser;
        Logger.Write("step: ca loaded");
        if (!CertKit.IsCaInstalled(caPublicOnly, storeLocation))
        {
            CertKit.InstallCa(caPublicOnly, storeLocation);
        }

        if (string.IsNullOrEmpty(upstreamHost)) { Console.Error.WriteLine("--upstream required"); return 2; }
        Logger.Write("step: upstream ok");
        for (int attempt = 1; attempt <= 30; attempt++)
        {
            try
            {
                // 凭据管理器是令牌权威源（插件设置页保存即写入）; args.json/命令行值作回退。
        string effectiveToken = CredentialStore.Get() ?? proxyToken;
        Logger.Write($"helper token source: {(CredentialStore.Get() != null ? "credential-manager" : "args")}");
        proxy = new EmbeddedProxy(ca, port, effectiveToken, upstreamHost);
            Logger.Write("step: proxy constructing");
                proxy.Start();
                break;
            }
            catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
            {
                proxy?.Dispose();
                proxy = null;
                Console.Error.WriteLine($"port {port} busy, retry {attempt}/30");
                Thread.Sleep(1000);
            }
        }
        if (proxy == null)
        {
            Console.Error.WriteLine($"could not bind port {port} after retries");
            return 3;
        }

        if (machineScope)
        {
        Logger.Write("step: machine branch entered");
            Logger.Write("machine branch entered");
            // 启动时模式: 清理可能残留的旧 Run 键 (含用户登录自启时代留下的 HKCU 键)。
            try
            {
                using var runCleanup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                runCleanup?.DeleteValue("HutaoProxyPlugin", throwOnMissingValue: false);
            }
            catch { }

            // 安全网: 任何在启用代理之后发生的崩溃, 先尽力关闭代理再退出。
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try { SystemProxySwitch.DisableMachine(); } catch { }
                try { Logger.Write("machine-mode crashed: " + e.ExceptionObject); } catch { }
            };

            // 确认端口确实在监听之后才允许打开系统代理。
            bool listening = false;
            for (int i = 0; i < 50; i++)
            {
                Thread.Sleep(100);
                if (System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties()
                    .GetActiveTcpListeners().Any(p => p.Port == port)) { listening = true; break; }
            }
            if (!listening) { Console.Error.WriteLine("port not listening, proxy NOT enabled"); return 4; }

            // 所有可能失败的步骤都已通过, 现在才打开系统代理。
            try
            {
                SystemProxySwitch.EnableMachine();
                if (reassert) StartMachineReassertLoop();
                Logger.Write($"helper started (machine scope), port={port}, reassert={reassert}");
            }
            catch (Exception ex)
            {
                try { SystemProxySwitch.DisableMachine(); } catch { }
                Console.Error.WriteLine("machine enable failed: " + ex.Message);
                return 5;
            }

            // 驻留运行, 直到系统关机或进程被杀。
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        SystemProxySwitch.EnableIfUnowned();

        // 启动时模式: helper 由胡桃启动时拉起, 不再登录自启。清理旧 Run 键避免开机拉起。
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            run?.DeleteValue("HutaoProxyPlugin", throwOnMissingValue: false);
        }
        catch { }

        // 生命周期: 随胡桃启动由插件拉起 (不再登录自启); 仅卸载插件时停止。
        Logger.Write($"helper started, port={port}, reassert={reassert}");

        if (reassert)
        {
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10));
                    try
                    {
                        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                        var enable = key?.GetValue("ProxyEnable");
                        var server = key?.GetValue("ProxyServer") as string;
                        // Re-assert only when nothing else owns the proxy.
                        if (enable is int v && v == 0)
                        {
                            SystemProxySwitch.EnableIfUnowned();
                        }
                        else if (server != null && server.Contains(":8888") == false && server.Contains(":7897") == false)
                        {
                            // someone set an unknown proxy; leave it alone
                        }
                    }
                    catch { }
                }
            });
        }

        Thread.Sleep(Timeout.Infinite);
        return 0;
    }
    catch (Exception ex)
    {
        try { System.IO.File.WriteAllText(System.IO.Path.Combine(AppContext.BaseDirectory, "crash.txt"), ex.ToString()); } catch { }
        Logger.Write("FATAL: " + ex.ToString());
        return 99;
    }
    }

    // 导入 CA 需要把私钥写入用户配置文件的密钥存储。开机早期(例如用户登录前由计划任务启动)
    // 该存储可能还不可用, 导入会抛 CryptographicException。此时不应退出:
    // helper 一旦退出, 代理就一直不可用, 直到有其它进程重新拉起它。
    // 最长等待 10 分钟并重试; 等待期间本实例一直持有互斥锁, 其它实例照旧视为“已在运行”而退出。
    private static X509Certificate2 LoadCaWaitingForUserKeys(string caDir)
    {
        var wait = Stopwatch.StartNew();
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return CertKit.LoadOrCreateCa(caDir);
            }
            catch (System.Security.Cryptography.CryptographicException) when (wait.Elapsed < TimeSpan.FromMinutes(10))
            {
                Logger.Write($"CA import attempt {attempt} failed; user key store not ready, retrying in 2s");
                Thread.Sleep(2000);
            }
        }
    }

    private static void StartMachineReassertLoop()
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                try
                {
                    using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
                    var enable = key?.GetValue("ProxyEnable");
                    var server = key?.GetValue("ProxyServer") as string;
                    if (enable is int v && v == 0)
                    {
                        SystemProxySwitch.EnableMachine();
                    }
                    else if (server != null && server.Contains(":8888") == false && server.Contains(":7897") == false)
                    {
                        // foreign proxy; leave alone
                    }
                }
                catch { }
            }
        });
    }
}
