#!/usr/bin/env python3
"""Build a local test overlay of RAM-Full.iso without touching its bytes.
Run in a scratch directory with stream-initrd. This experiment is pinned to
the recorded moon-cranes master. Not a general ISO editor or a burner.
"""
from pathlib import Path
import hashlib
import struct
import subprocess
import sys
import zlib

SECTOR = 2048
TARGET = "7787ef3a9800ec7560f10538a4ab371230189d31953132682568a2c308f11323"
MASTER = Path(sys.argv[1]).resolve()
OUTPUT = Path("stream.qcow2")
NEW = Path("stream-initrd")
OLD, NEXT, ORIGINAL = 73502, 122181, 99677109


def check(ok, message):
    if not ok:
        raise ValueError(message)


def both(value):
    return struct.pack("<I", value) + struct.pack(">I", value)


def entries(header, vd, origin):
    def region(pos):
        start = int.from_bytes(header[pos+2:pos+6],"little") + origin
        length = int.from_bytes(header[pos+10:pos+14],"little")
        return start, length
    stack = [region(vd*SECTOR+156)]
    visited = set()
    while stack:
        lba, length = stack.pop()
        pos = lba*SECTOR
        end = pos+length
        check(lba not in visited and end <= 798*SECTOR, "Directory overlap")
        visited.add(lba)
        while pos<end:
            n = header[pos]
            if not n:
                pos = (pos//SECTOR+1)*SECTOR
                continue
            check(n>=34 and pos+n<=end,"Bad record")
            if header[pos+32]!=1 or header[pos+33]>1:
                if header[pos+25]&2:
                    stack.append(region(pos))
                else:
                    start, size = region(pos)
                    if size:
                        yield start, size, pos
            pos+=n


def write(offset, source):
    size = source.stat().st_size
    subprocess.run(["qemu-io","-f","qcow2","-c",
                    f"write -q -s {source.name} {offset} {size}",OUTPUT],check=True)


check(MASTER.is_file() and not OUTPUT.exists(),"Use the regular master and a fresh directory")
with MASTER.open("rb") as src:
    check(hashlib.file_digest(src,"sha256").hexdigest()==TARGET,"Wrong base ISO")
    src.seek(0)
    header = bytearray(src.read(815*SECTOR))
    src.seek(816*SECTOR)
    magic, first, end, m, n = struct.unpack("<8s4I",src.read(24))
    check(magic==b"DISGRAY1" and end==2297888,"Bad index")
    src.seek(32+m,1)
    mask = zlib.decompress(src.read(n))
    # Clear the exact footprint of the longer initrd by relocating only the
    # few GRUB files immediately before it to otherwise unused pure gray.
    new_size = NEW.stat().st_size
    start = NEXT-(new_size+SECTOR-1)//SECTOR
    check(67160<=start<OLD,"Unexpected initrd length")
    src.seek(OLD*SECTOR)
    with NEW.open("rb") as rd:
        check(src.read(ORIGINAL)==rd.read(ORIGINAL),"Wrong initrd prefix")
    records = list(entries(header,18,0))
    move = sorted((s,l) for s,l,p in records if s<OLD and (s*SECTOR+l)>start*SECTOR)
    low = min(s for s,l in move)
    span = OLD-low
    check(low>=67160 and not any(mask[low*32:NEXT*32]),"Overlaps mixed payload")
    # The first unused whole sector follows the last Ubuntu data word.
    remaining = 2927861760//8
    block = 4096
    for lba in range(first,end,block):
        count = int.from_bytes(mask[lba*32:(lba+block)*32],"little").bit_count()
        if count>=remaining:
            while remaining>0:
                remaining-=int.from_bytes(mask[lba*32:lba*32+32],"little").bit_count()
                lba+=1
            break
        remaining-=count
    check(remaining<=0,"Truncated payload")
    for space in range(lba,end-2740-span+1):
        if mask[space*32:(space+span)*32]==b"\xff"*(span*32):
            break
    else:
        raise ValueError("Insufficient unallocated gray run")
    src.seek(low*SECTOR)
    Path("relocated.bin").write_bytes(src.read(span*SECTOR))
    for vd,origin in [(16,0),(18,0),(32,16),(33,16)]:
        changed = 0
        for pos,size,at in entries(header,vd,origin):
            if (pos,size) in move:
                header[at+2:at+10]=both(space+pos-low-origin)
            elif pos==OLD:
                header[at+2:at+10]=both(start-origin)
                header[at+10:at+18]=both(new_size)
            else:
                continue
            changed+=1
        check(changed==len(move)+1,"Directory trees disagree")
    Path("directory.bin").write_bytes(header)
    print(f"Moved {len(move)} GRUB files ({span} sectors) to unused gray LBA {space}.")
    print(f"New initrd {new_size} bytes at {start}. First unused payload sector {lba}.")
subprocess.run(["qemu-img","create","-q","-f","qcow2","-F","raw","-b",str(MASTER),OUTPUT],check=True)
write(0,Path("directory.bin"))
write(space*SECTOR,Path("relocated.bin"))
write(start*SECTOR,NEW)
subprocess.run(["qemu-img","check","-q",OUTPUT],check=True)
