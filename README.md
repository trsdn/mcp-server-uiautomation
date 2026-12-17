# UIAutomationMcp

[![VS Code Marketplace](https://img.shields.io/visual-studio-marketplace/v/trsdn.uia-mcp?label=VS%20Code%20Marketplace)](https://marketplace.visualstudio.com/items?itemName=trsdn.uia-mcp)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-9-blue.svg)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![Platform](https://img.shields.io/badge/platform-Windows-lightgrey.svg)](https://learn.microsoft.com/windows/win32/winauto/entry-uiauto-win32)

Windows UI Automation toolkit with three aligned entry points:
- CLI (`uiamcp`)
- MCP server (`UIAutomationMcp.McpServer`)
- VS Code extension (`uia-mcp`)

## Install

**VS Code extension** (recommended) — install
[`trsdn.uia-mcp`](https://marketplace.visualstudio.com/items?itemName=trsdn.uia-mcp)
from the Marketplace (`code --install-extension trsdn.uia-mcp`), or
install the `UIAutomationMcp-<version>.vsix` from the
[latest release](https://github.com/trsdn/mcp-server-uiautomation/releases/latest).
Self-contained; bundles the MCP server, the CLI, and both agent skills.

**Claude Desktop** — download `uia-mcp-<version>.mcpb` from the latest release and
double-click it.

**npm** — [`uia-mcp`](https://www.npmjs.com/package/uia-mcp) ships the MCP server with
the .NET runtime bundled, so it needs no prerequisites:

```json
{
  "mcpServers": {
    "uia-mcp": { "command": "npx", "args": ["-y", "uia-mcp"] }
  }
}
```

**NuGet .NET tools**

```powershell
dotnet tool install --global UIAutomationMcp.McpServer   # MCP server -> uiamcp-server
dotnet tool install --global UIAutomationMcp.CLI         # CLI        -> uiamcp
```

**Standalone ZIP** — `UIAutomationMcp-MCP-Server-<version>-windows.zip` contains the
self-contained MCP server and CLI; no .NET runtime required.

Requires Windows and an interactive desktop session. UI Automation cannot run headless.

## Lineage

This repository is part of the broader MCP automation lineage and intentionally keeps attribution to earlier work by Stefan Brönner.

It also keeps the historical reference to Excel MCP as a related sibling project in that lineage, even though this repository itself is focused on Windows UI Automation.

## What it does
- boots a typed UI Automation client through `Interop.UIAutomationClient`
- reads rich desktop-root and focused-element metadata, including bounds, runtime IDs, and supported patterns
- resolves elements from native window handles and screen coordinates
- searches UIA trees by name, class name, automation id, framework id, control type, and process id
- enumerates immediate children from raw, control, or content tree views
- enumerates descendants from raw, control, or content tree views
- navigates the UIA tree with raw, control, and content walkers
- supports build-cache requests for inspection, search, and navigation
- reads text, selection, and key pattern states, including caret position, annotation runs such as spelling errors, and the containing document of an inline element
- waits for focus, automation, property-changed, and structure-changed events
- performs common actions such as focus, invoke, set-value, toggle, expand/collapse, selection, window state changes, move/resize, scroll, range-value updates, view switching, docking, realizing virtualized items, and MSAA default actions
- optionally (off by default) uses a decision model — GitHub Copilot or a configured endpoint — to select a UI element for a stated goal or assess an observed UI state
- finds items that a virtualizing list has not materialized yet by asking the container directly, so a search for the 250th row of a 300-row list works without scrolling
- reports drag and drop state (`isGrabbed`, drop effects, grabbed items) so an in-progress drag can be observed, and resolves automation events to readable names such as `Drag_DragStart`
- reads MSAA data through the LegacyIAccessible bridge, so Win32, MFC, and installer windows that expose no native UI Automation provider still report usable names, roles, states, and a runnable default action
- reads tabular controls as a cell matrix with row and column headers
- exposes the same expanded surface through CLI and MCP
- packages the CLI and MCP server inside the VS Code extension

## Decision-assisted CLI and MCP commands

`uiamcp pick` selects from a bounded set of UIA elements for a stated goal. It
only returns a selection by default; `--action` is required to perform an
action. Action execution is limited to a small allow-list and only proceeds
when the selected element is enabled, on-screen, and uniquely re-resolved.

Decisions are **off by default**. Turn them on, off, or point them at
another decision endpoint with `uiamcp decision`:

```powershell
uiamcp decision status                 # current switch, endpoint, escalation and config path
uiamcp decision enable                 # enable choose, pick, verify and run
uiamcp decision disable                # turn them off again
uiamcp decision set --preset luna      # built-in GitHub Copilot presets: ms11 (default) or luna
uiamcp decision set --escalate none    # persisted escalation: auto (default), luna, ms11, none or a model id
uiamcp decision set --endpoint http://localhost:8080/v1/decisions --format decisions --model my-decider --auth none
uiamcp decision set --endpoint https://decide.contoso.com/v1/decisions --format decisions --model my-decider --auth env:DECIDER_TOKEN
uiamcp decision set --help             # all set options; `set` without an option changes nothing
uiamcp decision reset                  # delete the configuration (back to off + ms11 + escalate auto)
```

```powershell
uiamcp pick --goal "Choose the Save button" --root --scope descendants --allow-cloud
uiamcp pick --goal "Save the current document" --root --scope descendants --action invoke --allow-cloud
uiamcp verify --expect "A save confirmation is visible" --root --scope descendants --allow-cloud
```

The configuration lives in `%APPDATA%\uiamcp\decision.json`
(`UIAMCP_DECISION_CONFIG` selects another file); `UIAMCP_DECISIONS=on|off`
overrides the persisted switch for one process or session.

- `--format decisions` sends `{model, input, questions:[…]}` (the
  `/v1/decisions` shape), `--format systemone` sends `{model, state, questions:{…}}`.
  Both answer shapes are accepted.
- `--auth gh` uses `gh auth token` and is only accepted for
  `*.githubcopilot.com` endpoints, so a GitHub token is never sent elsewhere.
  `--auth env:<VARIABLE>` sends the variable's value as a bearer token; the
  token itself is never written to the configuration. `--auth none` sends no
  credentials.
- Plain `http` is only accepted for loopback endpoints.
- `--allow-cloud` is required on every invocation unless the endpoint is
  loopback (`localhost`, `127.0.0.1`, `::1`).
- Per call, `--model ms11|luna` switches to a built-in Copilot preset, and any
  other `--model` value replaces the model id sent to the configured endpoint.
- Escalation: when the fast model is unsure, `choose`, `pick`, `verify` and `run`
  ask a slower model once and report `escalated` and the `model` that answered.
  `--escalate auto|luna|ms11|none|<model>` per call wins over the persisted
  `decision set --escalate`, which defaults to `auto` (Luna behind the System One
  endpoint, otherwise none). `decision status` shows `escalate` (the setting) and
  `escalation` (the resolved model, or null). `verify` re-asks only when
  escalation is set explicitly (`luna`, `ms11` or a model id), never under
  `auto`: in benchmarks Luna turned uncertain checks into wrong `not-verified`
  answers, which make an agent repeat an action that already worked.
- `uiamcp run --help` and `uiamcp decision set --help` print command usage.

`choose` / `uia_choose` lets an agent select an action and target together.
Use a known ID directly when possible. For an ambiguous request, supply the
app and category and either a CLI session or an existing candidate map:

```powershell
$choices = '{"slide":{"s1":"Agenda","s2":"Finanzplanung","s3":"Risiken"}}'
uiamcp choose --app ppt --category slide --goal "Dupliziere die Folie zur Finanzplanung" --choices $choices --allow-cloud
uiamcp choose --app word --category paragraph --session $sessionId --goal "Format the liability paragraph as a heading" --allow-cloud
```

The first example can return `{"slide":"s2","action":"slide.duplicate"}` under
`selections`, not a generated shell command. A low-confidence, missing or
ambiguous answer withholds the entire selection (`outcome: abstained`).
This does **not** edit a document. Recheck the target before a write.

The router reads `list-actions` from the user's global Office CLI and caches
the category until the executable changes. An explicit `--session` reads a
fresh list of Word paragraphs, PowerPoint slides, Excel sheets or Visio pages
(`word/paragraph`, `ppt/slide`, `excel/sheet`, `visio/page`). It returns
1-based indices as strings, or sheet names for Excel. For a large document,
provide a shortlist instead. The model receives the goal, group names and
candidate descriptions, including up to 160 characters of each session
target's name or paragraph text. Session IDs and caller-supplied candidate
keys are not sent. Do not submit sensitive labels. Custom `--choices` can
stand alone: supply up to five named groups of 1-50 ID/label pairs, max
256 characters per label. Use only independent questions about the same
state; do not predict the result of an action that has not happened yet.

MCP exposes `uia_choose` (pass `choices` as an object), `uia_pick` and
`uia_verify` (both require a window `handle`). Use `allowCloud: true` only
with permission. Configuration changes stay CLI-only. `pick` and `verify`
send the goal or expectation and a bounded summary of UIA element metadata
to the configured endpoint. Element names can contain visible UI text; UIA
value-pattern contents and password values are not serialized. A pick is
compared with the threshold using the chosen option's probability (Microsoft
Decision 1.1 reports `confidence` as the margin to the runner-up, which is not
used). Answers below the default threshold of `0.75`, refusals, and ambiguous
element matches do not trigger actions. Use `--threshold`, `--model`,
`--account`, and `--max-results` to tune a request. The GitHub Copilot
decision endpoints are experimental and availability or response formats may
change; errors are surfaced without falling back to a chat model.

Every `pick` and `verify` result carries `timingsMs` (`search`, `decision`,
`resolve`, `action`, `total`), and `element` is the compact element summary
that `find --summary` returns. The GitHub token is fetched while the search is
still running and is reused within a process (a `401` discards it). Before
acting, `pick` re-resolves the chosen element inside its top-level window
instead of searching the whole desktop again, and only falls back to the full
search when that window does not contain it.

### Multi-step journeys: `run` / `uia_run`

For two or more control actions in one window, `run` replaces a `pick` per
step (and the agent turn between them). The caller plans the sub-steps once;
the service then loops locally: read the window and its owned dialog as a
numbered table of actionable controls, ask the decision model which control
performs the current step (or whether it is already satisfied), refuse
duplicate labels, re-observe and re-decide if the screen changed while the
model answered, act after unique re-resolution, and wait until the UI settles.

```powershell
uiamcp -q run --handle <hwnd> --goal "Look up order 4711 and show shipping" `
  --steps '["enter the order number","find the order","show the shipping details"]' `
  --values '{"order":"4711"}' --allow-cloud --compact
```

`--values` names text the run may type; only slot names reach the model.
Without `--steps` the model infers the order from the goal and abstains when
several actions fit equally. Outcomes: `completed`, `abstained`, `stale`,
`stuck` (same action on an unchanged screen), `unstable`, `action-failed`,
`max-steps`. Results include the executed steps, `lastDecision` with the top
alternatives, the final `screen` (window title and visible texts) and
`timingsMs` including `perDecision`. Measured on a WinForms test window with
four steps: 2.9 s with a warm service (about 225 ms per decision), versus
6.2 s of tool time for four separate `pick` calls plus four agent turns.

### Web pages

Browser automation moved to its own server, [mcp-server-edge](../mcp-server-edge) (`edgecli` / `mcp-edge`):
the same plan loop over the DevTools protocol in the agent's own Edge session, with a visible/headless
switch and handover to the user. UIA stays focused on Windows UI Automation (COM).

## Faster searches and batching

- `find --summary` returns identity, state, bounds and available patterns,
  fetched in one cached round trip per element instead of one cross-process
  call per property. Prefer it whenever you do not need pattern state.
- Searches from the desktop (`--root`, or no origin) with `--scope subtree` or
  `descendants` run one search per top-level window in parallel. Results and
  their order are the same as a sequential search; large result sets come back
  about twice as fast. `UIAMCP_PARALLEL_SEARCH=off` restores the sequential
  search.
- Start from the narrowest origin you know (`--handle`, `--focused`,
  `--x/--y`): a single window takes tens of milliseconds, the whole desktop
  several hundred.
- `uiamcp batch` runs many commands in one process, which saves the process
  start and UI Automation setup (about 250–300 ms per command):

```powershell
@'
{"command":"find","args":{"automation-id":"StartButton","summary":true}}
{"command":"find","args":{"root":true,"scope":"children","summary":true}}
{"command":"action focus","args":["--automation-id","SearchBox"]}
'@ | uiamcp batch --input - --stop-on-error
```

  Input is a JSON array or NDJSON. `args` is a token array or an object
  (`true` adds a flag, `false`/`null` omit it); positionals go in `command`.
  Each entry prints one compact line with `index`, `command`, `success`,
  `result` or `error`, and `elapsedMs`; the exit code is 1 if any entry failed.

## Background service

Single CLI calls also avoid most of that setup: commands run in a per-user
background service that keeps .NET and UI Automation loaded.

- The first call starts the service and still runs itself. Later calls hand
  their arguments, working directory, environment and standard input to the
  service and print its stdout, stderr and exit code unchanged.
- The service stops after 15 idle minutes (`UIAMCP_DAEMON_IDLE_MINUTES`,
  1–1440). `UIAMCP_DAEMON=off` runs every command in its own process.
- `help`, `--help` and `--version` always run in the calling process, and so
  does everything in elevated, UIAccess or low-integrity processes, because
  their UI Automation rights differ from the service's.
- A different build, desktop, or setting that the service reads only once
  (such as `UIAMCP_PARALLEL_SEARCH`, `PATH`, proxy, `GH_*` or `DOTNET_*`
  variables) gets its own service instead of a mismatched one.
- Ctrl+C ends the waiting client but not a command that is already running in
  the service.

```powershell
uiamcp service status          # this user's services and whether this configuration has one
uiamcp service start           # start one now; --idle-minutes <n>
uiamcp service stop            # stop all of this user's services
uiamcp service run             # run the service in the foreground
```

Stop the service (`uiamcp service stop`) before updating or rebuilding the
CLI; it keeps the installed files open.

The pipe's access control restricts connections to the current user, and its
name is derived from the user, logon session and desktop.

To install the CLI from a checkout without publishing it, precompiled
(ReadyToRun) for this machine, plus the optional NativeAOT `uiamcp-fast` command:

```powershell
.\scripts\install-local.ps1 -Version 1.0.1-local.9
```

`uiamcp-fast` is a native, machine-specific client for calls to an already-running
service. It falls back to the regular `uiamcp` command when the service is absent,
disabled, or the invocation is not eligible. The regular `uiamcp` command and
published .NET tool remain unchanged; `uiamcp-fast` is installed locally by this
script and requires no .NET startup.
When a daemon connection closes before accepting a request, redirected batch input
is passed to the managed fallback instead of being lost. After acceptance, a lost
connection fails the command rather than replaying it. Set
`UIAMCP_FAST_DIAGNOSTICS=1` to write the selected route (`daemon` or `managed`) to
stderr; diagnostics are off by default and do not include arguments or input.

## Repository layout
- `src\UIAutomationMcp.ComInterop`
- `src\UIAutomationMcp.Service`
- `src\UIAutomationMcp.CLI`
- `src\UIAutomationMcp.CLI.Native` — optional .NET 10 NativeAOT client
- `src\UIAutomationMcp.McpServer`
- `src\UIAutomationMcp.Smoke`
- `vscode-extension`
- `mcpb` — Claude Desktop bundle sources and build script
- `skills` — agent skills for `uia-cli` and `uia-mcp`

## Build and validate
```powershell
dotnet build .\UIAutomationMcp.sln -c Release
.\src\UIAutomationMcp.Smoke\bin\Release\net9.0-windows\UIAutomationMcp.Smoke.exe
.\src\UIAutomationMcp.CLI\bin\Release\net9.0-windows\uiamcp.exe inspect --root --cache
.\src\UIAutomationMcp.CLI\bin\Release\net9.0-windows\uiamcp.exe find --focused --scope children --max-results 10 --cache
.\src\UIAutomationMcp.CLI\bin\Release\net9.0-windows\uiamcp.exe children --focused --view raw --max-results 10
.\src\UIAutomationMcp.CLI\bin\Release\net9.0-windows\uiamcp.exe descendants --focused --view raw --max-results 25
.\src\UIAutomationMcp.CLI\bin\Release\net9.0-windows\uiamcp.exe wait-event --event-kind focus --timeout-ms 500
.\src\UIAutomationMcp.CLI\bin\Release\net9.0-windows\uiamcp.exe action focus --focused
```

## Related docs
- [UI Automation COM Reference](docs/UIAUTOMATION-COM-REFERENCE.md)
- [Installation Guide](docs/INSTALLATION.md)
- [Development Workflow](docs/DEVELOPMENT.md)
- [Contributing](docs/CONTRIBUTING.md)

