#!/bin/bash
# Entrypoint for a complete desktop: Xvfb -> control program and VNC -> XFCE beside them.
#
# The screen and the control program come first. They used to wait for XFCE, up to ten seconds of
# polling for it, and on a host that could spare this computer a tenth of a processor the screen was
# not up after 70 seconds. An agent can see, click and run commands before the panel has been drawn.
#
# x11vnc is the critical process: this script waits for it at the end. XFCE components are supervised
# separately so a panel or desktop crash cannot tear down the display. When VNC ends the computer
# stops, and it is started again on its next use. The VNC port is bound to the Docker host's loopback
# interface by ContainerOrchestrator, and needs the desktop's own password (see the end).
set -uo pipefail

W="${DISPLAY_WIDTH:-1920}"
H="${DISPLAY_HEIGHT:-1080}"
export DISPLAY=:1
export HOME="${HOME:-/home/agent}"
export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/tmp/runtime-agent}"
mkdir -p "$XDG_RUNTIME_DIR" "$HOME/.config" "$HOME/.cache/sessions"
chmod 700 "$XDG_RUNTIME_DIR"
umask 077

# Docker restarts preserve the container filesystem. Xvfb can leave these behind after an
# unclean stop, producing a restart loop before the display accepts connections.
rm -f /tmp/.X1-lock /tmp/.X11-unix/X1 2>/dev/null || true

Xvfb :1 -screen 0 "${W}x${H}x24" -nolisten tcp &
XVFB_PID=$!

for i in $(seq 1 100); do
    if xdpyinfo -display :1 >/dev/null 2>&1; then break; fi
    if ! kill -0 "$XVFB_PID" 2>/dev/null; then
        echo "Xvfb exited before display :1 became ready" >&2
        exit 1
    fi
    sleep 0.1
done
if ! xdpyinfo -display :1 >/dev/null 2>&1; then
    echo "Display :1 did not become ready within 10 seconds" >&2
    exit 1
fi

# Keep a visible background during the short interval before xfdesktop paints the real desktop,
# and prevent virtual-display power management from blanking an unattended agent desktop.
xsetroot -solid "#3465a4" >/dev/null 2>&1 || true
xset -dpms >/dev/null 2>&1 || true
xset s off >/dev/null 2>&1 || true
xset s noblank >/dev/null 2>&1 || true

# Docker exec processes do not inherit PID 1's environment. Persist the display and session-bus
# values so computer_terminal and application-launch tools join this same visible desktop.
if DBUS_ENV="$(dbus-launch --sh-syntax 2>/dev/null)"; then
    eval "$DBUS_ENV"
else
    echo "dbus-launch failed; a complete XFCE desktop cannot start" >&2
    exit 1
fi
{
    printf 'export DISPLAY=%q\n' "$DISPLAY"
    printf 'export HOME=%q\n' "$HOME"
    printf 'export XDG_RUNTIME_DIR=%q\n' "$XDG_RUNTIME_DIR"
    printf 'export DBUS_SESSION_BUS_ADDRESS=%q\n' "${DBUS_SESSION_BUS_ADDRESS:-}"
} > /tmp/desktop-session.env 2>/dev/null || true
chmod 600 /tmp/desktop-session.env 2>/dev/null || true

start_xfce_session() {
    if ! pgrep -u "$(id -u)" -x xfce4-session >/dev/null 2>&1; then
        DISPLAY=:1 xfce4-session >/tmp/xfce4-session.log 2>&1 &
    fi
}

start_xfce_component() {
    local process_name="$1"
    shift
    if ! pgrep -u "$(id -u)" -x "$process_name" >/dev/null 2>&1; then
        DISPLAY=:1 "$@" >>"/tmp/${process_name}.log" 2>&1 &
    fi
}

# The browser helper's front door. Supervised exactly like the shell components because the harness
# drives every structured browser action through it: if this is down the desktop falls back to
# `docker exec`, which is slower and — when the host is busy — the thing that used to hang for
# tens of minutes. Restarting it is always safe; it holds no state of its own.
start_browser_service() {
    if ! pgrep -u "$(id -u)" -f "browser-service.py" >/dev/null 2>&1; then
        DISPLAY=:1 python3 /usr/local/bin/browser-service.py >>/tmp/browser-service.log 2>&1 &
    fi
}

start_browser_service

# What an agent wants set again on every start: Docker writes /etc/hosts and /etc/resolv.conf anew each time,
# and programs it left running are gone. Beside everything else, so that a script that hangs delays nothing.
if [ -f /agent-runtime/on-start.sh ]; then
    (cd "$HOME" && . /tmp/desktop-session.env 2>/dev/null
     echo "on-start.sh began $(date -u +%FT%TZ)"
     timeout -k 10 300 bash /agent-runtime/on-start.sh
     echo "on-start.sh ended with $? $(date -u +%FT%TZ)") >/tmp/on-start.log 2>&1 &
fi

# Bring up the desktop shell, then keep it usable if an individual component exits. Readiness checks
# the components, so a persistently broken shell is reported and rebuilt instead of being mistaken
# for a healthy black framebuffer.
(
    # Seed XFCE's packaged defaults once. This supplies the normal applications menu, taskbar,
    # desktop settings, keyboard shortcuts, and file-manager integration without overwriting any
    # customisations the agent makes later in the container.
    if [ ! -e "$HOME/.config/xfce4/xfconf/xfce-perchannel-xml/xfce4-panel.xml" ]; then
        mkdir -p "$HOME/.config/xfce4"
        cp -a /etc/xdg/xfce4/. "$HOME/.config/xfce4/" 2>/dev/null || true
    fi
    # Never restore process IDs from an XFCE session saved before a container restart.
    rm -rf "$HOME/.cache/sessions"/* 2>/dev/null || true

    start_xfce_session

    # A first-run or damaged XFCE configuration can omit a component. Give the session a chance to
    # create the normal shell, then explicitly fill only missing pieces. These are desktop-shell
    # processes, never Chromium, so browser ownership remains with the single-flight browser launcher.
    for i in $(seq 1 40); do
        if pgrep -x xfwm4 >/dev/null 2>&1 &&
           pgrep -x xfdesktop >/dev/null 2>&1 &&
           pgrep -x xfce4-panel >/dev/null 2>&1; then
            break
        fi
        sleep 0.5
    done
    start_xfce_component xfwm4 xfwm4 --compositor=off
    start_xfce_component xfdesktop xfdesktop
    start_xfce_component xfce4-panel xfce4-panel

    while kill -0 "$XVFB_PID" 2>/dev/null; do
        start_xfce_session
        start_xfce_component xfwm4 xfwm4 --compositor=off
        start_xfce_component xfdesktop xfdesktop
        start_xfce_component xfce4-panel xfce4-panel
        start_browser_service
        sleep 5
    done
) &

# The harness writes this desktop's VNC password into /etc before the first start. "read:" makes
# x11vnc reread it for every new client, so a replaced one needs no restart. Without the file VNC runs
# open, as it always did, rather than leaving the desktop with no screen.
VNC_AUTH=(-nopw)
if [ -s /etc/klive-vnc.passwd ] && [ -r /etc/klive-vnc.passwd ]; then
    VNC_AUTH=(-passwdfile read:/etc/klive-vnc.passwd)
fi

# This script stays process 1 and does not become x11vnc. Every program whose parent has gone is handed to
# process 1, which has to collect it once it ends. x11vnc never did, so a browser that had died stayed in
# the process table for good, looked alive, and could not be started again before the computer restarted.
#
# x11vnc's tricks for slow lines are off. On its own it sends next to nothing while a wheel turns or a button is
# held, for up to five seconds, draws a dragged window as an outline and throws away repeated keys that scroll.
x11vnc -display :1 -rfbport 5901 -shared -forever "${VNC_AUTH[@]}" -noxdamage \
    -noscrollcopyrect -nowireframe -pointer_mode 1 -wait 10 -defer 10 -xkb -repeat -ncache 0 -o /tmp/x11vnc.log &
VNC_PID=$!

# Chromium writes cookies and open pages to disk when it is asked to close over its control connection. A signal
# ends it too, but without the cookies of the last half minute, so a sign-in just made was lost. The signal is for
# a browser that does not answer. Only the first process gets it: the others belong to it, and one that is ended by
# itself shows up as a crashed page.
browser_process() {
    ps -C chromium -o pid=,stat=,args= 2>/dev/null | awk '$2 !~ /^Z/ && !/ --type=/ { print $1; exit }'
}
ask_browser_to_close() {
    timeout 5 python3 - <<'PY'
import http.client, json, websocket
http_connection = http.client.HTTPConnection("127.0.0.1", 9222, timeout=2)
http_connection.request("GET", "/json/version")
address = json.loads(http_connection.getresponse().read())["webSocketDebuggerUrl"]
connection = websocket.create_connection(address, timeout=3, suppress_origin=True)
connection.send('{"id":1,"method":"Browser.close"}')
connection.recv()
PY
}
close_browser() {
    local pid
    pid="$(browser_process)"
    [ -n "$pid" ] || return 0
    ask_browser_to_close >/dev/null 2>&1 || kill -TERM "$pid" 2>/dev/null
    for i in $(seq 1 40); do
        [ "$(browser_process)" = "$pid" ] || return 0
        # A page may hold it up with a question of its own.
        if [ "$i" = 12 ] || [ "$i" = 24 ]; then kill -TERM "$pid" 2>/dev/null; fi
        sleep 0.25
    done
}
# Process 1 gets no default signal handling, so without this "docker stop" would wait out its grace period.
trap 'close_browser; kill -TERM "$VNC_PID" 2>/dev/null' TERM INT
wait "$VNC_PID"
code=$?
# A signal ends that wait early, while x11vnc is still closing.
while kill -0 "$VNC_PID" 2>/dev/null; do
    wait "$VNC_PID"
    code=$?
done
exit "$code"
