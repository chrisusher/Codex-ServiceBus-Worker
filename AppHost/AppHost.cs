using Aspire.Hosting.Foundry;

var builder = DistributedApplication.CreateBuilder(args);

builder.Environment.ApplicationName = "CodexWorker";

// Set EnableExistingResources=true to retain the original sample resource graph.
if (string.Equals(builder.Configuration["EnableExistingResources"], "true", StringComparison.OrdinalIgnoreCase))
{
    // Parameters
    var environment = builder.AddParameter("environment", false);

    var cache = builder.AddRedis("cache");

    // Storage
    var storage = builder.AddAzureStorage("storage")
        .RunAsEmulator(azurite =>
        {
            azurite.WithDataVolume("data");

            azurite.WithBlobPort(10000);
            azurite.WithQueuePort(10001);
            azurite.WithTablePort(10002);

            azurite.WithEndpoint("blob", endpoint => endpoint.IsProxied = false);
            azurite.WithEndpoint("queue", endpoint => endpoint.IsProxied = false);
            azurite.WithEndpoint("table", endpoint => endpoint.IsProxied = false);
        });

    var blobs = storage.AddBlobs("blobs");
    storage.AddQueues("queues");
    storage.AddTables("tables");

    // Cosmos DB
    var cosmosDb = builder.AddAzureCosmosDB("cosmosDb")
    .WithAccessKeyAuthentication();

    var database = cosmosDb.AddCosmosDatabase("database", "codexworker");
    database.AddContainer("weather", "/id", "weather");

    // Key Vault
    var keyVault = builder.AddAzureKeyVault("codexworker-secrets");

    // Service Bus
    var serviceBus = builder.AddAzureServiceBus("codexworker-service-bus");
    var weatherQueue = serviceBus.AddServiceBusQueue("weather-queue", "weather-queue");
    var jobsQueue = serviceBus.AddServiceBusQueue("codex-jobs", "codex-jobs");

    var dashboardOtlpEndpoint = builder.Configuration["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"];
    var otlpProtocol = string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"]) ? "grpc" : builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"];

    // Foundry
    var foundry = builder.AddFoundry("codexworker-ai");
    var foundryProject = foundry.AddProject("codexworker-ai-project");
    var luna = foundry.AddDeployment("gpt56-luna", FoundryModel.OpenAI.Gpt56Luna);

    var api = builder.AddAzureFunctionsProject("API", "../API/API.csproj")
        .WaitFor(storage)
        .WaitFor(blobs)
        .WithHostStorage(storage)
        .WithEnvironment("ConnectionStrings__Storage", blobs.Resource.ConnectionStringExpression)
        .WithEnvironment("JobStorage", blobs.Resource.ConnectionStringExpression)
        .WithEnvironment("ServiceBusConnection", serviceBus.Resource.ConnectionStringExpression)
        .WithEnvironment("Database__DatabaseName", database.Resource.DatabaseName)
        .WithEnvironment("Database__Key", cosmosDb.Resource.AccountKey!)
        .WithEnvironment("Global__Environment", environment)
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", dashboardOtlpEndpoint)
        .WithEnvironment("OTEL_EXPORTER_OTLP_PROTOCOL", otlpProtocol)
        .WithHttpHealthCheck("/api/health")
        .WithReference(blobs)
        .WithReference(cache)
        .WithReference(keyVault)
        .WithReference(database)
        .WithReference(serviceBus)
        .WithReference(weatherQueue)
        .WithReference(jobsQueue)
        .WithReference(foundryProject)
        .WithExternalHttpEndpoints();

    var frontend = builder.AddBlazorWasmApp("frontend", "../Web/Web.csproj")
        .WithReference(api)
        .WithEnvironment("ApiBaseUrl", api.GetEndpoint("http"));

    builder.AddBlazorGateway("frontend-gateway")
        .WaitFor(api)
        .WithExternalHttpEndpoints()
        .WithHttpHealthCheck("/frontend/")
        .WithBlazorClientApp(frontend);


}
else
{
    var storage = builder.AddAzureStorage("jobstorage").RunAsEmulator();
    var blobs = storage.AddBlobs("jobblobs");
    var bus = builder.AddAzureServiceBus("servicebus").RunAsEmulator();
    var queue = bus.AddServiceBusQueue("codex-jobs", "codex-jobs");
    var repo = builder.AddParameter("codex-worker-repo");
    var api = builder.AddAzureFunctionsProject("api", "../API/API.csproj")
        .WithHostStorage(storage)
        .WithEnvironment("JobStorage", blobs.Resource.ConnectionStringExpression)
        .WithEnvironment("ServiceBusConnection", bus.Resource.ConnectionStringExpression)
        .WaitFor(blobs).WaitFor(queue)
        .WithExternalHttpEndpoints();
    builder.AddAzureFunctionsProject("worker", "../Worker/Worker.csproj")
        .WithHostStorage(storage)
        .WithEnvironment("JobStorage", blobs.Resource.ConnectionStringExpression)
        .WithEnvironment("ServiceBusConnection", bus.Resource.ConnectionStringExpression)
        .WithEnvironment("CodexWorkerRepo", repo)
        .WithEnvironment("HealthTargetUrl", ReferenceExpression.Create($"{api.GetEndpoint("http")}/api/health"))
        .WaitFor(blobs).WaitFor(queue).WaitFor(api);
}

builder.Build().Run();
