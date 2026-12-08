#!/usr/bin/env python3
"""
analyze_btsnoop.py - find the head-tracking stream in an Android HCI snoop log.

Takes a `btsnoop_hci.log` captured on a phone while the Sony Sound Connect app was
running (with head tracking toggled), reassembles the RFCOMM conversations, and ranks
every logical channel by frame rate. A pose/IMU feed shows up as one DLCI with a
steady 10-100 Hz cadence of identical-length payloads.

Usage:
    python analyze_btsnoop.py btsnoop_hci.log
    python analyze_btsnoop.py btsnoop_hci.log --min-rate 5 --dump-dlci 12

Only the Python standard library is used.
"""

import argparse
import collections
import struct
import sys


def read_records(path):
    """Yield (ts_us, packet_type, payload) from a btsnoop file."""
    with open(path, "rb") as f:
        data = f.read()

    magic = data[:8]
    if magic != b"btsnoop\x00":
        raise SystemExit("not a btsnoop file (bad magic)")
    version, datalink = struct.unpack(">II", data[8:16])
    if datalink not in (1001, 1002):
        raise SystemExit(f"unsupported datalink type {datalink} (expected H1/H4 HCI)")

    off = 16
    while off + 24 <= len(data):
        orig_len, incl_len, flags, drops, ts_hi, ts_lo = struct.unpack(">IIIIII", data[off:off + 24])
        off += 24
        blob = data[off:off + incl_len]
        off += incl_len
        if not blob:
            continue
        ts_us = (ts_hi & 0xFFFFFFFF) * 1_000_000 + ts_lo
        direction = (flags >> 0) & 0x01  # 0 = sent from host, 1 = received

        if datalink == 1002:
            ptype, body = blob[0], blob[1:]
        else:
            ptype, body = 0x02, blob  # H1 has no type byte

        yield ts_us, ptype, body, direction


def l2cap_streams(path):
    """Yield (cid, psm, payload, ts_us, direction) for every complete L2CAP SDU."""
    partial = {}    # (handle, cid) -> dict(buf, need, ts, dir)
    psms = {}       # scid -> psm

    for ts_us, ptype, body, direction in read_records(path):
        if ptype != 0x02 or len(body) < 4:
            continue
        hf, dlen = struct.unpack("<HH", body[:4])
        handle = hf & 0x0FFF
        pb = (hf >> 12) & 0x03
        chunk = body[4:4 + dlen]
        if not chunk:
            continue

        if pb in (0x00, 0x02):  # start of a new L2CAP PDU
            if len(chunk) < 4:
                continue
            l2len, cid = struct.unpack("<HH", chunk[:4])
            payload = chunk[4:]
            if len(payload) >= l2len:
                yield_payload = payload[:l2len]
                # control channel: decode CONNECTION REQUEST/RESPONSE to map PSM
                if cid == 0x0001 and len(yield_payload) >= 4:
                    code = yield_payload[0]
                    if code in (0x02, 0x03):  # connection request / response
                        scid = struct.unpack("<H", yield_payload[2:4])[0]
                        if code == 0x02 and len(yield_payload) >= 8:
                            psm = struct.unpack("<H", yield_payload[4:6])[0]
                            psms[scid] = psm
                else:
                    yield cid, psms.get(cid, -1), yield_payload, ts_us, direction
            else:
                partial[(handle, cid)] = {"buf": bytearray(payload), "need": l2len, "ts": ts_us, "dir": direction}
        elif pb == 0x01:  # continuation
            keys = [k for k in partial if k[0] == handle]
            if not keys:
                continue
            key = keys[0]
            st = partial[key]
            st["buf"] += chunk
            if len(st["buf"]) >= st["need"]:
                del partial[key]
                yield key[1], psms.get(key[1], -1), bytes(st["buf"][:st["need"]]), st["ts"], st["dir"]


def rfcomm_frames(payload):
    """
    Split an RFCOMM payload into (dlci, control, data) tuples.
    Handles the single RFCOMM frame per L2CAP PDU case (the normal one) and
    falls back gracefully for aggregates.
    """
    out = []
    i = 0
    n = len(payload)
    while i + 3 <= n:
        addr = payload[i]
        ctrl = payload[i + 1]
        if ctrl not in (0xEF, 0x03, 0x73, 0x43, 0x63, 0x0F, 0xFF, 0xE3, 0x83):
            break  # not a plausible RFCOMM control byte
        dlci = addr >> 2
        ln = payload[i + 2]
        if ln & 0x01:
            length = ln >> 1
            hdr = 3
        else:
            if i + 3 >= n:
                break
            length = (ln >> 1) | (payload[i + 3] << 7)
            hdr = 4
        start = i + hdr
        end = start + length
        if end + 1 > n:  # needs a trailing FCS byte
            break
        out.append((dlci, ctrl, payload[start:end]))
        i = end + 1
    return out


def sony_mdr(payload):
    """Try to pull a Sony MDR frame (0x3E ... 0x3C) out of a payload."""
    start = payload.find(b"\x3e")
    if start < 0:
        return None
    end = payload.find(b"\x3c", start + 1)
    if end < 0:
        return None
    body = bytearray()
    i = start + 1
    while i < end:
        if payload[i] == 0x3D and i + 1 < end:
            body.append(payload[i + 1] + 0x10)
            i += 2
        else:
            body.append(payload[i])
            i += 1
    if len(body) < 7:
        return None
    if sum(body[:-1]) & 0xFF != body[-1]:
        return None
    dtype, seq = body[0], body[1]
    length = struct.unpack(">I", bytes(body[2:6]))[0]
    data = bytes(body[6:6 + length])
    return dtype, seq, data


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("log")
    ap.add_argument("--min-rate", type=float, default=0.0,
                    help="only report channels at or above this frame rate (Hz)")
    ap.add_argument("--dump-dlci", action="append", default=[],
                    help="write every payload of this DLCI to dlci-<n>.txt")
    args = ap.parse_args()

    stats = collections.defaultdict(lambda: {
        "count": 0, "first": None, "last": None, "lens": collections.Counter(),
        "samples": [], "distinct": set(), "mdr": collections.Counter(),
    })
    mdr_examples = {}

    for cid, psm, payload, ts_us, direction in l2cap_streams(args.log):
        if psm not in (-1, 0x0003):  # keep RFCOMM (and unknown-but-dynamic) channels
            continue
        for dlci, ctrl, data in rfcomm_frames(payload):
            key = (dlci, direction)
            st = stats[key]
            st["count"] += 1
            if st["first"] is None:
                st["first"] = ts_us
            st["last"] = ts_us
            st["lens"][len(data)] += 1
            if len(st["samples"]) < 12:
                st["samples"].append(data[:64].hex(" "))
            if len(st["distinct"]) < 4096:
                st["distinct"].add(data[:64])

            hit = sony_mdr(data)
            if hit:
                st["mdr"][hit[0]] += 1
                mdr_examples.setdefault(hit[0], (data[:96].hex(" "), ts_us))
                mdr_examples.setdefault((hit[0], "len"), len(hit[2]))

            for want in args.dump_dlci:
                if str(dlci) == want:
                    with open(f"dlci-{dlci}.txt", "a", encoding="utf-8") as fh:
                        fh.write(f"{ts_us} {direction} {len(data):4d} {data.hex(' ')}\n")

    print(f"\n{'DLCI':>5} {'dir':>3} {'frames':>7} {'rate_Hz':>8} {'distinct':>8} {'len(top)':>18}  sample")
    print("-" * 120)

    rows = []
    for (dlci, direction), st in stats.items():
        span = (st["last"] - st["first"]) / 1e6 if st["count"] > 1 else 0.0
        rate = (st["count"] - 1) / span if span > 0 else 0.0
        rows.append((rate, dlci, direction, st))
    rows.sort(reverse=True)

    for rate, dlci, direction, st in rows:
        if rate < args.min_rate:
            continue
        top_lens = ",".join(f"{ln}x{c}" for ln, c in st["lens"].most_common(3))
        sample = st["samples"][0] if st["samples"] else ""
        print(f"{dlci:>5} {direction:>3} {st['count']:>7} {rate:>8.1f} {len(st['distinct']):>8} {top_lens:>18}  {sample}")

    if mdr_examples:
        print("\nSony MDR data types seen:")
        for dtype in sorted(k for k in mdr_examples if isinstance(k, int)):
            total = sum(st["mdr"][dtype] for st in stats.values())
            print(f"  type={dtype:>3}  frames={total:>6}  example: {mdr_examples[dtype][0]}")

    print("\nHint: a head-tracking feed is a single DLCI with a steady 10-100 Hz cadence,")
    print("      identical payload length and a payload that changes every frame.")
    print("      Re-run with --min-rate 5 to hide background chatter.")


if __name__ == "__main__":
    sys.exit(main())
