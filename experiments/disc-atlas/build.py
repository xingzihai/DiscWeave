#!/usr/bin/env python3
"""Standalone radial atlas for the verified RAM-Full master, no optical access."""
import base64
import bisect
import json
from pathlib import Path
import hashlib
import sys

here = Path(__file__).resolve().parent
sys.path[:0] = [str(here.parents[1]/"tests"),str(here.parents[1]/"src/DiscImageStudio.Dvd")]
import verify_boot_iso as iso
import restore

if not __debug__:
    raise SystemExit("Run with Python assertions enabled")
root = Path(sys.argv[1]).resolve()
report = json.loads((root/"RAM-Full.json").read_text())
original = Path(json.loads((root/"RAM-Full-req.json").read_text())["bootIso"])
image = root/"RAM-Full.iso"
assert original.is_file() and image.is_file()
first, end, doc, mask = restore.header(image, None)
assert (first,end)==(3413,2297888) and doc["files"][0]["sha256"].lower()==iso.EXPECTED
stat = report["stats"]
lo,hi=stat["bootstrapStart"],stat["bootstrapEnd"]
assert (lo,hi)==(67160,130627)
# Prefix counts in bytes every 256 sectors. Resolve final sectors by
# popcount, preserving exact boundaries even in non-aligned shared sectors.
step = 256
rank = [0]
for lba in range(first,end,step):
    rank.append(rank[-1]+int.from_bytes(mask[lba*32:(lba+step)*32],"little").bit_count()*8)
assert rank[-1]==stat["grayBytes"]

def locate(offset):
    group=bisect.bisect_right(rank,offset)-1
    at=rank[group]
    lba=first+group*step
    while lba<end:
        at+=int.from_bytes(mask[lba*32:lba*32+32],"little").bit_count()*8
        if at>offset:
            return lba
        lba+=1
    raise ValueError("Truncated map")

def spans(offset,length):
    start,stop=locate(offset),locate(offset+length-1)+1
    if start<lo and stop>hi:
        return [[start,lo],[hi,stop]]
    assert start>=hi or stop<=lo
    return [[start,stop]]

items=[]
def add(group,name,length,intervals):
    assert all(0<=a<b<=end for a,b in intervals)
    items.append([group,name,length,intervals])

def tree(f):
    entries,_=iso.read_tree(f,18,0)
    return [("/".join(path),lba,size) for path,(lba,size) in entries.items()]

with original.open("rb") as src:
    assert hashlib.file_digest(src,"sha256").hexdigest()==iso.EXPECTED
    original_files = sorted(tree(src),key=lambda x:x[1])
    last=0
    for name,lba,size in original_files:
        offset=lba*2048
        assert offset>=last
        if last<offset:
            add(2,"ISO 元数据或对齐填充",offset-last,spans(last,offset-last))
        add(0,name,size,spans(offset,size))
        last=offset+size
    tail=original.stat().st_size-last
    if tail: add(2,"ISO 尾部与 EFI 分区",tail,spans(last,tail))
    assert sum(n for _,_,n,_ in items)==original.stat().st_size
    assert locate(original.stat().st_size-1)==2212713

with image.open("rb") as master:
    for name,lba,size in tree(master):
        if lo<=lba<hi:
            add(1,name,size,[[lba,lba+(size+2047)//2048]])
add(3,"系统区、目录与 BIOS",815*2048,[[0,815]])
add(3,"灰区索引与清单",stat["indexBytes"],[[816,first]])
add(3,"外层 EFI 系统分区",2574*2048,[[end-2740,end-166]])
add(3,"末端保留区与备份 GPT",166*2048,[[end-166,end]])
add(4,"未承载文件的灰色填充",stat["grayBytes"]-stat["fileBytes"],[[2212714,end-2740]])
def embed(name):
    return "data:image/png;base64,"+base64.b64encode((root/name).read_bytes()).decode("ascii")

template=(here/"viewer.html").read_text()
page=(template.replace("__ART__",embed("RAM-Full.png")).replace("__DATA__",embed("RAM-Full-map.png"))
      .replace("__ITEMS__",json.dumps(items,ensure_ascii=False,separators=(",",":")).replace("<",r"\u003c")))
output = root/"lab"/"disc-atlas.html"
output.write_text(page)
print("Nonempty inner files / records",len(original_files),len(items))
print("Payload and sector bounds checked.",output)
