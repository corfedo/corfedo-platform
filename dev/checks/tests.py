#!/usr/bin/env python3
"""Run the platform test projects concurrently with per-job logs, TRX results and an aggregate exit code."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import fcntl
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
# Longest first, so the slowest projects never start last.
PROJECTS = ["Features", "Host", "Runtime", "Channel.Web", "Ai", "Channel.Api", "Channel.Mcp", "Data", "Intelligence",
            "Identity", "Channel.Integrations", "Tools"]
FILTERS = {"Channel.Web": "Category!=Browser&Category!=Smoke"}
# Collections with DisableParallelization run after every parallel collection of their process. A second process overlaps
# them with the rest of the project; it has its own process-wide state and PostgreSQL container.
SERIAL_COLLECTIONS = {"Features": "Indexing admission"}
# Classes dominated by real-time waits start at once in their own process instead of queuing behind the rest of the project.
LONG_CLASSES = {"Features": ["FleetProcessTests", "CompletionProcessTests", "CompletionRecoveryTests"]}
# Namespaces that run as a job of their own beside the rest of their project, so that CI shards stay balanced. A named collection must not
# span the namespace and the rest: collections serialize only within one process.
NAMESPACE_JOBS = {"Features": {"Features.search": "Corfedo.Features.Tests.Search."}}
# Job durations in seconds from one run with one process of eight collections on four hardware threads. CI shards pack the jobs longest
# first by them; a job without a record counts as DEFAULT_SECONDS.
JOB_SECONDS = {"Features": 162, "Features.search": 138, "Features.serial": 290, "Features.long": 62, "Ai": 256, "Intelligence": 92,
               "Host": 161, "Channel.Integrations": 96, "Identity": 84, "Channel.Web": 80, "Channel.Api": 63, "Channel.Mcp": 29,
               "Runtime": 20, "Data": 15, "Tools": 1}
DEFAULT_SECONDS = 60
# Code that every test host runs: a change to one of these projects selects every test project.
SHARED_SOURCES = {"Contracts", "Data", "Runtime", "Client", "Generators", "Host"}
# A running test also drives its own hosts, child processes and PostgreSQL work. The suite keeps about this many tests in flight per
# hardware thread, in processes of at most TESTS_PER_PROCESS concurrent collections, whatever the size of the machine.
TESTS_PER_HARDWARE_THREAD = 2
TESTS_PER_PROCESS = 8


def references(project_file):
    """Names, without the Corfedo. prefix, of the projects a project file references."""
    return {re.sub(r"^Corfedo\.", "", Path(include).stem)
            for include in re.findall(r'<ProjectReference Include="([^"]+)"', project_file.read_text())}


def owners():
    """The test projects that own each source project: those whose own source references reach it without Corfedo.Host."""
    graph = {path.parent.name.removeprefix("Corfedo."): references(path) for path in (ROOT / "src").glob("*/*.csproj")}
    owned = {}
    for project in PROJECTS:
        reached, pending = set(), [name for name in references(ROOT / "tests" / f"Corfedo.{project}.Tests" / f"Corfedo.{project}.Tests.csproj")
                                   if name in graph and name != "Host"]
        while pending:
            name = pending.pop()
            if name not in reached:
                reached.add(name)
                pending.extend(graph[name])
        for name in reached | {project}:
            owned.setdefault(name, set()).add(project)
    return owned


def changed(base):
    """Test projects owning the files changed since the merge base with base, committed or not; every project when shared code changed."""
    def git(*args):
        return subprocess.run(["git", *args], cwd=ROOT, check=True, capture_output=True, text=True).stdout.split()
    files = set(git("diff", "--name-only", git("merge-base", base, "HEAD")[0])) | set(git("ls-files", "--others", "--exclude-standard"))
    owned, selected = owners(), set()
    for file in files:
        parts = Path(file).parts
        if parts[0] == "tests" and len(parts) > 1 and parts[1].endswith(".Tests"):
            selected.add(parts[1].removeprefix("Corfedo.").removesuffix(".Tests"))
        elif parts[0] == "src" and len(parts) > 1:
            name = parts[1].removeprefix("Corfedo.")
            if name in SHARED_SOURCES or name not in owned:
                return PROJECTS
            selected |= owned[name]
        elif parts[0] == "tests" or (len(parts) == 1 and re.search(r"^(Directory\.|global\.json|NuGet\.Config|.*\.slnx$)", file)):
            return PROJECTS
    return [project for project in PROJECTS if project in selected]


def classes(project, selected):
    """Fully qualified names, with a trailing dot, of the test classes for which selected(name, text) holds."""
    names = []
    for path in sorted((ROOT / "tests" / f"Corfedo.{project}.Tests").rglob("*.cs")):
        text = path.read_text()
        namespace = re.search(r"^namespace\s+([\w.]+)\s*;", text, re.M)
        for name in re.findall(r"^\S.*?\bclass\s+(\w+)", text, re.M):
            if namespace and selected(name, text):
                names.append(f"{namespace.group(1)}.{name}.")
    return names


def collection_classes(project, collection):
    found = classes(project, lambda name, text: re.search(
        rf'\[Collection\("{re.escape(collection)}"\)\][^{{]*?\bclass\s+{name}\b', text, re.S) is not None)
    if not found:
        raise SystemExit(f"No classes found in collection {collection!r} of {project}")
    return found


def long_classes(project, names):
    found = classes(project, lambda name, text: name in names)
    if len(found) != len(names):
        raise SystemExit(f"Expected one class each for {names} in {project}, found {found}")
    return found


def jobs(projects):
    for project in projects:
        base = FILTERS.get(project)
        splits = {}
        if project in LONG_CLASSES:
            splits[f"{project}.long"] = long_classes(project, LONG_CLASSES[project])
        if project in SERIAL_COLLECTIONS:
            splits[f"{project}.serial"] = collection_classes(project, SERIAL_COLLECTIONS[project])
        split = [name for names in splits.values() for name in names]
        if len(split) != len(set(split)):
            raise SystemExit(f"{project} splits overlap: {splits}")
        rest = "&".join(f"FullyQualifiedName!~{name}" for name in split)
        namespaces = NAMESPACE_JOBS.get(project, {})
        outside = "&".join(f"FullyQualifiedName!~{namespace}" for namespace in namespaces.values())
        yield project, project, "&".join(f for f in (base, rest, outside) if f)
        for job, namespace in namespaces.items():
            yield job, project, "&".join(f for f in (base, rest, f"FullyQualifiedName~{namespace}") if f)
        for job, names in splits.items():
            selected = "|".join(f"FullyQualifiedName~{name}" for name in names)
            yield job, project, f"({base})&({selected})" if base else selected


def shard(planned, index, count):
    """The jobs of shard index (1-based) of count: every job in exactly one shard, packed longest first by JOB_SECONDS."""
    shards = [[0, []] for _ in range(count)]
    for job in sorted(planned, key=lambda job: -JOB_SECONDS.get(job[0], DEFAULT_SECONDS)):
        lightest = min(shards, key=lambda entry: entry[0])
        lightest[0] += JOB_SECONDS.get(job[0], DEFAULT_SECONDS)
        lightest[1].append(job)
    return shards[index - 1][1]


def executed(trx):
    """The number of tests a TRX file records as executed, or 0 when the run wrote none."""
    if not trx.exists():
        return 0
    counters = re.search(r'<Counters[^>]*\bexecuted="(\d+)"', trx.read_text(errors="replace"))
    return int(counters.group(1)) if counters else 0


def hardware_threads():
    """The hardware threads this process may run on: a container's cpuset and the CPU affinity limit them."""
    return len(os.sched_getaffinity(0)) if hasattr(os, "sched_getaffinity") else os.cpu_count()


def capacity(threads):
    """Test processes at once and concurrent collections per process for a machine with this many hardware threads."""
    budget = TESTS_PER_HARDWARE_THREAD * threads
    slots = max(1, budget // TESTS_PER_PROCESS)
    return slots, max(1, min(TESTS_PER_PROCESS, budget // slots))


def run(job, output, configuration, parallel):
    name, project, test_filter = job
    command = ["dotnet", "test", f"tests/Corfedo.{project}.Tests", "--no-build", "--no-restore", "-c", configuration,
               "--logger", f"trx;LogFileName={name}.trx", "--results-directory", str(output)]
    if test_filter:
        command += ["--filter", test_filter]
    command += ["--", f"xUnit.MaxParallelThreads={parallel}"]
    started = time.monotonic()
    with open(output / f"{name}.log", "w") as log:
        exit_code = subprocess.run(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT).returncode
    # A filter that matches nothing passes in dotnet test; a job always has tests, so an empty run is a failure.
    if exit_code == 0 and executed(output / f"{name}.trx") == 0:
        with open(output / f"{name}.log", "a") as log:
            log.write(f"\n{name} ran no tests: its filter selects none ({test_filter})\n")
        exit_code = 1
    seconds = round(time.monotonic() - started, 1)
    print(f"{'passed' if exit_code == 0 else 'FAILED'} {name} in {seconds}s", flush=True)
    if exit_code:
        text = (output / f"{name}.log").read_text(errors="replace")
        failed = re.findall(r"^\s+Failed (\S+)", text, re.M)
        print("\n".join(f"  {test}" for test in failed) if failed else "\n".join(text.splitlines()[-20:]), flush=True)
    return {"job": name, "filter": test_filter, "exit": exit_code, "seconds": seconds}


def exclusive():
    """Holds the machine-wide test lock: suites of every checkout on this machine run one at a time instead of sharing the CPU."""
    lock = open(Path(tempfile.gettempdir()) / "corfedo-platform-tests.lock", "a+")
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        lock.seek(0)
        print(f"Waiting for the test run of {lock.read().strip() or 'another checkout'}", flush=True)
        started = time.monotonic()
        fcntl.flock(lock, fcntl.LOCK_EX)
        print(f"Waited {round(time.monotonic() - started)}s", flush=True)
    lock.truncate(0)
    lock.write(f"{ROOT} (pid {os.getpid()})\n")
    lock.flush()
    return lock


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("projects", nargs="*", default=PROJECTS, help="Test project names without the Corfedo. prefix")
    parser.add_argument("--slots", type=int, help="Test processes running at once (default from the hardware threads)")
    parser.add_argument("--parallel", type=int, help="Concurrent test collections per process (default from the hardware threads)")
    parser.add_argument("--configuration", "-c", default="Debug")
    parser.add_argument("--output", type=Path, default=ROOT / ".local/logs/tests")
    parser.add_argument("--no-build", action="store_true")
    parser.add_argument("--shard", metavar="K/N", help="Run shard K of N (1-based) of the jobs, as CI's parallel runners do, and build only its projects")
    parser.add_argument("--changed", nargs="?", const="main", metavar="BASE",
                        help="Run only the test projects owning the changes since the merge base with BASE (default main). It does not "
                             "replace a full run: Channel and Host tests also run the code of the areas behind them")
    args = parser.parse_args()
    # dotnet test runs in the checkout root; a relative output names the caller's directory.
    args.output = args.output.resolve()
    if args.changed:
        args.projects = changed(args.changed)
        print("Selected:", " ".join(args.projects) or "nothing", flush=True)
        if not args.projects:
            return 0
    planned = list(jobs(args.projects))
    if args.shard:
        index, count = map(int, args.shard.split("/"))
        if not 1 <= index <= count:
            raise SystemExit(f"--shard {args.shard}: K must be between 1 and N")
        planned = shard(planned, index, count)
        print(f"Shard {index}/{count}:", " ".join(job[0] for job in planned), flush=True)
        if not planned:
            raise SystemExit(f"--shard {args.shard}: the shard has no jobs")
    args.output.mkdir(parents=True, exist_ok=True)
    for stale in [*args.output.glob("*.trx"), *args.output.glob("*.log")]:
        stale.unlink()
    if not args.no_build:
        targets = list(dict.fromkeys(f"tests/Corfedo.{job[1]}.Tests" for job in planned)) if args.shard else ["Corfedo.slnx"]
        for target in targets:
            subprocess.run(["dotnet", "build", target, "-c", args.configuration, "-v", "q", "-nologo"], cwd=ROOT, check=True)
    threads = hardware_threads()
    slots, parallel = capacity(threads)
    slots, parallel = args.slots or slots, args.parallel or parallel
    print(f"{slots} test processes at once, {parallel} concurrent collections each, on {threads} hardware threads", flush=True)
    lock = exclusive()
    started = time.monotonic()
    with ThreadPoolExecutor(slots) as pool:
        results = list(pool.map(lambda job: run(job, args.output, args.configuration, parallel), planned))
    summary = {"hardware_threads": threads, "slots": slots, "parallel": parallel, "seconds": round(time.monotonic() - started, 1),
               "jobs": results}
    (args.output / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    failed = [result["job"] for result in results if result["exit"]]
    print(f"{'FAILED ' + ', '.join(failed) if failed else 'passed'} in {summary['seconds']}s")
    lock.close()
    return int(bool(failed))


if __name__ == "__main__":
    raise SystemExit(main())
