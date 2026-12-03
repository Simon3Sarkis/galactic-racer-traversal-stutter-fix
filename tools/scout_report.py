"""Reads glidepath_scout.txt: for every pipeline the game asked for, how long
before that was the last of its shaders first seen in memory?"""
import sys, collections

seen = {}          # digest -> first time in memory
passes = []        # (time, MB, ms)
pipes = []         # (time, kind, digests)
for line in open(sys.argv[1], encoding="ascii", errors="replace"):
    p = line.split()
    if not p: continue
    if p[0] == "S": seen.setdefault(p[2], float(p[1]))
    elif p[0] == "P": pipes.append((float(p[1]), p[2], p[3:]))
    elif p[0] == "#" and len(p) > 2 and p[1] == "pass":
        try: passes.append((float(p[4]), float(p[6]), float(p[10])))
        except (ValueError, IndexError): pass

after = float(sys.argv[2]) if len(sys.argv) > 2 else 0.0
print(f"shaders seen in memory: {len(seen)} | pipelines asked for: {len(pipes)} | scan passes: {len(passes)}")
if passes: print("scan passes (at s, MB, took ms):", ", ".join(f"{t:.0f}s/{mb:.0f}MB/{ms:.0f}ms" for t, mb, ms in passes[:12]))
for kind, name in (("g", "graphics"), ("c", "compute")):
    rows = [(t, d) for t, k, d in pipes if k == kind and t >= after]
    if not rows: print(f"{name}: none after {after:.0f} s"); continue
    buckets = collections.Counter(); never = 0
    for t, digs in rows:
        times = [seen.get(x) for x in digs]
        if any(x is None for x in times): never += 1; continue
        lead = t - max(times)
        b = "after the request (not ahead)" if lead <= 0 else "0-2 s ahead" if lead < 2 else "2-10 s ahead" if lead < 10 else "10-60 s ahead" if lead < 60 else "over 60 s ahead"
        buckets[b] += 1
    print(f"{name} pipelines asked for after {after:.0f} s: {len(rows)}")
    for b in ("over 60 s ahead", "10-60 s ahead", "2-10 s ahead", "0-2 s ahead", "after the request (not ahead)"):
        if buckets[b]: print(f"   shaders in memory {b}: {buckets[b]}")
    if never: print(f"   a shader never seen in memory by the scan: {never}")
