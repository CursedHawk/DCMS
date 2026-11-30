#!/bin/sh
# Container SBOM (OS and app packages of an image already in the local docker) -> Dependency-Track
# project <project>/<service>, under the source project the sbom job uploads.
#   sbom-image.sh <service>
# Never fails: a missing syft or a failed upload only prints a warning.
SERVICE="${1:?service}"
IMAGE="$CI_REGISTRY_IMAGE/$SERVICE:$CI_COMMIT_SHORT_SHA"
[ -n "$DTRACK_API_KEY" ] && command -v syft >/dev/null 2>&1 || exit 0
syft --from docker "$IMAGE" -q -o "cyclonedx-json@1.6=sbom-$SERVICE.json" \
  && curl -fsS -o /dev/null -X POST "$DTRACK_API_URL/api/v1/bom" -H "X-Api-Key: $DTRACK_API_KEY" \
       -F autoCreate=true \
       --form-string "projectName=$CI_PROJECT_NAME/$SERVICE" \
       --form-string "projectVersion=$CI_COMMIT_REF_NAME" \
       --form-string "parentName=$CI_PROJECT_NAME" \
       --form-string "parentVersion=$CI_COMMIT_REF_NAME" \
       -F "bom=@sbom-$SERVICE.json" \
  && echo "container SBOM for $SERVICE uploaded" \
  || echo "WARNING: container SBOM for $SERVICE not uploaded to Dependency-Track"
exit 0
