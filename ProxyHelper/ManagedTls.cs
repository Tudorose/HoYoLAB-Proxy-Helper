using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
///
/// TLS 1.3 uses BouncyCastle's credentialed signer. TLS 1.2 - the only version the Genshin login SDK
/// offers - needs hand-built credentials: the library's signer recomputes the signature scheme from
/// the negotiated version and lands on an illegal {md5, rsa_pss_rsae}.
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
        int previousReadTimeout = raw.CanTimeout ? raw.ReadTimeout : 0;
        if (raw.CanTimeout)
        {
            raw.ReadTimeout = HandshakeTimeoutMs;
        }

        try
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
        finally
        {
            if (raw.CanTimeout)
            {
                raw.ReadTimeout = previousReadTimeout;
            }
        }
    }

    private static Leaf CreateLeaf(X509Certificate2 ca, string host)
    {
        (byte[] leafCert, byte[] caCert, RSA privateKey) = CertKit.CreateLeaf(ca, host);
        RSAParameters p = privateKey.ExportParameters(true);
        var key = new RsaPrivateCrtKeyParameters(
            new BigInteger(1, p.Modulus), new BigInteger(1, p.Exponent), new BigInteger(1, p.D),
            new BigInteger(1, p.P), new BigInteger(1, p.Q), new BigInteger(1, p.DP),
            new BigInteger(1, p.DQ), new BigInteger(1, p.InverseQ));
        var leafCertificate = BcCrypto.CreateCertificate(leafCert);
        var caCertificate = BcCrypto.CreateCertificate(caCert);
        return new Leaf(leafCertificate, caCertificate, key, privateKey);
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
            // Only BouncyCastle's TlsException reports a peer that closes the connection
            // without a close_notify alert. Matching by type avoids swallowing unrelated
            // errors whose message merely mentions "close_notify".
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                if (e is Org.BouncyCastle.Tls.TlsException &&
                    e.Message.Contains("close_notify", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    // TLS 1.2 credentials. The two Certificate shapes are mutually exclusive in BouncyCastle 2.6.2 -
    // the TLS 1.3 form makes Certificate.Encode throw on a TLS 1.2 handshake - and the library's
    // credentialed signer resolves the signature scheme itself, which yields an illegal
    // {md5, rsa_pss_rsae} pair, so both the chain and the signer are built by hand.
    private sealed class Tls12RsaCredentials(Leaf leaf) : TlsCredentialedSigner
    {
        private static readonly SignatureAndHashAlgorithm Scheme =
            SignatureAndHashAlgorithm.GetInstance(Org.BouncyCastle.Tls.HashAlgorithm.sha256, Org.BouncyCastle.Tls.SignatureAlgorithm.rsa);

        // TLS 1.2 classic Certificate list: leaf + CA as a full chain.
        private readonly Certificate chain = new(new[] { leaf.Certificate, leaf.CaCertificate });

        public Certificate Certificate => chain;

        public SignatureAndHashAlgorithm SignatureAndHashAlgorithm => Scheme;

        // PKCS#1 v1.5 over the transcript digest. BouncyCastle's own signer works here; the earlier
        // "Invalid algorithm: {md5, rsa_pss_rsae}" came from GetInstance's argument order - it takes
        // (hash, signature), not (signature, hash).
        public byte[] GenerateRawSignature(byte[] hash) =>
            leaf.DotNetKey.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        public TlsStreamSigner GetStreamSigner() => new StreamSigner(this);

        // BouncyCastle writes the data to be signed into the stream and then asks for the signature,
        // so the hashing happens here.
        private sealed class StreamSigner(Tls12RsaCredentials credentials) : TlsStreamSigner
        {
            private readonly MemoryStream buffer = new();

            public Stream Stream => buffer;

            public byte[] GetSignature()
            {
                byte[] data = buffer.ToArray();
                var digest = new Org.BouncyCastle.Crypto.Digests.Sha256Digest();
                digest.BlockUpdate(data, 0, data.Length);
                byte[] hash = new byte[digest.GetDigestSize()];
                digest.DoFinal(hash, 0);
                return credentials.GenerateRawSignature(hash);
            }
        }
    }

    private sealed record Leaf(TlsCertificate Certificate, TlsCertificate CaCertificate, AsymmetricKeyParameter PrivateKey, RSA DotNetKey);

    private sealed class LeafServer(Leaf leaf) : AbstractTlsServer(BcCrypto)
    {
        public override ProtocolVersion[] GetProtocolVersions() => new[] { ProtocolVersion.TLSv13, ProtocolVersion.TLSv12 };
        protected override int[] GetSupportedCipherSuites() => TlsUtilities.GetSupportedCipherSuites(Crypto, CipherSuites);
        public override int[] GetCipherSuites() => GetSupportedCipherSuites();

        public override TlsCredentials GetCredentials()
        {
            if (!m_context.ServerVersion.IsEqualOrEarlierVersionOf(ProtocolVersion.TLSv12))
            {
                // TLS 1.3: send leaf + CA as a full chain so clients with their own trust
                // stores can build the chain without consulting the Windows store.
                var chain = new Certificate(Array.Empty<byte>(),
                    new CertificateEntry[]
                    {
                        new CertificateEntry(leaf.Certificate, null),
                        new CertificateEntry(leaf.CaCertificate, null),
                    });
                return new BcDefaultTlsCredentialedSigner(
                    new TlsCryptoParameters(m_context), BcCrypto, leaf.PrivateKey, chain, SignatureAndHashAlgorithm.rsa_pss_rsae_sha256);
            }

            return new Tls12RsaCredentials(leaf);
        }
    }
}
