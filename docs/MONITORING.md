# Uptime monitoring and error counters

Two cheap pieces answer "is the hosted test backend down, and is it throwing errors".
Everything runs on free tiers: the probe is a GitHub Actions cron (free for public
repos) against the free Render instance.

## Hourly health probe

`.github/workflows/health-monitor.yml` runs every hour at :23 UTC (and on demand with
*Run workflow*) and GETs `https://moonlight-backend-test.onrender.com/health`.

- A sleeping free instance can take about a minute to wake, so each attempt allows 150
  seconds and the probe tries 3 times with 30 seconds between attempts. One 200 is
  enough to count as healthy.
- When all 3 attempts fail, the workflow opens one issue titled
  `[uptime] backend-test /health failing`, or comments on it if it is already open, so
  there are never duplicate alert issues. The issue carries the HTTP status, the probe
  log and a link to the failing run.
- The first successful probe after a failure comments "healthy again" and closes that
  issue. The issue history is the uptime record.
- The workflow token may only write issues (`permissions: issues: write`); it cannot
  read or push code, and no secrets are involved, so the alert text is safe on a public
  repository.

### Free-tier budget

Each probe keeps the free Render instance awake for about 15 minutes. Hourly probes
cost about 15 of every 60 minutes, roughly 185 instance-hours a month, well inside the
750 free hours and leaving room for the console and hands-on testing. Do not tighten
the interval below ~20 minutes: that keeps the instance awake around the clock
(~744 hours a month) and spends the whole free quota on monitoring alone.

GitHub pauses scheduled workflows after 60 days without repository activity. Any commit,
or running the workflow manually once, re-arms the schedule.

## Error counters on /health

`GET /health` still answers 200 (healthy) or 503 (unhealthy), and now also reports
in-process tallies:

```json
{
  "status": "Healthy",
  "checks": { "database": "Healthy" },
  "errors": { "unhandledExceptions": 0, "serverErrorResponses": 0 }
}
```

- `unhandledExceptions`: requests that threw and were turned into a 500 problem
  response by the exception handler.
- `serverErrorResponses`: requests that ended with a 5xx status without throwing,
  including this endpoint's own 503s while the database is unreachable.

Both live in memory (`ServerErrorMetrics`) and reset when the host restarts, which on
the free plan also means every sleep. They are a smoke signal for "errors since this
instance started", not an audit trail; the durable record is the uptime issue plus the
workflow history. A `ServerErrorMetricsMiddleware` just inside the exception handler
counts each failing request exactly once.
