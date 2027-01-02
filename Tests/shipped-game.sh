#!/usr/bin/env bash
# ./build.sh test-shipped [--render [device]]: tests what a game ships with, the runtime published by ./build.sh aot (Bin/publish/runtime): the engine's Luau tests in it, and the fixture game (Tests/Fixtures/ShippedGame)
# run from its folder and exported for this platform. CI runs it on every platform, and it is the same by hand. --render also draws the game offscreen, from a pack, exported, and without the shader compiler;
# the device is part of a GPU's name (CI on Linux: llvmpipe). On a Mac the game is drawn when the GPU meets the Metal baseline. Everything it writes is in Bin/shipped.
# Works in the bash 3.2 of macOS too, where an empty "$@" or array is an unset variable.
set -euo pipefail
cd "$(dirname "$0")/.."

render=0
gpu=()
if [ "${1-}" = --render ]; then
  render=1
  # A shipped runtime leaves the validation layer off, so the frames drawn here ask for it. WEFT_VULKAN_VALIDATION=0 does without, on a machine that has no layer.
  export WEFT_VULKAN_VALIDATION="${WEFT_VULKAN_VALIDATION:-1}"
  [ $# -gt 1 ] && gpu=(--gpu "$2")
elif [ $# -gt 0 ]; then
  echo "Usage: ./build.sh test-shipped [--render [device]]" >&2
  exit 2
fi

runtime="$PWD/Bin/publish/runtime/Weft.Runtime"
fixture=Tests/Fixtures/ShippedGame
out="$PWD/Bin/shipped"
case "$(uname -s)" in
  Linux)  rid=linux-x64; root="$out/export"; exe="$root/FixtureGame"; data="$root" ;;
  Darwin) rid=osx-$(uname -m | sed s/x86_64/x64/); app="$out/export/Fixture Game.app"; exe="$app/Contents/MacOS/FixtureGame"; data="$app/Contents/Resources" ;;
  *)      rid=win-x64; root="$out/export"; exe="$root/FixtureGame.exe"; data="$root" ;;
esac

step="start"
begin() { step="$1"; echo "=== $1"; }
fail() { echo "FAILED: $step: $1" >&2; exit 1; }
trap 'echo "FAILED: $step (line $LINENO)" >&2' ERR
# The marks the fixture game leaves in its user folder, one per thing that has to work: its script, a scene, a prefab, a def, a clip that three characters share, what one of them holds and how far the clip moved it, one that reaches for a place, and a RmlUi document.
# socket.txt is there when the game was imported: a model has its import settings, and so the sockets of its skeleton, from then on. swung.txt too: the springs of a skeleton come with it.
marks() {
  local user="$1" file
  shift
  for file in ran.txt scene.txt prefab.txt def.txt animation.txt held.txt moved.txt reached.txt document.txt ${1+"$@"}; do
    [ -s "$user/$file" ] || fail "the game did not leave $file in $user"
  done
}
drawn() { [ -s "$1" ] || fail "no screenshot $1"; }

[ -x "$runtime" ] || [ -x "$runtime.exe" ] || fail "no published runtime: run ./build.sh aot"
rm -rf "$out"
mkdir -p "$out"
before=$(git status --porcelain "$fixture")

# It ends with the version of the Vulkan loader, which a Mac does not have.
if [ "$rid" = "${rid#osx}" ]; then
  begin "Every native library and the reflected ECS under NativeAOT"
  "$runtime" --smoke
fi

begin "With no game next to it the runtime says so and exits with 1"
status=0
"$runtime" || status=$?
[ $status = 1 ] || fail "it exited with $status"

begin "The engine's Luau tests in the native runtime"
"$runtime" --luau-test Tests/Luau

begin "The fixture game from its folder"
"$runtime" --game "$fixture" --user "$out/user" --headless --frames 60
marks "$out/user" moddata/patcher/ran.txt

if [ "$rid" != "${rid#osx}" ]; then
  "$runtime" --gpu-info > "$out/gpu-info.txt" || true
  if grep -Eq '^metal: .* ok$' "$out/gpu-info.txt"; then render=1; else echo "No GPU that meets the Metal baseline: nothing is drawn."; fi
fi

# The game is imported and packed in a copy: importing writes imported/ into the folder, and the fixture stays as it is in the repository.
begin "The fixture game from a cooked pack"
cp -r "$fixture" "$out/imported"
"$runtime" --import "$out/imported"
"$runtime" --pack "$out/imported" "$out/packed/data/game.wpak" --cooked
if [ $render = 1 ]; then
  "$runtime" --game "$out/packed" --user "$out/user-packed" --headless ${gpu[@]+"${gpu[@]}"} --size 640x360 --frames 10 --screenshot "$out/packed.png"
  drawn "$out/packed.png"
else
  "$runtime" --game "$out/packed" --user "$out/user-packed" --headless --frames 60
fi
marks "$out/user-packed" socket.txt swung.txt

# WEFT_PACK_KEY is a fixed test key, set for this one command. It is PUBLIC and worthless: it is made up, protects nothing, and an exported game carries its key anyway. Never ship a game with it; a real game's key is a
# secret of the release process. See Docs/manual/export/index.md.
begin "The fixture game exported for $rid, cooked and encrypted"
WEFT_PACK_KEY=000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f "$runtime" --export "$fixture" "$out/export" --target "$rid" --cooked
find "$out/export" -type f | sort
[ -x "$exe" ] || fail "no program $exe"
[ -s "$data/data/game.wpak" ] || fail "no pack $data/data/game.wpak"
[ "$(head -c 4 "$data/data/game.wpak" | od -An -tx1 | tr -d ' \n')" != 5750414b ] || fail "the pack is not encrypted: it starts with WPAK"
leftover=$(find "$out/export" \( -iname '*slang*' -o -name '*.pdb' -o -name '*.dbg' -o -name '*.lib' -o -name '*.exp' -o -name '*.dSYM' -o -name steam_appid.txt \) ! -path '*/Shaders/imported/*')
[ -z "$leftover" ] || fail "files that a player has no use for: $leftover"
for file in THIRD_PARTY_NOTICES.md weft/LICENSE weft/NOTICE openal-soft/COPYING freetype/docs/FTL.TXT dotnet/LICENSE.TXT quickjs/LICENSE lexbor/LICENSE lexbor/NOTICE; do
  [ -s "$data/licenses/$file" ] || fail "the game has no licenses/$file"
done
[ "$(git status --porcelain "$fixture")" = "$before" ] || fail "the export changed $fixture"

case "$rid" in
  win-*)
    name=$(powershell -NoProfile -Command "(Get-Item '$(cygpath -w "$exe")').VersionInfo.ProductName" | tr -d '\r')
    [ "$name" = "Fixture Game" ] || fail "the program's ProductName is '$name'"
    ;;
  osx-*)
    # The linker signs an arm64 program ad hoc (the export repairs that signature after it writes the key) and does not sign an x86_64 one: only a signed program has anything to verify.
    cp "$exe" "$out/program"
    if codesign -d "$out/program" > /dev/null 2>&1; then
      codesign --verify --strict --verbose=4 "$out/program"
      codesign -dvvv "$out/program"
    elif [ "$rid" = osx-arm64 ]; then
      fail "an arm64 program must carry a signature"
    fi
    plutil -lint "$app/Contents/Info.plist"
    # What Docs/getting-started/download.md promises, and Native/CMakeLists.txt builds for: a library that needs a newer macOS is found here.
    minimum=$(plutil -extract LSMinimumSystemVersion raw "$app/Contents/Info.plist")
    [ "$minimum" = 15.0 ] || fail "the game needs macOS $minimum, and 15.0 is promised"
    # What a developer does before giving the game to anybody, here with no identity: the whole bundle, in a copy.
    cp -R "$app" "$out/signed.app"
    codesign --force --deep --sign - "$out/signed.app"
    codesign --verify --strict --deep --verbose=4 "$out/signed.app"
    iconutil -c iconset "$data/game.icns" -o "$out/game.iconset"
    [ -n "$(ls "$out/game.iconset")" ] || fail "the icon has no images"
    ;;
esac

# From another folder, with the key out of the environment (it comes out of the program) and a player's mod in the user folder. +connect_lobby is what Steam appends to the command line for an invitation: the game
# ignores it. On Windows the program has no console: the marks are the only thing it leaves.
begin "The exported game"
mkdir -p "$out/user-exported/mods" "$out/elsewhere"
cp -r "$fixture/dev_mods/patcher" "$out/user-exported/mods/"
(cd "$out/elsewhere" && env -u WEFT_PACK_KEY "$exe" --headless --frames 60 --user "$out/user-exported" +connect_lobby 1)
marks "$out/user-exported" moddata/patcher/ran.txt socket.txt swung.txt js.txt

if [ $render = 1 ]; then
  begin "The exported game, drawn"
  # As a player starts it: without the validation layer, which the machine may have.
  (cd "$out/elsewhere" && env -u WEFT_PACK_KEY -u WEFT_VULKAN_VALIDATION "$exe" --headless ${gpu[@]+"${gpu[@]}"} --size 640x360 --frames 10 --screenshot "$out/exported.png" --user "$out/user-exported-drawn") | tee "$out/exported.txt"
  drawn "$out/exported.png"
  if grep -q "validation layer is on" "$out/exported.txt"; then fail "the validation layer is on in a shipped game"; fi
  marks "$out/user-exported-drawn"

  # A shipped game never loads the Slang compiler: the engine's shaders come from their compiled artifacts.
  begin "Drawn by a runtime without the shader compiler and the shader sources"
  cp -r "$(dirname "$runtime")" "$out/no-compiler"
  find "$out/no-compiler" -maxdepth 1 \( -name 'libslang*' -o -name 'slang*' \) ! -name '*.pdb' -delete
  find "$out/no-compiler/Shaders" -maxdepth 1 -name '*.slang' -delete
  [ -z "$(find "$out/no-compiler" -maxdepth 1 -iname '*slang*' ! -name '*.pdb')" ] || fail "a Slang library is still there"
  "$out/no-compiler/Weft.Runtime" --game "$out/packed" --user "$out/user-no-compiler" --headless ${gpu[@]+"${gpu[@]}"} --size 640x360 --frames 10 --screenshot "$out/no-compiler.png"
  drawn "$out/no-compiler.png"
fi

begin "The Luau definitions"
"$runtime" --luau-defs "$out/defs"
[ -s "$out/defs/weft.d.luau" ] || fail "no weft.d.luau"
[ -s "$out/defs/weft-ui.d.ts" ] || fail "no weft-ui.d.ts"

echo "The shipped runtime and the exported game are fine ($([ $render = 1 ] && echo drawn || echo "not drawn: no --render"))."
