"""Audit the production HyperDou-Max sidecar against the reviewer's frozen positions.

Stdlib-only driver: it launches Models/max/max_sidecar.py with the interpreter
from Models/max/python.txt and checks, for every non-trivial decision captured
in review/positions.jsonl (all deals by default; --fast keeps the old first-2-deals
ADP slice):
  * the reply is legal under the host (C#) move set;
  * the action matches the independent probe-restored replay (review/trace_*),
    and how often it differs from the old lossy replay;
  * swapping the two hidden hands in the sampled completion does not change
    the action (zero-leak preservation with the new replay);
  * a corrupted seat-count payload is rejected instead of silently misdeciding;
  * a Rust-generated plane that its own encoder rejects is skipped, not fatal.

Known bounded-search volatility is reported separately; any missing sample,
error, illegal move, unrejected bad payload or unexpected probe difference makes
the script exit non-zero.

Run from the workspace root:
  python app/tests/max_sidecar_audit.py [--fast] [--timeout SECONDS]
"""
from __future__ import annotations

import argparse
import json
import os
import queue
import subprocess
import sys
import threading
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
MODEL = ROOT / "app/artifacts/Models/max"
REVIEW = ROOT / "review"

# (deal, turn) decisions where the limited-node parallel solver with a process-wide
# transposition table is known to flip between pass and rocket across repeated
# requests (review2/observed*.txt). Reported separately, never silently ignored.
KNOWN_VOLATILITY = {"wp": {(6, 27)}, "adp": set()}


def python_runtime() -> str:
    note = MODEL / "python.txt"
    if note.exists():
        for line in note.read_text(encoding="utf-8").splitlines():
            line = line.strip()
            if line and not line.startswith("#"):
                return line
    return sys.executable


class Sidecar:
    """Line-JSON client with bounded reads and continuously drained stderr."""

    def __init__(self, objective: str, timeout: float = 900.0):
        self.timeout = timeout
        self.proc = subprocess.Popen(
            [python_runtime(), "-B", "-u", str(MODEL / "max_sidecar.py"), "--model-dir", str(MODEL),
             "--objective", objective],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            cwd=MODEL, text=True, encoding="utf-8", errors="replace",
            env=dict(os.environ, HYPERDOU_THREADS="2", PYTHONIOENCODING="utf-8"),
        )
        self._lines: queue.Queue = queue.Queue()
        self._errors: list[str] = []
        threading.Thread(target=self._pump_stdout, daemon=True).start()
        threading.Thread(target=self._drain_stderr, daemon=True).start()
        self.ready = self._read(self.timeout, "ready")

    def _pump_stdout(self) -> None:
        try:
            for line in self.proc.stdout:
                self._lines.put(line)
        except (OSError, ValueError):
            pass
        finally:
            self._lines.put(None)

    def _drain_stderr(self) -> None:
        try:
            for line in self.proc.stderr:
                self._errors.append(line.rstrip())
                if len(self._errors) > 200:
                    del self._errors[:-200]
        except (OSError, ValueError):
            pass

    def _tail(self) -> str:
        return " | ".join(self._errors[-3:])

    def _read(self, timeout: float, what: str) -> dict:
        try:
            line = self._lines.get(timeout=timeout)
        except queue.Empty:
            self.kill()
            raise TimeoutError(f"sidecar {what} timed out after {timeout:.0f}s; stderr: {self._tail()}")
        if line is None:
            self.kill()
            raise RuntimeError(f"sidecar closed stdout while waiting for {what}; stderr: {self._tail()}")
        try:
            return json.loads(line)
        except json.JSONDecodeError as exc:
            raise RuntimeError(f"sidecar emitted invalid JSON for {what}: {line[:200]!r} ({exc})")

    def ask(self, req: dict, timeout: float | None = None) -> dict:
        try:
            self.proc.stdin.write(json.dumps(req) + "\n")
            self.proc.stdin.flush()
        except (OSError, ValueError) as exc:
            self.kill()
            raise RuntimeError(f"failed to write to sidecar: {exc}; stderr: {self._tail()}")
        return self._read(timeout or self.timeout, "decide")

    def kill(self) -> None:
        try:
            self.proc.kill()
        except OSError:
            pass

    def close(self) -> None:
        try:
            self.proc.stdin.write(json.dumps({"cmd": "quit"}) + "\n")
            self.proc.stdin.flush()
        except (OSError, ValueError):
            pass
        try:
            self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.kill()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                pass


def request_for(row: dict, swap: bool = False) -> dict:
    p = row["payload"]
    history = p["History"]
    first, second, third = p["First"], p["Second"], p["Third"]
    if swap:
        first, second, third = row["real"]
    # row["counts"] is in protagonist-view order [Self, Left, Right]; the sidecar
    # expects environment order [landlord, landlord_down, landlord_up].
    hero = len(history) % 3
    landlord = (3 - hero) % 3
    raw = row["counts"]
    counts = [raw[landlord], raw[(landlord + 1) % 3], raw[(landlord + 2) % 3]]
    return dict(
        cmd="decide", first=first, second=second, third=third, bottom=p["Bottom"], history=history,
        seat=hero, hand=row["hand"], counts=counts, legal=row["legal"],
    )


def expected_rows(rows: list[dict], objective: str, fast: bool) -> list[dict]:
    selected = rows[:]
    if objective == "adp" and fast:
        selected = [r for r in rows if r["deal"] < 2]
    return [r for r in selected if len(r["legal"]) > 1 and r["hand"] not in r["legal"]]


def audit_objective(rows: list[dict], objective: str, trace_old: str, trace_probe: str,
                    fast: bool, timeout: float) -> tuple[dict, list[str]]:
    old = {(r["deal"], r["turn"]): r for r in map(json.loads, (REVIEW / trace_old).read_text(encoding="utf-8").splitlines())}
    probe = {(r["deal"], r["turn"]): r for r in map(json.loads, (REVIEW / trace_probe).read_text(encoding="utf-8").splitlines())}
    expected = expected_rows(rows, objective, fast)
    failures: list[str] = []
    sc = Sidecar(objective, timeout)
    try:
        if sc.ready.get("ok") is not True:
            raise RuntimeError(f"sidecar not ready: {sc.ready}")
        stats = dict(ready=True, decisions=0, expected=len(expected), illegal=0, errors=0,
                     match_old=0, match_probe=0, changed_vs_old=0, changed_vs_probe=0,
                     uncompared=0, known_volatility=[], known_volatility_hits=0, swaps=0, swap_diffs=0,
                     underflow=0, fast=fast, deals_covered=[])
        deals_seen: set[int] = set()
        for row in expected:
            res = sc.ask(request_for(row))
            if not res.get("ok"):
                stats["errors"] += 1
                failures.append(f"{objective} deal {row['deal']} turn {row['turn']}: error {res.get('error')}")
                print("ERROR", objective, row["deal"], row["turn"], res.get("error"))
                continue
            stats["decisions"] += 1
            deals_seen.add(row["deal"])
            action = res["action"]
            if action not in row["legal"]:
                stats["illegal"] += 1
                failures.append(f"{objective} deal {row['deal']} turn {row['turn']}: illegal action {action}")
            key = (row["deal"], row["turn"])
            if key not in old or key not in probe:
                # Frozen probe traces only cover the first deals; full runs still
                # check legality and rejection for every remaining decision point.
                stats["uncompared"] += 1
            elif action == old[key]["old"]:
                stats["match_old"] += 1
            else:
                stats["changed_vs_old"] += 1
            if key in probe and action == probe[key]["new"]:
                stats["match_probe"] += 1
            elif key not in probe:
                pass
            else:
                stats["changed_vs_probe"] += 1
                if key in KNOWN_VOLATILITY.get(objective, set()):
                    stats["known_volatility_hits"] += 1
                    stats["known_volatility"].append(dict(deal=key[0], turn=key[1], sidecar=action, probe=probe[key]["new"]))
                    print("known volatility", objective, key, "sidecar", action, "probe", probe[key]["new"])
                else:
                    failures.append(f"{objective} deal {key[0]} turn {key[1]}: unexpected probe diff sidecar={action} probe={probe[key]['new']}")
                    print("probe diff", objective, key, "sidecar", action, "probe", probe[key]["new"], "old", old[key]["old"] if key in old else None)
            if objective == "wp" and row["deal"] < 2 and row["real"] != [row["payload"][k] for k in ("First", "Second", "Third")]:
                alt = sc.ask(request_for(row, swap=True))
                stats["swaps"] += 1
                if not alt.get("ok") or alt["action"] != action:
                    stats["swap_diffs"] += 1
                    failures.append(f"{objective} deal {key[0]} turn {key[1]}: hidden-hand swap changed action")
                    print("swap diff", key, action, alt)
        stats["deals_covered"] = sorted(deals_seen)
        if stats["decisions"] != len(expected):
            failures.append(f"{objective}: covered {stats['decisions']} of {len(expected)} expected decisions")
        if objective == "wp":
            # corrupted counts must be rejected without killing the process
            bad = request_for(rows[7])
            bad["counts"] = [bad["counts"][0], bad["counts"][2], bad["counts"][1]]
            res = sc.ask(bad)
            stats["bad_counts_rejected"] = not res.get("ok") and "counts mismatch" in str(res.get("error"))
            if not stats["bad_counts_rejected"]:
                failures.append("corrupted counts payload was not rejected with 'counts mismatch'")
            # Rust plane generator emits a 4-triple + quad-wing plane its encoder rejects.
            hand = [3] * 3 + [4] * 3 + [5] * 3 + [6] * 3 + [9] * 4 + [8, 11, 13, 17]
            deck = [x for x in range(3, 15) for _ in range(4)] + [17] * 4 + [20, 30]
            for v in hand:
                deck.remove(v)
            edge = dict(cmd="decide", first=hand[:17], second=deck[:17], third=deck[17:], bottom=hand[17:],
                        history=[], seat=0, hand=hand, counts=[20, 17, 17],
                        legal=[[8], [9, 9, 9, 9], [3, 3, 3, 4, 4, 4, 5, 5, 5, 6, 6, 6, 9, 9, 9, 9]])
            res = sc.ask(edge)
            stats["edge_skips_unencodable"] = bool(res.get("ok")) and res.get("stats", {}).get("legal_skipped") == 1
            stats["edge_action"] = res.get("action")
            if not stats["edge_skips_unencodable"]:
                failures.append("unencodable plane edge case was not skipped as expected")
        return stats, failures
    finally:
        sc.close()


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--fast", action="store_true", help="old quick slice: ADP only the first 2 deals")
    ap.add_argument("--timeout", type=float, default=900.0, help="per-request timeout in seconds")
    args = ap.parse_args()
    rows = [json.loads(l) for l in (REVIEW / "positions.jsonl").read_text(encoding="utf-8").splitlines()]
    if not rows:
        print("FAILED: positions.jsonl is empty", file=sys.stderr)
        return 1
    summary: dict = {}
    failures: list[str] = []
    for objective, trace in [("wp", "trace_wp_default.jsonl"), ("adp", "trace_adp_default.jsonl")]:
        stats, obj_failures = audit_objective(rows, objective, trace, trace, args.fast, args.timeout)
        summary[objective] = stats
        failures.extend(obj_failures)
        print(objective, json.dumps(stats, ensure_ascii=False))
    summary["failures"] = failures
    out = ROOT / "bench/verify_max_sidecar.json"
    out.write_text(json.dumps(summary, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print("wrote", out)
    if failures:
        print(f"FAILED: {len(failures)} problem(s)", file=sys.stderr)
        for f in failures[:20]:
            print(" -", f, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
