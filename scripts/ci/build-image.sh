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
