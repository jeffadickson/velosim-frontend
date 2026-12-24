"""Run pinned sv-tests tools/runner without editing upstream or running simulations."""
import argparse
import collections
import concurrent.futures
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys

PIN = "cbdc38b61af0cfb86d8f572c41d60ebc7eb1d8e8"
HERE = Path(__file__).resolve().parent


def classify(log):
    """Preserve negative rejections for diagnostic review, never as semantic credit."""
    if not log:
        return {"outcome": "incompatible"}
    header, _, body = log.partition("\n\n")
    fields = dict(line.split(": ", 1) for line in header.splitlines() if ": " in line)
    rc = int(fields["rc"])
    negative = fields["should_fail"] == "1"
    if rc not in (0, 1):
        outcome = "abnormal"
    elif negative:
        outcome = "rejected-review" if rc else "missed-negative"
    else:
        outcome = "rejected" if rc else "accepted"
    # The upstream log starts with the invocation and may contain many
    # warnings before the first actionable failure (especially UVM).
    lines = body.splitlines()[1:]
    first = next((i for i, line in enumerate(lines) if "error:" in line.lower()), 0)
    return dict(outcome=outcome, mode=fields["mode"], tags=fields["tags"],
                reason=fields["should_fail_because"], rc=rc, diagnostic=lines[first:first+2])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("suite", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--scope", choices=["all", "chapters", "extras"], default="all")
    parser.add_argument("--chapter", action="append", type=int)
    parser.add_argument("--jobs", type=int, choices=range(1, 9), default=2)
    for port in ("cpp", "cs", "rs"):
        parser.add_argument("--" + port, type=Path, required=True)
    args = parser.parse_args()
    suite = args.suite.resolve(strict=True)
    tools = {p: getattr(args, p).resolve(strict=True) for p in ("cpp", "cs", "rs")}
    git = ["git", "-C", str(suite)]
    if subprocess.check_output(git + ["rev-parse", "HEAD"], text=True).strip() != PIN:
        parser.error("unexpected suite revision")
    if subprocess.check_output(git + ["status", "--porcelain", "--untracked-files=no"]):
        parser.error("modified suite")
    # Use only tracked fixtures. Generated external cores require a separate
    # dependency manifest and must never quietly change this denominator.
    tracked = subprocess.check_output(git + ["ls-files", "-z", "tests"], text=True)
    cases = []
    for entry in tracked.split("\0"):
        if not entry.endswith((".sv", ".v", ".svh", ".vh")):
            continue
        path = suite / entry
        group = Path(entry).parts[1]
        chapter = group.startswith("chapter-")
        if args.scope != "all" and chapter != (args.scope == "chapters"):
            continue
        if args.chapter and group not in {f"chapter-{n}" for n in args.chapter}:
            continue
        if any(line.startswith(b":name:") for line in path.read_bytes().splitlines()):
            cases.append(path)
    if not args.chapter and len(cases) != {"all": 1028, "chapters": 831, "extras": 197}[args.scope]:
        parser.error("unexpected fixture inventory")
    if not cases or any(not os.access(t, os.X_OK) or not t.is_file() for t in tools.values()):
        parser.error("empty test selection or missing executable")
    out = args.out.resolve()
    out.mkdir()
    env = dict(os.environ, OUT_DIR=str(out), CONF_DIR=str(suite / "conf"),
               TESTS_DIR=str(suite / "tests"), RUNNERS_DIR=str(HERE),
               THIRD_PARTY_DIR=str(suite / "third_party"), PYTHONDONTWRITEBYTECODE="1")
    for key in ("DISABLE_TEST_TIMEOUTS", "OVERRIDE_TEST_TIMEOUTS"):
        env.pop(key, None)

    def run(pair):
        port, path = pair
        name = str(path.relative_to(suite / "tests"))
        log = out / port / (name + ".log")
        cmd = [sys.executable, str(suite / "tools/runner"), "-q", "-r", "Vfe",
               "-t", name, "-o", str(log)]
        job = subprocess.run(cmd, cwd=suite, env=dict(env, VFE_PORT=port, VFE_EXE=str(tools[port])),
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        if job.returncode or not log.exists():
            result = dict(outcome="infrastructure", diagnostic=job.stdout.decode(errors="replace")[-350:])
        else:
            result = classify(log.read_text(errors="replace"))
        return dict(port=port, test=name, **result)

    counts = collections.Counter()
    with (out / "results.jsonl").open("x") as stream, concurrent.futures.ThreadPoolExecutor(args.jobs) as pool:
        for row in pool.map(run, [(port, case) for case in cases for port in tools]):
            print(json.dumps(row), file=stream, flush=True)
            counts[row["port"] + "/" + row["outcome"]] += 1
    # An apphost can be byte-identical across different managed builds.
    artifacts = dict(tools)
    for dll in ("vfe-cs.dll", "Vfe.dll"):
        sibling = tools["cs"].with_name(dll)
        if sibling.is_file():
            artifacts[dll] = sibling
    summary = dict(revision=PIN, cases=len(cases), counts=counts, scope=args.scope,
                   chapters=args.chapter,
                   sha256={p: hashlib.sha256(t.read_bytes()).hexdigest() for p, t in artifacts.items()})
    (out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    print(json.dumps(summary))
    return int(any(k.endswith(("/infrastructure", "/abnormal")) for k in counts))


if __name__ == "__main__":
    sys.exit(main())
