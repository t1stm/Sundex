#!/bin/sh
# Builds the native audio, physics and driver loading libraries for Android phones and for the emulator.
# ANDROID_NDK_HOME is the NDK to use. Without it, the newest one of the SDK in ANDROID_HOME is.
set -e

cd "$(dirname "$0")"
sdk=${ANDROID_HOME:-$HOME/Android/Sdk}
ndk=${ANDROID_NDK_HOME:-$(ls -d "$sdk"/ndk/* 2>/dev/null | sort -V | tail -n 1)}
bin=$(ls -d "$ndk"/toolchains/llvm/prebuilt/*/bin 2>/dev/null | head -n 1)
[ -n "$bin" ] || { echo "No Android NDK found. Set ANDROID_NDK_HOME." >&2; exit 1; }

for lib in audio physics; do
    sh $lib-native.sh android-arm64 "$bin/aarch64-linux-android24-clang"
    sh $lib-native.sh android-x64 "$bin/x86_64-linux-android24-clang"
done
sh adrenotools-native.sh "$ndk"
