---
name: codexworker-health
description: Check the configured CodexWorker API health endpoint and record the result for a queue job.
---

Run `python3 .agents/skills/codexworker-health/check.py` from the CodexWorker repository root. The worker provides `CODEXWORKER_HEALTH_URL` and `CODEXWORKER_RESULT_PATH`. Report the result without changing it. The script writes the HTTP status and body to the result file.
