using System;
using System.IO;

namespace HutaoProxyPlugin;

internal static class Logger
{
    private static readonly object Lock = new();
    public static string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SnapHutaoRemastered", "HutaoProxyPlugin");

    private const string FileName = "proxy.log";
    private const long MaxLogBytes = 32 * 1024 * 1024; // rotate at 32 MiB
    private const int KeepRotations = 2;               // proxy.log.1 / proxy.log.2

    // Verbose per-request traces (raw headers, per-read progress). Off by default;
    // set environment HUTAO_PROXY_VERBOSE=1 to enable for a session.
    public static bool Verbose { get; } =
        Environment.GetEnvironmentVariable("HUTAO_PROXY_VERBOSE") == "1";

    public static void Write(string message)
    {
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(Dir);
                string path = Path.Combine(Dir, FileName);
                RotateIfNeeded(path);
                File.AppendAllText(path,
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
        }
        catch
        {
        }
    }

    public static void WriteVerbose(string message)
    {
        if (Verbose) Write(message);
    }

    private static void RotateIfNeeded(string path)
    {
        try
        {
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists || fi.Length < MaxLogBytes) return;

            string oldest = Path.Combine(Dir, FileName + "." + KeepRotations);
            if (File.Exists(oldest))
            {
                try { File.Delete(oldest); } catch { }
            }
            for (int i = KeepRotations - 1; i >= 1; i--)
            {
                string src = Path.Combine(Dir, FileName + "." + i);
                if (File.Exists(src))
                {
                    try { File.Move(src, Path.Combine(Dir, FileName + "." + (i + 1)), overwrite: true); } catch { }
                }
            }
            try { File.Move(path, Path.Combine(Dir, FileName + ".1"), overwrite: true); } catch { }
        }
        catch
        {
        }
    }
}
