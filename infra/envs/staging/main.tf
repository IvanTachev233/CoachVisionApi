# Vision staging: the API and worker services, GitHub Actions access and
# monitoring. Images come from production's registry (envs/production).

locals {
  project_id        = "coachvision-staging"
  region            = "europe-west1"
  github_repo       = "IvanTachev233/CoachVisionApi"
  github_repo_id    = "1457436014"
  github_sub_prefix = "repo:IvanTachev233@63864892/CoachVisionApi@1457436014"

  # LiftBig's modules at a tag (ADR 0017 addendum); move both roots to a new tag together.
  modules = "git::https://github.com/IvanTachev233/LiftBig.git//infra/modules"
  ref     = "?ref=infra-modules-v3"

  apis = toset([
    "cloudresourcemanager.googleapis.com",
    "cloudscheduler.googleapis.com",
    "iam.googleapis.com",
    "iamcredentials.googleapis.com",
    "monitoring.googleapis.com",
    "pubsub.googleapis.com",
    "run.googleapis.com",
    "secretmanager.googleapis.com",
    "serviceusage.googleapis.com",
    "storage.googleapis.com",
    "sts.googleapis.com",
  ])
}

resource "google_project_service" "this" {
  for_each = local.apis

  project = local.project_id
  service = each.value
}

# Public API, on its run.app URL until Vision has a domain (ADR 0016).
module "api" {
  source = "${local.modules}/service${local.ref}"

  project_id              = local.project_id
  region                  = local.region
  name                    = "vision-api"
  runtime_sa_id           = "vision-api-runtime"
  runtime_sa_display_name = "vision-api-runtime"
  secrets                 = ["vision-db-connection-string"] # V4a; the runbook has Ivan put a value in once the role exists
  max_instances           = 2

  depends_on = [google_project_service.this]
}

# Private worker: only identities granted run.invoker elsewhere can call it.
# max_instances becomes the Cloud Run scaling limit via module `service`'s
# `scaling { max_instance_count = var.max_instances }` (infra-modules-v3
# infra/modules/service/main.tf): the cap row V3a asks for is already in
# place here, capped lower than the API's.
module "worker" {
  source = "${local.modules}/service${local.ref}"

  project_id              = local.project_id
  region                  = local.region
  name                    = "vision-worker"
  runtime_sa_id           = "vision-worker-runtime"
  runtime_sa_display_name = "vision-worker-runtime"
  secrets                 = []
  max_instances           = 1
  public                  = false
  cpu                     = "2"
  memory                  = "2Gi"
  # One video at a time takes minutes, and up to 9 more wait their turn in the
  # same instance (vision_worker/jobs.py): a push refused for lack of room
  # would count as a failed attempt.
  request_timeout_seconds = 1800
  concurrency             = 10

  depends_on = [google_project_service.this]
}

module "github_ci" {
  source = "${local.modules}/github-ci${local.ref}"

  project_id            = local.project_id
  pool_display_name     = "GitHub Actions"
  provider_id           = "github-actions"
  provider_display_name = "GitHub CoachVisionApi"
  github_repo           = local.github_repo
  github_repo_id        = local.github_repo_id
  github_sub_prefix     = local.github_sub_prefix
  github_environment    = "staging"
  deployer_description  = "Deploys vision-api and vision-worker (staging) from GitHub Actions"
  runtime_sa_name       = module.api.runtime_sa_name
}

# The module covers one runtime identity; the deployer attaches the worker's too.
# The API has no key of its own: it signs upload and playback URLs through the
# IAM API as itself, which takes this role on its own identity (V3b). It gains
# nothing else by it: whoever acts as this identity already has its access.
resource "google_service_account_iam_member" "api_signs_as_itself" {
  service_account_id = module.api.runtime_sa_name
  role               = "roles/iam.serviceAccountTokenCreator"
  member             = "serviceAccount:${module.api.runtime_sa_email}"
}

resource "google_service_account_iam_member" "deployer_acts_as_worker" {
  service_account_id = module.worker.runtime_sa_name
  role               = "roles/iam.serviceAccountUser"
  member             = module.github_ci.deployer_member
}

# --- Monitoring -------------------------------------------------------------

variable "alert_email" {
  description = "Address alerts go to. Kept out of the repo; set TF_VAR_alert_email."
  type        = string
  sensitive   = true
}

module "monitoring" {
  source = "${local.modules}/monitoring${local.ref}"

  project_id           = local.project_id
  channel_display_name = "Vision staging"
  alert_email          = var.alert_email

  uptime = {
    display_name = "Vision staging API up"
    host         = trimprefix(module.api.uri, "https://")
    # Keep /health off the database, or a check every 5 minutes stops Neon's
    # Free plan from scaling to zero (as in LiftBig staging).
    path               = "/health"
    alert_display_name = "Vision staging API uptime failure"
    notify             = true
  }
}

# --- Media storage and the upload job queue (V3a) ---------------------------

# Who may read and write the media buckets for testing, besides the worker.
# The buckets' policy is authoritative (ADR 0030), so access given by hand is
# removed by the next apply; a tester is named here instead. Production has
# its own list, fed from a separate secret.
variable "media_test_members" {
  description = "People, each as user:<address>, separated by commas or new lines, given read and write on the three media buckets for testing. Nothing else is accepted. Kept out of the repo; set TF_VAR_media_test_members (CI: the repository secret MEDIA_TEST_MEMBERS). Empty: nobody."
  type        = string
  default     = ""
  sensitive   = true
}

module "pipeline" {
  source = "../../modules/pipeline"

  project_id              = local.project_id
  region                  = local.region
  api_uri                 = module.api.uri
  worker_uri              = module.worker.uri
  worker_service_name     = "vision-worker"
  worker_runtime_sa_email = module.worker.runtime_sa_email
  api_runtime_sa_email    = module.api.runtime_sa_email
  channel_display_name    = "Vision staging"
  environment             = "staging"
  test_members            = compact([for member in split(",", replace(var.media_test_members, "\n", ",")) : trimspace(member)])
  # assumption: Ivan to confirm
  bucket_growth_alert_bytes = 5 * 1024 * 1024 * 1024 # 5 GiB

  # module.worker: module `service` at infra-modules-v3 has no name output,
  # so nothing else orders the worker's existence before the invoker grant.
  depends_on = [google_project_service.this, module.monitoring, module.worker]
}
