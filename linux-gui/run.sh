#!/usr/bin/env bash
set -euo pipefail
here="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd -- "$here/.." && pwd)"
if [[ ! -x "$root/bin/disc-image-studio" ]]; then
    if ! command -v dotnet >/dev/null; then
        echo "缺少 .NET 10 SDK，请安装后重试，或使用已打包的版本。" >&2
        exit 1
    fi
    project="$root/src/DiscImageStudio.Cli"
    dll="$project/bin/Release/net10.0/disc-image-studio.dll"
    if [[ ! -f "$dll" ]]; then
        args=()
        if [[ -f "$project/obj/project.assets.json" ]]; then args+=(--no-restore); fi
        (cd "$root" && dotnet build "$project/DiscImageStudio.Cli.csproj" -c Release -m:1 "${args[@]}")
    fi
fi
exec /usr/bin/python3 -I "$here/studio.py" "$@"
