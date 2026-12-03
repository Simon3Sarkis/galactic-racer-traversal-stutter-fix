"""Compares the failed shader copies Glidepath dumped (glidepath_badcopies.bin, [Shaders]
AheadDump = 1) with the real shader code from a recording: is a failed copy compressed,
cut short, or stale?

  python tools/badcopies.py <glidepath_badcopies.bin> <recording glidepath_pipelines.bin>
"""
import struct, sys, collections

rec = open(sys.argv[2], "rb").read()
real = {}
q = 16
while q + 5 <= len(rec):
    kind = chr(rec[q]); n = struct.unpack_from("<I", rec, q + 1)[0]
    if kind == "S": real[rec[q + 5:q + 21]] = rec[q + 21:q + 5 + n]
    q += 5 + n

d = open(sys.argv[1], "rb").read()
q = 0; rows = []
while q + 40 <= len(d) and d[q:q + 4] == b"BADC":
    dg = d[q + 4:q + 20]; size, got = struct.unpack_from("<II", d, q + 20); addr, = struct.unpack_from("<Q", d, q + 28); t, = struct.unpack_from("<f", d, q + 36)
    raw = d[q + 40:q + 40 + got]; q += 40 + got
    rows.append((dg, size, got, addr, t, raw))
print(f"{len(rows)} failed copies of {len(set(r[0] for r in rows))} shaders; {len(real)} real shaders in the recording")

kinds = collections.Counter(); shown = 0
for dg, size, got, addr, t, raw in rows:
    before, body = raw[:128], raw[128:]
    r = real.get(dg)
    if r is None: kinds["shader not in the recording"] += 1; continue
    same = 0
    while same < min(len(body), len(r)) and body[same] == r[same]: same += 1
    # how much of the real shader's bytes reappear at all (compressed data shares almost nothing)
    tail_match = sum(1 for i in range(same, min(len(body), len(r))) if body[i] == r[i])
    rest = min(len(body), len(r)) - same
    if same == len(r): kind = "identical (should have passed)"
    elif len(body) < len(r) and same == len(body): kind = "cut short by unreadable memory"
    elif rest and tail_match / rest > 0.9: kind = "same shader with a few bytes different"
    elif same >= 36: kind = f"plain start, then different after {same // 64 * 64}+ bytes"
    else: kind = "only the header matches"
    kinds[kind] += 1
    if shown < 12:
        shown += 1
        print(f"\n{dg.hex()[:16]} size {size} at {addr:#x} t={t:.0f}s: {kind}; first {same} bytes equal, {tail_match}/{rest} of the rest equal")
        print("  before:", before[-24:].hex())
        print("  copy  :", body[same:same + 32].hex(), "| real:", r[same:same + 32].hex())
print()
for k, n in kinds.most_common(): print(f"{n:5d}  {k}")
