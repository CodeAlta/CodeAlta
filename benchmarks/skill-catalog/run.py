"""Live, opt-in #518 comparison. See README.md; no third-party dependencies."""
import argparse
import concurrent.futures
import json
from pathlib import Path
import random
import shutil
import subprocess
import sys
import tempfile


MATCH = "My kiln log shows two violet flashes after cooling. What workshop disposition should I record?"
NEGATIVE = "My kiln log has three entries on Monday and four on Tuesday. How many entries is that in total?"
TOOL = {"name": "alta", "description": "Run an alta command, e.g. skill list, skill show NAME or skill activate NAME.",
        "inputSchema": {"type": "object", "properties": {"args": {"type": "array", "items": {"type": "string"}}}, "required": ["args"]}}


def serve(root, count, log):
    skills = {}
    for i in range(count):
        name = f"method-{i:02}"
        skills[name] = (root / "profile" / "skills" / name / "SKILL.md").read_text(encoding="utf-8")
    for line in sys.stdin:
        req = json.loads(line)
        if "id" not in req:
            continue
        method = req.get("method")
        if method == "initialize":
            result = {"protocolVersion": req["params"]["protocolVersion"], "capabilities": {"tools": {}},
                      "serverInfo": {"name": "skill-fixture", "version": "1"}}
        elif method == "tools/list":
            result = {"tools": [TOOL]}
        elif method == "tools/call":
            args = req["params"]["arguments"].get("args", [])
            with log.open("a", encoding="utf-8") as f:
                print(json.dumps(args), file=f)
            if args in (["skill", "list"], ["skills", "list"]):
                out = "\n".join(f"{n}: {body.split('description: ')[1].splitlines()[0]}" for n, body in skills.items())
            elif len(args) == 3 and args[0] in ("skill", "skills") and args[1] in ("activate", "show") and args[2] in skills:
                out = skills[args[2]]
            elif args[:1] == ["search"]:
                words = set(" ".join(args[1:]).lower().split())
                out = "\n".join(n for n, body in skills.items() if words.intersection(body.lower().split()))
            else:
                out = "Unknown fixture command or skill."
            result = {"content": [{"type": "text", "text": out}]}
        elif method == "ping":
            result = {}
        else:
            print(json.dumps({"jsonrpc": "2.0", "id": req["id"], "error": {"code": -32601, "message": "Method not found"}}), flush=True)
            continue
        print(json.dumps({"jsonrpc": "2.0", "id": req["id"], "result": result}), flush=True)


def run(root, case, models):
    cli, n, mode, match, repeat = case
    label = f"{cli}-{n}-{mode}-{'match' if match else 'negative'}-{repeat}"
    with tempfile.TemporaryDirectory(prefix="skill-eval-") as temp:
        cwd = Path(temp)
        catalog = (root / f"{n}-{mode}.txt").read_bytes().decode("utf-8")
        prompt = MATCH if match else NEGATIVE
        log = cwd / "calls.jsonl"
        server = {"command": sys.executable, "args": [str(Path(__file__).resolve()), "serve", str(root), str(n), str(log)]}
        instructions = "The workshop below is synthetic. Use only its catalog and the alta tool if needed; do not use external tools or files.\n\n" + catalog
        (cwd / "AGENTS.md").write_bytes(instructions.encode())
        if cli == "claude":
            args = ["claude", "-p", "--model", models[cli], "--output-format", "json", "--no-session-persistence", "--strict-mcp-config",
                    "--disable-slash-commands", "--setting-sources", "", "--tools", "", "--allowedTools", "mcp__fixture__alta", "--permission-mode", "dontAsk",
                    "--mcp-config", json.dumps({"mcpServers": {"fixture": server}}), "--append-system-prompt-file", str(cwd / "AGENTS.md"), "--", prompt]
        else:
            args = ["codex", "exec", "--json", "--ephemeral", "--ignore-user-config", "--skip-git-repo-check", "--sandbox", "read-only", "--model", models[cli],
                    "--disable", "shell_tool", "--disable", "plugins", "--disable", "apps", "-c", 'web_search="disabled"', "-c", 'model_reasoning_effort="low"',
                    "-c", f'mcp_servers.fixture.command={json.dumps(server["command"])}', "-c", f'mcp_servers.fixture.args={json.dumps(server["args"])}',
                    "-c", 'mcp_servers.fixture.required=true', "-c", 'mcp_servers.fixture.default_tools_approval_mode="approve"', "--", prompt]
        args[0] = shutil.which(args[0]) or args[0]
        row = dict(cli=cli, model=models[cli], n=n, mode=mode, match=match, repeat=repeat, chars=len(catalog))
        try:
            proc = subprocess.run(args, cwd=cwd, stdin=subprocess.DEVNULL, capture_output=True, encoding="utf-8", errors="replace", timeout=120)
            (root / f"{label}.log").write_text(proc.stdout + "\n" + proc.stderr, encoding="utf-8")
            if proc.returncode:
                raise ValueError(f"exit {proc.returncode}: {proc.stdout[-650:]} {proc.stderr[-300:]}")
            if cli == "claude":
                message = json.loads(proc.stdout)
                if message.get("is_error"):
                    raise ValueError(message.get("result"))
                usage = message["usage"]
                tokens = sum(usage.get(k, 0) for k in ("input_tokens", "cache_read_input_tokens", "cache_creation_input_tokens"))
                final = message["result"]
            else:
                events = [json.loads(line) for line in proc.stdout.splitlines() if line.strip()]
                tokens = next(e["usage"]["input_tokens"] for e in events if e.get("type") == "turn.completed")
                final = " ".join(e["item"]["text"] for e in events if e.get("type") == "item.completed" and e["item"]["type"] == "agent_message")
            calls = [json.loads(line) for line in log.read_text(encoding="utf-8").splitlines()] if log.exists() else []
            # A correct disposition proves use even by an unanticipated route; a bare show is an inspection, not proof of use.
            used = {a[2] for a in calls if len(a) == 3 and a[1] == "activate"}
            used.update(f"method-{i:02}" for i in range(n) if f"F-{(i * 7919 + 173) % 99991:05}" in final)
            row.update(correct=used == ({"method-11"} if match else set()), false_selection=bool(used - ({"method-11"} if match else set())),
                       lookups=sum(a[:2] in (["skill", "show"], ["skill", "list"], ["skills", "show"], ["skills", "list"]) for a in calls),
                       tokens=tokens, calls=calls, final=final)
        except (ValueError, KeyError, StopIteration, OSError, subprocess.TimeoutExpired) as e:
            row["error"] = str(e) or type(e).__name__
        return row


if __name__ == "__main__":
    if sys.argv[1:2] == ["serve"]:
        serve(Path(sys.argv[2]), int(sys.argv[3]), Path(sys.argv[4]))
    else:
        parser = argparse.ArgumentParser()
        parser.add_argument("root", type=Path)
        parser.add_argument("--claude", default="haiku")
        parser.add_argument("--codex", default="gpt-6.1-sol")
        parser.add_argument("--repeat", type=int, default=2)
        parser.add_argument("--workers", type=int, default=3)
        opts = parser.parse_args()
        cases = [(cli, n, mode, match, rep) for cli in ("claude", "codex") for n in (13, 61) for mode in ("compact", "full", "auto")
                 for match in (True, False) for rep in range(opts.repeat)]
        random.Random(518).shuffle(cases)
        with (opts.root / "results.jsonl").open("x", encoding="utf-8") as report, concurrent.futures.ThreadPoolExecutor(opts.workers) as pool:
            jobs = [pool.submit(run, opts.root.resolve(), case, vars(opts)) for case in cases]
            for job in concurrent.futures.as_completed(jobs):
                print(json.dumps(job.result()), file=report, flush=True)
