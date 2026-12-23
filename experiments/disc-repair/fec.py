#!/usr/bin/env python3
"""DISFEC01 lab, a repairable tail for the DISGRAY1 Ubuntu Server layout."""
import argparse, hashlib, json, os, tempfile, zlib
from pathlib import Path
import numpy as np
from format_v1 import (S, WINDOW, LBA, GROUPS, CODED, LENGTH, SOURCE, Layout, Disc,
                       digest, require)
from stripes import K, M, BLOCK, CELL, TooMany, repair_group, encode, accelerate

FULL=(1<<(BLOCK//CELL))-1
DATA=K*GROUPS*BLOCK

def symbols(disc,layout,limit):
    for a,b,slots,l,r,lo,hi in layout.pieces(0,limit):
        piece=np.frombuffer(disc.read(a,b),dtype="V8")[slots][l:r]
        require(piece.nbytes==hi-lo,"Slot map disagreement")
        yield lo,hi,piece.view(np.uint8)

def checksums(blocks):
    return b''.join(hashlib.sha256(part).digest() for part in blocks.reshape(-1,BLOCK))

def build(image,original,output):
    require(original.is_file() and original.stat().st_size==LENGTH,"Expected original Ubuntu ISO")
    require(not os.path.lexists(output),"Output exists")
    with Disc(image) as disc:
        layout=Layout(disc.primary(),disc.end)
        # Check both physical data and the independently supplied reference.
        hashed=hashlib.sha256()
        with original.open("rb") as src:
            for lo,hi,chunk in symbols(disc,layout,LENGTH):
                require(chunk.tobytes()==src.read(hi-lo),f"Payload mismatch at {lo}")
                hashed.update(chunk)
        require(hashed.hexdigest()==SOURCE,"Unsupported original")
        data=np.memmap(original,dtype=np.uint8,mode="r")
        rows=data[:(K-1)*GROUPS*BLOCK].reshape(K-1,-1)
        last=np.zeros(GROUPS*BLOCK,dtype=np.uint8)
        last[:LENGTH-rows.size]=data[rows.size:]
        arrays=[*rows,last]
        parity=encode(arrays)
        table=checksums(rows)+checksums(last)+checksums(parity)
        require(digest(data)==SOURCE,"Original changed")
        extra=np.zeros(CODED-LENGTH,dtype=np.uint8)
        extra[DATA-LENGTH:]=parity.reshape(-1)
        start=layout.tail_start
        suffix=disc.read(start,disc.end)
        for a,b,slots,l,r,lo,hi in layout.pieces(LENGTH,CODED):
            raw=np.frombuffer(suffix,dtype='V8',offset=(a-start)*S,count=(b-a)*256)
            indices=np.flatnonzero(slots)[l:r]
            raw[indices]=extra[lo-LENGTH:hi-LENGTH].view('V8')
        def write(ranges,contents):
            pos=0
            for a,b in ranges:
                require(layout.prefix[a]>=CODED and np.all(layout.mask[a:b]==255),"Not a free run")
                count=min(len(contents)-pos,(b-a)*S)
                at=(a-start)*S
                suffix[at:at+count]=contents[pos:pos+count]
                pos+=count
            require(pos==len(contents),"Extent too small")
        plan=layout.plan
        write(plan["index"],layout.raw)
        for runs in plan["tables"]:write(runs,table)
        head=layout.metadata(digest(table))
        require(len(head)<=(WINDOW-1)*S,"Anchor needs space for live repair directory")
        live=layout.live_map(digest(table))
        for a in plan["anchors"]:
            write([(a,a+WINDOW)],head)
            write([(a+WINDOW-1,a+WINDOW)],live)
        # Independent comparison of changed words to the original ink mask.
        changed=0
        for i in range(start,disc.end,2048):
            j=min(i+2048,disc.end)
            before=np.frombuffer(disc.read(i,j),dtype='V8')
            after=np.frombuffer(suffix,dtype='V8',offset=(i-start)*S,count=(j-i)*256)
            diff=before!=after
            bits=np.unpackbits(layout.mask[i:j],bitorder="little").view(np.bool_)
            require(not np.any(diff & ~bits),"Changed an ink or bootstrap word")
            if i==start:
                used=(LENGTH-int(layout.prefix[i]))//8
                require(not np.any(diff[bits][:used]),"Changed the end of the payload")
            changed+=int(diff.sum())
        with output.open('xb') as dst:
            dst.write(suffix)
        spans=plan["index"]+sum(plan["tables"],[])
        meta=(sum(b-a for a,b in spans)+WINDOW*2)*S
        return dict(version=1,groups=GROUPS,first_lba=start,suffix_bytes=len(suffix),
                    suffix_sha256=digest(suffix),payload_sha256=hashed.hexdigest(),
                    index_bytes=len(layout.raw),table_bytes=len(table),parity_bytes=parity.nbytes,
                    padded_bytes=DATA-LENGTH,meta_bytes=meta,gray_free=int(layout.prefix[-1])-CODED-meta,
                    changed_gray_words=changed,changed_ink_words=0,plan=plan)

def mark(mapping,lo,hi):
    if hi<=lo:return
    for i in range(lo//BLOCK,(hi-1)//BLOCK+1):
        a=max(lo-i*BLOCK,0)//CELL
        b=(min(hi-i*BLOCK,BLOCK)+CELL-1)//CELL
        mapping[i]=mapping.get(i,0)|(((1<<(b-a))-1)<<a)

def audit(blocks,table):
    actual=checksums(blocks)
    require(len(table)==len(actual),"Bad table length")
    return np.flatnonzero(np.frombuffer(table,'V32')!=np.frombuffer(actual,'V32')).tolist()

def fix(blocks,table,known,whole=False):
    bad=audit(blocks,table)
    grouped={}
    for i in bad:
        group=i%GROUPS
        grouped.setdefault(group,{})[i//GROUPS]=FULL if whole else known.get(i,FULL)
    cube=blocks.reshape(K+M,GROUPS,BLOCK)
    for g,loss in grouped.items():
        repair_group(cube[:,g],loss,g)
    # Never trust a hinted position without verifying the entire repaired block.
    for i in bad:
        require(hashlib.sha256(blocks[i]).digest()==table[i*32:i*32+32],
                f"Additional unknown damage in block {i}, re-evaluate as whole-block loss")
    return len(bad),len(grouped)

def read_coded(disc):
    layout,table,found=disc.open_protected()
    buf=np.empty(CODED,dtype=np.uint8)
    for lo,hi,chunk in symbols(disc,layout,CODED):
        buf[lo:hi]=chunk
    known={}
    for a,b in disc.fail:
        mark(known,min(CODED,int(layout.prefix[a])),min(CODED,int(layout.prefix[b])))
    return layout,buf.reshape(-1,BLOCK),table,known,found

def finish(blocks,destination=None):
    payload=blocks.reshape(-1)[:LENGTH]
    value=digest(payload)
    require(value==SOURCE,"Final Ubuntu SHA-256 mismatch")
    if destination:
        require(not os.path.lexists(destination),"Refusing to overwrite output")
        with tempfile.TemporaryDirectory(dir=destination.parent) as td:
            part=Path(td)/"recovered.iso"
            with part.open("xb") as out:
                out.write(memoryview(payload))
            with part.open("rb") as f:
                require(hashlib.file_digest(f,"sha256").hexdigest()==value,"Output verification failed")
            os.link(part,destination)
    return value

def recover(image,tail=None,fail=(),whole=False,destination=None):
    with Disc(image,tail,fail) as disc:
        layout,blocks,table,known,found=read_coded(disc)
        damaged,groups=fix(blocks,table,known,whole)
        return dict(**found,repaired_blocks=damaged,affected_groups=groups,
                    sha256=finish(blocks,destination),bytes=LENGTH)

def materialize(image,tail,destination):
    require(not os.path.lexists(destination),"Output already exists")
    with Disc(image,tail) as disc:
        layout,table,found=disc.open_protected()
        require(disc.start==layout.tail_start,"Unexpected suffix length")
        with tempfile.TemporaryDirectory(dir=destination.parent) as td:
            outpath=Path(td)/"protected.iso"
            with outpath.open('xb') as out:
                for start in range(0,disc.end,2048):
                    out.write(disc.read(start,min(disc.end,start+2048)))
            result=recover(outpath)
            require(result["repaired_blocks"]==0 and result["index"]=="primary","Master is damaged")
            os.link(outpath,destination)
        return result

if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--accelerator",type=Path,help="locally built optional axpy library")
    sub=p.add_subparsers(dest="task",required=True)
    make=sub.add_parser("build")
    make.add_argument("image",type=Path)
    make.add_argument("original",type=Path)
    make.add_argument("suffix",type=Path)
    verify=sub.add_parser("recover")
    verify.add_argument("image",type=Path)
    verify.add_argument("--suffix",type=Path)
    verify.add_argument("--lost",nargs=2,type=int,action='append',default=[],metavar=("START","END"))
    verify.add_argument("--whole",action="store_true")
    verify.add_argument("--output",type=Path)
    flat=sub.add_parser("materialize")
    for name in ("image","suffix","output"):flat.add_argument(name,type=Path)
    args=p.parse_args()
    try:
        if args.accelerator: accelerate(args.accelerator)
        if args.task=="build":result=build(args.image,args.original,args.suffix)
        elif args.task=="materialize":result=materialize(args.image,args.suffix,args.output)
        else:result=recover(args.image,args.suffix,args.lost,args.whole,args.output)
        print(json.dumps(result,indent=2))
    except (ValueError,OSError,KeyError,zlib.error) as exc:
        p.exit(1,f"Recovery experiment stopped: {exc}\n")
