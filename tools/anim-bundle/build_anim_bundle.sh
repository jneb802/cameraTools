#!/bin/bash
# Build Mixamo (or other humanoid) FBX animations into an asset bundle for `ct_anim load`.
# Usage: build_anim_bundle.sh <bundle name> <output folder> <file.fbx>...
# Makes a throwaway Unity project in a temporary folder, runs Unity in batch mode (no window) and deletes the
# project afterwards. Each clip is named after its FBX file (spaces become underscores, lower case). clips.json in this
# folder can cut a file into several clips, trim a clip, or make it play once (see BuildAnimBundle.cs).
# Copy <output folder>/<bundle name> to BepInEx/config/cameraTools/animations/ in the game profile, with fits.json
# from this folder (how each clip touches a seat or a wall: ct_anim fit).
set -euo pipefail
if [ $# -lt 3 ]; then echo "Usage: $0 <bundle name> <output folder> <file.fbx>..." >&2; exit 2; fi
bundle="$1"; output="$(mkdir -p "$2" && cd "$2" && pwd)"; shift 2
unity="${UNITY_EDITOR:-/Applications/Unity/Hub/Editor/6000.0.46f1/Unity.app/Contents/MacOS/Unity}"
here="$(cd "$(dirname "$0")" && pwd)"
project="$(mktemp -d)/anim-bundle"
mkdir -p "$project/Assets/Source" "$project/Assets/Editor"
cp "$here/BuildAnimBundle.cs" "$project/Assets/Editor/"
cp "$here/clips.json" "$project/Assets/"
for fbx in "$@"; do
  name="$(basename "$fbx" .fbx | tr '[:upper:] ' '[:lower:]_')"
  cp "$fbx" "$project/Assets/Source/$name.fbx"
done
log="$output/$bundle-unity.log"
"$unity" -batchmode -nographics -projectPath "$project" -buildTarget Win64 -executeMethod BuildAnimBundle.Build \
  -bundleName "$bundle" -bundleOutput "$output" -quit -logFile "$log" || { echo "Unity failed; see $log" >&2; exit 1; }
grep "^BuildAnimBundle " "$log" || true
rm -rf "$(dirname "$project")"
