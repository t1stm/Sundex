#!/usr/bin/env bash
# Runs Sundex apps and GPU tests on a private headless display (weston + Xwayland with DRI3). See SKILL.md.
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd -- "$here/../../.." && pwd)
default_proj="$repo/src/Samples/FlyingMoai.Desktop/FlyingMoai.Desktop.csproj"

disp=${SUNDEX_HEADLESS_DISPLAY:-:97}
size=${SUNDEX_HEADLESS_SIZE:-1280x720}
state=${SUNDEX_HEADLESS_DIR:-/tmp/sundex-headless}
vnc_port=${SUNDEX_HEADLESS_VNC_PORT:-5901}
log="$state/app.log"
pidfile="$state/app.pid"
# GPU by default: a rootful Xwayland on a private headless weston is a real X display with
# DRI3, so OpenGL and Vulkan both run on the GPU. SUNDEX_HEADLESS_GPU=0 falls back to Xvfb.
gpu=${SUNDEX_HEADLESS_GPU:-1}
{ command -v weston && command -v Xwayland; } >/dev/null 2>&1 || gpu=0
wl="sundex-wl${disp#:}"

win() {
    local ids
    ids=$(DISPLAY=$disp xdotool search --onlyvisible --name ".*" 2>/dev/null || true)
    for id in $ids; do
        # Skip root/desktop windows without geometry or pick first real client window
        local name
        name=$(DISPLAY=$disp xdotool getwindowname "$id" 2>/dev/null || true)
        [ -n "$name" ] && { echo "$id"; return 0; }
    done
    return 0
}
alive() { [ -f "$pidfile" ] && kill -0 "$(cat "$pidfile")" 2>/dev/null; }

display_env() {
    if [ "$gpu" = 1 ]; then
        printf '%s\n' "XDG_SESSION_TYPE=x11" "DISPLAY=$disp" "WAYLAND_DISPLAY=$wl"
    else
        printf '%s\n' "XDG_SESSION_TYPE=x11" "DISPLAY=$disp" "LIBGL_ALWAYS_SOFTWARE=1"
    fi
}

ensure_display() {
    mkdir -p "$state/shots"
    DISPLAY=$disp xdpyinfo >/dev/null 2>&1 && return 0
    if [ "$gpu" = 1 ]; then
        if ! { [ -f "$state/weston.pid" ] && kill -0 "$(cat "$state/weston.pid")" 2>/dev/null; }; then
            rm -f "$XDG_RUNTIME_DIR/$wl" "$XDG_RUNTIME_DIR/$wl.lock" "$state/weston.pid" "$state/xvfb.pid"
        fi
        env -u DISPLAY weston --backend=headless --renderer=gl --width="${size%x*}" \
            --height="${size#*x}" --socket="$wl" --idle-time=0 >"$state/weston.log" 2>&1 </dev/null &
        echo $! >"$state/weston.pid"
        for _ in $(seq 40); do [ -S "$XDG_RUNTIME_DIR/$wl" ] && break; sleep 0.25; done
        [ -S "$XDG_RUNTIME_DIR/$wl" ] || { echo "weston did not start:"; tail -10 "$state/weston.log"; exit 1; }
        # WAYLAND_DISPLAY must name the private socket; if unset, Xwayland connects to the
        # user's compositor and opens a real window on their desktop.
        WAYLAND_DISPLAY=$wl Xwayland "$disp" -geometry "$size" >"$state/xvfb.log" 2>&1 </dev/null &
    else
        Xvfb "$disp" -screen 0 "${size}x24" >"$state/xvfb.log" 2>&1 </dev/null &
    fi
    echo $! >"$state/xvfb.pid"
    for _ in $(seq 40); do DISPLAY=$disp xdpyinfo >/dev/null 2>&1 && break; sleep 0.25; done
    DISPLAY=$disp xdpyinfo >/dev/null 2>&1 || { echo "X display $disp did not start:"; tail -10 "$state/xvfb.log"; exit 1; }
    [ "$gpu" = 1 ] && return 0

    local w=${size%x*} h=${size#*x} mode name
    mode=$(cvt "$w" "$h" | tail -1 | cut -d' ' -f2- | tr -d '"')
    name=${mode%% *}
    DISPLAY=$disp xrandr --newmode $mode 2>/dev/null || true
    DISPLAY=$disp xrandr --addmode screen "$name" 2>/dev/null || true
    DISPLAY=$disp xrandr --output screen --mode "$name" 2>/dev/null || true
}

cmd_display_start() {
    ensure_display
    echo "headless display $disp ready (gpu=$gpu, size=$size, state=$state)"
}

cmd_display_stop() {
    local f p
    for f in "$pidfile" "$state/vnc.pid" "$state/xvfb.pid" "$state/weston.pid"; do
        p=$(cat "$f" 2>/dev/null) || continue
        kill "$p" 2>/dev/null || true
        rm -f "$f"
    done
    echo "stopped $disp"
}

cmd_run() {
    [ $# -gt 0 ] || { echo "usage: $0 run <command> [args...]" >&2; exit 2; }
    ensure_display
    if [ "$gpu" = 1 ]; then
        env XDG_SESSION_TYPE=x11 DISPLAY="$disp" WAYLAND_DISPLAY="$wl" "$@"
    else
        env -u WAYLAND_DISPLAY XDG_SESSION_TYPE=x11 DISPLAY="$disp" LIBGL_ALWAYS_SOFTWARE=1 "$@"
    fi
}

cmd_start() {
    ensure_display
    if command -v x11vnc >/dev/null 2>&1; then
        cmd_vnc
    fi

    local target="$default_proj"
    if [ $# -gt 0 ] && [ "$1" != "--" ]; then
        target="$1"
        shift
    fi
    if [ "${1:-}" = "--" ]; then
        shift
    fi

    local exe="$target"
    if [[ "$target" == *.csproj ]]; then
        if [ -z "${SUNDEX_HEADLESS_NO_BUILD:-}" ]; then
            dotnet build "$target" -c Debug --nologo -v q >"$state/build.log" 2>&1 ||
                { echo "build failed:"; tail -20 "$state/build.log"; exit 1; }
        fi
        local proj_dir proj_name
        proj_dir=$(cd -- "$(dirname -- "$target")" && pwd)
        proj_name=$(basename -- "$target" .csproj)
        exe="$proj_dir/bin/Debug/net10.0/$proj_name"
        if [ ! -x "$exe" ]; then
            exe="$proj_dir/bin/Debug/net10.0/$proj_name.dll"
        fi
    fi

    if [ -n "$(win)" ]; then
        echo "already running on $disp (window $(win))"
        exit 0
    fi

    local gl=(LIBGL_ALWAYS_SOFTWARE=1)
    [ "$gpu" = 1 ] && gl=(WAYLAND_DISPLAY="$wl")

    local cmd=("$exe" "$@")
    if [[ "$exe" == *.dll ]]; then
        cmd=(dotnet "$exe" "$@")
    fi

    env XDG_SESSION_TYPE=x11 DISPLAY="$disp" "${gl[@]}" \
        nohup ${SUNDEX_HEADLESS_WRAP:-} "${cmd[@]}" \
        >"$log" 2>&1 </dev/null &
    echo $! >"$pidfile"
    echo 0 >"$state/mark"

    for _ in $(seq 120); do [ -n "$(win)" ] && break; sleep 0.25; alive || break; done
    [ -n "$(win)" ] || { echo "no window appeared:"; tail -20 "$log"; exit 1; }
    cmd_status
}

cmd_stop() {
    cmd_display_stop
}

cmd_status() {
    local w; w=$(win)
    [ -n "$w" ] || { echo "not running on $disp - start it with: $0 start"; return 0; }
    echo "display $disp  app pid $(cat "$pidfile" 2>/dev/null || echo none)  window ${w:-none}"
    [ -n "$w" ] && DISPLAY=$disp xdotool getwindowgeometry "$w"
    echo "log: $log"
    tail -3 "$log" 2>/dev/null || true
}

cmd_shot() {
    local w f; w=$(win)
    f="$state/shots/${1:-shot-$(date +%H%M%S)}.png"
    sleep 0.05
    DISPLAY=$disp import -window "${w:-root}" "$f"
    echo "$f"
}

step() {
    local from; from=$(size)
    DISPLAY=$disp xdotool "${@:2}"
    wait_past "$from" "$1" 3 >/dev/null || true
}

bname() { case $1 in 1) echo left ;; 2) echo middle ;; 3) echo right ;; esac; }

move() {
    [ "$(DISPLAY=$disp xdotool getmouselocation | grep -o 'x:[0-9]* y:[0-9]*')" = "x:$1 y:$2" ] && return 0
    step "Pointer at $1, $2\$" mousemove "$1" "$2"
}

press() {
    local b=${3:-1}
    move "$1" "$2"
    step "Pointer pressed: $(bname "$b")" mousedown "$b"
    step "Pointer released: $(bname "$b")" mouseup "$b"
}

cmd_move() { mark; move "$1" "$2"; }
cmd_click() { mark; press "$@"; echo "clicked $1,$2"; }
cmd_dblclick() { mark; press "$1" "$2" "${3:-1}"; press "$1" "$2" "${3:-1}"; echo "double-clicked $1,$2"; }

cmd_drag() {
    local b=${5:-1} i
    mark
    move "$1" "$2"
    step "Pointer pressed: $(bname "$b")" mousedown "$b"
    for i in 1 2 3 4; do move $(($1 + ($3 - $1) * i / 4)) $(($2 + ($4 - $2) * i / 4)); done
    step "Pointer released: $(bname "$b")" mouseup "$b"
    echo "dragged $1,$2 -> $3,$4"
}

keyname() {
    case $1 in
        Return) echo Enter ;; KP_Enter) echo KeyPadEnter ;; BackSpace) echo Backspace ;;
        [0-9]) echo "D$1" ;; [a-z]) echo "${1^^}" ;;
        Prior | Page_Up) echo PageUp ;; Next | Page_Down) echo PageDown ;;
        ctrl | Control_L) echo LeftControl ;; Control_R) echo RightControl ;;
        shift | Shift_L) echo LeftShift ;; Shift_R) echo RightShift ;;
        alt | Alt_L) echo LeftAlt ;; Alt_R) echo RightAlt ;; super | Super_L) echo LeftSuper ;;
        bracketleft) echo LeftBracket ;; bracketright) echo RightBracket ;; grave) echo GraveAccent ;;
        *) echo "${1^}" ;;
    esac
}

keystep() {
    local from part; from=$(size)
    DISPLAY=$disp xdotool windowfocus "$(win)" "$1" "$3"
    for part in ${3//+/ }; do wait_past "$from" "Key $2: $(keyname "$part")\$" 3 >/dev/null || true; done
}

cmd_key() {
    local k
    mark
    for k in "$@"; do
        keystep keydown pressed "$k"
        keystep keyup released "$k"
    done
}

cmd_type() {
    local text="$*" from end n
    n=${text//[$'\n\t']/}; n=${#n}
    mark; from=$(size); end=$((SECONDS + 5 + n / 20))
    DISPLAY=$disp xdotool windowfocus "$(win)" type "$text"
    until (($(tail -c +$((from + 1)) "$log" | grep -ac 'Text input: ') >= n)); do
        ((SECONDS < end)) || { echo "timed out typing" >&2; return 1; }
        sleep 0.01
    done
}

cmd_scroll() {
    local b=4 i; [ "${1:-up}" = down ] && b=5
    mark
    for ((i = 0; i < ${2:-3}; i++)); do step 'Scrolled ' click $b; done
}

cmd_log() { tail -n "${1:-40}" "$log"; }

size() { stat -c %s "$log" 2>/dev/null || echo 0; }
mark() { size >"$state/mark"; }

wait_past() {
    local end=$((SECONDS + $3))
    while ((SECONDS < end)); do
        grep -m1 -aE "$2" <(tail -c +"$(($1 + 1))" "$log") && return 0
        alive || { echo "app is not running" >&2; return 1; }
        sleep 0.01
    done
    echo "timed out after $3 s waiting for: $2" >&2
    return 1
}

cmd_wait() { wait_past "$(cat "$state/mark" 2>/dev/null || echo 0)" "$1" "${2:-10}"; }

vnc_alive() { [ -f "$state/vnc.pid" ] && kill -0 "$(cat "$state/vnc.pid")" 2>/dev/null; }

cmd_vnc() {
    ensure_display
    vnc_alive && { echo "vnc already running: vncviewer localhost:$vnc_port"; return 0; }
    env -u WAYLAND_DISPLAY XDG_SESSION_TYPE=x11 x11vnc -display "$disp" -localhost \
        -nopw -forever -shared -rfbport "$vnc_port" >"$state/vnc.log" 2>&1 </dev/null &
    echo $! >"$state/vnc.pid"
    sleep 1
    echo "watch it live: vncviewer localhost:$vnc_port  (stop with '$0 stop')"
}

case "${1:-}" in
    display-start) shift; cmd_display_start "$@" ;;
    display-stop) shift; cmd_display_stop "$@" ;;
    run|start|stop|status|shot|move|click|dblclick|drag|key|type|scroll|log|wait|vnc) c=$1; shift; "cmd_$c" "$@" ;;
    restart) shift; cmd_stop; cmd_start "$@" ;;
    *) echo "commands: display-start display-stop run start stop restart status shot move click dblclick drag key type scroll log wait vnc" >&2; exit 1 ;;
esac
