#!/usr/bin/env bash
# Run after linux-gui/build-local.sh. Supply the extracted .NET 10 Linux x64 runtime.
set -euo pipefail
cd "$(dirname "$0")/.."
runtime=${1:?provide a Linux x64 .NET runtime directory}
test -x "$runtime/dotnet"
test -x bin/dis-live
version=${2:-v0.2.0}
dest=dist/DiscWeave-$version-linux-x64.tar.gz
mkdir -p dist
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
mkdir -p "$stage/DiscWeave/bin/app"
app="$stage/DiscWeave"
git archive HEAD -- ':!.github' ':!docs/images' ':!docs/examples' ':!src/DiscImageStudio.App' ':!packaging' | tar -x -C "$app"
git archive HEAD -- 'docs/examples/*/*.calibration.json' | tar -x -C "$app"
cp -a "$runtime" "$app/bin/runtime"
cp src/DiscImageStudio.Cli/bin/Release/net10.0/*.{dll,json} "$app/bin/app/"
cp bin/dis-live "$app/bin/"
install -m755 tools/discweave-cli.sh "$app/bin/disc-image-studio"
"$app/bin/disc-image-studio" dvd-presets "$app/examples/dis-presets.json" >/dev/null
tar -C "$stage" --owner=0 --group=0 -czf "$dest" DiscWeave
(cd dist && sha256sum "${dest##*/}" > SHA256SUMS)
