# =============================================================================
# viewer.tf
# -----------------------------------------------------------------------------
# Deploys the web viewer (../viewer) as its own Cloud Run service. It is separate
# from the downloader so that it can sit behind a login, and so that it can only
# read comics and has no access to the OneDrive and Telegram secrets.
#
# Login is Identity-Aware Proxy (IAP) enabled directly on the service: only the
# Google account in var.viewer_email gets through. Nothing else may invoke the
# service, so if IAP were turned off, every request would be refused.
#
# Off when viewer_email or viewer_image is empty. The OAuth client IAP needs has to
# be set up once by hand; see ../bootstrap/README.md.
# =============================================================================

locals {
  viewer_count = var.viewer_email == "" || var.viewer_image == "" ? 0 : 1
}

resource "google_service_account" "viewer" {
  count = local.viewer_count

  account_id   = "comicdownloader-viewer"
  display_name = "Comic Viewer Runtime"

  depends_on = [google_project_service.apis]
}

resource "google_project_iam_member" "viewer_firestore" {
  count = local.viewer_count

  project = var.project_id
  role    = "roles/datastore.viewer"
  member  = "serviceAccount:${google_service_account.viewer[0].email}"
}

resource "google_storage_bucket_iam_member" "viewer_app_bucket" {
  count = local.viewer_count

  bucket = google_storage_bucket.app.name
  role   = "roles/storage.objectViewer"
  member = "serviceAccount:${google_service_account.viewer[0].email}"
}

# The archive pages show the images in the optional source bucket.
resource "google_storage_bucket_iam_member" "viewer_calvin_source" {
  count = var.calvin_hobbes_source_bucket == "" ? 0 : local.viewer_count

  bucket = google_storage_bucket.calvin_hobbes_source[0].name
  role   = "roles/storage.objectViewer"
  member = "serviceAccount:${google_service_account.viewer[0].email}"
}

# iap_enabled only exists in the beta provider in the 6.x series.
resource "google_cloud_run_v2_service" "viewer" {
  provider = google-beta
  count    = local.viewer_count

  name         = var.viewer_service_name
  location     = var.region
  launch_stage = "BETA"
  ingress      = "INGRESS_TRAFFIC_ALL"
  iap_enabled  = true

  template {
    service_account = google_service_account.viewer[0].email

    # One reader needs one instance, and this caps what the service can cost.
    scaling {
      min_instance_count = 0
      max_instance_count = 1
    }

    containers {
      image = var.viewer_image

      # Extra CPU while starting, since every visit after a quiet period waits for it.
      # With a resources block, cpu_idle has to be set to keep request-based billing.
      resources {
        limits = {
          cpu    = "1000m"
          memory = "512Mi"
        }
        cpu_idle          = true
        startup_cpu_boost = true
      }

      ports {
        container_port = 8080
      }

      env {
        name  = "GCP_PROJECT_ID"
        value = var.project_id
      }
      env {
        name  = "GCS_BUCKET_NAME"
        value = var.app_bucket_name
      }

      dynamic "env" {
        for_each = var.calvin_hobbes_source_bucket == "" ? [] : [var.calvin_hobbes_source_bucket]
        content {
          name  = "CALVIN_HOBBES_SOURCE_BUCKET"
          value = env.value
        }
      }
    }
  }

  depends_on = [
    google_project_service.apis,
    google_project_iam_member.viewer_firestore,
    google_storage_bucket_iam_member.viewer_app_bucket,
    google_storage_bucket_iam_member.viewer_calvin_source,
    time_sleep.deployer_iap_role,
  ]
}

# IAP calls the service as its own service agent, which is created on request.
resource "google_project_service_identity" "iap" {
  provider = google-beta
  count    = local.viewer_count

  project = var.project_id
  service = "iap.googleapis.com"

  depends_on = [google_project_service.apis]
}

resource "google_cloud_run_v2_service_iam_member" "viewer_iap_invoker" {
  count = local.viewer_count

  location = google_cloud_run_v2_service.viewer[0].location
  name     = google_cloud_run_v2_service.viewer[0].name
  role     = "roles/run.invoker"
  member   = "serviceAccount:${google_project_service_identity.iap[0].email}"
}

# The one account that may open the viewer.
resource "google_iap_web_cloud_run_service_iam_member" "viewer" {
  count = local.viewer_count

  location               = google_cloud_run_v2_service.viewer[0].location
  cloud_run_service_name = google_cloud_run_v2_service.viewer[0].name
  role                   = "roles/iap.httpsResourceAccessor"
  member                 = "user:${var.viewer_email}"

  depends_on = [time_sleep.deployer_iap_role]
}

# CI grants itself the IAP role in the same apply that first uses it, and a new
# grant takes a few minutes to work. Only waits when the role is first granted.
resource "time_sleep" "deployer_iap_role" {
  count = local.viewer_count

  create_duration = "180s"
  triggers = {
    role = google_project_iam_member.deployer["roles/iap.admin"].id
  }
}
