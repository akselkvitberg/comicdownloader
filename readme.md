# Comic Downloader

Comic Downloader is an F# ASP.NET Core service that downloads comics on a schedule, stores downloaded images in Google Cloud Storage, keeps secrets and configuration in Secret Manager, uploads new images to OneDrive, and sends them to Telegram.

The service emits Cloud Run-friendly structured JSON logs and OpenTelemetry traces for inbound requests, job execution, and outgoing HTTP calls.

## Endpoints

- `GET /health` returns a simple health response.
- `POST /jobs/download` runs the comic download workflow.
- `POST /jobs/refresh-onedrive` refreshes the stored OneDrive refresh token.
- `POST /jobs/index` adds new comics to the search index and reads the text in them.

These job endpoints are intended to be invoked by Cloud Scheduler through an authenticated Cloud Run service.

## Web Viewer

[`viewer/`](viewer/) is a separate Cloud Run service for reading and searching the comics. It shows the newest
strips first, can show one comic at a time, and searches the text and captions in the [search index](#search-index).
A date picker starts the list at an earlier day, and `/calendar` shows how many strips each day of a month has.
All words must match, also as part of a longer word. When nothing matches, one misread letter per longer word is allowed.

Calvin and Hobbes and The Far Side have a page each (`/archive/calvin`, `/archive/farside`) with every strip in the
[source bucket](#source-bucket-comics-calvin-and-hobbes-the-far-side), numbered in order. Their daily strips are not in
the list of new comics, and neither are XKCD, Slack Wyrm and Swords, which have public archives. All five are still
downloaded and sent as before.

It keeps the whole index in memory and reads it again when it is more than 10 minutes old, or a day for the archives.
Images are served from the buckets through the viewer, so the buckets stay private.

Only the account in `viewer_email` can open it, through Identity-Aware Proxy. See
[`bootstrap/README.md`](bootstrap/README.md) for turning it on.

To run it locally with your own Google credentials (`gcloud auth application-default login`). Being the owner of the
project is not enough to see the images: your account also needs `roles/storage.objectViewer` on the buckets.

```powershell
$env:GCP_PROJECT_ID = "your-gcp-project-id"
$env:GCS_BUCKET_NAME = "your-app-bucket-name"
$env:CALVIN_HOBBES_SOURCE_BUCKET = "your-source-bucket-name" # optional, for the archive pages
dotnet run --project viewer
```

## Build

```powershell
dotnet build comicdownloader.slnx
```

## Publish Container Image

```powershell
dotnet publish .\comicdownloader.fsproj -t:PublishContainer -p:ContainerArchiveOutputPath=bin/Release/net10.0/comicdownloader-image.tar.gz
```

## Infrastructure and Deployment

Infrastructure is managed with Terraform under [`infra/`](infra/), and deployment
is fully automated with GitHub Actions ([`.github/workflows/deploy.yml`](.github/workflows/deploy.yml)).
Every push to `master` builds the container image, pins it by digest, and runs
`terraform apply` to update Cloud Run, IAM, Secret Manager containers, and the
two Cloud Scheduler jobs.

GitHub Actions authenticates to GCP keylessly via Workload Identity Federation —
no service-account key is stored.

### First-time setup

The one-time bootstrap (state bucket, initial image, secret seeding, GitHub
repository variables) is documented in [`bootstrap/README.md`](bootstrap/README.md).
After bootstrap, deployments require no local scripts.

## Configuration

The service expects Google Application Default Credentials and these environment variables:

- `GCS_BUCKET_NAME`: bucket used for downloaded comic images and dedupe markers.
- `GCP_PROJECT_ID` or `GOOGLE_CLOUD_PROJECT`: GCP project containing the Secret Manager secrets.
- `COMICDOWNLOADER_SECRET_PREFIX`: optional secret name prefix. Defaults to `comicdownloader-`.
- `CALVIN_HOBBES_SOURCE_BUCKET`: optional private GCS bucket containing scanned Calvin and Hobbes source images.
- `CALVIN_HOBBES_SOURCE_PREFIX`: optional object prefix inside the Calvin and Hobbes source bucket. Defaults to `sources/calvin-and-hobbes/`.
- `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`: optional OTLP endpoint for exporting OpenTelemetry traces from Cloud Run.

## Observability

- Logs are written as single-line JSON using `Google.Cloud.Logging.Console`, so Cloud Run forwards them to Cloud Logging with `logging.googleapis.com/trace`, `logging.googleapis.com/spanId`, and `logging.googleapis.com/trace_sampled` when request activity is present.
- Traces are created with OpenTelemetry ASP.NET Core and HTTP client instrumentation, plus an internal span around each `/jobs/*` execution.
- OTLP trace export is enabled automatically when `OTEL_EXPORTER_OTLP_TRACES_ENDPOINT` or `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

## Secret Layout

Secrets are resolved from Secret Manager using this pattern:

- `comicdownloader-settings-onedrive`
- `comicdownloader-settings-telegram`

If `COMICDOWNLOADER_SECRET_PREFIX` is set, it replaces the `comicdownloader-` prefix in those names.

`settings-onedrive` is stored as JSON and the refresh workflow writes a new secret version whenever the refresh token rotates.

## Source Bucket Comics (Calvin and Hobbes, The Far Side)

Calvin and Hobbes and The Far Side are pulled from a private GCS source bucket instead of a public feed.
Strips are pre-scheduled, two per day, as objects named `{prefix}_{yyyyMMdd}_{part}` in the bucket root:

- `calvin_20261022_1`, `calvin_20261022_2`, ...
- `farside_20261022_1`, `farside_20261022_2`, ...

Part 1 is picked up by runs before noon (container time, UTC) and part 2 by runs after.
A missing object for the current slot is skipped silently. Existing hash-based dedupe still applies,
so the several runs per half-day only send each strip once.

Example upload command (files already renamed to the scheduled object names):

```powershell
gcloud storage cp --content-type=image/jpeg .\farside-upload\* gs://YOUR_SOURCE_BUCKET/
```

To enable the source, set `calvin_hobbes_source_bucket` (and optionally
`calvin_hobbes_source_prefix`) in `infra/terraform.tfvars`. Terraform creates the
bucket, grants the runtime service account read access, and wires the
`CALVIN_HOBBES_SOURCE_BUCKET` / `CALVIN_HOBBES_SOURCE_PREFIX` environment
variables into the Cloud Run service.

## Object Layout

Downloaded comic images are stored in GCS as normalized object paths:

- `<comic-name>/<hash>`

Each object also carries the comic's name and caption as custom metadata (`comic`, `caption`).
Images stored before the search index was added have neither. Images imported from an older collection also have
`published`, the time the comic came out, such as `2016-01-27T12:00:00Z`.

Those same objects are used as the dedupe markers, so an existing object means the comic has already been processed.
A comic whose Telegram send fails is not stored, so the next run tries it again.

`failures/<comic-name>` holds the number of runs in a row in which a comic failed to download, and whether it has alerted.
The alert email and Telegram message are sent once, on the third failed run in a row. A successful run resets this.

## Search Index

`/jobs/index` keeps one Firestore document per image in the `comics` collection, with the ID `<comic-name>_<hash>`:

| Field | Content |
| --- | --- |
| `comic`, `slug` | Display name, and the normalized name used in object paths |
| `objectName`, `contentType` | Where the image is in the app bucket, and its type |
| `downloadedAt` | When the image was stored, or `published` for an imported one |
| `caption` | Caption from the source, such as XKCD's alt text, or null |
| `text` | Text that Cloud Vision read in the image, or null until it has been read |
| `ocrStatus` | `pending`, `done` or `failed` (Vision rejected the image, or reading it kept failing) |
| `ocrAttempts` | How many times reading the text has failed |
| `ocrAt` | When the text was read |

The comics that the viewer leaves out are not indexed. Instead, the `archive` collection has one document per image in the
source bucket, with the object name as ID and the fields `slug` (`calvin` or `farside`), `objectName`, `text`, `ocrStatus`,
`ocrAttempts` and `ocrAt`. New comics are read first, and the archives get what is left of each run.

When the number of comics or the time of the last `ocrAt` has changed, the job also writes the whole `comics` collection to
`index/catalog-v1.json` in the app bucket. The viewer starts from that one file instead of reading every document, and
only reads Firestore when the file does not exist. After editing documents by hand, delete the file and run the job again.

The job runs 20 minutes after each download. It compares the bucket with the newest document in the index,
so an empty index is filled with every comic already stored. It reads at most 400 images per collection and run, and the
rest wait for the next one. To work through a backlog faster, start the job again after each run finishes:

```powershell
gcloud scheduler jobs run comicdownloader-index --location=europe-west1
```

To read a comic's text again, set its `ocrStatus` back to `pending` and its `ocrAttempts` to `0`.

A comic that cannot be read is tried again on later runs and marked `failed` after five attempts, as long as
other comics can be read. The job itself only fails, and so alerts, when nothing in a run could be read and
either five or more comics failed or one of them failed for the third time.

Cloud Vision is free for the first 1,000 images each month, then costs $1.50 per 1,000.
