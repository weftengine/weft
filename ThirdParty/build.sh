#!/usr/bin/env bash
# Builds a vendored library that we cannot take ready-made from upstream, for the platform it runs on, and checks the result:
#
#   ThirdParty/build.sh <sdl|openal-soft|gns>        into Bin/vendored/<library>/<rid>/
#
# The workflow "Vendored libraries" (.github/workflows/vendored_libraries.yml) runs it on every platform. On Linux it must run in Valve's Steam Runtime "sniper" SDK (glibc 2.31), so that the library loads on Steam's runtime and on
# any distribution that is not older:
#
#   podman run --rm -v "$PWD:/weft" -w /weft registry.gitlab.steamos.cloud/steamrt/sniper/sdk@sha256:ee829e4437aa6470b1c094ce52b99f4723ac4b32ccd0c8e13e8750a9949d728c ThirdParty/build.sh sdl
#
# To update a library: change its version here (the tag and the commit it must be), build it, copy the files into ThirdParty/<library>/lib/<rid>/ with their checksums in lib/SHA256SUMS, and update ThirdParty/README.md.
set -euo pipefail
cd "$(dirname "$0")/.."

library=${1:-}
case "$(uname -s)" in
  Linux) rid=linux-x64 ;;
  Darwin) rid=osx-universal ;;
  *) rid=win-x64 ;;
esac
root=$PWD
out=$root/Bin/vendored/$library/$rid
work=$root/Bin/vendored-build/$library-$rid

die() { echo "ThirdParty/build.sh: $*" >&2; exit 1; }

# source_of <url> <tag> <commit> <folder>: the sources of a tag, which must still be the commit that was reviewed.
source_of() {
  git -c advice.detachedHead=false clone --quiet --depth 1 --branch "$2" "$1" "$4"
  local commit
  commit=$(git -C "$4" rev-parse HEAD)
  [ "$commit" = "$3" ] || die "$1: the tag $2 is $commit, not $3"
}

vcpkg() { "$work/vcpkg/vcpkg" "$@"; }

# protobuf, Abseil and OpenSSL come from the ports of this release of vcpkg.
get_vcpkg() {
  source_of https://github.com/microsoft/vcpkg.git 2026.10.16 9eec002df1cd109f8f104cd966a763daf9751489 vcpkg
  if [ $rid = win-x64 ]; then (cd vcpkg && cmd //c "bootstrap-vcpkg.bat -disableMetrics"); else ./vcpkg/bootstrap-vcpkg.sh -disableMetrics; fi
}

# check_linux <library>: it needs no newer glibc than the Steam Runtime's, and nothing but the system's libraries (no C++ runtime, nothing that was meant to be linked statically).
check_linux() {
  local glibc others
  glibc=$(objdump -T "$1" | grep -o 'GLIBC_[0-9.]*' | sort -uV | tail -1)
  [ "$(printf '%s\n' "${glibc#GLIBC_}" 2.31 | sort -V | tail -1)" = 2.31 ] || die "$1 needs $glibc, newer than 2.31"
  others=$(objdump -p "$1" | awk '$1 == "NEEDED" {print $2}' | grep -vE '^(libc|libm|libdl|libpthread|librt|ld-linux-x86-64)\.so\.[0-9]+$' || true)
  [ -z "$others" ] || die "$1 links libraries that a player may not have: $others"
  if objdump -T "$1" | grep GLIBCXX; then die "$1 needs a C++ runtime"; fi
  echo "$(basename "$1") needs $glibc"
}

# check_macos <library>: both architectures, and nothing but the system's libraries.
check_macos() {
  local others
  lipo "$1" -verify_arch arm64 x86_64 || die "$1 is not for both arm64 and x86_64"
  others=$(otool -L "$1" | awk '/compatibility version/ {print $1}' | grep -vE '^(/usr/lib/|/System/Library/|@rpath/'"$(basename "$1")"'$)' || true)
  [ -z "$others" ] || die "$1 links libraries that a player may not have: $others"
}

# check_windows <library>: nothing but the system's libraries. The C runtime (ucrtbase.dll, by its api-ms-win-crt names) is one of them since Windows 10; the compiler's and C++'s (vcruntime140.dll, msvcp140.dll) are not.
check_windows() {
  local others imports
  case $1 in *.dll) ;; *) return 0 ;; esac
  imports=$(objdump -p "$1")
  others=$(awk '/DLL Name:/ {print $3}' <<<"$imports" | grep -iE '^(vcruntime|msvcp|concrt|vcomp|ucrtbased|lib)' || true)
  [ -z "$others" ] || die "$1 links libraries that a player may not have: $others"
}

# loads_at_runtime <library> <soname>...: the backends that are loaded when they are there, which a build without their headers leaves out silently.
loads_at_runtime() {
  local names name
  names=$(strings "$1")
  for name in "${@:2}"; do grep -qF "$name" <<<"$names" || die "$1 was built without $name"; done
}

build_sdl() {
  [ $rid = linux-x64 ] || die "SDL is built for Linux only: Windows and macOS use the official binaries (ThirdParty/README.md)"
  source_of https://github.com/libsdl-org/SDL.git release-3.4.18 829a65d769d935c4852f8159e964312c0957260a source
  cmake -S source -B build -G Ninja -DCMAKE_BUILD_TYPE=Release -DSDL_SHARED=ON -DSDL_STATIC=OFF -DSDL_TESTS=OFF -DSDL_EXAMPLES=OFF -DSDL_INSTALL=OFF
  cmake --build build
  cp -L build/libSDL3.so.0 "$out/"
  strip --strip-unneeded "$out/libSDL3.so.0"
  loads_at_runtime "$out/libSDL3.so.0" libwayland-client.so libX11.so libxkbcommon.so libpipewire-0.3.so libpulse.so libasound.so libudev.so
}

build_openal() {
  source_of https://github.com/kcat/openal-soft.git 1.25.2 b2c48f7718ef3fcf67921a8b6534c4914e328970 source
  # A shared library and nothing else, with the HRTF data inside it.
  local flags=(-G Ninja -DCMAKE_BUILD_TYPE=Release -DLIBTYPE=SHARED -DALSOFT_UTILS=OFF -DALSOFT_EXAMPLES=OFF -DALSOFT_TESTS=OFF -DALSOFT_INSTALL=OFF -DALSOFT_INSTALL_CONFIG=OFF
    -DALSOFT_INSTALL_HRTF_DATA=OFF -DALSOFT_INSTALL_AMBDEC_PRESETS=OFF -DALSOFT_EMBED_HRTF_DATA=ON)
  case $rid in
    linux-x64)
      # It is C++20: the SDK's default g++ (10) is too old, its newest is not.
      cmake -S source -B build "${flags[@]}" -DALSOFT_DLOPEN=ON -DCMAKE_C_COMPILER=gcc-14 -DCMAKE_CXX_COMPILER=g++-14 -DCMAKE_SHARED_LINKER_FLAGS="-static-libstdc++ -static-libgcc"
      cmake --build build
      cp -L build/libopenal.so.1 "$out/"
      strip --strip-unneeded "$out/libopenal.so.1"
      loads_at_runtime "$out/libopenal.so.1" libpipewire-0.3.so libpulse.so libasound.so libjack.so ;;
    osx-universal)
      # HAVE_WFUNCTION_EFFECTS=0: the newest Xcode rejects a lambda that CoreAudio calls; leave that warning (and its -Werror) out.
      cmake -S source -B build "${flags[@]}" "-DCMAKE_OSX_ARCHITECTURES=x86_64;arm64" -DCMAKE_OSX_DEPLOYMENT_TARGET=11.0 -DHAVE_WFUNCTION_EFFECTS=0
      cmake --build build
      cp -L build/libopenal.1.dylib "$out/"
      install_name_tool -id @rpath/libopenal.1.dylib "$out/libopenal.1.dylib"
      strip -x "$out/libopenal.1.dylib" ;;
    *) die "OpenAL Soft is not built for Windows: it uses the official binary (ThirdParty/README.md)" ;;
  esac
}

# gns <build folder> <triplet> <cmake arguments>...: IP sockets only (no WebRTC), with protobuf, Abseil and the crypto library linked statically from vcpkg.
gns() {
  local build=$1 triplet=$2
  shift 2
  cmake -S source -B "$build" -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIB=ON -DBUILD_STATIC_LIB=OFF -DBUILD_EXAMPLES=OFF -DBUILD_TESTS=OFF -DUSE_STEAMWEBRTC=OFF \
    -DCMAKE_TOOLCHAIN_FILE="$PWD/vcpkg/scripts/buildsystems/vcpkg.cmake" -DVCPKG_TARGET_TRIPLET="$triplet" -DVCPKG_MANIFEST_MODE=OFF "$@"
  cmake --build "$build" --config Release
}

build_gns() {
  source_of https://github.com/ValveSoftware/GameNetworkingSockets.git v1.6.1 d534c19aa760df3fb75fd20db13ba1932b8a5463 source
  get_vcpkg
  case $rid in
    linux-x64)
      vcpkg install protobuf openssl --triplet x64-linux-release
      gns build x64-linux-release -G Ninja -DCMAKE_POSITION_INDEPENDENT_CODE=ON -DCMAKE_SHARED_LINKER_FLAGS="-static-libstdc++ -static-libgcc -Wl,--exclude-libs,ALL"
      cp -L build/bin/libGameNetworkingSockets.so "$out/"
      strip --strip-unneeded "$out/libGameNetworkingSockets.so" ;;
    osx-universal)
      local arch name=libGameNetworkingSockets.dylib
      for arch in arm64 x64; do
        vcpkg install protobuf openssl --triplet $arch-osx-release
        gns build-$arch $arch-osx-release -G Ninja -DCMAKE_OSX_ARCHITECTURES="${arch/x64/x86_64}" -DCMAKE_OSX_DEPLOYMENT_TARGET=11.0
      done
      lipo -create build-arm64/bin/$name build-x64/bin/$name -output "$out/$name"
      install_name_tool -id @rpath/$name "$out/$name"
      strip -x "$out/$name" ;;
    win-x64)
      # The runtimes of C, C++ and the compiler are linked in: a player may not have them. The crypto is Windows' own (BCrypt).
      vcpkg install protobuf --triplet x64-windows-static
      gns build x64-windows-static -A x64 -DCMAKE_MSVC_RUNTIME_LIBRARY=MultiThreaded -DUSE_CRYPTO=BCrypt -DUSE_CRYPTO25519=Reference -DProtobuf_USE_STATIC_LIBS=ON
      cp build/bin/Release/GameNetworkingSockets.dll build/src/Release/GameNetworkingSockets.lib "$out/" ;;
  esac
}

case $library in
  sdl) build=build_sdl ;;
  openal-soft) build=build_openal ;;
  gns) build=build_gns ;;
  *) die "say which library: sdl, openal-soft or gns" ;;
esac

rm -rf "$out" "$work"
mkdir -p "$out" "$work"
cd "$work"
$build
cd "$out"
for file in *; do
  case $rid in
    linux-x64) check_linux "$PWD/$file" ;;
    osx-universal) check_macos "$PWD/$file" ;;
    win-x64) check_windows "$PWD/$file" ;;
  esac
done
echo "Built into ${out#"$root"/}:"
if [ $rid = osx-universal ]; then shasum -a 256 -- *; else sha256sum -- *; fi
