using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Reflection;

namespace HutaoProxyPlugin;

internal static class HelperProcess
{
    public const int Port = 8888;
    private const string HelperName = "ProxyHelper";
    private static Process? process;
    private static DataReceivedEventHandler? errHandler;
    private static DataReceivedEventHandler? outHandler;

    /// <summary>确保辅助进程在运行(带休眠的自启 + 首次复制到稳定目录)。返回 false 表示拉起失败,调用方可退回进程内代理。</summary>
    public static bool EnsureRunning(string caDir, string ownAssemblyDir, string token = "", string upstreamHost = "")
    {
        try
        {
                        if (IsPortAlive())
            {
                if (ShouldRestart(caDir, token, upstreamHost))
                {
                    Logger.Write("helper config changed, restarting helper");
                    StopAndDeregister();
                    Thread.Sleep(500);
                }
                else
                {
                    Logger.Write("helper already running");
                    // 启动时模式: 不写登录自启 Run 键; 清理可能残留的旧键。
                    string? existingExe = FindHelperExe(ownAssemblyDir);
                    if (existingExe != null)
                    {
                        try
                        {
                            using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                            run?.DeleteValue("HutaoProxyPlugin", throwOnMissingValue: false);
                        }
                        catch { }
                    }
                    return true;
                }
            }

            string stableDir = caDir;
            string sourceExe = FindHelperExe(ownAssemblyDir);
            if (sourceExe == null)
            {
                Logger.Write("helper exe not found in package");
                return false;
            }

            Directory.CreateDirectory(stableDir);
            string sourceDir = Path.GetDirectoryName(sourceExe)!;
            foreach (string file in Directory.GetFiles(sourceDir, HelperName + ".*"))
            {
                if (file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)) continue;
                string name = Path.GetFileName(file);
                string target = Path.Combine(stableDir, name);
                if (!File.Exists(target) || File.GetLastWriteTime(target) < File.GetLastWriteTime(file))
                {
                    File.Copy(file, target, overwrite: true);
                }
            }
            string targetExe = Path.Combine(stableDir, HelperName + ".exe");

            process = Process.Start(new ProcessStartInfo
            {
                FileName = targetExe,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = $"--port {Port} --ca-dir \"{stableDir}\" --reassert --token \"{token}\" --upstream \"{upstreamHost}\"",
            });
            // 启动时模式: 由胡桃启动时拉起, 不写登录自启 Run 键; 清理残留旧键。
            try
            {
                using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
                run?.DeleteValue("HutaoProxyPlugin", throwOnMissingValue: false);
            }
            catch { }
            // OS 级保底: helper 加入 Job Object, 宿主死亡时内核立即终止它。
            // 常驻模式下宿主(胡桃)退出不应杀 helper - 因此不使用 KILL_ON_JOB_CLOSE 绑定。
            errHandler = (_, e) => { if (e.Data != null) Logger.Write($"[helper-stderr] {e.Data}"); };
            outHandler = (_, e) => { if (e.Data != null) Logger.Write($"[helper-stdout] {e.Data}"); };
            process.ErrorDataReceived += errHandler;
            process.OutputDataReceived += outHandler;
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();

            // 等待监听就绪;辅助进程存活即视为成功(它自己会完成绑定并接管系统代理)
            for (int i = 0; i < 75; i++)
            {
                if (IsPortAlive())
                {
                    Logger.Write("helper spawned and listening");
                    return true;
                }
                bool alive = false;
                try { alive = !process!.HasExited; } catch { }
                if (alive && i % 10 == 9)
                {
                    Logger.Write($"helper starting, waiting ({i + 1}/75)");
                }
                if (!alive)
                {
                    Logger.Write("helper exited before listening");
                    return false;
                }
                Thread.Sleep(200);
            }
            Logger.Write("helper did not become ready in time; assuming it will");
            return true;
        }
        catch (Exception ex)
        {
            Logger.Write($"EnsureRunning failed: {ex}");
            return false;
        }
    }

    private static string? FindHelperExe(string ownAssemblyDir)
    {
        string[] candidates =
        {
            Path.Combine(ownAssemblyDir, "lib", "ProxyHelper", HelperName + ".exe"),
            Path.Combine(ownAssemblyDir, "lib", HelperName + ".exe"),
            Path.Combine(ownAssemblyDir, HelperName + ".exe"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }
        return null;
    }

    private static bool IsPortAlive()
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(System.Net.IPAddress.Loopback, Port).WaitAsync(TimeSpan.FromMilliseconds(400));
            connect.Wait(400);
            if (client.Connected) return true;
            client.Close();
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>停止辅助进程并移除自启项(仅卸载/禁用时调用)。</summary>
    public static void StopAndDeregister()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName(HelperName))
            {
                try
                {
                    Logger.Write($"killing helper pid={p.Id}");
                    p.Kill();
                    p.WaitForExit(5000);
                    Logger.Write($"helper pid={p.Id} exited={p.HasExited}");
                }
                catch (Exception ex)
                {
                    Logger.Write($"kill helper failed: {ex.Message}");
                }
            }
        }
        catch { }

        // 关键: 解除对插件程序集代码的委托引用并释放 Process 对象,
        // 否则默认上下文中的 Process 永久钉住 collectible ALC, 禁用后无法卸载。
        try
        {
            if (process != null)
            {
                if (errHandler != null) process.ErrorDataReceived -= errHandler;
                if (outHandler != null) process.OutputDataReceived -= outHandler;
                process.Dispose();
            }
        }
        catch { }
        finally
        {
            process = null;
            errHandler = null;
            outHandler = null;
        }
        try
        {
            using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            run?.DeleteValue("HutaoProxyPlugin", throwOnMissingValue: false);
        }
        catch { }
        SystemProxySwitch.Disable();
    }

    // 以插件传入的内存值同步 helper: 写入新配置文件, 杀掉所有旧 helper 进程, 按新配置重新拉起。
    // 用于"设置保存后自动同步", 无需重启胡桃。
    public static bool RestartWithNewConfig(string caDir, string ownAssemblyDir, string token, string upstreamHost)
    {
        try
        {
            WriteArgsJson(caDir, token, upstreamHost);
            foreach (var p in Process.GetProcessesByName(HelperName))
            {
                try { p.Kill(true); } catch { }
            }
            process = null;
            // 等待旧进程释放 8888, 避免 EnsureRunning 误判"already running"
            for (int i = 0; i < 25 && IsPortAlive(); i++) Thread.Sleep(200);
            bool ok = EnsureRunning(caDir, ownAssemblyDir, token, upstreamHost);
            Logger.Write($"helper config sync: {(ok ? "restarted with new config" : "restart failed")}");
            return ok;
        }
        catch (Exception ex)
        {
            Logger.Write($"helper config sync failed: {ex.Message}");
            return false;
        }
    }

    private static void WriteArgsJson(string caDir, string token, string upstreamHost)
    {
        try
        {
            var payload = new
            {
                Port = Port,
                CaDir = caDir,
                Token = token,
                UpstreamHost = upstreamHost,
                Reassert = true,
            };
            File.WriteAllText(Path.Combine(caDir, "ProxyHelper.args.json"),
                System.Text.Json.JsonSerializer.Serialize(payload));
        }
        catch (Exception ex)
        {
            Logger.Write($"write args.json failed: {ex.Message}");
        }
    }

    private static bool ShouldRestart(string caDir, string token, string upstreamHost)
    {
        try
        {
            string cfgPath = Path.Combine(caDir, "ProxyHelper.args.json");
            if (!File.Exists(cfgPath)) return true;
            var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath)).RootElement;
            string existingToken = json.TryGetProperty("Token", out var t) ? t.GetString() ?? "" : "";
            string existingUpstream = json.TryGetProperty("UpstreamHost", out var u) ? u.GetString() ?? "" : "";
            return existingToken != token || existingUpstream != upstreamHost;
        }
        catch
        {
            return true;
        }
    }

}

