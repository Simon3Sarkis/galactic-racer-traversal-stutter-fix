"""Checks the DXBC container checksum algorithm (a modified MD5 over everything after the
first 20 bytes) against every shader in a recording: computed == the 16 bytes stored at
offset 4. Glidepath uses it to verify a shader found in memory that no recipe names.

  python tools/dxbc_checksum.py <recording glidepath_pipelines.bin>
"""
import math, struct, sys

S = [7, 12, 17, 22] * 4 + [5, 9, 14, 20] * 4 + [4, 11, 16, 23] * 4 + [6, 10, 15, 21] * 4
K = [int(abs(math.sin(i + 1)) * 2 ** 32) & 0xFFFFFFFF for i in range(64)]


def transform(state, block):
    a, b, c, d = state
    m = struct.unpack("<16I", block)
    for i in range(64):
        if i < 16: f = (b & c) | (~b & d); g = i
        elif i < 32: f = (d & b) | (~d & c); g = (5 * i + 1) % 16
        elif i < 48: f = b ^ c ^ d; g = (3 * i + 5) % 16
        else: f = c ^ (b | ~d); g = (7 * i) % 16
        f = (f + a + K[i] + m[g]) & 0xFFFFFFFF
        a, d, c = d, c, b
        b = (b + ((f << S[i]) | (f >> (32 - S[i])))) & 0xFFFFFFFF
    return [(x + y) & 0xFFFFFFFF for x, y in zip(state, (a, b, c, d))]


def dxbc_checksum(code):
    data = code[20:]
    n = len(data)
    bits = (n * 8) & 0xFFFFFFFF
    bits2 = ((bits >> 2) | 1) & 0xFFFFFFFF
    state = [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476]
    full = n - n % 64
    for i in range(0, full, 64): state = transform(state, data[i:i + 64])
    last = data[full:]
    if len(last) >= 56:
        state = transform(state, last + b"\x80" + b"\0" * (63 - len(last)))
        state = transform(state, struct.pack("<I", bits) + b"\0" * 56 + struct.pack("<I", bits2))
    else:
        block = struct.pack("<I", bits) + last + b"\x80"
        block += b"\0" * (60 - len(block)) + struct.pack("<I", bits2)
        state = transform(state, block)
    return struct.pack("<4I", *state)


if __name__ == "__main__":
    rec = open(sys.argv[1], "rb").read()
    q = 16; ok = bad = 0
    while q + 5 <= len(rec):
        kind = chr(rec[q]); n = struct.unpack_from("<I", rec, q + 1)[0]; pay = rec[q + 5:q + 5 + n]; q += 5 + n
        if kind != "S": continue
        code = pay[16:]
        if code[:4] != b"DXBC": continue
        if dxbc_checksum(code) == code[4:20]: ok += 1
        else: bad += 1
        if ok + bad >= 600: break
    print(f"checksum matches for {ok} shaders, differs for {bad}")
