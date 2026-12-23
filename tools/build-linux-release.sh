#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
linux-gui/build-local.sh
root=$(dirname "$(readlink -f "$(command -v dotnet)")")
v=$(dotnet --list-runtimes | awk '$1=="Microsoft.NETCore.App" && $2 ~ /^10\./ {print $2}' | sort -V | tail -1)
test -n "$v"
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
mkdir -p "$tmp"/{host/fxr,shared/Microsoft.NETCore.App}
cp "$root"/{dotnet,LICENSE.txt,ThirdPartyNotices.txt} "$tmp/"
cp -r "$root/host/fxr/$v" "$tmp/host/fxr/"
cp -r "$root/shared/Microsoft.NETCore.App/$v" "$tmp/shared/Microsoft.NETCore.App/"
tools/package-discweave.sh "$tmp" "$1"
