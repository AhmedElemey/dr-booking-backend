# Monitoring: the hourly /health probe and the error counters

Two cheap pieces answer "is the hosted test backend up, and is it throwing errors". Everything runs on free tiers: the probe is a GitHub Actions cron (free minutes on a public repo) against the free Render instance.

## Hourly health probe

`.github/workflows/health-monitor.yml` runs every hour at :05 UTC, and on demand with *Run workflow*, and GETs the value of the repository variable `HEALTH_URL`. When that variable is unset it falls back to `https://moonlight-backend-test.onrender.com/health`.

- A check counts as healthy only when the response is HTTP 200 **and** the body's `status` is `Healthy`. A 200 with an unhealthy body is a failure.
- A sleeping free instance can take about a minute to wake, so the request allows 90 seconds and is retried twice with 15 seconds between attempts before the check is called a failure.
- One open issue carries the alert, titled `Backend health check failing`. The first failure opens it with the HTTP code, the reported `status`, the `errors` payload and a link to the run; later failures comment on that same issue instead of opening a new one every hour. The first healthy check after a failure comments that it recovered and closes the issue. The issue history is the uptime record.
- The job only ever sends `GET /health`. It never checks out code, and its token carries `contents: read` and `issues: write` only, so the alert text is safe on a public repository.

### Free-tier budget

Each probe keeps the free Render instance awake for about 15 minutes. Hourly probes cost about 15 of every 60 minutes, roughly 185 instance-hours a month, which fits inside the 750 free hours and leaves room for the console and hands-on testing. Do not tighten the interval below roughly 20 minutes: that keeps the instance awake around the clock, about 744 hours a month, and spends the whole free quota on monitoring alone.

GitHub pauses scheduled workflows after 60 days without repository activity. Any commit, or running the workflow manually once, re-arms the schedule.

To point the monitor at another service, set the repository variable `HEALTH_URL`. No code change is needed.

## Error counters on /health/details

`GET /health` is liveness only: it answers 200 (healthy) or 503 (unhealthy) with `status` and `checks`, and nothing
about the deployment. The tallies, the day's OTP budget and the running commit are on `GET /health/details`, which
answers 404 unless the request carries `X-Ops-Token` equal to the service's `Ops:HealthToken` setting (and always 404
when that setting is empty). To keep the counters in the hourly probe, set `Ops:HealthToken` on the service, add the
same value as the repository secret `HEALTH_TOKEN`, and point `HEALTH_URL` at `/health/details`; the workflow sends
the header when the secret exists.

```json
{
  "status": "Healthy",
  "checks": { "database": "Healthy" },
  "errors": { "sinceStart": 0, "lastHour": 0 }
}
```

The body below is the details endpoint's:

```json
{
  "status": "Healthy",
  "checks": { "database": "Healthy" },
  "errors": { "sinceStart": 0, "lastHour": 0 }
}
```

- `sinceStart`: 5xx responses this host has produced since it started.
- `lastHour`: 5xx responses in the rolling hour, kept in 60 one-minute slots that are reused as their minute passes, so the window needs no timers.
- Counted are responses that end in a 5xx status, including ones that threw and were turned into a 500 by the exception handler, and the 503 `SERVICE_BUSY` a database timeout answers with. 2xx and 4xx are not counted, and the counting happens after the response is written, so a failing request's own body reports the count from before it.

Both numbers live in memory and reset when the host restarts, which on the free plan includes every sleep. They are a smoke signal for "errors since this instance started", not an audit trail; the durable record is the alert issue plus the workflow history.
