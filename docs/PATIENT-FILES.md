# Patient files storage

Patient record attachments (pdf, jpg, png, up to 10 MB each) are stored behind `IRecordFileStorage`.
Two implementations exist:

| Storage | When | Where the bytes live |
| --- | --- | --- |
| Local disk | All four `Storage__Records*` settings below are empty (development, tests, the hosted demo) | `Storage__RecordsPath` on the container's disk. Not durable on Render Free: it is wiped on every deploy |
| S3-compatible bucket | All four settings are set | A private bucket. Files are never public; they are read back only through the authorized API endpoints, which log every download |

Setting only some of the four is a startup error. It never silently falls back to local disk.

## Settings

| Setting | Value |
| --- | --- |
| `Storage__RecordsBucket` | Bucket name. Use a bucket **separate from the backup bucket** |
| `Storage__RecordsEndpoint` | Provider endpoint, e.g. `https://<account>.r2.cloudflarestorage.com` |
| `Storage__RecordsAccessKeyId` | Access key scoped to that one bucket, Read and Write |
| `Storage__RecordsSecretAccessKey` | Its secret |
| `Storage__RecordsRegion` | Optional. Defaults to `auto`, which is what Cloudflare R2 expects |

Put the two key values in the host's secret store, never in the repo, a PR or a log.

## What this changes for files already on disk

Nothing is copied automatically. Object keys are the same file names as before, so the database rows do not change, but
the code only reads the bucket once it is configured. Files on the old container's disk are not visible to the new
build and are lost at the deploy anyway on a host with an ephemeral disk (Render Free). A row whose file is missing
returns 404 and is not logged as a download, as it does today.
On the hosted test and demo backends uploads are closed, so there are no real files to carry over. If real files exist on a
host with a persistent disk, copy that folder into the bucket **before** switching the settings on (same file names as keys).

## Deploy order

1. Create the private bucket and a bucket-scoped Read and Write key. Turn on versioning if the provider has it
   (Backblaze B2 and AWS S3 do; Cloudflare R2 has no object versioning, so rely on the nightly copy below).
2. Add the four settings to the backend service. Do not deploy yet.
3. Merge this PR and deploy the backend. New uploads go to the bucket from the first request.
4. Check: open the file of a test record and confirm the object appears in the bucket and the download opens.
5. Set up the nightly copy of the bucket to a second location (a separate PR).

Rolling back means removing the four settings. New files then go to local disk again; files already in the bucket stay
there but are not readable until the settings return.
