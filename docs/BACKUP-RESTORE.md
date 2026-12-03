# Database backup and restore

The clinic database is backed up every night, and a monthly workflow proves the backup can be
restored. Both workflows live in `.github/workflows` and run on GitHub Actions, so nothing extra
has to be paid for or hosted.

## What runs

| Workflow | When | What it does |
| --- | --- | --- |
| `db-backup.yml` | Daily at 02:00 UTC, or on demand | `pg_dump --format=custom` of the live database, uploaded as the workflow artifact `db-backup-<run id>` |
| `db-restore-test.yml` | Monthly at 03:00 UTC on the 1st, or on demand | Dumps the live database, restores it into a throwaway Postgres 16 container, then compares the tables and row counts |

Both workflows fail loudly instead of quietly producing an empty backup: the dump job rejects
anything under 10 KB or with no table data, and the restore job fails if the restored database has
different tables or a table that lost all of its rows.

## One-time setup

Add one repository secret, under **Settings → Secrets and variables → Actions**:

- `DATABASE_URL` — the production connection string in the same Npgsql form the app uses:
  `Host=<host>;Port=5432;Database=<db>;Username=<user>;Password=<password>`

The workflows convert it to the `PG*` variables the Postgres client tools expect, so the secret
never has to be rewritten by hand.

## Where the backups live

Each nightly run keeps its dump as a workflow artifact for **30 days**. That is the whole retention
policy: 30 daily restore points, held by GitHub, with no extra storage bill.

To download one: **Actions → Database backup → the run you want → Artifacts**.

If a longer retention is ever needed, the same dump file can be pushed to object storage; the
workflow has a single `Upload the dump` step to replace.

## Restoring

Restoring is deliberately a manual, reviewed step. The dump is a full logical backup, so restoring
replaces whatever is in the target database.

```bash
# 1. Download and unpack the artifact
unzip db-backup-<run id>.zip

# 2. Restore into a scratch database first, never straight into production
createdb moonlight_restore
pg_restore --dbname moonlight_restore --no-owner --no-privileges --exit-on-error moonlight-<stamp>.dump

# 3. Check it before touching production
psql moonlight_restore -c "select count(*) from \"Clinic\""

# 4. Only then, if this is a real recovery, restore into the production database
pg_restore --dbname "$PRODUCTION_DB" --no-owner --no-privileges --clean --if-exists --exit-on-error moonlight-<stamp>.dump
```

Run `dotnet ef database update` afterwards if the backup predates a migration that production has
already applied.

## Recovery expectations

- **Recovery point objective:** up to 24 hours of data, because the dump runs nightly. The database
  host also keeps its own point-in-time history, so a shorter window is usually available there for
  the last few hours; treat that as a bonus, not the plan.
- **Recovery time objective:** the restore test reports how long a full restore takes on the GitHub
  runner. For the current database size this is a couple of minutes, dominated by downloading and
  unpacking the dump.

## Running the test by hand

**Actions → Database restore test → Run workflow.** The job prints a per-table comparison, so a
failed run says exactly which table came back wrong.

Run it after any migration that changes the schema, and before a release that touches the database.
