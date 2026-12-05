using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace JobContracts;

public record HealthJob(string Id, string Status, string? Result = null, string? Error = null);

public sealed class JobStore(string connectionString)
{
    private readonly BlobContainerClient container = new BlobContainerClient(connectionString, "codexworker-jobs");
    public async Task<BlobLeaseClient> AcquireJobLeaseAsync(string id, CancellationToken ct)
    {
        var blob = container.GetBlobClient($"{id}.json");
        var lease = blob.GetBlobLeaseClient();
        await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: ct);

        return lease;
    }
    public async Task InitializeAsync(CancellationToken ct = default) => await container.CreateIfNotExistsAsync(cancellationToken: ct);
    public async Task SaveAsync(HealthJob job, CancellationToken ct = default, string? leaseId = null)
    {
        var options = new BlobUploadOptions
        {
            Conditions = leaseId is null ? null : new BlobRequestConditions
            {
                LeaseId = leaseId
            }
        };
        await container.GetBlobClient($"{job.Id}.json").UploadAsync(BinaryData.FromObjectAsJson(job), options, ct);
    }
    public async Task<HealthJob?> GetAsync(string id, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(id, "N", out _))
        {
            return null;
        }

        try
        {
            var response = await container.GetBlobClient($"{id}.json").DownloadContentAsync(ct);

            return response.Value.Content.ToObjectFromJson<HealthJob>();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }
}
