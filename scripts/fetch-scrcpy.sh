#!/usr/bin/env bash
# Downloads the official scrcpy Windows build that the program embeds and
# verifies its checksum. Usage: scripts/fetch-scrcpy.sh [destination]
set -euo pipefail

VERSION="5.0.1"
SHA256="b12a2c4ee8be317422451fc7dcf8ee20a71b5ea7ef9ad73ddd825a25316227a5"
URL="https://github.com/Genymobile/scrcpy/releases/download/v${VERSION}/scrcpy-win64-v${VERSION}.zip"
DEST="${1:-$(dirname "$0")/../scrcpy.zip}"

check() { echo "${SHA256}  $1" | sha256sum --check --status; }

if [[ -f "$DEST" ]] && check "$DEST"; then
  echo "scrcpy ${VERSION} already present: $DEST"
  exit 0
fi

tmp="$(mktemp)"
trap 'rm -f "$tmp"' EXIT
curl --fail --silent --show-error --location --retry 3 --output "$tmp" "$URL"
if ! check "$tmp"; then
  echo "checksum mismatch for $URL" >&2
  exit 1
fi
mv "$tmp" "$DEST"
trap - EXIT
echo "downloaded scrcpy ${VERSION} to $DEST"
