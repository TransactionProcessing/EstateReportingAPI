#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using TransactionProcessing.CertificateDefaults;
using Xunit;

namespace EstateReportingAPI.Tests;

public sealed class CertificateRotationTests
{
    [Fact]
    public async Task Kestrel_keeps_active_connections_and_recovers_from_invalid_pfx()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        string directory = Path.Combine(Path.GetTempPath(), $"estate-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "server.pfx");
            const string password = "test-password";
            using X509Certificate2 original = CreateCertificate(DateTimeOffset.UtcNow.AddMinutes(20));
            using X509Certificate2 replacement = CreateCertificate(DateTimeOffset.UtcNow.AddHours(3));
            File.WriteAllBytes(path, original.Export(X509ContentType.Pfx, password));

            var failures = new ReloadFailureLogger();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.AddProvider(failures);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceOptions:KestrelOptions:Path"] = path,
                ["ServiceOptions:KestrelOptions:Password"] = password,
                ["ServiceOptions:KestrelOptions:ReloadEnabled"] = "true",
                ["ServiceOptions:KestrelOptions:ReloadBeforeExpiry"] = "01:00:00"
            });
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureTransactionProcessingHttps();
            await using WebApplication app = builder.Build();
            app.Urls.Add("https://127.0.0.1:0");
            app.MapGet("/", () => "ready");
            await app.StartAsync(cancellationToken);
            string address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();

            using HttpClient existing = CreateClient(original, out Func<int> handshakes);
            (await existing.GetStringAsync(address, cancellationToken)).ShouldBe("ready");

            File.WriteAllText(path, "incomplete PFX");
            await failures.Failed.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            using (HttpClient probe = CreateClient(original, out _))
            {
                (await probe.GetStringAsync(address, cancellationToken)).ShouldBe("ready");
            }

            File.WriteAllBytes(path + ".new", replacement.Export(X509ContentType.Pfx, password));
            File.Move(path + ".new", path, overwrite: true);
            using HttpClient renewed = CreateClient(replacement, out _);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            while (true)
            {
                try
                {
                    (await renewed.GetStringAsync(address, timeout.Token)).ShouldBe("ready");
                    break;
                }
                catch (HttpRequestException) when (!timeout.IsCancellationRequested)
                {
                    await Task.Delay(200, timeout.Token);
                }
            }

            (await existing.GetStringAsync(address, cancellationToken)).ShouldBe("ready");
            handshakes().ShouldBe(1);
            await app.StopAsync(cancellationToken);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static X509Certificate2 CreateCertificate(DateTimeOffset expiry)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), expiry);
    }

    private static HttpClient CreateClient(X509Certificate2 expected, out Func<int> handshakes)
    {
        int count = 0;
        var handler = new SocketsHttpHandler { UseProxy = false, MaxConnectionsPerServer = 1 };
        handler.SslOptions.AllowTlsResume = false;
        // Pin the test certificate so each probe identifies the certificate actually served.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
        {
            Interlocked.Increment(ref count);
            return certificate?.GetCertHashString() == expected.Thumbprint;
        };
        handshakes = () => count;
        return new HttpClient(handler);
    }

    private sealed class ReloadFailureLogger : ILoggerProvider, ILogger
    {
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("TLS certificate reload failed", StringComparison.Ordinal))
            {
                Failed.TrySetResult();
            }
        }
        public void Dispose() { }
    }
}
