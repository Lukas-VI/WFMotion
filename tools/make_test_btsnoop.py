#!/usr/bin/env python3
"""
make_test_btsnoop.py - build a small synthetic btsnoop log so
tools/analyze_btsnoop.py can be smoke-tested without a phone capture.

Creates test-btsnoop.log containing:
  * one L2CAP connection request opening an RFCOMM channel (PSM 3)
  * 30 frames x 20 bytes on DLCI 12 at ~50 Hz (looks like a pose feed)
  * 3 background frames on DLCI 4
"""

import struct

MICRO = [0]


def mdr(dtype, seq, data):
    body = bytes([dtype, seq]) + struct.pack(">I", len(data)) + data
    body += bytes([sum(body) & 0xFF])
    out = bytearray()
    for b in body:
        if b in (0x3C, 0x3D, 0x3E):
            out += bytes([0x3D, b - 0x10])
        else:
            out.append(b)
    return b"\x3e" + bytes(out) + b"\x3c"


def rfcomm(dlci, data):
    addr = (dlci << 2) | 1 | 2
    if len(data) < 128:
        lb = bytes([(len(data) << 1) | 1])
    else:
        lb = bytes([(len(data) << 1) & 0xFF, len(data) >> 7])
    frame = bytes([addr, 0xEF]) + lb + data
    fcs = 0
    for b in frame:
        fcs = (fcs + b) & 0xFF
    return frame + bytes([fcs])


def l2cap(cid, payload):
    return struct.pack("<HH", len(payload), cid) + payload


def acl(handle, pdu):
    hf = handle | (0x02 << 12)
    return struct.pack("<HH", hf, len(pdu)) + pdu


records = []


def add(ptype, body, step_us=20000):
    MICRO[0] += step_us
    sec, usec = divmod(MICRO[0], 1_000_000)
    records.append(struct.pack(">IIIIII", len(body) + 1, len(body) + 1, 0, 0, 1000 + sec, usec)
                   + bytes([ptype]) + body)


# L2CAP connection request -> SCID 0x0041, PSM 3 (RFCOMM)
cr = struct.pack("<BBHH", 0x02, 1, 0x0041, 0x0003) + struct.pack("<H", 0x0000)
add(0x02, acl(0x000B, l2cap(0x0001, cr)))

for i in range(30):                                   # pose-like stream on DLCI 12
    add(0x02, acl(0x000B, l2cap(0x0041, rfcomm(12, mdr(30, i & 0xFF, bytes([i & 0xFF] * 16))))))

for i in range(3):                                    # background chatter on DLCI 4
    add(0x02, acl(0x000B, l2cap(0x0041, rfcomm(4, mdr(14, i, b"\x01\x02\x03")))))

with open("test-btsnoop.log", "wb") as f:
    f.write(b"btsnoop\x00" + struct.pack(">II", 1, 1002))
    for r in records:
        f.write(r)
print(f"wrote test-btsnoop.log with {len(records)} records")
