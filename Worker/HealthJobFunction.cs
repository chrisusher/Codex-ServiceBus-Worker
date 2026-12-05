using System.Diagnostics;
using System.Text.Json;
using JobContracts;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CodexWorker;

public sealed class HealthJobFunction(JobStore store, IConfiguration configuration, ILogger<HealthJobFunction> logger)
{
    [Function("RunHealthJob")]
    public async Task Run([ServiceBusTrigger("codex-jobs", Connection = "ServiceBusConnection")] string id, CancellationToken ct)
    {
        // A separate finite blob lease serializes duplicate deliveries across worker instances.
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidOperationException("Invalid job ID");
        var lease = await store.AcquireJobLeaseAsync(id, ct);
        using var renewStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewLeaseAsync(lease, renewStop.Token);
        try { await ProcessAsync(id, ct); }
        finally
        {
            await renewStop.CancelAsync();
            try { await renewal; } catch (OperationCanceledException) { }
            await lease.ReleaseAsync(cancellationToken: CancellationToken.None);
        }
    }

    private static async Task RenewLeaseAsync(Azure.Storage.Blobs.Specialized.BlobLeaseClient lease, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            await lease.RenewAsync(cancellationToken: ct);
        }
    }

    private async Task ProcessAsync(string id, CancellationToken ct)
    {
        var job = await store.GetAsync(id, ct) ?? throw new InvalidOperationException($"Job {id} not found");
        if (job.Status is "succeeded" or "failed") return;
        await store.SaveAsync(job with { Status = "running" }, ct);
        string? resultPath = null;
        try
        {
            var root = configuration["CodexWorkerRepo"] ?? throw new InvalidOperationException("CodexWorkerRepo is required");
            var url = configuration["HealthTargetUrl"] ?? throw new InvalidOperationException("HealthTargetUrl is required");
            resultPath = Path.Combine(root, ".codexworker", $"{id}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
            File.Delete(resultPath);
            var start = new ProcessStartInfo(configuration["CodexExecutable"] ?? "codex")
            {
                WorkingDirectory = root, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false
            };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--sandbox");
            start.ArgumentList.Add("danger-full-access");
            start.ArgumentList.Add("Use the $codexworker-health skill. Read .agents/skills/codexworker-health/SKILL.md and run python3 .agents/skills/codexworker-health/check.py exactly once; it must write the result file specified by CODEXWORKER_RESULT_PATH. Report the result.");
            start.Environment["CODEXWORKER_HEALTH_URL"] = url;
            start.Environment["CODEXWORKER_RESULT_PATH"] = resultPath;
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Codex");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
            var output = await stdout;
            var errors = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException($"Codex exited with code {process.ExitCode}: {errors}");
            if (!File.Exists(resultPath))
            {
                logger.LogWarning("Codex did not produce a result. Output: {Output}; errors: {Errors}", output, errors);
                throw new InvalidOperationException("Codex did not produce a health result; see worker logs");
            }
            var result = await File.ReadAllTextAsync(resultPath, ct);
            using var json = JsonDocument.Parse(result);
            var status = json.RootElement.GetProperty("statusCode").GetInt32();
            if (status is < 200 or >= 300) throw new InvalidOperationException($"Health endpoint returned HTTP {status}: {result}");
            logger.LogInformation("Codex completed health job {JobId}: {Output}", id, output);
            await store.SaveAsync(job with { Status = "succeeded", Result = result }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Health job {JobId} failed", id);
            await store.SaveAsync(job with { Status = "failed", Error = ex.Message }, CancellationToken.None);
        }
        finally { if (resultPath is not null) File.Delete(resultPath); }
    }
}
