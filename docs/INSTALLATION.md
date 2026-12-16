# Installation Guide - UIAutomationMcp

UIAutomationMcp is a Windows-only project for live desktop inspection through Windows UI Automation.

## Requirements
- Windows 10 or later
- .NET 9 SDK/runtime for local builds
- .NET 10 SDK and Visual C++ build tools when building the NativeAOT `uiamcp-fast` client
- access to the target desktop application you want to inspect

## Build from source

```powershell
git clone https://github.com/trsdn/mcp-server-uiautomation.git
cd mcp-server-uiautomation
dotnet build UIAutomationMcp.sln
```

## CLI
Run the CLI directly from source:

```powershell
dotnet run --project src\UIAutomationMcp.CLI\UIAutomationMcp.CLI.csproj -- desktop
```

Or install it from the checkout as the global `uiamcp` tool, precompiled
(ReadyToRun) for this machine, plus the optional NativeAOT `uiamcp-fast` command,
without publishing a package. The script stops a running `uiamcp service` first;
`-NoReadyToRun` builds the portable managed package.

```powershell
.\scripts\install-local.ps1 -Version 1.0.1-local.9
```

`uiamcp-fast` is an opt-in native client for a running background service. It
falls back to `uiamcp` when no compatible service is available. It is built for
the current Windows architecture and is not included in the published .NET tool.
If it buffers redirected batch stdin for a daemon request that is not accepted,
the exact text is forwarded to the managed fallback as BOM-free UTF-8. Once the
daemon accepts a request, a subsequent connection loss is reported as failure
instead of replaying the command. Set `UIAMCP_FAST_DIAGNOSTICS=1` to report the
actual selected route to stderr; it is silent by default and does not print
arguments or stdin.

## MCP server
Run the MCP server from source:

```powershell
dotnet run --project src\UIAutomationMcp.McpServer\UIAutomationMcp.McpServer.csproj
```

## VS Code extension
The extension lives in `vscode-extension` and bundles the UIAutomationMcp CLI and MCP server during packaging.

```powershell
Set-Location vscode-extension
npm install
npm run package
```

## Example MCP configuration
Use the samples in `examples\mcp-configs\` and replace the placeholder path with your local `UIAutomationMcp.McpServer.exe`.

## Project lineage

UIAutomationMcp is its own Windows UI Automation project, but it intentionally keeps visible lineage to Stefan Brönner's earlier MCP automation work and the adjacent Excel MCP family.

