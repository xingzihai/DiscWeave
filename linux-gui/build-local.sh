#!/usr/bin/env bash
set -euo pipefail
root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
mkdir -p bin
cc -Wall -Wextra -O2 -s -static -DINITRAMFS -DDIS_PORTABLE \
    experiments/gray-stream/gray-stream.c -o bin/dis-live -lz -lcrypto
dotnet build src/DiscImageStudio.Cli -c Release -m:1 -p:DebugType=none "$@"
if [[ -x bin/disc-image-studio && -d bin/app ]]; then
    cp src/DiscImageStudio.Cli/bin/Release/net10.0/*.{dll,json} bin/app/
fi
