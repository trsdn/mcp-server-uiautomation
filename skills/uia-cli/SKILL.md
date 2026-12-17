---
name: uia-cli
description: Inspect and drive live Windows desktop UI from the terminal with the uiamcp CLI - probe the desktop, find elements by name, class, automation id or screen point, walk the automation tree, read text, selection and tables, invoke control patterns, wait for automation events, and optionally use decision models to select elements or verify UI state. Windows only.
---

Use `uiamcp` when you need to see or drive real desktop UI from a terminal.
Everything prints JSON on stdout; errors go to stderr with a non-zero exit code.
If the local NativeAOT `uiamcp-fast` command is installed, it can replace `uiamcp`
for repeated calls while the background service is running; otherwise use `uiamcp`.

## Start here

```powershell
uiamcp desktop      # is UI Automation reachable at all
uiamcp focused      # what has keyboard focus right now
uiamcp snapshot     # desktop root plus focused element
```

Single-criterion shortcuts, when you only need the first match:

```powershell
uiamcp find-name "Calculator"
uiamcp find-class "Notepad"
uiamcp find-automation-id "SearchBox"
uiamcp handle --handle 0x1234
uiamcp point --x 400 --y 300
```

For anything more specific, use `inspect` or `find` with the locator flags
below — they compose, and the shortcuts do not.

## Locator flags

Almost every command takes the same locator. Combine flags to narrow; they are
AND-composed.

| Flag | Selects |
| --- | --- |
| `--root` | the desktop root |
| `--focused` | the focused element |
| `--from-focused` | search starting at the focused element |
| `--handle <hwnd>` | element owning a native window handle |
| `--x <x> --y <y>` | element at a screen point |
| `--name <text>` | by name |
| `--class <class>` | by class name |
| `--automation-id <id>` | by automation id |
| `--framework-id <id>` | by framework (Win32, WPF, XAML, Chrome) |
| `--control-type <id>` | by control type id (50000 Button, 50004 Edit, 50032 Window) |
| `--process-id <pid>` | by owning process |
| `--not-name`, `--not-class`, `--not-automation-id`, `--not-control-type` | exclude matches |
| `--scope <element\|children\|descendants\|subtree>` | search depth |
| `--no-virtualized` | do not ask ItemContainer providers for unmaterialized items |
| `--cache`, `--cache-scope`, `--cache-view` | build-cache request |

## Finding and walking

```powershell
uiamcp find --root --control-type 50000 --max-results 50      # all buttons
uiamcp find --root --class Shell_TrayWnd --not-name "Taskbar" # exclusions
uiamcp inspect --name "Save" --try                            # null + exit 0 if absent
uiamcp children --handle 0x1234 --view control
uiamcp descendants --focused --view raw --max-results 100
uiamcp navigate --focused --direction parent
```

`inspect --try` is how you assert something is *gone*: it returns `null` and
exits 0 instead of failing. Pair it with `--no-virtualized` when you need to
prove an item does not exist rather than merely being unmaterialized.

## Going fast

- Add `--summary` to `find` when you only need identity, state, bounds and
  pattern names: one cached round trip per element instead of one call per
  property.
- Start from the narrowest origin you know (`--handle`, `--focused`, a point).
  One window answers in tens of milliseconds, the whole desktop in hundreds.
  Desktop-wide searches already run per top-level window in parallel
  (`UIAMCP_PARALLEL_SEARCH=off` disables that).
- For three or more commands, use `batch` — one process, one compact JSON line
  per entry, exit 1 if any entry failed:

```powershell
@'
{"command":"find","args":{"automation-id":"StartButton","summary":true}}
{"command":"find","args":{"root":true,"scope":"children","summary":true}}
'@ | uiamcp batch --input - --stop-on-error
```

`args` is a token array or an object (`true` adds a flag); positionals go in
`command`, e.g. `{"command":"action invoke","args":{"name":"OK"}}`.

Single calls are already served by a background service that the first call
starts; output and exit codes are the same as without it. `uiamcp service
status` shows it. Do not stop or disable it (`service stop`,
`UIAMCP_DAEMON=off`) unless a command misbehaves or the CLI is being updated.

## Reading content

```powershell
uiamcp text --focused        # document text, selection, caret, annotations, IME state
uiamcp selection --focused   # selection container state
uiamcp table --root --class UIItemsView --max-rows 20 --max-columns 4
```

`table` reads a Grid/Table control as a cell matrix with headers, so you do not
have to walk descendants and reconstruct coordinates. Cells the provider cannot
realize come back with `isUnavailable: true` rather than aborting the read.

## Acting

```powershell
uiamcp action invoke --name "OK"
uiamcp action set-value "hello" --automation-id "SearchBox"
uiamcp action type " world" --automation-id "SearchBox"
uiamcp action press "Enter" --automation-id "SearchBox"
uiamcp action toggle --name "Show hidden files"
uiamcp action expand --name "Documents"
uiamcp action select --name "Report 0350"
uiamcp action maximize --handle 0x1234
uiamcp action move 100 200 --name "Calculator"
uiamcp action rotate 90 --name "Canvas"
uiamcp action scroll-percent 0 50 --class "ScrollViewer"
uiamcp action scroll-into-view --name "Report 0350"
uiamcp action realize --name "Report 0350"
uiamcp action default-action --name "Select"
```

For ambiguous targets or lightweight post-action checks, the CLI also has
decision-assisted commands. They are off until the user turns them on with
`uiamcp decision enable`; `uiamcp decision status` shows the switch, the
configured endpoint and the escalation (`escalate` setting, resolved
`escalation` model). Do not enable, disable, or change the endpoint or
escalation (`uiamcp decision set|reset`) unless the user asks for it.
`pick`, `verify`, `choose` and `run` take `--escalate auto|luna|ms11|none|<model>`
per call; the result reports `escalated` and the `model` that answered. `verify`
escalates only when escalation is explicit, never under `auto`.
`uiamcp run --help` lists every `run` option.

```powershell
uiamcp decision status
uiamcp pick --goal "Choose the Save button" --handle <hwnd> --scope descendants --allow-cloud
uiamcp verify --expect "A save confirmation is visible" --handle <hwnd> --scope descendants --allow-cloud
```

For journeys of two or more control actions in one window, use one `run`
instead of a `pick` per step. Plan the sub-steps (one control action each, in
screen order) and pass them with `--steps`; the decision model then only maps
each step to a control while the service acts and waits for the UI to settle.
Text to type goes in `--values`; only slot names reach the model. Check
`screen.visibleTexts` on `completed`; on `abstained`, `stale` or `stuck` read
`lastDecision` and `steps` and never repeat steps that already acted.

```powershell
uiamcp -q run --handle <hwnd> --goal "Look up order 4711 and show shipping" `
  --steps '["enter the order number","find the order","show the shipping details"]' `
  --values '{"order":"4711"}' --allow-cloud --compact
```

Use known IDs directly. For ambiguous controls, prefer one window-scoped `pick`
to repeated tree reads. Use `choose` for existing candidate labels. For Office

For web pages use `edgecli` (mcp-server-edge), not UIA on a browser window. Use `choose` for existing candidate labels. For Office
objects use the native product's decision command, not UIA. On `abstained`,
narrow locally. If `pick --action` returns `acted`, verify rather than repeating
the action. For already approved goals and UI labels, supply the cloud flag
yourself on each call without asking again within the same scope.

These commands send the stated goal or expectation and bounded UIA metadata to
the configured decision endpoint (GitHub Copilot by default); require
`--allow-cloud` every time unless the endpoint is loopback. Element names can
contain visible text, while value-pattern contents and password values are not
sent. Use them only when the user has authorized sending this UI context. `pick`
defaults to selection-only; actions need an explicit `--action`, a chosen-option
probability at or above `0.75`, and a unique, enabled, on-screen target.
Otherwise it abstains or returns the selection without acting. Prefer
deterministic locators and local `uiamcp action` when they suffice. Results
include `timingsMs` (search, decision, resolve, action, total) so you can see
where the time went.

Full verb list: `focus`, `invoke`, `set-value`, `type`, `press`, `expand`,
`collapse`, `toggle`, `select`, `add-to-selection`, `remove-from-selection`,
`maximize`, `minimize`, `restore`, `close`, `move`, `resize`, `rotate`,
`scroll`, `scroll-percent`, `scroll-into-view`, `select-text`, `move-caret`,
`scroll-text-into-view`, `set-range-value`, `set-view`, `dock`, `realize`,
`default-action`.

### Keyboard

`set-value` reads the value back and fails with "ignores programmatic values"
when a rich editor or web app keeps its old content. Then type instead:

- `type <text>` appends after the existing text; `--replace` replaces it,
  `--at-caret` inserts at the caret or selection (after `select-text` or
  `move-caret`). A real line break is Enter and a real tab is Tab: in
  PowerShell write ``"line1`nline2"``. The CLI types a backslash-n literally,
  so Windows paths such as `C:\new\table` stay intact; MCP JSON `\n` is a line
  break. Only the text before the first Enter or Tab is checked, and the rest
  is sent only after it arrived, so a submit never follows text that was lost.
- With `--foreground`, `--replace` and the default append need a text field
  under keyboard focus. In grids and lists Ctrl+A and Ctrl+End move between
  cells or items, so the call fails before sending a key; use `--at-caret`
  there. Classic Win32 edit controls get their selection by message, because
  they ignore Ctrl+A.
- `press <keys>` presses keys or chords: `"Enter"`, `"Ctrl+A Delete"`,
  `"Shift+Tab"`, `F1`-`F24`.
- Both run in the background by default: keys are posted to the control's own
  window and the foreground stays untouched. Each call checks that the control
  changed and says so when it did not.
- `--foreground` uses real keyboard input: the window comes forward, the
  element is focused, the keys are sent and the previous window is restored.
  It interrupts the user, so use it only when the user allows it. Chromium and
  Electron content (browsers, Teams, VS Code, Scout), modifier chords, Tab and
  elements without a window of their own always need it; the background call
  fails before sending anything and says so.
- In `run`, a field that ignores `set-value` is typed into with `--replace`;
  pass `--foreground` to `run` to allow that typing to use real keys.

Two that are easy to miss:

- **`default-action`** drives Win32 and MFC controls that expose no modern
  actionable pattern, through the MSAA bridge. When `invoke` fails on a bridged
  element, the error points here.
- **`realize` then `scroll-into-view`** reaches items a virtualizing container
  has not materialized. Element lookup already falls back to `ItemContainer`
  automatically, so try the plain locator first.

## Waiting for events

```powershell
uiamcp wait-event --event-kind focus --timeout-ms 5000
uiamcp wait-event --event-kind notification --root --timeout-ms 10000
uiamcp wait-event --event-kind property --property-id 30013 --focused
uiamcp wait-event --event-kind structure --root
uiamcp wait-event --event-kind text-edit --focused
uiamcp wait-event --event-kind automation --event-id 20028 --root   # drag complete
```

`notification` carries provider announcements ("File saved", "3 results found")
in `displayString`, and is often the only signal that an operation finished.

Drag and drop are automation events: 20026 start, 20027 cancel, 20028 complete,
20029 drag enter, 20030 drag leave, 20031 dropped.

## Reading the output

- `supportedPatterns` lists what a provider advertises; the `*Pattern` blocks
  carry the state this tool can actually read.
- `nameSource` says where `name` came from: `uia`, `legacy` (MSAA bridge), or
  `labeledBy` (the labelling element). Unnamed Win32 inputs are usually
  identifiable only through `labeledBy`.
- `fullDescription` is where WinUI, UWP and Edge often put the meaningful text
  when `name` is terse.

Windows only. Requires an interactive desktop session.
