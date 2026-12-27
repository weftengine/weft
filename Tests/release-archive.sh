#!/usr/bin/env bash
# ./build.sh test-dist: tests the archive that ./build.sh dist made, the way someone who downloads it has it: unpacked in a folder with a space in its name, with no .NET to be found, and outside the checkout
# (whose own runtime would hide that the one of the archive is not found). CI runs it on every platform.
set -euo pipefail
cd "$(dirname "$0")/.."

temporary=$(mktemp -d)
trap 'cd / && rm -rf "$temporary"' EXIT
out="$temporary/a folder"
mkdir "$out"
case "$(uname -s)" in
  Linux)  rid=linux-x64 ;;
  Darwin) rid=osx-$(uname -m | sed s/x86_64/x64/) ;;
  *)      rid=win-x64 ;;
esac
fail() { echo "FAILED: $1" >&2; exit 1; }

name=weft-$(./build.sh version | tr -d '\r')-$rid
if [ $rid = win-x64 ]; then
  powershell -NoProfile -Command "Expand-Archive -LiteralPath 'Bin/dist/$name.zip' -DestinationPath '$(cygpath -w "$out")'"
else
  tar -xzf "Bin/dist/$name.tar.gz" -C "$out"
fi
release="$out/$name"
cp -r Tests/Fixtures/ShippedGame "$out/game"
cd "$out"

# No .NET: neither the host's own places nor the PATH.
export DOTNET_ROOT="$out/no-dotnet" DOTNET_ROOT_X64="$out/no-dotnet" DOTNET_ROOT_ARM64="$out/no-dotnet" DOTNET_MULTILEVEL_LOOKUP=0
[ $rid = win-x64 ] || export PATH=/usr/bin:/bin

echo "=== The editor starts"
"$release/editor/Weft.Editor" --version | tee version.txt
grep -q "^Weft Editor .* $rid CoreCLR" version.txt || fail "the editor does not say what it is"

echo "=== The runtime runs a game"
"$release/runtime/Weft.Runtime" --game game --user user --headless --frames 60
[ -s user/ran.txt ] || fail "the game did not run"

# What the editor does for a client of Play as server, and for an export: the runtime for it is found without being told.
echo "=== The runtime beside the editor runs a game, and exports it with the one of the release"
"$release/editor/Weft.Runtime" --game game --user user-client --headless --frames 60
[ -s user-client/ran.txt ] || fail "the game did not run beside the editor"
"$release/editor/Weft.Runtime" --export game export --target $rid --cooked
[ -n "$(find export -name game.wpak)" ] || fail "nothing was exported"

for file in LICENSE README.txt licenses/THIRD_PARTY_NOTICES.md licenses/openal-soft/COPYING licenses/dotnet/LICENSE.TXT \
  licenses/weft/NOTICE licenses/slang/LICENSE licenses/icons/lucide-LICENSE.txt runtime/licenses/dotnet/LICENSE.TXT; do
  [ -s "$release/$file" ] || fail "the archive has no $file"
done
echo "$name is fine."
