#!/bin/sh
# Builds Sundex.Audio's native audio library (miniaudio and the sundex_audio shim) for one RID.
#   build/audio-native.sh [rid] [compiler]
# The RID defaults to this machine's; the compiler defaults to $CC, then cc. The library lands in
# src/Engine/Sundex.Audio/Native/runtimes/<rid>/native/, which the Sundex.Audio package ships and its
# resolver finds next to the app.
set -eu

root=$(cd "$(dirname "$0")/.." && pwd)
src=$root/src/Engine/Sundex.Audio/Native
miniaudio=$root/deps/miniaudio
[ -f "$miniaudio/miniaudio.h" ] || { echo "deps/miniaudio is empty; run: git submodule update --init" >&2; exit 1; }

if [ -n "${1:-}" ]; then
    rid=$1
else
    case $(uname -s) in
        Linux) os=linux ;;
        Darwin) os=osx ;;
        MINGW* | MSYS* | CYGWIN*) os=win ;;
        *) echo "Unknown OS $(uname -s); pass a RID" >&2; exit 1 ;;
    esac
    case $(uname -m) in
        x86_64 | amd64) arch=x64 ;;
        aarch64 | arm64) arch=arm64 ;;
        *) echo "Unknown architecture $(uname -m); pass a RID" >&2; exit 1 ;;
    esac
    rid=$os-$arch
fi
cc=${2:-${CC:-cc}}
# Android has its threads in libc.
case $rid in android-*) threads= ;; *) threads=-lpthread ;; esac

out=$src/runtimes/$rid/native
mkdir -p "$out"
case $rid in
    win-*)
        "$cc" -O2 -shared -o "$out/sundex_audio.dll" -I"$miniaudio" "$src/sundex_audio.c" -lole32
        # the MSVC linker's import library and export file; nothing loads them at run time
        rm -f "$out/sundex_audio.lib" "$out/sundex_audio.exp"
        ;;
    osx-*)
        case $rid in osx-arm64) march=arm64 ;; *) march=x86_64 ;; esac
        "$cc" -O2 -shared -fPIC -arch "$march" -o "$out/libsundex_audio.dylib" -I"$miniaudio" "$src/sundex_audio.c" \
            -framework CoreFoundation -framework CoreAudio -framework AudioToolbox
        ;;
    *)
        "$cc" -O2 -shared -fPIC -fvisibility=hidden -o "$out/libsundex_audio.so" -I"$miniaudio" "$src/sundex_audio.c" -ldl -lm $threads
        ;;
esac
echo "$out"
