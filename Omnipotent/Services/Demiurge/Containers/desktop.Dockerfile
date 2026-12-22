# Projects desktop container — one isolated Linux desktop per agent (or shared per project).
#
# Design note: the plan named KasmVNC, but the KM website's live view reuses Omnipotent's
# existing JPEG-over-WebSocket pattern (the host-side VncTransport streams frames), so a
# web-native VNC server buys nothing here. A classic RFB server (x11vnc over Xvfb) is what
# the in-house VncTransport RFB client speaks, with zero protocol wrapping. The port is only
# ever bound to the Docker host's 127.0.0.1, and x11vnc asks for the per-desktop password
# ContainerOrchestrator writes to /etc/klive-vnc.passwd before the first start.
#
# Build:  docker build -t omnipotent/projects-desktop:latest -f desktop.Dockerfile .
# The image is shared by all projects; project-specific software is installed post-boot by
# agents themselves (passwordless sudo → apt), never baked into per-project images.

FROM debian:bookworm-slim

ENV DEBIAN_FRONTEND=noninteractive \
    DISPLAY=:1 \
    DISPLAY_WIDTH=1920 \
    DISPLAY_HEIGHT=1080

RUN apt-get update && apt-get install -y --no-install-recommends \
        xvfb x11vnc dbus-x11 \
        xfce4 xfce4-session xfce4-panel xfdesktop4 xfwm4 xfce4-terminal \
        thunar mousepad ristretto desktop-base adwaita-icon-theme \
        firefox-esr chromium \
        xdotool wmctrl xclip x11-utils x11-xserver-utils \
        curl ca-certificates util-linux \
        fonts-dejavu fonts-liberation fonts-noto-core fonts-noto-ui-core fonts-noto-color-emoji \
        python3 python3-pip python3-venv python3-websocket python3-pil \
        ffmpeg \
        sudo \
    && apt-get clean && rm -rf /var/lib/apt/lists/*

# Non-root desktop user with passwordless sudo — the desktop is the agent's own machine, and
# installing the tools a task needs (apt/pip) is part of the job. Security model unchanged:
# the container boundary, not the user boundary, is what isolates a desktop from the host.
# /project is the shared per-project volume mount.
RUN useradd -m -s /bin/bash agent && mkdir -p /project && chown agent:agent /project \
    && echo 'agent ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/agent && chmod 0440 /etc/sudoers.d/agent

# The supported website path is the visible system Chromium session. Structured inspection uses
# the small read-only browser-inspect helper and Debian's python3-websocket package; no hidden
# Playwright/Selenium runtime is baked into the image or required for readiness.
#
# python3-websocket IS the websocket-client package (`import websocket`). It is already here, so
# nothing should `pip install websocket-client` — Debian blocks system-wide pip (PEP 668), which is
# how an agent rebuilding a CDP client every session lost ~30s and a failure mode each time.
# klive-cdp is that client, baked: the same engine as the computer_cdp tool, for terminal use.

COPY desktop-entrypoint.sh /usr/local/bin/desktop-entrypoint.sh
COPY browser-inspect.py /usr/local/bin/browser-inspect.py
COPY browser-service.py /usr/local/bin/browser-service.py
COPY klive-cdp /usr/local/bin/klive-cdp
RUN sed -i 's/\r$//' /usr/local/bin/klive-cdp \
    && chmod +x /usr/local/bin/desktop-entrypoint.sh /usr/local/bin/browser-inspect.py /usr/local/bin/browser-service.py /usr/local/bin/klive-cdp

# Baked template for the per-desktop main-world fingerprint extension. The launcher copies this into
# a writable dir and adds a one-line persona.js before loading it, so the page-visible environment
# (chiefly the WebGL renderer) looks like an ordinary consumer machine rather than a headless one.
COPY klive-fp-manifest.json /usr/local/share/klive-fp/manifest.json
COPY klive-fp-patch.js /usr/local/share/klive-fp/patch.js

# Free, keyless CAPTCHA recognition in the existing visible browser. Pin the automation build
# and verify GitHub's release digest; never fetch executable "latest" code at browser startup.
# The free quota is shared by public IP and requires an eligible residential connection.
RUN curl --fail --location --retry 3 \
      https://github.com/NopeCHALLC/nopecha-extension/releases/download/0.6.1/chromium_automation.zip \
      -o /tmp/nopecha.zip \
    && echo '92ebe154bd34433b4a36e6b2df33006fa6acb19a1b81031a0acb5b72be5e025a  /tmp/nopecha.zip' | sha256sum -c - \
    && python3 -m zipfile -e /tmp/nopecha.zip /usr/local/share/klive-nopecha \
    && rm /tmp/nopecha.zip

# klive-computerd (served as browser-service.py, see that file) is the desktop's control plane: health,
# exec, XTEST input, local screenshots, clipboard and window state over one loopback HTTP port, so the
# harness reaches this machine without `docker exec` on any hot path. python3-pil makes its screenshots
# a single in-process XCB grab; without it the daemon falls back to ffmpeg's x11grab.

# Capability stamp — the preflight reads this to know what the image ships without probing each
# tool. Bump "imageVersion" whenever the baked capability set changes so the staleness check and
# the readiness summary stay meaningful.
RUN printf '%s\n' \
    '{"imageVersion":"14","capabilities":["computerd","computerd-exec","computerd-input","computerd-screenshot","display","desktop-shell","panel","window-manager","chromium","firefox","browser-inspect","structured-browser-actions","browser-upload","tab-hygiene","native-dialog-detect","verified-text-entry","overlay-dismissal","challenge-solving","free-captcha-extension","python3","ffmpeg","human-fonts","browser-fingerprint","browser-service","input-receipts","cdp-tool","file-chooser-intercept","klive-cdp"],"display":":1"}' \
    > /etc/klive-desktop.json && chmod 0444 /etc/klive-desktop.json

USER agent
WORKDIR /home/agent

EXPOSE 5901 5902
ENTRYPOINT ["/usr/local/bin/desktop-entrypoint.sh"]
