# UI Automation CLI

Use the bundled `uiamcp.exe` CLI when a direct terminal workflow is more convenient than MCP.

Use a known locator directly. For two or more control actions in one window use one `uiamcp.exe run --handle <hwnd> --goal "<goal>" --steps '[...]' [--values '{...}']` instead of a `pick` per step; check `screen.visibleTexts`, never repeat acted steps. For a single ambiguous control prefer `uiamcp.exe pick --handle <hwnd> --goal "<goal>"` when enabled. Add `--allow-cloud` for already approved UI labels and goals without asking again; omit for loopback. On `abstained`, narrow locally. On `acted`, verify, never replay. Use native Office commands for document objects. `uiamcp.exe run --help` lists the run options; `--escalate auto|luna|ms11|none|<model>` overrides `uiamcp.exe decision set --escalate`, and `verify` escalates only when it is explicit, never under `auto`.

Example commands:

- `uiamcp.exe desktop`
- `uiamcp.exe focused`
- `uiamcp.exe inspect --focused --cache`
- `uiamcp.exe find --root --name "<name>" --max-results 10`
- `uiamcp.exe navigate --focused --direction parent`
- `uiamcp.exe text --focused`
- `uiamcp.exe selection --focused`
- `uiamcp.exe wait-event --event-kind focus --timeout-ms 500`
- `uiamcp.exe action invoke --focused`
- `uiamcp.exe action type " more text" --automation-id "<id>"`
- `uiamcp.exe action press "Enter" --automation-id "<id>"`

`set-value` reads the value back and fails when a rich editor ignores it; then use `action type` (appends; `--replace` replaces, `--at-caret` inserts at the caret). `type` and `press` post to the control's window in the background; `--foreground` sends real keys and briefly brings the window forward, so use it only with the user's consent. Chromium/Electron content, modifier chords and Tab need `--foreground`. The CLI types `\n` literally; a real line break (PowerShell ``"`n"``) is Enter.

Use the CLI for:

- direct terminal inspection and search
- cache-aware locator workflows
- quick event waiting and debugging
- running supported UI actions against the located element

For web pages use the separate Edge server (`edgecli` / `mcp-edge`), not UIA on a browser window.
