using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>
/// The checked-address connect of the Plugin store client on a real socket: a local TLS listener on 127.0.0.1 (port 0) with a self-signed certificate. The certificate is trusted through a test-only hook that still checks the
/// host name, so the tests prove that SNI and the name validation use the HOST NAME of the request and that the connection goes to the address that was checked (the resolver answers differently the second time).
/// </summary>
public sealed class PluginStoreClientSocketTests : IDisposable
{
    private const string StoreHost = "store.test.example";
    private const string CdnHost = "cdn.test.example";

    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var d in _disposables) d.Dispose();
    }

    /// <summary>A TLS server on 127.0.0.1 that records every accepted connection and the SNI name it saw, and answers every request with a small body.</summary>
    private sealed class Listener : IDisposable
    {
        private readonly TcpListener _tcp = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly X509Certificate2 _certificate;
        private int _accepted;

        public Listener(string certificateName)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest($"CN={certificateName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(certificateName);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            _tcp.Start();
            Port = ((IPEndPoint)_tcp.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public int Port { get; }
        public string Thumbprint => _certificate.Thumbprint;
        public int Accepted => Volatile.Read(ref _accepted);
        public List<string?> SniNames { get; } = [];

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _tcp.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) { return; }
                Interlocked.Increment(ref _accepted);
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                await using var tls = new SslStream(client.GetStream(), false);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateSelectionCallback = (_, name) => { lock (SniNames) SniNames.Add(name); return _certificate; },
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                }, _stop.Token);
                var buffer = new byte[4096];
                var seen = new StringBuilder();
                while (!seen.ToString().Contains("\r\n\r\n"))
                {
                    var n = await tls.ReadAsync(buffer, _stop.Token);
                    if (n == 0) return;
                    seen.Append(Encoding.ASCII.GetString(buffer, 0, n));
                }
                await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello"), _stop.Token);
                await tls.FlushAsync(_stop.Token);
            }
            catch (Exception)
            {
                // a refused handshake (a name that does not match) ends here
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _tcp.Stop();
            _certificate.Dispose();
        }
    }

    /// <summary>The test-only trust: the listener's certificate is accepted although it is self-signed, but a name mismatch is never accepted.</summary>
    private static RemoteCertificateValidationCallback Trust(string thumbprint) => (_, certificate, _, errors) =>
        errors == SslPolicyErrors.None
        || (certificate is X509Certificate2 c && c.Thumbprint == thumbprint && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0);

    private sealed class Resolver(Func<string, int, IPAddress[]> answer)
    {
        private readonly List<string> _asked = [];
        public List<string> Asked { get { lock (_asked) return [.. _asked]; } }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            int call;
            lock (_asked) { _asked.Add(host); call = _asked.Count(h => h == host); }
            return Task.FromResult(answer(host, call));
        }
    }

    private Listener Listen(string certificateName)
    {
        var listener = new Listener(certificateName);
        _disposables.Add(listener);
        return listener;
    }

    private PluginStoreClient Client(Listener listener, Resolver resolver)
    {
        var client = new PluginStoreClient(new ConsoleMarketplaceOptions { Url = $"https://{StoreHost}:{listener.Port}", NpmRegistry = $"https://{StoreHost}:{listener.Port}", DownloadHosts = [$"{CdnHost}:{listener.Port}"], Timeout = TimeSpan.FromSeconds(10) },
            _ => null, resolver.ResolveAsync, Trust(listener.Thumbprint));
        _disposables.Add(client);
        return client;
    }

    [Fact]
    public async Task TheConnectionGoesToTheAddressThatWasChecked_NotToASecondDnsAnswer_AndTlsUsesTheHostName()
    {
        var listener = Listen(StoreHost);
        // the first answer is the checked one (the store's own host may be local); every later answer is a public-looking address nothing listens on
        var resolver = new Resolver((_, call) => call == 1 ? [IPAddress.Loopback] : [IPAddress.Parse("93.184.216.34")]);
        var client = Client(listener, resolver);
        var bytes = await client.DownloadAsync($"https://{StoreHost}:{listener.Port}/package.tgz", 1024);
        Assert.Equal("hello", Encoding.ASCII.GetString(bytes));
        // one lookup, one connection to the checked address
        Assert.Equal([StoreHost], resolver.Asked);
        Assert.Equal(1, listener.Accepted);
        // SNI is the host name of the request, never the address
        Assert.Equal([StoreHost], listener.SniNames);
    }

    [Fact]
    public async Task ACertificateForAnotherNameIsRefusedEvenWhenTheTestTrustsItsThumbprint_SoTheNameChecked_IsTheHostName()
    {
        // the certificate is for 127.0.0.1's usual stand-in `localhost`, not for the host name of the request: validation (by the host name) must fail
        var listener = Listen("localhost");
        var resolver = new Resolver((_, _) => [IPAddress.Loopback]);
        var client = Client(listener, resolver);
        var error = await Assert.ThrowsAsync<QdPluginStoreException>(() => client.DownloadAsync($"https://{StoreHost}:{listener.Port}/package.tgz", 1024));
        Assert.Equal(QdPluginStoreFailure.Failed, error.Failure);
        Assert.Equal([StoreHost], listener.SniNames);
    }

    [Fact]
    public async Task APrivateAddressOfAnotherHostIsRefusedBeforeAnyConnect_TheListenerSeesNothing_ButTheStoresOwnHostMayBeLocal()
    {
        var listener = Listen(CdnHost);
        var resolver = new Resolver((_, _) => [IPAddress.Loopback]);
        var client = Client(listener, resolver);
        var error = await Assert.ThrowsAsync<QdPluginStoreException>(() => client.DownloadAsync($"https://{CdnHost}:{listener.Port}/package.tgz", 1024));
        Assert.Equal(QdPluginStoreFailure.Refused, error.Failure);
        Assert.Contains("private address", error.Message);
        Assert.Equal([CdnHost], resolver.Asked);
        Assert.Equal(0, listener.Accepted);
        Assert.Empty(listener.SniNames);
        // a host that answers one public and one private address is refused as a whole
        var mixed = new Resolver((_, _) => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("10.0.0.5")]);
        var other = Client(listener, mixed);
        Assert.Equal(QdPluginStoreFailure.Refused, (await Assert.ThrowsAsync<QdPluginStoreException>(() => other.DownloadAsync($"https://{CdnHost}:{listener.Port}/package.tgz", 1024))).Failure);
        Assert.Equal(0, listener.Accepted);
    }
}
