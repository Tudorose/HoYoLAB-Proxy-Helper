using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HutaoProxyPlugin;

/// <summary>
/// Embedded HTTP(S) proxy. Rewrites HoYoLAB-family CONNECT tunnels through the
/// reverse proxy (upstream worker) by TLS-terminating with a locally signed cert and
/// re-issuing the request upstream. All other traffic is relayed untouched.
/// </summary>
internal sealed class EmbeddedProxy : IDisposable
{
    // 精确白名单：仅对胡桃实际调用的 API 主机做 TLS 终结并改写到 Worker。
    // 其余域名（原神登录 SDK、遥测、启动器等）一律盲转发，不拦截。
    // 名单来源：proxy.log 中 User-Agent=Snap Hutao 的全量请求统计（2026-11-26）。
    private static readonly HashSet<string> TargetHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "bbs-api-os.hoyolab.com",
        "api-os-takumi.hoyoverse.com",
        "sg-hk4e-api.hoyoverse.com",
        "sg-hyp-api.hoyoverse.com",
        "hyp-api.mihoyo.com",
        "sdk.hoyoverse.com",
        "sdk-webstatic.mihoyo.com",
        "sg-public-api.hoyolab.com",
        "sg-downloader-api.hoyoverse.com",
        "downloader-api.mihoyo.com",
        "act.hoyolab.com",
        "api-account-os.hoyoverse.com",
        "hk4e-sdk-os.hoyoverse.com",
        "hk4e-sdk-os-us.hoyoverse.com",
        "hk4e-sdk-os-s.hoyoverse.com",
        // HoYoLAB web front-ends: region-blocked on a direct CN egress, reachable from the Worker.
        "www.hoyolab.com",
        "wiki.hoyolab.com",
        "bbs-api-os-static.hoyolab.com",
    };

    // Wall-blocked hosts whose clients retry aggressively (measured 425 CONNECT/min
    // per minute from the ChatGPT desktop app). On match: never dial upstream, hold
    // 5s, then answer 502 so the client retry loop stays paced while DNS and outbound
    // sockets are avoided entirely. Log entries are aggregated into 60s windows.
    // oaistatic.com is intentionally NOT listed: it relays fine through blind relay.
    private static readonly string[] TarpitDomainSuffixes = { "chatgpt.com", "openai.com" };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Count, DateTime WindowStart)> TarpitStats = new();

    private static bool IsTarpitHost(string host)
    {
        foreach (var s in TarpitDomainSuffixes)
        {
            if (host.Equals(s, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task TarpitAsync(string host, NetworkStream raw, CancellationToken ct)
    {
        LogTarpit(host);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            byte[] err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await raw.WriteAsync(err, ct);
            await raw.FlushAsync(ct);
        }
        catch { }
        try { raw.Close(); } catch { }
    }

    private static void LogTarpit(string host)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            var entry = TarpitStats.GetOrAdd(host, (0, DateTime.MinValue));
            var total = entry.Count + 1;
            if ((now - entry.WindowStart).TotalSeconds < 60)
            {
                if (TarpitStats.TryUpdate(host, (total, entry.WindowStart), entry)) return;
                continue;
            }
            if (TarpitStats.TryUpdate(host, (0, now), entry))
            {
                Logger.Write(entry.WindowStart == DateTime.MinValue
                    ? $"tarpit {host}: blocked, no upstream dial"
                    : $"tarpit {host}: {total} blocked since {entry.WindowStart:HH:mm:ss}Z");
                return;
            }
        }
    }

    private readonly X509Certificate2 ca;
    private readonly string token;
    private readonly string upstreamHost;
    private readonly HttpClient upstream;
    // Performs the server-side TLS handshake on a client stream for the given host.
    private readonly Func<Stream, string, CancellationToken, Task<Stream>> tlsServer;
    private TcpListener? listener;
    private CancellationTokenSource? cts;
    private Task? acceptLoop;

    public int Port { get; }

    public EmbeddedProxy(X509Certificate2 ca, int port, string token, string upstreamHost,
        Func<Stream, string, CancellationToken, Task<Stream>>? tlsServer = null)
    {
        this.tlsServer = tlsServer ?? AcceptTlsAsync;
        this.ca = ca;
        this.token = token;
        this.upstreamHost = upstreamHost;
        Port = port;
        upstream = new HttpClient(new SocketsHttpHandler
        {
            Proxy = null,
            UseProxy = false,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        });
        upstream.DefaultRequestHeaders.ExpectContinue = false;
    }

    public void Start()
    {
        cts = new CancellationTokenSource();
        listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        acceptLoop = Task.Run(() => AcceptLoopAsync(cts.Token));
        Logger.Write($"proxy started on port {Port}");
    }

    public void Stop()
    {
        cts?.Cancel();
        listener?.Stop();
        try { acceptLoop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    public void Dispose()
    {
        Stop();
        upstream.Dispose();
        cts?.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener!.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        string? connectHost = null;
        using TcpClient c = client;
        try
        {
            NetworkStream raw = c.GetStream();
            connectHost = await ReadConnectTargetAsync(raw, ct);
            if (connectHost == null)
            {
                return;
            }

            bool isTarget = IsTarget(connectHost);
            if (!isTarget)
            {
                if (IsTarpitHost(connectHost))
                {
                    // Wall-blocked retry-storm source: no upstream dial, delayed refusal.
                    await TarpitAsync(connectHost, raw, ct);
                    return;
                }

                // Blind relay to the requested host:443
                Logger.WriteVerbose($"blind relay {connectHost}");
                await raw.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), ct);
                await raw.FlushAsync(ct);
                await RelayAsync(raw, connectHost, 443, ct);
                return;
            }

            // TLS-terminate with a forged cert for the original host.
            await raw.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), ct);
            await raw.FlushAsync(ct);

            Logger.WriteVerbose($"TLS server handshake start for {connectHost}");
            await using Stream clientTls = await tlsServer(raw, connectHost, ct);
            Logger.WriteVerbose($"TLS server handshake OK for {connectHost}");

            await ServeHttpAsync(clientTls, connectHost, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            Logger.Write($"client {connectHost}: {ex.GetType().Name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Write($"proxy error for {connectHost}: {ex}");
        }
    }

    // Default handshake: Windows SChannel. It refuses in-memory private keys, so CertKit persists the
    // leaf key in the user profile. The helper replaces this with ManagedTls to avoid that.
    private async Task<Stream> AcceptTlsAsync(Stream raw, string host, CancellationToken ct)
    {
        var tls = new SslStream(raw, false);
        // Bound the handshake like ManagedTls does (60s): a stalled client that never
        // finishes the TLS handshake would otherwise pin a thread-pool thread forever.
        using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hsCts.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = CertKit.GetLeaf(ca, host),
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13,
            }, hsCts.Token);
            return tls;
        }
        catch
        {
            await tls.DisposeAsync();
            throw;
        }
    }

    private static async Task<string?> ReadConnectTargetAsync(NetworkStream raw, CancellationToken ct)
    {
        var sb = new StringBuilder();
        byte[] buf = new byte[1];
        while (true)
        {
            int n = await raw.ReadAsync(buf, ct);
            if (n == 0)
            {
                return null;
            }
            sb.Append((char)buf[0]);
            string s = sb.ToString();
            if (s.EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
            if (sb.Length > 8192)
            {
                return null;
            }
        }
        string head = sb.ToString();
        string first = head.Split('\n')[0].Trim();
        string[] parts = first.Split(' ');
        if (parts.Length >= 2 && parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            string hostport = parts[1];
            int colon = hostport.LastIndexOf(':');
            return colon > 0 ? hostport[..colon] : hostport;
        }

        // Built-in PAC delivery: AutoConfigURL -> http://127.0.0.1:<port>/proxy.pac
        if (parts.Length >= 2
            && (parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase) || parts[0].Equals("HEAD", StringComparison.OrdinalIgnoreCase))
            && (parts[1] == "/proxy.pac" || parts[1].StartsWith("/proxy.pac?", StringComparison.Ordinal)))
        {
            await ServePacAsync(raw, ct);
            return null;
        }

        // Token delivery for the browser extension: GET /token.json returns the current
        // proxy token so the extension can pick up rotations via its popup button.
        if (parts.Length >= 2
            && parts[0].Equals("GET", StringComparison.OrdinalIgnoreCase)
            && (parts[1] == "/token.json" || parts[1].StartsWith("/token.json?", StringComparison.Ordinal)))
        {
            await ServeTokenJsonAsync(raw, ct);
            return null;
        }

        if (parts.Length >= 2 && Uri.TryCreate(parts[1], UriKind.Absolute, out Uri? abs))
        {
            await RelayPlainHttpAsync(raw, head, abs, ct);
        Logger.Write($"CONNECT target parse failed. first line: {first}");
        }
        return null;
    }
    // Embedded PAC default (whitelist mode). A file named proxy.pac next to the helper
    // executable overrides it, so PAC edits do not require a rebuild.
    private const string EmbeddedPac =
        "function FindProxyForURL(url, host) {\r\n" +
        "    if (dnsDomainIs(host, \"hoyolab.com\") ||\r\n" +
        "        dnsDomainIs(host, \"hoyoverse.com\") ||\r\n" +
        "        dnsDomainIs(host, \"mihoyo.com\")) {\r\n" +
        "        return \"PROXY 127.0.0.1:8888\";\r\n" +
        "    }\r\n" +
        "    return \"DIRECT\";\r\n" +
        "}\r\n";

    private static async Task ServeTokenJsonAsync(NetworkStream raw, CancellationToken ct)
    {
        try
        {
            string effectiveToken = CredentialStore.Get() ?? "";
            byte[] body = Encoding.ASCII.GetBytes("{\"token\":\"" + effectiveToken + "\"}");
            byte[] header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/json\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Content-Length: " + body.Length + "\r\n" +
                "Connection: close\r\n\r\n");
            await raw.WriteAsync(header, ct);
            await raw.WriteAsync(body, ct);
            await raw.FlushAsync(ct);
        }
        catch { }
        try { raw.Close(); } catch { }
    }

    private static async Task ServePacAsync(NetworkStream raw, CancellationToken ct)
    {
        try
        {
            byte[] body;
            try
            {
                body = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "proxy.pac"));
            }
            catch
            {
                body = Encoding.ASCII.GetBytes(EmbeddedPac);
            }
            byte[] header = Encoding.ASCII.GetBytes(
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/x-ns-proxy-autoconfig\r\n" +
                "Content-Length: " + body.Length + "\r\n" +
                "Connection: close\r\n\r\n");
            await raw.WriteAsync(header, ct);
            await raw.WriteAsync(body, ct);
            await raw.FlushAsync(ct);
        }
        catch { }
        try { raw.Close(); } catch { }
    }

    private static bool IsTarget(string host)
    {
        return TargetHosts.Contains(host);
    }

    // A DNS or connect failure happens before anything is written to the upstream socket, so the
    // request can safely be sent again; a failure after the request was written could duplicate a
    // POST and must not be retried.
    private static bool IsSafeToRetry(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (e is SocketException se)
            {
                return se.SocketErrorCode is SocketError.HostNotFound
                    or SocketError.TryAgain
                    or SocketError.NoData
                    or SocketError.ConnectionRefused
                    or SocketError.TimedOut
                    or SocketError.NetworkUnreachable
                    or SocketError.HostUnreachable;
            }
        }

        return false;
    }

    // One transient DNS/connect blip used to surface as an immediate 502; retry twice with a short
    // backoff so a brief outage does not reach the client.
    private async Task<HttpResponseMessage> SendUpstreamAsync(HttpRequestMessage request, CancellationToken ct)
    {
        const int maxAttempts = 3;
        int[] delaysMs = { 0, 700, 2000 };

        // HttpClient refuses to send the same HttpRequestMessage twice, so the body is buffered
        // once and a fresh request is built for every attempt.
        byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders = request.Content?.Headers.ToList();

        for (int attempt = 1; ; attempt++)
        {
            HttpRequestMessage attemptRequest = CloneRequest(request, body, contentHeaders);
            try
            {
                HttpResponseMessage response = await upstream.SendAsync(attemptRequest, HttpCompletionOption.ResponseHeadersRead, ct);
                attemptRequest.Dispose();
                return response;
            }
            catch (Exception ex) when (attempt < maxAttempts && IsSafeToRetry(ex))
            {
                attemptRequest.Dispose();
                Logger.Write($"upstream retry {attempt}/{maxAttempts - 1} after {ex.GetType().Name}: {ex.Message}");
                await Task.Delay(delaysMs[attempt], ct);
            }
        }
    }

    private static HttpRequestMessage CloneRequest(
        HttpRequestMessage source,
        byte[]? body,
        List<KeyValuePair<string, IEnumerable<string>>>? contentHeaders)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (KeyValuePair<string, IEnumerable<string>> header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (body != null)
        {
            clone.Content = new ByteArrayContent(body);
            if (contentHeaders != null)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in contentHeaders)
                {
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
        }

        return clone;
    }
    private async Task ServeHttpAsync(Stream clientTls, string originalHost, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpRequestMessage? upstreamRequest;
            try
            {
                upstreamRequest = await ReadClientRequestAsync(clientTls, originalHost, ct);
            }
            catch (Exception ex)
            {
                Logger.Write($"read request failed for {originalHost}: {ex.Message}");
                return;
            }
            if (upstreamRequest == null)
            {
                return;
            }

            HttpResponseMessage resp;
            try
            {
                resp = await SendUpstreamAsync(upstreamRequest, ct);
            }
            catch (Exception ex)
            {
                upstreamRequest.Dispose();
                Logger.Write($"upstream failed for {originalHost}: {ex.Message}");
                byte[] err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                try { await clientTls.WriteAsync(err, ct); } catch { }
                return;
            }

            using (upstreamRequest)
            Logger.Write($"upstream response for {originalHost}: {(int)resp.StatusCode}");
            {
                try
                {
                    await WriteResponseAsync(clientTls, resp, ct);
                }
                catch (Exception ex)
                {
                    Logger.Write($"write response failed for {originalHost}: {ex.Message}");
                }
            }
            resp.Dispose();
        }
    }

    private async Task<HttpRequestMessage?> ReadClientRequestAsync(Stream tls, string originalHost, CancellationToken ct)
    {
        byte[] leftover;
        string head;
        (head, leftover) = await ReadHeadAsync(tls, ct);
        if (head.Length == 0)
        {
            return null;
        }

        Logger.WriteVerbose($"ReadClientRequest head len={head.Length} leftover={leftover.Length}");
        Logger.WriteVerbose($"HEAD from {originalHost}: {head.Replace("\r\n", " | ")}");

        string[] lines = head.Replace("\r\n", "\n").Split('\n');
        string[] first = lines[0].Split(' ');
        if (first.Length < 2)
        {
            return null;
        }
        string path = first[1];
        var request = new HttpRequestMessage(new HttpMethod(first[0]), new Uri($"https://{upstreamHost}{path}"));

        bool hasContentLength = false;
        long contentLength = 0;
        bool chunked = false;
        List<KeyValuePair<string, string>> contentHeaders = new();
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0) continue;
            int c = line.IndexOf(':');
            if (c <= 0) continue;
            string name = line[..c].Trim();
            string value = line[(c + 1)..].Trim();
            if (name.Equals("Host", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation("X-Original-Host", value);
                continue;
            }
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                hasContentLength = true;
                _ = long.TryParse(value, out contentLength);
                continue;
            }
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    chunked = true;
                }
                continue;
            }
            // Content-* 头属于 HttpContent.Headers; 塞进 HttpRequestHeaders 会被静默丢弃,
            // 导致 POST 的 JSON body 失去 Content-Type, HoYoLAB 返回「参数异常」。
            if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
            {
                contentHeaders.Add(new KeyValuePair<string, string>(name, value));
                continue;
            }
            request.Headers.TryAddWithoutValidation(name, value);
        }
        request.Headers.Host = upstreamHost;
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.TryAddWithoutValidation("x-proxy-token", token);
        }

        if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
        {
            ApplyContentHeaders(request, contentHeaders);
            return request;
        }

        if (chunked)
        {
            byte[] body = await ReadChunkedBodyAsync(tls, leftover, ct);
            request.Content = new ByteArrayContent(body);
            ApplyContentHeaders(request, contentHeaders);
            return request;
        }

        if (hasContentLength && contentLength > 0)
        {
            byte[] body = await ReadBodyAsync(tls, leftover, contentLength, ct);
            request.Content = new ByteArrayContent(body);
        }

        ApplyContentHeaders(request, contentHeaders);
        return request;
    }

    private static void ApplyContentHeaders(HttpRequestMessage request, List<KeyValuePair<string, string>> contentHeaders)
    {
        if (contentHeaders.Count == 0)
        {
            return;
        }

        request.Content ??= new ByteArrayContent(Array.Empty<byte>());
        foreach (KeyValuePair<string, string> header in contentHeaders)
        {
            request.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        Logger.WriteVerbose($"applied content headers: {string.Join(", ", contentHeaders.Select(h => h.Key))}");
    }

    private static async Task<(string Head, byte[] Leftover)> ReadHeadAsync(Stream tls, CancellationToken ct)
    {
        var buffer = new List<byte>();
        byte[] buf = new byte[4096];
        while (true)
        {
            int n = await tls.ReadAsync(buf, ct);
            if (n == 0) { Logger.WriteVerbose($"HEAD read: stream closed, buffered {buffer.Count}"); break; }
            for (int i = 0; i < n; i++) buffer.Add(buf[i]);
            Logger.WriteVerbose($"HEAD read {n} bytes, total {buffer.Count}, headEndFound={IndexOfHeadEnd(buffer) >= 0}");
            int idx = IndexOfHeadEnd(buffer);
            if (idx >= 0)
            {
                string head = Encoding.ASCII.GetString(buffer.ToArray(), 0, idx + 4);
                byte[] leftover = new byte[buffer.Count - idx - 4];
                buffer.CopyTo(idx + 4, leftover, 0, leftover.Length);
                return (head, leftover);
            }
            if (buffer.Count > 256 * 1024) break;
        }
        return (Encoding.ASCII.GetString(buffer.ToArray()), Array.Empty<byte>());
    }

    private static int IndexOfHeadEnd(List<byte> buffer)
    {
        for (int i = 0; i + 3 < buffer.Count; i++)
        {
            if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
            {
                return i;
            }
        }
        return -1;
    }

    private static async Task<byte[]> ReadBodyAsync(Stream tls, byte[] leftover, long contentLength, CancellationToken ct)
    {
        Logger.WriteVerbose($"ReadBodyAsync contentLength={contentLength} leftover={leftover.Length}");
        byte[] body = new byte[contentLength];
        int fromLeftover = (int)Math.Min(leftover.Length, contentLength);
        Array.Copy(leftover, body, fromLeftover);
        int offset = fromLeftover;
        // If we over-read into the body beyond this request length, that would belong to a pipelined
        // request; Chromium/HttpClient do not pipeline, so this does not occur in practice.
        while (offset < contentLength)
        {
            int n = await tls.ReadAsync(body.AsMemory(offset), ct);
            if (n == 0) throw new IOException("client closed during body");
            offset += n;
        }
        return body;
    }

    private static async Task ReadExactlyAsync(Stream tls, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await tls.ReadAsync(buffer.AsMemory(offset), ct);
            if (n == 0) throw new IOException("client closed during body");
            offset += n;
        }
    }

    private static async Task<byte[]> ReadChunkedBodyAsync(Stream tls, byte[] leftover, CancellationToken ct)
    {
        await using Stream bodyStream = new PushbackStream(leftover, tls);
        using var ms = new MemoryStream();
        while (true)
        {
            string sizeLine = await ReadLineAsync(bodyStream, ct);
            int size = Convert.ToInt32(sizeLine.Split(';')[0].Trim(), 16);
            if (size == 0)
            {
                await ReadLineAsync(bodyStream, ct);
                break;
            }
            byte[] chunk = new byte[size];
            await ReadExactlyAsync(bodyStream, chunk, ct);
            ms.Write(chunk);
            await ReadLineAsync(bodyStream, ct);
        }
        return ms.ToArray();
    }

    private static async Task<string> ReadLineAsync(Stream tls, CancellationToken ct)
    {
        var sb = new StringBuilder();
        byte[] buf = new byte[1];
        while (true)
        {
            int n = await tls.ReadAsync(buf, ct);
            if (n == 0) break;
            char ch = (char)buf[0];
            if (ch == '\n') break;
            if (ch != '\r') sb.Append(ch);
            if (sb.Length > 1024) break;
        }
        return sb.ToString();
    }

    private static async Task WriteResponseAsync(Stream tls, HttpResponseMessage resp, CancellationToken ct)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append((int)resp.StatusCode).Append(' ').Append(resp.ReasonPhrase).Append("\r\n");
        foreach (var h in resp.Headers)
        {
            if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string v in h.Value)
            {
                head.Append(h.Key).Append(": ").Append(v).Append("\r\n");
            }
        }
        foreach (var h in resp.Content.Headers)
        {
            if (h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string v in h.Value)
            {
                head.Append(h.Key).Append(": ").Append(v).Append("\r\n");
            }
        }

        bool hasLength = resp.Content.Headers.ContentLength.HasValue;
        if (!hasLength)
        {
            head.Append("Transfer-Encoding: chunked\r\n");
        }
        head.Append("\r\n");
        await tls.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), ct);

        await using Stream content = await resp.Content.ReadAsStreamAsync(ct);
        byte[] buf = new byte[8192];
        while (true)
        {
            int n = await content.ReadAsync(buf, ct);
            if (n == 0) break;
            if (!hasLength)
            {
                await tls.WriteAsync(Encoding.ASCII.GetBytes(n.ToString("X") + "\r\n"), ct);
            }
            await tls.WriteAsync(buf.AsMemory(0, n), ct);
            if (!hasLength)
            {
                await tls.WriteAsync(Encoding.ASCII.GetBytes("\r\n"), ct);
            }
        }
        if (!hasLength)
        {
            await tls.WriteAsync(Encoding.ASCII.GetBytes("0\r\n\r\n"), ct);
        }
        await tls.FlushAsync(ct);
    }

    private static async Task RelayAsync(NetworkStream client, string host, int port, CancellationToken ct)
    {
        using TcpClient remote = new();
        try
        {
            // 带超时连接: 被墙域可能无限丢包, 不设超时会让客户端吊死到系统级超时。
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromSeconds(8));
            await remote.ConnectAsync(host, port, connectCts.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            Logger.Write($"blind relay connect failed for {host}: {ex.GetType().Name}");
            try
            {
                byte[] err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await client.WriteAsync(err, ct);
            }
            catch { }
            try { client.Close(); } catch { }
            return;
        }
        await using NetworkStream rs = remote.GetStream();
        Task a = client.CopyToAsync(rs, ct);
        Task b = rs.CopyToAsync(client, ct);
        await Task.WhenAny(a, b);
        try { client.Close(); } catch { }
    }

    private static async Task RelayPlainHttpAsync(NetworkStream client, string head, Uri abs, CancellationToken ct)
    {
        try
        {
            using TcpClient remote = new();
            await remote.ConnectAsync(abs.Host, abs.Port == -1 ? 80 : abs.Port, ct);
            await using NetworkStream rs = remote.GetStream();
            await rs.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
            Task a = client.CopyToAsync(rs, ct);
            Task b = rs.CopyToAsync(client, ct);
            await Task.WhenAny(a, b);
        }
        catch
        {
            try { client.Close(); } catch { }
        }
    }
}










