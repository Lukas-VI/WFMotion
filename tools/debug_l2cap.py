#!/usr/bin/env python3
"""debug_l2cap.py - dump raw L2CAP/RFCOMM payloads from a btsnoop log.

Used to sanity check analyze_btsnoop.py: prints, per L2CAP CID, how many SDUs,
the raw length distribution, and hex dumps of the first few payloads (with the
RFCOMM header fields decoded).
"""

import collections
import struct
import sys

sys.path.insert(0, "tools")
from analyze_btsnoop import l2cap_streams  # noqa: E402


def main(path, limit=5):
    per_cid = collections.defaultdict(list)
    for cid, psm, payload, ts, direction in l2cap_streams(path):
        per_cid[(cid, psm, direction)].append(payload)

    print(f"{'cid':>6} {'psm':>6} {'dir':>3} {'sdus':>5}  lens(top)  first payloads")
    print("-" * 110)
    for (cid, psm, direction), sdus in sorted(per_cid.items()):
        lens = collections.Counter(len(s) for s in sdus)
        top = ",".join(f"{n}x{c}" for n, c in lens.most_common(4))
        print(f"{cid:>6} {psm:>6} {direction:>3} {len(sdus):>5}  {top}")
        for s in sdus[:limit]:
            if len(s) >= 3:
                addr, ctrl = s[0], s[1]
                dlci = addr >> 2
                ln = s[2]
                print(f"        addr=0x{addr:02X} (dlci={dlci}) ctrl=0x{ctrl:02X} lenbyte=0x{ln:02X} "
                      f"| {s[:48].hex(' ')}")
            else:
                print(f"        | {s[:48].hex(' ')}")
        print()


if __name__ == "__main__":
    main(sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 5)
