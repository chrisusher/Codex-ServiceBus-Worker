using JobContracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) => services.AddSingleton(new JobStore(
        context.Configuration["JobStorage"] ?? throw new InvalidOperationException("JobStorage is required"))))
    .Build();
host.Run();
