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
