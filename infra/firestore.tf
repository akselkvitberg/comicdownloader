# =============================================================================
# firestore.tf
# -----------------------------------------------------------------------------
# Creates the Firestore database that holds the comic index: one document per
# stored image, with its caption and the text read from it. It can be rebuilt
# from the app bucket, at the cost of running every image through Vision again.
# =============================================================================

resource "google_firestore_database" "default" {
  # The free tier covers one database per project.
  name        = "(default)"
  location_id = var.region
  type        = "FIRESTORE_NATIVE"

  delete_protection_state = "DELETE_PROTECTION_ENABLED"

  depends_on = [
    google_project_service.apis,
    # CI grants itself the right to create the database in the same apply.
    google_project_iam_member.deployer,
  ]
}
