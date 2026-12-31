"""Runs Containers/browser-inspect.py against a real headless browser, one process per call as in the desktop.

    python browser_helper_tests.py <browser-inspect.py> <browser executable> [test name ...]

Starts its own browser with an empty profile and its own page server, and stops only those.
BrowserHelperRealBrowserTests.cs runs it as part of the test suite where a browser is installed.
"""
import base64
import http.server
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import unittest
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import pages  # noqa: E402

HELPER = BROWSER = None


class Pages(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def answer(self, body, kind="text/html; charset=utf-8", status=200, **headers):
        body = body.encode("utf-8") if isinstance(body, str) else body
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        for name, value in headers.items():
            self.send_header(name.replace("_", "-"), value)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        parts = urllib.parse.urlsplit(self.path)
        query = dict(urllib.parse.parse_qsl(parts.query))
        try:
            if parts.path in pages.ALL:
                self.answer(pages.ALL[parts.path])
            elif parts.path == "/slow":
                time.sleep(int(query.get("ms", 0)) / 1000.0)
                self.answer("ok", "text/plain")
            elif parts.path == "/file/report.csv":
                extra = {"Content_Disposition": 'attachment; filename="report.csv"'} if query.get("attach") else {}
                self.answer("a,b\n1,2\n", "text/csv", **extra)
            elif parts.path == "/file/shown.pdf":
                self.answer(b"%PDF-1.4 shown in the browser", "application/pdf")
            elif parts.path == "/file/moved":
                self.send_response(302)
                self.send_header("Location", "/file/shown.pdf")
                self.send_header("Content-Length", "0")
                self.end_headers()
            elif parts.path == "/file/login":
                self.answer("<!doctype html><title>Sign in</title>Sign in first")
            elif parts.path == "/trickle.bin":
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Disposition", "attachment")
                self.send_header("Content-Length", str(80 * 1000))
                self.end_headers()
                for piece in range(80):
                    if piece == 40 and "hold" in query:
                        Helper.rest_of_the_file.wait(150)
                    self.wfile.write(b"x" * 1000)
                    self.wfile.flush()
                    time.sleep(int(query.get("ms", 80)) / 1000.0)
            else:
                self.answer("missing", "text/plain", 404)
        except OSError:
            pass


class Helper(unittest.TestCase):
    # A file asked for with ?hold stops halfway until this is set, however slow the PC is.
    rest_of_the_file = threading.Event()

    @classmethod
    def setUpClass(cls):
        cls.work = tempfile.mkdtemp(prefix="browser-helper-")
        cls.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Pages)
        cls.server.daemon_threads = True
        threading.Thread(target=cls.server.serve_forever, daemon=True).start()
        cls.site = "http://127.0.0.1:%d" % cls.server.server_port
        profile = os.path.join(cls.work, "profile")
        os.makedirs(profile)
        cls.browser = subprocess.Popen(
            [BROWSER, "--headless=new", "--remote-debugging-port=0", "--user-data-dir=" + profile, "--no-first-run",
             "--no-default-browser-check", "--disable-gpu", "--no-sandbox", "--remote-allow-origins=*",
             "--window-size=1200,900", "--disable-sync", "--disable-extensions", "about:blank"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        port_file = os.path.join(profile, "DevToolsActivePort")
        for _ in range(300):
            if os.path.exists(port_file) and os.path.getsize(port_file) > 5:
                break
            time.sleep(0.1)
        with open(port_file) as handle:
            cls.root = "http://127.0.0.1:" + handle.read().split()[0]
        cls.env = dict(os.environ, KLIVE_CDP_ROOT=cls.root, PYTHONPATH=HERE, PYTHONIOENCODING="utf-8", PYTHONDONTWRITEBYTECODE="1",
                       KLIVE_ACTIVE_TAB_FILE=os.path.join(cls.work, "active"), KLIVE_INPUT_STATE_FILE=os.path.join(cls.work, "input"),
                       KLIVE_BROWSER_STATE_FILE=os.path.join(cls.work, "state"))

    @classmethod
    def tearDownClass(cls):
        try:
            import websocket
            address = json.loads(urllib.request.urlopen(cls.root + "/json/version", timeout=5).read())["webSocketDebuggerUrl"]
            connection = websocket.create_connection(address, timeout=5)
            connection.send(json.dumps({"id": 1, "method": "Browser.close"}))
            connection.close()
            cls.browser.wait(10)
        except Exception:
            cls.browser.kill()
        cls.server.shutdown()
        time.sleep(0.5)
        shutil.rmtree(cls.work, ignore_errors=True)

    def setUp(self):
        # Every test starts with one blank tab.
        keep = self.cdp("/json/new?about:blank", "PUT")["id"]
        for tab in self.tabs():
            if tab["id"] != keep:
                self.cdp("/json/close/" + tab["id"])
        for _ in range(50):
            if [tab["id"] for tab in self.tabs()] == [keep]:
                break
            time.sleep(0.05)
        if os.path.exists(self.env["KLIVE_BROWSER_STATE_FILE"]):
            os.remove(self.env["KLIVE_BROWSER_STATE_FILE"])

    def cdp(self, path, method="GET"):
        body = urllib.request.urlopen(urllib.request.Request(self.root + path, method=method), timeout=10).read().decode()
        try:
            return json.loads(body)
        except ValueError:
            return {}

    def tabs(self):
        return [tab for tab in self.cdp("/json/list") if tab["type"] == "page"]

    def run_helper(self, mode, payload=None, *arguments):
        encoded = [] if payload is None else [base64.urlsafe_b64encode(json.dumps(payload).encode()).decode().rstrip("=")]
        done = subprocess.run([sys.executable, HELPER, mode] + encoded + [str(a) for a in arguments], env=self.env,
                              capture_output=True, timeout=170)
        text = done.stdout.decode("utf-8", "replace")
        try:
            return json.loads(text)
        except ValueError:
            self.fail("helper %s gave no JSON (exit %s): %s %s" % (mode, done.returncode, text[-800:], done.stderr.decode("utf-8", "replace")[-2500:]))

    def open(self, path, **extra):
        return self.run_helper("navigate", dict({"url": self.site + path}, **extra))

    def act(self, op, **payload):
        return self.run_helper("action", dict(payload, op=op))

    def js(self, expression, **extra):
        return self.run_helper("cdp", dict({"action": "evaluate", "expression": expression}, **extra))

    def value(self, expression):
        result = self.js(expression)
        self.assertTrue(result.get("ok"), result)
        return result["value"]

    def field(self, result, index):
        return next(entry for entry in result["fields"] if entry["index"] == index)

    # ── which element is meant ──
    def test_words_mean_the_control_that_has_them_not_the_page_around_it(self):
        self.open("/words")
        for locator, hit in (({"text": "Sign in"}, "link"), ({"name": "Sign in"}, "link"), ({"text": "Save"}, "save"), ({"name": "Save"}, "save"),
                             ({"text": "Save", "exact": True}, "save"), ({"text": "Open card"}, "card"), ({"text": "row"}, "second"),
                             ({"text": "Inside"}, "inside"), ({"role": "link", "name": "Sign in"}, "link"), ({"css": "button", "text": "Save"}, "save")):
            self.js("hit=''")
            result = self.act("click", occurrence=0, **locator)
            self.assertTrue(result["ok"], (locator, result))
            self.assertEqual(self.value("hit"), hit, (locator, result["control"]))
        self.assertEqual(self.act("click", text="Plain words")["control"]["tag"], "p")
        self.assertEqual(self.act("click", text="No such words", occurrence=0)["error"]["code"], "not-found")
        self.assertTrue(self.act("wait", condition="text", waitFor="Welcome", timeoutMs=3000)["ok"])

    # ── a whole form ──
    def test_form_every_kind_of_field(self):
        self.open("/signup")
        result = self.act("fill_form", fields=[
            {"label": "Email address", "value": "ada@example.com"},
            {"label": "Password", "value": "pa55 word!"},
            {"label": "First name", "value": "Ada"},
            {"placeholder": "Phone number", "value": "555 123 4567"},
            {"label": "About you", "value": "Line one\nLine two"},
            {"label": "Introduction", "value": "Hello there"},
            {"label": "Date of birth", "value": "1990-12-10"},
            {"label": "I accept the terms", "checked": True},
            {"label": "Newsletter", "checked": True},
            {"label": "Account type", "value": "Business"},
            {"label": "Language", "value": "German"},
            {"label": "Country", "value": "United States"},
            {"label": "State", "value": "Texas"},
            {"label": "City", "value": "Berlin"},
            {"label": "Colour", "css": "#colour", "value": "Red"},
        ])
        self.assertTrue(result["ok"], json.dumps(result, indent=1))
        page = json.loads(json.dumps(self.value(
            "({em:document.getElementById('em').dataset.state,pw:pw.value.length,fn:fn.value,ph:ph.dataset.state,bio:bio.value,"
            "ed:ed.dataset.model,dob:dob.value,tos:tos.checked,news:news.getAttribute('aria-checked'),kind:f.elements.kind.value,"
            "lang:lang.value,country:country.textContent,state:document.getElementById('state').textContent,city:cityv.textContent,"
            "colour:colour.textContent,trap:f.elements.website.value,title:document.title})")))
        page = json.loads(page) if isinstance(page, str) else page
        self.assertEqual(page, {
            "em": "ada@example.com", "pw": 10, "fn": "Ada", "ph": "(555) 123-4567", "bio": "Line one\nLine two", "ed": "Hello there",
            "dob": "1990-12-10", "tos": True, "news": "true", "kind": "b", "lang": "de", "country": "United States", "state": "Texas",
            "city": "Berlin", "colour": "Red", "trap": "", "title": "Sign up"})
        self.assertNotIn("pa55", json.dumps(result))
        self.assertTrue(self.field(result, 1).get("secret"))
        self.assertEqual(self.field(result, 11)["actual"], "United States")
        self.assertEqual(result["stillRequired"], ["Referral code"])

    def test_form_one_failure_does_not_hide_the_rest(self):
        self.open("/trouble")
        result = self.act("fill_form", timeoutMs=30000, fields=[
            {"label": "One", "value": "first"}, {"label": "Two", "value": "second"}, {"label": "Nickname", "value": "Al"},
            {"label": "Stubborn", "value": "x"}, {"label": "Nowhere", "value": "x"}, {"label": "Same", "value": "x"},
            {"label": "Same", "occurrence": 1, "value": "second one"}, {"label": "Quantity", "value": "12 pcs"},
            {"label": "Locked", "value": "x"}, {"label": "Photo", "value": "/project/a.png"}, {"label": "Two"}, {"value": "x"}])
        self.assertFalse(result["ok"])
        self.assertEqual([entry["ok"] for entry in result["fields"]],
                         [True, True, True, False, False, False, True, False, False, False, False, False], json.dumps(result, indent=1))
        self.assertEqual(self.value("[a.value,b.value,n.value,d1.value,d2.value].join('|')"), "first|second|Al||second one")
        self.assertIn("Nickname", self.field(result, 4)["closest"])
        self.assertIn("plain digits", self.field(result, 7)["error"])
        self.assertIn("computer_upload_file", self.field(result, 9)["error"])

    def test_form_never_repeats_private_content(self):
        self.open("/private")
        result = self.act("fill_form", fields=[
            {"label": "Verification code", "value": "918273"}, {"label": "Choose it", "value": "Open-Sesame"},
            {"label": "Card number", "value": "4111111111111111"}, {"label": "Access token", "value": "lower-case"},
            {"label": "Postcode", "value": "AB1 2CD"}])
        self.assertEqual([entry["ok"] for entry in result["fields"]], [True, True, True, False, True], json.dumps(result, indent=1))
        said = json.dumps(result)
        for private in ("918273", "Open-Sesame", "4111", "lower-case", "LOWER-CASE"):
            self.assertNotIn(private, said)
        self.assertEqual(self.field(result, 4)["actual"], "AB1 2CD")
        for label, private in (("Verification code", "564738"), ("Choose it", "Sesame-Again"), ("Card number", "5500005555555559")):
            for op in ("fill", "type"):
                self.act("fill", label=label, value="")
                one = self.act(op, label=label, value=private)
                self.assertTrue(one["ok"], one)
                self.assertNotIn(private[:4], json.dumps(one))
        self.assertEqual(self.act("fill", label="Postcode", value="ZZ9 9ZZ")["result"]["actual"], "ZZ9 9ZZ")

    def test_form_by_refs_in_frames_and_shadow_roots(self):
        self.open("/framed")
        controls = self.run_helper("controls", None, 80, -1)["controls"]
        refs = {item["label"]: item["ref"] for item in controls if item["tag"] == "input"}
        result = self.act("fill_form", fields=[{"ref": refs["Outer"], "value": "a"}, {"ref": refs["Card holder"], "value": "b"},
                                               {"label": "Shadow name", "value": "c"}])
        self.assertTrue(result["ok"], json.dumps(result, indent=1))
        self.assertEqual(self.value("[o.value,frames[0].document.getElementById('c').value,host.shadowRoot.getElementById('s').value].join('')"), "abc")

    def test_form_stops_at_a_dialog_and_says_so(self):
        self.open("/alerts")
        started = time.time()
        result = self.act("fill_form", fields=[{"label": "One", "value": "x"}, {"label": "Two", "value": "y"}])
        self.assertFalse(result["ok"])
        self.assertIn("Bad value", result["error"]["message"])
        self.assertIn("Not reached", self.field(result, 1)["error"])
        self.assertLess(time.time() - started, 25)
        self.run_helper("cdp", {"action": "dialog", "accept": True})

    # ── the same entry in the page's own format ──
    def test_what_a_page_may_change_about_an_entry(self):
        spec = importlib.util.spec_from_file_location("browser_inspect", HELPER)
        helper = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(helper)
        for shown, typed in (("(555) 123-4567", "5551234567"), ("442079460958", "+44 20 7946 0958"), ("1234567890123456", "1234 5678 9012 3456"),
                             ("1234-5678-9012-3456", "1234567890123456"), ("12-34-56", "123456"), ("555-1234", "5551234"), ("1,234.50", "1234.5"),
                             ("31/01/2025", "2025-01-31"), ("31.01.2025", "31012025"), ("sw1a1aa", "SW1A 1AA")):
            self.assertEqual(helper.same_entry(shown, typed), "reformatted", (shown, typed))
            self.assertIsNone(helper.same_entry(shown, typed, secret=True))
        for shown, typed in (("5", "-5"), ("12", "1/2"), ("10", "1-0"), ("20251", "2025/1"), ("123450", "1,234.50"), ("5", "+5"), ("25", "2.5"),
                             ("20242025", "2024-2025"), ("coop", "co-op"), ("1.1", "1.10"), ("2025-01-30", "2025-01-31"), ("03/02/2025", "02/03/2025"),
                             ("44207946095", "+44 20 7946 0958"), ("123456789012345", "1234 5678 9012 3456"), ("", "-")):
            self.assertIsNone(helper.same_entry(shown, typed), (shown, typed))

    # ── one field ──
    def test_fill_takes_its_content_as_text(self):
        self.open("/draft")
        self.assertTrue(self.act("fill", label="Message", text="kept")["ok"])
        self.assertEqual(self.value("m.value"), "kept")
        self.assertTrue(self.act("fill", label="Message", text="still kept", value="")["ok"])
        self.assertEqual(self.value("m.value"), "still kept")
        for payload, code in (({"label": "Message"}, "missing-value"), ({"text": "Message"}, "missing-target")):
            self.assertEqual(self.act("fill", **payload)["error"]["code"], code)
        self.assertEqual(self.value("m.value"), "still kept")
        self.assertTrue(self.act("fill", label="Message", value="")["ok"])
        self.assertEqual(self.value("m.value"), "")

    def test_a_label_stands_for_its_control(self):
        self.open("/labelled")
        for number, locator in enumerate(({"label": "Name"}, {"name": "Name"}, {"text": "Name"}, {"css": "label"}, {"label": "Name", "tag": "label"})):
            for op in ("fill", "type"):
                self.js("document.getElementById('name').value=''")
                # The tool always names an occurrence, 0 unless it was given.
                result = self.act(op, value="Ada %d" % number, occurrence=0, **locator)
                self.assertTrue(result["ok"], (op, locator, result))
                self.assertEqual(self.value("document.getElementById('name').value"), "Ada %d" % number)
                self.assertEqual(result["control"]["tag"], "input")
        controls = self.run_helper("controls", None, 80, -1)["controls"]
        label = next(item for item in controls if item["tag"] == "label" and "Town" in (item["name"], item["text"]))
        self.assertTrue(self.act("fill", ref=label["ref"], value="Leeds")["ok"])
        self.assertEqual(next(item for item in controls if item["tag"] == "select")["label"], "Plan")
        self.assertTrue(self.act("select", label="Plan", value="Paid", exact=True)["ok"])
        self.assertTrue(self.act("check", label="Terms")["ok"])
        self.assertEqual(self.value("[town.value,plan.value,terms.checked].join()"), "Leeds,Paid,true")
        focused = self.act("focus", label="Name", occurrence=0)
        self.assertTrue(focused["ok"], focused)
        self.assertEqual(self.value("document.activeElement.id"), "name")
        self.assertTrue(self.act("press", label="Town", key="End", occurrence=0)["ok"])
        self.assertEqual(self.value("document.activeElement.id+town.dataset.key"), "townEnd")
        self.assertTrue(self.act("wait", label="Name", condition="ready", timeoutMs=3000, occurrence=0)["ok"])
        self.assertTrue(self.act("click", label="Town", occurrence=0)["ok"])
        form = self.act("fill_form", fields=[{"label": "Name", "value": "Bo"}, {"label": "Town", "value": "York"},
                                             {"label": "Plan", "value": "Free"}, {"label": "Terms", "checked": False}])
        self.assertTrue(form["ok"], form)
        self.assertEqual(self.value("[document.getElementById('name').value,town.value,plan.value,terms.checked].join()"), "Bo,York,Free,false")

    def test_select_works_on_drawn_dropdowns(self):
        self.open("/lists")
        year = self.act("select", css="#big", value="1987")
        self.assertTrue(year["ok"], year)
        self.assertEqual(self.value("big.textContent"), "1987")
        year = self.act("select", css="#big", value="1702")
        self.assertTrue(year["ok"], year)
        self.assertEqual(self.value("big.textContent"), "1702")
        typed = self.act("select", css="#free", value="Beekeeper")
        self.assertTrue(typed["ok"], typed)
        self.assertEqual(self.value("free.value"), "Beekeeper")
        self.assertTrue(self.act("select", css="#tags", values=["Music", "Sport"])["ok"])
        self.assertTrue(self.act("select", css="#tags", values=["Music", "Art"])["ok"])
        self.assertEqual(sorted(self.value("chosen.textContent").split()), ["Art", "Music", "Sport"])

    def test_select_names_the_options_and_never_buys(self):
        self.open("/lists")
        missing = self.act("select", css="#tags", value="Cooking")
        self.assertEqual(missing["error"]["detail"]["options"], ["Art", "Music", "Sport"])
        bought = self.act("select", css="#act", value="Buy now")
        self.assertIn("op=click", bought["error"]["message"])
        pay = self.act("select", css="#go", value="Card")
        self.assertIn("submits its form", pay["error"]["message"])
        self.assertIn("disabled", self.act("select", css="#dis", value="x")["error"]["message"])
        stuck = self.act("select", css="#stuck", value="Basic")
        self.assertIn("does not show it", stuck["error"]["message"])
        self.assertEqual(self.value("document.title"), "Lists")

    def test_select_presses_no_button_that_is_not_a_dropdown(self):
        self.open("/lists")
        for css in ("#plain", "#words"):
            pressed = self.act("select", css=css, value="Card")
            self.assertIn("nothing about opening a list", pressed["error"]["message"])
        self.assertIn("acts rather than sets", self.act("select", css="#checkout", value="Card")["error"]["message"])
        self.assertEqual(self.value("document.title"), "Lists")

    def test_the_first_of_several_fields_says_so(self):
        self.open("/trouble")
        first = self.act("fill", label="Same", value="one", occurrence=0)
        self.assertTrue(first["ok"], first)
        self.assertIn("2 fields fit that name equally well. This is the first of them", first["note"])
        self.assertNotIn("note", self.act("fill", label="Same", value="two", occurrence=1))
        self.assertNotIn("note", self.act("fill", label="Quantity", value="3", occurrence=0))

    def test_select_several_fits_and_native_lists(self):
        self.open("/signup")
        several = self.act("select", css="#city", value="London")
        self.assertEqual(several["error"]["detail"]["options"], ["London, Ontario", "London, England"])
        native = self.act("select", label="Language", value="French")
        self.assertIn("German", native["error"]["detail"]["options"])
        self.assertTrue(self.act("select", label="Language", value="English")["ok"])

    # ── errors ──
    def test_not_found_says_what_is_there_and_where(self):
        self.open("/draft")
        result = self.act("click", name="Publish")
        self.assertEqual(result["error"]["code"], "not-found")
        self.assertIn("Send", [item.get("name") for item in result["error"]["nearby"]])
        self.assertEqual(result["title"], "Draft")
        self.assertNotIn("pageCondition", result)

    def test_blank_empty_and_crashed_pages_are_called_that(self):
        self.assertIn("blank", self.act("click", name="Go")["pageCondition"])
        self.open("/blank")
        self.assertIn("shows nothing", self.act("click", name="Go")["pageCondition"])
        self.assertIn("shows nothing", self.run_helper("controls", None, 80, -1)["pageCondition"])
        self.assertIn("shows nothing", self.run_helper("dom", None, 80, -1)["pageCondition"])
        self.open("/draft")
        self.run_helper("cdp", {"action": "send", "method": "Page.crash", "timeoutMs": 1000})
        started = time.time()
        crashed = self.act("click", name="Send")
        self.assertIn("crashed", crashed["pageCondition"])
        self.assertIn("crashed", self.run_helper("dom", None, 80, -1)["pageCondition"])
        self.assertLess(time.time() - started, 15)
        self.assertTrue(self.act("reload")["ok"])
        self.assertTrue(self.act("fill", label="Message", value="back")["ok"])

    # ── evaluate ──
    def test_evaluate_returns_what_the_promise_gives(self):
        self.open("/draft")
        self.assertEqual(json.loads(self.as_text(self.value("Promise.resolve({a:1,b:[2]})"))), {"a": 1, "b": [2]})
        self.assertEqual(self.value("fetch('/slow?ms=50').then(r=>r.text())"), "ok")
        self.assertEqual(self.value("(async()=>{await new Promise(r=>setTimeout(r,80));return 'late'})()"), "late")
        self.assertEqual(self.value("await Promise.resolve(5)"), 5)
        self.assertEqual(self.value("({then(done){done('thenable')}})"), "thenable")
        self.assertEqual(self.value("const twice = 1; twice"), 1)
        self.assertEqual(self.value("const twice = 2; twice"), 2)
        self.assertIsNone(self.value("null"))
        self.assertEqual(self.value("m"), "textarea#m")
        self.assertIn("nope", self.js("Promise.reject(new Error('nope'))")["error"]["message"])
        self.assertIn("plain reason", self.js("Promise.reject('plain reason')")["error"]["message"])
        self.assertEqual(self.js("new Promise(()=>{})", timeoutMs=1000)["error"]["code"], "script-timeout")

    @staticmethod
    def as_text(value):
        return value if isinstance(value, str) else json.dumps(value)

    # ── settled ──
    def test_settled_waits_for_a_request_an_earlier_call_started(self):
        self.open("/late")
        clicked = self.act("click", css="#go")
        self.assertTrue(clicked["ok"], clicked)
        result = self.act("wait", condition="settled", timeoutMs=12000)
        self.assertTrue(result["ok"], result)
        self.assertEqual(self.value("out.textContent"), "Loaded ok")
        self.assertIn("div#clock", " ".join(result.get("keepsChanging") or []))

    def test_settled_names_what_is_still_moving(self):
        self.open("/restless?hang")
        for payload in ({"condition": "settled"}, {"condition": "ready", "waitFor": "networkidle"}):
            result = self.act("wait", timeoutMs=2500, **payload)
            self.assertEqual(result["error"]["code"], "timeout")
            self.assertIn("div#out", result["error"]["message"])

    def test_settled_does_not_wait_for_polling(self):
        self.open("/polling")
        started = time.time()
        self.assertTrue(self.act("wait", condition="settled", timeoutMs=12000)["ok"])
        self.assertLess(time.time() - started, 9)

    # ── closing tabs ──
    def test_pruning_keeps_tabs_that_hold_something(self):
        attached = os.path.join(self.work, "photo.txt")
        with open(attached, "w") as handle:
            handle.write("x")
        self.open("/draft?typed", newTab=True)
        filled = self.act("fill", label="Message", value="half a letter")
        self.assertTrue(filled["ok"], filled)
        self.open("/draft?file", newTab=True)
        self.assertEqual(self.run_helper("upload", {"paths": [attached]})["attached"], 1)
        self.open("/guarded", newTab=True)
        self.act("click", css="#pad")
        self.open("/draft?searched", newTab=True)
        self.act("fill", css="#q", value="a search")
        for number in range(3):
            self.open("/polling?%d" % number, newTab=True)
        result = self.open("/draft?last", newTab=True, maxTabs=1)
        urls = " ".join(tab["url"] for tab in result["closedTabs"])
        self.assertEqual(urls.count("/polling"), 3, result)
        self.assertIn("searched", urls)
        kept = {tab["url"].split("/")[-1]: tab["reason"] for tab in result["keptTabs"]}
        self.assertIn('"Message"', kept["draft?typed"])
        self.assertIn("chosen file", kept["draft?file"])
        self.assertIn("asks before", kept["guarded"])
        open_now = " ".join(tab["url"] for tab in self.tabs())
        for name in ("typed", "file", "guarded", "last"):
            self.assertIn(name, open_now)
        self.assertTrue(self.act("activate_tab", tabIndex=result["tabIndex"])["ok"])

    def test_pruning_forgets_a_page_that_was_left(self):
        self.open("/draft?typed", newTab=True)
        self.act("fill", label="Message", value="half a letter")
        self.open("/polling?after")
        result = self.open("/draft?last", newTab=True, maxTabs=1)
        self.assertIn("after", " ".join(tab["url"] for tab in result["closedTabs"]))

    # ── downloads ──
    def test_downloads_land_in_the_folder_under_their_own_name(self):
        folder = os.path.join(self.work, "one")
        self.open("/downloads")
        first = self.act("download", css="#one", downloadDir=folder)
        self.assertTrue(first["ok"], first)
        self.assertEqual(first["downloads"][0]["path"], os.path.join(folder, "report.csv"))
        self.assertEqual(first["downloads"][0]["bytes"], 8)
        again = self.act("download", css="#one", downloadDir=folder)
        self.assertEqual(os.path.basename(again["downloads"][0]["path"]), "report (2).csv")
        made = self.act("download", role="button", name="Make file", downloadDir=folder, saveAs="../../named")
        self.assertEqual(os.path.dirname(made["downloads"][0]["path"]), folder)
        self.assertTrue(made["downloads"][0]["path"].endswith("named.txt"), made)
        with open(made["downloads"][0]["path"]) as handle:
            self.assertEqual(handle.read(), "hello")
        self.assertEqual(sorted(os.listdir(folder))[-2:], ["report (2).csv", "report.csv"])
        self.assertNotIn(".partial", os.listdir(folder))

    def test_downloads_by_address(self):
        folder = os.path.join(self.work, "two")
        self.open("/downloads")
        before = len(self.tabs())
        shown = self.act("download", url=self.site + "/file/moved", downloadDir=folder)
        self.assertTrue(shown["ok"], shown)
        self.assertEqual((os.path.basename(shown["downloads"][0]["path"]), shown["downloads"][0]["type"]), ("shown.pdf", "application/pdf"))
        self.assertEqual(self.act("download", url=self.site + "/nowhere", downloadDir=folder)["error"]["code"], "http-404")
        page = self.act("download", url=self.site + "/file/login", downloadDir=folder, saveAs="paper.pdf")
        self.assertIn("web page", page["downloads"][0]["note"])
        self.assertEqual(self.act("download", url="http://127.0.0.1:9/x", downloadDir=folder, timeoutMs=8000)["error"]["code"], "download-failed")
        # A closed tab stays in the browser's list for a moment.
        for _ in range(100):
            if len(self.tabs()) == before:
                break
            time.sleep(0.1)
        self.assertEqual(len(self.tabs()), before)
        self.assertIn("/downloads", self.value("location.pathname"))

    def test_a_long_download_goes_on_between_calls_and_keeps_its_tab(self):
        folder = os.path.join(self.work, "three")
        self.rest_of_the_file.clear()
        self.addCleanup(self.rest_of_the_file.set)
        self.open("/downloads")
        nothing = self.act("download", css="#none", downloadDir=folder, timeoutMs=2000)
        self.assertEqual(nothing["error"]["code"], "no-download")
        running = self.act("download", css="#slow", downloadDir=folder, timeoutMs=2000)
        self.assertEqual(running["downloads"][0]["state"], "running", running)
        self.assertEqual(running["downloads"][0]["totalBytes"], 80000)
        pruned = self.open("/draft?last", newTab=True, maxTabs=1)
        self.assertIn("download", pruned["keptTabs"][0]["reason"])
        self.rest_of_the_file.set()
        done = self.act("download", downloadDir=folder, timeoutMs=30000)
        self.assertEqual((done["downloads"][0]["state"], done["downloads"][0]["bytes"]), ("completed", 80000), done)
        self.assertEqual(os.path.basename(done["downloads"][0]["path"]), "trickle.bin")
        self.assertEqual(self.act("download", downloadDir=folder)["error"]["code"], "missing-target")

    def test_a_download_whose_browser_is_gone_has_failed(self):
        folder = os.path.join(self.work, "four")
        self.rest_of_the_file.clear()
        self.addCleanup(self.rest_of_the_file.set)
        running = self.act("download", url=self.site + "/trickle.bin?hold=1", downloadDir=folder, timeoutMs=25000)
        self.assertIn("downloads", running, running)
        self.assertEqual(running["downloads"][0]["state"], "running", running)
        self.assertNotIn("tabKept", running["downloads"][0])
        with open(self.env["KLIVE_BROWSER_STATE_FILE"]) as handle:
            state = json.load(handle)
        # What a computer that slept leaves behind: the record, half a file, and another browser.
        for record in state["downloads"].values():
            record["browser"] = "ws://127.0.0.1/devtools/browser/another"
        with open(self.env["KLIVE_BROWSER_STATE_FILE"], "w") as handle:
            json.dump(state, handle)
        started = time.time()
        gone = self.act("download", downloadDir=folder, timeoutMs=30000)
        self.assertLess(time.time() - started, 20)
        self.assertEqual((gone["downloads"][0]["state"], gone["error"]["code"]), ("failed", "download-failed"), gone)
        self.assertIn("Start it again", gone["downloads"][0]["note"])
        self.assertEqual(self.act("download", downloadDir=folder)["error"]["code"], "missing-target")


if __name__ == "__main__":
    HELPER, BROWSER = sys.argv[1], sys.argv[2]
    chosen = ["Helper." + name for name in sys.argv[3:]]
    unittest.main(argv=[sys.argv[0]] + chosen, verbosity=2)
