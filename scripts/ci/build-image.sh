#!/bin/sh
# Builds one service image and pushes it as :<short-sha> and :dev.
#   build-image.sh <service> <dockerfile> [extra docker build args...]
# No `docker pull :dev` first: --cache-from fetches only the layers the build reuses.
set -e
SERVICE="${1:?service}"; DOCKERFILE="${2:?dockerfile}"; shift 2
IMAGE="$CI_REGISTRY_IMAGE/$SERVICE"
docker build \
  --file "$DOCKERFILE" \
  --cache-from "$IMAGE:dev" \
  --build-arg BUILDKIT_INLINE_CACHE=1 \
  --build-arg DCMS_VERSION="$CI_COMMIT_SHORT_SHA" \
  --tag "$IMAGE:$CI_COMMIT_SHORT_SHA" \
  "$@" .
docker push "$IMAGE:$CI_COMMIT_SHORT_SHA"
docker tag "$IMAGE:$CI_COMMIT_SHORT_SHA" "$IMAGE:dev"
docker push "$IMAGE:dev"

# Container SBOM (OS and app packages in the image) -> Dependency-Track project
# <project>/<service>, under the source project the sbom job uploads. Never fails the build.
if [ -n "$DTRACK_API_KEY" ] && command -v syft >/dev/null 2>&1; then
  syft --from docker "$IMAGE:$CI_COMMIT_SHORT_SHA" -q -o "cyclonedx-json@1.6=sbom-$SERVICE.json" \
    && curl -fsS -X POST "$DTRACK_API_URL/api/v1/bom" -H "X-Api-Key: $DTRACK_API_KEY" \
         -F autoCreate=true \
         --form-string "projectName=$CI_PROJECT_NAME/$SERVICE" \
         --form-string "projectVersion=$CI_COMMIT_REF_NAME" \
         --form-string "parentName=$CI_PROJECT_NAME" \
         --form-string "parentVersion=$CI_COMMIT_REF_NAME" \
         -F "bom=@sbom-$SERVICE.json" \
    || echo "WARNING: container SBOM for $SERVICE not uploaded to Dependency-Track"
fi
