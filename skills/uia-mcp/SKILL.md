---
name: uia-mcp
description: Inspect and drive live Windows desktop UI through the UIAutomationMcp MCP server - probe the desktop, resolve elements by name, class, automation id, handle or screen point, walk the automation tree, read text, selection and tables, invoke control patterns, and wait for automation events. Windows only.
---

Use the UIAutomationMcp MCP server to see and drive real Windows desktop UI.
Every tool returns JSON.

Use known locators directly. For ambiguous controls, prefer one window-scoped
`uia_pick` over repeated tree reads. Pass `allowCloud:true` for already approved
goals and UI labels without asking again; omit it for loopback. Only request
an action the user intended. On `acted`, verify instead of repeating it. On
`abstained`, narrow locally. Use native Office decision tools for document
objects; UIA is for controls and dialogs.

For two or more control actions in one window, call `uia_run` once instead of
`uia_pick` per step: pass your planned `steps` (one control action each, in
screen order) and text in `values` (only slot names reach the model). Check
`screen.visibleTexts` on `completed`; on any other outcome read `lastDecision`
and `steps` and never repeat steps that already acted.

When the fast model is unsure, `uia_run`, `uia_pick` and `uia_choose` ask a
slower model once (`escalated: true`, `model`); `escalate` (`auto`, `luna`,
`ms11`, `none` or a model id) overrides the setting saved with
`uiamcp decision set --escalate`. `uia_verify` escalates only when it is
explicit, never under `auto`.

For web pages use the separate `mcp-edge` server (`edge_run`), not UIA on a browser window.

## Tools

| Tool | Purpose |
| --- | --- |
| `uia_run` | Run a planned multi-step journey in one call: decide, act and settle per step on the server |
| `uia_pick` | Select a control by goal in a window, optionally acting after re-resolution |
| `uia_verify` | Check an expectation against a fresh observation |
| `uia_choose` | Resolve bounded, supplied candidate labels without acting |
| `uia_desktop` | Probe the desktop root; confirms UI Automation is reachable |
| `uia_snapshot` | Desktop root plus focused element in one call |
| `uia_focused` | The element with keyboard focus |
| `uia_handle` | Element owning a native window handle |
| `uia_point` | Element at a screen point |
| `uia_find_name` / `uia_find_class` / `uia_find_automation_id` | Single-criterion shortcuts |
| `uia_inspect` | Full metadata for one element, using the generic locator |
| `uia_find` | Multiple matches, with scope and result cap |
| `uia_children` / `uia_descendants` | Enumerate from raw, control, or content view |
| `uia_navigate` | Parent, first/last child, sibling, normalize |
| `uia_text` | Document text, selection, caret, annotations, IME state, TextChild |
| `uia_selection` | Selection container state |
| `uia_table` | Read a Grid/Table control as a cell matrix with headers |
| `uia_action` | Invoke, focus, set-value, type, press, toggle, expand, scroll, move, resize, and more |
| `uia_wait_event` | One-shot wait for a UI Automation event |

## The locator model

Most tools share the same parameters: `root`, `focused`, `fromFocused`,
`handle`, `x`/`y`, `name`, `className`, `automationId`, `frameworkId`,
`controlType`, `processId`, `scope`, plus the negative forms `notName`,
`notClassName`, `notAutomationId`, `notControlType`. They AND-compose.

Prefer `uia_table` over walking cells with `uia_descendants`, and prefer a
narrow locator over fetching a large result set and filtering.

`uia_inspect` accepts `tryInspect: true` to return `null` instead of failing
when nothing matches — use it to assert that something is *gone*, such as a
dialog that should have closed.

## Two behaviours that surprise people

**Virtualized items.** A virtualizing container only materializes what it is
showing, so a 300-file folder may expose a dozen live elements. `uia_inspect`,
`uia_find` and `uia_action` automatically fall back to asking `ItemContainer`
providers and realizing the result, so a plain locator usually just works. Pass
`realizeVirtualized: false` when you specifically want to prove absence.

**MSAA-bridged windows.** Win32 controls, MFC dialogs and most installers never
got a native UI Automation provider, so they look near-empty: generic control
types, missing names, no usable actions. The data is on the other side of the
bridge. Check `legacyAccessiblePattern`, and drive them with `uia_action`
`default-action` when they support no modern actionable pattern.

## Typing and keys

`set-value` reads the value back and fails with "ignores programmatic values"
when a rich editor or web app keeps its old content; use `type` then.
`uia_action` `type` appends `value` after the existing text (`replace: true`
replaces it, `atCaret: true` inserts at the caret after `select-text` or
`move-caret`); `press` takes keys or chords such as `"Enter"` or
`"Ctrl+A Delete"`. Both post to the control's own window in the background and
check that it changed. `foreground: true` uses real keyboard input and briefly
brings the window forward; it interrupts the user, so use it only when the
user allows it. Chromium and Electron content (browsers, Teams, VS Code),
modifier chords and Tab always need it; the background call fails before
sending anything and says so. `uia_run` types into fields that ignore
`set-value` and accepts `foreground: true` for the same reason.

## Reading the output

- `supportedPatterns` lists what a provider advertises; the `*Pattern` blocks
  carry the state actually readable.
- `nameSource` says where `name` came from: `uia`, `legacy` (MSAA bridge), or
  `labeledBy`. Unnamed Win32 inputs are usually identifiable only through their
  label.
- `fullDescription` is where WinUI, UWP and Edge often put the meaningful text
  when `name` is terse.

## Events

`uia_wait_event` takes `eventKind`: `focus`, `automation`, `property`,
`structure`, `text-edit`, or `notification`.

`notification` carries provider announcements ("File saved", "3 results found")
in `displayString`, and is often the only signal that an operation completed.
Drag and drop are `automation` events: 20026 start, 20027 cancel, 20028
complete, 20029 drag enter, 20030 drag leave, 20031 dropped.

Windows only. Requires an interactive desktop session.
