# Agents' browser: whole forms, downloads and pages that settle — 30 December 2026

## What was failing

- **A form cost a turn or more per field.** Every field was its own `fill`, and a dropdown drawn by the page could not be
  chosen from at all: `select` knew only the native list.
- **`fill` could blank a field.** The content was always sent as `value`, so a call that passed it as `text` sent an empty
  value, which cleared the field and then read it back as correct.
- **A failure left out what the helper had found.** The nearest controls, the options of a list, the page's title and address
  and the fact that the page was blank or had crashed were all dropped on the way to the agent.
- **`evaluate` returned `{}` for a promise**, `networkidle` waited for nothing more than "loaded", there was no way to save a
  file and know where it was, and a tab with a half-written form could be closed to keep the browser tidy.

## What it does now

- **`browser op=fill_form`** takes up to 60 fields, each named by ref, label, name, placeholder or css, with `value`, `values`
  or `checked`. It covers text, editors, tick boxes, radio groups, native lists and drawn dropdowns and comboboxes. Every field
  is read back and reported on its own, a failed one does not stop the rest, and it never submits.
- **`op=select`** chooses by visible text in any kind of dropdown, and names the options when there is no match.
- **`op=fill` and `op=type`** take their content from `value`, or from `text` when something else names the field. Neither is an
  error that changes nothing. `value:""` still clears. A label stands for the field it names, also when both carry the same
  words; before, the label won and the answer was "not editable".
- **`op=download`** presses the control, or fetches the file's address with the browser's sign-ins, and saves to
  `/project/downloads/<agent>`. It answers with path, size and type. One that takes longer goes on by itself; the same call
  without a target waits for it again.
- **`op=wait condition=settled`** waits until the page has stopped changing and loading, and names what still moves when it
  gives up. Requests that keep repeating do not hold it up. `networkidle` and `idle` mean this now.
- **Failures** carry the closest controls with current refs, a list's options, what covers the control, and the page with its
  state (blank, still loading, crashed, a dialog open, an error page). An inspection says the same as `PAGE_STATE`.
- **Tidying tabs** never closes one with unsaved input, a chosen file, a page that asks before leaving, or a running download.
  A navigation names the tabs it closed and those it kept, with the reason.

## Secrets and rules

- Placeholders work in every field and are resolved field by field. If one is refused, nothing is typed at all.
- A field filled from a placeholder, and any password, code or card field, comes back without its content. The audit line has
  the names of the fields only, and the history of a failed form names the fields that are not done and no values.
- The tab a form's logins may be typed into is read from the refs of its fields. A download that presses a control counts as a
  click, for the purchase guard and for checks before a commit. A download address is held to the blocked and ask-first sites.

## For whoever changes it next

- `browser-inspect.py` keeps what one call must know about an earlier one (edited tabs, requests in flight, downloads) in
  `KLIVE_BROWSER_STATE_FILE`, by default `/tmp/klive-browser-state.json`. It is one of the files copied into running computers.
- `Omnipotent.Tests/Demiurge/BrowserHelper/browser_helper_tests.py <browser-inspect.py> <browser>` runs the helper against a
  real browser and local pages. `BrowserHelperRealBrowserTests` runs it with the other tests where a browser is installed.
