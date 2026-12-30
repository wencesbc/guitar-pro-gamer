#!/usr/bin/env bash
# Build in a clean copy so version stamping and imports never change the checkout.
set -euo pipefail
tag=${1:?Usage: ci/desktop.sh vX.Y.Z}
[[ $tag =~ ^v[0-9]+\.[0-9]+\.[0-9]+$ ]]
version=${tag#v}
root=$(git rev-parse --show-toplevel)
cd "$root"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cache=${GODOT_CACHE:-$work}
out="$root/bin/releases/$tag"
mkdir -p "$cache" "$work/project" "$work/packages"
git archive HEAD | tar -x -C "$work/project"
cd "$work/project"
sed -i "s|^config/version=.*|config/version=\"$version\"|" project.godot
sed -i "s|<Version>.*</Version>|<Version>$version</Version>|" GuitarProGamer.csproj
grep -Fx "config/version=\"$version\"" project.godot
grep -F "<Version>$version</Version>" GuitarProGamer.csproj

fetch() {
    local url="https://github.com/godotengine/godot-builds/releases/download/4.7.2-stable/Godot_v4.7.2-stable_mono_$1"
    if [[ ! -f $cache/$2 ]]; then
        curl --fail --location --retry 3 --silent --show-error "$url" -o "$cache/$2.part"
        mv "$cache/$2.part" "$cache/$2"
    fi
    echo "$3  $cache/$2" | sha256sum --check
}
fetch linux_x86_64.zip editor.zip 129f82db7bafd54ae14bb5bb284041c73860e8c7a009a3a026ca5e946cbff247
unzip -q "$cache/editor.zip" -d "$work"
godot="$work/Godot_v4.7.2-stable_mono_linux_x86_64/Godot_v4.7.2-stable_mono_linux.x86_64"
export XDG_DATA_HOME="$work/data"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
dotnet build
"$godot" --headless --path . --import

check() {
    local marker=$1
    shift
    XDG_DATA_HOME=$(mktemp -d "$work/test.XXXXXXXX") GPG_TEST=1 timeout 120 "$@" 2>&1 | tee "$work/test.log"
    grep -Fq "$marker" "$work/test.log" || { echo "Missing test result: $marker" >&2; exit 1; }
}
editor=("$godot" --headless --path .)
check 'ALL OK' "${editor[@]}" res://scenes/SelfTest.tscn
check '[library] OK search and play a bundled song' "${editor[@]}" -- --library-test
check '[free] OK' "${editor[@]}" --max-fps 100 -- --free-test
check '[practice] OK practice the suggested range' "${editor[@]}" -- --practice-test
check '[timing] OK offsets' "${editor[@]}" --max-fps 100 -- --timing-test
check '[repeat] OK mode 2' "${editor[@]}" --max-fps 100 -- --repeat-test
check '[converter] OK background import' "${editor[@]}" --max-fps 120 -- --converter-test

fetch export_templates.tpz templates.tpz 92f8681e349ef1f90891b792da95e3b2b0bd1ed610b78018c58feb2d87e15a9d
templates="$XDG_DATA_HOME/godot/export_templates/4.7.2.stable.mono"
unzip -qj "$cache/templates.tpz" templates/linux_release.x86_64 templates/windows_release_x86_64.exe templates/macos.zip templates/version.txt -d "$templates"

base="GuitarProGamer-$tag"
linux="$base-linux-x64"
windows="$base-windows-x64"
mac="$base-macOS-universal.zip"
mkdir "$work/$linux" "$work/$windows"
"${editor[@]}" --export-release Linux "$work/$linux/GuitarProGamer.x86_64"
"${editor[@]}" --export-release 'Windows Desktop' "$work/$windows/GuitarProGamer.exe"
"${editor[@]}" --export-release macOS "$work/packages/$mac"

# Check the actual exported game, including the bundled songs and .NET runtime.
(cd "$work/$linux" && check '[library] OK search and play a bundled song' ./GuitarProGamer.x86_64 --headless -- --library-test)
test -s "$work/$linux/data_GuitarProGamer_linuxbsd_x86_64/libownvst3.so"
test -s "$work/$windows/GuitarProGamer.exe"
test -s "$work/$windows/GuitarProGamer.pck"
test -s "$work/$windows/data_GuitarProGamer_windows_x86_64/ownvst3.dll"
unzip -Z1 "$work/packages/$mac" > "$work/mac-files"
for arch in arm64 x86_64; do
    grep -Fx "Guitar Pro Gamer.app/Contents/Resources/data_GuitarProGamer_macos_$arch/libownvst3.dylib" "$work/mac-files"
done
grep -Fx 'Guitar Pro Gamer.app/Contents/_CodeSignature/CodeResources' "$work/mac-files"

nuget=${NUGET_PACKAGES:-$HOME/.nuget/packages}
runtime=$(find "$nuget/microsoft.netcore.app.runtime.linux-x64" -maxdepth 1 -name '10.0.*' | sort -V | tail -1)
cp -r ci/licenses "$work/licenses"
cp "$runtime/LICENSE.TXT" "$work/licenses/DotNet.txt"
cp "$runtime/THIRD-PARTY-NOTICES.TXT" "$work/licenses/DotNet-third-party.txt"
cp "$nuget/nvorbis/0.10.5/LICENSE" "$work/licenses/NVorbis.txt"
cp "$nuget/ownaudiovst/2.2.1/THIRD_PARTY_NOTICES.md" "$work/licenses/THIRD_PARTY_NOTICES.md"
cp art/OFL.txt "$work/licenses/FiraSans-OFL.txt"
cp README.md README.es.md "$work/"
cd "$work"
for folder in "$linux" "$windows"; do
    cp -r README.md README.es.md licenses "$folder/"
done
tar -czf "packages/$linux.tar.gz" "$linux"
zip -qr "packages/$windows.zip" "$windows"
zip -qr "packages/$mac" README.md README.es.md licenses
cd packages
unzip -tq "$mac"
unzip -tq "$windows.zip"
tar -tzf "$linux.tar.gz" >/dev/null
sha256sum "$linux.tar.gz" "$windows.zip" "$mac" > SHA256SUMS.txt
mkdir -p "$out"
cp ./* "$out/"
echo "Built $out"
