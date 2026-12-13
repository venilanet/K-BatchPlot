"""离线验证 VectorDigit 的扫描线算法：用 SimHei 真实字形轮廓跑一遍，看 ASCII 成图是否像数字。"""
import struct

PATH = "C:/Windows/Fonts/simhei.ttf"
data = open(PATH, "rb").read()

numTables = struct.unpack(">H", data[4:6])[0]
T = {}
for i in range(numTables):
    o = 12 + i * 16
    tag = data[o:o + 4].decode("latin1")
    off, length = struct.unpack(">II", data[o + 8:o + 16])
    T[tag] = (off, length)

head = T["head"][0]
unitsPerEm = struct.unpack(">H", data[head + 18:head + 20])[0]
indexToLoc = struct.unpack(">h", data[head + 50:head + 52])[0]
loca = T["loca"][0]
glyf = T["glyf"][0]

cm = T["cmap"][0]
n = struct.unpack(">H", data[cm + 2:cm + 4])[0]
sub = None
for i in range(n):
    pid, eid, off = struct.unpack(">HHI", data[cm + 4 + i * 8: cm + 12 + i * 8])
    s = cm + off
    if struct.unpack(">H", data[s:s + 2])[0] == 4:
        sub = s
assert sub, "no format4 cmap"


def gid_for(ch):
    code = ord(ch)
    segX2 = struct.unpack(">H", data[sub + 6:sub + 8])[0]
    seg = segX2 // 2
    endO = sub + 14
    startO = endO + segX2 + 2
    deltaO = startO + segX2
    rangeO = deltaO + segX2
    for i in range(seg):
        end = struct.unpack(">H", data[endO + i * 2:endO + i * 2 + 2])[0]
        if code <= end:
            start = struct.unpack(">H", data[startO + i * 2:startO + i * 2 + 2])[0]
            if code < start:
                return 0
            delta = struct.unpack(">h", data[deltaO + i * 2:deltaO + i * 2 + 2])[0]
            ro = struct.unpack(">H", data[rangeO + i * 2:rangeO + i * 2 + 2])[0]
            if ro == 0:
                return (code + delta) & 0xFFFF
            addr = rangeO + i * 2 + ro + (code - start) * 2
            g = struct.unpack(">H", data[addr:addr + 2])[0]
            return (g + delta) & 0xFFFF if g else 0
    return 0


def contours(gid):
    if indexToLoc == 0:
        a = struct.unpack(">H", data[loca + gid * 2:loca + gid * 2 + 2])[0] * 2
        b = struct.unpack(">H", data[loca + gid * 2 + 2:loca + gid * 2 + 4])[0] * 2
    else:
        a = struct.unpack(">I", data[loca + gid * 4:loca + gid * 4 + 4])[0]
        b = struct.unpack(">I", data[loca + gid * 4 + 4:loca + gid * 4 + 8])[0]
    if a == b:
        return []
    g = glyf + a
    nc = struct.unpack(">h", data[g:g + 2])[0]
    if nc < 0:
        raise SystemExit("composite glyph, skip")
    ends = [struct.unpack(">H", data[g + 10 + i * 2:g + 10 + i * 2 + 2])[0] for i in range(nc)]
    npts = ends[-1] + 1
    p = g + 10 + nc * 2
    ilen = struct.unpack(">H", data[p:p + 2])[0]
    p += 2 + ilen
    flags = []
    while len(flags) < npts:
        f = data[p]
        p += 1
        flags.append(f)
        if f & 8:
            c = data[p]
            p += 1
            flags.extend([f] * c)
    flags = flags[:npts]
    xs = []
    v = 0
    for f in flags:
        if f & 2:
            d = data[p]
            p += 1
            v += d if f & 16 else -d
        elif not (f & 16):
            v += struct.unpack(">h", data[p:p + 2])[0]
            p += 2
        xs.append(v)
    ys = []
    v = 0
    for f in flags:
        if f & 4:
            d = data[p]
            p += 1
            v += d if f & 32 else -d
        elif not (f & 32):
            v += struct.unpack(">h", data[p:p + 2])[0]
            p += 2
        ys.append(v)
    out = []
    s0 = 0
    for e in ends:
        pts = [(xs[i], ys[i], flags[i] & 1) for i in range(s0, e + 1)]
        s0 = e + 1
        out.append(pts)
    return out


def flatten(pts, steps=6):
    idx = next((i for i, p in enumerate(pts) if p[2]), None)
    if idx is None:
        # 全为控制点：在末点与首点之间插一个隐含的曲线上的点（TrueType 允许这种轮廓）
        a, b = pts[-1], pts[0]
        mid = ((a[0] + b[0]) / 2.0, (a[1] + b[1]) / 2.0, 1)
        pts = [mid] + list(pts)
        idx = 0
    pts = pts[idx:] + pts[:idx]
    res = [(pts[0][0], pts[0][1])]
    cur = pts[0]
    i = 1
    while i <= len(pts):
        p = pts[i % len(pts)]
        if p[2]:
            res.append((p[0], p[1]))
            cur = p
            i += 1
        else:
            nxt = pts[(i + 1) % len(pts)]
            for s in range(1, steps + 1):
                t = s / steps
                x = (1 - t) ** 2 * cur[0] + 2 * (1 - t) * t * p[0] + t * t * nxt[0]
                y = (1 - t) ** 2 * cur[1] + 2 * (1 - t) * t * p[1] + t * t * nxt[1]
                res.append((x, y))
            cur = nxt
            i += 2
    return res


MAXBANDS = 40


def build(ch, steps=6):
    gid = gid_for(ch)
    loops = [[(x / unitsPerEm, -y / unitsPerEm) for (x, y) in flatten(c, steps)] for c in contours(gid)]
    loops = [l for l in loops if len(l) >= 3]
    minx = min(p[0] for l in loops for p in l)
    maxx = max(p[0] for l in loops for p in l)
    miny = min(p[1] for l in loops for p in l)
    maxy = max(p[1] for l in loops for p in l)
    loops = [[(x - minx, y - miny) for (x, y) in l] for l in loops]
    w, h = maxx - minx, maxy - miny

    allY = sorted(p[1] for l in loops for p in l)
    levels = []
    for y in allY:
        if not levels or y - levels[-1] > 1e-6:
            levels.append(y)
    bands = len(levels) - 1

    quads = []
    for k in range(len(levels) - 1):
        ya, yb = levels[k], levels[k + 1]
        if yb - ya < 1e-6:
            continue
        cr = []
        for l in loops:
            for i in range(len(l)):
                p = l[i]
                q = l[(i + 1) % len(l)]
                lo, hi = min(p[1], q[1]), max(p[1], q[1])
                if hi - lo < 1e-9:
                    continue
                if lo > ya + 1e-9 or hi < yb - 1e-9:
                    continue
                t0 = (ya - p[1]) / (q[1] - p[1])
                t1 = (yb - p[1]) / (q[1] - p[1])
                xa = p[0] + (q[0] - p[0]) * t0
                xb = p[0] + (q[0] - p[0]) * t1
                cr.append((xa, xb, (xa + xb) * 0.5))
        if len(cr) < 2:
            continue
        cr.sort(key=lambda t: t[2])
        for i in range(0, len(cr) - 1, 2):
            c0, c1 = cr[i], cr[i + 1]
            q = (ya, yb, min(c0[0], c1[0]), max(c0[0], c1[0]),
                 min(c0[1], c1[1]), max(c0[1], c1[1]))
            if q[3] - q[2] < 1e-6 and q[5] - q[4] < 1e-6:
                continue
            quads.append(q)
    return w, h, quads, bands


def ascii_art(ch, rows=30, cols=26, steps=6):
    w, h, quads, bands = build(ch, steps)
    grid = [[" "] * cols for _ in range(rows)]
    for r in range(rows):
        y = h * (1.0 - (r + 0.5) / rows)
        for (y0, y1, xl0, xr0, xl1, xr1) in quads:
            if y < y0 or y > y1:
                continue
            t = (y - y0) / (y1 - y0) if y1 > y0 else 0.0
            xl = xl0 + (xl1 - xl0) * t
            xr = xr0 + (xr1 - xr0) * t
            c0 = max(0, int(xl / w * cols + 0.5))
            c1 = min(cols - 1, int(xr / w * cols - 0.5))
            for c in range(c0, c1 + 1):
                grid[r][c] = "#"
    return w, h, quads, bands, "\n".join("".join(row) for row in grid)


for steps in (6, 3):
    print("############ 曲线离散 steps=%d ############" % steps)
    for ch in ["1", "0", "8", "2", "9"]:
        w, h, quads, bands, art = ascii_art(ch, steps=steps)
        print("=" * 44)
        print("digit %s : ink w=%.4f h=%.4f em, 精确段(%d) quads=%d, 宽高比=%.3f" % (ch, w, h, bands, len(quads), w / h))
        print(art)
