"""Merges Glidepath recordings (glidepath_pipelines.bin) into one: every shader,
root signature and pipeline that is in any of them, once.

  python tools/merge_recordings.py <out.bin> <in1.bin> <in2.bin> [...]
"""
import struct, sys

out = None; seen = {"S": set(), "R": set(), "P": set()}; counts = {"S": 0, "R": 0, "P": 0}
for path in sys.argv[2:]:
    src = open(path, "rb").read()
    assert src[:8] == b"GPPSO001", path + " is not a Glidepath recording"
    if out is None: out = bytearray(src[:16])
    assert src[8:16] == out[8:16], path + " was recorded with another version of the game"
    q = 16
    while q + 5 <= len(src):
        kind = chr(src[q]); n = struct.unpack_from("<I", src, q + 1)[0]
        if q + 5 + n > len(src) or kind not in seen: break
        pay = src[q + 5:q + 5 + n]
        ident = pay[:16] if kind == "S" else pay[:8] if kind == "R" else pay[4:]
        if ident not in seen[kind]:
            seen[kind].add(ident); counts[kind] += 1; out += src[q:q + 5 + n]
        q += 5 + n
open(sys.argv[1], "wb").write(out)
print(f"{counts['P']} pipelines, {counts['S']} shaders, {counts['R']} root signatures -> {sys.argv[1]} ({len(out) / 1048576:.0f} MB)")
