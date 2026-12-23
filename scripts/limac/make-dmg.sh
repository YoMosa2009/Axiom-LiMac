#!/bin/sh
# Makes the Mac disk image out of a finished package. Runs on a Mac only: make-dmg.sh Axiom-v1.18.0.8-osx-arm64.tar.gz OUTDIR
# The image shows Axiom beside the Applications folder, to drag it there. The app inside is the package's, unchanged.
set -e
NAME=$(basename "$1" .tar.gz); IMAGE=$2/Axiom-Setup-${NAME#Axiom-}.dmg
WORK=$(mktemp -d); trap 'rm -rf "$WORK"' EXIT
mkdir "$WORK/disk"; tar xzf "$1" -C "$WORK/disk"; ln -s /Applications "$WORK/disk/Applications"
codesign --verify --deep --strict "$WORK/disk/Axiom.app"
rm -f "$IMAGE"; hdiutil create -quiet -volname Axiom -srcfolder "$WORK/disk" -fs HFS+ -format ULMO "$IMAGE"
hdiutil verify -quiet "$IMAGE"
echo "$(basename "$IMAGE")  $(($(stat -f %z "$IMAGE") / 1000000)) MB  sha256 $(shasum -a 256 "$IMAGE" | cut -d' ' -f1)"
