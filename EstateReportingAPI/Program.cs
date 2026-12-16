using EstateReportingAPI.Bootstrapper;
using EstateReportingAPI.Common;
using EstateReportingAPI.Endpoints;
using HealthChecks.UI.Client;
using Lamar;
using Lamar.Microsoft.DependencyInjection;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration;
using NLog;
using NLog.Extensions.Logging;
using Sentry.Extensibility;
using TransactionProcessing.Shared.Extensions;
using TransactionProcessing.Shared.Logger;
using TransactionProcessing.Shared.Middleware;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using TransactionProcessing.ApiDefaults;
using TransactionProcessing.CertificateDefaults;
using TransactionProcessing.ConfigurationService;
using TransactionProcessing.UnionResults.AspNetCore;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace EstateReportingAPI;

[ExcludeFromCodeCoverage]
public partial class Program
{
    protected Program()
    {
    }

    public static void Main(string[] args)
    {
        ConfigureLogging();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        IReadOnlySet<IConfigurationProvider> trackedProviders = ConfigureHost(builder);
        WebApplication app = builder.Build();
        ConfigurePipeline(app,trackedProviders);
        app.Run();
    }

    private static void ConfigureLogging()
    {
        string nlogConfigPath = Path.Combine(Directory.GetCurrentDirectory(), "nlog.config");
        LogManager.Setup(b =>
        {
            b.SetupLogFactory(setup =>
            {
                setup.AddCallSiteHiddenAssembly(typeof(NlogLogger).Assembly);
                setup.AddCallSiteHiddenAssembly(typeof(TransactionProcessing.Shared.Logger.Logger).Assembly);
                setup.AddCallSiteHiddenAssembly(typeof(TenantMiddleware).Assembly);
            });
            b.LoadConfigurationFromFile(nlogConfigPath);
        });
    }

    private static IReadOnlySet<IConfigurationProvider> ConfigureHost(WebApplicationBuilder builder)
    {
        builder.Host.UseWindowsService();
        builder.Services.AddUnionResults();
        builder.Logging.AddConsole();
        builder.Logging.AddNLog();
        
        bool isIntegrationTest = builder.Environment.IsEnvironment("IntegrationTest");
        IReadOnlySet<IConfigurationProvider> trackedProviders = builder.Configuration.TrackConfigurationProviders(configuration => {
            configuration.AddConfigurationService(options => {
                string? configServiceUrl = Environment.GetEnvironmentVariable("CONFIG_SERVICE_URL");
                string baseAddress = string.IsNullOrWhiteSpace(configServiceUrl)
                    ? configuration["ConfigurationHost:BaseAddress"]!
                    : configServiceUrl;
                options.BaseAddress = new Uri(baseAddress);
                options.ServiceId = configuration["ConfigurationHost:ServiceId"]!;
                options.ApiKey = configuration["ConfigurationHost:ApiKey"]!;

                if (isIntegrationTest) {
                    options.HttpClient = new HttpClient(new HttpClientHandler {
                                                                                  ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
                                                                              });
                }
            });

            configuration.AddInMemoryCollection(new Dictionary<string, string?> {
                                                                                    ["HealthMonitoring:Service:Version"] =
                                                                                        Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0.0"
                                                                                });

            // Add any other sources you want the endpoint to include here.

        });
        builder.Configuration.AddEnvironmentVariables();

        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureTransactionProcessingHttps();

        TransactionProcessing.Shared.General.ConfigurationReader.Initialise(builder.Configuration);
        if (builder.Configuration.GetSection("SentryConfiguration").Exists() && !builder.Environment.IsDevelopment())
        {
            builder.WebHost.UseSentry(options =>
            {
                options.Dsn = builder.Configuration["SentryConfiguration:Dsn"];
                options.SendDefaultPii = true;
                options.MaxRequestBodySize = RequestSize.Always;
                options.CaptureBlockingCalls = builder.Configuration.GetValue("SentryConfiguration:CaptureBlockingCalls", false);
                options.IncludeActivityData = builder.Configuration.GetValue("SentryConfiguration:IncludeActivityData", false);
                options.Release = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
            });
        }
        builder.Host.UseLamar((context, services) =>
        {
            services.IncludeRegistry(new MiddlewareRegistry(builder.Configuration, context.HostingEnvironment));
            services.IncludeRegistry(new RepositoryRegistry(builder.Configuration, context.HostingEnvironment));
            services.IncludeRegistry(new MediatorRegistry(builder.Configuration));
            services.IncludeRegistry(new SerialiserRegistry());
        });

        return trackedProviders;
    }

    private static void ConfigurePipeline(WebApplication app, IReadOnlySet<IConfigurationProvider> trackedProviders)
    {
        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        LogManager.Setup().LoadConfigurationFromFile("NLog.config");
        NLog.Logger logger = LogManager.GetLogger("EstateReporting");
        TransactionProcessing.Shared.Logger.Logger.Initialise(logger, "EstateReporting");

        IConfigurationRoot appConfiguration = (IConfigurationRoot)app.Configuration;
        appConfiguration.LogConfiguration(TransactionProcessing.Shared.Logger.Logger.LogWarning);

        app.UseMiddleware<TenantMiddleware>();
        app.AddRequestResponseLogging();
        app.AddExceptionHandler();

        app.UseRouting();
        app.UseAuthentication();
        app.UseMiddleware<EstateContextMiddleware>();
        app.UseAuthorization();

        IConfiguration configuration = app.Configuration;
        app.MapCalendarEndpoints(configuration);
        app.MapEstateEndpoints(configuration);
        app.MapOperatorEndpoints(configuration);
        app.MapMerchantEndpoints(configuration);
        app.MapContractEndpoints(configuration);
        app.MapTransactionEndpoints(configuration);
        app.MapSettlementEndpoints(configuration);
        app.MapFileImportLogEndpoints(configuration);
        app.MapFileProfileConfigurationEndpoints(configuration);

        app.MapConfigurationEndpoint(trackedProviders);
        app.MapHealthChecks("health", new HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = TransactionProcessing.Shared.HealthChecks.HealthCheckMiddleware.WriteResponse
        }).AllowAnonymous();
        app.MapHealthChecks("healthui", new HealthCheckOptions
        {
            Predicate = _ => true,
            ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
        }).AllowAnonymous();
        app.UseApiDefaults();
    }
}

