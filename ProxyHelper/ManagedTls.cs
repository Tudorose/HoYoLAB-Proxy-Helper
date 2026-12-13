using System.Collections.Concurrent;
using System.IO;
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
/// Server-side TLS on top of BouncyCastle. Unlike the Windows TLS stack it accepts private keys that
/// only live in memory, so neither the CA key nor the per-host leaf keys are written to the user's
/// profile (SChannel requires a persisted key, which can be unavailable early in boot and leaves one
/// key file behind on every start).
/// </summary>
internal static class ManagedTls
{
    private static readonly int[] CipherSuites =
    {
        CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_CHACHA20_POLY1305_SHA256,
        CipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, CipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384, CipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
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
        Leaf leaf = Leaves.GetOrAdd(host, h => CreateLeaf(ca, h));
        var protocol = new TlsServerProtocol(raw);
        int previousReadTimeout = raw.CanTimeout ? raw.ReadTimeout : 0;
        if (raw.CanTimeout)
        {
            raw.ReadTimeout = HandshakeTimeoutMs;
        }

        try
        {
            protocol.Accept(new LeafServer(leaf));
            if (raw.CanTimeout)
            {
                raw.ReadTimeout = previousReadTimeout;
            }

            return new PeerCloseTolerantStream(protocol.Stream);
        }
        catch
        {
            protocol.Close();
            throw;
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
        public override ProtocolVersion[] GetProtocolVersions() => new[] { ProtocolVersion.TLSv13, ProtocolVersion.TLSv12 };
        protected override int[] GetSupportedCipherSuites() => TlsUtilities.GetSupportedCipherSuites(Crypto, CipherSuites);
        public override int[] GetCipherSuites() => GetSupportedCipherSuites();
        public override TlsCredentials GetCredentials() => new BcDefaultTlsCredentialedSigner(
            new TlsCryptoParameters(m_context), BcCrypto, leaf.PrivateKey, leaf.Certificate, SignatureAndHashAlgorithm.rsa_pss_rsae_sha256);
    }
}
