"""HyperDou-Max sidecar: line-delimited JSON over stdin/stdout for the C# assistant.

The upstream search is designed to be zero-leak (see HyperDou README / verify_zero_leak.py):
in limited redistribution tests the action did not change with how the unseen cards are
split between the other seats. The host therefore sends one valid full-deal completion
plus the public move history, and this process replays the deal from turn 0 before asking
the model for its move. Note: the bounded/parallel Rust solver keeps a process-wide
transposition table, so repeating the same position can still flip an action near the
override threshold; keep the process resident and audit with fixed thread counts.

Host cross-checks sent with every decision: seat (0=landlord,1=down,2=up), hand, counts
in environment seat order, and legal (the host's encoded legal move set). The sidecar
replays the history, verifies seat/counts/hand, intersects its candidates with legal,
and skips candidates its own encoder rejects.

Protocol (one JSON object per line, UTF-8):
  -> {"cmd": "ping"}
  <- {"ok": true}
  -> {"cmd": "decide", "first": [..17..], "second": [..17..], "third": [..17..],
      "bottom": [..3..], "history": [[..], ..], "seat": 0, "hand": [..], "counts": [..], "legal": [[..], ..],
      "known_world": false}
     first  = automatic landlord's 17 cards before the 3 bottom cards are added
     second = landlord's next seat (landlord_down), third = landlord's previous seat (landlord_up)
     card values use the AlphaDou encoding: 3..14 (3..A), 17 (2), 20 (small joker), 30 (big joker)
     history lists every played/turn action in order ([] = pass)
     known_world (experiment, default false): when true the endgame solver uses the
     exact real-world opponent hands from the replayed deal (repeated 32x) instead
     of Yomi particles; trace reports known_world / known_world_used / known_skip.
  <- {"ok": true, "action": [..], "elapsed_ms": 123.4, "stats": {...}, "trace": {...}}
     stats holds integer counters only; trace is the structured per-decision record
     (source, bp_move, eg/dag tried+override flags, finish_python, legal counts...).
  <- {"ok": false, "error": "..."}
  -> {"cmd": "quit"}

All comments and logs go to stderr; stdout carries protocol lines only.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import sys
import time
import traceback
from pathlib import Path


def parse_args() -> argparse.Namespace:
    ap = argparse.ArgumentParser()
    ap.add_argument("--model-dir", required=True, help="folder holding hyperdou/, doudizhu_rs.pyd and weights/")
    ap.add_argument("--objective", default="wp", choices=["wp", "adp"])
    ap.add_argument("--endgame-cards", type=int, default=24)
    ap.add_argument("--farmer-mode", default="strict_eg16", choices=["blueprint", "strict_eg16", "full"],
                    help="official farmer search policy: blueprint / strict_eg16 (default) / full")
    ap.add_argument("--force-search", action="store_true",
                    help="experiment: bypass the blueprint-confidence short-circuit (search every decision)")
    ap.add_argument("--conf-landlord", type=float, default=0.80)
    ap.add_argument("--conf-farmer", type=float, default=0.68)
    ap.add_argument("--midgame-dag", action="store_true",
                    help="experiment: enable midgame DAG search even for objective=wp (official WP disables it)")
    ap.add_argument("--blueprint-only", action="store_true",
                    help="experiment: return the chain-decoded blueprint argmax without any search")
    ap.add_argument("--selftest", action="store_true", help="run one local self-play step and exit")
    return ap.parse_args()


def load_player(model_dir: Path, args: argparse.Namespace):
    sys.path.insert(0, str(model_dir))
    import torch

    threads = int(os.environ.get("HYPERDOU_THREADS", "0") or "0")
    if threads > 0:
        torch.set_num_threads(threads)
    from hyperdou.max_player import HyperDouMaxPlayer

    weights = model_dir / "weights"
    player = HyperDouMaxPlayer(
        actor_ckpt=weights / "hyperdou_net_v1.0_bf16.pt",
        yomi_ckpt=weights / "yomi_ftt_v1.0.pt",
        search_value_ckpt=weights / "search_value_v1.0.pt",
        device="cpu",
        objective=args.objective,
        endgame_cards=args.endgame_cards,
        farmer_search_mode=args.farmer_mode,
    )
    player.adapter.conf_landlord = args.conf_landlord
    player.adapter.conf_farmer = args.conf_farmer
    player.adapter.force_search = args.force_search
    player.adapter.blueprint_only = args.blueprint_only
    if args.midgame_dag:
        player.adapter.enable_midgame_dag = True
    return player


def decide(player, first, second, third, bottom, history, hero_seat=None, legal=None, hand=None, counts=None,
           known_world=False):
    t0 = time.perf_counter()
    before = dict(player.stats)
    adapter = player.adapter
    adapter.legal_override = None
    if known_world and not hasattr(adapter, "known_world"):
        raise RuntimeError("known_world requested but adapter has no known_world switch")
    player.reset(list(first), list(second), list(third), list(bottom), mode="pure")
    # Replay from turn 0, restoring the hero's own temporal KV cache on its
    # turns (sync_move only marks empty slots for everyone, which dropped the
    # hero's past decisions). hero_seat is validated against history parity.
    hero = player.replay_history(history, hero_seat)
    seat_hands = adapter.rs_env.seat_hands()
    if counts is not None and [len(seat_hands[s]) for s in range(3)] != [int(c) for c in counts]:
        raise ValueError(f"seat counts mismatch: env {[len(h) for h in seat_hands]} host {list(counts)}")
    if hand is not None and sorted(int(c) for c in hand) != sorted(int(c) for c in seat_hands[hero]):
        raise ValueError("hero hand mismatch after replay")
    skipped = 0
    if legal is not None:
        rust_keys = {tuple(sorted(int(c) for c in m)) for m in adapter.rs_env.legal_actions()}
        allowed = set()
        for move in legal:
            act = [int(c) for c in move]
            key = tuple(sorted(act))
            if key not in rust_keys:
                continue
            try:
                adapter.ftt_env.encode_external_macro(act)
            except Exception:  # noqa: BLE001 - Rust generated a move it cannot encode
                skipped += 1
                continue
            allowed.add(key)
        if not allowed:
            raise RuntimeError("no legal move in the host-supplied candidate set")
        adapter.legal_override = allowed
    if player.env.done:
        raise RuntimeError("position is already finished after replaying history")
    if hasattr(adapter, "known_world"):
        adapter.known_world = bool(known_world)
    try:
        action = player.act()
    finally:
        if hasattr(adapter, "known_world"):
            adapter.known_world = False
    elapsed = (time.perf_counter() - t0) * 1000.0
    delta = {k: int(player.stats[k] - before.get(k, 0)) for k in player.stats if player.stats[k] != before.get(k, 0)}
    if skipped:
        delta["legal_skipped"] = skipped
    if hero != len(history) % 3:
        raise RuntimeError("hero seat mismatch")
    trace = dict(getattr(adapter, "last_trace", {}) or {})
    trace["known_world_requested"] = bool(known_world)
    return [int(c) for c in action], elapsed, delta, trace


def selftest(player) -> int:
    import random

    deck = [r for r in range(3, 15) for _ in range(4)] + [17] * 4 + [20, 30]
    rng = random.Random(20261228)
    rng.shuffle(deck)
    first, second, third, bottom = sorted(deck[:17]), sorted(deck[17:34]), sorted(deck[34:51]), sorted(deck[51:54])
    history = []
    # Self-play a few moves to obtain a non-trivial public history, then time a decide call.
    for _ in range(6):
        action, _, _, _ = decide(player, first, second, third, bottom, history)
        history.append(action)
    action, ms, delta, trace = decide(player, first, second, third, bottom, history)
    print(f"selftest ok: action={action} elapsed={ms:.1f}ms stats={delta} trace={trace}", file=sys.stderr)
    return 0


def main() -> int:
    args = parse_args()
    model_dir = Path(args.model_dir).resolve()
    out = sys.stdout
    sys.stdout = sys.stderr  # anything the library prints must not corrupt the protocol

    def send(obj) -> None:
        out.write(json.dumps(obj, separators=(",", ":")) + "\n")
        out.flush()

    try:
        t0 = time.perf_counter()
        player = load_player(model_dir, args)
        load_ms = (time.perf_counter() - t0) * 1000.0
    except Exception as ex:  # noqa: BLE001 - report every startup failure over the protocol
        traceback.print_exc()
        send({"ok": False, "fatal": True, "error": f"{type(ex).__name__}: {ex}"})
        return 2

    if args.selftest:
        return selftest(player)

    adapter = player.adapter
    digests = {}
    for rel in ("max_sidecar.py", "doudizhu_rs.pyd", "hyperdou/pub_mmd_dls.py", "hyperdou/max_player.py",
                "weights/hyperdou_net_v1.0_bf16.pt", "weights/yomi_ftt_v1.0.pt", "weights/search_value_v1.0.pt"):
        try:
            digests[rel] = hashlib.sha256((model_dir / rel).read_bytes()).hexdigest()[:16]
        except OSError:
            digests[rel] = None
    send({
        "ok": True,
        "ready": True,
        "protocol": 2,
        "objective": str(getattr(adapter, "objective", args.objective)),
        "farmer_mode": str(getattr(adapter, "farmer_search_mode", args.farmer_mode)),
        "force_search": bool(getattr(adapter, "force_search", args.force_search)),
        "blueprint_only": bool(getattr(adapter, "blueprint_only", args.blueprint_only)),
        "midgame_dag_requested": bool(args.midgame_dag),
        "midgame_dag_effective": bool(getattr(adapter, "enable_midgame_dag", args.midgame_dag)),
        "endgame_cards": int(getattr(adapter, "endgame_cards", args.endgame_cards)),
        "conf_landlord": float(getattr(adapter, "conf_landlord", args.conf_landlord)),
        "conf_farmer": float(getattr(adapter, "conf_farmer", args.conf_farmer)),
        "node_budget": 30000,
        "threads_torch": int(os.environ.get("HYPERDOU_THREADS", "0") or "0"),
        "threads_rayon": os.environ.get("RAYON_NUM_THREADS"),
        "python": sys.version.split()[0],
        "torch": getattr(__import__("torch"), "__version__", "?"),
        "load_ms": round(load_ms, 1),
        "digests": digests,
    })

    for raw in sys.stdin:
        raw = raw.strip()
        if not raw:
            continue
        try:
            req = json.loads(raw)
        except Exception as ex:  # noqa: BLE001
            send({"ok": False, "error": f"bad json: {ex}"})
            continue
        cmd = req.get("cmd")
        if cmd == "quit":
            break
        if cmd == "ping":
            send({"ok": True})
            continue
        if cmd != "decide":
            send({"ok": False, "error": f"unknown cmd: {cmd}"})
            continue
        try:
            action, elapsed, delta, trace = decide(
                player, req["first"], req["second"], req["third"], req["bottom"], req.get("history", []),
                req.get("seat"), req.get("legal"), req.get("hand"), req.get("counts"),
                known_world=bool(req.get("known_world", False)),
            )
            send({"ok": True, "action": action, "elapsed_ms": round(elapsed, 1), "stats": delta, "trace": trace})
        except Exception as ex:  # noqa: BLE001
            traceback.print_exc()
            send({"ok": False, "error": f"{type(ex).__name__}: {ex}"})
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
