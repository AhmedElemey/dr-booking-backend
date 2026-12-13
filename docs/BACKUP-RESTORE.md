# Backup and restore

The clinic database is backed up on two daily scheduled slots, 02:00 and 12:00 UTC, as an encrypted
dump that you own, and a monthly workflow proves the stored backup can actually be restored. Neither job keeps a copy in GitHub.

## The short version

Two layers, because they answer different failures:

1. **Neon's built-in restore, already on and free.** The project keeps a **6-hour history window**, so
   any mistake from the last six hours (a dropped table, a bad migration, an accidental delete) can
   be undone in the Neon console with "Restore from history". No setup, no cost on the Free plan.
2. **A nightly encrypted dump to your own private bucket (this PR).** This is the copy that survives
   losing the Neon project or the account, and the one that still exists when the damage is noticed
   weeks later. It is encrypted on the runner, so the bucket never holds readable patient data.

Every dump is uploaded with a small manifest: the tables it holds and how many rows each one had at
dump time. A monthly restore test downloads the newest dump and its manifest, decrypts both, restores
the dump into a throwaway database, checks the result against the manifest, and then deletes that
database whether the test passed or failed. It never connects to production, so a migration deployed
after the dump cannot fail it (it did, on 2026-12-06: the finance tables landed hours after that
night's dump and the old production comparison reported drift as a failure).

## Your four requirements, point by point

**1. No GitHub artifact, nothing in a log.**
The workflow never calls `upload-artifact`. The dump goes from the runner to the bucket and the local
file is deleted in a final step that runs even when an earlier step failed. The log carries only the
dump size, the table count, the ciphertext size, its sha256 and the object key. No row data, no
connection string.

**2. Where it is stored, whether it is encrypted, and for how long.**
Stored in a private bucket that you own, in an S3-compatible provider (Cloudflare R2 or Backblaze B2
both have a free tier). Encrypted before upload with [age](https://age-encryption.org) using a public
key that lives in the backups environment; a leaked bucket token alone cannot read a single row; the backup job can't either. Only the restore-test job in the main-only backups environment holds the private key. Dumps go under `daily/`, and the first
dump of each month is also copied to `monthly/`. Retention is 30 days for `daily/` and 365 days for
`monthly/`, enforced by lifecycle rules on the bucket, not by the workflow.

**3. The connection string never reaches an error message.**
The step that touches it never runs `set -x` and never echoes it. The value is parsed in memory into
the `PG*` variables libpq reads, so it never appears on a command line, in `$GITHUB_ENV`, or in a
process list. `pg_dump`'s stderr is captured to a file, passed through a redaction filter that masks
`Password=...` and `user:password@`, and only then printed. `pg_dump` runs without `--verbose`, which
would echo statements. The same rules apply in the restore test, which additionally writes the age
private key to a `umask 077` file and deletes it in the same step.

**4. The temporary restore database is always deleted.**
The test creates its own database inside a throwaway Postgres container, and the last step runs with
`if: always()`, so it executes after a pass, a failure or a cancelled run. It drops the database with
`with (force)`, then queries `pg_database` and **fails the job if the database still exists**. The
container itself is destroyed with the runner. The decrypted dump is deleted in the same step.

## What each option costs and what it protects against

| Option | Cost | Protects against | Does not protect against |
| --- | --- | --- | --- |
| Neon instant restore (current Free plan) | $0 | A mistake in the last 6 hours | Losing the Neon project or account; damage older than 6 hours |
| Neon paid plan (Launch) | Usage-based; Neon quotes a typical $15/month. A longer history window costs $0.20 per GB-month of retained WAL, and scheduled snapshots are a paid feature | A mistake inside the longer window you configure (1 day by default); convenient snapshots | Losing the provider or the account; no portable copy |
| Nightly encrypted dump to your own bucket (this PR) | $0 inside the R2/B2 free tier (10 GB); a few cents a month beyond it | Provider or account loss, ransomware, a corruption found weeks later, moving to another provider | Sub-day granularity — that is what Neon's history window is for |
| GitHub Actions artifacts (first version of this PR) | $0 | Nothing that matters here | **Rejected:** the repo is public, so anyone who can read it can download the artifacts, and patient data would be exposed |

Recommendation: keep the free Neon window and take this PR. The paid Neon plan is worth it only if you
want a longer history window without owning a bucket; it still leaves you with a single provider.

## One-time setup

1. Create a private bucket at Cloudflare R2 or Backblaze B2, and an access key limited to that bucket.
2. Add two lifecycle rules: delete objects under `daily/` after 30 days, and under `monthly/` after
   365 days. Turn on object versioning if the provider offers it.
3. Create an age key pair on your own machine: `age-keygen -o backup.key`. The file holds the private
   key (`AGE-SECRET-KEY-1...`, this is the secret) and a comment with the public key (`age1...`, safe
   to share). The command also prints the public key.
4. Keep the private key like a passport: in the password manager **and** on paper somewhere safe. If it
   is lost, every stored backup becomes unreadable. That is the cost of encrypting them.
5. Create a read-only database role for the backup, so the secret in GitHub cannot change data. In the
   Neon SQL editor (or any admin connection):

   ```sql
   create role backup_reader with login password '<generate a long random password>';
   grant pg_read_all_data to backup_reader;
   ```

   `pg_read_all_data` reads every table and sequence and writes nothing. Use the **direct** host in
   `DATABASE_URL` (Neon's host without `-pooler`): the pooler does not support `pg_dump` reliably, and
   the workflow refuses a pooled host. The connection uses `sslmode=verify-full` against the system
   certificate store.
6. Create a GitHub **Environment** named `backups` under **Settings → Environments**. Under
   "Deployment branches and tags" choose "Selected branches and tags" and add only `main`. Put all
   seven secrets below in that environment, not in the repository-wide secrets. Both jobs declare
   `environment: backups`, so a branch, a fork or a pull request cannot read them.

| Secret | What it holds |
| --- | --- |
| Secret | What it holds |
| --- | --- |
| `DATABASE_URL` | Connection string of the read-only `backup_reader` role on the direct host, in the Npgsql form: `Host=...;Port=5432;Database=...;Username=backup_reader;Password=...`. `Server`, `User Id`, `Initial Catalog` and `Pwd` are accepted as well. A password containing `;` is not supported. Only the backup job uses it; the restore test needs no database credential at all |
| `BACKUP_AGE_RECIPIENT` | The **public** key (`age1...`), used by the nightly backup. The backup refuses a value that is not a public key |
| `BACKUP_AGE_IDENTITY` | The **private** key (`AGE-SECRET-KEY-1...`), used only by the restore test. The restore job refuses a value that is not a private key |
| `BACKUP_S3_ENDPOINT` | The provider endpoint, e.g. `https://<account>.r2.cloudflarestorage.com` |
| `BACKUP_S3_BUCKET` | The bucket name |
| `BACKUP_S3_ACCESS_KEY_ID` | Bucket-scoped access key |
| `BACKUP_S3_SECRET_ACCESS_KEY` | Bucket-scoped secret key |
| `FILES_S3_ENDPOINT` | Endpoint of the **patient-files** bucket's provider (the files backup needs it) |
| `FILES_S3_BUCKET` | The patient-files bucket name. Must differ from `BACKUP_S3_BUCKET` |
| `FILES_S3_ACCESS_KEY_ID` | Access key scoped to the patient-files bucket |
| `FILES_S3_SECRET_ACCESS_KEY` | Its secret |

Until the secrets exist, both workflows stop on their first step with a message naming the missing
ones, instead of failing somewhere confusing. The workflows also mask the database host and password
in the log, set `AWS_REQUEST_CHECKSUM_CALCULATION` and `AWS_RESPONSE_CHECKSUM_VALIDATION` to
`when_required` so R2 and other S3-compatible stores accept the upload, and use Postgres 16 (Neon's
major version, read from the project's Overview page).

## A stale dump turns the run red

A scheduled workflow on a quiet repository is not a reliable clock. This one's 02:00 UTC slot has
landed anywhere between 10:10 and 14:37 UTC, and a run can be skipped entirely. Left alone, that
means a day with no dump while every run in the Actions tab is green, which reads as "the backup is
fine".

Two things now guard against that:

- **A second slot**, `0 12 * * *`, ten hours after the first, so a delayed or skipped run has another
  chance the same day. With both slots working, the usual gap between dumps is around 12 hours
  instead of 20 to 26.
- **A staleness guard.** The job reads the age of `daily/latest.dump.age` *before* it takes the new
  dump, and its last step fails the run when that age is past the limit. The fresh dump is stored
  first, so the alert never costs you the copy it just made.

The limit defaults to 24 hours and can be changed without touching the workflow: set the repository
variable `BACKUP_MAX_AGE_HOURS` (Settings -> Secrets and variables -> Actions -> Variables). The
check itself lives in `.github/scripts/dump-age-guard.sh`, and `.github/scripts/test-dump-age-guard.sh`
proves it red on a stale dump and green on a fresh one; CI runs that test on every change.

The first run after this change may legitimately be red if the previous day's slot never landed. A
red run means "the newest copy you have is older than a day", not "this run failed to make one".

## Restoring

Restoring is a manual, reviewed step, and the backup is a full logical dump, so it replaces whatever
is in the target database.

```bash
# 1. Download the newest dump (the backup refreshes the fixed latest.dump.age pointer on every run,
#    so no list call is ever needed - each bucket key is scoped to its one bucket)
aws s3 cp s3://<bucket>/daily/latest.dump.age . --endpoint-url <endpoint>
#    (a specific dated dump is daily/<stamp>.dump.age; the yearly-kept ones are under monthly/)
#    Its manifest is daily/latest.manifest.age, or daily/<stamp>.manifest.age for a dated dump; it
#    tells you what that dump held, and it is worth reading before you overwrite anything.

# 2. Decrypt with the private key
age --decrypt --identity backup.key --output moonlight.dump <stamp>.dump.age

# 3. Restore into a scratch database first, never straight into production
createdb moonlight_restore
pg_restore --dbname moonlight_restore --no-owner --no-privileges --exit-on-error moonlight.dump
psql moonlight_restore -c 'select count(*) from "Clinic"'

# 4. Only for a real recovery, restore into production
pg_restore --dbname "$PRODUCTION_DB" --no-owner --no-privileges --clean --if-exists --exit-on-error moonlight.dump
```

Run `dotnet ef database update` afterwards if the dump predates a migration production already applied.

## What the restore test proves

`.github/workflows/db-restore-test.yml` runs on the first of each month at 03:00 UTC and on demand
with *Run workflow*. It proves the newest dump restores to what it held:

- The manifest that the backup wrote beside the dump (`daily/latest.manifest.age`, refreshed on every
  run) lists each table with data and its row count at dump time.
- A table in the manifest that is missing after the restore fails the test, as does a table that held
  rows and came back empty, or one that lost more than a tenth of its rows.
- Rows that arrived between the count and the dump only make the restored count higher, which passes.
- It never reads production: the run needs the bucket secrets and the age private key, and no
  database connection.

### The runs so far

A run's log is deleted after 90 days, so its result is written down here. Add a row after every run,
with the link.

| Run (UTC) | Commit | Result | What it showed |
| --- | --- | --- | --- |
| [2026-12-04 00:18](https://github.com/AhmedElemey/dr-booking-backend/actions/runs/47235057039) | `f68c42b` | passed | 32 tables and 1,331 rows restored. The test still compared the restore with production then |
| [2026-12-06 16:29](https://github.com/AhmedElemey/dr-booking-backend/actions/runs/47673241210) | `ccfd596` | failed | "The restored database does not have the same tables as production": the finance tables landed hours after that night's dump. The backup was whole; the comparison was the problem, and that is what the manifest replaced |
| [2026-12-08 14:56](https://github.com/AhmedElemey/dr-booking-backend/actions/runs/48087292731) | `1d35cfc` | passed | 47 tables and 3,750 rows restored, exactly the manifest's 3,750 |
| [2026-12-11 15:20](https://github.com/AhmedElemey/dr-booking-backend/actions/runs/48812238425) | `704d0ee` | passed | 47 tables and 4,751 rows restored, exactly the manifest's 4,751 |

The test refuses a dump whose `daily/latest.dump.age` pointer is older than two days, so a row above
also says the nightly backup was current on the day it was checked. The Actions tab has the newest
state; this table is the part that survives the log.

A failed run opens an issue assigned to the owner and comments on it while it keeps failing (the last
steps of both workflows). The restore workflow's `simulate_failure` input proves that alert path on
demand: a run with it set fails on purpose, and the next run without it closes the issue.

## Recovery expectations

- **Recovery point objective:** minutes, thanks to Neon's 6-hour history window; 24 hours for the
  off-provider copy, because the dump runs nightly.
- **Recovery time objective:** the restore test prints how long a full restore takes on a runner. For
  the current database size this is a couple of minutes, dominated by downloading and decrypting.
- Run the restore test after a release that touches the database, if you want proof against a fresh
  dump. It compares the dump with itself, so a schema change alone does not break it; what it catches
  is a dump that no longer restores completely.

## Patient files

Uploaded patient files live in their own private bucket (see [PATIENT-FILES.md](PATIENT-FILES.md)),
outside the database, so the nightly dump does not cover them. A second nightly workflow,
`.github/workflows/file-backup.yml`, copies every object in the patient-files bucket into the backup
bucket:

- Each file is downloaded to the runner, encrypted with the same age public key, and only then
  written to the backup bucket, so the backup bucket still holds nothing readable.
- Copies land under `daily/files/<date>/` (and `monthly/files/<date>/` on the first of the month),
  inside the same `daily/` and `monthly/` prefixes as the database dump, so the same two lifecycle
  rules (30 and 365 days) expire them. Each night is a full snapshot under a new date folder; the
  lifecycle rules bound the storage, which suits the free 10 GB tier at clinic scale.
- The log prints only how many files and bytes were copied. Object keys, which are file names, are
  never printed.
- An empty bucket is a notice, not a failure. A download or upload that fails fails the run with a
  count, never a key.
- The job reads the patient-files bucket with the same bucket-scoped token the API writes with
  (`FILES_S3_*` secrets). A read-only token would be tighter still; say the word and the setup gains
  one.

Restoring one file or a whole snapshot is manual, like the database:

```bash
# Download the snapshot date you want, decrypt each file, upload it back under its original key
aws s3 cp s3://<backup-bucket>/daily/files/<date>/ . --recursive --endpoint-url <endpoint>
age --decrypt --identity backup.key --output <original-key> <original-key>.age
aws s3 cp <original-key> s3://<files-bucket>/<original-key> --endpoint-url <files-endpoint>
```

The object key is the file name the API expects, so a restored file is visible to the patient and the
clinic again without touching the database.

## Not covered

- **Restoring on a schedule.** The test restores into a throwaway container to prove the backup works;
  it never restores into production automatically, by design.
