#!/bin/sh
# Usage: cosign-verify.sh IMAGE [COSIGN VERIFY FLAGS...]
#
# Runs `cosign verify IMAGE FLAGS...`, retrying for about a minute. Docker Hub
# lists a new signature a little after cosign pushes it (v0.16.0: the verify
# right after the first signature of each image found none). Used by the signing
# steps of .github/workflows/images.yml.
set -eu
for try in 1 2 3 4 5 6; do
    if cosign verify "$@" > /dev/null; then exit 0; fi
    echo "The signature of $1 is not listed yet (try $try of 6); waiting 10 s."
    sleep 10
done
cosign verify "$@" > /dev/null
