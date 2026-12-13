using System.Collections.Concurrent;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace HutaoProxyPlugin;

/// <summary>
/// Server-side TLS for the helper. Clients that offer TLS 1.3 are served by BouncyCastle, which
/// accepts a private key that only lives in memory, so neither the CA key nor the per-host leaf keys
/// are written to the user's profile (SChannel requires a persisted key, which can be unavailable
/// early in boot and leaves one key file behind on every start).
///
/// Clients limited to TLS 1.2 - the Genshin login SDK - cannot be served by BouncyCastle 2.6.2: its
/// credentialed signer resolves to an illegal {md5, rsa_pss_rsae} scheme on a TLS 1.2 handshake and
/// fails with internal_error. Those connections go through SChannel, which persists one leaf key per
/// host (cached for the life of the process).
/// </summary>
internal static class ManagedTls
{
    // TLS 1.3 only: TLS 1.2 clients are handed to SChannel below.
    private static readonly int[] CipherSuites =
    {
        CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_CHACHA20_POLY1305_SHA256,
    };

    private static readonly BcTlsCrypto BcCrypto = new(new SecureRandom());
    private static readonly ConcurrentDictionary<string, Leaf> Leaves = new(StringComparer.OrdinalIgnoreCase);

    public static Func<Stream, string, CancellationToken, Task<Stream>> CreateServer(X509Certificate2 ca)
    {
        return (raw, host, ct) => Task.Run(() => Accept(raw, host, ca), ct);
    }

    // TlsStream only exposes blocking reads and Accept() ignores the cancellation token, so a
    // client that stalls mid-handshake would pin a thread-pool thread forever. Bound the handshake
    // with a socket read timeout, then restore the stream's own value so an established keep-alive
    // connection stays as idle-tolerant as before.
    internal const int HandshakeTimeoutMs = 60000;

    private static Stream Accept(Stream raw, string host, X509Certificate2 ca)
    {
        int previousReadTimeout = raw.CanTimeout ? raw.ReadTimeout : 0;
        if (raw.CanTimeout)
        {
            raw.ReadTimeout = HandshakeTimeoutMs;
        }

        try
        {
            // Which stack can finish this handshake is decided by the first record, and it has to be
            // read before either stack starts, so it is buffered and replayed to the chosen one.
            byte[] clientHello = ReadClientHello(raw);
            var replay = new ReplayStream(clientHello, raw);
            if (SupportsTls13(clientHello))
            {
                return AcceptManaged(replay, host, ca);
            }

            Logger.Write($"TLS {host}: client offers no TLS 1.3, using SChannel (leaf key is persisted)");
            return AcceptSchannel(replay, host, ca);
        }
        finally
        {
            if (raw.CanTimeout)
            {
                raw.ReadTimeout = previousReadTimeout;
            }
        }
    }

    private static Stream AcceptManaged(Stream raw, string host, X509Certificate2 ca)
    {
        Leaf leaf = Leaves.GetOrAdd(host, h => CreateLeaf(ca, h));
        var protocol = new TlsServerProtocol(raw);
        try
        {
            protocol.Accept(new LeafServer(leaf));
            return new PeerCloseTolerantStream(protocol.Stream);
        }
        catch (Exception ex)
        {
            // BouncyCastle turns the real failure into a bare "internal_error" alert, so keep the
            // full exception chain in the log; without it a broken handshake is undiagnosable.
            Logger.Write($"TLS handshake failed for {host}: {Describe(ex)}");
            protocol.Close();
            throw;
        }
    }

    // Windows SChannel: the leaf key has to be persisted, which is exactly what this class avoids
    // for TLS 1.3 clients.
    private static Stream AcceptSchannel(Stream raw, string host, X509Certificate2 ca)
    {
        var tls = new SslStream(raw, false);
        try
        {
            tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = CertKit.GetLeaf(ca, host),
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            }).GetAwaiter().GetResult();
            return tls;
        }
        catch
        {
            tls.Dispose();
            throw;
        }
    }

    // Reads the first TLS record (the ClientHello) without consuming anything irrecoverably:
    // whatever was read is handed back to the chosen stack through ReplayStream.
    private static byte[] ReadClientHello(Stream raw)
    {
        using var buffer = new MemoryStream();
        byte[] header = new byte[5];
        int headerRead = ReadInto(raw, header, 5);
        buffer.Write(header, 0, headerRead);
        if (headerRead == 5 && header[0] == 0x16)
        {
            int length = (header[3] << 8) | header[4];
            if (length > 0 && length <= 16384)
            {
                byte[] body = new byte[length];
                int bodyRead = ReadInto(raw, body, length);
                buffer.Write(body, 0, bodyRead);
            }
        }

        return buffer.ToArray();
    }

    private static int ReadInto(Stream raw, byte[] buffer, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int n = raw.Read(buffer, offset, count - offset);
            if (n <= 0)
            {
                break;
            }

            offset += n;
        }

        return offset;
    }

    // Looks for TLS 1.3 (0x0304) in the ClientHello supported_versions extension.
    private static bool SupportsTls13(byte[] record)
    {
        try
        {
            if (record.Length < 43 || record[0] != 0x16 || record[5] != 0x01)
            {
                return false;
            }

            int pos = 9;                       // record header (5) + handshake type (1) + length (3)
            pos += 2 + 32;                     // legacy_version + random
            int sessionIdLength = record[pos];
            pos += 1 + sessionIdLength;
            int cipherSuitesLength = (record[pos] << 8) | record[pos + 1];
            pos += 2 + cipherSuitesLength;
            int compressionLength = record[pos];
            pos += 1 + compressionLength;
            if (pos + 2 > record.Length)
            {
                return false;
            }

            int extensionsLength = (record[pos] << 8) | record[pos + 1];
            pos += 2;
            int end = Math.Min(record.Length, pos + extensionsLength);
            while (pos + 4 <= end)
            {
                int type = (record[pos] << 8) | record[pos + 1];
                int size = (record[pos + 2] << 8) | record[pos + 3];
                pos += 4;
                if (pos + size > end)
                {
                    return false;
                }

                if (type == 0x002b)
                {
                    int offset = pos;
                    if (size < 3)
                    {
                        return false;
                    }

                    int listLength = record[offset];
                    offset += 1;
                    int limit = Math.Min(pos + size, offset + listLength);
                    while (offset + 2 <= limit)
                    {
                        int version = (record[offset] << 8) | record[offset + 1];
                        if (version == 0x0304)
                        {
                            return true;
                        }

                        offset += 2;
                    }

                    return false;
                }

                pos += size;
            }
        }
        catch
        {
            // A malformed hello is not ours to judge; the TLS stack below reports the real problem.
        }

        return false;
    }

    private static string Describe(Exception ex)
    {
        var sb = new System.Text.StringBuilder();
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            if (sb.Length > 0)
            {
                sb.Append(" <- ");
            }

            sb.Append(e.GetType().Name).Append(": ").Append(e.Message);
            if (e.StackTrace != null)
            {
                foreach (string frame in e.StackTrace.Split((char)10).Take(6))
                {
                    sb.Append(" | ").Append(frame.Trim());
                }
            }
        }

        return sb.ToString();
    }

    // Serves the buffered ClientHello first, then everything the real stream has. Both TLS stacks
    // read and write, so writes always pass straight through.
    private sealed class ReplayStream(byte[] buffered, Stream inner) : Stream
    {
        private int position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanTimeout => inner.CanTimeout;
        public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
        public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position < buffered.Length)
            {
                int n = Math.Min(count, buffered.Length - position);
                Buffer.BlockCopy(buffered, position, buffer, offset, n);
                position += n;
                return n;
            }

            return inner.Read(buffer, offset, count);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (position < buffered.Length)
            {
                int n = Math.Min(buffer.Length, buffered.Length - position);
                new ReadOnlySpan<byte>(buffered, position, n).CopyTo(buffer.Span);
                position += n;
                return new ValueTask<int>(n);
            }

            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
    }

    private static Leaf CreateLeaf(X509Certificate2 ca, string host)
    {
        (byte[] certificate, RSA privateKey) = CertKit.CreateLeaf(ca, host);
        RSAParameters p = privateKey.ExportParameters(true);
        var key = new RsaPrivateCrtKeyParameters(
            new BigInteger(1, p.Modulus), new BigInteger(1, p.Exponent), new BigInteger(1, p.D),
            new BigInteger(1, p.P), new BigInteger(1, p.Q), new BigInteger(1, p.DP),
            new BigInteger(1, p.DQ), new BigInteger(1, p.InverseQ));
        var chain = new Certificate(Array.Empty<byte>(),
            new CertificateEntry[] { new CertificateEntry(BcCrypto.CreateCertificate(certificate), null) });
        return new Leaf(chain, key);
    }

    // BouncyCastle reports a peer that closes the TCP connection without a close_notify alert as a
    // TlsException, while SslStream surfaces the same situation as a clean end of stream. Without
    // this adapter every ordinary keep-alive teardown would be logged as a failed request.
    private sealed class PeerCloseTolerantStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanTimeout => inner.CanTimeout;
        public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
        public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            try { return inner.Read(buffer, offset, count); }
            catch (Exception ex) when (IsPeerClosed(ex)) { return 0; }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            try { return await inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (IsPeerClosed(ex)) { return 0; }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            try { return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (IsPeerClosed(ex)) { return 0; }
        }

        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => inner.WriteAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        private static bool IsPeerClosed(Exception ex)
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e.Message.Contains("close_notify", StringComparison.OrdinalIgnoreCase)) { return true; }
            }

            return false;
        }
    }

    private sealed record Leaf(Certificate Certificate, AsymmetricKeyParameter PrivateKey);

    private sealed class LeafServer(Leaf leaf) : AbstractTlsServer(BcCrypto)
    {
        public override ProtocolVersion[] GetProtocolVersions() => new[] { ProtocolVersion.TLSv13 };
        protected override int[] GetSupportedCipherSuites() => TlsUtilities.GetSupportedCipherSuites(Crypto, CipherSuites);
        public override int[] GetCipherSuites() => GetSupportedCipherSuites();
        public override TlsCredentials GetCredentials() => new BcDefaultTlsCredentialedSigner(
            new TlsCryptoParameters(m_context), BcCrypto, leaf.PrivateKey, leaf.Certificate, SignatureAndHashAlgorithm.rsa_pss_rsae_sha256);
    }
}
