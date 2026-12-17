---
mcp-name: io.github.trsdn/mcp-server-uiautomation
---

# UIAutomationMcp MCP Server

Windows UI Automation MCP server for AI assistants. Inspect the live desktop, look up
elements, walk the automation tree, read text and selection, drive control patterns, and
wait for automation events — all over the Model Context Protocol.

**Windows only.** Requires an interactive desktop session.

## Install

```powershell
dotnet tool install --global UIAutomationMcp.McpServer
```

Or run it without installing anything, with the .NET runtime bundled:

```powershell
npx -y uia-mcp
```

## Configure

### VS Code / GitHub Copilot

```json
{
  "servers": {
    "uia-mcp": {
      "type": "stdio",
      "command": "uiamcp-server"
    }
  }
}
```

### Claude Desktop

```json
{
  "mcpServers": {
    "uia-mcp": {
      "command": "uiamcp-server"
    }
  }
}
```

### npx (no install)

```json
{
  "mcpServers": {
    "uia-mcp": {
      "command": "npx",
      "args": ["-y", "uia-mcp"]
    }
  }
}
```

## Tools

| Tool | Purpose |
| --- | --- |
| `uia_choose` | Choose an Office action and target or multiple named candidates in one model request; never executes |
| `uia_pick` | Find a control in a window by goal and optionally perform an explicitly requested action after re-resolution |
| `uia_run` | Run a planned multi-step journey (observe, decide, act, settle per step) in one call; text slots never reach the model |
| `uia_verify` | Check an expectation against a fresh window observation |
| `uia_desktop` | Probe the UI Automation root and COM bootstrap |
| `uia_snapshot` | Capture a snapshot of the current desktop state |
| `uia_focused` | Inspect the currently focused element |
| `uia_handle` | Resolve an element from a window handle |
| `uia_point` | Resolve the element at a screen coordinate |
| `uia_find_name` | Find the first descendant by name |
| `uia_find_class` | Find the first descendant by class name |
| `uia_find_automation_id` | Find the first descendant by automation id |
| `uia_inspect` | Inspect a single element resolved by a locator |
| `uia_find` | Find all elements matching a search request |
| `uia_children` | List direct children of an element |
| `uia_descendants` | List descendants of an element |
| `uia_navigate` | Walk parent, child, and sibling relationships |
| `uia_text` | Read text content, caret, annotations, TextChild container, and IME composition state |
| `uia_selection` | Read selection state via the Selection pattern |
| `uia_table` | Read a Grid/Table control as a cell matrix with headers |
| `uia_action` | Invoke, focus, set-value, type, press, toggle, expand, scroll, resize, and more |
| `uia_wait_event` | Wait for focus, property, structure, automation, or text-edit events |

Decision tools are disabled by default. Configure with `uiamcp decision status`,
`uiamcp decision enable`, `uiamcp decision disable` or `uiamcp decision set`
(for example `--escalate none`). Non-loopback models
require `allowCloud: true` per request. Only grant it when authorized to
share the goal, UI labels and any document excerpts. `uia_choose`, `uia_pick`,
`uia_verify` and `uia_run` take an optional `escalate` (`auto`, `luna`, `ms11`,
`none` or a model id) that overrides the persisted setting; `uia_verify` only
escalates when it is explicit, never under `auto`. Example `uia_choose` input:

```json
{"app":"ppt","category":"slide","goal":"Duplicate the budget slide","choices":{"slide":{"s1":"Agenda","s2":"Budget"}}}
```

Alternatively pass `session` for a live Office **CLI** session rather than
`choices`. Supported pairs: word/paragraph, ppt/slide, excel/sheet, visio/page.
Check `outcome` before using `selections`; never treat abstention as a match.

## Requirements

- Windows
- .NET 9 Runtime or SDK
- An interactive desktop session (UI Automation cannot run headless)

## Links

- [GitHub Repository](https://github.com/trsdn/mcp-server-uiautomation)
- [Changelog](https://github.com/trsdn/mcp-server-uiautomation/blob/main/CHANGELOG.md)
- [Issues](https://github.com/trsdn/mcp-server-uiautomation/issues)

## License

MIT
