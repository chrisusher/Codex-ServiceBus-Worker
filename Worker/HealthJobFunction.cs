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
        if (!Guid.TryParseExact(id, "N", out _))
        {
            throw new InvalidOperationException("Invalid job ID");
        }

        var lease = await store.AcquireJobLeaseAsync(id, ct);
        using var processingCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var renewalCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewLeaseAsync(lease, renewalCancellation.Token, processingCancellation);

        try
        {
            await ProcessAsync(id, lease.LeaseId, processingCancellation.Token);
        }
        finally
        {
            await renewalCancellation.CancelAsync();

            try
            {
                await renewal;
            }
            catch (OperationCanceledException) when (renewalCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                try
                {
                    await lease.ReleaseAsync(cancellationToken: CancellationToken.None);
                }
                catch (Azure.RequestFailedException ex) when (ex.Status is 404 or 409 or 412)
                {
                    logger.LogWarning("Job {JobId} lease was already lost", id);
                }
            }
        }
    }

    private static async Task RenewLeaseAsync(Azure.Storage.Blobs.Specialized.BlobLeaseClient lease, CancellationToken ct, CancellationTokenSource processingCancellation)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                await lease.RenewAsync(cancellationToken: ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await processingCancellation.CancelAsync();
            throw;
        }
    }

    private async Task LogCodexStreamAsync(StreamReader reader, string jobId, string stream)
    {
        string? line;

        while ((line = await reader.ReadLineAsync()) is not null)
        {
            logger.LogInformation("Codex {Stream} for job {JobId}: {Line}", stream, jobId, line);
        }
    }

    private async Task ProcessAsync(string id, string leaseId, CancellationToken ct)
    {
        var job = await store.GetAsync(id, ct) ?? throw new InvalidOperationException($"Job {id} not found");

        if (job.Status is "succeeded" or "failed")
        {
            return;
        }

        await store.SaveAsync(job with
        {
            Status = "running"
        }, ct, leaseId);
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
                WorkingDirectory = root,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--sandbox");
            start.ArgumentList.Add("danger-full-access");
            start.ArgumentList.Add("Use the $codexworker-health skill. Read .agents/skills/codexworker-health/SKILL.md and run python3 .agents/skills/codexworker-health/check.py exactly once; it must write the result file specified by CODEXWORKER_RESULT_PATH. Report the result.");
            start.Environment["CODEXWORKER_HEALTH_URL"] = url;
            start.Environment["CODEXWORKER_RESULT_PATH"] = resultPath;
            logger.LogInformation(
                "Starting Codex for job {JobId}: executable {Executable}; arguments {Arguments}; working directory {WorkingDirectory}",
                id, start.FileName, JsonSerializer.Serialize(start.ArgumentList), start.WorkingDirectory);

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Codex");
            var stdout = LogCodexStreamAsync(process.StandardOutput, id, "stdout");
            var stderr = LogCodexStreamAsync(process.StandardError, id, "stderr");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));

            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync(CancellationToken.None);
                await Task.WhenAll(stdout, stderr);
                throw;
            }

            await Task.WhenAll(stdout, stderr);
            logger.LogInformation("Codex exited for job {JobId} with code {ExitCode}", id, process.ExitCode);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"Codex exited with code {process.ExitCode}; see worker logs");
            }

            if (!File.Exists(resultPath))
            {
                throw new InvalidOperationException("Codex did not produce a health result; see worker logs");
            }
            var result = await File.ReadAllTextAsync(resultPath, ct);
            using var json = JsonDocument.Parse(result);
            var status = json.RootElement.GetProperty("statusCode").GetInt32();

            if (status is < 200 or >= 300)
            {
                throw new InvalidOperationException($"Health endpoint returned HTTP {status}: {result}");
            }

            logger.LogInformation("Codex completed health job {JobId}", id);
            await store.SaveAsync(job with
            {
                Status = "succeeded",
                Result = result
            }, ct, leaseId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Health job {JobId} failed", id);
            await store.SaveAsync(job with
            {
                Status = "failed",
                Error = ex.Message
            }, ct, leaseId);
        }
        finally
        {
            if (resultPath is not null)
            {
                File.Delete(resultPath);
            }
        }
    }
}
