"""Can a compute pipeline's root signature be predicted from its shader alone?

For every compute pipeline in a recording: the shader's resource use (from its reflection
data: highest register + 1 for samplers, textures/buffers, constant buffers, GPU-written
resources), quantized the way Unreal 4's D3D12 back end does, against the root signature
the game used. Prints whether shader -> root signature is a function, and of what.

  python tools/compute_layouts.py <recording glidepath_pipelines.bin>
"""
import struct, sys, collections

rec = open(sys.argv[1], "rb").read()
shaders, pipes = {}, []
q = 16
while q + 5 <= len(rec):
    kind = chr(rec[q]); n = struct.unpack_from("<I", rec, q + 1)[0]; pay = rec[q + 5:q + 5 + n]; q += 5 + n
    if kind == "S": shaders[pay[:16]] = pay[16:]
    elif kind == "P": pipes.append(pay[4:])


def counts(code):
    """(samplers, srvs, cbs, uavs) = highest register + 1 of each kind, from the declarations at the
    start of the shader's code (SHEX): Unreal strips the reflection data (RDEF) from shipped shaders."""
    nchunks = struct.unpack_from("<I", code, 28)[0]
    for c in range(nchunks):
        off = struct.unpack_from("<I", code, 32 + c * 4)[0]
        if code[off:off + 4] not in (b"SHEX", b"SHDR"): continue
        size = struct.unpack_from("<I", code, off + 4)[0]
        d = off + 8
        ntok = struct.unpack_from("<I", code, d + 4)[0]
        toks = struct.unpack_from("<%dI" % ntok, code, d)
        out = [0, 0, 0, 0]; i = 2
        KIND = {0x5A: 0, 0x58: 1, 0xA1: 1, 0xA2: 1, 0x59: 2, 0x9C: 3, 0x9D: 3, 0x9E: 3}
        while i < ntok:
            t = toks[i]; op = t & 0x7FF
            if op == 0x35:                       # custom data: its length is the next token
                ln = toks[i + 1]
            else:
                ln = (t >> 24) & 0x7F
            if ln == 0: break
            if op in KIND:
                j = i + 1
                if t & 0x80000000:               # extended opcode tokens
                    while toks[j] & 0x80000000: j += 1
                    j += 1
                operand = toks[j]; j += 1
                if operand & 0x80000000:         # extended operand tokens
                    while toks[j] & 0x80000000: j += 1
                    j += 1
                reg = toks[j]                    # first index: the register
                out[KIND[op]] = max(out[KIND[op]], reg + 1)
            i += ln
        return tuple(out)
    return None


def pow2(n):
    p = 1
    while p < n: p *= 2
    return p


def quant(c):
    s, r, b, u = c
    return (min(16, pow2(s)) if s else 0, min(64, pow2(r)) if r else 0, b if b <= 2 else min(16, pow2(b)), min(16, pow2(u)) if u else 0)


rows = []; templates = collections.Counter()
for key in pipes:
    subs = []; k = 0; cs = rs = None
    while k + 8 <= len(key):
        ty, ln = struct.unpack_from("<II", key, k); pay = key[k + 8:k + 8 + ln]; k += 8 + ln
        if ty == 6 and struct.unpack_from("<I", pay, 16)[0]: cs = pay[:16]; subs.append((ty, "CS"))
        elif ty == 0: rs = pay; subs.append((ty, "RS"))
        else: subs.append((ty, pay))
    if cs is None: continue
    templates[tuple(subs)] += 1
    code = shaders.get(cs)
    c = counts(code) if code else None
    rows.append((cs, rs, c))

print(f"{len(rows)} compute pipelines, {len(set(r[0] for r in rows))} compute shaders, {len(set(r[1] for r in rows))} root signatures among them")
print(f"pipeline shapes apart from the shader and the root signature: {len(templates)}")
for t, n in templates.most_common(3): print("  ", n, [(ty, p if isinstance(p, str) else p.hex()) for ty, p in t])
per_shader = collections.defaultdict(set)
for cs, rs, c in rows: per_shader[cs].add(rs)
print("shaders used with more than one root signature:", sum(1 for v in per_shader.values() if len(v) > 1))
for name, f in (("raw counts", lambda c: c), ("quantized like Unreal", quant)):
    m = collections.defaultdict(set); ex = collections.Counter()
    for cs, rs, c in rows:
        if c is None: continue
        m[f(c)].add(rs); ex[f(c)] += 1
    amb = {k: v for k, v in m.items() if len(v) > 1}
    print(f"{name}: {len(m)} distinct shapes -> {len(set(x for v in m.values() for x in v))} root signatures; shapes with more than one: {len(amb)}")
    if name.startswith("quant"):
        for k in sorted(m): print("   (samplers, srvs, cbs, uavs) =", k, "->", [x.hex()[:8] for x in m[k]], f"({ex[k]} pipelines)")
