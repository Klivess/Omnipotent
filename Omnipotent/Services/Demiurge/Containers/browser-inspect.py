#!/usr/bin/env python3
"""Harness-owned browser helper for a Projects desktop.

ContainerToolAdapter calls this for browser inspection, navigation, uploads and structured
actions, so the one visible Chromium session is inspected and driven from a single place.
Read-only inspection modes (tabs/dom/controls/accessibility/network and legacy locate) keep their
argv contract; action modes (navigate/closetabs/upload/dialog/control/action) take one base64url
JSON payload so no caller has to quote page text, URLs, selectors or file paths through a shell.
"""
import base64
import hashlib
import json
import math
import mimetypes
import os
import re
import subprocess
import sys
import time
import urllib.parse
import urllib.request

import websocket

CDP_ROOT = os.environ.get("KLIVE_CDP_ROOT", "http://127.0.0.1:9222")
# The tab the harness last drove. Chromium exposes no "active tab" flag over HTTP, so the live
# visibilityState probe is primary and this file is the fallback when every tab reports hidden
# (window minimised/unmapped) — which is exactly when defaulting to index 0 picked a stale page.
ACTIVE_TAB_FILE = os.environ.get("KLIVE_ACTIVE_TAB_FILE", "/tmp/klive-active-tab")
# What one helper call leaves for the next: requests still in flight, documents an operation of ours
# has typed into, and downloads that are still running. Each call is its own process.
BROWSER_STATE_FILE = os.environ.get("KLIVE_BROWSER_STATE_FILE", "/tmp/klive-browser-state.json")
BLANK_URLS = ("", "about:blank", "about:newtab", "chrome://newtab/", "chrome://new-tab-page/")
ACTION_MODES = ("navigate", "closetabs", "upload", "dialog", "control", "action",
                "preflight", "receipt", "cdp")


def http_json(path, method="GET", timeout=5):
    # The CDP endpoint is always container-local. Ignore inherited proxy variables: routing a
    # loopback request through a corporate/system proxy makes a healthy browser look offline.
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    with opener.open(urllib.request.Request(CDP_ROOT + path, method=method), timeout=timeout) as response:
        body = response.read().decode("utf-8", "replace").strip()
    if not body:
        return {}
    try:
        return json.loads(body)
    except ValueError:
        # /json/close answers with a plain "Target is closing" sentence.
        return {"raw": body}


class PageCrashed(RuntimeError):
    pass


class DialogOpened(RuntimeError):
    pass


CRASHED_MESSAGE = ("The page has crashed: its process ended, so nothing in it can be read or used. "
                   "Use op=reload, or computer_navigate, to open it again.")
# Commands the page's own process answers. The rest are answered by the browser, also for a dead page.
PAGE_PROCESS_COMMAND = re.compile(
    r"^(Runtime|DOM|Network|Accessibility|Input)\.|^Page\.(enable|getFrameTree|createIsolatedWorld|captureScreenshot)$")


class Session(object):
    """One CDP websocket that survives several commands. DOM node ids are per-session, so the
    upload path cannot use a connect-per-command helper."""

    def __init__(self, ws_url, timeout=15):
        self.ws = websocket.create_connection(ws_url, timeout=timeout, suppress_origin=True)
        self.next_id = 1
        self.events = []
        # Called with every protocol event as it arrives, including while a command is waiting
        # for its response. A navigation that raises "Leave site?" only completes once that dialog
        # is answered, and only the session that saw it open can answer it.
        self.on_event = None
        # A NetworkWatch, while something wants to know which requests are in flight.
        self.network = None
        self.crashed = False
        # Set by an operation that must stop, not hang, when the page opens an alert or confirm.
        self.stop_on_dialog = False

    def _keep(self, message):
        method = message.get("method") or ""
        if self.network is not None and method.startswith("Network."):
            # Never into the event tail: a busy page would push the dialog events out of it.
            self.network.take(method, message.get("params") or {})
            return
        if method == "Inspector.targetCrashed":
            self.crashed = True
        elif method == "Inspector.targetReloadedAfterCrash":
            self.crashed = False
        # Retain a bounded event tail. Structured control uses this to report JavaScript dialogs
        # and lifecycle changes that would otherwise be silently discarded while waiting for a
        # command response. Existing one-shot callers keep the same contract.
        self.events.append(message)
        if len(self.events) > 200:
            del self.events[:-200]
        if self.on_event is not None:
            try:
                self.on_event(self, message)
            except Exception:
                pass

    def send(self, method, params=None):
        """Fire a command without waiting for its response (it is discarded when it arrives)."""
        request_id = self.next_id
        self.next_id += 1
        self.ws.send(json.dumps({"id": request_id, "method": method, "params": params or {}}))
        return request_id

    def call(self, method, params=None, timeout=15):
        self.ws.settimeout(timeout)
        request_id = self.next_id
        self.next_id += 1
        self.ws.send(json.dumps({"id": request_id, "method": method, "params": params or {}}))
        deadline = time.time() + timeout
        while time.time() < deadline:
            message = json.loads(self.ws.recv())
            if message.get("id") != request_id:
                if message.get("method"):
                    self._keep(message)
                    if self.crashed and PAGE_PROCESS_COMMAND.match(method):
                        raise PageCrashed(CRASHED_MESSAGE)
                    if self.stop_on_dialog and message["method"] == "Page.javascriptDialogOpening":
                        raise DialogOpened("The page opened a JavaScript dialog: %s" % bounded_text(
                            (message.get("params") or {}).get("message") or "", 300))
                continue
            if "error" in message:
                raise RuntimeError(message["error"].get("message", "CDP error"))
            return message.get("result", {})
        raise RuntimeError("Timed out waiting for the CDP response to " + method)

    def wait_event(self, predicate, timeout):
        """The first already-received or arriving event the predicate accepts, else None."""
        for event in self.events:
            if predicate(event):
                return event
        deadline = time.time() + max(0.0, timeout)
        while time.time() < deadline:
            self.ws.settimeout(max(0.05, deadline - time.time()))
            try:
                message = json.loads(self.ws.recv())
            except Exception:
                break
            if message.get("method"):
                self._keep(message)
                if predicate(message):
                    return message
        return None

    def evaluate(self, expression, timeout=15):
        result = self.call("Runtime.evaluate",
                           {"expression": expression, "returnByValue": True, "awaitPromise": True}, timeout)
        if result.get("exceptionDetails"):
            details = result["exceptionDetails"]
            raise RuntimeError(details.get("text") or ((details.get("exception") or {}).get("description"))
                               or "Runtime.evaluate failed")
        return (result.get("result") or {}).get("value")

    def evaluate_in_context(self, expression, context_id=None, timeout=15, return_by_value=True):
        params = {
            "expression": expression,
            "returnByValue": return_by_value,
            "awaitPromise": True,
            "userGesture": False,
        }
        if context_id is not None:
            params["contextId"] = context_id
        result = self.call("Runtime.evaluate", params, timeout)
        if result.get("exceptionDetails"):
            details = result["exceptionDetails"]
            raise RuntimeError(details.get("text") or ((details.get("exception") or {}).get("description"))
                               or "Runtime.evaluate failed")
        return result.get("result") or {}

    def close(self):
        try:
            self.ws.close()
        except Exception:
            pass


def cdp(ws_url, method, params=None, timeout=15):
    session = Session(ws_url, timeout)
    try:
        return session.call(method, params, timeout)
    finally:
        session.close()


def decode_payload(encoded):
    encoded += "=" * ((4 - len(encoded) % 4) % 4)
    value = json.loads(base64.urlsafe_b64decode(encoded.encode("ascii")).decode("utf-8"))
    return value if isinstance(value, dict) else {}


def list_tabs():
    return [item for item in http_json("/json/list") if item.get("type") == "page"]


def list_targets():
    return list(http_json("/json/list"))


def is_blank(url):
    return (url or "").rstrip("/") in [x.rstrip("/") for x in BLANK_URLS] or (url or "").startswith("chrome://new-tab")


def remembered_active_id():
    try:
        with open(ACTIVE_TAB_FILE, "r") as handle:
            return handle.read().strip()
    except Exception:
        return ""


def remember_active(tab_id):
    try:
        with open(ACTIVE_TAB_FILE, "w") as handle:
            handle.write(tab_id or "")
    except Exception:
        pass


def load_browser_state():
    try:
        with open(BROWSER_STATE_FILE, "r", encoding="utf-8") as handle:
            state = json.load(handle)
        return state if isinstance(state, dict) else {}
    except Exception:
        return {}


def change_browser_state(section, change):
    """Applies change(section dict) and stores the result. Losing it costs accuracy, never the operation."""
    try:
        state = load_browser_state()
        part = state.get(section) if isinstance(state.get(section), dict) else {}
        change(part)
        state[section] = part
        scratch = "%s.%d" % (BROWSER_STATE_FILE, os.getpid())
        with open(scratch, "w", encoding="utf-8") as handle:
            json.dump(state, handle)
        os.replace(scratch, BROWSER_STATE_FILE)
    except Exception:
        pass


def mark_edited(session, tab):
    """Remembers that an operation of ours changed a form in this document. Text entered over the
    debugger does not count as user activity to the page, so prune_tabs could not tell otherwise."""
    try:
        origin = session.evaluate("performance.timeOrigin", timeout=3)
    except Exception:
        return
    if tab.get("id") and isinstance(origin, (int, float)):
        change_browser_state("edited", lambda part: (
            [part.pop(key) for key in list(part)[:-40]], part.update({tab["id"]: origin})))


def is_visible(tab):
    ws_url = tab.get("webSocketDebuggerUrl")
    if not ws_url:
        return False
    try:
        # Short timeout on purpose: a tab sitting behind a blocking alert() never answers, and the
        # foreground tab of every other window still does.
        return cdp(ws_url, "Runtime.evaluate",
                   {"expression": "document.visibilityState", "returnByValue": True},
                   timeout=2).get("result", {}).get("value") == "visible"
    except Exception:
        return False


def active_index(tabs):
    """The foreground tab. Exactly one tab of a mapped window reports visibilityState 'visible'."""
    if len(tabs) <= 1:
        return 0
    for index, tab in enumerate(tabs[:8]):
        if is_visible(tab):
            return index
    remembered = remembered_active_id()
    if remembered:
        for index, tab in enumerate(tabs):
            if tab.get("id") == remembered:
                return index
    return 0


def resolve_index(tabs, requested):
    if not tabs:
        raise RuntimeError("No inspectable browser tab is open.")
    if requested is not None and requested >= 0:
        if requested >= len(tabs):
            raise RuntimeError("Browser tab index %d does not exist; inspect mode=tabs and choose a listed index."
                               % requested)
        return requested
    return active_index(tabs)


def session_for(tab):
    ws_url = tab.get("webSocketDebuggerUrl")
    if not ws_url:
        raise RuntimeError("The selected browser tab exposes no debugger endpoint; another client may be attached.")
    return Session(ws_url)


# ── native (GTK) dialog detection ────────────────────────────────────────────────────────────
# Chromium's file chooser is a real GTK3 toplevel owned by the browser process, so it is invisible
# to every DOM/CDP surface. Detecting it is what turns "the agent is silently stuck behind a modal"
# into an actionable instruction.
FILE_CHOOSER_TITLE = re.compile(
    r"(^\s*(open|save|select|choose|upload)\b)|file upload|choose files?|select files?|upload files?", re.I)
# "<page> - Chromium", and the bare "Chromium" a titleless page shows — both are the browser
# window itself, never a dialog. Getting this wrong would report a phantom modal on every click.
BROWSER_WINDOW_TITLE = re.compile(r"(-\s*chromium(-browser)?\s*$)|(^\s*chromium(-browser)?\s*$)", re.I)


def run_x11(args, timeout=5):
    environment = dict(os.environ)
    environment.setdefault("DISPLAY", ":1")
    try:
        finished = subprocess.run(args, capture_output=True, text=True, timeout=timeout, env=environment)
        return finished.stdout.strip() if finished.returncode == 0 else ""
    except Exception:
        return ""


# xdotool resolves X keysym names, which are case-sensitive ("Return", not "enter").
XDO_KEY_NAMES = {
    "enter": "Return", "return": "Return", "tab": "Tab", "escape": "Escape", "esc": "Escape",
    "backspace": "BackSpace", "delete": "Delete", "del": "Delete", "insert": "Insert",
    "home": "Home", "end": "End", "pageup": "Prior", "page_up": "Prior", "pagedown": "Next",
    "page_down": "Next", "left": "Left", "right": "Right", "up": "Up", "down": "Down",
    "arrowleft": "Left", "arrowright": "Right", "arrowup": "Up", "arrowdown": "Down",
    "shift": "shift", "ctrl": "ctrl", "control": "ctrl", "alt": "alt", "option": "alt",
    "super": "super", "win": "super", "meta": "super",
    "cmd": "ctrl", "command": "ctrl",  # an agent thinking in Mac chords means Ctrl in a GTK dialog
    "space": "space", "spacebar": "space",
}
XDO_CHAR_KEYSYMS = {
    " ": "space", "/": "slash", ".": "period", ",": "comma", "-": "minus", "=": "equal",
    ";": "semicolon", "'": "apostrophe", "[": "bracketleft", "]": "bracketright",
    "\\": "backslash", "`": "grave", "+": "plus",
}


def xdo_chord(chord):
    parts = [part.strip() for part in re.split(r"\+(?!$)", (chord or "").strip()) if part.strip()]
    if not parts:
        raise ValueError("press requires key (for example Enter, Escape, Tab, or ctrl+a).")
    names = []
    for part in parts:
        lowered = part.lower()
        if lowered in XDO_KEY_NAMES:
            names.append(XDO_KEY_NAMES[lowered])
        elif re.match(r"^f([1-9]|1[0-2])$", lowered):
            names.append(lowered.upper())
        elif len(part) == 1:
            # In a chord "A" would add Shift by itself: Ctrl+A means ctrl+a.
            names.append(XDO_CHAR_KEYSYMS.get(part, part.lower() if len(parts) > 1 else part))
        else:
            raise ValueError("Unknown key '%s' for the native dialog." % part[:40])
    return "+".join(names)


def run_x11_checked(args, timeout=5):
    """Like run_x11, but reports failure. xdotool can exit 0 after printing "No such key name"
    for a key it ignored, and that must not be reported as a completed press."""
    environment = dict(os.environ)
    environment.setdefault("DISPLAY", ":1")
    try:
        finished = subprocess.run(args, capture_output=True, text=True, timeout=timeout, env=environment)
    except Exception as ex:
        return False, str(ex)
    error = (finished.stderr or "").strip()
    if finished.returncode != 0 or "no such key" in error.lower():
        return False, error or "exit code %d" % finished.returncode
    return True, (finished.stdout or "").strip()


def detect_native_dialog():
    """Any mapped Chromium-owned toplevel that is not the browser window itself is a native
    dialog. wmctrl gives class+title in one call; xdotool is the fallback."""
    windows = []
    for line in run_x11(["wmctrl", "-lx"]).splitlines():
        parts = line.split(None, 4)
        if len(parts) < 5:
            continue
        window_id, window_class, title = parts[0], parts[2], parts[4].strip()
        if "chrom" not in window_class.lower():
            continue
        if not title or BROWSER_WINDOW_TITLE.search(title):
            continue
        windows.append({"id": window_id, "title": title[:200],
                        "kind": "file-chooser" if FILE_CHOOSER_TITLE.search(title) else "dialog"})
    if not windows:
        for window_id in run_x11(["xdotool", "search", "--onlyvisible", "--class", "chromium"]).split()[:40]:
            title = run_x11(["xdotool", "getwindowname", window_id])
            if not title or BROWSER_WINDOW_TITLE.search(title):
                continue
            windows.append({"id": window_id, "title": title[:200],
                            "kind": "file-chooser" if FILE_CHOOSER_TITLE.search(title) else "dialog"})
    return {"open": bool(windows), "fileChooser": any(w["kind"] == "file-chooser" for w in windows),
            "windows": windows[:8]}


def do_dialog(payload):
    """Dialog state plus, optionally, activation and container-side validation of the files the
    caller is about to attach. One exec answers everything the upload flow needs to decide."""
    state = detect_native_dialog()
    if payload.get("activate") and state["windows"]:
        target = next((w for w in state["windows"] if w["kind"] == "file-chooser"), state["windows"][0])
        run_x11(["wmctrl", "-ia", target["id"]])
        run_x11(["xdotool", "windowactivate", "--sync", target["id"]], timeout=3)
        run_x11(["xdotool", "windowraise", target["id"]], timeout=3)
        state["activated"] = target
        time.sleep(0.2)
    files = []
    for path in (payload.get("paths") or [])[:16]:
        entry = {"path": path, "exists": os.path.isfile(path)}
        if entry["exists"]:
            entry["size"] = os.path.getsize(path)
            entry["readable"] = os.access(path, os.R_OK)
        files.append(entry)
    if files:
        state["files"] = files
    return state


# ── navigation and tab hygiene ───────────────────────────────────────────────────────────────
def accept_beforeunload(session, event):
    if event.get("method") != "Page.javascriptDialogOpening":
        return
    if (event.get("params") or {}).get("type") == "beforeunload":
        session.send("Page.handleJavaScriptDialog", {"accept": True})


def wait_ready(session, budget_seconds=15):
    deadline = time.time() + budget_seconds
    state = "unknown"
    while time.time() < deadline:
        try:
            state = session.evaluate("document.readyState", timeout=5)
        except Exception:
            state = "unknown"
        if state in ("interactive", "complete"):
            return state
        time.sleep(0.25)
    return state


# Runs in the page itself: React keeps its own record on each input it controls, and only the page's
# world shows it. Labels are reported, never what the fields hold.
UNSAVED_INPUT_JS = r"""
((edited) => {
  const touched = edited || !!(navigator.userActivation && navigator.userActivation.hasBeenActive);
  const found = [], add = text => { if (found.length < 6 && !found.includes(text)) found.push(text); };
  const nameOf = el => {
    const label = el.labels && el.labels[0] ? el.labels[0].innerText : '';
    return '"' + String(label || el.getAttribute('aria-label') || el.getAttribute('placeholder') || el.getAttribute('name') ||
      el.id || el.tagName.toLowerCase()).replace(/\s+/g, ' ').trim().slice(0, 60) + '"';
  };
  const text = ['', 'text', 'email', 'tel', 'url', 'password', 'number', 'date', 'time', 'datetime-local', 'month', 'week', 'color', 'range'];
  const machine = /captcha|csrf|xsrf|token|nonce|honeypot/i;
  let visited = 0;
  const visit = root => {
    for (const el of root.querySelectorAll('*')) {
      if (++visited > 60000) return;
      if (el.shadowRoot) visit(el.shadowRoot);
      const tag = el.tagName, type = (el.getAttribute('type') || '').toLowerCase();
      if (tag === 'IFRAME') { try { if (el.contentDocument) visit(el.contentDocument); } catch (_) {} continue; }
      if (tag === 'INPUT' && type === 'file') { if (el.files && el.files.length) add('a chosen file in ' + nameOf(el)); continue; }
      if (!touched) continue;
      const search = type === 'search' || el.getAttribute('role') === 'searchbox' || !!(el.closest && el.closest('[role=search]'));
      if (search || machine.test((el.getAttribute('name') || '') + ' ' + el.id)) continue;
      const inForm = edited || !!(el.form && el.form.querySelector('[type=submit],button:not([type=button])'));
      if (tag === 'TEXTAREA' || (tag === 'INPUT' && text.includes(type || 'text'))) {
        // A framework that controls the field writes what was typed into the default as well.
        if (el.value !== el.defaultValue || (el._valueTracker && el.value.trim() && !el.readOnly && !el.disabled)) add(nameOf(el));
      } else if (tag === 'INPUT' && (type === 'checkbox' || type === 'radio')) {
        if (inForm && el.checked !== el.defaultChecked) add(nameOf(el));
      } else if (tag === 'SELECT') {
        const preset = Array.from(el.options).some(x => x.defaultSelected);
        if (inForm && (preset ? Array.from(el.options).some(x => x.selected !== x.defaultSelected)
            : el.multiple ? el.selectedIndex >= 0 : el.selectedIndex > 0)) add(nameOf(el));
      } else if (el.isContentEditable && !(el.parentElement && el.parentElement.isContentEditable)) {
        if ((el.innerText || '').replace(/[\s\u200b\ufeff]/g, '')) add('written text in ' + nameOf(el));
      }
    }
  };
  visit(document);
  return {found, origin: performance.timeOrigin};
})"""


def running_downloads():
    """Recorded downloads whose file is still growing, as (guid, record)."""
    active = []
    for guid, record in (load_browser_state().get("downloads") or {}).items():
        try:
            if time.time() - os.path.getmtime(os.path.join(record["partial"], guid + ".crdownload")) < 120:
                active.append((guid, record))
        except Exception:
            continue
    return active


def reason_to_keep(tab, session):
    """Why closing this tab by itself would lose something, or None. Not knowing is a reason too."""
    if any(record.get("tabId") == tab.get("id") for _, record in running_downloads()):
        return "a download is running"
    origin = (load_browser_state().get("edited") or {}).get(tab.get("id"))
    try:
        # The record only counts for the document that was edited, not for what the tab shows since.
        edited = origin is not None and session.evaluate("performance.timeOrigin", timeout=3) == origin
        found = list((session.evaluate(UNSAVED_INPUT_JS + "(%s)" % json.dumps(edited), timeout=8) or {}).get("found") or [])
    except PageCrashed:
        return None
    except Exception:
        return "it is not answering, so it could not be checked for unsaved input"
    for target in list_targets():
        if target.get("type") == "iframe" and target.get("parentId") == tab.get("id") and target.get("webSocketDebuggerUrl"):
            try:
                value = cdp(target["webSocketDebuggerUrl"], "Runtime.evaluate",
                            {"expression": UNSAVED_INPUT_JS + "(%s)" % json.dumps(edited), "returnByValue": True}, timeout=5)
                found.extend(((value.get("result") or {}).get("value") or {}).get("found") or [])
            except Exception:
                continue
    return "unsaved input: " + ", ".join(found[:6]) if found else None


def close_unattended(tab):
    """Closes a tab nobody asked to close. (closed, why it was kept)."""
    if is_blank(tab.get("url")):
        http_json("/json/close/" + urllib.parse.quote(tab.get("id") or "", safe=""))
        return True, None
    session = session_for(tab)
    try:
        session.send("Inspector.enable")
        try:
            session.call("Page.enable", timeout=4)
        except PageCrashed:
            pass
        except Exception:
            return False, "it is not answering, so it could not be checked for unsaved input"
        reason = reason_to_keep(tab, session)
        if reason:
            return False, reason
        # Page.close lets the page object. A page that asks "Leave site?" is holding something.
        session.send("Page.close")
        deadline = time.time() + 4
        while time.time() < deadline:
            asked = session.wait_event(lambda e: e.get("method") == "Page.javascriptDialogOpening", 0.2)
            if asked:
                session.call("Page.handleJavaScriptDialog", {"accept": False}, timeout=5)
                return False, "the page asks before it is left (unsaved changes)"
            if not any(other.get("id") == tab.get("id") for other in list_tabs()):
                return True, None
        return False, "it did not close"
    finally:
        session.close()


def prune_tabs(max_tabs, active_id, keep_urls=()):
    """Blank tabs, then duplicates, then least-recently-active tabs over the cap. /json/list is
    ordered most-recently-active first, so the tail is the coldest. The active tab, the last
    remaining tab and a tab holding unsaved input or a running download are never closed.
    Returns (closed, survivors, kept): kept names the tabs that would have been closed, and why not."""
    survivors = list_tabs()
    closed = []
    kept = []
    refused = set()

    def drop(tab):
        if len(survivors) <= 1 or tab.get("id") == active_id or (tab.get("url") or "") in keep_urls \
                or tab.get("id") in refused:
            return False
        described = {"title": (tab.get("title") or "")[:120], "url": (tab.get("url") or "")[:300]}
        try:
            done, reason = close_unattended(tab)
        except Exception:
            done, reason = False, None
        if not done:
            refused.add(tab.get("id"))
            if reason:
                kept.append(dict(described, reason=reason))
            return False
        survivors.remove(tab)
        closed.append(described)
        return True

    for tab in list(survivors):
        if is_blank(tab.get("url")):
            drop(tab)
    seen = set()
    for tab in list(survivors):
        url = tab.get("url") or ""
        if url in seen:
            drop(tab)
        else:
            seen.add(url)
    for tab in list(reversed(survivors)):
        if len(survivors) <= max_tabs:
            break
        drop(tab)
    return closed, survivors, kept


def do_navigate(payload):
    url = (payload.get("url") or "").strip()
    if not re.match(r"^https?://", url, re.I):
        raise RuntimeError("navigate requires an absolute http(s) URL.")
    tabs = list_tabs()
    reused = False
    target_id = ""
    ready = "unknown"
    if payload.get("newTab") or not tabs:
        created = http_json("/json/new?" + urllib.parse.quote(url, safe=""), method="PUT", timeout=10)
        target_id = created.get("id") or ""
        for _ in range(24):
            tabs = list_tabs()
            if any(tab.get("id") == target_id for tab in tabs):
                break
            time.sleep(0.25)
    else:
        index = resolve_index(tabs, payload.get("tabIndex"))
        target_id = tabs[index].get("id") or ""
        session = session_for(tabs[index])
        try:
            session.send("Inspector.enable")
            try:
                session.call("Page.enable")
            except PageCrashed:
                pass  # opening a page is how a crashed tab comes back
            watch = NetworkWatch.start(session)
            # Leaving a page with a half-filled form raises "Leave site?" (beforeunload). Navigating
            # away is exactly what was asked for, so confirm it. Left unanswered, the navigation
            # hangs, and because no later session can see a dialog opened before it attached,
            # every subsequent action on the tab stalls behind it.
            session.on_event = accept_beforeunload
            result = session.call("Page.navigate", {"url": url}, timeout=30)
            if result.get("errorText"):
                raise RuntimeError("Navigation failed: %s" % result["errorText"])
            try:
                session.call("Page.bringToFront", timeout=5)
            except Exception:
                pass
            ready = wait_ready(session)
            if watch:
                watch.leave_for_next_call(tabs[index])
        finally:
            session.close()
        reused = True
    remember_active(target_id)

    max_tabs = int(payload.get("maxTabs") or 0)
    closed, kept = [], []
    tabs = list_tabs()
    if max_tabs > 0:
        closed, tabs, kept = prune_tabs(max_tabs, target_id, keep_urls=tuple(payload.get("keepUrls") or ()))
    current = next((tab for tab in tabs if tab.get("id") == target_id), None) or (tabs[0] if tabs else {})
    return {"navigated": url, "reusedTab": reused, "readyState": ready,
            "url": current.get("url"), "title": current.get("title"),
            "tabIndex": next((i for i, tab in enumerate(tabs) if tab.get("id") == target_id), 0),
            "tabCount": len(tabs), "closedTabs": closed, "keptTabs": kept,
            "nativeDialog": detect_native_dialog()}


def do_closetabs(payload):
    tabs = list_tabs()
    if not tabs:
        return {"tabCount": 0, "closedTabs": [], "keptTabs": []}
    index = resolve_index(tabs, payload.get("keepIndex"))
    active_id = tabs[index].get("id") or ""
    remember_active(active_id)
    closed, survivors, kept = prune_tabs(max(1, int(payload.get("maxTabs") or 6)), active_id,
                                   keep_urls=tuple(payload.get("keepUrls") or ()))
    return {"keptTab": {"title": tabs[index].get("title"), "url": tabs[index].get("url")},
            "closedTabs": closed, "keptTabs": kept, "tabCount": len(survivors)}


# ── file-input upload ────────────────────────────────────────────────────────────────────────
def collect_file_inputs(session, roots=None):
    """Every <input type=file> in the tab, including ones inside iframes, shadow roots and the
    display:none inputs that styled upload buttons actually drive. The pierced DOM tree is walked
    in Python because DOM.querySelectorAll does not cross those boundaries. When `roots` is a list,
    every document and shadow root met on the way is appended so a CSS selector can be applied
    inside each of them."""
    document = session.call("DOM.getDocument", {"depth": -1, "pierce": True}, timeout=30)
    found = []

    def walk(node, depth=0):
        if depth > 64 or not isinstance(node, dict):
            return
        if roots is not None and node.get("nodeName") in ("#document", "#document-fragment") and node.get("nodeId"):
            roots.append(node["nodeId"])
        if node.get("nodeName") == "INPUT":
            attributes = node.get("attributes") or []
            pairs = dict(zip(attributes[0::2], attributes[1::2]))
            if (pairs.get("type") or "").lower() == "file":
                found.append({
                    "nodeId": node.get("nodeId"),
                    "name": pairs.get("name") or pairs.get("id") or pairs.get("aria-label") or "",
                    "accept": (pairs.get("accept") or "")[:200],
                    "multiple": "multiple" in pairs,
                })
        for child in node.get("children") or []:
            walk(child, depth + 1)
        if node.get("contentDocument"):
            walk(node["contentDocument"], depth + 1)
        for shadow_root in node.get("shadowRoots") or []:
            walk(shadow_root, depth + 1)
        if node.get("templateContent"):
            walk(node["templateContent"], depth + 1)

    walk(document.get("root") or {})
    return found


def describe_input(session, node_id):
    resolved = session.call("DOM.resolveNode", {"nodeId": node_id})
    object_id = (resolved.get("object") or {}).get("objectId")
    if not object_id:
        return {}
    result = session.call("Runtime.callFunctionOn", {
        "objectId": object_id,
        "returnByValue": True,
        "functionDeclaration": "function(){return {count:this.files?this.files.length:0,"
                               "names:this.files?Array.prototype.map.call(this.files,function(f){return f.name;}):[],"
                               "name:this.name||this.id||'',accept:this.accept||'',multiple:!!this.multiple,"
                               "disabled:!!this.disabled};}",
    })
    return ((result.get("result") or {}).get("value")) or {}


def do_upload(payload):
    paths = [str(path) for path in (payload.get("paths") or []) if str(path or "").strip()]
    verify_only = bool(payload.get("verifyOnly"))
    if not verify_only:
        if not paths:
            raise RuntimeError("upload requires at least one absolute container file path.")
        missing = [path for path in paths if not os.path.isfile(path)]
        if missing:
            raise RuntimeError("File not found inside the desktop container: %s" % ", ".join(missing))
    tabs = list_tabs()
    index = resolve_index(tabs, payload.get("tabIndex"))
    if not verify_only and isinstance(payload.get("trigger"), dict) and payload["trigger"]:
        return intercept_upload(tabs, index, paths, payload)
    session = session_for(tabs[index])
    try:
        session.call("DOM.enable")
        session.call("Runtime.enable")
        roots = []
        inputs = collect_file_inputs(session, roots)
        css = str(payload.get("css") or "").strip()
        if css and inputs and not verify_only:
            matched = set()
            for root in roots[:200]:
                try:
                    matched.update(session.call("DOM.querySelectorAll", {"nodeId": root, "selector": css},
                                                timeout=8).get("nodeIds") or [])
                except Exception:
                    continue
            inputs = [item for item in inputs if item["nodeId"] in matched]
            if not inputs:
                raise RuntimeError("No <input type=file> matches the selector %s." % bounded_text(css, 200))
        if not inputs:
            raise RuntimeError(
                "This page has no <input type=file> in its document — its upload button builds one on "
                "the fly (or uses a native picker). Call computer_upload_file again with 'trigger' set to "
                "that upload button (ref/name/text/css): the tool clicks it itself and catches the file "
                "request before any native dialog opens.")
        if verify_only:
            states = []
            for candidate in inputs[:12]:
                state = describe_input(session, candidate["nodeId"])
                if state:
                    states.append(state)
            return {"verified": True, "inputs": states, "fileInputCount": len(inputs),
                    "attached": sum(int(state.get("count") or 0) for state in states),
                    "url": tabs[index].get("url"), "title": tabs[index].get("title"), "tabIndex": index}

        wanted = (payload.get("name") or "").strip().lower()
        candidates = [item for item in inputs if wanted in (item["name"] or "").lower()] if wanted else list(inputs)
        if not candidates:
            raise RuntimeError("No file input matched name='%s'. Available inputs: %s"
                               % (wanted, json.dumps([item["name"] for item in inputs][:12])))
        occurrence = max(0, int(payload.get("occurrence") or 0))
        if occurrence >= len(candidates):
            raise RuntimeError("Occurrence %d does not exist; %d matching file input(s) on this page."
                               % (occurrence, len(candidates)))
        chosen = candidates[occurrence]
        if len(paths) > 1 and not chosen.get("multiple"):
            raise RuntimeError("The selected file input does not accept multiple files; attach one path.")
        session.call("DOM.setFileInputFiles", {"files": paths, "nodeId": chosen["nodeId"]}, timeout=90)
        state = describe_input(session, chosen["nodeId"])
        mark_edited(session, tabs[index])
        return {"attached": state.get("count", 0), "files": state.get("names", []),
                "input": {"name": state.get("name") or chosen["name"], "accept": state.get("accept"),
                          "multiple": state.get("multiple"), "disabled": state.get("disabled")},
                "fileInputCount": len(inputs), "tabIndex": index,
                "url": tabs[index].get("url"), "title": tabs[index].get("title")}
    finally:
        session.close()


# ── structured, non-visual browser control ───────────────────────────────────────────────────
# This surface intentionally operates the same visible/authenticated Chromium target as the
# existing inspector. It does not expose cookies, storage, request bodies, or input values.

SENSITIVE_URL_KEY = re.compile(
    r"(^|[_-])(authorization|auth|code|credential|key|nonce|password|secret|session|signature|token)([_-]|$)",
    re.I)
REF_PREFIX = "kref1_"
MAX_CONTROL_SCAN = 2400
MAX_FRAMES = 64


def bounded_text(value, limit):
    value = "" if value is None else str(value)
    return value if len(value) <= limit else value[:limit] + "…"


def safe_url(value, limit=1200):
    """Keep URLs useful without returning obvious bearer material in query/fragment fields."""
    value = bounded_text(value or "", limit * 2)
    try:
        parsed = urllib.parse.urlsplit(value)
        # User-info is rarely useful to an agent and can contain a literal username/password.
        hostname = parsed.hostname or ""
        if ":" in hostname and not hostname.startswith("["):
            hostname = "[" + hostname + "]"
        netloc = hostname
        if parsed.port is not None:
            netloc += ":" + str(parsed.port)
        if parsed.username is not None or parsed.password is not None:
            netloc = "<redacted>@" + netloc
        query = []
        for key, item in urllib.parse.parse_qsl(parsed.query, keep_blank_values=True):
            query.append((key, "<redacted>" if SENSITIVE_URL_KEY.search(key) else bounded_text(item, 300)))
        fragment = parsed.fragment
        if fragment and ("=" in fragment or "&" in fragment):
            fragment_items = []
            for key, item in urllib.parse.parse_qsl(fragment, keep_blank_values=True):
                fragment_items.append((key, "<redacted>" if SENSITIVE_URL_KEY.search(key)
                                       else bounded_text(item, 300)))
            fragment = urllib.parse.urlencode(fragment_items)
        rebuilt = urllib.parse.urlunsplit((
            parsed.scheme, netloc, parsed.path,
            urllib.parse.urlencode(query), fragment))
        return bounded_text(rebuilt, limit)
    except Exception:
        # Even malformed URLs must not fall back to echoing obvious credentials verbatim.
        fallback = re.sub(r"(?i)(?<=://)[^/@\s]+@", "<redacted>@", value)
        fallback = re.sub(
            r"(?i)([?&#][^=&#]*(?:authorization|auth|code|credential|key|nonce|password|"
            r"secret|session|signature|token)[^=&#]*=)[^&#]*",
            r"\1<redacted>", fallback)
        return bounded_text(fallback, limit)


def control_signature(item):
    material = json.dumps([
        item.get("tag") or "", item.get("role") or "", item.get("name") or "",
        item.get("type") or "", item.get("id") or "", item.get("htmlName") or "",
        item.get("label") or "", item.get("placeholder") or "", item.get("testId") or "",
    ], ensure_ascii=False, separators=(",", ":"))
    return hashlib.sha256(material.encode("utf-8", "replace")).hexdigest()[:20]


def encode_ref(tab_id, frame_id, endpoint_id, path, signature):
    body = {
        "v": 1, "tab": tab_id or "", "frame": frame_id or "",
        "endpoint": endpoint_id or tab_id or "", "path": path, "sig": signature,
    }
    raw = json.dumps(body, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    return REF_PREFIX + base64.urlsafe_b64encode(raw).decode("ascii").rstrip("=")


def decode_ref(value):
    if not isinstance(value, str) or not value.startswith(REF_PREFIX) or len(value) > 8192:
        raise ValueError("The control ref is malformed; inspect mode=controls and use a returned ref.")
    encoded = value[len(REF_PREFIX):]
    encoded += "=" * ((4 - len(encoded) % 4) % 4)
    try:
        body = json.loads(base64.urlsafe_b64decode(encoded.encode("ascii")).decode("utf-8"))
    except Exception as ex:
        raise ValueError("The control ref could not be decoded; inspect mode=controls again.") from ex
    path = body.get("path")
    if body.get("v") != 1 or not isinstance(path, list) or len(path) > 160 \
            or any(not isinstance(part, int) or part < -1 or part > 1000000 for part in path):
        raise ValueError("The control ref is invalid or from an unsupported helper version.")
    return body


def error_result(code, message, **details):
    result = {"ok": False, "error": {"code": code, "message": bounded_text(message, 1200)}}
    for key, value in details.items():
        if value is not None:
            result["error"][key] = value
    return result


def flatten_frame_tree(frame_tree, depth=0, output=None):
    output = output if output is not None else []
    if not isinstance(frame_tree, dict) or len(output) >= MAX_FRAMES:
        return output
    frame = frame_tree.get("frame") or {}
    if frame.get("id"):
        output.append({
            "id": frame.get("id"), "url": frame.get("url") or "",
            "name": frame.get("name") or "", "depth": depth,
        })
    for child in frame_tree.get("childFrames") or []:
        flatten_frame_tree(child, depth + 1, output)
    return output


def isolated_worlds(session, tab):
    """One isolated execution world per frame. Page.createIsolatedWorld crosses normal
    same-origin boundaries. Site-isolated OOPIF targets are used as a bounded fallback."""
    session.call("Page.enable")
    session.call("Runtime.enable")
    tree = session.call("Page.getFrameTree").get("frameTree") or {}
    frames = flatten_frame_tree(tree)
    targets = {item.get("id"): item for item in list_targets()
               if item.get("type") == "iframe" and item.get("id")}
    worlds = []
    warnings = []
    for frame in frames[:MAX_FRAMES]:
        try:
            made = session.call("Page.createIsolatedWorld", {
                "frameId": frame["id"],
                "worldName": "klive-structured-control",
                "grantUniveralAccess": False,
            })
            context_id = made.get("executionContextId")
            if not context_id:
                raise RuntimeError("no execution context id")
            worlds.append({
                **frame, "session": session, "contextId": context_id,
                "endpointId": tab.get("id"), "owned": False,
            })
            continue
        except Exception as primary_error:
            target = targets.get(frame["id"])
            if not target or not target.get("webSocketDebuggerUrl"):
                warnings.append("Frame %s could not be inspected in an isolated world: %s"
                                % (frame["id"], bounded_text(primary_error, 180)))
                continue
            child = None
            try:
                child = Session(target["webSocketDebuggerUrl"])
                child.call("Runtime.enable")
                worlds.append({
                    **frame, "session": child, "contextId": None,
                    "endpointId": target.get("id"), "owned": True,
                })
            except Exception as fallback_error:
                if child:
                    child.close()
                warnings.append("Cross-origin frame %s was unavailable: %s"
                                % (frame["id"], bounded_text(fallback_error, 180)))
    return worlds, warnings


def close_owned_worlds(worlds):
    closed = set()
    for world in worlds:
        child = world.get("session")
        if world.get("owned") and child is not None and id(child) not in closed:
            closed.add(id(child))
            child.close()


# Functions live in an isolated JavaScript world, so page scripts cannot monkey-patch the helper's
# Array/String prototypes. Paths are child indexes with -1 marking entry into an open shadow root.
CONTROL_LIBRARY = r"""
const __norm = value => String(value == null ? '' : value).replace(/\s+/g, ' ').trim().toLowerCase();
const __clip = (value, max) => {
  value = String(value == null ? '' : value).replace(/\s+/g, ' ').trim();
  return value.length <= max ? value : value.slice(0, max) + '…';
};
const __rootFor = el => el && el.getRootNode ? el.getRootNode() : document;
const __labelText = label => {
  // Not the options of a list inside it: "Country", and not "Country France United Kingdom".
  if (!label.querySelector('select,textarea,[role=listbox]')) return label.innerText || label.textContent || '';
  const words = label.cloneNode(true);
  for (const inner of words.querySelectorAll('select,textarea,[role=listbox],script,style')) inner.remove();
  return words.textContent || '';
};
const __label = el => {
  try {
    const direct = el.labels ? Array.from(el.labels).map(__labelText).join(' ') : '';
    if (direct.trim()) return __clip(direct, 240);
    const parent = el.closest && el.closest('label');
    if (parent) return __clip(__labelText(parent), 240);
    const id = el.getAttribute && el.getAttribute('id');
    const root = __rootFor(el);
    if (id && root && root.querySelector) {
      const escaped = globalThis.CSS && CSS.escape ? CSS.escape(id) : id.replace(/["\\]/g, '\\$&');
      const found = root.querySelector('label[for="' + escaped + '"]');
      if (found) return __clip(__labelText(found), 240);
    }
  } catch (_) {}
  return '';
};
const __role = el => {
  const explicit = (el.getAttribute('role') || '').trim().split(/\s+/)[0];
  if (explicit) return explicit.toLowerCase();
  const tag = el.tagName.toLowerCase();
  const type = (el.getAttribute('type') || '').toLowerCase();
  if (tag === 'button' || (tag === 'input' && ['button','submit','reset','image'].includes(type))) return 'button';
  if (tag === 'a' && el.hasAttribute('href')) return 'link';
  if (tag === 'select') return el.multiple ? 'listbox' : 'combobox';
  if (tag === 'textarea') return 'textbox';
  if (tag === 'input') {
    if (type === 'checkbox') return 'checkbox';
    if (type === 'radio') return 'radio';
    if (type === 'range') return 'slider';
    if (type === 'number') return 'spinbutton';
    if (type === 'search') return 'searchbox';
    if (!['button','submit','reset','image','file','hidden','color'].includes(type)) return 'textbox';
  }
  if (tag === 'summary') return 'button';
  if (/^h[1-6]$/.test(tag)) return 'heading';
  if (tag === 'img' && el.getAttribute('alt')) return 'img';
  if (tag === 'option') return 'option';
  return '';
};
const __editable = el => {
  const tag = el.tagName.toLowerCase();
  const type = (el.getAttribute('type') || '').toLowerCase();
  return tag === 'textarea' || (tag === 'input' && !['button','submit','reset','image','checkbox',
    'radio','range','file','hidden','color'].includes(type)) || el.isContentEditable;
};
const __name = el => {
  const labelled = (el.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean).map(id => {
    const root = __rootFor(el);
    const found = (root && root.getElementById ? root.getElementById(id) : null) || document.getElementById(id);
    return found ? (found.innerText || found.textContent || '') : '';
  }).join(' ');
  const label = __label(el);
  const tag = el.tagName.toLowerCase();
  const type = (el.getAttribute('type') || '').toLowerCase();
  const safeButtonLabel = tag === 'input' && ['button','submit','reset'].includes(type)
    ? el.getAttribute('value') || '' : '';
  const safeText = __editable(el) || tag === 'select' ? '' : (el.innerText || el.textContent || '');
  return __clip(el.getAttribute('aria-label') || labelled || label || el.getAttribute('alt') ||
    safeText || el.getAttribute('placeholder') || el.getAttribute('title') || safeButtonLabel ||
    el.getAttribute('name') || '', 300);
};
const __text = el => __editable(el) || el.tagName.toLowerCase() === 'select'
  ? '' : __clip(el.innerText || el.textContent || '', 400);
const __ancestorHidden = el => {
  let current = el;
  for (let depth = 0; current && depth < 80; depth++) {
    if (current.nodeType === 1) {
      const style = getComputedStyle(current);
      if (style.display === 'none' || style.visibility === 'hidden' || style.visibility === 'collapse' ||
          Number(style.opacity || 1) <= 0 || current.hidden || current.inert ||
          current.getAttribute('aria-hidden') === 'true') return true;
    }
    const root = current.getRootNode && current.getRootNode();
    current = current.parentElement || (root && root.host) || null;
  }
  return false;
};
const __visibility = el => {
  const rect = el.getBoundingClientRect();
  const rendered = rect.width > 1 && rect.height > 1 && !__ancestorHidden(el);
  const inViewport = rendered && rect.bottom > 0 && rect.right > 0 &&
    rect.top < innerHeight && rect.left < innerWidth;
  let clipped = {left: Math.max(0, rect.left), top: Math.max(0, rect.top),
    right: Math.min(innerWidth, rect.right), bottom: Math.min(innerHeight, rect.bottom)};
  let current = el.parentElement;
  for (let depth = 0; current && depth < 60; depth++, current = current.parentElement) {
    const style = getComputedStyle(current);
    if (/(auto|scroll|hidden|clip)/.test(style.overflow + style.overflowX + style.overflowY)) {
      const box = current.getBoundingClientRect();
      clipped.left = Math.max(clipped.left, box.left); clipped.top = Math.max(clipped.top, box.top);
      clipped.right = Math.min(clipped.right, box.right); clipped.bottom = Math.min(clipped.bottom, box.bottom);
    }
  }
  const hitVisible = inViewport && clipped.right - clipped.left > 1 && clipped.bottom - clipped.top > 1;
  return {rendered, inViewport: hitVisible, rect};
};
const __disabled = el => {
  try { if (el.matches(':disabled')) return true; } catch (_) {}
  if (el.disabled || el.getAttribute('aria-disabled') === 'true') return true;
  let parent = el.parentElement;
  for (let i = 0; parent && i < 30; i++, parent = parent.parentElement)
    if (parent.getAttribute('aria-disabled') === 'true' || parent.inert) return true;
  return false;
};
const __testId = el => el.getAttribute('data-testid') || el.getAttribute('data-test') ||
  el.getAttribute('data-cy') || '';
const __candidate = el => {
  const tag = el.tagName.toLowerCase();
  const type = (el.getAttribute('type') || '').toLowerCase();
  if (tag === 'input' && type === 'hidden') return false;
  return ['button','input','select','textarea','a','summary','label','option'].includes(tag) ||
    /^h[1-6]$/.test(tag) || !!el.getAttribute('role') || el.isContentEditable ||
    el.tabIndex >= 0 || el.hasAttribute('onclick') || !!__testId(el);
};
const __matchText = (actual, wanted, exact) => {
  actual = __norm(actual); wanted = __norm(wanted);
  return !wanted || (exact ? actual === wanted : actual.includes(wanted));
};
let __cssError = '';
const __match = (el, q) => {
  q = q || {};
  const exact = q.exact === true;
  if (q.css) {
    try { if (!el.matches(q.css)) return false; }
    catch (error) { __cssError = String(error && error.message || error); return false; }
  }
  // Cheap filters first; name and text read innerText, which costs the whole subtree.
  if (q.tag && __norm(el.tagName.toLowerCase()) !== __norm(q.tag)) return false;
  if (q.role && __norm(__role(el)) !== __norm(q.role)) return false;
  if (q.testId && !__matchText(__testId(el), q.testId, exact)) return false;
  if (q.placeholder && !__matchText(el.getAttribute('placeholder') || '', q.placeholder, exact)) return false;
  const name = q.name || q.text ? __name(el) : '';
  if (q.name && !__matchText(name, q.name, exact)) return false;
  if (q.text && !__matchText(__text(el) || name, q.text, exact)) return false;
  if (q.label && !__matchText(__label(el), q.label, exact)) return false;
  return true;
};
const __meta = (el, path) => {
  const visibility = __visibility(el), rect = visibility.rect;
  const tag = el.tagName.toLowerCase(), type = (el.getAttribute('type') || '').toLowerCase();
  const editable = __editable(el);
  let hasValue = false;
  try {
    hasValue = tag === 'input' && type === 'file' ? !!(el.files && el.files.length) :
      editable ? !!(el.isContentEditable ? el.textContent : el.value) : false;
  } catch (_) {}
  const options = tag === 'select' ? Array.from(el.options || []).slice(0, 80).map((option, index) => ({
    index, text: __clip(option.textContent || option.label || '', 180),
    selected: !!option.selected, disabled: !!option.disabled
  })) : undefined;
  return {
    tag, role: __role(el), name: __name(el), text: __text(el), label: __label(el),
    placeholder: __clip(el.getAttribute('placeholder') || '', 200),
    testId: __clip(__testId(el), 160), type, id: __clip(el.id || '', 160),
    htmlName: __clip(el.getAttribute('name') || '', 160),
    visible: visibility.rendered, inViewport: visibility.inViewport,
    disabled: __disabled(el), readonly: !!el.readOnly || el.getAttribute('aria-readonly') === 'true',
    required: !!el.required || el.getAttribute('aria-required') === 'true',
    checked: typeof el.checked === 'boolean' ? !!el.checked :
      (el.getAttribute('aria-checked') == null ? undefined : el.getAttribute('aria-checked') === 'true'),
    expanded: el.getAttribute('aria-expanded') == null ? undefined : el.getAttribute('aria-expanded') === 'true',
    selected: el.getAttribute('aria-selected') == null ? undefined : el.getAttribute('aria-selected') === 'true',
    editable, focused: document.activeElement === el, multiple: !!el.multiple, hasValue,
    href: tag === 'a' ? __clip(el.href || '', 1400) : undefined,
    accept: tag === 'input' && type === 'file' ? __clip(el.accept || '', 240) : undefined,
    attached: tag === 'input' && type === 'file' && el.files ? el.files.length : undefined,
    options,
    bounds: {x: Math.round(rect.x), y: Math.round(rect.y),
      width: Math.round(rect.width), height: Math.round(rect.height)},
    _path: path
  };
};
const __resolvePath = path => {
  let root = document, current = null;
  if (!Array.isArray(path)) return null;
  for (const part of path) {
    if (part === -1) {
      if (!current || !current.shadowRoot) return null;
      root = current.shadowRoot; current = null; continue;
    }
    const children = root && root.children ? root.children : null;
    if (!children || part < 0 || part >= children.length) return null;
    current = children[part]; root = current;
  }
  return current;
};
const __above = found => {
  // The element around this one and the way to it. -1 in a way stands for entering a shadow root.
  const root = found.el.getRootNode && found.el.getRootNode();
  const el = found.el.parentElement || (root && root.host) || null;
  if (!el) return null;
  const path = found.path.slice(0, -1);
  return {el, path: found.el.parentElement ? path : path.slice(0, -1)};
};
const __control = el => {
  const tag = el.tagName.toLowerCase();
  return ['button','input','select','textarea','summary','option','label'].includes(tag) || (tag === 'a' && el.hasAttribute('href')) ||
    ['button','link','menuitem','menuitemcheckbox','menuitemradio','option','tab','checkbox','radio','switch','treeitem',
     'textbox','combobox','searchbox'].includes(el.getAttribute('role') || '') || __editable(el);
};
// Words are in everything around them too, the whole page first of all. What is meant is the innermost element that has
// them, or the button, link or field it is a part of. Shown ones come before hidden copies.
const __meantByWords = (found, query) => {
  const around = new Set();
  for (const one of found)
    for (let at = __above(one); at && !around.has(at.el); at = __above(at)) around.add(at.el);
  found = found.filter(one => !around.has(one.el));
  if (!query.css && !query.tag && !query.role && !query.testId) {
    const seen = new Set();
    found = found.map(one => {
      const words = __text(one.el);
      let same = null;
      for (let at = one, depth = 0; at && depth < 12; at = __above(at), depth++) {
        if (__control(at.el)) return at;
        if (!same && (at.el.hasAttribute('onclick') || at.el.tabIndex >= 0) && __text(at.el) === words) same = at;
      }
      return same || one;
    }).filter(one => !seen.has(one.el) && seen.add(one.el));
  }
  if (found.length < 2 || found.length > 400) return found;
  const shown = new Set(found.filter(one => __visibility(one.el).rendered));
  return found.filter(one => shown.has(one)).concat(found.filter(one => !shown.has(one)));
};
const __collect = (query, limit, onlyMatches) => {
  const items = []; let total = 0; let visited = 0;
  const byWords = onlyMatches && !!(query && (query.name || query.text));
  let found = [];
  const walk = (root, path, depth) => {
    if (!root || depth > 100 || visited > 50000) return;
    const children = Array.from(root.children || []);
    for (let index = 0; index < children.length; index++) {
      if (visited++ > 50000) return;
      const el = children[index], next = path.concat(index);
      // An unfiltered scan only needs the candidate test; matching is skipped entirely.
      if (onlyMatches ? __match(el, query || {}) : __candidate(el)) {
        if (byWords) found.push({el, path: next});
        else {
          total++;
          if (items.length < limit) items.push(__meta(el, next));
        }
      }
      if (el.shadowRoot) walk(el.shadowRoot, next.concat(-1), depth + 1);
      walk(el, next, depth + 1);
    }
  };
  walk(document, [], 0);
  if (byWords) {
    found = __meantByWords(found, query);
    total = found.length;
    for (const one of found.slice(0, limit)) items.push(__meta(one.el, one.path));
  }
  return {items, total, truncated: total > items.length, cssError: __cssError};
};
"""


def js_expression(tail, query=None):
    return "(() => {\n" + CONTROL_LIBRARY + "\nconst __query = " + \
        json.dumps(query or {}, ensure_ascii=False) + ";\n" + tail + "\n})()"


def requested_tab(tabs, payload, decoded=None):
    tab_id = (decoded or {}).get("tab") or payload.get("tabId")
    if tab_id:
        for index, tab in enumerate(tabs):
            if tab.get("id") == tab_id:
                return index, tab
        raise RuntimeError("The referenced browser tab is no longer open; inspect mode=tabs again.")
    requested = payload.get("tabIndex")
    try:
        requested = int(requested) if requested is not None else None
    except (TypeError, ValueError):
        raise RuntimeError("tabIndex must be an integer from inspect mode=tabs.")
    index = resolve_index(tabs, requested)
    return index, tabs[index]


def tab_descriptor(tab, index, active=None):
    return {
        "id": tab.get("id"), "index": index,
        "title": bounded_text(tab.get("title") or "", 300),
        "url": safe_url(tab.get("url") or ""),
        "active": (index == active) if active is not None else None,
        "openerId": tab.get("openerId"),
    }


def javascript_dialog_from_events(session):
    for event in reversed(session.events):
        if event.get("method") == "Page.javascriptDialogOpening":
            params = event.get("params") or {}
            return {
                "open": True, "type": params.get("type"),
                "message": bounded_text(params.get("message") or "", 1000),
                "hasBrowserHandler": bool(params.get("hasBrowserHandler")),
            }
        if event.get("method") == "Page.javascriptDialogClosed":
            return {"open": False}
    return {"open": False}


# Whether a loaded page shows anything at all. A big document is taken to; reading its text is not free.
PAGE_EMPTY_JS = (
    "(()=>{const b=document.body;if(!b)return true;if(b.getElementsByTagName('*').length>400)return false;"
    "if((b.innerText||'').trim())return false;"
    "return !Array.from(b.querySelectorAll('img,video,canvas,svg,iframe,frame,embed,object,input,button,select,textarea'))"
    ".some(x=>{const r=x.getBoundingClientRect();return r.width>2&&r.height>2;});})()")


def page_condition(state, session):
    """Why there is nothing to work with on this page, in a sentence, or None when it looks normal."""
    dialog = state.get("javascriptDialog") or {}
    if getattr(session, "crashed", False):
        return CRASHED_MESSAGE
    if dialog.get("open"):
        return "A JavaScript %s is open and holds the page until it is answered: %s" % (
            dialog.get("type") or "dialog", bounded_text(dialog.get("message") or "", 200))
    if state.get("inspectionError"):
        return ("The page is not answering: it is busy running its own scripts, or a JavaScript dialog opened "
                "earlier is holding it. Wait and look again; if it stays so, use op=reload.")
    url = state.get("url") or ""
    if url.startswith("chrome-error:"):
        return "The browser is showing its own error page: the address could not be opened."
    if is_blank(url):
        return ("This tab is blank (about:blank): no page has been opened in it, or one is only just opening, as after "
                "the computer slept. If there should be a page, use op=wait condition=settled, then look again.")
    if state.get("readyState") in ("loading", "interactive"):
        return "The page is still loading (%s). Use op=wait condition=settled, then look again." % state["readyState"]
    if state.get("empty"):
        return ("The page has loaded but shows nothing: no text, picture or control. Its scripts may still be building it "
                "(op=wait condition=settled), or it failed to start (op=reload).")
    return None


def has_crashed(tab):
    """Asked first where a reading would otherwise wait out its whole time on a dead page."""
    session = session_for(tab)
    try:
        session.send("Inspector.enable")
        session.call("Page.enable", timeout=3)
    except PageCrashed:
        return True
    except Exception:
        pass
    finally:
        session.close()
    return False


def read_page_state(session, tab, index, tabs):
    state = {
        "title": bounded_text(tab.get("title") or "", 300),
        "url": safe_url(tab.get("url") or ""),
        "readyState": "unknown", "visibility": "unknown",
    }
    try:
        value = session.evaluate(
            "(() => ({title:document.title,url:location.href,readyState:document.readyState,"
            "visibility:document.visibilityState,empty:" + PAGE_EMPTY_JS + ",activeElement:(()=>{const x=document.activeElement;"
            "if(!x)return null;const t=(x.tagName||'').toLowerCase();const ty=(x.getAttribute&&x.getAttribute('type')||'').toLowerCase();"
            "return {tag:t,type:ty,role:x.getAttribute&&x.getAttribute('role')||'',"
            "name:x.getAttribute&&x.getAttribute('name')||'',id:x.id||'',"
            "editable:t==='textarea'||(t==='input'&&!['button','submit','reset','checkbox','radio','file','hidden'].includes(ty))||!!x.isContentEditable};})()}))()",
            timeout=4)
        if isinstance(value, dict):
            state.update({
                "title": bounded_text(value.get("title") or state["title"], 300),
                "url": safe_url(value.get("url") or state["url"]),
                "readyState": value.get("readyState") or "unknown",
                "visibility": value.get("visibility") or "unknown",
                "activeElement": value.get("activeElement"),
                "empty": value.get("empty") is True,
            })
    except Exception as ex:
        state["inspectionError"] = bounded_text(ex, 300)
    state["javascriptDialog"] = javascript_dialog_from_events(session)
    state["nativeDialog"] = detect_native_dialog()
    state["tab"] = tab_descriptor(tab, index, active_index(tabs) if tabs else 0)
    state["tabCount"] = len(tabs)
    state["pageCondition"] = page_condition(state, session)
    return state


def locator_from_payload(payload):
    locator = {}
    for key in ("name", "text", "role", "tag", "css", "label", "placeholder", "testId"):
        value = payload.get(key)
        if value is not None and str(value).strip():
            value = str(value).strip()
            maximum = 1200 if key == "css" else 500
            if len(value) > maximum:
                raise ValueError("%s selector is too long (maximum %d characters)." % (key, maximum))
            locator[key] = value
    if payload.get("exact") is True:
        locator["exact"] = True
    return locator


def sanitize_control(item, tab, world):
    clean = {key: value for key, value in item.items() if key != "_path" and value is not None}
    clean["frame"] = {
        "id": world.get("id"), "url": safe_url(world.get("url") or ""),
        "name": bounded_text(world.get("name") or "", 160), "depth": world.get("depth", 0),
    }
    if clean.get("href"):
        clean["href"] = safe_url(clean["href"])
    if isinstance(clean.get("options"), list):
        clean["options"] = clean["options"][:80]
    signature = control_signature(clean)
    clean["ref"] = encode_ref(tab.get("id"), world.get("id"), world.get("endpointId"),
                              item.get("_path") or [], signature)
    return clean


def collect_world(session, tab, world, query, limit, only_matches):
    expression = js_expression(
        "return __collect(__query, %d, %s);" %
        (max(1, min(MAX_CONTROL_SCAN, int(limit))), "true" if only_matches else "false"),
        query)
    raw = world["session"].evaluate_in_context(
        expression, world.get("contextId"), timeout=20, return_by_value=True).get("value")
    raw = raw if isinstance(raw, dict) else {}
    items = []
    for item in raw.get("items") or []:
        if isinstance(item, dict):
            items.append(sanitize_control(item, tab, world))
    return {
        "items": items, "total": int(raw.get("total") or 0),
        "truncated": bool(raw.get("truncated")), "cssError": raw.get("cssError") or "",
    }


def nearby_controls(tab, worlds, locator, limit=8):
    """The visible controls most similar to what the agent was looking for."""
    wanted = " ".join(str(locator.get(key) or "") for key in
                      ("name", "text", "label", "placeholder", "testId")).strip().lower()
    wanted_role = str(locator.get("role") or "").strip().lower()
    wanted_tag = str(locator.get("tag") or "").strip().lower()
    found = []
    for world in worlds:
        try:
            result = collect_world(world["session"], tab, world, {}, 40, False)
        except Exception:
            continue
        found.extend(result["items"])
        if len(found) >= 120:
            break

    def score(item):
        label = " ".join(str(item.get(key) or "") for key in
                         ("name", "text", "label", "placeholder", "testId")).lower()
        points = 0
        if wanted:
            for token in {t for t in re.split(r"\W+", wanted) if len(t) > 2}:
                if token in label:
                    points += 3
        if wanted_role and str(item.get("role") or "").lower() == wanted_role:
            points += 2
        if wanted_tag and str(item.get("tag") or "").lower() == wanted_tag:
            points += 2
        if item.get("visible"):
            points += 1
        if item.get("inViewport"):
            points += 1
        return points

    ranked = sorted(found, key=score, reverse=True)[:limit]
    return [{key: item.get(key) for key in
             ("ref", "role", "tag", "name", "text", "label", "placeholder", "visible", "inViewport", "disabled")
             if item.get(key) is not None}
            for item in ranked]


def inspect_controls(tab, index, tabs, limit):
    session = session_for(tab)
    worlds = []
    try:
        session.send("Inspector.enable")
        worlds, warnings = isolated_worlds(session, tab)
        controls = []
        total = 0
        truncated = False
        frame_results = []
        for world in worlds:
            remaining = max(1, limit - len(controls))
            try:
                result = collect_world(session, tab, world, {}, remaining, False)
                total += result["total"]
                if len(controls) < limit:
                    controls.extend(result["items"][:limit - len(controls)])
                truncated = truncated or result["truncated"] or total > len(controls)
                frame_results.append({
                    "id": world.get("id"), "url": safe_url(world.get("url") or ""),
                    "name": bounded_text(world.get("name") or "", 160),
                    "depth": world.get("depth", 0), "controlCount": result["total"],
                })
            except Exception as ex:
                warnings.append("Frame %s control scan failed: %s" %
                                (world.get("id"), bounded_text(ex, 240)))
        state = read_page_state(session, tab, index, tabs)
        return {
            "title": state.get("title"), "url": state.get("url"),
            "readyState": state.get("readyState"), "visibility": state.get("visibility"),
            "controls": controls, "controlCount": total, "returned": len(controls),
            "truncated": truncated, "frames": frame_results[:MAX_FRAMES],
            "warnings": warnings[:20], "javascriptDialog": state.get("javascriptDialog"),
            "nativeDialog": state.get("nativeDialog"), "tabIndex": index, "tabCount": len(tabs),
            **({"pageCondition": state["pageCondition"]} if state.get("pageCondition") else {}),
        }
    except PageCrashed:
        return {"title": tab.get("title"), "url": safe_url(tab.get("url") or ""), "controls": [], "controlCount": 0,
                "returned": 0, "pageCondition": CRASHED_MESSAGE, "tabIndex": index, "tabCount": len(tabs)}
    finally:
        close_owned_worlds(worlds)
        session.close()


def raw_item_for_path(world, path):
    expression = js_expression(
        "const __selected = __resolvePath(%s);"
        "if (!__selected) return {missing:true};"
        "globalThis.__kliveSelected = __selected;"
        "return {missing:false,item:__meta(__selected,%s)};" %
        (json.dumps(path, separators=(",", ":")), json.dumps(path, separators=(",", ":"))))
    value = world["session"].evaluate_in_context(
        expression, world.get("contextId"), timeout=12, return_by_value=True).get("value")
    return value if isinstance(value, dict) else {"missing": True}


def select_control(tab, worlds, payload, decoded_ref=None):
    """Resolve a ref or locator, leave the chosen node in its isolated world's
    globalThis.__kliveSelected, and return (world, sanitized item) or an error dict."""
    if decoded_ref:
        if decoded_ref.get("tab") != tab.get("id"):
            return None, None, error_result(
                "stale-ref", "The ref belongs to a different browser tab; inspect controls again.")
        world = next((candidate for candidate in worlds
                      if candidate.get("id") == decoded_ref.get("frame")), None)
        if world is None:
            return None, None, error_result(
                "stale-ref", "The ref's frame was detached or navigated; inspect controls again.")
        try:
            raw = raw_item_for_path(world, decoded_ref.get("path") or [])
        except Exception as ex:
            return None, None, error_result(
                "stale-ref", "The referenced frame changed: " + bounded_text(ex, 300))
        if raw.get("missing") or not isinstance(raw.get("item"), dict):
            return None, None, error_result(
                "stale-ref", "The referenced element no longer exists; inspect controls again.")
        item = sanitize_control(raw["item"], tab, world)
        if decoded_ref.get("sig") != control_signature(item):
            return None, None, error_result(
                "stale-ref", "The DOM position now identifies a different control; inspect controls again.",
                current=item)
        return world, item, None

    try:
        locator = locator_from_payload(payload)
    except ValueError as ex:
        return None, None, error_result("invalid-selector", str(ex))
    if not locator:
        return None, None, error_result(
            "missing-target",
            "Provide ref or at least one of name, text, role, tag, css, label, placeholder, or testId.")
    occurrence_supplied = "occurrence" in payload
    try:
        occurrence = max(0, int(payload.get("occurrence") or 0))
    except (TypeError, ValueError):
        return None, None, error_result("invalid-selector", "occurrence must be a non-negative integer.")
    scan_limit = min(MAX_CONTROL_SCAN, max(16, occurrence + 16))
    matches = []
    total = 0
    for world in worlds:
        try:
            result = collect_world(world["session"], tab, world, locator, scan_limit, True)
        except Exception as ex:
            return None, None, error_result(
                "inspection-failed", "Could not search frame %s: %s" %
                (world.get("id"), bounded_text(ex, 300)))
        if result["cssError"]:
            return None, None, error_result(
                "invalid-selector", "The CSS selector is invalid: " + bounded_text(result["cssError"], 300))
        total += result["total"]
        matches.extend((world, item) for item in result["items"])
    if total == 0:
        # A bare "not found" costs a re-inspect round trip every time, and agents answer it by
        # guessing another locator against the same unseen page. Return what IS on the page so the
        # very next call can target a real control.
        nearby = nearby_controls(tab, worlds, locator)
        return None, None, error_result(
            "not-found",
            "No element matched the structured locator%s" % (
                ". If one of the closest controls on the page is the one meant, target it by its ref instead of "
                "guessing another locator." if nearby else ", and the page shows no control at all."),
            locator=locator, nearby=nearby)
    candidates = [item for _, item in matches[:8]]
    if not occurrence_supplied and total > 1:
        return None, None, error_result(
            "ambiguous", "The locator matched %d elements. Add exact=true, another locator field, "
            "or an explicit occurrence." % total, matchCount=total, candidates=candidates)
    if occurrence >= total:
        return None, None, error_result(
            "occurrence-out-of-range", "Occurrence %d does not exist; %d element(s) matched." %
            (occurrence, total), matchCount=total, candidates=candidates)
    if occurrence >= len(matches):
        return None, None, error_result(
            "too-many-matches", "The requested occurrence is beyond the bounded scan. "
            "Use a more specific locator or a ref from inspect mode=controls.",
            matchCount=total, scanLimit=MAX_CONTROL_SCAN, candidates=candidates)
    world, item = matches[occurrence]
    try:
        decoded = decode_ref(item["ref"])
        raw = raw_item_for_path(world, decoded["path"])
    except Exception as ex:
        return None, None, error_result(
            "stale-target", "The matched element changed before it could be selected: " +
            bounded_text(ex, 300))
    if raw.get("missing"):
        return None, None, error_result(
            "stale-target", "The matched element disappeared before the action; inspect and retry.")
    refreshed = sanitize_control(raw["item"], tab, world)
    return world, refreshed, None


def selected_eval(world, body, timeout=15):
    expression = "(() => { const el = globalThis.__kliveSelected; " \
                 "if (!el || !el.isConnected) return {missing:true}; " + body + " })()"
    result = world["session"].evaluate_in_context(
        expression, world.get("contextId"), timeout=timeout, return_by_value=True).get("value")
    return result if isinstance(result, dict) else {}


def refresh_selected(tab, world):
    expression = js_expression(
        "const el=globalThis.__kliveSelected;"
        "if(!el||!el.isConnected)return {missing:true};"
        "return {missing:false,item:__meta(el,[])};")
    value = world["session"].evaluate_in_context(
        expression, world.get("contextId"), timeout=10, return_by_value=True).get("value")
    if not isinstance(value, dict) or value.get("missing") or not isinstance(value.get("item"), dict):
        return None
    # A refreshed action result deliberately has no reusable ref: its empty synthetic path would
    # resolve the document element. The pre-action ref remains the durable handle while still live.
    clean = {key: item for key, item in value["item"].items()
             if key != "_path" and item is not None}
    clean["frame"] = {
        "id": world.get("id"), "url": safe_url(world.get("url") or ""),
        "name": bounded_text(world.get("name") or "", 160), "depth": world.get("depth", 0),
    }
    if clean.get("href"):
        clean["href"] = safe_url(clean["href"])
    return clean


def selected_object_id(world):
    remote = world["session"].evaluate_in_context(
        "globalThis.__kliveSelected", world.get("contextId"),
        timeout=8, return_by_value=False)
    return remote.get("objectId")


def frame_owner_offset(top_session, frame_id):
    try:
        owner = top_session.call("DOM.getFrameOwner", {"frameId": frame_id}, timeout=8)
        params = {}
        if owner.get("backendNodeId"):
            params["backendNodeId"] = owner["backendNodeId"]
        elif owner.get("nodeId"):
            params["nodeId"] = owner["nodeId"]
        else:
            return 0.0, 0.0
        model = top_session.call("DOM.getBoxModel", params, timeout=8).get("model") or {}
        quad = model.get("content") or model.get("border") or []
        if len(quad) >= 8:
            return min(quad[0::2]), min(quad[1::2])
    except Exception:
        pass
    return 0.0, 0.0


def selected_geometry(top_session, world):
    object_id = selected_object_id(world)
    if not object_id:
        return None
    try:
        result = world["session"].call("DOM.getContentQuads", {"objectId": object_id}, timeout=10)
        quads = [quad for quad in (result.get("quads") or []) if isinstance(quad, list) and len(quad) >= 8]
    except Exception:
        quads = []
    if not quads:
        return None
    # Prefer a non-zero quad, then the largest. Coordinates are viewport CSS pixels.
    def area(quad):
        xs, ys = quad[0::2], quad[1::2]
        return max(0.0, max(xs) - min(xs)) * max(0.0, max(ys) - min(ys))
    quad = max(quads, key=area)
    offset_x, offset_y = (frame_owner_offset(top_session, world.get("id"))
                          if world.get("owned") else (0.0, 0.0))
    xs = [number + offset_x for number in quad[0::2]]
    ys = [number + offset_y for number in quad[1::2]]
    left, right, top, bottom = min(xs), max(xs), min(ys), max(ys)
    viewport_x, viewport_y = (left + right) / 2.0, (top + bottom) / 2.0
    local_hit = selected_eval(world, r"""
      const rect=el.getBoundingClientRect(), cx=rect.left+rect.width/2, cy=rect.top+rect.height/2;
      const root=el.getRootNode&&el.getRootNode();
      const hit=(root&&root.elementFromPoint?root.elementFromPoint(cx,cy):document.elementFromPoint(cx,cy));
      const composedContains=(ancestor,node)=>{
        for(let x=node,depth=0;x&&depth<80;depth++){
          if(x===ancestor)return true;
          const r=x.getRootNode&&x.getRootNode();
          x=x.parentElement||(r&&r.host)||null;
        }
        return false;
      };
      const intercepted=!!hit&&!composedContains(el,hit);
      const safeName=x=>x?(x.getAttribute&&x.getAttribute('aria-label')||x.innerText||x.textContent||'').replace(/\s+/g,' ').trim().slice(0,160):'';
      return {intercepted,interceptedBy:intercepted?{tag:(hit.tagName||'').toLowerCase(),
        role:hit.getAttribute&&hit.getAttribute('role')||'',name:safeName(hit)}:null};
    """)
    metrics = top_session.evaluate(
        "(() => ({screenX:window.screenX||0,screenY:window.screenY||0,"
        "outerWidth:window.outerWidth||window.innerWidth,outerHeight:window.outerHeight||window.innerHeight,"
        "innerWidth:window.innerWidth,innerHeight:window.innerHeight,devicePixelRatio:window.devicePixelRatio||1}))()",
        timeout=6) or {}
    border_x = max(0.0, (float(metrics.get("outerWidth") or 0) -
                         float(metrics.get("innerWidth") or 0)) / 2.0)
    browser_top = max(0.0, float(metrics.get("outerHeight") or 0) -
                      float(metrics.get("innerHeight") or 0) - border_x)
    scale = max(0.25, min(8.0, float(metrics.get("devicePixelRatio") or 1.0)))
    screen_left = (float(metrics.get("screenX") or 0) + border_x + left) * scale
    screen_top = (float(metrics.get("screenY") or 0) + browser_top + top) * scale
    return {
        "x": int(round((float(metrics.get("screenX") or 0) + border_x + viewport_x) * scale)),
        "y": int(round((float(metrics.get("screenY") or 0) + browser_top + viewport_y) * scale)),
        "bounds": {
            "x": int(round(screen_left)), "y": int(round(screen_top)),
            "width": max(0, int(round((right - left) * scale))),
            "height": max(0, int(round((bottom - top) * scale))),
        },
        "viewport": {
            "x": int(round(viewport_x)), "y": int(round(viewport_y)),
            "bounds": {"x": int(round(left)), "y": int(round(top)),
                       "width": max(0, int(round(right - left))),
                       "height": max(0, int(round(bottom - top)))},
        },
        "intercepted": bool(local_hit.get("intercepted")),
        "interceptedBy": local_hit.get("interceptedBy"),
    }


def insert_text(session, text):
    session.call("Input." + "insertText", {"text": text}, timeout=30)


# A programmatic value assignment is silently discarded by some frameworks and by fields that
# re-render on focus, so every text entry is read back and re-entered as real input events before
# it is reported as done. A field the agent believes it filled but did not is the single most
# expensive failure in a signup flow: it is only discovered after submit, by which point the form
# has usually reset.
FILL_APPLY_JS = r"""
  const text=%s, tag=el.tagName.toLowerCase(), type=(el.getAttribute('type')||'').toLowerCase();
  if(tag==='input'&&type==='file')return {error:'Use computer_upload_file for file inputs.'};
  if(!(tag==='input'||tag==='textarea'||el.isContentEditable))return {error:'The target is not editable.'};
  if(el.disabled)return {error:'The field is disabled. Satisfy whatever enables it (an earlier field, a checkbox, a step) before filling.'};
  if(el.readOnly)return {error:'The field is read-only. It is probably driven by a picker or an overlay widget: open that control and choose the value instead of typing.'};
  el.focus({preventScroll:true});
  if(el.isContentEditable){el.textContent=text;}
  else {
    const proto=tag==='textarea'?HTMLTextAreaElement.prototype:HTMLInputElement.prototype;
    const setter=Object.getOwnPropertyDescriptor(proto,'value').set; setter.call(el,text);
  }
  el.dispatchEvent(new InputEvent('input',{bubbles:true,inputType:'insertText',data:null}));
  el.dispatchEvent(new Event('change',{bubbles:true}));
  return {applied:true,type:type,tag:tag,actual:String(el.isContentEditable?el.textContent:el.value||'')};
"""

FILL_SELECT_ALL_JS = """
  el.focus({preventScroll:true});
  if(el.isContentEditable){
    const range=document.createRange(); range.selectNodeContents(el);
    const selection=getSelection(); selection.removeAllRanges(); selection.addRange(range);
  } else if(typeof el.setSelectionRange==='function'){
    try{el.setSelectionRange(0,String(el.value||'').length);}catch(e){if(el.select)el.select();}
  } else if(el.select){el.select();}
  return {selected:true};
"""

FILL_READBACK_JS = """
  return {actual:String(el.isContentEditable?el.innerText:el.value||''),
          type:(el.getAttribute('type')||'').toLowerCase(),
          focused:document.activeElement===el};
"""


def entry_is_secret(payload, field_type):
    return bool(payload.get("secret")) or field_type == "password"


def describe_text(text, secret):
    """Never echo a credential back to the model; length is enough to diagnose a bad fill."""
    if secret:
        return None
    return text[:200]


# What each browser-drawn field takes, whatever the page shows it as.
ENTRY_FORMATS = {
    "date": "YYYY-MM-DD", "time": "HH:MM, 24 hour", "datetime-local": "YYYY-MM-DDTHH:MM", "month": "YYYY-MM",
    "week": "YYYY-Www", "color": "#rrggbb", "number": "plain digits, no separators or units",
    "range": "a number within its limits",
}
LOCATOR_KEYS = ("name", "role", "tag", "css", "label", "placeholder", "testId")


def split_entry(payload):
    """Separates what to write from what to find: (payload with the content in `value`, error).
    `text` also finds elements, so it is the content only when `value` is missing or empty and
    something else names the field. A field is never blanked because its content came as `text`."""
    value, text = payload.get("value"), payload.get("text")
    named = bool(payload.get("ref")) or any(str(payload.get(key) or "").strip() for key in LOCATOR_KEYS)
    if value is not None and not (value == "" and text and named):
        return payload, None
    if text and named:
        payload = dict(payload)
        payload["value"] = payload.pop("text")
        return payload, None
    if text:
        return payload, error_result(
            "missing-target", "Only text was given, so there is no field to put it in. Name the field with "
            "ref, label or name, and pass its content as value.")
    return payload, error_result(
        "missing-value", "Nothing was given to enter. Pass the content as value; value:\"\" empties the field on purpose.")


def loose_text(text):
    """Rich text editors keep their own line breaks and filler characters."""
    return re.sub(r"[\s\u200b\ufeff]+", " ", text or "").strip()


def grouped_digits(text):
    """The digits of a phone, card or account number or a full date, written with or without separators, and
    None for anything else: in 1/2, 1-0, -5 or 2.5 the sign is part of what it says."""
    groups = re.findall(r"\d+", text)
    digits = "".join(groups)
    if not re.fullmatch(r"\+?[\d\s().\-/]+", text) or text.startswith("-") or (text.startswith("+") and len(digits) < 7):
        return None
    if text.lstrip("+") == digits:
        return digits
    decimal = text.count(".") == 1
    fraction = "/" in text and len(groups) == 2 and not re.match(r"\+|\(?0", text)
    if len(digits) >= 9 and not decimal and not fraction:
        return digits
    if len(groups) >= 3 and all(len(group) > 1 for group in groups) and not decimal:
        return digits
    return digits if re.fullmatch(r"\d{3}-\d{4}", text) else None


def same_date(shown, typed):
    """Whether two full dates in digits are one day. Where only one starts with the year, the other's order of
    day and month cannot be known."""
    dates = [re.fullmatch(r"(\d{1,4})([-/. ])(\d{1,2})\2(\d{1,4})", text) for text in (shown, typed)]
    if not all(dates):
        return False
    first, second = ([int(part) for part in date.group(1, 3, 4)] for date in dates)
    by_year = [len(date.group(1)) == 4 for date in dates]
    if by_year[0] == by_year[1]:
        return first[:2] == second[:2] and (first[2] == second[2] or not by_year[0] and first[2] % 100 == second[2] % 100)
    if by_year[1]:
        first, second = second, first
    return first[0] % 100 == second[2] % 100 and sorted(first[1:]) == sorted(second[:2])


def same_amount(shown, typed):
    """Whether the page only added thousands separators or zeros behind the decimal point."""
    parts = [re.fullmatch(r"([+-]?)(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?", text) for text in (shown, typed)]
    if not all(parts):
        return False
    (sign, whole, rest), (typed_sign, typed_whole, typed_rest) = (part.groups("") for part in parts)
    return (sign, whole.replace(",", "")) == (typed_sign, typed_whole.replace(",", "")) and \
        rest.startswith(typed_rest) and not rest[len(typed_rest):].strip("0")


def same_entry(actual, text, editable=False, secret=False):
    """"exact", "reformatted" when the page wrote the same thing its own way (spacing, case, the separators of
    a phone or card number, a date or an amount), or None."""
    text = text.replace("\r\n", "\n").replace("\r", "\n")
    if actual == text or (editable and loose_text(actual) == loose_text(text)):
        return "exact"
    shown, typed = actual.strip(), text.strip()
    if secret or not shown or not typed:
        return None
    if re.sub(r"\s", "", shown).casefold() == re.sub(r"\s", "", typed).casefold():
        return "reformatted"
    digits = grouped_digits(shown)
    return "reformatted" if (digits and digits == grouped_digits(typed)) or same_date(shown, typed) or same_amount(shown, typed) else None


def fill_and_verify(session, world, text, payload):
    if selected_eval(world, "return {editable:!!el.isContentEditable};").get("editable"):
        return fill_editor(session, world, text, payload)
    applied = selected_eval(world, FILL_APPLY_JS % json.dumps(text, ensure_ascii=False))
    if applied.get("error") or applied.get("missing"):
        return applied
    field_type = str(applied.get("type") or "")
    actual = applied.get("actual") if isinstance(applied.get("actual"), str) else ""
    mechanism = "value-setter"
    if not same_entry(actual, text, secret=payload.get("strict", entry_is_secret(payload, field_type))):
        # Controlled React/Vue inputs reject the assignment and restore their own state. Real
        # CDP text input is indistinguishable from a human typing and survives that.
        selected_eval(world, FILL_SELECT_ALL_JS)
        try:
            insert_text(session, text)
        except Exception:
            pass
        time.sleep(0.08)
        readback = selected_eval(world, FILL_READBACK_JS)
        if isinstance(readback.get("actual"), str):
            actual = readback["actual"]
        if readback.get("type"):
            field_type = str(readback["type"])
        mechanism = "insert-text"
    secret = entry_is_secret(payload, field_type)
    match = same_entry(actual, text, secret=payload.get("strict", secret))
    verified = match is not None
    data = {"filled": verified, "verified": verified, "mechanism": mechanism,
            "expectedLength": len(text), "actualLength": len(actual)}
    if match == "reformatted":
        data["reformatted"] = True
    if not secret:
        data["actual"] = actual[:200]
    if not verified and field_type in ENTRY_FORMATS:
        data["error"] = ("This is a %s field and it did not take the value as given. It takes %s." %
                         (field_type, ENTRY_FORMATS[field_type]))
    elif not verified:
        data["error"] = (
            "The field did not keep the value after two entry mechanisms (expected %d characters, "
            "field holds %d). The page is rewriting or masking input: check for an input mask, a "
            "maxlength, an overlay stealing focus, or a widget that wants clicks instead of typing. "
            "Do NOT submit this form as if it were filled." % (len(text), len(actual)))
    return data


def fill_editor(session, world, text, payload):
    """A rich text editor keeps its own copy of the text and only learns of real input: text put into
    its element by script shows on the page and is missing from what gets submitted."""
    selected_eval(world, FILL_SELECT_ALL_JS)
    if text:
        insert_text(session, text)
    else:
        selected_eval(world, "document.execCommand('delete');return {cleared:true};")
    time.sleep(0.08)
    actual = str(selected_eval(world, FILL_READBACK_JS).get("actual") or "")
    mechanism = "insert-text"
    if not same_entry(actual, text, editable=True):
        applied = selected_eval(world, FILL_APPLY_JS % json.dumps(text, ensure_ascii=False))
        if applied.get("error") or applied.get("missing"):
            return applied
        time.sleep(0.08)
        actual = str(selected_eval(world, FILL_READBACK_JS).get("actual") or "")
        mechanism = "text-content"
    verified = same_entry(actual, text, editable=True) is not None
    data = {"filled": verified, "verified": verified, "mechanism": mechanism,
            "expectedLength": len(text), "actualLength": len(actual)}
    if not payload.get("secret"):
        data["actual"] = actual[:200]
    if not verified:
        data["error"] = ("The editor did not keep the text (it holds %d characters, %d were entered). Click into it "
                         "and use op=type, and do not submit it as if it were filled." % (len(actual), len(text)))
    return data


def type_and_verify(session, world, text, payload):
    focused = selected_eval(
        world,
        "if(!(el.matches('input,textarea')||el.isContentEditable))"
        "return {error:'The target is not editable.'};"
        "if(el.disabled||el.readOnly)return {error:'The field is disabled or read-only.'};"
        "el.focus({preventScroll:true});let sel=null;"
        "try{if(typeof el.selectionStart==='number')sel=[el.selectionStart,el.selectionEnd];}catch(_){}"
        "return {focused:document.activeElement===el,before:String(el.isContentEditable?el.innerText:el.value||''),"
        "sel,type:(el.getAttribute('type')||'').toLowerCase()};")
    if focused.get("error") or focused.get("missing"):
        return focused
    before = focused.get("before") if isinstance(focused.get("before"), str) else ""
    insert_text(session, text)
    time.sleep(0.08)
    readback = selected_eval(world, FILL_READBACK_JS)
    actual = readback.get("actual") if isinstance(readback.get("actual"), str) else ""
    field_type = str(readback.get("type") or focused.get("type") or "")
    # type() inserts at the caret (replacing any selection). Text the field already held does not
    # count: the typed text must be there exactly, or occur more often than before.
    verified = bool(typed_landed(before, actual, focused.get("sel"), expected=text)["landed"])
    data = {"typed": verified, "verified": verified,
            "expectedLength": len(text), "actualLength": len(actual)}
    if not entry_is_secret(payload, field_type):
        data["actual"] = actual[:200]
    if not verified:
        data["error"] = (
            "The typed text did not land in the field (field holds %d characters, %d were typed). "
            "Focus was probably stolen by an overlay or the field rejects keystrokes. Re-inspect, "
            "dismiss anything covering the field, and prefer op=fill." % (len(actual), len(text)))
    return data


def select_native(world, payload):
    option_index = payload.get("optionIndex")
    option_text = payload.get("optionText")
    option_value = payload.get("optionValue")
    public_value = payload.get("value") if "value" in payload else None
    public_values = payload.get("values") if isinstance(payload.get("values"), list) else []
    if "option" in payload:
        if isinstance(payload["option"], int):
            option_index = payload["option"]
        elif option_text is None:
            option_text = payload["option"]
    request = json.dumps({
        "index": option_index, "text": option_text,
        "value": option_value if option_value is not None else public_value,
        "values": [str(value) for value in public_values[:100]],
        "exact": payload.get("exact") is True,
    }, ensure_ascii=False)
    chosen = selected_eval(world, r"""
  const wanted=%s, options=Array.from(el.options||[]);
  const norm=x=>String(x==null?'':x).replace(/\s+/g,' ').trim().toLowerCase();
  const offered=()=>options.slice(0,60).map(x=>String(x.textContent||x.label||'').trim().slice(0,80)).filter(Boolean);
  const findOne=needle=>{
    const raw=String(needle==null?'':needle), normal=norm(raw);
    const byValue=options.filter(x=>String(x.value)===raw);
    if(byValue.length===1)return byValue[0];
    // A label equal to the needle wins over labels that merely contain it ("Male" vs "Female").
    const label=x=>norm(x.textContent||x.label||'');
    const byExact=options.filter(x=>label(x)===normal);
    if(byExact.length>1)return {ambiguous:true,count:byExact.length};
    if(byExact.length===1||wanted.exact)return byExact[0]||null;
    const byText=options.filter(x=>label(x).includes(normal));
    if(byText.length>1)return {ambiguous:true,count:byText.length};
    return byText[0]||null;
  };
  let chosen=[];
  if(Array.isArray(wanted.values)&&wanted.values.length){
    if(!el.multiple&&wanted.values.length>1)return {error:'This list takes one choice, and several were given.'};
    for(const requested of wanted.values){
      const match=findOne(requested);
      if(match&&match.ambiguous)return {error:'An option label is ambiguous: give the full label, or use optionIndex.',matchCount:match.count};
      if(!match)return {error:'No option matched '+JSON.stringify(String(requested).slice(0,120))+'.',options:offered()};
      if(match.disabled)return {error:'A matched select option is disabled.'};
      chosen.push(match);
    }
    for(const option of options)option.selected=chosen.includes(option);
  } else {
    let match=null;
    if(wanted.index!==null&&wanted.index!==undefined)match=options[Number(wanted.index)]||null;
    else if(wanted.value!==null&&wanted.value!==undefined)match=findOne(wanted.value);
    else if(wanted.text!==null&&wanted.text!==undefined)match=findOne(wanted.text);
    if(match&&match.ambiguous)return {error:'The option label is ambiguous: give the full label, or use optionIndex.',matchCount:match.count};
    if(!match)return {error:'No option matched by value or visible label.',options:offered()};
    if(match.disabled)return {error:'The matched select option is disabled.'};
    chosen=[match]; el.selectedIndex=match.index;
  }
  el.focus({preventScroll:true});
  el.dispatchEvent(new Event('input',{bubbles:true}));el.dispatchEvent(new Event('change',{bubbles:true}));
  return {selected:true,selectedIndices:chosen.map(x=>x.index),
    selectedTexts:chosen.map(x=>String(x.textContent||x.label||'').trim().slice(0,180))};
    """ % request)
    if chosen.get("error") or not chosen.get("selected"):
        return chosen
    # A page that controls the list can put its own choice back a moment later.
    time.sleep(0.08)
    held = selected_eval(world, "return {selectedTexts:Array.from(el.selectedOptions||[])"
                                ".map(x=>String(x.textContent||x.label||'').trim().slice(0,180))};")
    if isinstance(held.get("selectedTexts"), list) and held["selectedTexts"] != chosen.get("selectedTexts"):
        chosen.update(selectedTexts=held["selectedTexts"], selected=False, verified=False,
                      error="The page changed the selection back; the list now shows: %s." %
                            (", ".join(held["selectedTexts"]) or "nothing"))
    return chosen


def set_checked(session, world, wanted_state):
    wanted = "true" if wanted_state else "false"
    read_checked = r"""
      const tag=el.tagName.toLowerCase(), type=(el.getAttribute('type')||'').toLowerCase();
      if(tag==='input'&&(type==='checkbox'||type==='radio'))return {checked:!!el.checked};
      const aria=el.getAttribute('aria-checked');
      return aria===null?{}:{checked:aria==='true'};
    """
    action_data = selected_eval(world, r"""
      const wanted=%s, tag=el.tagName.toLowerCase(), type=(el.getAttribute('type')||'').toLowerCase();
      if(tag==='input'&&(type==='checkbox'||type==='radio')){
        if(type==='radio'&&!wanted)return {error:'A radio button cannot be unchecked directly; check another radio in its group.'};
        const before=!!el.checked;
        if(before!==wanted)el.click();
        return {before,checked:!!el.checked};
      }
      const aria=el.getAttribute('aria-checked');
      if(aria===null)return {error:'The target is not a checkbox/radio/switch.'};
      const before=aria==='true';
      if(before!==wanted)el.click();
      return {before,checked:el.getAttribute('aria-checked')==='true'};
    """ % wanted)
    if "before" in action_data and action_data.get("checked") is not wanted_state:
        # Frameworks often apply the toggle a tick later; then some custom switches only
        # react to real pointer input. Re-read, try one real click, and never claim a
        # state the control does not show.
        for _ in range(5):
            time.sleep(0.2)
            state = selected_eval(world, read_checked)
            if state.get("checked") is wanted_state:
                break
        if state.get("checked") is not wanted_state:
            geometry = selected_geometry(session, world)
            if geometry and not geometry.get("intercepted"):
                click_geometry(session, geometry)
                time.sleep(0.25)
                state = selected_eval(world, read_checked)
        if "checked" in state:
            action_data["checked"] = state["checked"]
        if action_data.get("checked") is not wanted_state:
            action_data["verified"] = False
            action_data["error"] = (
                "The page replaced the control after the click, so its state could not be "
                "confirmed. Inspect it again." if state.get("missing") else
                "The control still reads %s after clicking it; the page did not apply the "
                "change. Inspect it again, or click its visible label." %
                ("checked" if action_data.get("checked") else "unchecked"))
    if "before" in action_data:
        action_data["changed"] = action_data.get("checked") != action_data.pop("before")
    return action_data


KEY_DATA = {
    "enter": ("Enter", "Enter", 13), "return": ("Enter", "Enter", 13),
    "tab": ("Tab", "Tab", 9), "escape": ("Escape", "Escape", 27), "esc": ("Escape", "Escape", 27),
    "backspace": ("Backspace", "Backspace", 8), "delete": ("Delete", "Delete", 46),
    "space": (" ", "Space", 32), "spacebar": (" ", "Space", 32),
    "arrowup": ("ArrowUp", "ArrowUp", 38), "up": ("ArrowUp", "ArrowUp", 38),
    "arrowdown": ("ArrowDown", "ArrowDown", 40), "down": ("ArrowDown", "ArrowDown", 40),
    "arrowleft": ("ArrowLeft", "ArrowLeft", 37), "left": ("ArrowLeft", "ArrowLeft", 37),
    "arrowright": ("ArrowRight", "ArrowRight", 39), "right": ("ArrowRight", "ArrowRight", 39),
    "home": ("Home", "Home", 36), "end": ("End", "End", 35),
    "pageup": ("PageUp", "PageUp", 33), "pagedown": ("PageDown", "PageDown", 34),
}


def dispatch_key(session, chord, repeats=1):
    pieces = [part.strip().lower() for part in re.split(r"\+", chord or "") if part.strip()]
    if not pieces:
        raise ValueError("press requires key (for example Enter, Tab, ctrl+a, or ArrowDown).")
    modifiers = 0
    key_name = None
    for piece in pieces:
        if piece in ("alt", "option"):
            modifiers |= 1
        elif piece in ("ctrl", "control"):
            modifiers |= 2
        elif piece in ("meta", "super", "win", "command", "cmd"):
            modifiers |= 4
        elif piece == "shift":
            modifiers |= 8
        elif key_name is None:
            key_name = piece
        else:
            raise ValueError("press accepts one non-modifier key per chord.")
    if not key_name:
        raise ValueError("press requires a non-modifier key.")
    if key_name in KEY_DATA:
        key, code, virtual = KEY_DATA[key_name]
    elif len(key_name) == 1:
        key = key_name.upper() if modifiers & 8 else key_name
        if key_name.isalpha():
            code, virtual = "Key" + key_name.upper(), ord(key_name.upper())
        elif key_name.isdigit():
            code, virtual = "Digit" + key_name, ord(key_name)
        else:
            code, virtual = "", ord(key_name)
    elif re.match(r"^f([1-9]|1[0-2])$", key_name):
        number = int(key_name[1:])
        key, code, virtual = key_name.upper(), key_name.upper(), 111 + number
    else:
        key, code, virtual = key_name, key_name, 0
    # Enter produces the text "\r": Blink's implicit form submit and button activation run on
    # that char event, not on the raw keydown.
    text = "\r" if key == "Enter" else (key if len(key) == 1 else "")
    method = "Input." + "dispatchKeyEvent"
    for _ in range(max(1, min(50, int(repeats)))):
        common = {
            "key": key, "code": code, "windowsVirtualKeyCode": virtual,
            "nativeVirtualKeyCode": virtual, "modifiers": modifiers,
        }
        session.call(method, dict(common, type="rawKeyDown"), timeout=10)
        if text and not (modifiers & (1 | 2 | 4)):
            session.call(method, dict(common, type="char", text=text,
                                      unmodifiedText=text), timeout=10)
        session.call(method, dict(common, type="keyUp"), timeout=10)


def click_geometry(session, geometry, button="left", clicks=1):
    if not geometry:
        raise RuntimeError("The selected control has no usable on-screen geometry.")
    point = geometry["viewport"]
    x, y = point["x"], point["y"]
    method = "Input." + "dispatchMouseEvent"
    button = button if button in ("left", "middle", "right") else "left"
    clicks = max(1, min(2, int(clicks)))
    session.call(method, {"type": "mouseMoved", "x": x, "y": y}, timeout=10)
    session.call(method, {"type": "mousePressed", "x": x, "y": y, "button": button,
                          "clickCount": clicks}, timeout=10)
    session.call(method, {"type": "mouseReleased", "x": x, "y": y, "button": button,
                          "clickCount": clicks}, timeout=10)


def hover_geometry(session, geometry):
    if not geometry:
        raise RuntimeError("The selected control has no usable on-screen geometry.")
    point = geometry["viewport"]
    session.call("Input." + "dispatchMouseEvent", {
        "type": "mouseMoved", "x": point["x"], "y": point["y"],
    }, timeout=10)


# ── custom dropdowns ─────────────────────────────────────────────────────────────────────────
# A dropdown drawn by the page is a control that shows a list on click and takes one of its rows. The
# list can be anywhere in the document, appear late, hold only the rows in view, or need typing first.
# What is common to all of them is what a person does: open it, find the row by its text, click it, and
# look whether the control now shows it.
DROPDOWN_LIBRARY = r"""
const __shown = el => {
  try { if (el.checkVisibility && !el.checkVisibility({checkOpacity: true, checkVisibilityCSS: true})) return false; } catch (_) {}
  const r = el.getBoundingClientRect(); return r.width > 1 && r.height > 1;
};
const __all = root => {
  const out = [];
  const visit = scope => { for (const el of scope.querySelectorAll('*')) { if (out.length > 40000) return; out.push(el); if (el.shadowRoot) visit(el.shadowRoot); } };
  visit(root); if (root.shadowRoot) visit(root.shadowRoot);
  return out;
};
const __inside = (outer, node) => {
  for (let x = node; x; x = x.parentElement || (x.getRootNode && x.getRootNode().host) || null) if (x === outer) return true;
  return false;
};
const __ownText = el => Array.from(el.childNodes).some(x => x.nodeType === 3 && x.data.trim());
const __typable = el => (el.tagName === 'TEXTAREA' || (el.tagName === 'INPUT' &&
  ['', 'text', 'search', 'tel', 'email', 'url', 'number'].includes((el.getAttribute('type') || '').toLowerCase()))) && !el.readOnly && !el.disabled;
// The text box of a dropdown: the control itself, or the one inside it.
const __box = el => __typable(el) ? el : Array.from(el.querySelectorAll ? el.querySelectorAll('input,textarea') : []).find(__typable) || null;
const __popupRole = /^(listbox|menu|tree|grid)$/;
const __rowRole = /^(option|menuitem|menuitemradio|menuitemcheckbox|treeitem)$/;
// What the control shows as chosen. Many draw the choice beside an empty text box, so the closest
// surroundings that hold no other field are read too, without the open list.
const __display = el => {
  const own = el.tagName === 'INPUT' || el.tagName === 'TEXTAREA' ? el.value : '';
  let wrap = el;
  for (let up = el.parentElement, i = 0; up && i < 4; i++, up = up.parentElement) {
    if (up === document.body || up.tagName === 'FORM' || up.tagName === 'FIELDSET' || (up.innerText || '').length > 400) break;
    if (Array.from(up.querySelectorAll('input:not([type=hidden]),textarea,select,button,[role=combobox],[aria-haspopup]'))
        .some(x => x !== el && !__inside(el, x) && !__inside(x, el) && __shown(x) && (x.tagName !== 'BUTTON' || (x.innerText || '').trim()))) break;
    wrap = up;
  }
  const lines = [], popup = globalThis.__klivePopup;
  const visit = node => {
    for (const child of node.childNodes) {
      if (child.nodeType === 3) { if (child.data.trim()) lines.push(__clip(child.data, 200)); }
      else if (child.nodeType === 1) {
        if (/^(SCRIPT|STYLE|LABEL)$/.test(child.tagName) || __popupRole.test(child.getAttribute('role') || '') ||
            (popup && popup.includes(child)) || !__shown(child)) continue;
        visit(child);
      }
    }
  };
  visit(wrap);
  return {value: __clip(own, 200), lines: lines.slice(0, 20)};
};
const __rowText = el => __clip(el.innerText || el.textContent || el.getAttribute('aria-label') || el.getAttribute('title') || '', 200);
const __rowOn = el => ['aria-selected', 'aria-checked'].some(x => el.getAttribute(x) === 'true') ||
  /^(checked|selected|on)$/.test(el.getAttribute('data-state') || '');
const __rows = trigger => {
  const before = globalThis.__kliveBefore, popups = new Set();
  const owners = [trigger, ...(trigger.querySelectorAll ? trigger.querySelectorAll('[aria-controls],[aria-owns]') : [])];
  for (let up = trigger.parentElement, i = 0; up && i < 3; i++, up = up.parentElement) if (up.hasAttribute('aria-owns') || up.hasAttribute('aria-controls')) owners.push(up);
  for (const owner of owners) for (const attribute of ['aria-controls', 'aria-owns']) for (const id of (owner.getAttribute(attribute) || '').split(/\s+/).filter(Boolean)) {
    const root = owner.getRootNode(), found = (root.getElementById ? root.getElementById(id) : null) || document.getElementById(id);
    if (found && __shown(found) && !__inside(found, trigger)) popups.add(found);
  }
  if (__popupRole.test(__role(trigger)) && trigger.tagName !== 'INPUT') popups.add(trigger);
  const everything = __all(document);
  if (!popups.size) for (const el of everything)
    if (__popupRole.test(el.getAttribute('role') || '') && !(before && before.has(el)) && !__inside(el, trigger) && __shown(el)) popups.add(el);
  let rows = [];
  for (const popup of popups) {
    const all = __all(popup);
    let found = all.filter(el => __rowRole.test(el.getAttribute('role') || '') && __shown(el));
    if (!found.length) found = all.filter(el => el.tagName === 'LI' && __shown(el));
    if (!found.length) found = all.filter(el => __ownText(el) && __shown(el));
    rows.push(...found);
  }
  // No list that says what it is: then the list is whatever has come up since the control was opened.
  if (!rows.length && before) {
    const fresh = everything.filter(el => !before.has(el) && !__inside(trigger, el) && __shown(el));
    rows = fresh.filter(el => __rowRole.test(el.getAttribute('role') || ''));
    if (!rows.length) rows = fresh.filter(el => el.tagName === 'LI' && __rowText(el));
    if (!rows.length) rows = fresh.filter(el => __ownText(el) && !/^(LABEL|STYLE|SCRIPT)$/.test(el.tagName));
  }
  globalThis.__klivePopup = popups.size ? Array.from(popups) : rows.slice(0, 400);
  return rows.filter(el => __rowText(el)).slice(0, 1000);
};
const __pick = (rows, wanted, exact) => {
  const want = __norm(wanted), text = rows.map(el => __norm(__rowText(el)));
  const first = rows.map(el => __norm((el.innerText || '').split('\n')[0]));
  const at = test => rows.map((_, i) => i).filter(test);
  const tiers = [
    at(i => text[i] === want || first[i] === want),
    at(i => ['data-value', 'value', 'data-key'].some(x => rows[i].getAttribute(x) != null && __norm(rows[i].getAttribute(x)) === want)),
  ];
  if (!exact) tiers.push(
    at(i => (text[i] + ' ').startsWith(want) && !/[\p{L}\p{N}]/u.test(text[i].charAt(want.length))),
    at(i => (' ' + text[i] + ' ').includes(' ' + want + ' ')),
    want.length > 2 ? at(i => text[i].includes(want)) : []);
  for (const hits of tiers) {
    // The same row twice (a wrapper and what it wraps) is one hit: the inner one takes the click.
    const distinct = hits.filter(i => !hits.some(j => j !== i && __inside(rows[i], rows[j])));
    if (distinct.length === 1) return {row: rows[distinct[0]]};
    if (distinct.length > 1) return {ambiguous: distinct.slice(0, 12).map(i => __rowText(rows[i]))};
  }
  return {};
};
"""


def dropdown_eval(world, body, *arguments):
    """Runs body with `trigger` as the dropdown and args as the given values."""
    value = world["session"].evaluate_in_context(
        "(() => {\n" + CONTROL_LIBRARY + DROPDOWN_LIBRARY +
        "\nconst trigger = globalThis.__kliveTrigger, args = " + json.dumps(list(arguments), ensure_ascii=False) +
        ";\nif (!trigger || !trigger.isConnected) return {missing: true};\n" + body + "\n})()",
        world.get("contextId"), timeout=15, return_by_value=True).get("value")
    return value if isinstance(value, dict) else {}


DROPDOWN_BEGIN_JS = r"""
  // A click on the words in a button presses the button.
  const at = trigger.closest('button,[role=button],[role=combobox],[role=listbox],[aria-haspopup],[aria-expanded]') || trigger;
  const tag = trigger.tagName.toLowerCase(), popup = (at.getAttribute('aria-haspopup') || 'false').toLowerCase();
  const says = popup !== 'false' || at.hasAttribute('aria-expanded') || /^(combobox|listbox)$/.test(__role(at));
  if (__disabled(trigger)) return {error: 'The dropdown is disabled. An earlier field probably has to be filled first.'};
  if (!says && tag === 'a' && trigger.hasAttribute('href') && !/^(#|javascript:)/i.test(trigger.getAttribute('href')))
    return {error: 'This is a link, not a dropdown: use op=click to follow it.'};
  if (!says && __role(at) === 'button')
    return {error: (at.type === 'submit' && at.form ? 'This button submits its form and' : 'This is a button that') +
      ' says nothing about opening a list, so it was not pressed here. If it is a dropdown, use op=click on it and then on the option.'};
  globalThis.__klivePopup = null;
  const inline = __role(trigger) === 'listbox', open = inline || trigger.getAttribute('aria-expanded') === 'true' ||
    !!(trigger.querySelector && trigger.querySelector('[aria-expanded="true"]'));
  globalThis.__kliveBefore = open ? null : new WeakSet(__all(document).filter(__shown));
  const display = __display(trigger);
  return {open, inline, typable: !!__box(trigger), display, name: __name(trigger) || __clip(trigger.innerText, 200),
    list: popup === 'listbox' || /^(combobox|listbox)$/.test(__role(at))};
"""

DROPDOWN_LOOK_JS = r"""
  const rows = __rows(trigger), found = args[0] == null ? {} : __pick(rows, args[0], args[1]);
  globalThis.__kliveRow = found.row || null;
  const popups = globalThis.__klivePopup || [];
  let search = null;
  for (const popup of popups) { search = popup.querySelector && Array.from(popup.querySelectorAll('input')).find(x => __typable(x) && __shown(x)); if (search) break; }
  const active = document.activeElement;
  if (!search && active && active !== trigger && !__inside(trigger, active) && __typable(active) &&
      globalThis.__kliveBefore && !globalThis.__kliveBefore.has(active)) search = active;
  globalThis.__kliveSearch = search;
  const row = found.row;
  return {count: rows.length, rows: rows.slice(0, 200).map(__rowText), ambiguous: found.ambiguous || null, search: !!search,
    match: row ? {text: __rowText(row), first: __clip((row.innerText || '').split('\n')[0], 200), role: __role(row), on: __rowOn(row),
      disabled: __disabled(row), selectable: /^(option|menuitemradio|menuitemcheckbox|treeitem)$/.test(row.getAttribute('role') || '')} : null,
    waiting: rows.length < 3 && rows.some(x => /^(loading|searching|please wait)/i.test(__rowText(x)))};
"""

# Long lists keep only the rows in view in the document, so they are read a screenful at a time.
DROPDOWN_SCROLL_JS = r"""
  const rows = __rows(trigger);
  let box = rows[0] || (globalThis.__klivePopup || [])[0];
  while (box && box !== document.body && !(box.scrollHeight > box.clientHeight + 4 && /(auto|scroll|overlay)/.test(getComputedStyle(box).overflowY))) box = box.parentElement;
  if (!box || box === document.body) return {moved: false};
  const from = box.scrollTop;
  box.scrollTop = args[0] === 'top' ? 0 : from + Math.max(40, box.clientHeight * 0.85);
  return {moved: Math.abs(box.scrollTop - from) > 1};
"""

DROPDOWN_STATE_JS = r"""
  const row = globalThis.__kliveRow;
  return {display: __display(trigger), rowShown: !!(row && row.isConnected && __shown(row)), rowOn: !!(row && row.isConnected && __rowOn(row)),
    open: trigger.getAttribute('aria-expanded') === 'true' || (globalThis.__klivePopup || []).some(x => x !== trigger && x.isConnected && __shown(x))};
"""

# Choosing a row is also how a menu buys something, and that is decided where clicks are, not here.
COMMITTING = re.compile(
    r"\b(buy|purchase|pay|place (the |your |my )?order|order now|check ?out|subscribe|donate|send money|withdraw)\b", re.I)


def custom_choices(payload):
    values = payload.get("values") if isinstance(payload.get("values"), list) else []
    if values:
        return [str(value) for value in values[:40]]
    for key in ("optionText", "optionValue", "option", "value"):
        value = payload.get(key)
        if value is not None and str(value).strip():
            return [str(value)]
    return []


def on_node(world, name, action):
    """Runs action with one of the stashed nodes as the selected element, then puts the selection back."""
    selected_eval(world, "globalThis.__kliveBack=el;globalThis.__kliveSelected=globalThis.%s||el;return {};" % name)
    try:
        return action()
    finally:
        world["session"].evaluate_in_context(
            "globalThis.__kliveSelected=globalThis.__kliveBack||globalThis.__kliveSelected;1", world.get("contextId"), timeout=8)


def real_click(session, world):
    """A mouse click on the selected element, once it stands still, or a script click when it is covered
    or has no place on the screen. An opening list slides into position."""
    selected_eval(world, "el.scrollIntoView({block:'nearest',inline:'nearest',behavior:'auto'});return {};")
    geometry = selected_geometry(session, world)
    for _ in range(8):
        time.sleep(0.04)
        settled = selected_geometry(session, world)
        if (settled or {}).get("viewport") == (geometry or {}).get("viewport"):
            break
        geometry = settled
    if geometry and not geometry.get("intercepted"):
        click_geometry(session, geometry)
        return "mouse"
    selected_eval(world, "el.click();return {};")
    return "script"


def shows(display, text):
    """Whether the control shows this choice: as its value, or as a line of its own beside it."""
    want = loose_text(text).casefold()
    held = [loose_text(display.get("value")).casefold()] + [loose_text(line).casefold() for line in display.get("lines") or []]
    return bool(want) and any(want == line for line in held)


def display_text(display, chosen=None):
    """What the control reads, for people. Its surroundings hold its label too, so a choice that is
    there on its own is given on its own."""
    if chosen and shows(display, chosen):
        return chosen
    return display.get("value") or bounded_text(" ".join(display.get("lines") or []), 200)


def choose_custom(session, world, choices, exact, deadline):
    if not choices:
        return {"error": "select needs the option to choose: pass its visible text as value (or values for several)."}
    # The element that was found may be a zero-width text box inside the control; what is clicked is the
    # closest part of it that can be seen.
    selected_eval(world, r"""
      globalThis.__kliveTrigger=el;
      let part=el;
      for(let i=0;part&&i<4;i++){const r=part.getBoundingClientRect(),s=getComputedStyle(part);
        if(r.width>8&&r.height>8&&s.visibility!=='hidden'&&Number(s.opacity||1)>0)break;part=part.parentElement;}
      globalThis.__kliveClickable=part||el;return {};""")
    result = {}
    chosen = []
    for wanted in choices:
        result = choose_one(session, world, wanted, exact, deadline)
        if result.get("error") or result.get("missing"):
            if chosen:
                result["alreadyChosen"] = chosen
            return result
        chosen.append(result.get("option") or wanted)
    if len(chosen) > 1:
        result["option"] = chosen
    return result


def close_dropdown(session, world, typed):
    """Leaves no open list over the rest of the page. Escape would also close a dialog around it."""
    try:
        state = dropdown_eval(world, DROPDOWN_STATE_JS)
        if state.get("open"):
            if typed:
                dropdown_eval(world, "const box=__box(trigger);if(box)box.blur();if(document.activeElement)document.activeElement.blur();return {};")
            else:
                on_node(world, "__kliveClickable", lambda: real_click(session, world))
            time.sleep(0.1)
    except (PageCrashed, DialogOpened):
        raise
    except Exception:
        pass


def choose_one(session, world, wanted, exact, deadline):
    begin = dropdown_eval(world, DROPDOWN_BEGIN_JS)
    if begin.get("error") or begin.get("missing"):
        return begin
    if not begin.get("list") and COMMITTING.search(begin.get("name") or ""):
        return {"error": "'%s' looks like it acts rather than sets a value, so it was not pressed here. If it opens a menu, use "
                         "op=click on it and then on the option." % bounded_text(begin["name"], 120)}
    before = begin.get("display") or {}
    if not begin.get("inline") and shows(before, wanted):
        return {"selected": True, "option": wanted, "shows": display_text(before, wanted), "alreadyChosen": True}

    def look(want=wanted):
        return dropdown_eval(world, DROPDOWN_LOOK_JS, want, exact)

    def look_until(seconds):
        until = min(deadline, time.time() + seconds)
        while True:
            seen = look()
            if seen.get("match") or seen.get("missing") or (seen.get("count") and not seen.get("waiting")) or time.time() >= until:
                return seen
            time.sleep(0.1)

    if begin.get("open"):
        seen = look_until(1.0)
    else:
        on_node(world, "__kliveClickable", lambda: real_click(session, world))
        seen = look_until(1.2)
        if not seen.get("count") and not seen.get("missing"):
            dropdown_eval(world, "(__box(trigger)||trigger).focus({preventScroll:true});return {};")
            dispatch_key(session, "ArrowDown")
            seen = look_until(0.8)
    offered = list(seen.get("rows") or [])
    typed = False
    if not seen.get("match") and (begin.get("typable") or seen.get("search")):
        # The rows arrive after typing, or the list is too long to look through.
        dropdown_eval(world, r"""
          const box=globalThis.__kliveSearch||__box(trigger);if(!box)return {};
          box.focus({preventScroll:true});try{box.setSelectionRange(0,box.value.length);}catch(_){if(box.select)box.select();}return {};""")
        insert_text(session, wanted)
        typed = True
        until = min(deadline, time.time() + 5.0)
        quiet_since = time.time()
        while time.time() < until:
            time.sleep(0.12)
            now = look()
            if now.get("rows") != seen.get("rows"):
                quiet_since = time.time()
            seen = now
            offered = list(seen.get("rows") or []) or offered
            if seen.get("match") or seen.get("missing"):
                break
            # Rows that came and stayed are the answer; none at all may still be on the way.
            if not seen.get("waiting") and time.time() - quiet_since > (1.0 if seen.get("count") else 2.5):
                break
    elif not seen.get("match") and seen.get("count"):
        dropdown_eval(world, DROPDOWN_SCROLL_JS, "top")
        while time.time() < deadline:
            time.sleep(0.06)
            seen = look()
            offered.extend(row for row in seen.get("rows") or [] if row not in offered)
            if seen.get("match") or seen.get("ambiguous") or not dropdown_eval(world, DROPDOWN_SCROLL_JS, "down").get("moved"):
                break
    match = seen.get("match")
    if not match:
        kept = ""
        if typed and begin.get("typable"):
            dropdown_eval(world, "const box=__box(trigger);if(box)box.blur();return {};")
            time.sleep(0.25)
            kept = str((dropdown_eval(world, DROPDOWN_STATE_JS).get("display") or {}).get("value") or "")
        if kept and same_entry(kept, wanted):
            # Leaving the field kept the text, so it takes free text and the list only suggests.
            note = "This field takes typed text, and kept it. " + (
                "None of its suggestions was exactly that: %s." % "; ".join(offered[:8]) if offered else "It offered no suggestions.")
            return {"selected": True, "option": wanted, "shows": kept, "typed": True, "note": note}
        close_dropdown(session, world, typed)
        if seen.get("ambiguous"):
            return {"error": "'%s' fits several options: give the full text of one." % bounded_text(wanted, 120),
                    "options": seen["ambiguous"]}
        if not offered:
            return {"error": "Opening the control showed no list of options. Look at it with mode=controls; it may need op=click, "
                             "or open a picker of its own."}
        return {"error": "No option reads '%s'." % bounded_text(wanted, 120), "options": offered[:60], "optionCount": len(offered)}
    if match.get("disabled"):
        close_dropdown(session, world, typed)
        return {"error": "The option '%s' is there but disabled." % match["text"]}
    if not match.get("selectable") and COMMITTING.search(match["text"]):
        close_dropdown(session, world, typed)
        return {"error": "'%s' looks like it acts rather than sets a value, so it was not chosen here. Open the menu and use "
                         "op=click on it." % match["text"]}
    text = match.get("first") or match["text"]
    if match.get("on") and match.get("selectable"):
        # Clicking a row that is already on would switch it off.
        if not begin.get("inline"):
            close_dropdown(session, world, typed)
        return {"selected": True, "option": text, "shows": display_text(before, text) or text, "alreadyChosen": True}
    for _ in range(3):
        # Bringing a row into view can make the list draw it anew, so it is looked up again after that.
        dropdown_eval(world, "const row=globalThis.__kliveRow;if(row)row.scrollIntoView({block:'nearest',inline:'nearest',behavior:'auto'});return {};")
        time.sleep(0.06)
        if look(match["text"]).get("match"):
            break
    on_node(world, "__kliveRow", lambda: real_click(session, world))
    state, by_script = {}, False
    until = min(max(deadline, time.time() + 1.5), time.time() + 2.5)
    clicked_at = time.time()
    while True:
        time.sleep(0.1)
        state = dropdown_eval(world, DROPDOWN_STATE_JS)
        display = state.get("display") or {}
        if state.get("missing"):
            return {"missing": True}
        if shows(display, text) or shows(display, match["text"]) or state.get("rowOn"):
            break
        changed = display != before
        if changed and not state.get("open"):
            break
        if time.time() >= until:
            close_dropdown(session, world, typed)
            if changed and loose_text(text).casefold() in loose_text(display_text(display)).casefold():
                break
            return {"error": "The option '%s' was clicked, but the control does not show it: it reads '%s'." %
                             (text, display_text(display)), "verified": False}
        if not by_script and time.time() - clicked_at > 1.0 and state.get("rowShown") and not changed:
            by_script = True
            on_node(world, "__kliveRow", lambda: selected_eval(world, "el.click();return {};"))
    if state.get("open") and not begin.get("inline"):
        close_dropdown(session, world, typed)
        state = dropdown_eval(world, DROPDOWN_STATE_JS)
    return {"selected": True, "option": text, "shows": display_text(state.get("display") or {}, text) or text}


# ── a whole form in one call ─────────────────────────────────────────────────────────────────
MAX_FORM_FIELDS = 60
FORM_LIBRARY = r"""
// Which kind of field an element is, or '' when it is none.
const __kind = el => {
  const tag = el.tagName.toLowerCase(), type = (el.getAttribute('type') || '').toLowerCase(), role = __role(el);
  const popup = (el.getAttribute('aria-haspopup') || 'false').toLowerCase();
  if (tag === 'select') return 'select';
  if (tag === 'input' || tag === 'textarea') {
    if (type === 'checkbox' || type === 'radio' || type === 'file') return type;
    if (type === 'hidden') return '';
    if (['button', 'submit', 'reset', 'image'].includes(type)) return popup !== 'false' || el.hasAttribute('aria-expanded') ? 'dropdown' : '';
    if (role === 'combobox' || popup === 'listbox' || /^(list|both)$/.test(el.getAttribute('aria-autocomplete') || '')) return el.readOnly ? 'dropdown' : 'combobox';
    return el.readOnly && /^(menu|true|tree)$/.test(popup) ? 'dropdown' : 'text';
  }
  if (el.isContentEditable) return el.parentElement && el.parentElement.isContentEditable ? '' : 'editor';
  if (role === 'checkbox' || role === 'switch') return 'checkbox';
  if (role === 'radio' || role === 'radiogroup') return role;
  if (role === 'combobox' || role === 'listbox') return el.querySelector('input:not([type=hidden]),textarea') ? '' : 'dropdown';
  if (popup === 'listbox' || (/^(menu|true|tree)$/.test(popup) && (tag === 'button' || role === 'button'))) return 'dropdown';
  return '';
};
const __bare = value => __norm(value).replace(/\((required|optional)\)/g, '').replace(/[\s*:]+$/, '').replace(/^[\s*]+/, '');
const __elements = () => {
  const out = [];
  const visit = scope => { for (const el of scope.querySelectorAll('*')) { if (out.length > 60000) return; out.push(el); if (el.shadowRoot) visit(el.shadowRoot); } };
  visit(document); return out;
};
const __near = el => {
  // A field with no label of its own is named by the text beside it, as long as nothing else shares it.
  for (let up = el.parentElement, i = 0; up && i < 4; i++, up = up.parentElement) {
    if (Array.from(up.querySelectorAll('input:not([type=hidden]),textarea,select,[contenteditable],[role=combobox]')).some(x => x !== el && !x.contains(el) && !el.contains(x))) return '';
    const copy = Array.from(up.childNodes).filter(x => x !== el && !(x.nodeType === 1 && (x.contains(el) || /^(SCRIPT|STYLE|OPTION)$/.test(x.tagName))));
    const text = __clip(copy.map(x => x.nodeType === 3 ? x.data : x.nodeType === 1 ? (x.innerText || '') : '').join(' '), 160);
    if (text) return text;
  }
  return '';
};
// The label an element refers to, without its own content: many drawn dropdowns name themselves too.
const __labelled = el => (el.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean)
  .map(id => (el.getRootNode().getElementById ? el.getRootNode().getElementById(id) : null) || document.getElementById(id))
  .filter(x => x && x !== el && !el.contains(x)).map(x => __clip(x.innerText || x.textContent, 200)).join(' ');
const __title = el => __label(el) || el.getAttribute('aria-label') || __labelled(el) || __near(el) ||
  el.getAttribute('placeholder') || el.getAttribute('title') || __name(el);
const __pathOf = el => {
  const path = [];
  for (let x = el; x && x.parentNode && x.parentNode.children; ) {
    const parent = x.parentNode;
    path.unshift(Array.prototype.indexOf.call(parent.children, x));
    if (parent.host) { path.unshift(-1); x = parent.host; } else x = parent === document ? null : parent;
  }
  return path;
};
const __siblingsOf = el => {
  if (el.tagName !== 'INPUT') { const box = el.closest('[role=radiogroup]'); return box ? Array.from(box.querySelectorAll('[role=radio]')) : [el]; }
  const name = el.getAttribute('name');
  return name ? Array.from(el.getRootNode().querySelectorAll('input[type=radio]')).filter(x => x.getAttribute('name') === name && x.form === el.form) : [el];
};
const __groupName = radios => {
  let up = radios[0].parentElement;
  while (up && !radios.every(x => up.contains(x))) up = up.parentElement;
  for (let i = 0; up && i < 4; i++, up = up.parentElement) {
    if (up.getAttribute('role') === 'radiogroup' || up.getAttribute('role') === 'group' || up.tagName === 'FIELDSET') {
      const legend = up.querySelector('legend');
      const by = (up.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean).map(id => document.getElementById(id)).filter(Boolean).map(x => x.innerText).join(' ');
      return __clip(up.getAttribute('aria-label') || by || (legend && legend.innerText) || '', 200);
    }
    const before = up.previousElementSibling;
    if (before && !before.querySelector('input,select,textarea') && (before.innerText || '').trim()) return __clip(before.innerText, 200);
  }
  return '';
};
// Fields whose content is never repeated in a result, by what the page calls them: a password shown in
// clear is a plain text field. `exact` ones must also hold the value to the letter.
const __calls = el => [el.getAttribute('autocomplete'), el.getAttribute('name'), el.id, el.getAttribute('placeholder'), __title(el)]
  .map(x => String(x || '').replace(/([a-z])([A-Z])/g, '$1 $2')).join(' ').replace(/[_-]+/g, ' ').toLowerCase();
const __isPassword = el => (el.getAttribute('type') || '').toLowerCase() === 'password' ||
  /pass ?(word|code|phrase|wd)|\bpwd\b|\bsecret\b|\b(api|access|private|recovery) ?key\b|\btoken\b/.test(__calls(el));
const __sensitive = el => ['text', 'editor', 'combobox'].includes(__kind(el)) && (__isPassword(el) ||
  /one time|\b(otp|pin|cvv|cvc|csc)\d?\b|(security|verification|confirmation|login|sms|auth\w*|2fa) ?code|\bcode sent\b|card ?num|\bcc (number|exp)|\b(iban|ssn)\b|account number|sort code/
    .test(__calls(el)));
const __describe = (el, kind) => ({kind, tag: el.tagName.toLowerCase(), type: (el.getAttribute('type') || '').toLowerCase(),
  label: __clip(kind === 'radiogroup' ? __groupName(__siblingsOf(el)) || __name(el) : __title(el), 160),
  id: __clip(el.id, 120), htmlName: __clip(el.getAttribute('name') || '', 120), sensitive: __sensitive(el),
  exact: __isPassword(el), disabled: __disabled(el),
  readonly: !!el.readOnly && kind !== 'dropdown', shown: __visibility(el).rendered});
// From what was pointed at to the field itself: a label's control, the one field inside a wrapper, or
// the control around a piece of it.
const __fieldAt = el => {
  if (__kind(el)) return el;
  if (el.tagName === 'LABEL' && el.control) return el.control;
  const inside = Array.from(el.querySelectorAll('*')).filter(x => __kind(x));
  if (inside.length === 1 || (inside.length > 1 && inside[0].type === 'radio' && inside.every(x => x.type === 'radio' && x.name === inside[0].name))) return inside[0];
  const shown = inside.filter(x => __visibility(x).rendered);
  if (shown.length === 1) return shown[0];
  for (let up = el.parentElement, i = 0; up && i < 4; i++, up = up.parentElement) if (__kind(up)) return up;
  return el;
};
const __slots = () => globalThis.__kliveForm || (globalThis.__kliveForm = []);
"""


def form_eval(world, body, *arguments):
    value = world["session"].evaluate_in_context(
        "(() => {\n" + CONTROL_LIBRARY + FORM_LIBRARY + "\nconst args = " +
        json.dumps(list(arguments), ensure_ascii=False) + ";\n" + body + "\n})()",
        world.get("contextId"), timeout=15, return_by_value=True).get("value")
    return value if isinstance(value, dict) else {}


# Scores every field of a document against every name asked for, in one pass. The words an agent uses
# come from what it read on the page, so labels count most and html names least.
FORM_FIND_JS = r"""
  const [queries] = args, fields = [], groups = new Set();
  for (const el of __elements()) {
    const kind = __kind(el);
    if (!kind) continue;
    const shown = __visibility(el).rendered;
    // Text boxes nobody can see are traps for robots; a hidden tick box or list usually has a drawn stand-in.
    if (!shown && ['text', 'combobox', 'editor'].includes(kind)) {
      const r = el.getBoundingClientRect(), wide = el.closest('[role=combobox]') || (kind === 'combobox' && el.parentElement);
      if (!wide || !__visibility(wide).rendered || r.bottom < -500) continue;
    }
    fields.push({el, kind, shown});
    if (kind === 'radio') {
      const all = __siblingsOf(el);
      if (!groups.has(all[0]) && all[0] === el) { groups.add(el); if (all.length > 1) fields.push({el, kind: 'radiogroup', shown}); }
    }
  }
  for (const field of fields) {
    const el = field.el;
    field.label = __bare(field.kind === 'radiogroup' ? __groupName(__siblingsOf(el)) : __label(el));
    field.name = field.kind === 'radiogroup' ? '' : __bare(el.getAttribute('aria-label') || __labelled(el) || (field.kind === 'dropdown' ? __near(el) : '') || __name(el));
    field.hint = __bare(el.getAttribute('placeholder') || '');
    field.html = [__norm(el.getAttribute('name') || ''), __norm(el.id || '')].filter(Boolean);
    field.near = field.label || field.kind === 'radiogroup' ? '' : __bare(__near(el));
  }
  // Whole words only: "State" is not a loose way to say "United States".
  const holds = (text, wanted) => {
    for (let at = text.indexOf(wanted); at >= 0; at = text.indexOf(wanted, at + 1))
      if (!/[\p{L}\p{N}]/u.test(text.charAt(at - 1)) && !/[\p{L}\p{N}]/u.test(text.charAt(at + wanted.length))) return true;
    return false;
  };
  const score = (field, q) => {
    const wanted = __bare(q.label || q.name || q.text || '');
    if (!wanted) return 1;
    const plain = wanted.replace(/[^\p{L}\p{N}]/gu, ''), html = field.html.map(x => x.replace(/[^\p{L}\p{N}]/gu, ''));
    if (field.label === wanted) return 100;
    if (field.name === wanted) return 95;
    if (field.near === wanted) return 90;
    if (field.hint === wanted) return 85;
    if (html.includes(plain)) return 80;
    if (q.exact) return 0;
    if (holds(field.label, wanted)) return 60;
    if (holds(field.name, wanted)) return 55;
    if (holds(field.near, wanted)) return 50;
    if (holds(field.hint, wanted)) return 45;
    if (plain.length > 3 && html.some(x => x.includes(plain))) return 40;
    return 0;
  };
  const found = globalThis.__kliveFound = [];
  const results = queries.map(q => {
    const structural = {css: q.css, role: q.role, tag: q.tag, testId: q.testId, placeholder: q.placeholder};
    const only = Object.values(structural).some(Boolean);
    let hits;
    if (q.css || q.testId) {
      hits = __elements().filter(el => __match(el, structural)).map(el => __fieldAt(el)).filter((el, i, all) => all.indexOf(el) === i)
        .map(el => ({field: fields.find(f => f.el === el && f.kind !== 'radiogroup') || {el, kind: __kind(el) || 'dropdown', shown: __visibility(el).rendered, label: '', name: __bare(__name(el)), hint: '', html: [], near: ''}}));
    } else hits = fields.filter(field => !only || __match(field.el, structural)).map(field => ({field}));
    // A selector already says which element is meant; the name then only chooses between several.
    for (const hit of hits) hit.score = Math.max(score(hit.field, q), q.css || q.testId ? 1 : 0);
    hits = hits.filter(hit => hit.score > 0);
    for (const hit of hits) hit.score += (hit.field.shown ? 3 : 0) - (hit.field.kind === 'dropdown' && hit.field.el.getAttribute('aria-haspopup') === 'menu' ? 8 : 0);
    hits.sort((a, b) => b.score - a.score);
    return {total: hits.length, best: hits.slice(0, 40).map(hit => {
      let at = found.indexOf(hit.field.el);
      if (at < 0) at = found.push(hit.field.el) - 1;
      return Object.assign(__describe(hit.field.el, hit.field.kind), {score: hit.score, at, slot: __slots().indexOf(hit.field.el)});
    })};
  });
  return {error: __cssError, results, closest: fields.filter(x => x.shown).slice(0, 60).map(x => __describe(x.el, x.kind).label).filter(Boolean)};
"""

FORM_READ_JS = r"""
  return {fields: args[0].map(at => {
    const el = __slots()[at];
    if (!el || !el.isConnected) return {missing: true};
    const kind = __kind(el), box = el.closest && el.closest('form');
    let value = '', on = null;
    if (kind === 'text' || kind === 'combobox') value = String(el.value || '');
    else if (kind === 'editor') value = String(el.innerText || '');
    else if (kind === 'checkbox') on = typeof el.checked === 'boolean' ? el.checked : el.getAttribute('aria-checked') === 'true';
    else if (kind === 'radio' || kind === 'radiogroup') {
      const radios = kind === 'radiogroup' ? Array.from(el.querySelectorAll('[role=radio],input[type=radio]')) : __siblingsOf(el);
      const chosen = radios.find(x => x.checked === true || x.getAttribute('aria-checked') === 'true');
      value = chosen ? __label(chosen) || __name(chosen) || chosen.value || '' : ''; on = chosen === el;
    } else if (kind === 'select') value = Array.from(el.selectedOptions || []).map(x => (x.textContent || '').replace(/\s+/g, ' ').trim()).join(', ');
    let problem = '';
    if (!__sensitive(el)) {
      if (value && el.validity && !el.validity.valid && !el.validity.valueMissing) problem = el.validationMessage || '';
      const by = el.getAttribute('aria-invalid') === 'true' ? (el.getAttribute('aria-errormessage') || el.getAttribute('aria-describedby') || '') : '';
      const said = by.split(/\s+/).filter(Boolean).map(id => el.getRootNode().getElementById && el.getRootNode().getElementById(id)).filter(Boolean).map(x => x.innerText || '').join(' ');
      problem = problem || said;
    }
    return {value, on, kind, problem: __clip(problem, 200)};
  })};
"""

# What a submit would still complain about, in the forms that were just filled.
FORM_LEFT_JS = r"""
  const forms = new Set(__slots().filter(x => x && x.isConnected).map(x => x.form || x.closest('form')).filter(Boolean)), left = [];
  for (const form of forms) for (const el of form.elements) {
    if (el.disabled || !(el.required || el.getAttribute('aria-required') === 'true') || __slots().includes(el)) continue;
    const empty = el.type === 'checkbox' ? !el.checked : el.type === 'radio' ? !__siblingsOf(el).some(x => x.checked) : !String(el.value || '').trim();
    const label = __describe(el, __kind(el) || 'text').label || el.name;
    if (empty && (__kind(el) !== 'text' || __visibility(el).rendered) && label && !left.includes(label)) left.push(label);
  }
  return {left: left.slice(0, 12)};
"""


EXACT_NAME = 80


def form_fields(payload):
    """The fields as asked for, checked. (fields, error)."""
    raw = payload.get("fields")
    if not isinstance(raw, list) or not raw:
        return None, error_result("missing-fields", "fill_form needs fields: a list of {label or ref or name or css, value or checked}.")
    if len(raw) > MAX_FORM_FIELDS:
        return None, error_result("too-many-fields", "fill_form takes up to %d fields in one call; %d were given." %
                                  (MAX_FORM_FIELDS, len(raw)))
    fields = []
    tabs = set()
    for index, given in enumerate(raw):
        given = given if isinstance(given, dict) else {}
        spec = {"index": index, "secret": bool(given.get("secret")), "exact": given.get("exact") is True, "problem": None}
        spec["values"] = [str(value) for value in given["values"]] if isinstance(given.get("values"), list) and given["values"] else None
        content, error = split_entry(given)
        value = content.get("value")
        spec["checked"] = given["checked"] if isinstance(given.get("checked"), bool) else (value if isinstance(value, bool) else None)
        spec["value"] = None if value is None or isinstance(value, bool) else str(value)
        spec["query"] = {key: str(content[key]).strip() for key in LOCATOR_KEYS + ("text",)
                         if content.get(key) is not None and str(content[key]).strip()}
        if spec["exact"]:
            spec["query"]["exact"] = True
        spec["occurrence"] = given.get("occurrence") if isinstance(given.get("occurrence"), int) else None
        spec["ref"] = None
        if given.get("ref"):
            try:
                spec["ref"] = decode_ref(given["ref"])
                tabs.add(spec["ref"].get("tab"))
            except ValueError as ex:
                spec["problem"] = str(ex)
        elif not spec["query"]:
            spec["problem"] = "Nothing names this field: give ref, label, name, placeholder or css."
        if spec["problem"] is None and spec["value"] is None and spec["values"] is None and spec["checked"] is None:
            spec["problem"] = "Nothing was given to put in this field: pass value (value:\"\" empties it) or checked."
        fields.append(spec)
    if len(tabs) > 1:
        return None, error_result("mixed-tabs", "The fields' refs are from %d different tabs. One fill_form call works in one tab." % len(tabs))
    return fields, None


def asked_text(spec):
    if spec["values"]:
        return ", ".join(spec["values"])
    if spec["value"] is not None:
        return spec["value"]
    return "" if spec["checked"] is None else "checked" if spec["checked"] else "unchecked"


def adopt_field(world, spec, at):
    """Keeps the found element in the form's own list, so that it stays the same element from here on."""
    found = form_eval(world, "__slots()[args[0]]=globalThis.__kliveFound[args[1]];return {ok:true};", spec["index"], at)
    if found.get("ok"):
        spec["world"] = world


def find_fields(tab, worlds, specs, closest=None):
    """Finds the element behind each spec that has none yet. Sets spec['world'] and spec['about'], or
    spec['problem']."""
    named = []
    for spec in specs:
        spec["problem"] = None
        if not spec["ref"]:
            named.append(spec)
            continue
        ref = spec["ref"]
        world = next((item for item in worlds if item.get("id") == ref.get("frame")), None)
        if world is None:
            spec["problem"] = "The ref's frame is gone; inspect the page again."
            continue
        if challenge_provider(world.get("url")):
            spec["problem"] = "This field belongs to a human-verification widget; form filling does not touch those."
            continue
        world_found, item, error = select_control(tab, worlds, {}, ref)
        if error:
            if spec.get("about") and spec["about"].get("label"):
                # It was there when the call began and the page has drawn it again since.
                spec["again"] = dict(spec, ref=None, query={"label": spec["about"]["label"], "exact": True})
                find_fields(tab, worlds, [spec["again"]])
                if spec["again"].get("world") is not None and not spec["again"]["problem"]:
                    spec.update(world=spec["again"]["world"], about=spec["again"]["about"])
                    continue
            spec["problem"] = error["error"]["message"]
            continue
        about = form_eval(world_found, "const el=__fieldAt(globalThis.__kliveSelected);globalThis.__kliveFound=[el];"
                                       "return __describe(el,__kind(el)||'dropdown');")
        adopt_field(world_found, spec, 0)
        spec["about"] = about
    if not named:
        return
    hits = [[] for _ in named]
    names = []
    for world in worlds:
        if challenge_provider(world.get("url")):
            continue
        try:
            answer = form_eval(world, FORM_FIND_JS, [spec["query"] for spec in named])
        except (PageCrashed, DialogOpened):
            raise
        except Exception:
            continue
        if answer.get("error"):
            for spec in named:
                if spec["query"].get("css"):
                    spec["problem"] = "The CSS selector is invalid: " + bounded_text(answer["error"], 200)
        names.extend(answer.get("closest") or [])
        # The found list belongs to this pass, so what might be chosen is kept before the next one.
        for position, result in enumerate(answer.get("results") or []):
            hits[position].extend((world, about) for about in result.get("best") or [])
    claimed = {(id(pairs[0][0]), pairs[0][1]["at"]) for pairs in
               (sorted(item, key=lambda pair: -pair[1]["score"]) for item in hits) if pairs and pairs[0][1]["score"] >= EXACT_NAME}
    for position, spec in enumerate(named):
        if spec["problem"]:
            continue
        found = [(world, about) for world, about in sorted(hits[position], key=lambda pair: -pair[1]["score"])
                 if about["score"] >= EXACT_NAME or spec["query"].get("css") or spec["query"].get("testId")
                 or ((id(world), about["at"]) not in claimed and about.get("slot") in (-1, spec["index"]))]
        if spec["occurrence"] is not None:
            found = found[spec["occurrence"]:spec["occurrence"] + 1] if spec["occurrence"] >= 0 else []
        if not found:
            spec["problem"] = "No field on the page is called that."
            spec["closest"] = names[:15]
            continue
        top = [pair for pair in found if pair[1]["score"] == found[0][1]["score"]]
        if len(top) > 1 and spec["occurrence"] is None and wants_group(spec):
            top = [pair for pair in top if pair[1]["kind"] == "radiogroup"] or top
        if len(top) > 1 and spec["occurrence"] is None:
            spec["problem"] = "%d fields fit that name equally well. Use a ref, or occurrence (0 is the first)." % len(top)
            spec["closest"] = ["%s (%s)" % (pair[1]["label"], pair[1]["kind"]) for pair in top[:8]]
            continue
        adopt_field(top[0][0], spec, top[0][1]["at"])
        spec["about"] = top[0][1]


def find_one_field(tab, worlds, payload):
    """The field a name means, for the operations on one field. Labels are elements too, and come before
    what they label, so looking for any element of that name finds the label. (world, item, which of several
    it is) or three times None."""
    query = {key: str(payload[key]).strip() for key in LOCATOR_KEYS + ("text",)
             if payload.get(key) is not None and str(payload[key]).strip()}
    if payload.get("exact") is True:
        query["exact"] = True
    hits = []
    for world in worlds:
        try:
            answer = form_eval(world, "globalThis.__kliveForm=[];" + FORM_FIND_JS, [query])
        except (PageCrashed, DialogOpened):
            raise
        except Exception:
            continue
        for result in answer.get("results") or []:
            hits.extend((world, about) for about in result.get("best") or [])
    hits.sort(key=lambda pair: -pair[1]["score"])
    if not hits:
        return None, None, None
    best = [pair for pair in hits if pair[1]["score"] == hits[0][1]["score"]]
    occurrence = max(0, int(payload.get("occurrence") or 0))
    for pairs in (best, hits):
        if occurrence < len(pairs):
            world, item = point_at(tab, pairs[occurrence][0], "globalThis.__kliveFound[%d]" % pairs[occurrence][1]["at"])
            which = None
            if occurrence == 0 and len(best) > 1:
                which = "%d fields fit that name equally well. This is the first of them, %s. For another, use its ref, or occurrence 1 to %d." % (
                    len(best), "'%s'" % bounded_text(best[0][1].get("label") or "", 120), len(best) - 1)
            return world, item, which
    return None, None, None


def point_at(tab, world, node):
    """Makes a node the selected element. (world, item) or (None, None)."""
    path = form_eval(world, "const el=%s;return {path:el&&el.isConnected?__pathOf(el):null};" % node).get("path")
    raw = raw_item_for_path(world, path) if path else {"missing": True}
    if raw.get("missing"):
        return None, None
    return world, sanitize_control(raw["item"], tab, world)


def wants_group(spec):
    return spec["checked"] is None and spec["value"] is not None


def as_switch(spec):
    """True or False when the entry reads as on or off, else None."""
    if spec["checked"] is not None:
        return spec["checked"]
    word = (spec["value"] or "").strip().lower()
    if word in ("true", "yes", "on", "1", "checked", "check", "x"):
        return True
    if word in ("false", "no", "off", "0", "unchecked", "uncheck", ""):
        return False
    return None


def enter_field(session, tab, spec, deadline):
    """Puts one field in the state asked for. {ok, note, error, options}."""
    world, about = spec["world"], spec["about"]
    kind = about.get("kind")
    placed = form_eval(world, "const el=__slots()[args[0]];if(!el||!el.isConnected)return {missing:true};"
                              "globalThis.__kliveSelected=el;const v=__visibility(el);if(v.rendered&&!v.inViewport)el.scrollIntoView({block:'center',behavior:'auto'});"
                              "return {disabled:__disabled(el),readonly:!!el.readOnly};", spec["index"])
    if placed.get("missing"):
        return {"missing": True}
    if placed.get("disabled"):
        return {"error": "The field is disabled. Something before it has to be filled or ticked first."}
    if kind == "file":
        return {"error": "This is a file field: attach the file with computer_upload_file."}
    if kind in ("text", "combobox", "editor") and spec["value"] is None:
        if spec["values"] and len(spec["values"]) == 1:
            spec["value"] = spec["values"][0]
        elif kind != "combobox" or not spec["values"]:
            return {"error": "This is a text field: pass its content as value."}
    if kind == "text" and placed.get("readonly"):
        return {"error": "The field is read-only. A picker of the page probably fills it: open that and choose there."}
    secret = {"secret": spec["secret"] or about.get("sensitive"), "strict": bool(about.get("exact"))}
    if kind in ("text", "editor") or (kind == "combobox" and spec["value"] == ""):
        outcome = fill_and_verify(session, world, spec["value"], secret)
        if outcome.get("reformatted"):
            outcome["note"] = "The page wrote it in its own format."
    elif kind == "checkbox" or (kind == "radio" and (spec["checked"] is not None or as_switch(spec) is True)):
        wanted = as_switch(spec)
        if wanted is None:
            own = form_eval(world, "const el=globalThis.__kliveSelected;return {is:[__label(el),__name(el),el.value||''].some(x=>__norm(x)===__norm(args[0]))};",
                            spec["value"] or "")
            if not own.get("is"):
                return {"error": "This is a tick box: pass checked true or false."}
            wanted = True
        spec["on"] = wanted
        outcome = set_checked(session, world, wanted)
    elif kind in ("radio", "radiogroup"):
        if spec["value"] is None:
            return {"error": "Pass the text of the choice as value."}
        picked = form_eval(world, r"""
          const el=globalThis.__kliveSelected,radios=__kind(el)==='radiogroup'?Array.from(el.querySelectorAll('[role=radio],input[type=radio]')):__siblingsOf(el);
          const want=__norm(args[0]),names=radios.map(x=>__norm(__label(x)||__name(x))),tiers=[
            i=>names[i]===want||__norm(radios[i].value||radios[i].getAttribute('data-value')||'')===want,i=>names[i].startsWith(want),i=>names[i].includes(want)];
          for(const test of (args[1]?tiers.slice(0,1):tiers)){const hits=radios.map((_,i)=>i).filter(test);
            if(hits.length===1){globalThis.__kliveSelected=radios[hits[0]];return {name:__label(radios[hits[0]])||__name(radios[hits[0]])};}
            if(hits.length>1)break;}
          return {error:'No single choice reads that.',options:radios.map(x=>__label(x)||__name(x)||x.value||'').slice(0,40)};""", spec["value"], spec["exact"])
        if picked.get("error"):
            return picked
        spec["choice"] = picked.get("name")
        outcome = set_checked(session, world, True)
    elif kind == "select":
        choice = {"values": spec["values"]} if spec["values"] else {"value": spec["value"]}
        if not spec["values"] and spec["value"] is None:
            return {"error": "This is a list: pass the text of the option as value."}
        outcome = select_native(world, dict(choice, exact=spec["exact"]))
        spec["choice"] = ", ".join(outcome.get("selectedTexts") or [])
    else:
        choices = spec["values"] or ([spec["value"]] if spec["value"] else [])
        outcome = choose_custom(session, world, choices, spec["exact"], deadline)
        spec["choice"] = outcome.get("shows")
        spec["options"] = outcome.get("option")
    if outcome.get("missing"):
        return {"missing": True}
    if outcome.get("error"):
        return {"error": outcome["error"], "options": outcome.get("options"), "actual": outcome.get("actual")}
    return {"ok": True, "note": outcome.get("note")}


def field_holds(spec, read):
    """Whether what the page shows now is what was asked for: (True, False or None when it cannot be read)."""
    if read.get("missing"):
        return None
    kind = spec["about"].get("kind")
    if kind in ("text", "editor") or (kind == "combobox" and spec["value"] == ""):
        return same_entry(read.get("value") or "", spec["value"], kind == "editor", bool(spec["about"].get("exact"))) is not None
    if "on" in spec:
        return read.get("on") is spec["on"]
    if kind in ("radio", "radiogroup", "select"):
        return loose_text(read.get("value")) == loose_text(spec.get("choice"))
    return None


def fill_form(session, tab, worlds, payload):
    specs, error = form_fields(payload)
    if error:
        return error
    deadline = time.time() + max(3, min(120, int(payload.get("timeoutMs") or 45000) / 1000.0))
    results = {}
    stopped = None
    session.stop_on_dialog = True

    def attempt(spec):
        """Enters one field, and finds it again when the page drew it anew in the meantime."""
        until = min(deadline, time.time() + 2.5)
        while True:
            if spec.get("world") is None or spec["problem"]:
                # A field can come up only once the one before it is filled.
                find_fields(tab, worlds, [spec])
                if spec["problem"]:
                    if time.time() >= until:
                        return {"error": spec["problem"], "closest": spec.get("closest")}
                    time.sleep(0.2)
                    continue
            outcome = enter_field(session, tab, spec, min(deadline, time.time() + 15))
            if not outcome.get("missing"):
                return outcome
            spec["world"] = None
            if time.time() >= until:
                return {"error": "The page replaced the field while it was being filled."}
            time.sleep(0.1)

    try:
        for world in worlds:
            form_eval(world, "globalThis.__kliveForm=[];return {};")
        asked_right = [spec for spec in specs if not spec["problem"]]
        find_fields(tab, worlds, asked_right)
        for spec in specs:
            if spec["problem"] and spec not in asked_right:
                results[spec["index"]] = {"error": spec["problem"]}
            elif time.time() >= deadline:
                results[spec["index"]] = {"error": "Not reached: the time for this call ran out. Send the remaining fields in another call."}
            else:
                try:
                    results[spec["index"]] = attempt(spec)
                except (PageCrashed, DialogOpened):
                    raise
                except Exception as ex:
                    results[spec["index"]] = {"error": bounded_text(ex, 300)}
        # Fields affect each other: a late one can clear an early one. So the whole form is read once
        # everything is in, a field that lost its value gets it again, and the last look is what counts.
        entered = [spec for spec in specs if results[spec["index"]].get("ok")]
        for last in (False, True):
            time.sleep(0.15)
            for spec, read in read_fields(entered):
                holds = field_holds(spec, read)
                outcome = results[spec["index"]]
                outcome["read"] = read
                if holds is not False:
                    continue
                if not last and time.time() < deadline:
                    try:
                        results[spec["index"]] = dict(attempt(spec), again=True)
                    except (PageCrashed, DialogOpened):
                        raise
                    except Exception as ex:
                        results[spec["index"]] = {"error": bounded_text(ex, 300)}
                else:
                    outcome.update(ok=False, error="The field took the value and lost it again; the page changed it after another field was filled.")
            entered = [spec for spec in entered if results[spec["index"]].get("ok")]
        left = []
        for world in worlds:
            try:
                left.extend(form_eval(world, FORM_LEFT_JS).get("left") or [])
            except (PageCrashed, DialogOpened):
                raise
            except Exception:
                continue
    except (PageCrashed, DialogOpened) as ex:
        stopped, left = str(ex), []
    finally:
        session.stop_on_dialog = False

    fields = []
    for spec in specs:
        outcome = results.get(spec["index"]) or {"error": "Not reached: " + (stopped or "the call ended early.")}
        about = spec.get("about") or {}
        read = outcome.get("read") or {}
        hidden = spec["secret"] or about.get("sensitive")
        entry = {"index": spec["index"], "field": about.get("label") or spec["query"].get("label") or spec["query"].get("name")
                 or spec["query"].get("css") or spec["query"].get("placeholder") or "field %d" % (spec["index"] + 1),
                 "kind": about.get("kind"), "ok": bool(outcome.get("ok"))}
        if hidden:
            entry["secret"] = True
        else:
            entry["asked"] = bounded_text(asked_text(spec), 160)
            actual = outcome.get("actual") if not outcome.get("ok") else None
            if read and not read.get("missing"):
                if "on" in spec:
                    actual = "checked" if read.get("on") else "unchecked"
                elif about.get("kind") in ("dropdown", "combobox") and spec.get("choice"):
                    actual = read.get("value") or spec["choice"]
                else:
                    actual = read.get("value")
            if actual is not None:
                entry["actual"] = bounded_text(actual, 160)
        for key, value in (("error", outcome.get("error")), ("note", outcome.get("note")),
                           ("options", outcome.get("options")), ("closest", outcome.get("closest")),
                           ("pageSays", read.get("problem"))):
            if value and not (hidden and key == "options"):
                entry[key] = value
        fields.append({key: value for key, value in entry.items() if value is not None})
    failed = [entry for entry in fields if not entry["ok"]]
    result = {"ok": not failed, "filled": len(fields) - len(failed), "failed": len(failed), "fields": fields}
    if left:
        result["stillRequired"] = left[:12]
    if failed:
        message = "%d of %d fields %s not as asked." % (len(failed), len(fields), "is" if len(failed) == 1 else "are")
        if len(failed) < len(fields):
            message += " The others are filled and stay so: send only the failed ones again."
        if stopped:
            message += " " + stopped
        result["error"] = {"code": "form-incomplete", "message": message}
    return result


def read_fields(specs):
    """(spec, what its field holds now) for each spec, one trip per document."""
    out = []
    for world in {id(spec["world"]): spec["world"] for spec in specs}.values():
        mine = [spec for spec in specs if spec["world"] is world]
        try:
            answer = form_eval(world, FORM_READ_JS, [spec["index"] for spec in mine]).get("fields") or []
        except (PageCrashed, DialogOpened):
            raise
        except Exception:
            answer = []
        out.extend((spec, answer[at] if at < len(answer) else {"missing": True}) for at, spec in enumerate(mine))
    return out


def wait_page_ready(session, timeout_seconds=20):
    deadline = time.time() + max(0.1, timeout_seconds)
    last = {"readyState": "unknown", "url": "", "title": ""}
    while time.time() < deadline:
        try:
            value = session.evaluate(
                "(() => ({readyState:document.readyState,url:location.href,title:document.title}))()",
                timeout=min(5, max(1, deadline - time.time())))
            if isinstance(value, dict):
                last = value
                if value.get("readyState") in ("interactive", "complete"):
                    return last
        except Exception:
            pass
        time.sleep(0.2)
    return last


def control_state_matches(item, state):
    state = (state or "visible").strip().lower()
    if state == "attached":
        return item is not None
    if state == "detached":
        return item is None
    if state == "visible":
        return item is not None and item.get("visible") and item.get("inViewport")
    if state == "hidden":
        return item is None or not item.get("visible") or not item.get("inViewport")
    if state == "enabled":
        return item is not None and not item.get("disabled")
    if state == "disabled":
        return item is not None and bool(item.get("disabled"))
    if state == "checked":
        return item is not None and item.get("checked") is True
    if state == "unchecked":
        return item is not None and item.get("checked") is False
    if state == "focused":
        return item is not None and bool(item.get("focused"))
    if state == "editable":
        return item is not None and bool(item.get("editable")) and not item.get("readonly")
    if state == "filled":
        return item is not None and bool(item.get("hasValue"))
    if state == "empty":
        return item is not None and not bool(item.get("hasValue"))
    raise ValueError("wait state must be attached, detached, visible, hidden, enabled, disabled, "
                     "checked, unchecked, focused, editable, filled, or empty.")


def any_match_visible(tab, worlds, payload):
    locator = locator_from_payload(payload)
    for world in worlds:
        found = collect_world(world["session"], tab, world, locator, MAX_CONTROL_SCAN, True)
        if found["total"] > len(found["items"]):
            return True  # more than the scan can vouch for
        if any(not control_state_matches(item, "hidden") for item in found["items"]):
            return True
    return False


# ── has the page settled ─────────────────────────────────────────────────────────────────────
# "Loaded" says nothing about a page that fetches and draws its content afterwards. Settled means the
# document stopped changing and no request is in flight, for half a second.
SETTLED_NAMES = ("settled", "networkidle", "network_idle", "network-idle", "idle", "quiet", "stable")
# A request this old, with everything else quiet, is a connection the page keeps open rather than
# something it is waiting for.
LONG_LIVED_SECONDS = 8.0


class NetworkWatch(object):
    """The requests a page has in flight, read from one session's Network events. A session only hears
    of requests that start while it is attached, so an operation leaves its open ones for the next."""
    # Open for as long as the page likes, or of no consequence to what it shows.
    IGNORED_TYPES = ("WebSocket", "EventSource", "Ping", "Media", "Prefetch", "CSPViolationReport", "Preflight")

    def __init__(self, session):
        self.pending = {}
        self.inherited = set()
        self.starts = {}
        self.changed_at = time.time()
        session.network = self

    @classmethod
    def start(cls, session):
        """None when the page cannot be watched: that must not fail the operation it accompanies."""
        try:
            watch = cls(session)
            session.call("Network.enable", {"maxTotalBufferSize": 0, "maxResourceBufferSize": 0}, timeout=5)
            return watch
        except Exception:
            session.network = None
            return None

    @staticmethod
    def _key(url):
        # Cache-busting timestamps make every round of the same poll look like a new address.
        return re.sub(r"\d{10,}", "#", url)

    def take(self, method, params):
        request_id = params.get("requestId")
        now = time.time()
        if method == "Network.requestWillBeSent":
            url = (params.get("request") or {}).get("url") or ""
            if params.get("type") in self.IGNORED_TYPES or not url.lower().startswith(("http:", "https:")):
                return
            starts = self.starts.setdefault(self._key(url), [])
            if not starts or now - starts[-1] >= 0.25:
                starts.append(now)
            self.pending[request_id] = {"url": url, "type": params.get("type") or "", "since": now}
            if not self.repeats(url):
                self.changed_at = now
        elif method in ("Network.loadingFinished", "Network.loadingFailed"):
            entry = self.pending.pop(request_id, None)
            self.inherited.discard(request_id)
            if entry and not self.repeats(entry["url"]):
                self.changed_at = now

    def repeats(self, url):
        """The same address asked for over and over is the page polling, which never ends."""
        return len(self.starts.get(self._key(url)) or ()) >= 3

    def in_flight(self, now=None):
        now = now or time.time()
        return [dict(entry, age=now - entry["since"]) for entry in self.pending.values()
                if not self.repeats(entry["url"])]

    def leave_for_next_call(self, tab):
        now = time.time()
        waiting = [{"id": key, "url": entry["url"], "type": entry["type"], "since": entry["since"]}
                   for key, entry in self.pending.items() if now - entry["since"] < 60][:40]
        change_browser_state("inflight", lambda part: (part.clear(), part.update({tab.get("id"): waiting})
                                                       if waiting else None))

    def take_over(self, tab):
        for entry in (load_browser_state().get("inflight") or {}).get(tab.get("id")) or []:
            if entry.get("id") and time.time() - float(entry.get("since") or 0) < 60:
                self.pending.setdefault(entry["id"], {
                    "url": entry.get("url") or "", "type": entry.get("type") or "", "since": float(entry["since"])})
                self.inherited.add(entry["id"])

    def forget_finished(self, session):
        """An inherited request may have ended between the two calls. The page's own record says so."""
        asked = [{"id": key, "url": self.pending[key]["url"], "since": self.pending[key]["since"] * 1000}
                 for key in self.inherited if key in self.pending]
        if not asked:
            return
        done = session.evaluate(
            "(()=>{const asked=%s,all=performance.getEntriesByType('resource');"
            "return asked.filter(x=>x.since<performance.timeOrigin-200||all.some(e=>e.name===x.url.split('#')[0]"
            "&&e.responseEnd>0&&performance.timeOrigin+e.startTime>=x.since-300)).map(x=>x.id);})()"
            % json.dumps(asked), timeout=5) or []
        for key in done:
            self.pending.pop(key, None)
            self.inherited.discard(key)


# One observer per document, in the helper's own world. A part that keeps changing without growing
# (a clock, a rotating banner) is named but not waited for; text that grows is still arriving.
QUIET_JS = r"""
(() => {
  const now = () => performance.now();
  const clip = (x, n) => String(x == null ? '' : x).replace(/\s+/g, ' ').trim().slice(0, n);
  const describe = el => {
    if (!el || !el.tagName) return 'the document';
    const id = el.id ? '#' + clip(el.id, 40) : '';
    const label = clip(el.getAttribute('aria-label') || (el.children.length ? '' : el.textContent), 50);
    return el.tagName.toLowerCase() + id + (label ? ' "' + label + '"' : '');
  };
  let state = globalThis.__kliveQuiet;
  if (!state) {
    state = globalThis.__kliveQuiet = {last: now(), lastEl: null, parts: new Map(), roots: new WeakSet()};
    const observer = new MutationObserver(records => {
      const at = now(), hit = new Set();
      for (const record of records) {
        const el = record.target.nodeType === 1 ? record.target : record.target.parentElement;
        hit.add(el || document.documentElement);
        for (const node of record.addedNodes) if (node.nodeType === 1) state.watchInside(node);
      }
      for (const el of hit) {
        const size = el ? (el.textContent || '').length : 0;
        let part = state.parts.get(el);
        if (!part) { part = {count: 0, at: -1000, size}; if (state.parts.size < 4000) state.parts.set(el, part); }
        if (at - part.at > 80) part.count++;
        part.at = at;
        if (part.count >= 4 && Math.abs(size - part.size) <= 24) { part.ticker = true; continue; }
        if (Math.abs(size - part.size) > 24) { part.size = size; part.count = Math.min(part.count, 1); part.ticker = false; }
        state.last = at; state.lastEl = el;
      }
    });
    const options = {subtree: true, childList: true, characterData: true, attributes: true,
      attributeFilter: ['disabled', 'hidden', 'open', 'src', 'href', 'aria-busy', 'aria-hidden', 'aria-disabled', 'aria-expanded']};
    state.watch = root => { if (!state.roots.has(root)) { state.roots.add(root); observer.observe(root, options); } };
    state.watchInside = node => {
      if (node.shadowRoot) { state.watch(node.shadowRoot); state.watchInside(node.shadowRoot); }
      for (const el of node.querySelectorAll('*')) if (el.shadowRoot) { state.watch(el.shadowRoot); state.watchInside(el.shadowRoot); }
    };
    state.watch(document); state.watchInside(document);
  }
  const shown = el => { const r = el.getBoundingClientRect(), s = getComputedStyle(el);
    return r.width > 1 && r.height > 1 && s.visibility !== 'hidden' && s.display !== 'none' && Number(s.opacity || 1) > 0; };
  const busy = Array.from(document.querySelectorAll(
    '[aria-busy="true"],progress:not([value]),[role=progressbar]:not([aria-valuenow])')).filter(shown).slice(0, 4).map(describe);
  return {quietFor: now() - state.last, last: state.lastEl ? describe(state.lastEl) : '', busy, readyState: document.readyState,
    tickers: Array.from(state.parts).filter(([el, part]) => part.ticker && now() - part.at < 5000).slice(0, 4).map(([el]) => describe(el))};
})()"""


def wait_settled(payload, tab, session):
    timeout_ms = max(500, min(120000, int(payload.get("timeoutMs") or payload.get("maxMs") or 15000)))
    quiet = max(0.2, min(5.0, int(payload.get("quietMs") or 500) / 1000.0))
    started = time.time()
    deadline = started + timeout_ms / 1000.0
    session.call("Page.enable", timeout=8)
    watch = NetworkWatch.start(session)
    if watch:
        watch.take_over(tab)
    worlds, moving, tickers, ready = [], ["the page has not answered yet"], [], "unknown"
    # When the set of documents last changed: their observers start from nothing.
    documents_at = started
    problem = None
    try:
        while True:
            now = time.time()
            quiet_for, busy, last = 1e9, [], ""
            try:
                if not worlds:
                    worlds, _ = isolated_worlds(session, tab)
                    documents_at = now
                tickers = []
                for world in worlds:
                    if world.get("owned"):
                        # Another site's frame: what it does inside is its own affair, once it has loaded.
                        if world["session"].evaluate("document.readyState", timeout=3) == "loading":
                            busy.append("the frame %s is loading" % safe_url(world.get("url") or "", 120))
                        continue
                    seen = world["session"].evaluate_in_context(QUIET_JS, world.get("contextId"), timeout=6).get("value") or {}
                    if float(seen.get("quietFor") or 0) < quiet_for * 1000:
                        quiet_for, last = float(seen.get("quietFor") or 0) / 1000.0, seen.get("last") or ""
                    busy.extend("%s is marked busy" % item for item in seen.get("busy") or [])
                    tickers.extend(seen.get("tickers") or [])
                    if not world.get("depth"):
                        ready = seen.get("readyState") or "unknown"
                if watch:
                    watch.forget_finished(session)
                problem = None
            except PageCrashed:
                raise
            except Exception as ex:
                # A document went away under the probe: the page is navigating.
                close_owned_worlds(worlds)
                worlds, problem, quiet_for, documents_at = [], bounded_text(ex, 200), 0.0, now
            now = time.time()
            requests = watch.in_flight(now) if watch else []
            waited = min(now - documents_at, quiet_for)
            fresh = [entry for entry in requests if entry["age"] < LONG_LIVED_SECONDS]
            old = [entry for entry in requests if entry["age"] >= LONG_LIVED_SECONDS]
            moving = []
            if problem:
                moving.append("the page is being replaced")
            elif waited < quiet:
                moving.append("the document is still changing" + (" (%s)" % last if last else ""))
            for entry in sorted(fresh, key=lambda item: -item["age"])[:5]:
                moving.append("%s has been loading for %.1f s" % (safe_url(entry["url"], 160), entry["age"]))
            if len(fresh) > 5:
                moving.append("%d more requests" % (len(fresh) - 5))
            if not fresh and watch and now - watch.changed_at < quiet:
                moving.append("requests are still coming and going")
            moving.extend(busy[:4])
            open_ended = []
            if ready != "complete" and not problem:
                if min(now - started, quiet_for) >= LONG_LIVED_SECONDS and ready == "interactive":
                    open_ended.append("the page's load event has not fired")
                else:
                    moving.append("the page is still loading (%s)" % ready)
            if not moving:
                open_ended.extend("%s has been open for %.0f s" % (safe_url(entry["url"], 160), entry["age"])
                                  for entry in old[:4])
                result = {"ok": True, "condition": {"settled": True}, "elapsedMs": int((now - started) * 1000)}
                if open_ended:
                    result["stillOpen"] = open_ended
                if tickers:
                    result["keepsChanging"] = tickers[:4]
                change_browser_state("inflight", lambda part: part.pop(tab.get("id"), None))
                return result
            if now >= deadline:
                return error_result(
                    "timeout", "The page did not settle within %d ms. Still moving: %s. What is on the page can be used "
                    "all the same if the part you need is there." % (timeout_ms, "; ".join(moving)),
                    stillMoving=moving, keepsChanging=tickers[:4] or None)
            time.sleep(min(0.12, max(0.01, deadline - now)))
    finally:
        close_owned_worlds(worlds)


def wait_for_control(payload, tab, index, session, decoded_ref, before_tabs):
    # Compatibility vocabulary used by ContainerToolAdapter's public action schema.
    condition = str(payload.get("condition") or "").strip().lower()
    wait_for = str(payload.get("waitFor") or "").strip()
    if condition in SETTLED_NAMES or (condition in ("", "ready") and (
            wait_for.lower() if condition else str(payload.get("readyState") or payload.get("loadState") or "").lower())
            in SETTLED_NAMES):
        return wait_settled(payload, tab, session)
    if condition:
        if condition in ("text", "selector", "url", "gone") and not wait_for:
            return error_result(
                "invalid-wait", "condition=%s requires a non-empty waitFor value." % condition)
        payload = dict(payload)
        if condition == "text":
            # Page text is not necessarily an actionable control. Probe body.innerText directly
            # instead of feeding the phrase to the semantic control locator (where ancestor text
            # commonly creates ambiguous matches).
            payload["pageText"] = wait_for
        elif condition == "selector":
            payload["css"] = wait_for
            payload["state"] = "visible"
        elif condition == "url":
            payload["urlContains"] = wait_for
        elif condition == "ready":
            payload["readyState"] = wait_for or "complete"
        elif condition == "gone":
            # Public contract: gone is the detached/hidden counterpart to condition=selector.
            payload["css"] = wait_for
            payload["state"] = "hidden"
        else:
            return error_result(
                "invalid-wait",
                "condition must be text, selector, url, ready, settled, or gone.")
    timeout_ms = max(50, min(120000, int(payload.get("timeoutMs") or payload.get("maxMs") or 15000)))
    poll_ms = max(50, min(2000, int(payload.get("pollMs") or 200)))
    state_name = str(payload.get("state") or ("visible" if decoded_ref or locator_from_payload(payload)
                                              else "")).strip().lower()
    url_contains = str(payload.get("urlContains") or "")
    url_regex_text = str(payload.get("urlRegex") or "")
    title_contains = str(payload.get("titleContains") or "")
    wanted_ready = str(payload.get("readyState") or payload.get("loadState") or "").strip().lower()
    page_text = str(payload.get("pageText") or payload.get("waitForText") or "")
    native_wanted = payload.get("nativeDialog")
    network_idle_ms = max(0, min(30000, int(payload.get("networkIdleMs") or 0)))
    if len(url_regex_text) > 500:
        return error_result("invalid-wait", "urlRegex is too long.")
    try:
        url_regex = re.compile(url_regex_text) if url_regex_text else None
        if state_name:
            control_state_matches(None, state_name)
    except (ValueError, re.error) as ex:
        return error_result("invalid-wait", str(ex))
    if not any((state_name, url_contains, url_regex, title_contains, wanted_ready,
                page_text, native_wanted is not None, network_idle_ms)):
        wanted_ready = "complete"

    deadline = time.time() + timeout_ms / 1000.0
    last_item = None
    last_state = {}
    last_error = None
    while True:
        worlds = []
        try:
            worlds, warnings = isolated_worlds(session, tab)
            item = None
            selection_unresolved = False
            if state_name:
                world, item, selection_error = select_control(tab, worlds, payload, decoded_ref)
                if selection_error:
                    code = selection_error.get("error", {}).get("code")
                    if code == "invalid-selector":
                        # A bad selector never starts matching; waiting it out only hides the typo.
                        return selection_error
                    if state_name in ("detached", "hidden") and code in (
                            "not-found", "stale-ref", "stale-target", "occurrence-out-of-range"):
                        item = None
                    elif state_name == "hidden" and code == "ambiguous" and \
                            not any_match_visible(tab, worlds, payload):
                        # Several matches, none of them showing: that is hidden.
                        item = None
                    else:
                        # Ambiguous or uninspectable is not "absent": the control may still be there.
                        last_error = selection_error
                        item = None
                        selection_unresolved = True
                else:
                    last_error = None
            last_item = item
            try:
                probe = session.evaluate(
                    "(() => {const entries=performance.getEntriesByType('resource');"
                    "const latest=entries.reduce((m,x)=>Math.max(m,x.responseEnd||x.startTime||0),0);"
                    "return {url:location.href,title:document.title,readyState:document.readyState,"
                    "pageText:%s,networkQuietFor:Math.max(0,performance.now()-latest)};})()" %
                    (json.dumps(page_text.lower()) +
                     " ? (document.body?.innerText||'').toLowerCase().includes(" +
                     json.dumps(page_text.lower()) + ") : true"),
                    timeout=5) or {}
            except Exception as ex:
                probe = {"url": tab.get("url") or "", "title": tab.get("title") or "",
                         "readyState": "unknown", "pageText": False, "networkQuietFor": 0,
                         "error": bounded_text(ex, 240)}
            dialog = detect_native_dialog()
            tabs_now = list_tabs()
            popup_ids = [candidate.get("id") for candidate in tabs_now
                         if candidate.get("id") not in before_tabs]
            conditions = []
            if state_name:
                conditions.append(not selection_unresolved and control_state_matches(item, state_name))
            if url_contains:
                conditions.append(url_contains.lower() in str(probe.get("url") or "").lower())
            if url_regex:
                conditions.append(bool(url_regex.search(str(probe.get("url") or ""))))
            if title_contains:
                conditions.append(title_contains.lower() in str(probe.get("title") or "").lower())
            if wanted_ready:
                if wanted_ready in ("domcontentloaded", "interactive"):
                    conditions.append(probe.get("readyState") in ("interactive", "complete"))
                elif wanted_ready in ("load", "complete"):
                    conditions.append(probe.get("readyState") == "complete")
                else:
                    conditions.append(str(probe.get("readyState") or "").lower() == wanted_ready)
            if page_text:
                conditions.append(bool(probe.get("pageText")))
            if native_wanted is not None:
                conditions.append(bool(dialog.get("open")) == bool(native_wanted))
            if network_idle_ms:
                conditions.append(float(probe.get("networkQuietFor") or 0) >= network_idle_ms)
            last_state = {
                "url": safe_url(probe.get("url") or ""), "title": bounded_text(probe.get("title") or "", 300),
                "readyState": probe.get("readyState"), "nativeDialog": dialog,
                "popupTabIds": popup_ids[:20], "warnings": warnings[:8],
            }
            if conditions and all(conditions):
                return {
                    "ok": True, "condition": {
                        "state": state_name or None, "urlContains": url_contains or None,
                        "urlRegex": url_regex_text or None, "titleContains": title_contains or None,
                        "readyState": wanted_ready or None, "pageTextFound": bool(page_text) or None,
                        "nativeDialog": native_wanted, "networkIdleMs": network_idle_ms or None,
                    },
                    "control": item, "state": last_state,
                    "elapsedMs": max(0, timeout_ms - int(max(0, deadline - time.time()) * 1000)),
                }
        except Exception as ex:
            last_error = error_result("wait-probe-failed", bounded_text(ex, 500))
        finally:
            close_owned_worlds(worlds)
        if time.time() >= deadline:
            detail = last_error.get("error") if isinstance(last_error, dict) else last_error
            return error_result(
                "timeout", "The structured wait timed out after %dms." % timeout_ms,
                lastControl=last_item, lastState=last_state, lastError=detail)
        time.sleep(min(poll_ms / 1000.0, max(0.01, deadline - time.time())))


SCRIPT_BLOCKS = [
    (re.compile(r"\bdocument\s*\.\s*cookie\b", re.I), "document.cookie"),
    (re.compile(r"\b(cookieStore|localStorage|sessionStorage|indexedDB|caches)\b", re.I), "browser storage"),
    (re.compile(r"\bnavigator\s*\.\s*credentials\b", re.I), "stored credentials"),
    (re.compile(r"\b(password|passwd)\b", re.I), "password data"),
    (re.compile(r"(?:\.|\[\s*['\"])\s*value(?:['\"]\s*\])?\b", re.I), "input values"),
    (re.compile(r"\b(FormData|XMLHttpRequest|WebSocket|EventSource|sendBeacon)\b", re.I), "network/form exfiltration"),
    (re.compile(r"\bfetch\s*\(", re.I), "network requests"),
    (re.compile(r"\b(?:location|document\s*\.\s*location)\s*=", re.I), "scripted network navigation"),
]
SENSITIVE_RESULT_KEY = re.compile(
    r"authorization|cookie|credential|password|secret|storage|token|value", re.I)


def sanitize_script_result(value, depth=0):
    if depth > 5:
        return "<max-depth>"
    if value is None or isinstance(value, (bool, int, float)):
        if isinstance(value, float) and (math.isnan(value) or math.isinf(value)):
            return str(value)
        return value
    if isinstance(value, str):
        return bounded_text(value, 2000)
    if isinstance(value, list):
        items = [sanitize_script_result(item, depth + 1) for item in value[:80]]
        if len(value) > 80:
            items.append("<truncated>")
        return items
    if isinstance(value, dict):
        result = {}
        for key, item in list(value.items())[:80]:
            key = bounded_text(key, 160)
            result[key] = "<redacted>" if SENSITIVE_RESULT_KEY.search(key) \
                else sanitize_script_result(item, depth + 1)
        if len(value) > 80:
            result["<truncated>"] = True
        return result
    return bounded_text(value, 1000)


def run_guarded_script(payload, worlds):
    code = payload.get("script")
    expression = payload.get("expression")
    if code is None and expression is None:
        return error_result("missing-script", "script requires 'script' (function body) or 'expression'.")
    source = str(expression if expression is not None else code)
    if not source.strip():
        return error_result("missing-script", "The script is empty.")
    if len(source) > 16000:
        return error_result("script-too-large", "The guarded script is limited to 16,000 characters.")
    for pattern, label in SCRIPT_BLOCKS:
        if pattern.search(source):
            return error_result(
                "script-blocked",
                "The last-resort script was blocked because it references %s. "
                "Use structured controls; cookie/storage/password/input-value/network reads are not exposed." % label)
    frame_id = str(payload.get("frameId") or "")
    world = next((item for item in worlds if item.get("id") == frame_id), None) if frame_id else \
        next((item for item in worlds if item.get("depth") == 0), worlds[0] if worlds else None)
    if not world:
        return error_result("frame-not-found", "The requested script frame is not available.")
    if expression is not None:
        wrapped = "(async()=>await (" + source + "))()"
    else:
        wrapped = "(async()=>{ \"use strict\";\n" + source + "\n})()"
    try:
        script_timeout = payload.get("timeoutSeconds")
        if script_timeout is None:
            script_timeout = max(1, math.ceil(int(payload.get("timeoutMs") or 10000) / 1000.0))
        remote = world["session"].evaluate_in_context(
            wrapped, world.get("contextId"), timeout=max(1, min(120, int(script_timeout))),
            return_by_value=True)
        result = sanitize_script_result(remote.get("value"))
        serialized = json.dumps(result, ensure_ascii=False)
        if len(serialized) > 12000:
            result = bounded_text(serialized, 12000)
        return {
            "ok": True, "result": result,
            "warning": "Last-resort isolated-world script executed. Its output was bounded and sensitive-looking keys were redacted.",
            "frameId": world.get("id"),
        }
    except Exception as ex:
        return error_result("script-failed", bounded_text(ex, 1000))


def add_control_state(result, session, tab, index, before_tab_ids):
    tabs_now = list_tabs()
    active_now = active_index(tabs_now) if tabs_now else 0
    current_index = next((i for i, candidate in enumerate(tabs_now)
                          if candidate.get("id") == tab.get("id")), index)
    current_tab = next((candidate for candidate in tabs_now
                        if candidate.get("id") == tab.get("id")), tab)
    try:
        state = read_page_state(session, current_tab, current_index, tabs_now)
    except Exception as ex:
        state = {
            "title": bounded_text(current_tab.get("title") or "", 300),
            "url": safe_url(current_tab.get("url") or ""), "readyState": "unknown",
            "nativeDialog": detect_native_dialog(), "inspectionError": bounded_text(ex, 300),
        }
    result["tab"] = state.get("tab") or tab_descriptor(current_tab, current_index)
    result["title"] = state.get("title")
    result["url"] = state.get("url")
    result["readyState"] = state.get("readyState")
    result["visibility"] = state.get("visibility")
    result["javascriptDialog"] = state.get("javascriptDialog")
    result["nativeDialog"] = state.get("nativeDialog")
    # "Still loading" explains a failure; after a success it is only the usual state of things.
    if state.get("pageCondition") and (result.get("ok") is False or state.get("empty")
                                       or state.get("readyState") not in ("loading", "interactive")):
        result["pageCondition"] = state["pageCondition"]
    result["tabCount"] = len(tabs_now)
    result["popups"] = [
        tab_descriptor(candidate, i, active_now)
        for i, candidate in enumerate(tabs_now)
        if candidate.get("id") not in before_tab_ids
    ][:20]
    return result


# Cookie walls, newsletter modals and app-install interstitials sit between the agent and every
# control underneath them. Reporting "intercepted" and stopping turned a two-second nuisance into a
# dead end, so an interception is cleared and the action retried before it is ever called a failure.
DISMISS_LABELS_JS = r"""
  const ACCEPT = ['accept all','accept all cookies','allow all','accept cookies','i accept','i agree',
    'agree and continue','agree','accept','got it','ok','okay','understood','continue','close',
    'dismiss','no thanks','not now','maybe later','reject all','decline','skip','x'];
  const norm = t => String(t == null ? '' : t).replace(/\s+/g, ' ').trim().toLowerCase();
  const labelOf = node => norm(node.getAttribute('aria-label') || node.getAttribute('title') || node.textContent || '');
  const clickableIn = root => {
    const candidates = [...root.querySelectorAll('button,[role="button"],a[href="#"],a:not([href]),[class*="close"],[id*="close"],input[type="button"],input[type="submit"]')];
    for (const wanted of ACCEPT) {
      for (const node of candidates) {
        const text = labelOf(node);
        if (!text) continue;
        if (text === wanted || (wanted.length > 3 && text.includes(wanted))) {
          const rect = node.getBoundingClientRect();
          if (rect.width > 2 && rect.height > 2) return {node: node, label: text};
        }
      }
    }
    return null;
  };
  const unlockScroll = () => {
    for (const node of [document.documentElement, document.body]) {
      if (!node) continue;
      const style = getComputedStyle(node);
      if (style.overflow === 'hidden' || style.position === 'fixed') {
        node.style.setProperty('overflow', 'auto', 'important');
        if (style.position === 'fixed') node.style.setProperty('position', 'static', 'important');
      }
    }
  };
"""

INTERCEPTOR_DISMISS_JS = DISMISS_LABELS_JS + r"""
  // elementFromPoint and contains() stop at shadow boundaries, so a target inside a web component
  // looked "covered" by its own host and the climb reached the app root. Walk the composed tree.
  const composedParent = node => {
    if (node.assignedSlot || node.parentElement) return node.assignedSlot || node.parentElement;
    const root = node.getRootNode && node.getRootNode();
    return root && root.host ? root.host : null;
  };
  const composedContains = (ancestor, node) => {
    for (let at = node, depth = 0; at && depth < 200; depth++, at = composedParent(at))
      if (at === ancestor) return true;
    return false;
  };
  const hitAtTarget = () => {
    const rect = el.getBoundingClientRect();
    const x = rect.left + rect.width / 2, y = rect.top + rect.height / 2;
    let found = document.elementFromPoint(x, y);
    for (let depth = 0; found && found.shadowRoot && found.shadowRoot.elementFromPoint && depth < 30; depth++) {
      const inner = found.shadowRoot.elementFromPoint(x, y);
      if (!inner || inner === found) break;
      found = inner;
    }
    return found;
  };
  const reaches = found => composedContains(el, found) || composedContains(found, el);
  const hit = hitAtTarget();
  if (!hit || reaches(hit)) return {needed: false};
  const isModal = node => node.getAttribute('role') === 'dialog' || node.getAttribute('aria-modal') === 'true';
  const NOTICE = /cookie|consent|gdpr|privacy|subscribe|newsletter|notification|open in app|paywall|survey/i;
  const namedNotice = node => NOTICE.test((node.id || '') + ' '
    + (typeof node.className === 'string' ? node.className : ''));
  // A large part of the page itself (an app root, a route's screen) is never an overlay to clear.
  const isPage = node => {
    if (isModal(node) || namedNotice(node)) return false;
    const position = getComputedStyle(node).position, box = node.getBoundingClientRect();
    if (position === 'fixed' || box.width * box.height < innerWidth * innerHeight * 0.5) return false;
    return position !== 'absolute' || !node.querySelector('[role="dialog"],[aria-modal="true"]');
  };
  const floats = node => isModal(node) || /^(fixed|absolute|sticky)$/.test(getComputedStyle(node).position);
  // Climb to the outermost wrapper that still does not contain the target: hiding a mid-level
  // child of a cookie wall usually leaves its backdrop in place.
  let blocker = hit, overlay = floats(hit) ? hit : null;
  for (let parent = composedParent(blocker); parent && parent !== document.body
       && parent !== document.documentElement && !composedContains(parent, el) && !isPage(parent);
       parent = composedParent(blocker)) {
    blocker = parent;
    if (floats(blocker)) overlay = blocker;
  }
  if (composedContains(blocker, el) || blocker === document.body || blocker === document.documentElement)
    return {needed: true, dismissed: false, reason: 'The blocker could not be isolated from the target.'};
  const describe = node => (node.tagName || '').toLowerCase()
    + (node.id ? '#' + node.id : '')
    + (typeof node.className === 'string' && node.className ? '.' + node.className.trim().split(/\s+/)[0] : '');
  const description = describe(blocker);
  if (!overlay || isPage(blocker))
    return {needed: true, dismissed: false, blocker: description,
      reason: 'The covering element is part of the page, not an overlay; close or leave it through its own controls.'};
  // A sticky header or bottom bar over the target is page chrome, not an overlay: bring the target
  // out from under it instead of clicking one of its buttons. Where the page cannot scroll that far,
  // only the bar itself is hidden.
  const position = getComputedStyle(overlay).position;
  const notice = [hit, overlay, blocker].some(node => isModal(node) || namedNotice(node))
    || NOTICE.test(String(blocker.textContent || '').slice(0, 400));
  if (!notice && (position === 'sticky' || position === 'fixed')
      && overlay.getBoundingClientRect().height < innerHeight * 0.3) {
    // 'instant': a page with smooth scrolling would still be moving when the click point is measured.
    el.scrollIntoView({block: 'center', inline: 'nearest', behavior: 'instant'});
    const now = hitAtTarget();
    if (now && reaches(now))
      return {needed: true, dismissed: true, method: 'scrolled', blocker: description};
    overlay.style.setProperty('display', 'none', 'important');
    return {needed: true, dismissed: true, method: 'hidden', blocker: describe(overlay)};
  }
  const button = clickableIn(blocker);
  if (button) {
    button.node.click();
    unlockScroll();
    return {needed: true, dismissed: true, method: 'clicked', label: button.label, blocker: description};
  }
  blocker.style.setProperty('display', 'none', 'important');
  unlockScroll();
  return {needed: true, dismissed: true, method: 'hidden', blocker: description};
"""

OVERLAY_SWEEP_JS = DISMISS_LABELS_JS + r"""
  const CONSENT = /cookie|consent|gdpr|privacy|subscribe|newsletter|sign ?up for|notification|app is better|open in app|paywall|survey/i;
  const viewportArea = innerWidth * innerHeight;
  const handled = [];
  const nodes = [...document.querySelectorAll('body *')].filter(node => {
    const style = getComputedStyle(node);
    if (style.position !== 'fixed' && style.position !== 'sticky') return false;
    if (style.display === 'none' || style.visibility === 'hidden' || Number(style.opacity) === 0) return false;
    const rect = node.getBoundingClientRect();
    if (rect.width < 40 || rect.height < 24) return false;
    const area = rect.width * rect.height;
    const covering = area > viewportArea * 0.12;
    const dialog = node.getAttribute('role') === 'dialog' || node.getAttribute('aria-modal') === 'true';
    const named = CONSENT.test((node.id || '') + ' ' + (typeof node.className === 'string' ? node.className : ''))
      || CONSENT.test(String(node.textContent || '').slice(0, 400));
    return (covering || dialog) && named;
  }).slice(0, 6);
  for (const node of nodes) {
    if (!node.isConnected) continue;
    const description = (node.tagName || '').toLowerCase() + (node.id ? '#' + node.id : '');
    const button = clickableIn(node);
    if (button) { button.node.click(); handled.push({blocker: description, method: 'clicked', label: button.label}); }
    else { node.style.setProperty('display', 'none', 'important'); handled.push({blocker: description, method: 'hidden'}); }
  }
  unlockScroll();
  return {dismissed: handled.length, overlays: handled};
"""


def main_world_eval(session, expression, timeout=20):
    """Challenge widgets live in the page's own world: their sitekeys, response fields and
    completion callbacks are page globals that an isolated world cannot see or invoke."""
    outcome = session.call("Runtime.evaluate", {
        "expression": expression, "returnByValue": True, "awaitPromise": True,
        "userGesture": True}, timeout=timeout)
    if outcome.get("exceptionDetails"):
        details = outcome["exceptionDetails"]
        raise RuntimeError(details.get("text")
                           or ((details.get("exception") or {}).get("description"))
                           or "Runtime.evaluate failed")
    value = (outcome.get("result") or {}).get("value")
    return value if isinstance(value, dict) else {}


CHALLENGE_PROBE_JS = r"""
(() => {
  const visible = x => {
    const r = x.getBoundingClientRect(), s = getComputedStyle(x);
    return r.width > 2 && r.height > 2 && s.display !== 'none' && s.visibility !== 'hidden';
  };
  const param = (src, name) => {
    try {
      const u = new URL(src, location.href);
      return u.searchParams.get(name) || new URLSearchParams(u.hash.slice(1)).get(name);
    } catch (_) { return null; }
  };
  const old = window.__kliveChallengeState;
  const state = old && old.url === location.href ? old
    : {documentId: String(performance.timeOrigin) + ':' + Math.random(), url: location.href, next: 0, widgets: []};
  const widgets = [];
  const frameKind = src => /recaptcha\/enterprise\/(?:anchor|bframe)/.test(src) ? 'recaptcha_enterprise'
    : /recaptcha\/api2\/(?:anchor|bframe)/.test(src) ? 'recaptcha_v2'
    : /hcaptcha\.com\/captcha/.test(src) ? 'hcaptcha'
    : /challenges\.cloudflare\.com/.test(src) ? 'turnstile' : null;
  const push = (node, data) => {
    if (!data.sitekey) return;
    const prior = state.widgets.find(w => w.node === node && w.sitekey === data.sitekey && w.provider === data.provider);
    widgets.push({node, id: prior ? prior.id : String(++state.next), ...data});
  };
  // Containers carry action/cdata/s that were previously lost by accepting an iframe first.
  for (const node of document.querySelectorAll('[data-sitekey]')) {
    const frame = node.querySelector('iframe[src]');
    const src = frame ? frame.getAttribute('src') || '' : '';
    const cls = String(node.className || '');
    const provider = frameKind(src) || (/h-captcha|hcaptcha/i.test(cls) ? 'hcaptcha'
      : /turnstile/i.test(cls) ? 'turnstile' : /g-recaptcha/i.test(cls) ? 'recaptcha_v2' : null);
    if (!provider) continue; // Arbitrary data-sitekey attributes are not necessarily CAPTCHAs.
    push(node, {provider, sitekey: node.getAttribute('data-sitekey'),
      invisible: node.getAttribute('data-size') === 'invisible' || param(src, 'size') === 'invisible',
      visible: visible(node), action: node.getAttribute('data-action') || param(src, 'sa'),
      cData: node.getAttribute('data-cdata'), dataS: node.getAttribute('data-s') || param(src, 's')});
  }
  for (const frame of document.querySelectorAll('iframe[src]')) {
    if (widgets.some(w => w.node.contains(frame))) continue;
    const src = frame.getAttribute('src') || '', provider = frameKind(src);
    if (!provider) continue;
    push(frame, {provider, sitekey: param(src, provider.startsWith('recaptcha') ? 'k' : 'sitekey'),
      invisible: param(src, 'size') === 'invisible', visible: visible(frame),
      action: param(src, 'sa'), dataS: param(src, 's')});
  }
  const responseSelector = provider => provider === 'hcaptcha'
    ? '[name="h-captcha-response"],[name="g-recaptcha-response"]'
    : provider === 'turnstile' ? '[name="cf-turnstile-response"],[name="cf_challenge_response"]'
    : '[name="g-recaptcha-response"]';
  for (const w of widgets) {
    const form = w.node.closest('form');
    // Widen only when the owner is unambiguous. Never fill every form with the same token.
    const peers = widgets.filter(x => form ? x.node.closest('form') === form : true);
    const scope = peers.length === 1 ? form || document : w.node;
    w.fields = Array.from(scope.querySelectorAll(responseSelector(w.provider)))
      .filter(x => x instanceof HTMLInputElement || x instanceof HTMLTextAreaElement);
    w.responsePresent = w.fields.some(x => Boolean(x.value && x.value.trim()));
    w.callbackName = w.node.getAttribute('data-callback');
  }
  state.widgets = widgets;
  window.__kliveChallengeState = state;
  const text = ((document.title || '') + ' ' + (document.body ? document.body.innerText || '' : '')).slice(0, 4500);
  const interstitial = /just a moment|checking your browser|verifying you are human|attention required/i.test(text);
  const unknownWidget = !widgets.length && Boolean(document.querySelector(
    '.g-recaptcha,.h-captcha,.cf-turnstile,iframe[src*="recaptcha/"],iframe[src*="hcaptcha.com"],iframe[src*="challenges.cloudflare.com"],iframe[src*="challenges.fed.cloudflare.com"],iframe[src*="arkoselabs.com"],iframe[src*="funcaptcha.com"]'));
  return {
    detected: widgets.some(w => !w.responsePresent) || interstitial || unknownWidget,
    interstitial, documentId: state.documentId,
    widgets: widgets.slice(0, 5).map(({node, fields, callbackName, ...w}) => w),
    url: location.href, title: (document.title || '').slice(0, 200), readyState: document.readyState
  };
})()
"""

CHALLENGE_INJECT_JS = r"""
(() => {
  const token = %s, expected = %s, state = window.__kliveChallengeState;
  const fail = (code, message) => ({ok: false, error: {code, message}});
  if (!state || state.documentId !== expected.documentId || state.url !== location.href)
    return fail('stale-document', 'The page changed while the solver was working. Re-inspect before continuing.');
  const widget = state.widgets.find(w => w.id === expected.widgetId
    && w.provider === expected.provider && w.sitekey === expected.sitekey);
  if (!widget || !widget.node.isConnected)
    return fail('stale-widget', 'The original challenge widget was replaced. Re-inspect before continuing.');
  const liveKey = widget.node.getAttribute('data-sitekey');
  if (liveKey && liveKey !== expected.sitekey)
    return fail('stale-widget', 'The challenge sitekey changed while solving.');
  let fields = 0, callbacks = 0, callbackErrors = 0;
  const seen = new Set();
  const invoke = (fn, owner) => {
    if (typeof fn !== 'function' || seen.has(fn)) return;
    seen.add(fn);
    try { fn.call(owner, token); callbacks++; } catch (_) { callbackErrors++; }
  };
  const name = widget.callbackName;
  let callbackOwner = window, callback;
  if (name && /^[A-Za-z_$][\w$]*(?:\.[A-Za-z_$][\w$]*)*$/.test(name)) {
    const parts = name.split('.');
    try {
      for (const part of parts.slice(0, -1)) callbackOwner = callbackOwner[part];
      callback = callbackOwner[parts[parts.length - 1]];
    } catch (_) {}
  }
  const matchingCallbacks = [];
  if (widget.provider.startsWith('recaptcha')) {
    try {
      const clients = (window.___grecaptcha_cfg || {}).clients || {};
      for (const client of Object.values(clients)) {
        const visited = new Set(), found = [];
        let matchesKey = false, matchesNode = false, count = 0;
        const walk = (node, depth) => {
          if (!node || typeof node !== 'object' || depth > 8 || visited.has(node) || count++ > 500) return;
          visited.add(node);
          if (node instanceof Element) {
            matchesNode ||= node === widget.node || node.contains(widget.node) || widget.node.contains(node);
            return;
          }
          for (const key of Object.keys(node)) {
            let value;
            try { value = node[key]; } catch (_) { continue; }
            if (value === widget.sitekey) matchesKey = true;
            // error-callback and expired-callback must NEVER be called with a success token.
            if (key === 'callback' && typeof value === 'function') found.push([value, node]);
            else if (value && typeof value === 'object') walk(value, depth + 1);
          }
        };
        walk(client, 0);
        const sameKey = state.widgets.filter(w => w.sitekey === widget.sitekey && w.provider === widget.provider);
        if (matchesKey && (matchesNode || sameKey.length === 1)) matchingCallbacks.push(...found);
      }
    } catch (_) {}
  }
  for (const node of widget.fields) {
    if (!node.isConnected) continue;
    const proto = node instanceof HTMLTextAreaElement ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
    const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
    setter.call(node, token);
    node.dispatchEvent(new Event('input', {bubbles: true}));
    node.dispatchEvent(new Event('change', {bubbles: true}));
    if (node.value === token) fields++;
  }
  invoke(callback, callbackOwner);
  for (const [fn, owner] of matchingCallbacks) invoke(fn, owner);
  if (!fields && !callbacks)
    return fail('inject-nowhere', 'No response field or registered success callback accepted the token. Use another supported route or request_human.');
  if (callbackErrors)
    return fail('callback-failed', 'A registered success callback failed. Inspect the page before attempting any further solve.');
  return {ok: true, injected: fields, callbacks, acceptance: 'unverified', url: location.href};
})()
"""


# ── downloads ────────────────────────────────────────────────────────────────────────────────
# The browser saves what a click or an address sends into a folder of the caller's choosing. Files
# arrive under a private name in .partial and get their own name once whole, so a half-written file is
# never mistaken for a finished one. A download goes on after this process ends; the next call finds it
# through the state file.
DOWNLOAD_BEGIN_SECONDS = 15.0


def clean_file_name(name, fallback="download"):
    name = re.sub(r"[\x00-\x1f\x7f<>:\"|?*]+", "_", re.split(r"[\\/]", str(name or ""))[-1]).strip(" .")
    stem, extension = os.path.splitext(name)
    return (stem[:150] + extension[:20]) or fallback


def free_path(folder, name):
    stem, extension = os.path.splitext(name)
    path, number = os.path.join(folder, name), 2
    while os.path.exists(path):
        path, number = os.path.join(folder, "%s (%d)%s" % (stem, number, extension)), number + 1
    return path


def describe_file(path, declared=None):
    kind = mimetypes.guess_type(path)[0] or (declared or "").split(";")[0].strip() or "application/octet-stream"
    entry = {"path": path, "bytes": os.path.getsize(path), "type": kind}
    try:
        with open(path, "rb") as handle:
            head = handle.read(600).lstrip().lower()
    except Exception:
        head = b""
    if not entry["bytes"]:
        entry["note"] = "The file is empty."
    elif head.startswith((b"<!doctype html", b"<html")):
        if kind != "text/html":
            entry["type"] = "text/html"
        entry["note"] = "This is a web page, not a file: the address probably leads to a sign-in, a preview or an error page."
    return entry


class DownloadWatch(object):
    def __init__(self, folder, save_as=None):
        self.folder, self.save_as = folder, save_as
        self.partial = os.path.join(folder, ".partial")
        os.makedirs(self.partial, exist_ok=True)
        self.items, self.order = {}, []
        self.tab_id = None
        self.browser = http_json("/json/version").get("webSocketDebuggerUrl")
        if not self.browser:
            raise RuntimeError("The browser exposes no debugger endpoint for downloads.")
        self.session = Session(self.browser)
        self.session.on_event = self._take
        self.session.call("Browser.setDownloadBehavior", {
            "behavior": "allowAndName", "downloadPath": self.partial, "eventsEnabled": True}, timeout=10)

    def _take(self, _, event):
        params = event.get("params") or {}
        guid = params.get("guid")
        if event.get("method") == "Browser.downloadWillBegin" and guid:
            name = clean_file_name(params.get("suggestedFilename"))
            if self.save_as and not self.order:
                # The name asked for wins; the file's own extension is kept when none was given.
                name = self.save_as if re.search(r"\.\w{1,8}$", self.save_as) else self.save_as + os.path.splitext(name)[1]
            self.order.append(guid)
            self.items[guid] = {"name": name, "url": safe_url(params.get("url") or ""), "state": "inProgress",
                                "received": 0, "total": 0, "folder": self.folder, "partial": self.partial,
                                "tabId": self.tab_id, "browser": self.browser, "since": time.time()}
            change_browser_state("downloads", lambda part: part.update({guid: self.items[guid]}))
        elif event.get("method") == "Browser.downloadProgress" and guid in self.items:
            self.items[guid].update(state=params.get("state") or "inProgress", received=int(params.get("receivedBytes") or 0),
                                    total=int(params.get("totalBytes") or 0))

    def pump(self, seconds):
        until = time.time() + seconds
        self.session.wait_event(lambda event: False, seconds)
        time.sleep(max(0, min(0.05, until - time.time())))

    def wait(self, deadline, declared=None):
        """What the downloads that began have come to by the deadline. None when none began."""
        begin_by = min(deadline, time.time() + DOWNLOAD_BEGIN_SECONDS)
        while not self.order and time.time() < begin_by:
            self.pump(0.2)
        if not self.order:
            return None
        while any(item["state"] == "inProgress" for item in self.items.values()) and time.time() < deadline:
            self.pump(0.2)
        # A page that saves several files starts them one after the other.
        self.pump(min(0.4, max(0.05, deadline - time.time())))
        while any(item["state"] == "inProgress" for item in self.items.values()) and time.time() < deadline:
            self.pump(0.2)
        return [settle_download(guid, self.items[guid], declared) for guid in self.order]

    def close(self):
        self.session.close()


def why_download_stopped(item, growing):
    """Why nothing writes this unfinished file any more, or None while it may still arrive."""
    try:
        browser = http_json("/json/version").get("webSocketDebuggerUrl")
    except Exception:
        browser = None  # busy or starting: that says nothing about the file
    if browser and item.get("browser") and browser != item["browser"]:
        return "The browser was closed before the file was whole: it was restarted, or the computer slept."
    try:
        return "Nothing has arrived for ten minutes." if time.time() - os.path.getmtime(growing) > 600 else None
    except OSError:
        return None  # whole by now, or gone


def settle_download(guid, item, declared=None):
    """One download's report. Moves a whole file to its own name."""
    whole = os.path.join(item["partial"], guid)
    growing = whole + ".crdownload"
    stopped = why_download_stopped(item, growing) if os.path.isfile(growing) else None
    for _ in range(20):
        # The browser reports completion a moment before the file has its final name.
        if os.path.isfile(whole) or item.get("state") != "completed":
            break
        time.sleep(0.1)
    if os.path.isfile(whole) and not os.path.exists(growing):
        path = free_path(item["folder"], item["name"])
        os.replace(whole, path)
        try:
            os.chmod(path, 0o664)
            os.rmdir(item["partial"])
        except OSError:
            pass
        change_browser_state("downloads", lambda part: part.pop(guid, None))
        return dict(describe_file(path, declared), state="completed", url=item.get("url"))
    if stopped:
        try:
            os.remove(growing)
        except OSError:
            pass
    elif os.path.isfile(growing) and item.get("state") != "canceled":
        received = max(int(item.get("received") or 0), os.path.getsize(growing))
        report = {"state": "running", "name": item["name"], "bytes": received, "url": item.get("url"), "folder": item["folder"]}
        if item.get("total"):
            report["totalBytes"] = item["total"]
        if item.get("tabId"):
            report["tabKept"] = True
        idle = time.time() - os.path.getmtime(growing)
        if idle > 30:
            report["note"] = "The file has not grown for %d s." % idle
        change_browser_state("downloads", lambda part: part.update({guid: dict(item, received=received)}))
        return report
    change_browser_state("downloads", lambda part: part.pop(guid, None))
    return {"state": "failed", "name": item["name"], "url": item.get("url"),
            "note": (stopped or "The browser gave the download up: the connection broke, or the page cancelled it.") + " Start it again."}


def download_report(op, reports, **extra):
    bad = [report for report in reports if report["state"] == "failed"]
    result = {"ok": len(bad) < len(reports), "op": op, "downloads": reports}
    result.update(extra)
    if not result["ok"]:
        result["error"] = {"code": "download-failed", "message": "The download of %s did not finish. %s" %
                           (", ".join(report["name"] for report in bad), bad[0]["note"])}
    return result


def continue_downloads(deadline):
    """Waits for the downloads an earlier call left running."""
    waiting = load_browser_state().get("downloads") or {}
    if not waiting:
        return error_result("missing-target", "No download is running. Give the control that starts one (ref, name or css), "
                            "or the file's own address as url.")
    growing = {guid: os.path.join(item["partial"], guid + ".crdownload") for guid, item in waiting.items()}
    while time.time() < deadline and any(
            os.path.exists(path) and not why_download_stopped(waiting[guid], path) for guid, path in growing.items()):
        time.sleep(0.25)
    return download_report("download", [settle_download(guid, item) for guid, item in list(waiting.items())])


def download_address(url, folder, save_as, deadline):
    """Saves what an address sends, with the browser's own sign-ins. A tab in the background asks for it,
    and a file the browser would rather show (a PDF, a picture) is saved all the same."""
    if not re.match(r"^https?://", url, re.I):
        return error_result("invalid-url", "url must be a full http or https address.")
    watch = DownloadWatch(folder, save_as)
    session, tab_id = None, None
    try:
        tab_id = watch.session.call("Target.createTarget", {"url": "about:blank", "background": True}, timeout=10).get("targetId")
        tab = None
        for _ in range(40):
            tab = next((item for item in list_targets() if item.get("id") == tab_id and item.get("webSocketDebuggerUrl")), None)
            if tab:
                break
            time.sleep(0.05)
        if not tab:
            return error_result("download-failed", "The browser did not open a tab to fetch the file with.")
        session = session_for(tab)
        session.call("Page.enable")
        session.call("Fetch.enable", {"patterns": [{"urlPattern": "*", "resourceType": "Document", "requestStage": "Response"}]})
        request_id = session.send("Page.navigate", {"url": url})
        answer = {}

        def failed(event):
            return event.get("method") == "Page.frameNavigated" and str(
                ((event.get("params") or {}).get("frame") or {}).get("url") or "").startswith("chrome-error:")

        while time.time() < deadline and not watch.order:
            paused = session.wait_event(lambda event: event.get("method") == "Fetch.requestPaused" or failed(event), 0.2)
            if paused is None:
                watch.pump(0.05)
                continue
            session.events.remove(paused)
            if failed(paused):
                return error_result("download-failed", "The address could not be opened: the site did not answer or refused the connection.")
            params = paused["params"]
            status = int(params.get("responseStatusCode") or 0)
            headers = params.get("responseHeaders") or []
            if params.get("responseErrorReason"):
                return error_result("download-failed", "The address could not be opened: %s." % params["responseErrorReason"])
            if 300 <= status < 400:
                session.call("Fetch.continueRequest", {"requestId": params["requestId"]})
                continue
            if status >= 400:
                return error_result("http-%d" % status, "The site answered %d%s instead of sending the file. Nothing was saved." % (
                    status, {401: " (sign-in needed)", 403: " (not allowed)", 404: " (not found)", 429: " (too many requests)"}.get(status, "")),
                    url=safe_url(url))
            held = {str(header.get("name") or "").lower(): str(header.get("value") or "") for header in headers}
            answer = {"type": held.get("content-type")}
            disposition = held.get("content-disposition") or ""
            if not disposition.lower().startswith("attachment"):
                headers = [header for header in headers if str(header.get("name") or "").lower() != "content-disposition"]
                headers.append({"name": "Content-Disposition", "value": re.sub(r"^\s*(inline)?\s*;?", "attachment; ", disposition, count=1, flags=re.I)
                                if disposition else "attachment"})
            session.call("Fetch.continueResponse", {
                "requestId": params["requestId"], "responseCode": status or 200, "responseHeaders": headers})
            break
        reports = watch.wait(deadline, answer.get("type"))
        if reports is None:
            return error_result("no-download", "The address did not send a file within the time given.", url=safe_url(url))
        return download_report("download", reports)
    finally:
        if session:
            session.close()
        if tab_id:
            try:
                http_json("/json/close/" + urllib.parse.quote(tab_id, safe=""))
            except Exception:
                pass
        watch.close()


# Operations that can set the page to work. What they leave in flight is noted for the next call.
STARTS_REQUESTS = ("click", "download", "fill", "type", "select", "check", "uncheck", "press", "fill_form", "back", "forward", "reload")
EDITS_FORM = ("fill", "type", "select", "check", "uncheck", "fill_form")


def do_control(payload):
    op = str(payload.get("op") or "").strip().lower()
    aliases = {
        "scrollintoview": "scroll_into_view", "activate": "activate_tab",
        "close": "close_tab", "go_back": "back", "go_forward": "forward",
        "fillform": "fill_form", "fill_fields": "fill_form",
    }
    op = aliases.get(op, op)
    allowed = {
        "locate", "click", "fill", "type", "select", "check", "uncheck", "focus",
        "hover", "scroll_into_view", "scroll", "press", "wait", "back", "forward",
        "reload", "activate_tab", "close_tab", "script", "fill_form", "download",
        "challenge_probe", "challenge_inject", "challenge_wait", "dismiss_overlays",
    }
    if op not in allowed:
        return error_result(
            "invalid-op", "control op must be one of: " + ", ".join(sorted(allowed)))

    if op in ("fill", "type") or (op == "select" and not payload.get("values") and not any(
            payload.get(key) is not None for key in ("option", "optionIndex", "optionText", "optionValue"))):
        payload, problem = split_entry(payload)
        if problem:
            problem["op"] = op
            return problem
    download_by = time.time() + max(2, min(120, int(payload.get("timeoutMs") or 60000) / 1000.0)) if op == "download" else 0
    download_dir = str(payload.get("downloadDir") or "/project/downloads")
    save_as = clean_file_name(payload["saveAs"]) if payload.get("saveAs") else None
    if op == "download" and str(payload.get("url") or "").strip():
        return download_address(str(payload["url"]).strip(), download_dir, save_as, download_by)

    decoded_ref = None
    if op == "fill_form":
        specs, problem = form_fields(payload)
        if problem:
            problem["op"] = op
            return problem
        decoded_ref = next((spec["ref"] for spec in specs if spec["ref"]), None)
    elif payload.get("ref"):
        try:
            decoded_ref = decode_ref(payload.get("ref"))
        except ValueError as ex:
            return error_result("invalid-ref", str(ex))
    if op == "download" and not decoded_ref and not any(str(payload.get(key) or "").strip() for key in LOCATOR_KEYS + ("text",)):
        return continue_downloads(download_by)
    tabs = list_tabs()
    if not tabs:
        return error_result("no-tab", "No inspectable browser tab is open.")
    try:
        index, tab = requested_tab(tabs, payload, decoded_ref)
    except Exception as ex:
        return error_result("tab-not-found", str(ex))
    before_tab_ids = {candidate.get("id") for candidate in tabs}

    if op == "close_tab":
        if len(tabs) <= 1:
            return error_result("last-tab", "Refusing to close the browser's last inspectable tab.")
        try:
            http_json("/json/close/" + urllib.parse.quote(tab.get("id") or "", safe=""))
            for _ in range(20):
                remaining = list_tabs()
                if not any(candidate.get("id") == tab.get("id") for candidate in remaining):
                    break
                time.sleep(0.1)
            remaining = list_tabs()
            activate = remaining[0] if remaining else None
            if activate and activate.get("webSocketDebuggerUrl"):
                replacement = session_for(activate)
                try:
                    replacement.call("Page.bringToFront", timeout=5)
                    remember_active(activate.get("id"))
                finally:
                    replacement.close()
            return {
                "ok": True, "op": op, "closedTab": tab_descriptor(tab, index),
                "tabCount": len(remaining),
                "tabs": [tab_descriptor(candidate, i, active_index(remaining) if remaining else 0)
                         for i, candidate in enumerate(remaining[:20])],
                "nativeDialog": detect_native_dialog(),
            }
        except Exception as ex:
            return error_result("close-failed", "Could not close the selected tab: " + bounded_text(ex, 500))

    session = session_for(tab)
    worlds = []
    watch = downloads = None
    try:
        session.send("Inspector.enable")
        try:
            session.call("Page.enable")
            session.call("Runtime.enable")
            session.call("DOM.enable")
        except PageCrashed:
            if op not in ("reload", "back", "forward", "activate_tab"):
                raise
        if op in STARTS_REQUESTS:
            watch = NetworkWatch.start(session)
        if op in ("back", "forward", "reload"):
            # Leaving the page is the request, so "Leave site?" is answered rather than left
            # blocking the tab (see accept_beforeunload).
            session.on_event = accept_beforeunload
        # Every target-bearing action activates its tab first. This is essential for op=locate:
        # the returned geometry is intended for a later physical VNC click and must describe what
        # is actually in front, never a background tab at the same coordinates.
        try:
            session.call("Page.bringToFront", timeout=6)
            remember_active(tab.get("id"))
            run_x11(["wmctrl", "-a", "Chromium"], timeout=3)
        except Exception:
            pass

        if op == "activate_tab":
            time.sleep(0.15)
            return add_control_state(
                {"ok": True, "op": op, "activated": True},
                session, tab, index, before_tab_ids)

        if op in ("back", "forward"):
            try:
                history = session.call("Page.getNavigationHistory", timeout=8)
                current = int(history.get("currentIndex") or 0)
                wanted = current - 1 if op == "back" else current + 1
                entries = history.get("entries") or []
                if wanted < 0 or wanted >= len(entries):
                    result = error_result(
                        "no-history", "There is no %s history entry for this tab." % op)
                    return add_control_state(result, session, tab, index, before_tab_ids)
                session.call("Page.navigateToHistoryEntry", {"entryId": entries[wanted]["id"]}, timeout=15)
                wait_page_ready(session, max(1, min(60, int(payload.get("timeoutSeconds") or 20))))
                return add_control_state(
                    {"ok": True, "op": op, "historyIndex": wanted},
                    session, tab, index, before_tab_ids)
            except Exception as ex:
                result = error_result(op + "-failed", bounded_text(ex, 800))
                return add_control_state(result, session, tab, index, before_tab_ids)

        if op == "reload":
            try:
                session.call("Page.reload", {"ignoreCache": bool(payload.get("ignoreCache"))}, timeout=15)
                wait_page_ready(session, max(1, min(60, int(payload.get("timeoutSeconds") or 20))))
                return add_control_state(
                    {"ok": True, "op": op}, session, tab, index, before_tab_ids)
            except Exception as ex:
                result = error_result("reload-failed", bounded_text(ex, 800))
                return add_control_state(result, session, tab, index, before_tab_ids)

        if op == "wait":
            try:
                waited = wait_for_control(
                    payload, tab, index, session, decoded_ref, before_tab_ids)
            except Exception as ex:
                waited = error_result("invalid-wait", bounded_text(ex, 800))
            waited["op"] = op
            return add_control_state(waited, session, tab, index, before_tab_ids)

        if op == "challenge_wait":
            # The extension acts in the live page and in its challenge frames. Wait on observed
            # response state, never spend money or claim the enclosing form was submitted.
            try:
                extension_path = "/usr/local/share/klive-nopecha/manifest.json"
                if not os.path.isfile(extension_path):
                    result = error_result("free-solver-missing",
                        "The free CAPTCHA extension is missing from this desktop. Update to desktop image v11.")
                    return add_control_state(result, session, tab, index, before_tab_ids)
                deadline = time.monotonic() + min(120, max(1, int(payload.get("timeoutMs", 90000)) / 1000))
                stable_clear = 0
                while time.monotonic() < deadline:
                    probe = main_world_eval(session, CHALLENGE_PROBE_JS)
                    widgets = probe.get("widgets", [])
                    answered = bool(widgets) and all(w.get("responsePresent") for w in widgets)
                    if answered:
                        result = {"ok": True, "state": "response-present", "acceptance": "unverified"}
                        return add_control_state(result, session, tab, index, before_tab_ids)
                    stable_clear = stable_clear + 1 if (not probe.get("detected")
                        and probe.get("readyState") == "complete") else 0
                    if stable_clear >= 2:
                        result = {"ok": True, "state": "challenge-cleared", "acceptance": "unverified"}
                        return add_control_state(result, session, tab, index, before_tab_ids)
                    time.sleep(2)
                result = error_result("free-solver-unresolved",
                    "The free extension did not produce a response within the bounded wait. Its free allowance "
                    "is shared by public IP and requires an eligible residential connection; quota, an unsupported "
                    "challenge, or a site refusal may be responsible. Use an official API/alternative route or "
                    "request_human on this same desktop. Do not repeatedly reload or register paid solver accounts.")
                return add_control_state(result, session, tab, index, before_tab_ids)
            except Exception as ex:
                result = error_result("free-solver-inspection-failed", bounded_text(ex, 800))
                return add_control_state(result, session, tab, index, before_tab_ids)

        if op == "challenge_probe":
            try:
                probe = main_world_eval(session, CHALLENGE_PROBE_JS)
            except Exception as ex:
                result = error_result("probe-failed", bounded_text(ex, 800))
                return add_control_state(result, session, tab, index, before_tab_ids)
            probe["ok"] = True
            probe["op"] = op
            return add_control_state(probe, session, tab, index, before_tab_ids)

        if op == "challenge_inject":
            token = payload.get("value") if isinstance(payload.get("value"), str) else ""
            provider = str(payload.get("provider") or "recaptcha_v2").strip().lower()
            if not token:
                result = error_result("missing-token", "challenge_inject requires the solved token in 'value'.")
                return add_control_state(result, session, tab, index, before_tab_ids)
            try:
                injected = main_world_eval(session, CHALLENGE_INJECT_JS % (
                    json.dumps(token, ensure_ascii=False), json.dumps({
                        "provider": provider, "documentId": payload.get("documentId"),
                        "widgetId": payload.get("widgetId"), "sitekey": payload.get("sitekey")})))
            except Exception as ex:
                result = error_result("inject-failed", bounded_text(ex, 800))
                return add_control_state(result, session, tab, index, before_tab_ids)
            if injected.get("ok") is False:
                return add_control_state(injected, session, tab, index, before_tab_ids)
            if not injected.get("injected") and not injected.get("callbacks"):
                result = error_result(
                    "inject-nowhere",
                    "The solved token had no response field or callback to land in. The page may "
                    "render its widget in a frame that is not loaded yet, or the challenge already cleared.")
                return add_control_state(result, session, tab, index, before_tab_ids)
            time.sleep(0.25)
            injected["ok"] = True
            injected["op"] = op
            return add_control_state(injected, session, tab, index, before_tab_ids)

        worlds, world_warnings = isolated_worlds(session, tab)
        if not worlds:
            result = error_result(
                "no-frame", "No isolated frame world is available for structured control.",
                warnings=world_warnings[:20])
            return add_control_state(result, session, tab, index, before_tab_ids)

        if op == "dismiss_overlays":
            swept = {"dismissed": 0, "overlays": []}
            for world_candidate in worlds:
                try:
                    outcome = world_candidate["session"].evaluate_in_context(
                        "(() => { " + OVERLAY_SWEEP_JS + " })()",
                        world_candidate.get("contextId"), timeout=15, return_by_value=True).get("value")
                except Exception:
                    continue
                if isinstance(outcome, dict) and outcome.get("dismissed"):
                    swept["dismissed"] += int(outcome.get("dismissed") or 0)
                    swept["overlays"].extend(outcome.get("overlays") or [])
            swept["ok"] = True
            swept["op"] = op
            if not swept["dismissed"]:
                swept["note"] = ("No consent or interstitial overlay was found. If a control is still "
                                 "unreachable it is not an overlay: re-inspect mode=controls.")
            time.sleep(0.2)
            return add_control_state(swept, session, tab, index, before_tab_ids)

        if op == "script":
            result = run_guarded_script(payload, worlds)
            result["op"] = op
            if world_warnings:
                result["warnings"] = world_warnings[:20]
            return add_control_state(result, session, tab, index, before_tab_ids)

        if op == "fill_form":
            native = detect_native_dialog()
            if native.get("open"):
                result = error_result(
                    "native-dialog-open", "A browser-owned native dialog is blocking page input. Clear it before this action.",
                    nativeDialog=native)
            else:
                result = fill_form(session, tab, worlds, payload)
            result["op"] = op
            return add_control_state(result, session, tab, index, before_tab_ids)

        has_target = bool(decoded_ref)
        try:
            has_target = has_target or bool(locator_from_payload(payload))
        except ValueError as ex:
            result = error_result("invalid-selector", str(ex))
            return add_control_state(result, session, tab, index, before_tab_ids)

        world = item = selection_error = which_field = None
        if has_target:
            if op in EDITS_FORM and not decoded_ref:
                world, item, which_field = find_one_field(tab, worlds, payload)
            if world is None:
                world, item, selection_error = select_control(tab, worlds, payload, decoded_ref)
            if item and (op in EDITS_FORM or op in ("focus", "press") and item.get("tag") == "label"):
                # A label, a wrapper or a piece of a control stands for the field it belongs to.
                field_world, field = point_at(tab, world, "__fieldAt(globalThis.__kliveSelected)")
                if field:
                    world, item = field_world, field
            if selection_error:
                selection_error["op"] = op
                if world_warnings:
                    selection_error["warnings"] = world_warnings[:20]
                return add_control_state(selection_error, session, tab, index, before_tab_ids)
        elif op not in ("scroll", "press"):
            result = error_result(
                "missing-target",
                "%s requires ref or a name/text/role/tag/css/label/placeholder/testId locator." % op)
            return add_control_state(result, session, tab, index, before_tab_ids)

        geometry = selected_geometry(session, world) if world else None
        if op == "locate":
            result = {
                "ok": True, "op": op, "control": item, "geometry": geometry,
                "usableForPhysicalClick": bool(
                    geometry and item.get("visible") and item.get("inViewport")
                    and not geometry.get("intercepted") and not item.get("disabled")),
            }
            if geometry and geometry.get("intercepted"):
                result["warning"] = "The control's centre is intercepted; dismiss the reported blocker before clicking."
            elif item and not item.get("inViewport"):
                result["warning"] = "The control is outside the frame viewport; use op=scroll_into_view, then locate again."
            return add_control_state(result, session, tab, index, before_tab_ids)

        native = detect_native_dialog()
        if native.get("open") and op not in ("press",):
            result = error_result(
                "native-dialog-open",
                "A browser-owned native dialog is blocking page input. Clear it before this action.",
                nativeDialog=native)
            result["op"] = op
            return add_control_state(result, session, tab, index, before_tab_ids)

        if item and item.get("disabled") and op in (
                "click", "download", "fill", "type", "select", "check", "uncheck", "focus"):
            result = error_result(
                "disabled", "The matched control is disabled; inspect the form for unmet requirements.",
                control=item)
            result["op"] = op
            return add_control_state(result, session, tab, index, before_tab_ids)
        if item and item.get("readonly") and op in ("fill", "type"):
            result = error_result(
                "readonly", "The matched field is read-only.", control=item)
            result["op"] = op
            return add_control_state(result, session, tab, index, before_tab_ids)

        # Bring a rendered off-screen target into the visible viewport before any operation that
        # relies on focus or mouse geometry. display:none remains a clear semantic error.
        # The text box of a drawn dropdown is often a sliver nobody sees, inside the control they do.
        if item and not item.get("visible") and not (op == "select" and item.get("tag") not in ("select", "option")):
            result = error_result(
                "hidden", "The matched control is not rendered. Wait for it or choose another target.",
                control=item)
            result["op"] = op
            return add_control_state(result, session, tab, index, before_tab_ids)
        if item and not item.get("inViewport") and op not in ("scroll",):
            selected_eval(world, "el.scrollIntoView({block:'center',inline:'center',behavior:'auto'});"
                          "return {scrolled:true};")
            time.sleep(0.12)
            refreshed_item = refresh_selected(tab, world)
            if refreshed_item:
                refreshed_item["ref"] = item.get("ref")
                item = refreshed_item
            geometry = selected_geometry(session, world)

        action_data = {}
        if op in ("fill", "type") and not payload.get("secret"):
            # A code, a card number or a password in a plain text field is not repeated back either.
            private = form_eval(world, "const el=globalThis.__kliveSelected;return {sensitive:__sensitive(el),exact:__isPassword(el)};")
            if private.get("sensitive"):
                payload = dict(payload, secret=True, strict=bool(private.get("exact")))
        if op == "fill":
            text = payload["value"]
            if not isinstance(text, str):
                text = str(text)
            if len(text) > 100000:
                result = error_result("text-too-large", "fill text is limited to 100,000 characters.")
                result["op"] = op
                return add_control_state(result, session, tab, index, before_tab_ids)
            action_data = fill_and_verify(session, world, text, payload)
        elif op == "type":
            text = payload["value"]
            if not isinstance(text, str):
                text = str(text)
            if len(text) > 100000:
                result = error_result("text-too-large", "type text is limited to 100,000 characters.")
                result["op"] = op
                return add_control_state(result, session, tab, index, before_tab_ids)
            action_data = type_and_verify(session, world, text, payload)
        elif op == "select":
            tag_name = str((item or {}).get("tag") or "")
            if tag_name in ("select", "option"):
                action_data = select_native(world, payload)
            else:
                action_data = choose_custom(session, world, custom_choices(payload), payload.get("exact") is True,
                                            time.time() + min(60, max(3, int(payload.get("timeoutMs") or 20000) / 1000.0)))
        elif op in ("check", "uncheck"):
            action_data = set_checked(session, world, op == "check")
        elif op == "focus":
            action_data = selected_eval(
                world, "el.focus({preventScroll:true});return {focused:document.activeElement===el};")
        elif op == "hover":
            geometry = selected_geometry(session, world)
            if geometry and geometry.get("intercepted"):
                result = error_result(
                    "intercepted", "The hover point is covered by another element.",
                    control=item, geometry=geometry)
                result["op"] = op
                return add_control_state(result, session, tab, index, before_tab_ids)
            try:
                hover_geometry(session, geometry)
                action_data = {"hovered": True}
            except Exception:
                action_data = selected_eval(world, r"""
                  const r=el.getBoundingClientRect(),opts={bubbles:true,clientX:r.left+r.width/2,clientY:r.top+r.height/2};
                  el.dispatchEvent(new MouseEvent('mouseover',opts));el.dispatchEvent(new MouseEvent('mouseenter',opts));
                  el.dispatchEvent(new MouseEvent('mousemove',opts));return {hovered:true,syntheticFallback:true};
                """)
        elif op == "scroll_into_view":
            block = str(payload.get("block") or "center")
            inline = str(payload.get("inline") or "nearest")
            if block not in ("start", "center", "end", "nearest"):
                block = "center"
            if inline not in ("start", "center", "end", "nearest"):
                inline = "nearest"
            action_data = selected_eval(
                world, "el.scrollIntoView({block:%s,inline:%s,behavior:'auto'});return {scrolled:true};" %
                (json.dumps(block), json.dumps(inline)))
            time.sleep(0.12)
            geometry = selected_geometry(session, world)
            action_data["geometry"] = geometry
        elif op == "scroll":
            try:
                delta_x = int(payload.get("deltaX") or 0)
                delta_y = int(payload.get("deltaY") or 0)
            except (TypeError, ValueError):
                delta_x = delta_y = 0
            direction = str(payload.get("direction") or "").lower()
            amount = max(1, min(10000, abs(int(payload.get("amount") or 600))))
            if not delta_x and not delta_y:
                if direction == "up":
                    delta_y = -amount
                elif direction == "left":
                    delta_x = -amount
                elif direction == "right":
                    delta_x = amount
                else:
                    delta_y = amount
            delta_x, delta_y = max(-50000, min(50000, delta_x)), max(-50000, min(50000, delta_y))
            if world:
                action_data = selected_eval(world, r"""
                  let target=el;
                  for(let depth=0;target&&depth<40;depth++,target=target.parentElement){
                    const s=getComputedStyle(target);
                    if((target.scrollHeight>target.clientHeight||target.scrollWidth>target.clientWidth)&&
                       /(auto|scroll)/.test(s.overflow+s.overflowX+s.overflowY))break;
                  }
                  if(target){target.scrollBy({left:%d,top:%d,behavior:'auto'});}
                  else{window.scrollBy({left:%d,top:%d,behavior:'auto'});}
                  return {scrolled:true,deltaX:%d,deltaY:%d};
                """ % (delta_x, delta_y, delta_x, delta_y, delta_x, delta_y))
            else:
                top_world = next((candidate for candidate in worlds if candidate.get("depth") == 0), worlds[0])
                value = top_world["session"].evaluate_in_context(
                    "(()=>{window.scrollBy({left:%d,top:%d,behavior:'auto'});"
                    "return {scrolled:true,deltaX:%d,deltaY:%d};})()" %
                    (delta_x, delta_y, delta_x, delta_y),
                    top_world.get("contextId"), timeout=10, return_by_value=True).get("value")
                action_data = value if isinstance(value, dict) else {"scrolled": True}
        elif op == "press":
            chord = str(payload.get("key") or payload.get("chord") or "")
            repeats = max(1, min(50, int(payload.get("repeats") or 1)))
            if world:
                selected_eval(world, "el.focus({preventScroll:true});return {focused:true};")
            js_dialog = javascript_dialog_from_events(session)
            if js_dialog.get("open") and chord.strip().lower() in ("enter", "return", "escape", "esc"):
                accept = chord.strip().lower() in ("enter", "return")
                session.call("Page.handleJavaScriptDialog", {"accept": accept}, timeout=10)
                action_data = {"dialogHandled": True, "accepted": accept}
            elif native.get("open"):
                do_dialog({"activate": True})
                try:
                    key = xdo_chord(chord)
                except ValueError as ex:
                    action_data = {"error": str(ex), "nativeDialog": True}
                else:
                    pressed, output = run_x11_checked(
                        ["xdotool", "key", "--clearmodifiers"] + [key] * repeats, timeout=10)
                    if pressed:
                        action_data = {"pressed": True, "nativeDialog": True}
                    else:
                        action_data = {"error": "The native dialog did not take the key '%s': %s" %
                                       (key, bounded_text(output, 200)),
                                       "pressed": False, "nativeDialog": True}
            else:
                dispatch_key(session, chord, repeats)
                action_data = {"pressed": True}
        elif op in ("click", "download"):
            if op == "download" and challenge_provider(((item or {}).get("frame") or {}).get("url")):
                result = error_result("not-a-download", "This control belongs to a human-verification widget and saves no file.", control=item)
                result["op"] = op
                return add_control_state(result, session, tab, index, before_tab_ids)
            geometry = selected_geometry(session, world)
            cleared = None
            if geometry and geometry.get("intercepted") and payload.get("dismissOverlays") is not False:
                # Clear whatever is on top and re-measure before calling this a failure.
                cleared = selected_eval(world, INTERCEPTOR_DISMISS_JS)
                if cleared.get("dismissed"):
                    time.sleep(0.25)
                    geometry = selected_geometry(session, world)
            if geometry and geometry.get("intercepted"):
                result = error_result(
                    "intercepted",
                    "The click point is covered by another element and the cover could not be cleared "
                    "automatically. Inspect mode=controls, close the overlay through its own control, "
                    "or target the overlay itself.",
                    control=item, geometry=geometry,
                    detail={"dismissAttempt": cleared} if cleared else None)
                result["op"] = op
                return add_control_state(result, session, tab, index, before_tab_ids)
            if op == "download":
                downloads = DownloadWatch(download_dir, save_as)
                downloads.tab_id = tab.get("id")
            click_geometry(
                session, geometry, str(payload.get("button") or "left").lower(),
                max(1, min(2, int(payload.get("clicks") or 1))))
            action_data = {"clicked": True, "geometry": geometry}
            if downloads:
                reports = downloads.wait(download_by)
                if reports is None:
                    result = error_result(
                        "no-download", "The control was clicked, but no download began. If it opened a menu, a page or a preview, "
                        "use the control there that saves the file, or pass the file's own address as url.", control=item)
                    result["op"] = op
                    return add_control_state(result, session, tab, index, before_tab_ids)
                result = download_report(op, reports, control=item)
                return add_control_state(result, session, tab, index, before_tab_ids)
            if cleared and cleared.get("dismissed"):
                action_data["clearedOverlay"] = cleared

        if action_data.get("error"):
            code = "not-applied" if action_data.get("verified") is False else "action-not-supported"
            result = error_result(code, action_data.get("error"),
                                  control=item, detail={
                                      key: value for key, value in action_data.items() if key != "error"})
            result["op"] = op
            return add_control_state(result, session, tab, index, before_tab_ids)
        time.sleep(0.15)
        # Clicks and key presses can synchronously navigate or detach their frame. The action still
        # succeeded in that case; a failed best-effort refresh must not turn it into a false error.
        try:
            refreshed = refresh_selected(tab, world) if world else None
        except Exception:
            refreshed = None
        if refreshed and item and item.get("ref"):
            refreshed["ref"] = item["ref"]
        result = {
            "ok": True, "op": op, "result": action_data,
            "control": refreshed or item,
        }
        if which_field:
            result["note"] = which_field
        if world_warnings:
            result["warnings"] = world_warnings[:20]
        return add_control_state(result, session, tab, index, before_tab_ids)
    except Exception as ex:
        result = error_result("page-crashed" if isinstance(ex, PageCrashed) else op + "-failed", bounded_text(ex, 1200))
        result["op"] = op
        try:
            return add_control_state(result, session, tab, index, before_tab_ids)
        except Exception:
            result["nativeDialog"] = detect_native_dialog()
            return result
    finally:
        if downloads:
            downloads.close()
        if watch:
            watch.leave_for_next_call(tab)
        if op in EDITS_FORM:
            mark_edited(session, tab)
        close_owned_worlds(worlds)
        session.close()


# ── input verification: what pointer/keyboard input will hit, and whether it arrived ─────────
# A coordinate click is the agent's estimate of where a control is. On modern pages that estimate
# misses — the text centre of a styled div, the backdrop beside a modal's button, a browser bubble
# on top — and the harness used to answer "Clicked (x,y)." either way, so a miss surfaced turns
# later as "nothing happened". preflight says what the input will hit before it is sent and arms a
# receipt; receipt says whether the input actually reached the page.
#
# Both run in a private isolated world ("klive-input") that page scripts cannot see. It is created
# once per document and found again by its stored context id, so no DevTools domain is enabled on
# the page for this: these probes run around every click, and Runtime.enable in particular is a
# well-known bot-detection signal.

INPUT_WORLD = "klive-input"
INPUT_STATE_FILE = os.environ.get("KLIVE_INPUT_STATE_FILE", "/tmp/klive-input-worlds.json")
INPUT_ACTION = "Input."

INPUT_JS_HELPERS = r"""
  const __clip = (value, max) => {
    value = String(value == null ? '' : value).replace(/\s+/g, ' ').trim();
    return value.length <= max ? value : value.slice(0, max) + '…';
  };
  const __ACTION_ROLES = new Set(['button','link','checkbox','radio','switch','tab','menuitem',
    'menuitemcheckbox','menuitemradio','option','combobox','textbox','searchbox','slider','spinbutton',
    'treeitem','listbox']);
  const __roleOf = el => {
    const explicit = (el.getAttribute('role') || '').trim().split(/\s+/)[0];
    if (explicit) return explicit.toLowerCase();
    const tag = el.tagName.toLowerCase(), type = (el.getAttribute('type') || '').toLowerCase();
    if (tag === 'button' || (tag === 'input' && ['button','submit','reset','image'].includes(type))) return 'button';
    if (tag === 'a' && el.hasAttribute('href')) return 'link';
    if (tag === 'select') return 'combobox';
    if (tag === 'textarea') return 'textbox';
    if (tag === 'input') return ['checkbox','radio'].includes(type) ? type : type === 'file' ? 'file' : 'textbox';
    return '';
  };
  const __nameOf = el => __clip(el.getAttribute('aria-label') || el.getAttribute('title') ||
    el.getAttribute('alt') || (el.childElementCount < 16 ? (el.innerText || el.textContent) : '') ||
    el.getAttribute('placeholder') || (el.tagName.toLowerCase() === 'input' &&
    ['button','submit','reset'].includes((el.getAttribute('type') || '').toLowerCase()) ? el.value : '') || '', 100);
  const __semantic = el => {
    if (!el || el.nodeType !== 1) return false;
    const tag = el.tagName.toLowerCase();
    if (tag === 'a') return el.hasAttribute('href') || el.hasAttribute('onclick') || el.hasAttribute('role');
    if (['button','select','textarea','summary','label','option'].includes(tag)) return true;
    if (tag === 'input') return (el.getAttribute('type') || '').toLowerCase() !== 'hidden';
    if (__ACTION_ROLES.has((el.getAttribute('role') || '').toLowerCase())) return true;
    if (el.isContentEditable || el.hasAttribute('onclick')) return true;
    return el.hasAttribute('tabindex') && el.tabIndex >= 0;
  };
  const __pointer = el => { try { return getComputedStyle(el).cursor === 'pointer'; } catch (_) { return false; } };
  const __up = el => { const root = el.getRootNode && el.getRootNode(); return el.parentElement || (root && root.host) || null; };
  // The control that handles a click on el: the nearest element with real semantics (a button,
  // a link, a role, a handler attribute). Failing that, the outermost element of the unbroken
  // cursor:pointer run above el — cursor is inherited, so the innermost pointer element is
  // usually just a label inside the real clickable card.
  const __control = el => {
    let pointer = null, chain = true;
    for (let x = el, depth = 0; x && depth < 14; x = __up(x), depth++) {
      if (__semantic(x)) return x;
      if (chain && __pointer(x)) pointer = x; else chain = false;
    }
    return pointer;
  };
  const __editable = el => {
    const tag = el.tagName.toLowerCase(), type = (el.getAttribute('type') || '').toLowerCase();
    return el.isContentEditable || tag === 'textarea' || (tag === 'input' && !['button','submit','reset',
      'image','checkbox','radio','range','file','hidden','color'].includes(type));
  };
  const __describe = el => {
    if (!el) return null;
    const r = el.getBoundingClientRect();
    const tag = el.tagName.toLowerCase(), type = (el.getAttribute('type') || '').toLowerCase();
    return {tag, role: __roleOf(el), name: __nameOf(el), id: __clip(el.id, 80),
      cls: __clip(typeof el.className === 'string' ? el.className.split(/\s+/).filter(Boolean).slice(0, 2).join('.') : '', 80),
      type, disabled: !!el.disabled || el.getAttribute('aria-disabled') === 'true', editable: __editable(el),
      fileInput: tag === 'input' && type === 'file',
      rect: {x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.width), h: Math.round(r.height)}};
  };
"""

# Installed once per document. Listens in the capture phase on window, so it sees what reaches the
# page before any page handler can stop it, and keeps only counts and short target labels — never
# key values, so a typed password is not recorded anywhere.
INPUT_WORLD_JS = r"""
(() => {
  const KEY = __KEY__;
  if (globalThis.__kliveInput && globalThis.__kliveInput.key === KEY) return {installed: false};
""" + INPUT_JS_HELPERS + r"""
  const MOVES = new Set(['pointermove', 'mousemove']);
  const KEYS = new Set(['keydown', 'keyup', 'beforeinput', 'input']);
  const label = el => el && el.nodeType === 1 ? {tag: el.tagName.toLowerCase(), id: __clip(el.id, 60),
    role: __roleOf(el), name: __clip(el.getAttribute('aria-label') || el.getAttribute('title') ||
    (el.childElementCount < 16 ? el.textContent : '') || '', 80)} : null;
  const docMarker = () => String(performance.timeOrigin) + '|' + location.href;
  const state = {key: KEY, nonce: '', armedAt: 0, events: [], moves: 0, lastMove: null, keys: 0,
    inputs: 0, doc: docMarker(), focus: null, focusFrame: null, before: '', sel: [null, null]};
  const record = event => {
    if (!state.nonce) return;
    const type = event.type;
    if (MOVES.has(type)) {
      state.moves++;
      state.lastMove = {x: Math.round(event.clientX), y: Math.round(event.clientY), trusted: event.isTrusted};
      return;
    }
    if (KEYS.has(type)) {
      if (type === 'keydown' || type === 'beforeinput') state.keys++;
      if (type === 'input') state.inputs++;
      if (state.events.length < 60) state.events.push({type, trusted: event.isTrusted,
        at: Math.round(performance.now() - state.armedAt), target: label(event.target)});
      return;
    }
    if (state.events.length >= 200) state.events.shift();
    const target = event.target && event.target.nodeType === 1 ? event.target
      : (event.target && event.target.parentElement) || null;
    state.events.push({type, trusted: event.isTrusted, x: Math.round(event.clientX || 0),
      y: Math.round(event.clientY || 0), at: Math.round(performance.now() - state.armedAt), target: label(target)});
  };
  for (const type of ['pointermove', 'mousemove', 'pointerdown', 'mousedown', 'pointerup', 'mouseup',
                      'click', 'dblclick', 'contextmenu', 'keydown', 'keyup', 'beforeinput', 'input', 'focusin'])
    window.addEventListener(type, record, {capture: true, passive: true});
  state.arm = nonce => {
    state.nonce = nonce; state.armedAt = performance.now(); state.events = []; state.moves = 0;
    state.lastMove = null; state.keys = 0; state.inputs = 0; state.doc = docMarker();
    return true;
  };
  state.docMarker = docMarker;
  globalThis.__kliveInput = state;
  return {installed: true};
})()
"""

DESCRIBE_HIT_JS = "function(px, py) {" + INPUT_JS_HELPERS + r"""
  const el = this && this.nodeType === 1 ? this : (this && this.parentElement) || null;
  if (!el) return {missing: true};
  const target = __control(el);
  const control = target || el, tag = control.tagName.toLowerCase();
  const opensFileChooser = (tag === 'input' && (control.getAttribute('type') || '').toLowerCase() === 'file')
    || (tag === 'label' && !!control.control && control.control.type === 'file');
  let cursor = '';
  try { cursor = getComputedStyle(el).cursor; } catch (_) {}
  return {hit: __describe(el), actionable: __describe(target), opensFileChooser, cursor,
          frameUrl: location.href, local: {x: Math.round(px), y: Math.round(py)}};
}"""

NEARBY_JS = "((px, py) => {" + INPUT_JS_HELPERS + r"""
  const seen = new Set(), found = [];
  for (const radius of [6, 14, 26, 42, 64, 90]) {
    for (let k = 0; k < 8; k++) {
      const angle = k * Math.PI / 4;
      const x = px + Math.cos(angle) * radius, y = py + Math.sin(angle) * radius;
      if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) continue;
      for (const candidate of document.elementsFromPoint(x, y).slice(0, 6)) {
        const target = __control(candidate);
        if (!target || seen.has(target)) continue;
        seen.add(target);
        const r = target.getBoundingClientRect();
        if (r.width < 2 || r.height < 2) continue;
        const dx = Math.max(r.left - px, 0, px - r.right), dy = Math.max(r.top - py, 0, py - r.bottom);
        const item = __describe(target);
        item.distance = Math.round(Math.hypot(dx, dy));
        item.centre = {x: Math.round(r.left + r.width / 2), y: Math.round(r.top + r.height / 2)};
        found.push(item);
      }
    }
  }
  found.sort((a, b) => a.distance - b.distance);
  return found.slice(0, 5);
})"""

FOCUS_JS = "(() => {" + INPUT_JS_HELPERS + r"""
  const s = globalThis.__kliveInput;
  let el = document.activeElement;
  for (let i = 0; el && el.shadowRoot && el.shadowRoot.activeElement && i < 10; i++) el = el.shadowRoot.activeElement;
  s.focus = null; s.focusFrame = null; s.before = ''; s.sel = [null, null];
  if (!el || el === document.body || el === document.documentElement) return {kind: 'none', hasFocus: document.hasFocus()};
  const tag = el.tagName.toLowerCase();
  if (tag === 'iframe' || tag === 'frame') { s.focusFrame = el; return {kind: 'frame'}; }
  const type = (el.getAttribute('type') || '').toLowerCase();
  const value = el.isContentEditable ? (el.textContent || '') : (typeof el.value === 'string' ? el.value : '');
  let start = null, end = null;
  try { if (typeof el.selectionStart === 'number') { start = el.selectionStart; end = el.selectionEnd; } } catch (_) {}
  s.focus = el; s.before = value; s.sel = [start, end];
  const d = __describe(el);
  return {kind: __editable(el) ? 'editable' : 'other', tag, type, password: type === 'password',
    name: d.name, id: d.id, role: d.role, readOnly: !!el.readOnly, disabled: !!el.disabled,
    valueLength: value.length, value: type === 'password' ? null : value.slice(0, 200),
    selStart: start, selEnd: end, hasFocus: document.hasFocus()};
})()"""

RECEIPT_JS = r"""
(() => {
  const s = globalThis.__kliveInput;
  if (!s) return {missing: true};
  const count = types => s.events.filter(e => types.includes(e.type)).length;
  const firstOf = types => s.events.find(e => types.includes(e.type)) || null;
  const downs = s.events.filter(e => e.type === 'pointerdown' || e.type === 'mousedown');
  const el = s.focus;
  const value = el ? (el.isContentEditable ? (el.textContent || '') : (typeof el.value === 'string' ? el.value : '')) : null;
  return {key: s.key, nonce: s.nonce, docChanged: s.docMarker() !== s.doc, moves: s.moves, lastMove: s.lastMove,
    downs: downs.length, trustedDowns: downs.filter(e => e.trusted).length,
    clicks: count(['click', 'dblclick', 'contextmenu']), firstDown: downs[0] || null,
    firstClick: firstOf(['click', 'dblclick', 'contextmenu']), keys: s.keys, inputs: s.inputs,
    keyTarget: (firstOf(['keydown', 'beforeinput']) || {}).target || null,
    focus: el ? {connected: el.isConnected, stillFocused: (el.getRootNode && el.getRootNode().activeElement === el)
      || document.activeElement === el, before: s.before, after: value, sel: s.sel} : null};
})()
"""

METRICS_JS = ("(() => ({screenX:window.screenX||0,screenY:window.screenY||0,"
              "outerWidth:window.outerWidth||window.innerWidth,outerHeight:window.outerHeight||window.innerHeight,"
              "innerWidth:window.innerWidth,innerHeight:window.innerHeight,devicePixelRatio:window.devicePixelRatio||1}))()")

# Provider frames a "not a robot" / humanity checkbox lives in. Clicks inside them are scored for
# automation and silently rejected; the harness counts them so an agent gets exactly one try.
CHALLENGE_FRAME = re.compile(
    r"(recaptcha/(api2|enterprise)/(anchor|bframe))|hcaptcha\.com/captcha|challenges\.cloudflare\.com|"
    r"challenges\.fed\.cloudflare\.com|arkoselabs\.com|funcaptcha\.com", re.I)


def challenge_provider(url):
    url = url or ""
    if not CHALLENGE_FRAME.search(url):
        return None
    if "recaptcha" in url.lower():
        return "recaptcha"
    if "hcaptcha" in url.lower():
        return "hcaptcha"
    if "cloudflare" in url.lower():
        return "turnstile"
    return "arkose"


def load_input_worlds():
    try:
        with open(INPUT_STATE_FILE, "r") as handle:
            state = json.load(handle)
        return state if isinstance(state, dict) else {}
    except Exception:
        return {}


def save_input_worlds(state):
    try:
        live = {item.get("id") for item in list_targets()}
        state = {key: value for key, value in state.items() if key.split("|", 1)[0] in live}
        while len(state) > 64:
            state.pop(next(iter(state)))
        temporary = INPUT_STATE_FILE + ".tmp"
        with open(temporary, "w") as handle:
            json.dump(state, handle)
        os.replace(temporary, INPUT_STATE_FILE)
    except Exception:
        pass


def world_eval(session, context_id, expression, timeout=6):
    result = session.call("Runtime.evaluate", {
        "expression": expression, "contextId": context_id, "returnByValue": True,
        "awaitPromise": False}, timeout=timeout)
    if result.get("exceptionDetails"):
        details = result["exceptionDetails"]
        raise RuntimeError(details.get("text") or ((details.get("exception") or {}).get("description"))
                           or "evaluation failed")
    return (result.get("result") or {}).get("value")


def input_world(session, target_id, frame_id, worlds):
    """The document's private input world, reused when its stored context still answers with
    our key. Context ids can be reissued in a renderer that replaced the old one, which is why the
    key is checked rather than trusted."""
    key_name = (target_id or "") + "|" + (frame_id or "")
    entry = worlds.get(key_name)
    if isinstance(entry, dict) and entry.get("ctx"):
        try:
            if world_eval(session, entry["ctx"],
                          "(globalThis.__kliveInput && globalThis.__kliveInput.key) || ''", 3) == entry.get("key"):
                worlds.pop(key_name, None)
                worlds[key_name] = entry
                return entry["ctx"]
        except Exception:
            pass
    made = session.call("Page.createIsolatedWorld", {
        "frameId": frame_id, "worldName": INPUT_WORLD, "grantUniveralAccess": False}, timeout=6)
    context_id = made.get("executionContextId")
    if not context_id:
        raise RuntimeError("could not create the input-verification world")
    key = hashlib.sha256(os.urandom(16)).hexdigest()[:24]
    world_eval(session, context_id, INPUT_WORLD_JS.replace("__KEY__", json.dumps(key)), 6)
    worlds.pop(key_name, None)
    worlds[key_name] = {"ctx": context_id, "key": key}
    return context_id


def page_responsive(session, timeout=1.5):
    """A renderer behind a JavaScript alert/confirm/'Leave site?' dialog stops answering scripts,
    and a session that attached after the dialog opened can neither see nor answer it over CDP."""
    try:
        result = session.call("Runtime.evaluate", {"expression": "1", "returnByValue": True}, timeout=timeout)
        return (result.get("result") or {}).get("value") == 1
    except Exception:
        return False


def window_metrics(session):
    value = session.call("Runtime.evaluate", {"expression": METRICS_JS, "returnByValue": True},
                         timeout=4).get("result", {}).get("value") or {}
    border_x = max(0.0, (float(value.get("outerWidth") or 0) - float(value.get("innerWidth") or 0)) / 2.0)
    browser_top = max(0.0, float(value.get("outerHeight") or 0) - float(value.get("innerHeight") or 0) - border_x)
    return {
        "screenX": float(value.get("screenX") or 0), "screenY": float(value.get("screenY") or 0),
        "outerWidth": float(value.get("outerWidth") or 0), "outerHeight": float(value.get("outerHeight") or 0),
        "innerWidth": float(value.get("innerWidth") or 0), "innerHeight": float(value.get("innerHeight") or 0),
        "scale": max(0.25, min(8.0, float(value.get("devicePixelRatio") or 1.0))),
        "borderX": border_x, "browserTop": browser_top,
    }


def screen_to_viewport(metrics, screen_x, screen_y):
    """Inverse of selected_geometry's mapping: desktop pixels to the active tab's viewport."""
    scale = metrics["scale"]
    vx = screen_x / scale - metrics["screenX"] - metrics["borderX"]
    vy = screen_y / scale - metrics["screenY"] - metrics["browserTop"]
    if 0 <= vx < metrics["innerWidth"] and 0 <= vy < metrics["innerHeight"]:
        region = "page"
    elif (metrics["screenX"] <= screen_x / scale < metrics["screenX"] + metrics["outerWidth"]
          and metrics["screenY"] <= screen_y / scale < metrics["screenY"] + metrics["outerHeight"]):
        region = "browser-ui"
    else:
        region = "outside"
    return vx, vy, region


def viewport_to_screen(metrics, vx, vy):
    scale = metrics["scale"]
    return (int(round((metrics["screenX"] + metrics["borderX"] + vx) * scale)),
            int(round((metrics["screenY"] + metrics["browserTop"] + vy) * scale)))


def target_for_frame(frame_id):
    return next((item for item in list_targets()
                 if item.get("id") == frame_id and item.get("type") == "iframe"
                 and item.get("webSocketDebuggerUrl")), None)


def hit_test_point(session, target_id, vx, vy, worlds, sessions, offset=(0.0, 0.0), depth=0):
    """What a click at viewport (vx, vy) lands on, descending into out-of-process frames through
    their own targets (same-process frames are hit-tested through directly). Returns the frame
    chain needed to arm a receipt where the click will actually be delivered."""
    location = session.call("DOM.getNodeForLocation", {
        "x": int(round(vx)), "y": int(round(vy)), "ignorePointerEventsNone": True,
        "includeUserAgentShadowDOM": False}, timeout=5)
    backend = location.get("backendNodeId")
    frame_id = location.get("frameId")
    node = session.call("DOM.describeNode", {"backendNodeId": backend}, timeout=5).get("node") or {}
    if (node.get("nodeName") or "").upper() in ("IFRAME", "FRAME") and node.get("frameId") and depth < 4:
        child = target_for_frame(node["frameId"])
        if child:
            quad = (session.call("DOM.getBoxModel", {"backendNodeId": backend}, timeout=5)
                    .get("model") or {}).get("content") or []
            ox, oy = (min(quad[0::2]), min(quad[1::2])) if len(quad) >= 8 else (0.0, 0.0)
            child_session = Session(child["webSocketDebuggerUrl"], timeout=8)
            sessions.append(child_session)
            return hit_test_point(child_session, child.get("id"), vx - ox, vy - oy, worlds, sessions,
                                  (offset[0] + ox, offset[1] + oy), depth + 1)
    context_id = input_world(session, target_id, frame_id, worlds)
    resolved = session.call("DOM.resolveNode", {"backendNodeId": backend, "executionContextId": context_id},
                            timeout=5)
    object_id = (resolved.get("object") or {}).get("objectId")
    described = {}
    if object_id:
        described = (session.call("Runtime.callFunctionOn", {
            "objectId": object_id, "functionDeclaration": DESCRIBE_HIT_JS,
            "arguments": [{"value": vx}, {"value": vy}], "returnByValue": True}, timeout=6)
            .get("result") or {}).get("value") or {}
    return {"session": session, "targetId": target_id, "frameId": frame_id, "contextId": context_id,
            "offset": offset, "local": (vx, vy), "describe": described, "depth": depth}


def focus_snapshot(session, target_id, frame_id, worlds, sessions, depth=0):
    """The element that will receive typing, through same- and cross-process frames, and the
    session/world it lives in. Its value before typing is kept in the private world so the
    receipt can compare like with like."""
    context_id = input_world(session, target_id, frame_id, worlds)
    info = world_eval(session, context_id, FOCUS_JS, 6) or {}
    if info.get("kind") == "frame" and depth < 4:
        remote = session.call("Runtime.evaluate", {
            "expression": "globalThis.__kliveInput.focusFrame", "contextId": context_id,
            "returnByValue": False}, timeout=4).get("result") or {}
        node = session.call("DOM.describeNode", {"objectId": remote.get("objectId")}, timeout=4).get("node") or {}
        child_frame = node.get("frameId")
        if child_frame:
            child = target_for_frame(child_frame)
            if child:
                child_session = Session(child["webSocketDebuggerUrl"], timeout=8)
                sessions.append(child_session)
                return focus_snapshot(child_session, child.get("id"), child_frame, worlds, sessions, depth + 1)
            return focus_snapshot(session, target_id, child_frame, worlds, sessions, depth + 1)
    info["targetId"] = target_id
    info["frameId"] = frame_id
    return info, session, context_id


def top_frame_id(session):
    return ((session.call("Page.getFrameTree", timeout=5).get("frameTree") or {}).get("frame") or {}).get("id")


def fast_active_index(tabs):
    """The foreground tab, asking the remembered one first: a full visibility scan opens a
    connection per tab, which is too slow to run around every click."""
    if len(tabs) <= 1:
        return 0
    remembered = remembered_active_id()
    for index, tab in enumerate(tabs):
        if tab.get("id") == remembered and is_visible(tab):
            return index
    return active_index(tabs)


WINDOW_TYPE = re.compile(r"_NET_WM_WINDOW_TYPE_([A-Z_]+)")


def x11_window(window_id):
    geometry = {}
    for line in run_x11(["xdotool", "getwindowgeometry", "--shell", window_id]).splitlines():
        if "=" in line:
            name, value = line.split("=", 1)
            geometry[name.strip()] = value.strip()
    try:
        x, y = int(geometry["X"]), int(geometry["Y"])
        width, height = int(geometry["WIDTH"]), int(geometry["HEIGHT"])
    except (KeyError, ValueError):
        return None
    properties = run_x11(["xprop", "-id", window_id, "_NET_WM_WINDOW_TYPE", "WM_WINDOW_ROLE"])
    role = re.search(r'WM_WINDOW_ROLE\(STRING\) = "([^"]*)"', properties)
    return {"id": int(window_id), "title": run_x11(["xdotool", "getwindowname", window_id])[:200],
            "x": x, "y": y, "width": width, "height": height,
            "types": [kind.lower() for kind in WINDOW_TYPE.findall(properties)],
            "role": role.group(1) if role else ""}


def desktop_windows():
    """Every visible Chromium-owned window. Bubbles ("Restore pages?", save-password, permission
    prompts), open <select> menus and native dialogs are separate X windows that sit above the
    page and take its input, while the page itself reports nothing unusual."""
    ids = []
    for token in run_x11(["xdotool", "search", "--onlyvisible", "--class", "chromium"]).split():
        if token.isdigit() and token not in ids:
            ids.append(token)
    windows = [window for window in (x11_window(identifier) for identifier in ids[:16])
               if window and window["width"] > 2 and window["height"] > 2]
    active = run_x11(["xdotool", "getactivewindow"]).strip()
    focus = run_x11(["xdotool", "getwindowfocus", "-f"]).strip()
    browsers = [window for window in windows if window["role"] == "browser"] or \
        [window for window in windows if BROWSER_WINDOW_TITLE.search(window["title"] or "")]
    main = max(browsers or windows, key=lambda w: w["width"] * w["height"]) if windows else None
    overlays = []
    for window in windows:
        if main and window["id"] == main["id"]:
            continue
        types = window["types"]
        if "tooltip" in types:
            continue
        if any(kind in types for kind in ("menu", "dropdown_menu", "popup_menu", "combo")):
            kind = "menu"
        elif FILE_CHOOSER_TITLE.search(window["title"] or ""):
            kind = "file-chooser"
        elif "dialog" in types or (window["title"] and not BROWSER_WINDOW_TITLE.search(window["title"])
                                   and window["width"] * window["height"] > 160000):
            kind = "dialog"
        elif main and window["width"] * window["height"] >= 0.6 * main["width"] * main["height"]:
            continue  # a second browser window, not an overlay
        else:
            kind = "bubble"
        window["kind"] = kind
        overlays.append(window)
    return {
        "available": bool(windows),
        "activeId": int(active) if active.isdigit() else None,
        "focusId": int(focus) if focus.isdigit() else None,
        "browser": main, "overlays": overlays,
    }


def window_contains(window, x, y):
    return window["x"] <= x < window["x"] + window["width"] and window["y"] <= y < window["y"] + window["height"]


def dismiss_stray_overlays(windows, x=None, y=None):
    """Close a browser bubble or menu that holds the keyboard (or grabs the pointer) when the
    action is not aimed at it. Escape is what a person would press; it is sent only when the
    overlay itself has focus, so it can never close a dialog inside the page by accident."""
    dismissed = []
    for overlay in windows.get("overlays") or []:
        if overlay.get("kind") not in ("bubble", "menu"):
            continue
        if x is not None and y is not None and window_contains(overlay, x, y):
            continue
        focused = overlay["id"] in (windows.get("focusId"), windows.get("activeId"))
        if overlay["kind"] == "menu" or focused:
            run_x11(["xdotool", "key", "--clearmodifiers", "Escape"], timeout=3)
            dismissed.append({"kind": overlay["kind"], "title": overlay.get("title") or "",
                              "bounds": {k: overlay[k] for k in ("x", "y", "width", "height")}})
            break
    if dismissed:
        time.sleep(0.25)
        windows = desktop_windows()
    return dismissed, windows


def summarize_windows(windows, x=None, y=None):
    active_id = windows.get("activeId")
    browser = windows.get("browser")
    overlays = []
    for overlay in windows.get("overlays") or []:
        overlays.append({
            "kind": overlay.get("kind"), "title": overlay.get("title") or "",
            "bounds": {k: overlay[k] for k in ("x", "y", "width", "height")},
            "coversPoint": x is not None and y is not None and window_contains(overlay, x, y),
            "focused": overlay["id"] in (windows.get("focusId"), active_id),
        })
    active_title = None
    if active_id is not None:
        active_title = run_x11(["xdotool", "getwindowname", str(active_id)])[:200] or None
    return {"available": windows.get("available", False),
            "browserActive": bool(browser and active_id == browser["id"]),
            "browserBounds": {k: browser[k] for k in ("x", "y", "width", "height")} if browser else None,
            "activeTitle": active_title,
            "overlays": overlays[:8]}


def arm_world(session, context_id, nonce):
    return world_eval(session, context_id, "globalThis.__kliveInput.arm(%s)" % json.dumps(nonce), 4)


def do_preflight(payload):
    """What the coming input will hit, plus an armed receipt. Never raises: an inconclusive probe
    must not stop the action, so failures come back as ok:false with whatever was learned."""
    started = time.time()
    intent = str(payload.get("intent") or "click").strip().lower()
    nonce = str(payload.get("nonce") or "")[:64]
    x, y = payload.get("x"), payload.get("y")
    has_point = isinstance(x, (int, float)) and isinstance(y, (int, float))
    result = {"ok": True, "intent": intent, "nonce": nonce}
    sessions = []
    try:
        windows = desktop_windows()
        if payload.get("dismissStray", True) and windows.get("overlays"):
            dismissed, windows = dismiss_stray_overlays(windows, x if has_point else None, y if has_point else None)
            if dismissed:
                result["dismissed"] = dismissed
        result["windows"] = summarize_windows(windows, x if has_point else None, y if has_point else None)
        result["nativeDialog"] = detect_native_dialog()
        tabs = list_tabs()
        if not tabs:
            result["page"] = {"available": False}
            return result
        if payload.get("tabIndex") not in (None, -1):
            index = resolve_index(tabs, payload.get("tabIndex"))
        else:
            # Typing goes to the front window. The remembered tab can be the visible one of another
            # window (the page that opened a sign-in popup), so follow mode=tabs, which logins are checked by.
            index = active_index(tabs) if intent == "type" else fast_active_index(tabs)
        tab = tabs[index]
        session = session_for(tab)
        sessions.append(session)
        responsive = page_responsive(session)
        result["page"] = {"available": True, "tabId": tab.get("id"), "tabIndex": index,
                          "url": safe_url(tab.get("url") or ""), "title": bounded_text(tab.get("title") or "", 200),
                          "responsive": responsive}
        if not responsive:
            result["page"]["blocked"] = ("The page stopped answering scripts: a JavaScript alert/confirm/"
                                         "'Leave site?' dialog is most likely open, or the page is frozen.")
            return result
        metrics = window_metrics(session)
        worlds = load_input_worlds()
        top_frame = top_frame_id(session)
        armed = []

        def arm(owner, target_id, frame_id, context_id, point=None):
            if not payload.get("arm") or not nonce:
                return
            if any(item["targetId"] == target_id and item["frameId"] == frame_id for item in armed):
                return
            arm_world(owner, context_id, nonce)
            entry = {"targetId": target_id, "frameId": frame_id}
            if point is not None:
                # Where, in this frame's own coordinates, the pointer is meant to end up. The
                # receipt measures how close the last move the page saw came to it.
                entry["x"], entry["y"] = int(round(point[0])), int(round(point[1]))
            armed.append(entry)

        if has_point:
            vx, vy, region = screen_to_viewport(metrics, float(x), float(y))
            result["point"] = {"region": region, "viewport": {"x": int(round(vx)), "y": int(round(vy))}}
            if region == "page":
                top_context = input_world(session, tab.get("id"), top_frame, worlds)
                arm(session, tab.get("id"), top_frame, top_context, (vx, vy))
                hit = hit_test_point(session, tab.get("id"), vx, vy, worlds, sessions)
                described = hit["describe"] or {}
                provider = challenge_provider(described.get("frameUrl"))
                result["hit"] = {
                    "frameId": hit["frameId"], "frameUrl": safe_url(described.get("frameUrl") or ""),
                    "crossOrigin": hit["depth"] > 0, "element": described.get("hit"),
                    "actionable": described.get("actionable"), "cursor": described.get("cursor"),
                    "opensFileChooser": bool(described.get("opensFileChooser")), "challenge": provider,
                }
                arm(hit["session"], hit["targetId"], hit["frameId"], hit["contextId"], hit["local"])
                actionable = described.get("actionable")
                if actionable and actionable.get("rect"):
                    rect = actionable["rect"]
                    centre = viewport_to_screen(metrics, hit["offset"][0] + rect["x"] + rect["w"] / 2.0,
                                                hit["offset"][1] + rect["y"] + rect["h"] / 2.0)
                    result["hit"]["actionableScreen"] = {"x": centre[0], "y": centre[1]}
                elif not provider and payload.get("nearby", True):
                    try:
                        near = world_eval(hit["session"], hit["contextId"],
                                          NEARBY_JS + "(%f, %f)" % (hit["local"][0], hit["local"][1]), 6) or []
                    except Exception:
                        near = []
                    for item in near:
                        centre = item.get("centre") or {}
                        sx, sy = viewport_to_screen(metrics, hit["offset"][0] + float(centre.get("x") or 0),
                                                    hit["offset"][1] + float(centre.get("y") or 0))
                        item["screen"] = {"x": sx, "y": sy}
                        item.pop("centre", None)
                    result["nearby"] = near
        if intent == "type":
            focus, owner, context_id = focus_snapshot(session, tab.get("id"), top_frame, worlds, sessions)
            arm(owner, focus.get("targetId"), focus.get("frameId"), context_id)
            result["focus"] = focus
        save_input_worlds(worlds)
        result["armed"] = armed
        remember_active(tab.get("id"))
        return result
    except Exception as ex:
        result["ok"] = False
        result["error"] = bounded_text(ex, 400)
        return result
    finally:
        for owned in sessions:
            owned.close()
        result["elapsedMs"] = int((time.time() - started) * 1000)


def typed_landed(before, after, selection, expected=None, expected_hash=None, expected_length=None, received=False):
    """Whether typed text is now in the field. Exact (inserted at the caret, replacing any
    selection), contained, or contained once the page's own formatting is stripped (card numbers,
    phone masks). A secret is compared by hash, so its value never leaves the container.
    received: the page itself counted input events while the text was typed."""
    before, after = before or "", after or ""
    start, end = (list(selection if isinstance(selection, list) else []) + [None, None])[:2]
    selected = isinstance(start, int) and isinstance(end, int) and 0 <= start < end <= len(before)
    # Text the field already held proves nothing: "1" typed into "10" and lost still leaves a "1".
    # Short of an exact result, the typed text must occur more often than before (or replace a
    # selection), so a lost keystroke is never reported as landed. Number and email inputs and
    # contenteditable report no selection, so a changed field that now holds just the typed text
    # counts as a replaced selection.
    # Typing a value again over itself changes nothing at all; there the page's own input count is the
    # proof, and only when the field holds exactly the typed text.
    retyped = received and after == before and not (isinstance(start, int) and isinstance(end, int))
    def added(old, new, needle):
        return bool(needle) and new != old and needle in new and (
            new.count(needle) > old.count(needle) or selected)
    if expected is not None:
        candidates = [before + expected]
        if isinstance(start, int) and isinstance(end, int) and 0 <= start <= end <= len(before):
            candidates.insert(0, before[:start] + expected + before[end:])
        exact = after in candidates or (retyped and bool(expected) and after == expected)
        contained = added(before, after, expected) or (after != before and after == expected)
        strip = lambda value: re.sub(r"[\s\-().]", "", value)
        reformatted = not (exact or contained) and (
            added(strip(before), strip(after), strip(expected))
            or (after != before and bool(strip(expected)) and strip(after) == strip(expected)))
        return {"landed": exact or contained or reformatted, "exact": exact, "reformatted": reformatted}
    length = int(expected_length or 0)
    if not expected_hash or length <= 0:
        return {"landed": False, "exact": False, "reformatted": False}
    def occurrences(value):
        return sum(1 for i in range(0, max(0, len(value) - length) + 1)
                   if hashlib.sha256(value[i:i + length].encode("utf-8")).hexdigest() == expected_hash)
    found = after != before and (occurrences(after) > occurrences(before) or (
        (selected or len(after) == length) and occurrences(after) > 0))
    # A selection replaced by the same text (a password typed again over itself) changes nothing, so
    # the exact result is checked in place, as it is for plain text.
    replaced = (isinstance(start, int) and isinstance(end, int) and 0 <= start <= end <= len(before)
                and len(after) == len(before) - (end - start) + length
                and after[:start] == before[:start] and after[start + length:] == before[end:]
                and hashlib.sha256(after[start:start + length].encode("utf-8")).hexdigest() == expected_hash)
    replaced = replaced or (retyped and len(after) == length
                            and hashlib.sha256(after.encode("utf-8")).hexdigest() == expected_hash)
    return {"landed": found or replaced,
            "exact": replaced or (found and len(after) == len(before) + length), "reformatted": False}


def do_receipt(payload):
    """Did the input armed by preflight reach the page? Reports per frame and in summary."""
    intent = str(payload.get("intent") or "click").strip().lower()
    nonce = str(payload.get("nonce") or "")
    worlds = load_input_worlds()
    result = {"ok": True, "intent": intent, "frames": []}
    try:
        targets = {item.get("id"): item for item in list_targets()}
    except Exception as ex:
        return {"ok": False, "error": bounded_text(ex, 300)}
    summary = {"received": False, "navigated": False, "moves": 0, "downs": 0, "clicks": 0, "keys": 0,
               "inputs": 0, "firstTarget": None, "lastMove": None, "nearestMoveDistance": None}
    for entry in (payload.get("armed") or [])[:6]:
        target_id, frame_id = entry.get("targetId"), entry.get("frameId")
        frame = {"targetId": target_id, "frameId": frame_id}
        target = targets.get(target_id)
        world = worlds.get((target_id or "") + "|" + (frame_id or ""))
        if not target or not target.get("webSocketDebuggerUrl") or not world:
            frame["gone"] = True
            summary["navigated"] = True
            result["frames"].append(frame)
            continue
        session = None
        try:
            session = Session(target["webSocketDebuggerUrl"], timeout=8)
            value = world_eval(session, world["ctx"], RECEIPT_JS, 6) or {}
        except Exception as ex:
            # "Cannot find context": the document was replaced, which is itself a reaction.
            frame["gone"] = True
            frame["error"] = bounded_text(ex, 200)
            summary["navigated"] = True
            result["frames"].append(frame)
            continue
        finally:
            if session is not None:
                session.close()
        if value.get("missing") or value.get("key") != world.get("key") or value.get("nonce") != nonce:
            frame["gone"] = True
            summary["navigated"] = True
            result["frames"].append(frame)
            continue
        focus = value.pop("focus", None)
        frame.update({key: value.get(key) for key in (
            "docChanged", "moves", "lastMove", "downs", "trustedDowns", "clicks", "firstDown",
            "firstClick", "keys", "inputs", "keyTarget")})
        summary["navigated"] = summary["navigated"] or bool(value.get("docChanged"))
        summary["moves"] += int(value.get("moves") or 0)
        summary["downs"] += int(value.get("downs") or 0)
        summary["clicks"] += int(value.get("clicks") or 0)
        summary["keys"] += int(value.get("keys") or 0)
        summary["inputs"] += int(value.get("inputs") or 0)
        if value.get("lastMove"):
            summary["lastMove"] = dict(value["lastMove"], frameId=frame_id)
            if isinstance(entry.get("x"), (int, float)) and isinstance(entry.get("y"), (int, float)):
                distance = int(round(math.hypot(float(value["lastMove"].get("x") or 0) - entry["x"],
                                                float(value["lastMove"].get("y") or 0) - entry["y"])))
                frame["lastMoveDistance"] = distance
                if summary["nearestMoveDistance"] is None or distance < summary["nearestMoveDistance"]:
                    summary["nearestMoveDistance"] = distance
        if not summary["firstTarget"]:
            first = value.get("firstClick") or value.get("firstDown")
            if first:
                summary["firstTarget"] = first.get("target")
        if int(value.get("trustedDowns") or 0) > 0 or int(value.get("clicks") or 0) > 0:
            summary["received"] = True
        if focus is not None and intent == "type":
            secret = bool(payload.get("secret"))
            verdict = typed_landed(focus.get("before"), focus.get("after"), focus.get("sel"),
                                   payload.get("expected") if not secret else None,
                                   payload.get("expectedHash"), payload.get("expectedLength"),
                                   received=int(value.get("inputs") or 0) > 0)
            typed = {"connected": focus.get("connected"), "stillFocused": focus.get("stillFocused"),
                     "beforeLength": len(focus.get("before") or ""), "afterLength": len(focus.get("after") or "")}
            typed.update(verdict)
            if not secret and not payload.get("password"):
                typed["after"] = bounded_text(focus.get("after") or "", 200)
            result["typed"] = typed
        result["frames"].append(frame)
    result["summary"] = summary
    return result


# ── computer_cdp: the DevTools protocol as a first-class tool ────────────────────────────────
# Agents kept rebuilding a websocket client against 127.0.0.1:9222 from the terminal every session
# because nothing exposed the protocol directly — and it was what cleared every dead end the
# structured tools could not. This is that escape hatch, bounded and with the persistent sign-ins
# protected: mass cookie/storage wipes and browser shutdown are refused, and cookie values are
# redacted from every result.

CDP_ACTIONS = ("evaluate", "send", "click", "type", "key", "set_files", "dialog", "targets", "screenshot")
CDP_METHOD = re.compile(r"^[A-Z][A-Za-z]+\.[a-z][A-Za-z]+$")
CDP_REFUSED = {
    "Browser.close": "it would shut the browser down",
    "Browser.crash": "it would crash the browser",
    "Browser.crashGpuProcess": "it would crash the GPU process",
    "Network.clearBrowserCookies": "it would sign the persistent profile out of every site",
    "Storage.clearCookies": "it would sign the persistent profile out of every site",
    "Storage.clearDataForOrigin": "it would wipe a site's sign-in and storage",
    "Storage.clearDataForStorageKey": "it would wipe a site's sign-in and storage",
}


def names_local_file(value):
    """Whether a command's url parameter, at any depth, is a file: address (view-source: and spacing included)."""
    if isinstance(value, dict):
        return any(is_file_url(item) if key.lower() == "url" else names_local_file(item) for key, item in value.items())
    return isinstance(value, list) and any(names_local_file(item) for item in value)


def is_file_url(value):
    if not isinstance(value, str):
        return False
    # Browsers drop leading control characters and any tab or newline inside a URL.
    address = re.sub(r"[\t\r\n]", "", value).lstrip("".join(map(chr, range(33)))).lower()
    return re.match(r"(view-source:\s*)*file:", address) is not None


COOKIE_METHODS = ("Network.getCookies", "Network.getAllCookies", "Storage.getCookies")


def redact_cookies(value):
    if isinstance(value, dict):
        cleaned = {}
        for key, item in value.items():
            if key == "value" and isinstance(item, str) and "name" in value and "domain" in value:
                cleaned[key] = "<redacted:%d chars>" % len(item)
            else:
                cleaned[key] = redact_cookies(item)
        return cleaned
    if isinstance(value, list):
        return [redact_cookies(item) for item in value]
    return value


def bounded_json(value, limit=20000):
    text = json.dumps(value, ensure_ascii=False)
    if len(text) <= limit:
        return value
    return {"truncated": True, "length": len(text), "preview": text[:limit]}


def cdp_session_for(payload, tabs):
    """(session, tab, index): the active tab by default, a named target, or the browser itself."""
    target = str(payload.get("target") or "page").strip()
    if target == "browser":
        version = http_json("/json/version")
        url = version.get("webSocketDebuggerUrl")
        if not url:
            raise RuntimeError("The browser target exposes no debugger endpoint.")
        return Session(url, timeout=15), None, None
    if target not in ("", "page"):
        for item in list_targets():
            if item.get("id") == target or (target.startswith("frame:") and item.get("type") == "iframe"
                                            and target[6:].lower() in (item.get("url") or "").lower()):
                if not item.get("webSocketDebuggerUrl"):
                    raise RuntimeError("That target exposes no debugger endpoint.")
                return Session(item["webSocketDebuggerUrl"], timeout=15), item, None
        raise RuntimeError("No target matches '%s'; call action=targets for the list." % bounded_text(target, 120))
    if not tabs:
        raise RuntimeError("No inspectable browser tab is open.")
    index = resolve_index(tabs, payload.get("tabIndex"))
    return session_for(tabs[index]), tabs[index], index


def cdp_click_point(session, payload, tab):
    """Viewport point for a cdp click: explicit viewport x/y, desktop screenX/screenY, or a
    structured locator (css/ref/name/...) resolved through every frame."""
    if isinstance(payload.get("x"), (int, float)) and isinstance(payload.get("y"), (int, float)):
        return float(payload["x"]), float(payload["y"]), None
    if isinstance(payload.get("screenX"), (int, float)) and isinstance(payload.get("screenY"), (int, float)):
        vx, vy, region = screen_to_viewport(window_metrics(session), float(payload["screenX"]), float(payload["screenY"]))
        if region != "page":
            raise RuntimeError("Screen point (%d,%d) is not inside the page viewport (it is on %s)."
                               % (payload["screenX"], payload["screenY"], region))
        return vx, vy, None
    locator = dict(payload)
    if locator.get("selector") and not locator.get("css"):
        locator["css"] = locator["selector"]
    worlds = []
    try:
        worlds, _ = isolated_worlds(session, tab)
        decoded = decode_ref(locator["ref"]) if locator.get("ref") else None
        world, item, error = select_control(tab, worlds, locator, decoded)
        if error:
            raise RuntimeError((error.get("error") or {}).get("message") or "target not found")
        geometry = selected_geometry(session, world)
        if not geometry:
            raise RuntimeError("The matched control has no on-screen geometry.")
        return float(geometry["viewport"]["x"]), float(geometry["viewport"]["y"]), item
    finally:
        close_owned_worlds(worlds)


def dispatch_click(session, vx, vy, button="left", clicks=1):
    method = INPUT_ACTION + "dispatchMouseEvent"
    session.call(method, {"type": "mouseMoved", "x": vx, "y": vy}, timeout=10)
    session.call(method, {"type": "mousePressed", "x": vx, "y": vy, "button": button, "clickCount": clicks}, timeout=10)
    session.call(method, {"type": "mouseReleased", "x": vx, "y": vy, "button": button, "clickCount": clicks}, timeout=10)


def describe_point(session, tab, vx, vy):
    try:
        worlds = load_input_worlds()
        sessions = []
        try:
            hit = hit_test_point(session, tab.get("id"), vx, vy, worlds, sessions)
            save_input_worlds(worlds)
            described = hit["describe"] or {}
            return {"element": described.get("hit"), "actionable": described.get("actionable"),
                    "frameUrl": safe_url(described.get("frameUrl") or ""),
                    "challenge": challenge_provider(described.get("frameUrl"))}
        finally:
            for owned in sessions:
                if owned is not session:
                    owned.close()
    except Exception as ex:
        return {"error": bounded_text(ex, 200)}


def recorded_focus(payload):
    """The element preflight recorded as focused, for re-entering typing that never arrived."""
    focus = payload.get("recordedFocus") or {}
    target_id, frame_id = focus.get("targetId"), focus.get("frameId")
    world = load_input_worlds().get((target_id or "") + "|" + (frame_id or ""))
    target = next((item for item in list_targets() if item.get("id") == target_id), None)
    if not world or not target or not target.get("webSocketDebuggerUrl"):
        return None, None, None
    return Session(target["webSocketDebuggerUrl"], timeout=10), world, target


def cdp_dialog(payload, tabs):
    accept = payload.get("accept") is not False
    prompt_text = payload.get("promptText")
    index = resolve_index(tabs, payload.get("tabIndex"))
    session = session_for(tabs[index])
    try:
        try:
            params = {"accept": accept}
            if isinstance(prompt_text, str):
                params["promptText"] = prompt_text
            session.call("Page.handleJavaScriptDialog", params, timeout=5)
            return {"ok": True, "handled": "cdp", "accepted": accept, "responsive": page_responsive(session)}
        except Exception:
            pass
        if page_responsive(session):
            return error_result("no-dialog", "No JavaScript dialog is blocking this tab; the page answers scripts normally.")
        # The dialog opened before this session attached, so only real keyboard input can answer it.
        windows = desktop_windows()
        browser = windows.get("browser")
        if browser:
            run_x11(["xdotool", "windowactivate", "--sync", str(browser["id"])], timeout=3)
        if isinstance(prompt_text, str) and prompt_text and accept:
            run_x11(["xdotool", "type", "--delay", "40", "--", prompt_text], timeout=10)
        run_x11(["xdotool", "key", "--clearmodifiers", "Return" if accept else "Escape"], timeout=3)
        time.sleep(0.4)
        responsive = page_responsive(session, timeout=2.5)
        if not responsive:
            return error_result("dialog-still-open",
                                "Pressed %s but the page still does not answer. Take a screenshot: the blocker may "
                                "be a frozen page rather than a dialog." % ("Enter" if accept else "Escape"))
        return {"ok": True, "handled": "keyboard", "accepted": accept, "responsive": True}
    finally:
        session.close()


def do_cdp(payload):
    action = str(payload.get("action") or "").strip().lower()
    if action not in CDP_ACTIONS:
        return error_result("invalid-action", "action must be one of: " + ", ".join(CDP_ACTIONS) + ".")
    if action == "targets":
        tabs = list_tabs()
        active = fast_active_index(tabs) if tabs else -1
        return {"ok": True, "action": action, "activeTabIndex": active, "targets": [
            {"id": item.get("id"), "type": item.get("type"), "title": bounded_text(item.get("title") or "", 160),
             "url": safe_url(item.get("url") or ""), "parentId": item.get("parentId")}
            for item in list_targets()[:60]]}
    if action == "set_files":
        upload_payload = dict(payload)
        upload_payload["paths"] = payload.get("paths") or ([payload["path"]] if payload.get("path") else [])
        if payload.get("selector") and not payload.get("trigger"):
            upload_payload["css"] = payload.get("selector")
        result = do_upload(upload_payload)
        result.setdefault("ok", True)
        result["action"] = action
        return result
    tabs = list_tabs()
    if action == "dialog":
        if not tabs:
            return error_result("no-tab", "No inspectable browser tab is open.")
        result = cdp_dialog(payload, tabs)
        result["action"] = action
        return result
    if action == "send":
        method = str(payload.get("method") or "").strip()
        if not CDP_METHOD.match(method):
            return error_result("invalid-method", "method must look like Domain.command, e.g. Page.navigate.")
        if method in CDP_REFUSED:
            return error_result("refused", "%s is refused: %s, and this browser's sign-ins are a persistent asset."
                                % (method, CDP_REFUSED[method]))
        if names_local_file(payload.get("params")):
            return error_result("refused", "send does not take file: addresses. Read the file with computer_terminal, or "
                                "to see it in the browser run 'python3 -m http.server 8000 --bind 127.0.0.1' in its "
                                "folder and open http://127.0.0.1:8000/.")
    session = tab = None
    owned = []
    try:
        if action == "type" and payload.get("recordedFocus"):
            session, world, target = recorded_focus(payload)
            if session is None:
                return error_result("focus-gone", "The field recorded before typing no longer exists.")
            owned.append(session)
            text = payload.get("text") if isinstance(payload.get("text"), str) else ""
            selection = world_eval(session, world["ctx"], r"""
              (() => { const s = globalThis.__kliveInput, el = s && s.focus;
                if (!el || !el.isConnected) return {missing: true};
                el.focus({preventScroll: true});
                const [start, end] = s.sel || [null, null];
                try { if (typeof start === 'number' && typeof el.setSelectionRange === 'function') el.setSelectionRange(start, end); } catch (_) {}
                return {focused: document.activeElement === el || (el.getRootNode && el.getRootNode().activeElement === el)}; })()""", 5) or {}
            if selection.get("missing"):
                return error_result("focus-gone", "The field recorded before typing is no longer in the page.")
            tab = next((item for item in tabs if item.get("id") == payload.get("tabId")), None) or (tabs[0] if tabs else None)
            input_session = session_for(tab) if tab and target.get("type") == "iframe" else session
            if input_session is not session:
                owned.append(input_session)
            input_session.call(INPUT_ACTION + "insertText", {"text": text}, timeout=30)
            time.sleep(0.08)
            value = world_eval(session, world["ctx"], RECEIPT_JS, 6) or {}
            focus = value.get("focus") or {}
            verdict = typed_landed(focus.get("before"), focus.get("after"), focus.get("sel"),
                                   None if payload.get("secret") else text,
                                   payload.get("expectedHash"), payload.get("expectedLength"),
                                   received=int(value.get("inputs") or 0) > 0)
            result = {"ok": bool(verdict["landed"]), "action": action, "mechanism": "insert-text",
                      "typed": dict(verdict, afterLength=len(focus.get("after") or ""))}
            if not verdict["landed"]:
                result["error"] = {"code": "not-applied", "message": "Re-entered the text through CDP but the field still does not hold it: the page rejects or rewrites this input."}
            return result

        session, tab, index = cdp_session_for(payload, tabs)
        owned.append(session)
        session.send("Inspector.enable")
        if action == "evaluate":
            expression = payload.get("expression") if isinstance(payload.get("expression"), str) else ""
            if not expression.strip():
                return error_result("missing-expression", "evaluate requires 'expression'.")
            if len(expression) > 16000:
                return error_result("expression-too-large", "expression is limited to 16,000 characters.")
            timeout = max(1, min(60, int(math.ceil(int(payload.get("timeoutMs") or 15000) / 1000.0))))
            # replMode is the DevTools console's own evaluation mode: top-level await works and
            # re-running a snippet that declares a const does not throw. In this mode awaitPromise only
            # covers that await: a promise the expression returns comes back as it is, and by value it
            # reads as {}. So the result is taken as a handle, and awaited and copied in a second step.
            wait_for_it = payload.get("awaitPromise") is not False
            params = {"expression": expression, "returnByValue": False, "replMode": True,
                      "awaitPromise": wait_for_it, "userGesture": True}
            frame = str(payload.get("frameId") or "").strip()
            if payload.get("world") == "isolated" or frame:
                frame = frame or top_frame_id(session)
                if payload.get("world") == "isolated":
                    params["contextId"] = session.call("Page.createIsolatedWorld", {
                        "frameId": frame, "worldName": "klive-cdp"}, timeout=6).get("executionContextId")
                else:
                    session.call("Runtime.enable", timeout=6)
                    context = next((event["params"]["context"]["id"] for event in session.events
                                    if event.get("method") == "Runtime.executionContextCreated"
                                    and ((event["params"]["context"].get("auxData") or {}).get("frameId") == frame)
                                    and (event["params"]["context"].get("auxData") or {}).get("isDefault")), None)
                    if context is None:
                        return error_result("frame-not-found", "No page context for frame %s; call action=targets." % frame)
                    params["contextId"] = context
            deadline = time.time() + timeout
            try:
                outcome = session.call("Runtime.evaluate", params, timeout=timeout)
                handle = outcome.get("result") or {}
                if handle.get("objectId") and not outcome.get("exceptionDetails") \
                        and handle.get("type") != "function" and handle.get("subtype") != "node" \
                        and (wait_for_it or handle.get("subtype") != "promise"):
                    outcome = session.call("Runtime.callFunctionOn", {
                        "objectId": handle["objectId"], "functionDeclaration": "function(){return this;}",
                        "returnByValue": True, "awaitPromise": wait_for_it, "userGesture": True,
                    }, timeout=max(1, deadline - time.time()))
            except PageCrashed:
                raise
            except Exception as ex:
                if time.time() < deadline - 0.5 and "timed out" not in str(ex).lower():
                    raise
                return error_result("script-timeout", "The expression did not finish within %d ms: a promise it waits "
                                    "for is still pending, or the page is busy. Raise timeoutMs if it needs longer."
                                    % (timeout * 1000))
            if outcome.get("exceptionDetails"):
                details = outcome["exceptionDetails"]
                thrown = details.get("exception") or {}
                return error_result("script-error", bounded_text(
                    thrown.get("description") or (thrown.get("value") if isinstance(thrown.get("value"), str) else "")
                    or details.get("text") or "evaluation failed", 1500))
            remote = outcome.get("result") or {}
            value = remote.get("value") if "value" in remote else (
                remote.get("unserializableValue") or remote.get("description") or remote.get("type"))
            return {"ok": True, "action": action, "type": remote.get("type"), "value": bounded_json(value)}
        if action == "send":
            params = payload.get("params") if isinstance(payload.get("params"), dict) else {}
            timeout = max(1, min(120, int(math.ceil(int(payload.get("timeoutMs") or 15000) / 1000.0))))
            raw = session.call(method, params, timeout=timeout)
            if method in COOKIE_METHODS:
                raw = redact_cookies(raw)
            result = {"ok": True, "action": action, "method": method, "result": bounded_json(raw)}
            wait_for = str(payload.get("waitEvent") or "").strip()
            if wait_for:
                wait_ms = max(0, min(60000, int(payload.get("waitMs") or 5000)))
                event = session.wait_event(lambda e: e.get("method") == wait_for, wait_ms / 1000.0)
                result["event"] = bounded_json(event.get("params") if event else None, 8000)
                result["eventSeen"] = bool(event)
            return result
        if action == "screenshot":
            shot = session.call("Page.captureScreenshot", {"format": "jpeg", "quality": 70}, timeout=20)
            metrics = window_metrics(session)
            return {"ok": True, "action": action, "jpegBase64": shot.get("data") or "",
                    "width": int(metrics["innerWidth"]), "height": int(metrics["innerHeight"])}
        if not page_responsive(session):
            return error_result("page-blocked", "The page stopped answering scripts — most likely a JavaScript "
                                "dialog is open. Use action=dialog with accept true/false first.")
        if action == "click":
            vx, vy, item = cdp_click_point(session, payload, tab)
            button = str(payload.get("button") or "left").lower()
            button = button if button in ("left", "middle", "right") else "left"
            clicks = max(1, min(2, int(payload.get("clicks") or 1)))
            described = describe_point(session, tab, vx, vy)
            if payload.get("refuseChallenges") and described.get("challenge"):
                return error_result("human-gate", "That point is inside a %s human-verification frame whose one "
                                    "automated attempt is already used." % described["challenge"], hit=described)
            dispatch_click(session, vx, vy, button, clicks)
            remember_active(tab.get("id") if tab else "")
            return {"ok": True, "action": action, "viewport": {"x": int(round(vx)), "y": int(round(vy))},
                    "hit": described, "control": item, "url": safe_url((tab or {}).get("url") or "")}
        if action == "key":
            chord = str(payload.get("key") or "")
            dispatch_key(session, chord, max(1, min(50, int(payload.get("repeats") or 1))))
            return {"ok": True, "action": action, "key": bounded_text(chord, 40)}
        if action == "type":
            text = payload.get("text") if isinstance(payload.get("text"), str) else ""
            if not text:
                return error_result("missing-text", "type requires 'text'.")
            if payload.get("selector") or payload.get("ref") or payload.get("name") or payload.get("label"):
                worlds = []
                try:
                    worlds, _ = isolated_worlds(session, tab)
                    decoded = decode_ref(payload["ref"]) if payload.get("ref") else None
                    # Here text is what to type, never what to look for.
                    locator = {key: item for key, item in payload.items() if key != "text"}
                    if payload.get("selector"):
                        locator["css"] = payload["selector"]
                    world, item, error = select_control(tab, worlds, locator, decoded)
                    if error:
                        return error
                    data = type_and_verify(session, world, text, payload)
                    data["ok"] = not data.get("error")
                    data["action"] = action
                    return data
                finally:
                    close_owned_worlds(worlds)
            session.call(INPUT_ACTION + "insertText", {"text": text}, timeout=30)
            return {"ok": True, "action": action, "mechanism": "insert-text", "length": len(text)}
        return error_result("invalid-action", "Unsupported action.")
    except Exception as ex:
        return error_result("page-crashed" if isinstance(ex, PageCrashed) else action + "-failed", bounded_text(ex, 1200))
    finally:
        if action == "type" and session is not None and tab:
            mark_edited(session, tab)
        for item in owned:
            item.close()


# ── uploads by chooser interception ──────────────────────────────────────────────────────────
# A site whose upload button builds an <input type=file> on the fly and clicks it without ever
# adding it to the page offers nothing for DOM.setFileInputFiles to find, and leaves a native GTK
# dialog as the only route — the Tumblr-avatar dead end. With interception on, the browser hands
# the request to us instead of opening the dialog, detached input and all.

def intercept_upload(tabs, index, paths, payload):
    tab = tabs[index]
    session = session_for(tab)
    sessions = [session]
    try:
        if not page_responsive(session):
            return error_result("page-blocked", "The page is not answering scripts (a JavaScript dialog is "
                                "probably open). Clear it before uploading.")
        session.call("Page.enable", timeout=8)
        session.call("Page.setInterceptFileChooserDialog", {"enabled": True}, timeout=8)
        # An input inside an out-of-process frame raises its chooser on that frame's own target.
        for target in list_targets()[:24]:
            if target.get("type") == "iframe" and target.get("webSocketDebuggerUrl"):
                try:
                    child = Session(target["webSocketDebuggerUrl"], timeout=8)
                    sessions.append(child)
                    child.call("Page.enable", timeout=5)
                    child.call("Page.setInterceptFileChooserDialog", {"enabled": True}, timeout=5)
                except Exception:
                    pass
        trigger = payload.get("trigger") if isinstance(payload.get("trigger"), dict) else {}
        point = dict(trigger)
        vx, vy, item = cdp_click_point(session, point, tab)
        # A file chooser opens only from a user gesture; CDP input is trusted, a script click is not.
        dispatch_click(session, vx, vy)
        event, owner = None, None
        deadline = time.time() + max(1.0, min(15.0, float(payload.get("chooserWaitSeconds") or 6)))
        while time.time() < deadline and event is None:
            for candidate in sessions:
                found = candidate.wait_event(lambda e: e.get("method") == "Page.fileChooserOpened", 0.15)
                if found:
                    event, owner = found, candidate
                    break
        if not event:
            return error_result(
                "no-file-chooser",
                "Clicked the trigger but the page did not ask for a file. It may have opened a menu first "
                "(inspect the page and pass that menu item as the trigger), or it accepts drag-and-drop only.",
                clicked={"viewport": {"x": int(round(vx)), "y": int(round(vy))}, "control": item})
        params = event.get("params") or {}
        mode = params.get("mode") or "selectSingle"
        note = None
        if len(paths) > 1 and mode == "selectSingle":
            paths, note = paths[:1], "The page asked for a single file, so only the first path was attached."
        owner.call("DOM.setFileInputFiles", {"files": paths, "backendNodeId": params.get("backendNodeId")}, timeout=90)
        state = {}
        try:
            remote = owner.call("DOM.resolveNode", {"backendNodeId": params.get("backendNodeId")}, timeout=8)
            state = (owner.call("Runtime.callFunctionOn", {
                "objectId": (remote.get("object") or {}).get("objectId"), "returnByValue": True,
                "functionDeclaration": "function(){return {count:this.files?this.files.length:0,"
                                       "names:this.files?Array.prototype.map.call(this.files,function(f){return f.name;}):[],"
                                       "connected:this.isConnected};}"}, timeout=8).get("result") or {}).get("value") or {}
        except Exception:
            pass
        result = {"attached": int(state.get("count") or 0), "files": state.get("names") or [],
                  "via": "chooser-interception", "chooserMode": mode,
                  "detachedInput": state.get("connected") is False, "tabIndex": index,
                  "url": safe_url(tab.get("url") or ""), "title": bounded_text(tab.get("title") or "", 200)}
        if note:
            result["note"] = note
        mark_edited(session, tab)
        return result
    finally:
        for owned in sessions:
            try:
                owned.call("Page.setInterceptFileChooserDialog", {"enabled": False}, timeout=3)
            except Exception:
                pass
            owned.close()


# ── entry point ──────────────────────────────────────────────────────────────────────────────
def main():
    mode = (sys.argv[1] if len(sys.argv) > 1 else "dom").lower()
    if mode in ACTION_MODES:
        action_payload = decode_payload(sys.argv[2]) if len(sys.argv) > 2 else {}
        action = {
            "navigate": do_navigate, "closetabs": do_closetabs, "upload": do_upload,
            "dialog": do_dialog, "control": do_control, "action": do_control,
            "preflight": do_preflight, "receipt": do_receipt, "cdp": do_cdp,
        }[mode]
        action_output = action(action_payload)
        print(json.dumps(action_output, indent=2, ensure_ascii=False))
        # Existing action helpers signal operational failures by throwing/non-zero exit. Structured
        # action returns an error envelope so callers and humans get a useful reason; mirror the old
        # process contract as well so ContainerToolAdapter does not report {"ok":false} as success.
        # preflight/receipt always exit 0: an inconclusive probe must never block the input itself.
        if mode in ("control", "action", "cdp") and isinstance(action_output, dict) \
                and action_output.get("ok") is False:
            raise SystemExit(2)
        raise SystemExit(0)

    limit = max(1, min(200, int(sys.argv[2]) if len(sys.argv) > 2 else 80))
    # -1 (or omitted) means "the tab the human would be looking at". Defaulting to index 0 made every
    # inspection after a few navigations report a stale page while the agent acted on the live one.
    tab_index = max(-1, min(200, int(sys.argv[3]) if len(sys.argv) > 3 else -1))
    query = {}
    if mode == "locate":
        if len(sys.argv) < 5:
            raise RuntimeError("locate mode requires a base64url JSON query")
        query = decode_payload(sys.argv[4])
    tabs = list_tabs()
    if mode == "tabs":
        active = active_index(tabs) if tabs else 0
        print(json.dumps([{"index": i, "id": t.get("id"), "title": t.get("title"), "url": t.get("url"),
                           "active": i == active, "blank": is_blank(t.get("url"))}
                          for i, t in enumerate(tabs[:limit])], indent=2))
        raise SystemExit(0)
    if not tabs:
        raise RuntimeError("No inspectable browser tab is open.")

    tab_index = resolve_index(tabs, tab_index)
    tab = tabs[tab_index]
    ws_url = tab["webSocketDebuggerUrl"]
    if mode != "controls" and has_crashed(tab):
        print(json.dumps({"title": tab.get("title"), "url": tab.get("url"), "pageCondition": CRASHED_MESSAGE,
                          "tabIndex": tab_index, "tabCount": len(tabs)}, indent=2, ensure_ascii=False))
        raise SystemExit(0)
    if mode == "controls":
        output = inspect_controls(tab, tab_index, tabs, limit)
    elif mode == "accessibility":
        result = cdp(ws_url, "Accessibility.getFullAXTree")
        nodes = []
        for node in result.get("nodes", [])[:limit]:
            nodes.append({
                "role": (node.get("role") or {}).get("value"),
                "name": (node.get("name") or {}).get("value"),
                "description": (node.get("description") or {}).get("value"),
                "ignored": node.get("ignored", False),
            })
        output = {"title": tab.get("title"), "url": tab.get("url"), "nodes": nodes}
    elif mode == "locate":
        expression = r"""
        (() => {
          const query = %s;
          const norm = value => String(value || '').replace(/\s+/g, ' ').trim().toLowerCase();
          const roleOf = x => {
            const explicit = x.getAttribute('role');
            if (explicit) return explicit.toLowerCase();
            const tag = x.tagName.toLowerCase();
            const type = (x.getAttribute('type') || '').toLowerCase();
            if (tag === 'button' || (tag === 'input' && ['button','submit','reset','image'].includes(type))) return 'button';
            if (tag === 'a' && x.hasAttribute('href')) return 'link';
            if (tag === 'select') return 'combobox';
            if (tag === 'textarea' || (tag === 'input' && !['checkbox','radio','range','file','color','hidden'].includes(type))) return 'textbox';
            if (tag === 'input' && type === 'checkbox') return 'checkbox';
            if (tag === 'input' && type === 'radio') return 'radio';
            return '';
          };
          const nameOf = x => {
            const labelledBy = (x.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean)
              .map(id => document.getElementById(id)?.innerText || '').join(' ');
            const labels = x.labels ? [...x.labels].map(label => label.innerText || '').join(' ') : '';
            const type = (x.getAttribute('type') || '').toLowerCase();
            const safeButtonValue = ['button','submit','reset'].includes(type) ? x.getAttribute('value') : '';
            return (x.getAttribute('aria-label') || labelledBy || labels || x.innerText ||
              x.getAttribute('placeholder') || x.getAttribute('title') || safeButtonValue || x.getAttribute('name') || '').trim();
          };
          const controls = [...document.querySelectorAll('button,input,select,textarea,a[href],[role],[contenteditable="true"]')]
            .map((x, index) => {
              const rect = x.getBoundingClientRect();
              const style = getComputedStyle(x);
              const visible = rect.width > 2 && rect.height > 2 && style.display !== 'none' && style.visibility !== 'hidden' && Number(style.opacity || 1) > 0;
              const cx = rect.left + rect.width / 2;
              const cy = rect.top + rect.height / 2;
              const hit = visible ? document.elementFromPoint(cx, cy) : null;
              const intercepted = !!hit && hit !== x && !x.contains(hit);
              const borderX = Math.max(0, (window.outerWidth - window.innerWidth) / 2);
              const browserTop = Math.max(0, window.outerHeight - window.innerHeight - borderX);
              return {element:x, index, name:nameOf(x), role:roleOf(x), tag:x.tagName.toLowerCase(), visible,
                disabled:!!x.disabled || x.getAttribute('aria-disabled') === 'true', intercepted,
                interceptedBy:intercepted ? {name:nameOf(hit), role:roleOf(hit), tag:hit.tagName.toLowerCase()} : null,
                x:Math.round(window.screenX + borderX + cx), y:Math.round(window.screenY + browserTop + cy),
                bounds:{x:Math.round(rect.left),y:Math.round(rect.top),width:Math.round(rect.width),height:Math.round(rect.height)}};
            }).filter(item => item.visible);
          const wantedName = norm(query.name || query.text);
          const wantedRole = norm(query.role);
          const wantedTag = norm(query.tag);
          const exact = query.exact === true;
          const matched = controls.filter(item => {
            const itemName = norm(item.name);
            return (!wantedName || (exact ? itemName === wantedName : itemName.includes(wantedName))) &&
              (!wantedRole || norm(item.role) === wantedRole) && (!wantedTag || norm(item.tag) === wantedTag);
          });
          const occurrence = Math.max(0, Number(query.occurrence || 0));
          const selected = matched[occurrence];
          const clean = item => item ? {index:item.index,name:item.name,role:item.role,tag:item.tag,
            disabled:item.disabled,intercepted:item.intercepted,interceptedBy:item.interceptedBy,
            x:item.x,y:item.y,bounds:item.bounds} : null;
          return {title:document.title,url:location.href,match:clean(selected),matchCount:matched.length,
            candidates:controls.slice(0,20).map(clean)};
        })()
        """ % json.dumps(query, ensure_ascii=False)
        result = cdp(ws_url, "Runtime.evaluate", {"expression": expression, "returnByValue": True, "awaitPromise": True})
        if result.get("exceptionDetails"):
            details = result["exceptionDetails"]
            raise RuntimeError(details.get("text") or ((details.get("exception") or {}).get("description")) or "Runtime.evaluate failed")
        output = ((result.get("result") or {}).get("value"))
    else:
        expression = """
        (() => {
          const maxItems = %d;
          if (%s) {
            return {title: document.title, url: location.href,
              resources: performance.getEntriesByType('resource').slice(-maxItems).map(x => ({name:x.name, initiatorType:x.initiatorType, duration:Math.round(x.duration), transferSize:x.transferSize}))};
          }
          return {title: document.title, url: location.href,
            text: (document.body?.innerText || '').slice(0, 16000),
            links: [...document.querySelectorAll('a[href]')].slice(0,maxItems).map(x => ({text:(x.innerText||x.getAttribute('aria-label')||'').trim().slice(0,200), href:x.href})),
            forms: [...document.forms].slice(0,maxItems).map(f => ({action:f.action, method:f.method, fields:[...f.elements].slice(0,40).map(x => ({name:x.name, type:x.type, ariaLabel:x.getAttribute('aria-label'), required:x.required}))})),
            fileInputs: [...document.querySelectorAll('input[type=file]')].map(x => ({name:x.name||x.id||'', accept:x.accept||'', multiple:!!x.multiple, attached:x.files?x.files.length:0})),
            controls: [...document.querySelectorAll('button,input,select,textarea,[role],[contenteditable="true"]')].slice(0,maxItems).map(x => ({
              tag:x.tagName,
              role:x.getAttribute('role')||undefined,
              type:x.type||undefined,
              text:(x.innerText||x.getAttribute('aria-label')||x.getAttribute('placeholder')||'').trim().slice(0,200),
              name:x.getAttribute('name')||undefined,
              ariaLabel:x.getAttribute('aria-label')||undefined,
              expanded:x.getAttribute('aria-expanded')||undefined,
              selected:x.getAttribute('aria-selected')||undefined,
              checked:typeof x.checked==='boolean'?x.checked:undefined,
              required:!!x.required,
              disabled:!!x.disabled,
              bounds:(() => { const r=x.getBoundingClientRect(); return {x:Math.round(r.x),y:Math.round(r.y),width:Math.round(r.width),height:Math.round(r.height)}; })()
            }))};
        })()
        """ % (limit, "true" if mode == "network" else "false")
        result = cdp(ws_url, "Runtime.evaluate", {"expression": expression, "returnByValue": True, "awaitPromise": True})
        if result.get("exceptionDetails"):
            details = result["exceptionDetails"]
            raise RuntimeError(details.get("text") or ((details.get("exception") or {}).get("description")) or "Runtime.evaluate failed")
        output = ((result.get("result") or {}).get("value"))
        if output is None:
            raise RuntimeError("Runtime.evaluate returned no inspectable value for the selected visible tab.")

    # Detect human-verification gates on every inspectable mode, before an agent burns retries trying
    # controls that automation cannot complete. DOM selectors catch reCAPTCHA/hCaptcha/Turnstile;
    # bounded visible-text signals cover provider-hosted interstitials.
    if isinstance(output, dict):
        challenge_expression = r"""
        (() => {
          const signals = [];
          const visible = x => {
            const r = x.getBoundingClientRect(); const s = getComputedStyle(x);
            return r.width > 2 && r.height > 2 && s.display !== 'none' && s.visibility !== 'hidden';
          };
          const selectors = ['.g-recaptcha','.h-captcha','[data-sitekey]','[name="cf-turnstile-response"]',
            'iframe[src*="recaptcha"]','iframe[src*="hcaptcha"]','iframe[src*="challenges.cloudflare.com"]'];
          for (const selector of selectors) {
            if ([...document.querySelectorAll(selector)].some(visible)) signals.push('visible selector: ' + selector);
          }
          const text = (document.body?.innerText || '').slice(0, 6000).toLowerCase();
          for (const marker of ['verify you are human','complete the security check','checking your browser',
            'security verification','captcha']) {
            if (text.includes(marker)) signals.push('visible text: ' + marker);
          }
          return {detected: signals.length > 0, signals: [...new Set(signals)].slice(0,8)};
        })()
        """
        try:
            challenge_result = cdp(ws_url, "Runtime.evaluate", {
                "expression": challenge_expression, "returnByValue": True, "awaitPromise": True
            })
            output["humanChallenge"] = ((challenge_result.get("result") or {}).get("value")) or {
                "detected": False, "signals": []}
        except Exception as challenge_error:
            # A JavaScript/native modal can make Runtime.evaluate unavailable. Keep the primary
            # inspection result and report that the optional challenge probe was inconclusive.
            output["humanChallenge"] = {
                "detected": False, "signals": [],
                "inspectionError": bounded_text(challenge_error, 300),
            }
        # A modal GTK chooser blocks the page but is invisible to the DOM. Reporting it here is what
        # stops an agent looping on a control that cannot receive input until the dialog is dealt with.
        output["nativeDialog"] = detect_native_dialog()
        if mode == "dom" and not str(output.get("text") or "").strip() and not output.get("controls"):
            session = session_for(tab)
            try:
                condition = read_page_state(session, tab, tab_index, tabs).get("pageCondition")
            finally:
                session.close()
            if condition:
                output["pageCondition"] = condition
        output["tabIndex"] = tab_index
        output["tabCount"] = len(tabs)
    print(json.dumps(output, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
