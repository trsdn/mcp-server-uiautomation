# Security Notes

UIAutomationMcp inspects live desktop UI on Windows. Treat it as a local automation tool with access to whatever applications your current user can see.

## Reporting
If you discover a vulnerability, report it privately to the project maintainer instead of opening a public issue with exploit details.

## Key considerations
- The tool can read metadata from live windows and controls visible to the current desktop session.
- Run it only in trusted environments.
- Avoid capturing or sharing sensitive UI output from business applications.
- Review logs, examples, and test artifacts before publishing them.
- Keep dependencies and packaged binaries up to date.

## Operational guidance
- Use the least-privileged Windows account that still allows the automation scenario you need.
- Close or hide unrelated sensitive applications before running broad UI inspections.
- Be careful when storing snapshots that may include application titles or control names.

## Optional decision models
- `choose`, `pick` and `verify` and their MCP equivalents share the decision switch.
  For non-loopback endpoints they also require per-call cloud consent. Only grant
  it for approved data. Goals, window labels, command names, document names and
  paragraph excerpts can all contain sensitive information.
- `choose` never executes its answer. Verify the original target again before a
  write. `pick` can execute an explicitly requested action; omit it for selection only.

## CLI background service
- The CLI runs commands in a background service of the current user (`uiamcp service`).
  Its named pipe access control admits only that user, and the pipe name is derived from
  the user SID, logon session and desktop.
- Only medium-integrity processes without UIAccess use it. Elevated, UIAccess and
  low-integrity processes run every command themselves, so no command crosses an
  integrity boundary.
- Set `UIAMCP_DAEMON=off` to run every command in its own process.

