#!/bin/sh
# Container SBOM (OS and app packages of an image already in the local docker) -> Dependency-Track
# project <project>/<service>, under the source project the sbom job uploads.
#   sbom-image.sh <service>
# Never fails: a missing syft or a failed upload only prints a warning.
#
# Distro packages (deb/apk/rpm) lose their CPE before the upload: Dependency-Track matches a CPE
# against NVD's upstream version ranges, which know nothing of Ubuntu's backported fixes (every
# image showed ~45 openssl CVEs already fixed). Their purls still go to OSV's distro data and
# Trivy, which do. Without jq the SBOM goes up unstripped.
SERVICE="${1:?service}"
IMAGE="$CI_REGISTRY_IMAGE/$SERVICE:$CI_COMMIT_SHORT_SHA"
[ -n "$DTRACK_API_KEY" ] && command -v syft >/dev/null 2>&1 || exit 0
syft --from docker "$IMAGE" -q -o "cyclonedx-json@1.6=sbom-$SERVICE.json" \
  && { ! command -v jq >/dev/null 2>&1 \
       || { jq '(.components[]? | select((.purl // "") | test("^pkg:(deb|apk|rpm)/"))) |= del(.cpe)' \
              "sbom-$SERVICE.json" > "sbom-$SERVICE.tmp" && mv "sbom-$SERVICE.tmp" "sbom-$SERVICE.json"; }; } \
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
