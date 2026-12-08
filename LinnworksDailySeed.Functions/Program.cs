using LinnworksDailySeed.DependencyInjection;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureAppConfiguration((context, config) =>
    {
        config.AddJsonFile("appsettings.json", optional: true, reloadOnChange: true);
        config.AddEnvironmentVariables();
    })
    .ConfigureServices((context, services) =>
    {
        services.AddApplicationInsightsTelemetryWorkerService();
        services.ConfigureFunctionsApplicationInsights();

        var storageConnection = context.Configuration["AzureWebJobsStorage"]
            ?? throw new InvalidOperationException(
                "AzureWebJobsStorage is required so the daily seed can persist run logs in blob storage.");

        services.AddBlobRunLogStore(storageConnection);
        services.AddLinnworksDailySeed(context.Configuration);
    })
    // Must come after ConfigureServices: the Application Insights rule it removes is added there.
    .ConfigureLogging(logging =>
    {
        // The Application Insights provider ships a rule that drops everything below Warning, which would
        // hide the seed's progress lines (PO numbers, order counts). Remove it so Information reaches App Insights.
        logging.Services.Configure<LoggerFilterOptions>(options =>
        {
            var defaultRule = options.Rules.FirstOrDefault(rule => rule.ProviderName
                == "Microsoft.Extensions.Logging.ApplicationInsights.ApplicationInsightsLoggerProvider");
            if (defaultRule is not null)
            {
                options.Rules.Remove(defaultRule);
            }
        });

        // IHttpClientFactory logs four Information lines per Linnworks call; keep those out of App Insights.
        logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
    })
    .Build();

host.Run();
