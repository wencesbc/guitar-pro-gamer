#!/usr/bin/env bash
# Finalize Godot's cross-export on a Mac. Test the exact ZIP that users receive.
set -euo pipefail
archive=${1:?Expected a universal macOS ZIP}
app="Guitar Pro Gamer.app"
exe="$app/Contents/MacOS/Guitar Pro Gamer"
mkdir staging verified
ditto -x -k "$archive" staging
(
  cd staging
  lipo "$exe" -verify_arch arm64 x86_64
  if ! codesign --verify --deep --strict --verbose=2 "$app"; then
    echo "The cross-export requires native signing."
  fi

  # Match the JIT, plugin and audio-input settings in export_presets.cfg.
  plist=../entitlements.plist
  plutil -create xml1 "$plist"
  for key in cs.allow-jit cs.allow-unsigned-executable-memory cs.disable-library-validation device.audio-input; do
    /usr/libexec/PlistBuddy -c "Add :com.apple.security.$key bool true" "$plist"
  done
  for lib in "$app"/Contents/Resources/data_GuitarProGamer_macos_*/*.dylib; do
    codesign --force --sign - --timestamp=none "$lib"
  done
  codesign --force --sign - --timestamp=none --entitlements "$plist" "$app"
  zip -qry "../signed.zip" "$app" licenses README.md README.es.md
)
mv signed.zip "$archive"
ditto -x -k "$archive" verified
cd verified
codesign --verify --deep --strict --all-architectures --verbose=2 "$app"
codesign --display --entitlements - "$app"
GPG_TEST=1 "./$exe" --headless -- --coreaudio-test 2>&1 | tee coreaudio.log
grep -Fq 'supported=True' coreaudio.log
grep -Fq '[coreaudio] ALL OK' coreaudio.log
