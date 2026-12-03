"""Checks the idea behind Lz4Extract on a dump (glidepath_badcopies.bin): each failed copy is an
LZ4 block holding [the engine's header for the shader][the shader]; decoding from the right
start, some bytes before the plain "DXBC" run, must give the recorded shader.

  python tools/badcopies_lz4.py <glidepath_badcopies.bin> <recording>
"""
import struct, sys, zlib, collections

rec = open(sys.argv[2], "rb").read()
real = {}
q = 16
while q + 5 <= len(rec):
    kind = chr(rec[q]); n = struct.unpack_from("<I", rec, q + 1)[0]
    if kind == "S": real[rec[q + 5:q + 21]] = rec[q + 21:q + 5 + n]
    q += 5 + n


def extract(buf, start, lit_run, size, leadmax=4096):
    s = start; out = bytearray(); lead = None; need = leadmax + size
    while True:
        if s >= len(buf): return None
        token = buf[s]; s += 1
        lit = token >> 4
        if lit == 15:
            while True:
                if s >= len(buf): return None
                b = buf[s]; s += 1; lit += b
                if b != 255: break
        if lead is None:
            if s <= lit_run < s + lit: lead = len(out) + (lit_run - s); need = lead + size   # the run holds the header
            elif s > lit_run: return None
        if s + lit > len(buf): lit = len(buf) - s
        out += buf[s:s + lit]; s += lit
        if lead is not None and len(out) >= need: return bytes(out[lead:lead + size]), lead
        if s + 2 > len(buf): return None
        off = buf[s] | (buf[s + 1] << 8); s += 2
        if not off or off > len(out): return None
        ln = token & 15
        if ln == 15:
            while True:
                if s >= len(buf): return None
                b = buf[s]; s += 1; ln += b
                if b != 255: break
        ln += 4
        for _ in range(ln): out.append(out[-off])
        if lead is not None and len(out) >= need: return bytes(out[lead:lead + size]), lead
        if lead is None and len(out) > leadmax: return None


d = open(sys.argv[1], "rb").read()
q = 0; res = collections.Counter(); backs = collections.Counter(); leads = collections.Counter()
while q + 40 <= len(d) and d[q:q + 4] == b"BADC":
    dg = d[q + 4:q + 20]; size, got = struct.unpack_from("<II", d, q + 20)
    raw = d[q + 40:q + 40 + got]; q += 40 + got
    r = real.get(dg)
    if r is None: res["not in the recording"] += 1; continue
    p = 128; ok = False
    for back in range(2, 127):                       # every start: the header may sit inside a longer literal run
        got2 = extract(raw, p - back, p, size)
        if got2 and got2[0] == r:
            ok = True; backs[back] += 1; leads[got2[1]] += 1; break
    res["unpacks to the recorded shader" if ok else "does not unpack"] += 1
for k, n in res.most_common(): print(f"{n:5d}  {k}")
print("bytes from the block's start to the header:", dict(backs.most_common(8)))
print("bytes of engine header before the shader:", dict(leads.most_common(8)))
