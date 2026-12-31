#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUILDKIT_DIR="${STATIONEERS_BUILDKIT_DIR:-$SCRIPT_DIR/../stationeers-buildkit}"
exec "$BUILDKIT_DIR/build.sh" --mod-dir "$SCRIPT_DIR" "$@"
