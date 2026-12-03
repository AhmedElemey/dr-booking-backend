# Backup and restore

The clinic database is backed up every night as an encrypted dump that you own, and a monthly
workflow proves the stored backup can actually be restored. Neither job keeps a copy in GitHub.

## The short version

Two layers, because they answer different failures:

1. **Neon's built-in restore, already on and free.** The project keeps a **6-hour history window**, so
   any mistake from the last six hours (a dropped table, a bad migration, an accidental delete) can
   be undone in the Neon console with "Restore from history". No setup, no cost on the Free plan.
2. **A nightly encrypted dump to your own private bucket (this PR).** This is the copy that survives
   losing the Neon project or the account, and the one that still exists when the damage is noticed
   weeks later. It is encrypted on the runner, so the bucket never holds readable patient data.

A monthly restore test downloads the newest stored dump, decrypts it, restores it into a throwaway
database, compares the result with production, and then deletes that database whether the test
passed or failed.

## Your four requirements, point by point

**1. No GitHub artifact, nothing in a log.**
The workflow never calls `upload-artifact`. The dump goes from the runner to the bucket and the local
file is deleted in a final step that runs even when an earlier step failed. The log carries only the
dump size, the table count, the ciphertext size, its sha256 and the object key. No row data, no
connection string.

**2. Where it is stored, whether it is encrypted, and for how long.**
Stored in a private bucket that you own, in an S3-compatible provider (Cloudflare R2 or Backblaze B2
both have a free tier). Encrypted before upload with [age](https://age-encryption.org) using a public
key that lives in the repo settings; the matching private key never enters GitHub, so a leaked bucket,
a leaked token or a leaked runner cannot read a single row. Retention is 30 daily dumps plus 12
monthly ones, enforced by a lifecycle rule on the bucket, not by the workflow.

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
2. Add a lifecycle rule: delete objects under `moonlight/` after 30 days, keep the first-of-month ones
   for 365 days (both providers call this a lifecycle rule; R2 and B2 both do prefixes).
3. Create an age key pair on your own machine: `age-keygen -o backup.key`. The output prints the public
   key (`age1...`); the private key stays in `backup.key`.
4. Keep the private key like a passport: in the password manager **and** on paper somewhere safe. If it
   is lost, every stored backup becomes unreadable. That is the cost of encrypting them.
5. Add these repository secrets under **Settings → Secrets and variables → Actions**:

| Secret | What it holds |
| --- | --- |
| `DATABASE_URL` | Production connection string in the Npgsql form the app already uses |
| `BACKUP_AGE_RECIPIENT` | The `age1...` public key |
| `BACKUP_AGE_IDENTITY` | The private key file contents, used only by the restore test |
| `BACKUP_S3_ENDPOINT` | The provider endpoint, e.g. `https://<account>.r2.cloudflarestorage.com` |
| `BACKUP_S3_BUCKET` | The bucket name |
| `BACKUP_S3_ACCESS_KEY_ID` | Bucket-scoped access key |
| `BACKUP_S3_SECRET_ACCESS_KEY` | Bucket-scoped secret key |

Until the secrets exist, both workflows stop on their first step with a message naming the missing
ones, instead of failing somewhere confusing.

## Restoring

Restoring is a manual, reviewed step, and the backup is a full logical dump, so it replaces whatever
is in the target database.

```bash
# 1. Download the newest object from the bucket
aws s3 cp s3://<bucket>/moonlight/<stamp>.dump.age . --endpoint-url <endpoint>

# 2. Decrypt with the private key
age --decrypt --identity backup.key --output moonlight.dump moonlight-<stamp>.dump.age

# 3. Restore into a scratch database first, never straight into production
createdb moonlight_restore
pg_restore --dbname moonlight_restore --no-owner --no-privileges --exit-on-error moonlight.dump
psql moonlight_restore -c 'select count(*) from "Clinic"'

# 4. Only for a real recovery, restore into production
pg_restore --dbname "$PRODUCTION_DB" --no-owner --no-privileges --clean --if-exists --exit-on-error moonlight.dump
```

Run `dotnet ef database update` afterwards if the dump predates a migration production already applied.

## Recovery expectations

- **Recovery point objective:** minutes, thanks to Neon's 6-hour history window; 24 hours for the
  off-provider copy, because the dump runs nightly.
- **Recovery time objective:** the restore test prints how long a full restore takes on a runner. For
  the current database size this is a couple of minutes, dominated by downloading and decrypting.
- Run the restore test after any migration that changes the schema, and before a release that touches
  the database.

## Not covered by this PR

- **Uploaded files.** If patient documents live on the Render disk or in a separate bucket rather than
  in the database, they need their own backup; this PR only covers the database. Say the word and I
  will add them.
- **Restoring on a schedule.** The test restores into a throwaway container to prove the backup works;
  it never restores into production automatically, by design.
