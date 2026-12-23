#!/usr/bin/env bash
# Cross-publish on Linux so that the DVD engine also embeds its Linux readers.
set -euo pipefail
cd "$(dirname "$0")/.."
version=${1:-v0.2.0}
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
app="$stage/DiscWeave"
mkdir -p "$app/ui" dist
dotnet publish windows/DiscWeave.csproj -c Release -r win-x64 --self-contained true \
    -o "$app" -m:1 -p:DebugType=none "${@:2}"
cp linux-gui/{app.js,index.html,presets.json,style.css} "$app/ui/"
cp -r examples notices LICENSE LICENSE-NOTICE.md THIRD-PARTY-NOTICES.txt README*.md src/DiscImageStudio.Dvd/restore.py "$app/"
sdk="${NUGET_PACKAGES:-$HOME/.nuget/packages}/microsoft.web.webview2/1.0.3405.78"
mkdir "$app/notices/WebView2"
cp "$sdk"/{LICENSE,NOTICE}.txt "$app/notices/WebView2/"
root=$(dirname "$(readlink -f "$(command -v dotnet)")")
cp "$root"/{LICENSE.txt,ThirdPartyNotices.txt} "$app/notices/"
py="$stage/python.zip"
if [[ -n ${PYTHON_EMBED_ZIP:-} ]]; then
    cp "$PYTHON_EMBED_ZIP" "$py"
else
    curl --retry 3 -fsSL https://www.python.org/ftp/python/3.13.9/python-3.13.9-embed-amd64.zip -o "$py"
fi
echo "91d828c2da3a029b41699e918674a0cb379c02cf20dab9c501306885f837402a  $py" | sha256sum -c -
unzip -q "$py" -d "$app/python"
for f in DiscWeave.exe WebView2Loader.dll python/python.exe examples/moon-cranes.png; do test -s "$app/$f"; done
(cd "$stage" && zip -qr app.zip DiscWeave)
mv "$stage/app.zip" "dist/DiscWeave-$version-windows-x64.zip"
