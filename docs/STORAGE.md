# Object storage on Render: the environment each bucket needs

The API writes patient files and doctor photos to S3-compatible buckets when they are configured, and to local disk when they are not. Both buckets are Backblaze B2 today, and both are reached through the same endpoint rule: one absolute URL, https except for a loopback host.

## Patient files (`Storage:Records*`)

| Variable | Value |
| --- | --- |
| `Storage__RecordsBucket` | the private patient-files bucket |
| `Storage__RecordsEndpoint` | `https://s3.eu-central-003.backblazeb2.com` |
| `Storage__RecordsAccessKeyId` | a key with read/write on that bucket only |
| `Storage__RecordsSecretAccessKey` | its secret |
| `Storage__RecordsRegion` | `eu-central-003` |

## Doctor photos (`Storage:Photos*`)

| Variable | Value |
| --- | --- |
| `Storage__PhotosBucket` | `drbooking-doctor-photos` |
| `Storage__PhotosEndpoint` | `https://s3.eu-central-003.backblazeb2.com` |
| `Storage__PhotosAccessKeyId` | a key for that bucket, separate from the patient-files key |
| `Storage__PhotosSecretAccessKey` | its secret |
| `Storage__PhotosRegion` | `eu-central-003` |

`Storage__PhotosRegion` is required: the code defaults an empty region to `auto`, and `auto` is a Cloudflare R2 value that Backblaze rejects. Set it to `eu-central-003`, the same region the endpoint's host names.

Setting some of a bucket's variables and leaving the rest empty stops the API at startup with a message naming the missing ones, rather than silently falling back to local disk. Leaving all of them empty keeps the bucket off, which is how development and the hosted demo run.
