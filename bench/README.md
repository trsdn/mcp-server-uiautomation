# UI Automation journey benchmark

`uia_bench.py` compares `uiamcp run` (the agent plans once, decision models pick each control) with a Luna-only
tool loop (Luna observes and picks the next action after every step). Each run starts the small WinForms fixture
`runloop-fixture.ps1`, performs the same four-step order lookup and checks the fixture's status label
independently. The fixture window never takes focus (`WS_EX_NOACTIVATE`), so other desktop work is not disturbed.

```powershell
gh auth login          # the script uses `gh auth token` for api.githubcopilot.com
uiamcp decision enable
python uia_bench.py --reps 2 --approaches "run:ms11:auto,luna-only"
```

Approaches are `run:<model>:<escalate>` (model `ms11`, `microsoft-decision-1` or `luna`; escalate `auto`, `none`
or a model) and `luna-only`.

Measured on 2026-12-15 (warm service): `uiamcp run` finished the journey in about 3 s with one large-model call
(the plan); the Luna-only loop needed about 10 s and one large-model call per step.

## Matched .NET 10 client comparison

The earlier installed-tool comparison used different .NET versions and different client
projects. It did not isolate NativeAOT. These new measurements (2026-12-16) use the same
`UIAutomationMcp.CLI.Native` project at `75693eba` for every C# column. The pre-publish
assemblies were byte-identical (SHA-256 `681DCBF3D4CBAFF0C2F26FA5BA71D058D6DF66BD2A7AF90E7C36DAC5ECD68EF2`).

**Compare the first two columns for the AOT effect.** Both used SDK 10.0.405, .NET 10.0.16,
`net10.0-windows`, Release, `win-x64`, self-contained, full trimming, optimization on and
ReadyToRun off. Only `PublishAot` changed. Shared JIT is a separate packaging reference:
the same program using the installed .NET 10.0.16 runtime without trimming. Rust 1.100.1
MSVC is a protocol-v2 client prototype, not a port of the service or a production fallback.

| Median / p95 in ms, 48 rounds | Bundled JIT | NativeAOT | Shared JIT | Rust | Rust faster than AOT |
|---|---:|---:|---:|---:|---:|
| Empty executable, start through exit | 397.53 / 422.42 | 86.23 / 113.90 | 167.28 / 183.83 | 66.96 / 81.09 | 47/48 |
| One `find --handle <hwnd> --scope descendants --summary --compact` | 721.89 / 836.19 | 189.99 / 222.99 | 327.31 / 383.27 | 159.47 / 186.06 | 47/48 |
| Five steps, five processes | 3551.64 / 3778.28 | 934.27 / 1052.01 | 1618.92 / 1796.03 | 778.85 / 902.56 | 48/48 |
| Same five steps in one `batch` | 1005.74 / 1190.30 | 483.66 / 565.89 | 634.05 / 819.08 | 462.07 / 555.71 | 40/48 |

Each of two isolated desktop runs used one `runloop-fixture.ps1` instance and one
warmed service verified to be running on .NET 10.0.16. After one excluded warm-up per
client and scenario, each run used all 24 client orders once per scenario. The first
row measures empty programs only. All other timings include process startup, the
request and response, output and exit. The five-process figure sums the five calls.
No model calls or outlier exclusions. The journey entered an order number, invoked Find
order, opened shipping details, checked the result via `find`, and reset the field.
We compared the 14-element single-read output and all five JSON results excluding batch
timing metadata. We verified the service PID, exact request counts (700 per run including
warm-ups) and no managed fallback.

NativeAOT beat the matched bundled JIT in all 48 rounds per scenario. For one read it
cut median time by 74% versus bundled JIT, but by 42% versus shared JIT. Packaging matters.
Rust saved another 155 ms versus NativeAOT for five launches, or 22 ms for a single batch.
Batching alone saved 451 ms on NativeAOT. These results measure clients on this machine,
not the performance of a different UIA service implementation.

### Keeping the client and UIA references alive (experimental)

The daemon already stays up. This test also kept the **caller** alive over stdio,
still reconnecting to the daemon for every request. With the unmodified daemon, the
median for five separate commands fell from 934.04 to 404.28 ms for NativeAOT and
from 797.82 to 404.33 ms for Rust. The first read including process start took
211.12 / 188.58 ms for NativeAOT and 185.74 / 155.74 ms for Rust in the two runs.
These are client prototypes, not a new installed CLI mode or MCP transport timings.

In a separate service experiment, retaining an STA thread and UIA object reduced
the five-step batch median from 423.52 to 403.26 ms. Retaining the window alone
added little in the next experiment, but keeping live references to the two stable
controls reduced the median from 417.88 (window only) to 323.01 ms (45/48 wins).
Compare within experiments, not across runs with different system load.

The final comparison below used **one Rust binary** and one instrumented daemon per
run, with a fresh STA and UIA object per operation as the baseline. The other path
retained the STA, UIA object, window, order field and Find button. It checked the
window handle and process, and each stable target's process, runtime ID, name,
enabled and offscreen state. The dynamically appearing shipping button was always
located afresh. No results were cached. The standalone `find` still read all 14
descendants; it did not use the two retained controls.

| Median / p95 in ms, 48 paired rounds | New process | Persistent client | New process + live references | Persistent client + live references |
|---|---:|---:|---:|---:|
| One read | 169.43 / 203.11 | 87.67 / 115.58 | 162.22 / 204.40 | 82.65 / 109.46 |
| Five separate commands | 846.12 / 909.95 | 425.83 / 473.12 | 732.68 / 781.40 | 312.71 / 348.37 |
| Same five commands in one batch | 490.17 / 531.82 | 414.33 / 443.30 | 386.82 / 419.26 | 300.21 / 328.64 |

Each experiment used two isolated desktop runs, all 24 orders per run, the same
five-step journey as above, one excluded warm-up per variant and scenario, and no
model calls or outlier exclusions. The final runs varied the order number (7320
through 7343), verified the shipping label and compared all five results across
all variants in each round, excluding timing metadata. The combined path won
48/48 rounds vs new processes with fresh lookups for both separate commands
and batches. For the fastest batch, the median difference between elapsed time
and the sum of integer server step times was 8.08 ms, including rounding.

This is a warm, sequential prototype comparison on one stable WinForms fixture,
not a production MCP latency claim or a general element cache.

The measured production integration is deliberately narrower than that prototype:
`uia_run` and CLI `batch` use a scoped STA execution session, reusing one
`IUIAutomation` client for their duration. `uia_run` drops the prior element
references before each fresh observation; it retains only enabled, on-screen,
actionable elements with a runtime ID, bounded to 800 per observation. Before
using one, it checks that the window still exists and belongs to the same process,
and verifies the live element's runtime ID, process, name, enabled state and
visibility. A stale or uncertain reference is released and the existing fresh
locator path runs instead. Session disposal releases every retained COM reference.
This does not cache observation output or replay actions.

The MCP host itself is already a long-lived C# stdio process. A Rust sidecar would
add another process and IPC hop to that path, so the benchmark's persistent Rust
CLI client was not installed as a second transport. The 300 ms prototype batch
result is not a measured latency claim for the production `uia_run` flow.

### Separate experiment: direct UIA calls without a daemon

Local Windows measurements (2026-12-16, Release, isolated desktop). Two small STA clients used
`CUIAutomation8`, `ElementFromHandle` and `FindAllBuildCache` on the same WinForms fixture.
Both verified the same 14 descendants in order, including name, control type and enabled state.
Each round alternated client order. Warm measurements excluded three warm-up reads per client
per round; fresh processes include startup, output and exit. Times are median / p95 in ms.

| Measurement | Samples per client | Rust (windows-rs) | .NET 9 (product interop) |
|---|---:|---:|---:|
| Warm read | 500 | 73.68 / 99.57 | 73.13 / 99.47 |
| Fresh process, one read | 20 | 250.64 / 282.33 | 378.18 / 442.26 |
| Fresh process, no UIA work | 20 | 96.62 / 108.97 | 216.13 / 292.78 |

These probes read only three properties. They test repeated UIA work inside a process,
not product client performance. The warm-read results do not show a reason to rewrite
the service. The measurements are specific to this fixture and machine.
