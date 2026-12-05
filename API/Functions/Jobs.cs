using System.Net;
using Azure.Messaging.ServiceBus;
using JobContracts;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace API.Functions;

public sealed class Jobs(JobStore store, ServiceBusClient bus, ILogger<Jobs> logger)
{
    [Function("SubmitHealthJob")]
    public async Task<HttpResponseData> Submit([HttpTrigger(AuthorizationLevel.Function, "post", Route = "jobs/health")] HttpRequestData request, CancellationToken ct)
    {
        var job = new HealthJob(Guid.NewGuid().ToString("N"), "pending");
        await store.InitializeAsync(ct);
        await store.SaveAsync(job, ct);
        try
        {
            await using var sender = bus.CreateSender("codex-jobs");
            await sender.SendMessageAsync(new ServiceBusMessage(job.Id) { MessageId = job.Id }, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to publish job {JobId}", job.Id);
            await store.SaveAsync(job with { Status = "failed", Error = "Queue publication failed" }, CancellationToken.None);
            return request.CreateResponse(HttpStatusCode.ServiceUnavailable);
        }
        var response = request.CreateResponse(HttpStatusCode.Accepted);
        var statusUrl = new Uri(request.Url, $"/api/jobs/{job.Id}").ToString();
        response.Headers.Add("Location", statusUrl);
        await response.WriteAsJsonAsync(new { job.Id, statusUrl }, ct);
        return response;
    }

    [Function("GetHealthJob")]
    public async Task<HttpResponseData> Get([HttpTrigger(AuthorizationLevel.Function, "get", Route = "jobs/{id}")] HttpRequestData request, string id, CancellationToken ct)
    {
        var job = await store.GetAsync(id, ct);
        var response = request.CreateResponse(job is null ? HttpStatusCode.NotFound : HttpStatusCode.OK);
        if (job is not null) await response.WriteAsJsonAsync(job, ct);
        return response;
    }
}
