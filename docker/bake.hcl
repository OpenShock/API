# Builds all three images together, so what they share (above all `Common`) is only built once.
# CI sets the variables; `docker buildx bake -f docker/bake.hcl` builds them locally.

variable "GIT_COMMIT_SHA" { default = "unknown" }
variable "PLATFORM" { default = "" }
variable "IMAGE_PREFIX" { default = "ghcr.io/openshock" }
variable "PUSH" { default = "false" }
# Reads and writes the GitHub Actions cache.
variable "GHA_CACHE" { default = "false" }

group "default" {
  targets = ["api", "live-control-gateway", "cron"]
}

# Filled in by docker/metadata-action in CI.
target "docker-metadata-action" {}

target "image" {
  name = image.name
  matrix = {
    image = [
      { name = "api", dockerfile = "docker/API.Dockerfile" },
      { name = "live-control-gateway", dockerfile = "docker/LiveControlGateway.Dockerfile" },
      { name = "cron", dockerfile = "docker/Cron.Dockerfile" },
    ]
  }
  inherits   = ["docker-metadata-action"]
  context    = "."
  dockerfile = image.dockerfile
  platforms  = PLATFORM != "" ? [PLATFORM] : []
  args       = { GIT_COMMIT_SHA = GIT_COMMIT_SHA }
  # Pushed without a tag, those go on the merged manifest.
  output     = ["type=image,name=${IMAGE_PREFIX}/${image.name},push-by-digest=true,name-canonical=true,push=${PUSH}"]
  cache-from = GHA_CACHE == "true" ? ["type=gha,scope=${image.name}-${PLATFORM}"] : []
  cache-to   = GHA_CACHE == "true" ? ["type=gha,mode=max,scope=${image.name}-${PLATFORM}"] : []
}
