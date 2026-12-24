"""Tests for the in-container browser helpers that need no browser and no X display.

    python -I Omnipotent.Tests/AuditFixes/P060-Demiurge/browser_helpers_test.py
"""
import hashlib
import importlib.util
import io
import json
import os
import sys
import tempfile
import textwrap
import types
import unittest
import unittest.mock

sys.dont_write_bytecode = True
HERE = os.path.dirname(os.path.abspath(__file__))
CONTAINERS = os.path.normpath(os.path.join(HERE, "..", "..", "..", "Omnipotent", "Services", "Demiurge", "Containers"))


def load(name, filename):
    sys.modules.setdefault("websocket", types.ModuleType("websocket"))
    spec = importlib.util.spec_from_file_location(name, os.path.join(CONTAINERS, filename))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


inspect = load("browser_inspect", "browser-inspect.py")
service = load("browser_service", "browser-service.py")


class CdpSend(unittest.TestCase):
    def send(self, method, params):
        with unittest.mock.patch.object(inspect, "list_tabs", lambda: []):
            return inspect.do_cdp({"action": "send", "method": method, "params": params})

    def test_file_addresses_are_refused(self):
        for method, params in (("Page.navigate", {"url": "file:///etc/passwd"}), ("Page.navigate", {"url": " \tFI\nLE:///x"}),
                               ("Target.createTarget", {"url": "view-source:file:///etc/passwd"})):
            result = self.send(method, params)
            self.assertIn("file: addresses", json.dumps(result))
            self.assertIn("http.server", json.dumps(result))

    def test_other_text_and_addresses_are_not(self):
        for method, params in (("Page.navigate", {"url": "https://example.com/?u=file:///x"}),
                               ("Input.insertText", {"text": "file: the report"}), ("Page.reload", None)):
            self.assertNotIn("file: addresses", json.dumps(self.send(method, params)))


class PreflightTab(unittest.TestCase):
    def looked_at(self, **payload):
        """The tab the preflight picks while a sign-in popup is in front of the page that opened it, which is the
        remembered one and still visible in its own window."""
        tabs = [{"id": "popup"}, {"id": "opener"}, {"id": "behind"}]

        class Session(object):
            def close(self):
                pass
        with unittest.mock.patch.multiple(
                inspect, desktop_windows=lambda: {}, summarize_windows=lambda *args: {}, detect_native_dialog=lambda: {},
                list_tabs=lambda: tabs, is_visible=lambda tab: tab["id"] != "behind",
                remembered_active_id=lambda: "opener", session_for=lambda tab: Session(),
                page_responsive=lambda session: False):
            return inspect.do_preflight(payload)["page"]["tabId"]

    def test_typing_is_checked_in_the_tab_the_tab_list_calls_active(self):
        self.assertEqual("popup", self.looked_at(intent="type"))
        self.assertEqual("opener", self.looked_at(intent="click", x=5, y=5))
        self.assertEqual("behind", self.looked_at(intent="type", tabIndex=2))


class TypedText(unittest.TestCase):
    def landed(self, before, after, selection, expected):
        return inspect.typed_landed(before, after, selection, expected=expected)["landed"]

    def test_text_the_field_already_held_is_not_proof(self):
        self.assertFalse(self.landed("10", "10", [2, 2], "1"))
        self.assertFalse(self.landed("10", "10", None, "0"))
        digest = hashlib.sha256(b"1").hexdigest()
        self.assertFalse(inspect.typed_landed("10", "10", None, expected_hash=digest, expected_length=1)["landed"])

    def test_replacing_a_selection_the_browser_cannot_report_lands(self):
        for before, after, selection in (("10", "1", [None, None]), ("15", "5", None), ("xa@b.com", "a@b.com", None)):
            self.assertTrue(self.landed(before, after, selection, after))
            digest = hashlib.sha256(after.encode("utf-8")).hexdigest()
            self.assertTrue(inspect.typed_landed(
                before, after, selection, expected_hash=digest, expected_length=len(after))["landed"])
        self.assertTrue(self.landed("1 555 123", "(555) 123", None, "555123"))
        # Changed, but not to the typed text: something else edited the field.
        self.assertFalse(self.landed("101", "10", None, "1"))
        self.assertFalse(self.landed("(555) 123", "() ", None, "-"))

    def test_real_insertions_land(self):
        self.assertTrue(self.landed("10", "101", [2, 2], "1"))
        self.assertTrue(self.landed("10", "110", [0, 0], "1"))
        self.assertTrue(self.landed("abc", "abc", [0, 3], "abc"))
        self.assertTrue(self.landed("", "(555) 123", None, "555123"))
        self.assertTrue(self.landed("New", "New York, NY", None, " York"))
        digest = hashlib.sha256(b"pw").hexdigest()
        self.assertTrue(inspect.typed_landed("", "pw", None, expected_hash=digest, expected_length=2)["landed"])

    def test_a_value_typed_again_over_itself_lands_when_the_page_took_the_typing(self):
        def verdicts(before, after, selection, typed, received):
            digest = hashlib.sha256(typed.encode("utf-8")).hexdigest()
            return {inspect.typed_landed(before, after, selection, expected=typed, received=received)["landed"],
                    inspect.typed_landed(before, after, selection, expected_hash=digest, expected_length=len(typed),
                                         received=received)["landed"]}
        for selection in ([None, None], None):
            self.assertEqual({True}, verdicts("a@b.com", "a@b.com", selection, "a@b.com", True))
            self.assertEqual({False}, verdicts("a@b.com", "a@b.com", selection, "a@b.com", False))
            for received in (True, False):
                self.assertEqual({False}, verdicts("10", "10", selection, "1", received))
        # Where the caret is reported, it still decides.
        self.assertEqual({False}, verdicts("10", "10", [2, 2], "10", True))

    def test_a_secret_typed_again_over_itself_lands(self):
        def verdict(before, after, selection, typed):
            digest = hashlib.sha256(typed.encode("utf-8")).hexdigest()
            return inspect.typed_landed(before, after, selection, expected_hash=digest, expected_length=len(typed))
        for before, after, selection, typed in (
                ("hunter22", "hunter22", [0, 8], "hunter22"), ("hunter22", "hunter22", [6, 8], "22"),
                ("hunter22", "pw", [0, 8], "pw"), ("10", "110", [0, 0], "1")):
            self.assertTrue(verdict(before, after, selection, typed)["landed"])
            self.assertTrue(verdict(before, after, selection, typed)["exact"])
        for before, after, selection, typed in (
                ("10", "10", [2, 2], "1"), ("10", "10", None, "1"), ("hunter22", "hunter22", [0, 8], "hunter23"),
                ("hunter22", "hunter22", [8, 8], "hunter22"), ("hunter22", "hunter22", [0, 9], "hunter22")):
            self.assertFalse(verdict(before, after, selection, typed)["landed"])


class Keys(unittest.TestCase):
    def events(self, chord):
        calls = []

        class Session(object):
            def call(self, method, params=None, timeout=15):
                calls.append(params)
        inspect.dispatch_key(Session(), chord)
        return [(call["type"], call.get("text")) for call in calls]

    def test_enter_sends_the_carriage_return_a_form_submits_on(self):
        self.assertEqual([("rawKeyDown", None), ("char", "\r"), ("keyUp", None)], self.events("Enter"))
        self.assertEqual([("rawKeyDown", None), ("char", " "), ("keyUp", None)], self.events("space"))
        self.assertEqual([("rawKeyDown", None), ("keyUp", None)], self.events("ctrl+a"))
        self.assertEqual([("rawKeyDown", None), ("keyUp", None)], self.events("Escape"))

    def test_native_dialog_chords_use_real_keysyms(self):
        for chord, keysym in (("Enter", "Return"), ("escape", "Escape"), ("TAB", "Tab"), ("Ctrl+A", "ctrl+a"),
                              ("command+l", "ctrl+l"), ("ctrl++", "ctrl+plus"), ("f5", "F5"), ("alt+Down", "alt+Down")):
            self.assertEqual(keysym, inspect.xdo_chord(chord))
        with self.assertRaises(ValueError):
            inspect.xdo_chord("nosuchkey")

    def test_a_key_xdotool_ignored_is_a_failure(self):
        script = "import sys; sys.stderr.write(\"(symbol) No such key name 'enter'. Ignoring it.\")"
        self.assertFalse(inspect.run_x11_checked([sys.executable, "-c", script], timeout=20)[0])
        self.assertFalse(inspect.run_x11_checked([sys.executable, "-c", "raise SystemExit(1)"], timeout=20)[0])
        self.assertTrue(inspect.run_x11_checked([sys.executable, "-c", "pass"], timeout=20)[0])


class WaitGone(unittest.TestCase):
    def wait(self, code, visible=()):
        class Session(object):
            def evaluate(self, *args, **kwargs):
                return {"readyState": "complete", "pageText": True}
        replaced = {
            "isolated_worlds": lambda session, tab: ([{"session": None}], []),
            "select_control": lambda *args: (None, None, inspect.error_result(code, "x")),
            "collect_world": lambda *args: {"total": len(visible), "cssError": "", "items": [
                {"visible": shown, "inViewport": shown} for shown in visible]},
            "detect_native_dialog": lambda: {"open": False},
            "list_tabs": lambda: [],
            "close_owned_worlds": lambda worlds: None,
        }
        saved = {name: getattr(inspect, name) for name in replaced}
        for name, value in replaced.items():
            setattr(inspect, name, value)
        try:
            return inspect.wait_for_control(
                {"condition": "gone", "waitFor": ".spinner", "timeoutMs": 60, "pollMs": 50}, {}, 0, Session(), None, [])
        finally:
            for name, value in saved.items():
                setattr(inspect, name, value)

    def test_only_absent_or_hidden_counts_as_gone(self):
        self.assertTrue(self.wait("not-found").get("ok"))
        self.assertTrue(self.wait("ambiguous", (False, False)).get("ok"))
        self.assertFalse(self.wait("ambiguous", (True, False)).get("ok"))
        self.assertFalse(self.wait("inspection-failed").get("ok"))

    def test_a_bad_selector_is_reported_at_once(self):
        self.assertEqual("invalid-selector", self.wait("invalid-selector")["error"]["code"])


class Watchdog(unittest.TestCase):
    def setUp(self):
        self.up = False
        self.killed = []
        self.saved = {name: getattr(service, name) for name in
                      ("process_table", "memory_status", "browser_is_up", "page_targets", "record_event", "os", "signal")}
        service.process_table = lambda: {"chromium": [4242]}
        service.memory_status = lambda: {}
        service.browser_is_up = lambda timeout=4: self.up
        service.page_targets = lambda timeout=4: []
        service.record_event = lambda *args, **kwargs: None
        service.os = types.SimpleNamespace(kill=lambda pid, sig: self.killed.append(pid))
        service.signal = types.SimpleNamespace(SIGKILL=9)

    def tearDown(self):
        for name, value in self.saved.items():
            setattr(service, name, value)

    def test_a_browser_that_never_had_a_debugger_is_left_alone(self):
        watch = service.BrowserWatch()
        for _ in range(service.WATCHDOG_HUNG_CHECKS * 3):
            watch.tick()
        self.assertEqual([], self.killed)

    def test_a_browser_whose_debugger_went_silent_is_killed(self):
        watch = service.BrowserWatch()
        self.up = True
        watch.tick()
        self.up = False
        for _ in range(service.WATCHDOG_HUNG_CHECKS):
            watch.tick()
        self.assertEqual([4242], self.killed)


class ProcessTable(unittest.TestCase):
    def table(self, **stats):
        with tempfile.TemporaryDirectory() as root:
            for pid, stat in stats.items():
                os.mkdir(os.path.join(root, pid[1:]))
                with open(os.path.join(root, pid[1:], "stat"), "w") as handle:
                    handle.write(stat)
            os.mkdir(os.path.join(root, "77"))   # ended between the listing and the read
            os.mkdir(os.path.join(root, "sys"))
            with unittest.mock.patch.object(service, "LINUX", True):
                return service.process_table(root)

    def test_a_zombie_is_no_running_browser(self):
        self.assertEqual({"x11vnc": [7]}, self.table(p7="7 (x11vnc) S 1 7 7", p8="8 (chromium) Z 1 8 8", p9="9 (chromium) Z 1 8 8"))

    def test_any_other_state_still_counts(self):
        table = self.table(p1="1 (bash) S 0 1 1", p5="5 (chromium) D 1 5 5", p6="6 (chromium) R 5 5 5", p8="8 (chromium) Z 1 8 8")
        self.assertEqual([5, 6], sorted(table["chromium"]))

    def test_names_with_spaces_and_brackets(self):
        self.assertEqual({"a (b) Z": [4], "Web Content": [5]}, self.table(p4="4 (a (b) Z) S 1", p5="5 (Web Content) S 1"))


class BrowserWait(unittest.TestCase):
    """The wait for a starting browser, taken out of the launch script and run against a made-up clock."""

    def wait(self, answers_at=None, lives_until=9999, window_at=None, limit=100, launched="50", comm="chromium", state="S"):
        with open(os.path.join(CONTAINERS, "ContainerOrchestrator.cs"), encoding="utf-8") as handle:
            script = textwrap.dedent(handle.read().split("<<'WAIT'\n")[1].split(" WAIT\n")[0].rstrip(" "))
        clock = [0.0]
        looks = []

        class Connection(object):
            def __init__(self, *args, **kwargs):
                looks.append(clock[0])

            def request(self, *args):
                if answers_at is None or clock[0] < answers_at:
                    raise ConnectionRefusedError()

            def getresponse(self):
                return types.SimpleNamespace(status=200)

            def close(self):
                pass

        def read(path, **kwargs):
            if clock[0] >= lives_until:
                raise FileNotFoundError(path)
            return io.StringIO("50 (%s) %s 1 50 50" % (comm, state))

        def sleep(seconds):
            clock[0] += seconds
        window = lambda *args, **kwargs: types.SimpleNamespace(
            stdout="0x1 0 chromium.Chromium host x" if window_at is not None and clock[0] >= window_at else "")
        with unittest.mock.patch("http.client.HTTPConnection", Connection), \
                unittest.mock.patch("glob.glob", lambda pattern: ["/proc/50/stat"]), \
                unittest.mock.patch("subprocess.run", window), \
                unittest.mock.patch("time.monotonic", lambda: clock[0]), \
                unittest.mock.patch("time.sleep", sleep), \
                unittest.mock.patch.object(sys, "argv", ["-", str(limit), launched]):
            with self.assertRaises(SystemExit) as ended:
                exec(compile(script, "wait_cdp", "exec"), {"open": read})
        return ended.exception.code, clock[0], len(looks)

    def test_a_slow_browser_is_waited_for(self):
        code, seconds, looks = self.wait(answers_at=57)
        self.assertEqual((0, True), (code, 57 <= seconds < 59))
        self.assertLess(looks, 100)

    def test_a_quick_one_is_seen_at_once(self):
        self.assertEqual((0, 0.0, 1), self.wait(answers_at=0))

    def test_one_that_has_ended_is_not_waited_for(self):
        self.assertEqual((1, 3.0), self.wait(lives_until=3)[:2])
        self.assertEqual((1, 0.0), self.wait(state="Z")[:2])

    def test_a_process_that_has_not_become_the_browser_yet_counts(self):
        self.assertEqual(0, self.wait(answers_at=5, comm="setsid")[0])
        self.assertEqual((1, 0.0), self.wait(answers_at=5, comm="setsid", launched="")[:2])

    def test_a_window_is_enough_after_forty_seconds_and_only_then(self):
        self.assertEqual((1, 40.0), self.wait(window_at=2)[:2])
        self.assertEqual((1, 70.0), self.wait(window_at=70)[:2])

    def test_one_that_never_opens_the_port_ends_at_the_limit(self):
        self.assertEqual((1, 100.0), self.wait()[:2])
        self.assertEqual((1, 45.0), self.wait(limit=45, state="D", launched="")[:2])


if __name__ == "__main__":
    unittest.main()
