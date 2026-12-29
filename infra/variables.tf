# =============================================================================
# variables.tf
# -----------------------------------------------------------------------------
# Declares every input the configuration accepts. Variables without a `default`
# are mandatory and must be supplied (via -var, a tfvars file, or CI). Those
# with a default are optional overrides. Several variables are deliberately
# coupled to runtime app behaviour or to "empty string = feature off" toggles;
# those non-obvious couplings are called out below.
# =============================================================================

variable "project_id" {
  type        = string
  description = "GCP project ID that hosts the service."
}

variable "region" {
  type        = string
  description = "Region for Cloud Run, Artifact Registry, and buckets."
  default     = "europe-west1"
}

variable "service_name" {
  type        = string
  description = "Cloud Run service name. Also used as the Scheduler job prefix."
  default     = "comicdownloader"
}

variable "artifact_registry_repository" {
  type        = string
  description = "Artifact Registry Docker repository ID for container images."
  default     = "comicdownloader"
}

variable "app_bucket_name" {
  type        = string
  description = "GCS bucket for downloaded comic images and dedupe markers."
}

# Empty string is a sentinel: it switches the whole Calvin and Hobbes feature
# off. When empty, the source bucket, its IAM binding, and the related env vars
# are all skipped (see count/conditional logic in storage.tf, iam.tf, cloud_run.tf).
variable "calvin_hobbes_source_bucket" {
  type        = string
  description = "Optional private GCS bucket holding Calvin and Hobbes source images. Empty string disables it."
  default     = ""
}

variable "calvin_hobbes_source_prefix" {
  type        = string
  description = "Object prefix inside the Calvin and Hobbes source bucket."
  default     = "sources/calvin-and-hobbes/"
}

# Non-obvious coupling: this prefix is how the app finds its secrets at runtime.
# It is both used to name the Secret Manager secrets (secrets.tf) AND passed to
# the container as COMICDOWNLOADER_SECRET_PREFIX (cloud_run.tf). The two must
# agree or the app looks up secret names that don't exist.
variable "secret_prefix" {
  type        = string
  description = "Secret name prefix. Must match COMICDOWNLOADER_SECRET_PREFIX in the app."
  default     = "comicdownloader-"
}

# Empty string sentinel again: when blank, the OTLP env var is omitted entirely
# so the app exports no traces (rather than exporting to a broken endpoint).
variable "otlp_traces_endpoint" {
  type        = string
  description = "Optional OTLP traces endpoint. Empty string disables OTLP export."
  default     = ""
}

variable "download_schedule" {
  type        = string
  description = "Cron schedule for the comic download job."
  default     = "0 */5 * * *"
}

variable "refresh_schedule" {
  type        = string
  description = "Cron schedule for the OneDrive token refresh job."
  default     = "0 0 * * *"
}

# Runs 20 minutes after each download so new comics are searchable soon after.
variable "index_schedule" {
  type        = string
  description = "Cron schedule for the job that indexes comics and reads their text."
  default     = "20 */5 * * *"
}

variable "scheduler_time_zone" {
  type        = string
  description = "IANA time zone for the Cloud Scheduler jobs."
  default     = "Etc/UTC"
}

# Pinning by digest (image@sha256:...) rather than a mutable tag (:latest) makes
# deploys deterministic: Terraform only rolls out a new Cloud Run revision when
# the digest actually changes, and the deployed code is unambiguous.
variable "image" {
  type        = string
  description = "Fully-qualified container image to deploy, ideally pinned by digest. Supplied by CI."
}

# Empty string sentinel: when blank, no notification channel or alert policy is
# created (see monitoring.tf).
variable "alert_email" {
  type        = string
  description = "Email address that receives comic download failure alerts. Empty string disables alerting."
  default     = ""
}

# Empty string sentinel: when blank, the viewer is not deployed (see viewer.tf).
variable "viewer_email" {
  type        = string
  description = "Google account allowed to open the web viewer. Empty string disables the viewer."
  default     = ""
}

variable "viewer_image" {
  type        = string
  description = "Fully-qualified container image of the web viewer, ideally pinned by digest. Supplied by CI."
  default     = ""
}

variable "viewer_service_name" {
  type        = string
  description = "Cloud Run service name of the web viewer."
  default     = "comicviewer"
}

variable "github_repository" {
  type        = string
  description = "GitHub repository in 'owner/repo' form, allowed to authenticate via Workload Identity Federation."
}

# The branch CI is allowed to deploy from. Used to pin the WIF trust condition to
# refs/heads/<deploy_branch>, so only workflow runs on this branch can mint a
# token for the (highly privileged) deployer SA. Must match the branch that
# actually triggers deploy.yml.
variable "deploy_branch" {
  type        = string
  description = "Branch allowed to authenticate via WIF and deploy. Must match deploy.yml's trigger."
  default     = "master"
}
