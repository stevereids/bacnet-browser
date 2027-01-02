using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BacnetBrowser.Core;

/// <summary>
/// The certificates a BACnet/SC node needs: its own operational certificate with the private key, and
/// those of the authorities it trusts to have issued the hub's.
/// </summary>
internal sealed class ScCredentials : IDisposable
{
    public required X509Certificate2 Certificate { get; init; }

    /// <summary>Other certificates from the same file, sent along so that the hub can follow the chain.</summary>
    public required X509Certificate2Collection Chain { get; init; }
    public required X509Certificate2Collection Authorities { get; init; }

    public void Dispose()
    {
        Certificate.Dispose();
        foreach (var c in Chain.Concat(Authorities)) c.Dispose();
    }

    /// <exception cref="InvalidOperationException">A file is missing or unusable. The message says which and why.</exception>
    public static ScCredentials Load(BrowserSettings s)
    {
        var (own, chain) = LoadOwn(s);
        var now = DateTime.Now;
        if (own.NotAfter < now) throw new InvalidOperationException($"This program's certificate expired on {own.NotAfter:yyyy-MM-dd}.");
        if (own.NotBefore > now) throw new InvalidOperationException($"This program's certificate is not valid until {own.NotBefore:yyyy-MM-dd HH:mm}. Check this PC's clock.");
        var authorities = ReadCertificates(Read(s.ScAuthority, "CA certificate"), "CA certificate");
        return new ScCredentials { Certificate = own, Chain = chain, Authorities = authorities };
    }

    private static (X509Certificate2, X509Certificate2Collection) LoadOwn(BrowserSettings s)
    {
        var data = Read(s.ScCertificate, "certificate");
        if (IsPkcs12(data))
        {
            X509Certificate2Collection all;
            try { all = X509CertificateLoader.LoadPkcs12Collection(data, s.ScPassword); }
            catch (CryptographicException) { throw new InvalidOperationException("The certificate file could not be opened. Check its password."); }
            var own = all.FirstOrDefault(c => c.HasPrivateKey)
                ?? throw new InvalidOperationException("The certificate file has no private key in it. Export it again with the private key included.");
            all.Remove(own);
            return (own, all);
        }

        var certificates = ReadCertificates(data, "certificate");
        var text = System.Text.Encoding.ASCII.GetString(s.ScPrivateKey.Length > 0 ? Read(s.ScPrivateKey, "private key") : data);
        if (!text.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
            throw new InvalidOperationException(s.ScPrivateKey.Length > 0
                ? "The private key file is not in PEM format."
                : "This certificate file does not contain a private key, so a private key file is needed too.");
        // The device's own certificate comes first in a file that holds a chain.
        var leaf = certificates[0];
        certificates.RemoveAt(0);
        using (leaf)
        using (var joined = Join(leaf, text, s.ScPassword))
            // Windows can only use a key for TLS once it is in a key store, which loading it this way does.
            return (X509CertificateLoader.LoadPkcs12(joined.Export(X509ContentType.Pkcs12), null), certificates);
    }

    private static X509Certificate2 Join(X509Certificate2 certificate, string pem, string password)
    {
        var encrypted = pem.Contains("ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
        try
        {
            if (certificate.GetECDsaPublicKey() is { } ec)
            {
                ec.Dispose();
                using var key = ECDsa.Create();
                if (encrypted) key.ImportFromEncryptedPem(pem, password); else key.ImportFromPem(pem);
                return certificate.CopyWithPrivateKey(key);
            }
            else
            {
                using var key = RSA.Create();
                if (encrypted) key.ImportFromEncryptedPem(pem, password); else key.ImportFromPem(pem);
                return certificate.CopyWithPrivateKey(key);
            }
        }
        catch (Exception e) when (encrypted && e is CryptographicException)
        {
            throw new InvalidOperationException("The private key could not be opened. Check its password.");
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            throw new InvalidOperationException("The private key does not belong to this certificate, or is in a format that cannot be read.");
        }
    }

    private static bool IsPkcs12(byte[] data)
    {
        try { return X509Certificate2.GetCertContentType(data) == X509ContentType.Pkcs12; }
        catch (CryptographicException) { return false; }
    }

    private static X509Certificate2Collection ReadCertificates(byte[] data, string what)
    {
        var result = new X509Certificate2Collection();
        try
        {
            var text = System.Text.Encoding.ASCII.GetString(data);
            if (text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)) result.ImportFromPem(text);
            else result.Add(X509CertificateLoader.LoadCertificate(data));
        }
        catch (CryptographicException) { /* reported below */ }
        return result.Count > 0 ? result : throw new InvalidOperationException($"The {what} file does not contain a certificate that can be read.");
    }

    private static byte[] Read(string path, string what)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new InvalidOperationException($"The {what} file could not be opened: {path}");
        }
    }

    /// <summary>
    /// Why a hub's certificate should not be trusted, or null if it should. BACnet/SC relies on who issued
    /// the certificate. Site certificates often do not carry the hub's address, so that is not checked.
    /// </summary>
    public string? Distrust(X509Certificate2? hub, X509Certificate2Collection sent)
    {
        if (hub is null) return "The hub did not send a certificate.";
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(Authorities);
        chain.ChainPolicy.ExtraStore.AddRange(Authorities);
        chain.ChainPolicy.ExtraStore.AddRange(sent);
        chain.Build(hub);

        // A site may hand out only its issuing CA, without the root above it. That chain counts as partial,
        // so whether it reaches one of our authorities is decided here and not by the status.
        const X509ChainStatusFlags Incomplete = X509ChainStatusFlags.PartialChain | X509ChainStatusFlags.UntrustedRoot
            | X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;
        var reached = chain.ChainElements.Skip(1).TakeWhile(e => (Status(e) & ~Incomplete) == 0)
            .Any(e => Authorities.Any(a => a.RawDataMemory.Span.SequenceEqual(e.Certificate.RawDataMemory.Span)));
        var problem = chain.ChainElements.Count > 0 ? Status(chain.ChainElements[0]) & ~Incomplete : X509ChainStatusFlags.PartialChain;

        if ((problem & X509ChainStatusFlags.NotTimeValid) != 0)
            return $"The hub's certificate is only valid from {hub.NotBefore:yyyy-MM-dd} to {hub.NotAfter:yyyy-MM-dd}. If that is wrong, check this PC's clock.";
        if (!reached) return $"The hub's certificate was issued by \"{hub.GetNameInfo(X509NameType.SimpleName, true)}\", which is not in the CA certificate file.";
        return problem == 0 ? null : $"The hub's certificate is not acceptable ({problem}).";

        static X509ChainStatusFlags Status(X509ChainElement e) => e.ChainElementStatus.Aggregate(X509ChainStatusFlags.NoError, (all, s) => all | s.Status);
    }
}
