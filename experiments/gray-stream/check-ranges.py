#!/usr/bin/env python3
"""Check the exact native decoder on random unaligned ranges and damaged data.
Usage: python3 check-ranges.py gray-stream dis-chunks RAM-Full.iso ubuntu.iso
The disk reader is never run against a device. The damaged test file is temporary.
"""
from pathlib import Path
import random
import struct
import subprocess
import sys
import tempfile

reader, table, image, original = (Path(a).resolve() for a in sys.argv[1:])
assert __debug__ and all(x.is_file() for x in (reader, table, image, original))
size = 2927861760
assert original.stat().st_size == size
rng = random.Random(98301)
ranges = [(0,0),(0,1),(2046,5),(262143,17),(0,262145),(size-17,17),(size,0)]
for _ in range(256):
    offset = rng.randrange(size)
    ranges.append((offset, min(rng.randrange(1,66000), size-offset)))
ranges += [(offset, 16384) for offset in (0,0,0,1<<20,2<<20,0)]
requests = "".join(f"{a} {n}\n" for a,n in ranges).encode()
proc = subprocess.run([reader,image,table],input=requests,capture_output=True,check=True)
print(proc.stderr.decode().strip())
with original.open("rb") as src:
    pos = 0
    for offset, count in ranges:
        src.seek(offset)
        assert proc.stdout[pos:pos+count]==src.read(count), (offset,count)
        pos+=count
    assert pos==len(proc.stdout)
print(len(ranges), "selected ranges equal the original,", pos, "bytes returned")
for name, req in (("past EOF",f"{size} 1\n"),("oversize","0 18446744073709551615\n")):
    bad = subprocess.run([reader,image,table],input=req.encode(),capture_output=True)
    assert bad.returncode==1 and not bad.stdout, name
print("Out-of-bounds reads refused")
with tempfile.TemporaryDirectory() as temp:
    sample = Path(temp)/"damaged-sample.bin"
    with image.open("rb") as src:
        src.seek(816*2048)
        magic, start = struct.unpack("<8sI",src.read(12))
        assert magic==b"DISGRAY1" and start<10000
        src.seek(0)
        fragment = bytearray(src.read(start*2048+524288))
    def request():
        sample.write_bytes(fragment)
        return subprocess.run([reader,sample,table],input=b"0 4096\n",capture_output=True)
    assert request().returncode==0
    for index in (start*2048,816*2048+70):
        fragment[index]^=1
        error=request()
        assert error.returncode==1 and not error.stdout
        print("Rejected one changed byte at",index, "before returning any data.")
        fragment[index]^=1
