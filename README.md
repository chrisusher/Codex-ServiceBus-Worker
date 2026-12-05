# CodexWorker

A fixed health-check job flows from an HTTP Azure Function through Service Bus to a second Functions host. The worker invokes the Codex CLI, which uses the repository's `codexworker-health` skill to call the configured API health endpoint. Job state and result are stored in Blob Storage.

## Prerequisites

- .NET 11 SDK, Aspire 17 CLI, Azure Functions Core Tools v4, Docker, and Python 3.
- Codex CLI installed and authenticated as the account running the worker. Check `codex login status` and trust the repository for that account.
- The worker runs `codex exec --sandbox danger-full-access` so its skill can access the network. Run it as a dedicated, least-privileged OS account on a trusted machine. The HTTP job API is function-key protected; restrict access to trusted callers. Do not expose the worker or store connection strings in source control.

## Local test

The default Aspire graph runs Azurite and the Service Bus emulator in Docker. The Service Bus emulator requires acceptance of its license. Configure the repository path and start Aspire from the repository root:

```bash
dotnet user-secrets set --project AppHost/AppHost.csproj 'Parameters:codex-worker-repo' "$PWD"
aspire start
```

Use the `api` HTTP endpoint shown in the Aspire dashboard (the Functions host normally disables function-key enforcement locally):

```bash
curl -i -X POST "$API_URL/api/jobs/health"
# Use the id from the JSON response:
curl "$API_URL/api/jobs/$JOB_ID"
```

The worker logs the Codex executable, arguments, working directory, stdout, stderr, and exit code in Aspire as the job runs. These logs can contain prompts and command output, so restrict access to them.

Poll until `Status` is `succeeded` or `failed`. A successful result contains the HTTP status and body returned by `/api/health`. Check the worker logs in the dashboard for the Codex invocation. The `HealthTargetUrl` injected by Aspire points at the local API; on the VPS set it to the deployed API's `/api/health` URL.

## Azure and VPS

Create a Service Bus namespace with a `codex-jobs` queue, and a Storage account. Deploy the API project to a .NET 11 isolated Azure Functions app and configure `AzureWebJobsStorage`, `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`, `JobStorage` (blob storage connection string), and `ServiceBusConnection` (Service Bus connection string). The API needs blob read/write and queue send rights. Linux hosting for .NET 11 requires Flex Consumption or another supported plan, not the legacy Linux Consumption plan.

Clone this repository onto the VPS. Install the same .NET SDK, Functions Core Tools, Python, and Codex CLI; log in to Codex as the service account. Start the worker from the repository with environment variables `AzureWebJobsStorage`, `JobStorage`, `ServiceBusConnection`, `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated`, `CodexWorkerRepo` (absolute checkout path), and `HealthTargetUrl` (the deployed API health URL). Optionally set `CodexExecutable` to an absolute path. Use the same storage account and queue as the API; the worker requires blob read/write and queue listen rights.

```bash
cd /path/to/Codex-ServiceBus-Worker/Worker
func start
```

For persistent operation, run that command in a systemd service with `WorkingDirectory` set to the Worker directory, the dedicated user, and a root-readable `EnvironmentFile` containing the settings above. Restart on failure, and ensure the service user's PATH contains `func`, `dotnet`, `codex`, and `python3`.

Send `POST /api/jobs/health` using the API's function key in the `x-functions-key` header. Query `GET /api/jobs/{id}` with the key. A 202 response means accepted for processing; it does not imply the health check succeeded. A failed submission returns 503. The job store is not a transactional outbox: an interruption between writing the initial status and queue publication can leave a pending record without a message. The worker leases each job blob and uses lease-conditioned writes to serialize duplicate deliveries; after a crash a job may be retried and run the health check again.

Set `EnableExistingResources=true` on the AppHost to use the existing sample resource graph instead of the local worker graph. The local graph is intended for testing, not Azure provisioning.
