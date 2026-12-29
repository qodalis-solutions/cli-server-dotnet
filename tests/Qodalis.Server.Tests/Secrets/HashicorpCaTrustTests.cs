using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Qodalis.Server.Plugin.Secrets.HashiCorp;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>A HashiCorp mount with <c>caCert</c> trusts only that CA (Node passes <c>ca</c>, which replaces the roots); <c>skipTlsVerify</c> is the only way to turn the checks off.</summary>
public sealed class HashicorpCaTrustTests
{
    private static (X509Certificate2 Ca, string Pem) NewCa(string name)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (ca, ca.ExportCertificatePem());
    }

    private static X509Certificate2 Leaf(X509Certificate2 ca, string host)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var leaf = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));
        return X509CertificateLoader.LoadCertificate(leaf.Export(X509ContentType.Cert));
    }

    private static bool Run(RemoteCertificateValidationCallback callback, X509Certificate2 cert, SslPolicyErrors errors) => callback(new object(), cert, null, errors);

    [Fact]
    public void ACertificateOfAnotherCa_IsRefused_EvenWhenTheSystemTrustsIt()
    {
        var (_, givenPem) = NewCa("given");
        var (other, _) = NewCa("other");
        var cb = VaultClient.Validator(givenPem, false)!;
        var leaf = Leaf(other, "vault.test");
        // the platform found no error: the chain reaches a root of the machine. The given CA replaces the roots, so that is not enough
        Assert.False(Run(cb, leaf, SslPolicyErrors.None));
        // the platform did not trust it
        Assert.False(Run(cb, leaf, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void ACertificateOfTheGivenCa_IsAccepted_ByChainOrByPlatform()
    {
        var (ca, pem) = NewCa("given");
        var cb = VaultClient.Validator(pem, false)!;
        var leaf = Leaf(ca, "vault.test");
        Assert.True(Run(cb, leaf, SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.True(Run(cb, leaf, SslPolicyErrors.None));
    }

    [Fact]
    public void AHostNameThatDoesNotMatch_IsRefused()
    {
        var (ca, pem) = NewCa("given");
        var cb = VaultClient.Validator(pem, false)!;
        var leaf = Leaf(ca, "vault.test");
        Assert.False(Run(cb, leaf, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(Run(cb, leaf, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(Run(cb, leaf, SslPolicyErrors.RemoteCertificateNotAvailable));
    }

    [Fact]
    public void WithoutACa_TheSystemRootsDecide_AndOnlySkipTlsVerifyTurnsTheChecksOff()
    {
        var (other, _) = NewCa("other");
        Assert.Null(VaultClient.Validator(null, false));
        var any = VaultClient.Validator(null, true)!;
        Assert.True(Run(any, Leaf(other, "x.test"), SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));
        var (_, pem) = NewCa("given");
        Assert.True(Run(VaultClient.Validator(pem, true)!, Leaf(other, "x.test"), SslPolicyErrors.RemoteCertificateChainErrors));
    }
}
