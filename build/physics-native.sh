#!/bin/sh
# Builds Sundex.Physics's native physics library (Box3D and the sundex_physics shim) for one RID.
#   build/physics-native.sh [rid] [compiler]
# The RID defaults to this machine's; the compiler defaults to $CC, then cc. The library lands in
# src/Engine/Sundex.Physics/Native/runtimes/<rid>/native/, which the Sundex.Physics package ships and
# its resolver finds next to the app.
set -eu

root=$(cd "$(dirname "$0")/.." && pwd)
src=$root/src/Engine/Sundex.Physics/Native
box3d=$root/deps/box3d
[ -f "$box3d/include/box3d/box3d.h" ] || { echo "deps/box3d is empty; run: git submodule update --init" >&2; exit 1; }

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

out=$src/runtimes/$rid/native
mkdir -p "$out"
# -ffp-contract=off keeps Box3D's math deterministic across compilers and machines.
flags="-std=gnu17 -O2 -DNDEBUG -DBOX3D_DOUBLE_PRECISION -ffp-contract=off -I$box3d/include -I$box3d/src"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

jobs=$(nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4)
cflags=$flags
lflags=""
outlib=""
case $rid in
    win-*)
        # clang 20's <intrin.h> declares _xend without the target attribute its <rtmintrin.h> defines it
        # with, which is an error. Box3D uses no RTM, so the include guard skips that header.
        cflags="$flags -D__RTMINTRIN_H"
        outlib="$out/sundex_physics.dll"
        ;;
    osx-*)
        case $rid in osx-arm64) march=arm64 ;; *) march=x86_64 ;; esac
        cflags="$flags -fPIC -fvisibility=hidden -arch $march"
        lflags="-arch $march"
        outlib="$out/libsundex_physics.dylib"
        ;;
    *)
        cflags="$flags -fPIC -fvisibility=hidden"
        # Android has its threads in libc.
        case $rid in android-*) lflags="-lm" ;; *) lflags="-lpthread -lm" ;; esac
        outlib="$out/libsundex_physics.so"
        ;;
esac

# Compile each C unit in parallel, then link once.
running=0
objs=""
for f in "$src/sundex_physics.c" "$box3d"/src/*.c; do
    base=$(basename "$f" .c)
    obj="$tmp/$base.o"
    objs="$objs $obj"
    # shellcheck disable=SC2086
    "$cc" $cflags -c "$f" -o "$obj" &
    running=$((running + 1))
    if [ "$running" -ge "$jobs" ]; then
        wait
        running=0
    fi
done
wait

# shellcheck disable=SC2086
"$cc" -shared -o "$outlib" $objs $lflags
if [ "${rid#win-}" != "$rid" ]; then
    # the MSVC linker's import library and export file; nothing loads them at run time
    rm -f "$out/sundex_physics.lib" "$out/sundex_physics.exp"
fi
echo "$out"
