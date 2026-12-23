#!/usr/bin/env python3
"""Offline Disc Image Studio gray archive decoder. Python 3.10+, standard library only."""
import argparse
import base64
import bisect
import errno
import functools
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import tempfile
import zlib

SECTOR = 2048
PART = 1 << 30
CHUNK = 4 << 20


def require(ok, message):
    if not ok:
        raise ValueError(message)


def locate(base, name):
    for candidate in (name, name.lower()):
        p = base / candidate
        if p.is_file() and not p.is_symlink():
            return p
    raise FileNotFoundError(name)


def exact(source, size):
    data = source.read(size)
    while len(data) < size:
        piece = source.read(size-len(data))
        require(piece, "Truncated archive")
        data += piece
    return data


def parse_index(src, lba, copy=False, origin=64):
    h = exact(src, 56)
    magic, start, end, m, n = struct.unpack("<8s4I", h[:24])
    require(magic in (b"DISGRAY1", b"DISGRAY2") and 64 < start < end <= 2300000, "Invalid gray archive")
    sectors = (56 + m + n + 2047) // SECTOR
    v2 = magic == b"DISGRAY2"
    if v2:
        require(lba == (origin+sectors if copy else origin) and start == origin + 2*sectors, "Invalid mirrored index")
    else:
        require(not copy and start == lba + sectors, "Invalid archive offset")
    require(m <= 32 << 20 and n <= 80 << 20, "Invalid index size")
    doc, index = exact(src, m), exact(src, n)
    sha = hashlib.sha256(h[:24] + bytes(32))
    sha.update(doc)
    sha.update(index)
    require(sha.digest() == h[24:], "Index SHA-256 mismatch")
    dec = zlib.decompressobj()
    mask = dec.decompress(index, end * 32 + 1)
    require(dec.eof and not dec.unused_data and len(mask) == end * 32, "Invalid gray mask")
    doc = json.loads(doc)
    require(isinstance(doc, dict) and v2 == ("guard" in doc), "Inconsistent guard metadata")
    return start, end, doc, memoryview(mask)


def header(image, base):
    problem = None
    # Read the primary first. A damaged raw header can be located independently
    # of the directory on a mounted disc using the record in sector 63.
    for attempt in range(5 if image else 2):
        try:
            if image:
                with image.open("rb") as src:
                    origin = 64
                    if attempt >= 3:
                        # GRUB PVD volume size precedes a one-sector mirror locator.
                        src.seek(16 * SECTOR)
                        pvd = exact(src, 84)
                        require(pvd[:6] == b"\x01CD001", "Invalid boot volume")
                        origin = 1 + struct.unpack_from("<I", pvd, 80)[0]
                        require(64 < origin < 2300000, "Invalid boot prefix")
                    if attempt in (1,4):
                        src.seek((origin-1) * SECTOR)
                        magic, lba, neg = struct.unpack("<8sII", exact(src,16))
                        require(magic == b"DISDIR02" and lba^neg == 0xffffffff and
                                origin < lba < 2300000, "Invalid mirror locator")
                    else:
                        lba = 816 if attempt == 2 else origin
                    src.seek(lba * SECTOR)
                    result = parse_index(src,lba,attempt in (1,4),origin)
            else:
                path = locate(base, "BACKUP.BIN" if attempt else "INDEX.BIN")
                with path.open("rb") as src:
                    result = parse_index(src,64+((path.stat().st_size+2047)//SECTOR if attempt else 0),bool(attempt))
            if attempt in (1,4):
                print("Recovered index from BACKUP.BIN",flush=True)
            return result
        except (OSError, ValueError, zlib.error) as exc:
            if problem is None:
                problem = exc
    raise problem


def resilient_read(source, size):
    """Split failed optical reads and leave placeholders at their exact offsets."""
    pos = source.tell()
    try:
        return exact(source,size)
    except OSError as err:
        if err.errno != errno.EIO:
            raise
        if size == SECTOR:
            source.seek(pos+size)
            return bytes(size)
        half = size // (2*SECTOR) * SECTOR
        source.seek(pos)
        return resilient_read(source,half) + resilient_read(source,size-half)


def blocks(image, base, start, end, first=None, volume_end=None, resilient=False):
    first = start if first is None else first
    volume_end = end if volume_end is None else volume_end
    read = resilient_read if resilient else exact
    left = (end-start)*SECTOR
    pos = (start-first)*SECTOR
    while left:
        if image:
            path, offset, length = image, first*SECTOR+pos, left
        else:
            part, offset = divmod(pos,PART)
            path = locate(base, f"SLOT{part:02}.BIN")
            size = min((volume_end-first)*SECTOR-part*PART, PART)
            require(path.stat().st_size == size, "Unexpected part length")
            length = min(left,size-offset)
        with path.open("rb",buffering=0 if resilient else -1) as source:
            source.seek(offset)
            while length:
                n = min(length,CHUNK)
                buf = read(source,n)
                pos += n
                length -= n
                left -= n
                yield buf


def runs(image, base, start, end, mask, **options):
    offset = start * 32
    for block in blocks(image, base, start, end, **options):
        length = len(block) // 64
        num = int.from_bytes(mask[offset:offset+length], "little")
        bits = format(num, f"0{length*8}b")[::-1]
        offset += length
        view = memoryview(block)
        for run in re.finditer("1+", bits):
            yield view[run.start()*8:run.end()*8]


def gf(a,b):
    result = 0
    while b:
        if b&1:
            result ^= a
        a <<= 1
        if a&256:
            a ^= 0x11d
        b >>= 1
    return result


@functools.lru_cache(maxsize=1)
def field():
    rows = [bytes(gf(x,y) for y in range(256)) for x in range(256)]
    return rows, [0] + [row.index(1) for row in rows[1:]]


def recover_group(group, columns, k, block):
    # A missing column is a whole, hash-invalidated block. Work over bytes
    # using translate + a single integer XOR for each 64 KiB buffer.
    erased = [c for c in range(k) if columns[c] is None]
    rows = [r for r in range(k,k+5) if columns[r] is not None][:len(erased)]
    require(len(rows) == len(erased), f"Group {group}: more than five losses, missing data {erased}")
    mul, inv = field()
    def scale(v,x):
        return int.from_bytes(v.translate(mul[x]),"little")
    a, rhs = [], []
    for row in rows:
        a.append([inv[row^c] for c in erased])
        acc = int.from_bytes(columns[row],"little")
        for c,value in enumerate(columns[:k]):
            if value is not None:
                acc ^= scale(value,inv[row^c])
        rhs.append(acc.to_bytes(block,"little"))
    for j in range(len(rows)):
        # Every leading minor of this Cauchy submatrix is nonsingular.
        f = inv[a[j][j]]
        require(f, "Singular recovery matrix")
        a[j] = [mul[f][v] for v in a[j]]
        rhs[j] = rhs[j].translate(mul[f])
        for i in range(len(rows)):
            if i == j:
                continue
            f = a[i][j]
            a[i] = [x^mul[f][y] for x,y in zip(a[i],a[j])]
            rhs[i] = (int.from_bytes(rhs[i],"little") ^ scale(rhs[j],f)).to_bytes(block,"little")
    return dict(zip(erased,rhs))


def guarded_runs(image, base, start, end, mask, doc, length):
    guard = doc["guard"]
    block = 2048
    while block < 65536 and length > block*100:
        block *= 2
    count = max(1,(length+block-1)//block)
    groups = (count+99)//100
    k = (count+groups-1)//groups
    require(guard["version"] == 2 and guard["block"] == block and guard["groups"] == groups and
            guard["k"] == k and guard["m"] == 5 and guard["padding"] == k*groups*block-length,
            "Unexpected recovery geometry")
    table = base64.b64decode(guard["digests"],validate=True)
    require(len(table) == (k+5)*groups*32, "Invalid digest table")
    step = 256
    prefix = [0]
    for s in range(start,end,step):
        size = int.from_bytes(mask[s*32:min(s+step,end)*32],"little").bit_count()*8
        prefix.append(prefix[-1]+size)
    require(prefix[-1] >= (k+5)*groups*block, "Insufficient gray slots")
    def good(i, data):
        return hashlib.sha256(data).digest() == table[i*32:(i+1)*32]
    def read_block(i):
        pos = i*block
        a = bisect.bisect_right(prefix,pos)-1
        b = bisect.bisect_left(prefix,pos+block)
        off = pos-prefix[a]
        raw = bytearray()
        for span in runs(image,base,start+a*step,min(end,start+b*step),mask,
                         first=start,volume_end=end,resilient=True):
            raw.extend(span)
        return bytes(raw[off:off+block])
    saved = {}
    def fix(i):
        g = i%groups
        raw = []
        for col in range(k+5):
            bid = col*groups+g
            buf = read_block(bid)
            raw.append(buf if good(bid,buf) else None)
        if raw[i//groups] is not None:
            return raw[i//groups]
        for col,data in recover_group(g,raw,k,block).items():
            bid = col*groups+g
            require(good(bid,data),f"Recovery failed for block {bid}")
            if bid>=i:
                saved[bid] = data
            if len(saved)>128:
                del saved[max(saved)]
        print(f"Repaired group {g}, block {i}",flush=True)
        return saved.pop(i)
    buf = bytearray()
    bid = 0
    for span in runs(image,base,start,end,mask,resilient=True):
        buf.extend(span)
        p = 0
        while len(buf)-p >= block:
            data = bytes(buf[p:p+block])
            p += block
            if not good(bid,data):
                data = saved.pop(bid) if bid in saved else fix(bid)
            yield memoryview(data)
            bid += 1
            if bid == count:
                return
        if p:
            del buf[:p]
    raise ValueError("Incomplete guard stream")


def output_path(root, name):
    require(isinstance(name, str) and len(name) <= 4096, "Invalid path")
    parts = name.split("/")
    for part in parts:
        require(part not in ("", ".", "..") and not re.search(r"[\\:\x00]", part),
                "Invalid archive file name")
        if os.name == "nt":
            require(not Path(part).is_reserved() and part == part.rstrip(". "), "Invalid Windows name")
    return root.joinpath(*parts)


def unpack(dest, image=None, base=None):
    base = base or Path(__file__).resolve().parent
    require(not os.path.lexists(dest), "Use a new destination folder")
    start, end, doc, mask = header(image, base)
    if image:
        require(image.stat().st_size == end * SECTOR, "Image length mismatch")
    files = doc["files"]
    total = sum(x["size"] for x in files)
    require(0 <= total <= (end - start)*SECTOR, "Invalid file size")
    reader = (guarded_runs(image,base,start,end,mask,doc,total) if "guard" in doc
              else runs(image, base, start, end, mask))
    span = memoryview(b"")
    done = 0
    report_at = 0
    # Never merge results into an existing directory. Failed checks leave no output.
    with tempfile.TemporaryDirectory(dir=dest.parent) as td:
        root = Path(td) / "files"
        root.mkdir()
        for name in doc["directories"]:
            output_path(root, name).mkdir(parents=True, exist_ok=True)
        for entry in files:
            path = output_path(root, entry["path"])
            left = entry["size"]
            require(isinstance(left, int) and left >= 0, "Invalid file size")
            digest = hashlib.sha256()
            with path.open("xb") as out:
                while left:
                    if not span:
                        span = next(reader, None)
                        require(span is not None, "Incomplete payload")
                    n = min(left, len(span))
                    digest.update(span[:n])
                    out.write(span[:n])
                    span = span[n:]
                    left -= n
                    done += n
                    if done >= report_at:
                        print(f"Read {done} / {total}", flush=True)
                        report_at = done + (64 << 20)
            require(digest.hexdigest().upper() == entry["sha256"], f"SHA-256 mismatch: {entry['path']}")
        reader.close()
        require(not os.path.lexists(dest), "Destination exists")
        root.rename(dest)
    print(f"Verified {len(files)} files, {done} bytes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path, help="new output folder")
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--image", type=Path, help="ISO file, no mounting required")
    group.add_argument("--folder", type=Path, help="mounted disc or directory with INDEX.BIN and SLOT parts")
    args = parser.parse_args()
    try:
        unpack(args.destination.absolute(), args.image, args.folder)
    except (OSError, ValueError, TypeError, KeyError, zlib.error) as problem:
        parser.exit(1, str(problem) + "\n")
