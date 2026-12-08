#!/usr/bin/env python3
"""
raw_acl_dump.py - look at a btsnoop log without any protocol assumptions.

Lists every ACL connection (handle) with its packet count, then dumps raw ACL
payload hex for a chosen handle so the true framing can be inspected by eye.

Usage:
    python raw_acl_dump.py btsnooz_hci.log                      # overview
    python raw_acl_dump.py btsnooz_hci.log --handle 11 --limit 40
    python raw_acl_dump.py btsnooz_hci.log --handle 11 --grep 3e   # frames containing byte 0x3e
"""

import argparse
import collections
import struct
import sys

sys.path.insert(0, "tools")
from analyze_btsnoop import read_records  # noqa: E402


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("log")
    ap.add_argument("--handle", type=lambda x: int(x, 0), default=None)
    ap.add_argument("--limit", type=int, default=30)
    ap.add_argument("--grep", default=None, help="only packets whose hex contains this byte")
    args = ap.parse_args()

    handles = collections.Counter()
    dirs = collections.defaultdict(collections.Counter)
    frames = []

    for ts_us, ptype, body, direction in read_records(args.log):
        if ptype != 0x02 or len(body) < 4:
            continue
        hf, dlen = struct.unpack("<HH", body[:4])
        handle = hf & 0x0FFF
        pb = (hf >> 12) & 0x03
        handles[handle] += 1
        dirs[handle][(pb, direction)] += 1
        if args.handle is not None and handle == args.handle:
            frames.append((ts_us, pb, direction, body[4:4 + dlen]))

    print(f"{'handle':>6} {'packets':>8}  (pb,dir) counts")
    print("-" * 70)
    for h, n in handles.most_common():
        detail = ", ".join(f"pb={pb}/dir={d}:{c}" for (pb, d), c in dirs[h].most_common())
        print(f"{h:>6} {n:>8}  {detail}")

    if args.handle is None:
        print("\nPick one with --handle and inspect raw payloads.")
        return

    print(f"\n--- raw ACL payloads for handle {args.handle} ---")
    t0 = frames[0][0] if frames else 0
    shown = 0
    for ts_us, pb, direction, payload in frames:
        hexs = payload.hex(" ")
        if args.grep and args.grep.lower() not in hexs:
            continue
        print(f"{(ts_us - t0) / 1e6:8.3f}s pb={pb} dir={direction} len={len(payload):4d} | {hexs[:200]}")
        shown += 1
        if shown >= args.limit:
            break
    print(f"\nshown {shown} of {len(frames)} packets on handle {args.handle}")


if __name__ == "__main__":
    main()
