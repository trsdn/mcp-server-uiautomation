"""UI Automation journey benchmark: uiamcp run (plan + decision models) vs. a Luna-only tool loop.

Starts a small non-activating WinForms fixture per run, executes the same journey and checks the final status
label independently. Approaches: run:<model>:<escalate> and luna-only.

    python uia_bench.py --reps 2
"""
import argparse
import json
import os
import subprocess
import time
import urllib.request

FIXTURE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "runloop-fixture.ps1")
STOP = os.path.join(os.environ["TEMP"], "runloop-fixture.stop")
GOAL = "Look up order 4711 including archived orders and show its shipping details"
VALUES = {"order": "4711"}
STEPS = ["enter the order number", "include archived orders", "find the order", "show the shipping details"]
TOKEN = subprocess.run(["gh", "auth", "token"], capture_output=True, text=True, check=True).stdout.strip()
HEADERS = {
    "Authorization": "Bearer " + TOKEN, "Content-Type": "application/json", "User-Agent": "GitHubCopilotChat/0.48.1",
    "Editor-Version": "vscode/1.132.0", "Editor-Plugin-Version": "copilot-chat/0.48.1",
    "Openai-Intent": "conversation-panel", "Copilot-Integration-Id": "vscode-chat",
}
ENV = dict(os.environ, UIAMCP_DECISIONS="on")


def uia(*args):
    out = subprocess.run(["uiamcp", "-q", *args, "--compact"], capture_output=True, text=True, env=ENV, encoding="utf-8")
    if out.returncode != 0:
        raise RuntimeError(out.stderr.strip()[:200] or out.stdout[:200])
    return json.loads(out.stdout)


def start_fixture():
    if os.path.exists(STOP):
        os.remove(STOP)
    process = subprocess.Popen(["powershell", "-NoProfile", "-STA", "-ExecutionPolicy", "Bypass", "-File", FIXTURE],
                               stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
    while True:
        line = process.stdout.readline()
        if line.startswith("HWND="):
            return process, int(line.strip()[5:])


def stop_fixture(process):
    open(STOP, "w").close()
    process.wait(timeout=15)


def status_text(handle):
    texts = uia("find", "--handle", str(handle), "--control-type", "50020", "--summary")
    return " | ".join(t["name"] for t in texts)


def luna(prompt, tools):
    started = time.time()
    body = {"model": "gpt-6-luna", "input": prompt, "tools": tools, "tool_choice": "required"}
    request = urllib.request.Request("https://api.githubcopilot.com/responses", data=json.dumps(body).encode(), headers=HEADERS)
    response = json.load(urllib.request.urlopen(request, timeout=180))
    usage = response.get("usage") or {}
    return response, int((time.time() - started) * 1000), usage.get("input_tokens", 0) + usage.get("output_tokens", 0)


TOOLS = [
    {"type": "function", "name": "act", "description": "Act on control n.",
     "parameters": {"type": "object", "properties": {
         "n": {"type": "integer"}, "action": {"type": "string", "enum": ["invoke", "toggle", "set-value", "select"]},
         "value": {"type": "string"}}, "required": ["n", "action"]}},
    {"type": "function", "name": "finish", "description": "The goal is achieved or cannot be achieved.",
     "parameters": {"type": "object", "properties": {"achieved": {"type": "boolean"}}, "required": ["achieved"]}},
]


def luna_loop(handle, stats):
    history = []
    for _ in range(12):
        controls = [c for c in uia("find", "--handle", str(handle), "--scope", "descendants", "--summary",
                                   "--max-results", "100") if c.get("patterns") or c["controlType"] == 50020]
        lines = [f"{i + 1} {c['localizedControlType']} '{c['name']}'" for i, c in enumerate(controls)]
        prompt = (f"You operate a Windows app. Goal: {GOAL}\nValues: {json.dumps(VALUES)}\nActions so far: "
                  f"{json.dumps(history)}\n\nControls:\n" + "\n".join(lines) + "\n\nCall act for the next action or finish.")
        response, ms, tokens = luna(prompt, TOOLS)
        stats["model_ms"] += ms
        stats["calls"] += 1
        stats["tokens"] += tokens
        call = next((o for o in response.get("output", []) if o.get("type") == "function_call"), None)
        if call is None or call["name"] == "finish":
            return
        a = json.loads(call["arguments"])
        c = controls[a["n"] - 1]
        args = ["action", a["action"]] + ([a.get("value", "")] if a["action"] == "set-value" else []) + \
               ["--handle", str(handle), "--name", c["name"], "--control-type", str(c["controlType"])]
        try:
            uia(*args)
            history.append(a)
        except RuntimeError as error:
            history.append({**a, "error": str(error)})
        time.sleep(0.2)


def measure(approach):
    process, handle = start_fixture()
    stats = {"approach": approach, "calls": 0, "tokens": 0, "model_ms": 0}
    started = time.time()
    try:
        if approach == "luna-only":
            luna_loop(handle, stats)
        else:
            _, model, escalate = approach.split(":")
            run = uia("run", "--handle", str(handle), "--goal", GOAL, "--values", json.dumps(VALUES), "--steps",
                      json.dumps(STEPS), "--model", model, "--escalate", escalate, "--allow-cloud")
            stats.update(outcome=run["outcome"], decisions=run["decisions"], escalations=run.get("escalations"),
                         model_ms=run["timingsMs"]["decide"])
    except Exception as error:  # noqa: BLE001 - recorded, not fatal
        stats["error"] = str(error)[:200]
    stats["wall_ms"] = int((time.time() - started) * 1000)
    time.sleep(0.3)
    stats["success"] = "shipped via DHL" in status_text(handle)
    stop_fixture(process)
    return stats


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--reps", type=int, default=2)
    parser.add_argument("--approaches", default="run:ms11:auto,run:ms11:none,run:microsoft-decision-1:none,run:luna:none,luna-only")
    args = parser.parse_args()
    for rep in range(args.reps):
        for approach in args.approaches.split(","):
            print(json.dumps({"rep": rep + 1, **measure(approach)}), flush=True)


if __name__ == "__main__":
    main()
