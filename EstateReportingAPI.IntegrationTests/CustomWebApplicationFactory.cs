using System;
using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using EstateReportingAPI;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using TransactionProcessor.Database.Contexts;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace EstateReportingAPI.IntegrationTests;

using BusinessLogic;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TransactionProcessing.Shared.EntityFramework;
using Shouldly;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.TestHost;

public class CustomWebApplicationFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint> where TEntryPoint : class
{
    private string DatabaseConnectionString;
    private readonly String ConfigBaseAddress;
    private static readonly string testCertificateDirectory;
    private static readonly string testCertificatePath;
    private static readonly string testCertificatePassword;

    static CustomWebApplicationFactory()
    {
        Environment.SetEnvironmentVariable("AppSettings__DisableAuthorisation", "true");

        testCertificateDirectory = Path.Combine(Path.GetTempPath(), $"estate-reporting-api-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testCertificateDirectory);
        testCertificatePath = Path.Combine(testCertificateDirectory, "test-certificate.pfx");
        testCertificatePassword = Guid.NewGuid().ToString("N");
        CreateTestCertificate(testCertificatePath, testCertificatePassword);

        // The certificate defaults extension reads host configuration before the factory's app configuration callback runs.
        Environment.SetEnvironmentVariable("ServiceOptions__KestrelOptions__Path", testCertificatePath);
        Environment.SetEnvironmentVariable("ServiceOptions__KestrelOptions__Password", testCertificatePassword);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            if (Directory.Exists(testCertificateDirectory))
            {
                Directory.Delete(testCertificateDirectory, recursive: true);
            }
        };
    }

    public CustomWebApplicationFactory(string databaseConnectionString, String configBaseAddress) {
        DatabaseConnectionString = databaseConnectionString;
        this.ConfigBaseAddress = configBaseAddress;
        Environment.SetEnvironmentVariable("CONFIG_SERVICE_URL", configBaseAddress);
    }

    public string DefaultUserId { get; set; } = "1";
    public Guid DefaultEstateId { get; set; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("IntegrationTest");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppSettings:DisableAuthorisation"] = "true"
            });
        });

        builder.ConfigureServices(containerBuilder =>
        {
            var createcontext = new EstateManagementContext(DatabaseConnectionString);
            bool b = createcontext.Database.EnsureCreated();
            b.ShouldBeTrue();

            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(DatabaseConnectionString)
            {
                InitialCatalog = "TransactionProcessorReadModel",
            };
            this.DatabaseConnectionString = builder.ToString();

            var context = new EstateManagementContext(DatabaseConnectionString);
            Func<string, EstateManagementContext> f = connectionString => context;

            containerBuilder.AddTransient<EstateManagementContext>(_ => context);
            var serviceProvider = containerBuilder.BuildServiceProvider();

            var inMemorySettings = new Dictionary<string, string>
            {
                { "ConnectionStrings:TransactionProcessorReadModel", DatabaseConnectionString },
                { "ConfigurationHost:BaseAddress", ConfigBaseAddress }
            };

            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(inMemorySettings)
                .Build();

            IDbContextResolver<EstateManagementContext> resolver = new DbContextResolver<EstateManagementContext>(serviceProvider, configuration);
            containerBuilder.AddSingleton(resolver);

            containerBuilder.Configure<TestAuthHandlerOptions>(options =>
            {
                options.DefaultUserId = DefaultUserId;
                options.DefaultEstateId = DefaultEstateId;
            });

            containerBuilder.AddAuthentication(TestAuthHandler.AuthenticationScheme)
                            .AddScheme<TestAuthHandlerOptions, TestAuthHandler>(TestAuthHandler.AuthenticationScheme, options => { });


        });

    }

    private static void CreateTestCertificate(string path, string password)
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));

        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

}

public class TestAuthHandlerOptions : AuthenticationSchemeOptions
{
    public string DefaultUserId { get; set; } = null!;
    public Guid DefaultEstateId { get; set; }
}

public class TestAuthHandler : AuthenticationHandler<TestAuthHandlerOptions>
{
    public const string UserId = "UserId";
    public const string OmitEstateClaim = "Test-Omit-Estate-Claim";
    public const string EstateClaim = "Test-Estate-Claim";
    public const string EstateClaimType = "Test-Estate-Claim-Type";
    public const string ClientType = "Test-Client-Type";
    public const string OmitClientTypeClaim = "Test-Omit-Client-Type-Claim";
    public const string ClientTypeClaim = "client_type";

    public const string AuthenticationScheme = "Test";
    private readonly string _defaultUserId;
    private readonly Guid _defaultEstateId;

    public TestAuthHandler(
        IOptionsMonitor<TestAuthHandlerOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        TimeProvider clock) : base(options, logger, encoder) {
        
        _defaultUserId = options.CurrentValue.DefaultUserId;
        _defaultEstateId = options.CurrentValue.DefaultEstateId;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Context.Request.Headers.TryGetValue("Authorization", out var authorization) == false ||
            AuthenticationHeaderValue.TryParse(authorization.ToString(), out AuthenticationHeaderValue? authenticationHeader) == false ||
            String.Equals(authenticationHeader.Scheme, AuthenticationScheme, StringComparison.OrdinalIgnoreCase) == false)
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim> { new Claim(ClaimTypes.Name, "Test user") };

        // Extract User ID from the request headers if it exists,
        // otherwise use the default User ID from the options.
        if (Context.Request.Headers.TryGetValue(UserId, out var userId))
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId[0]));
        }
        else
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, _defaultUserId));
        }

        if (Context.Request.Headers.ContainsKey(OmitEstateClaim) == false)
        {
            string estateClaim = Context.Request.Headers.TryGetValue(EstateClaim, out var requestedEstateClaim)
                ? requestedEstateClaim.ToString()
                : _defaultEstateId.ToString();

            string estateClaimType = Context.Request.Headers.TryGetValue(EstateClaimType, out var requestedEstateClaimType)
                ? requestedEstateClaimType.ToString()
                : "estateId";

            claims.Add(new Claim(estateClaimType, estateClaim));
        }

        if (Context.Request.Headers.ContainsKey(OmitClientTypeClaim) == false)
        {
            string clientType = Context.Request.Headers.TryGetValue(ClientType, out var requestedClientType)
                ? requestedClientType.ToString()
                : "user";

            claims.Add(new Claim(ClientTypeClaim, clientType));
        }

        // TODO: Add as many claims as you need here

        var identity = new ClaimsIdentity(claims, AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, AuthenticationScheme);

        var result = AuthenticateResult.Success(ticket);

        return Task.FromResult(result);
    }
}

