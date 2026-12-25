#!/bin/sh
# Builds libadrenotools, which loads another Vulkan driver on an Adreno GPU, for Android phones. android-native.sh runs this.
# Usage: build/adrenotools-native.sh <path to the Android NDK>. It needs git, CMake and Ninja.
set -e

ndk=$1
out=$(cd "$(dirname "$0")/.." && pwd)/src/Engine/Sundex.Engine.Android/Native/runtimes/android-arm64/native
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

git clone -q https://github.com/bylaws/libadrenotools "$work/src"
git -C "$work/src" checkout -q 8fae8ce254dfc1344527e05301e43f37dea2df80
git -C "$work/src" submodule update -q --init
cmake -G Ninja -S "$work/src" -B "$work/out" -DCMAKE_TOOLCHAIN_FILE="$ndk/build/cmake/android.toolchain.cmake" \
    -DANDROID_ABI=arm64-v8a -DANDROID_PLATFORM=android-28 -DANDROID_STL=c++_static -DCMAKE_BUILD_TYPE=Release -DBUILD_SHARED_LIBS=ON >/dev/null
cmake --build "$work/out" >/dev/null

mkdir -p "$out"
cp "$work/out/libadrenotools.so" "$work/out/src/hook/libhook_impl.so" "$work/out/src/hook/libmain_hook.so" "$out"
"$ndk"/toolchains/llvm/prebuilt/*/bin/llvm-strip "$out"/*.so
echo "$out"
