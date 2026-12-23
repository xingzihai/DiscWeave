#!/bin/bash
set -eu
root="$(cd -- "$(dirname -- "$0")" && pwd)"
export DOTNET_ROOT="$root/runtime"
exec "$DOTNET_ROOT/dotnet" "$root/app/disc-image-studio.dll" "$@"
