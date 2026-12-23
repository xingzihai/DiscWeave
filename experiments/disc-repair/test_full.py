"""Fault injection on a *single flat master*. No base, sidecar, or original used for repair."""
from pathlib import Path
import argparse
import json
import hashlib
import random
import os
from collections import Counter
import numpy as np
from format_v1 import Disc, S, LBA, GROUPS, LENGTH, Layout, SOURCE, require
from stripes import K, M, BLOCK, CELL, TooMany, repair_group, accelerate
from fec import fix, finish, read_coded, audit, FULL

def check(image, reference):
    if not __debug__: raise RuntimeError("Run without -O")
    with Disc(image) as src:
        layout,_,_=src.open_protected()
    plan=layout.plan
    errors=[(LBA,layout.first),tuple(plan["tables"][0][0]),(plan["anchors"][1],plan["anchors"][1]+16)]
    def erase(group,cols):
        for col in cols:
            at=(col*GROUPS+group)*BLOCK
            errors.append(layout.positions(at,at+BLOCK))
    erase(57,[0,4,35,84,99])
    erase(200,[0,50,100,101,103])
    # One physical hole at a 16-sector boundary through a mixed data sector.
    errors.append((480000,480016))
    print(json.dumps(dict(test="lost sectors",ranges=[list(x) for x in errors])),flush=True)
    with Disc(image,fail=errors) as media:
        layout,blocks,table,known,found=read_coded(media)
    assert found==dict(index="backup",anchor=plan["anchors"][0],table=1)
    damaged,groups=fix(blocks,table,known)
    assert damaged>=10 and groups>=2 and finish(blocks)==SOURCE
    print(json.dumps(dict(test="no primary index + lost locator + damaged hashes + data and parity",**found,
                          damaged=damaged,groups=groups,sha256=SOURCE)),flush=True)
    # Verify an independent loss pattern in *every* group, simultaneously.
    rng=random.Random(4747)
    histogram=Counter()
    losses={}
    for group in range(GROUPS):
        n=1+group%M
        cols=rng.sample(range(K-1),1)+rng.sample(range(100,K+M),n-1) if group%2 else rng.sample(range(K-1),n)
        histogram[n]+=1
        for col in cols:
            i=col*GROUPS+group
            blocks[i]^=np.uint8(0x5a)
            losses[i]=FULL
    assert fix(blocks,table,losses)==(len(losses),GROUPS)
    assert not audit(blocks,table)
    assert finish(blocks)==SOURCE
    print(json.dumps(dict(test="interleaved 1 to 5 erasures",groups_by_erasures=histogram,
                          repaired=len(losses),sha256=SOURCE)),flush=True)
    # Undeclared single-byte data + parity changes must be localized by checksums.
    for i in (7,7+K*GROUPS):
        blocks[i,42]^=1
    assert fix(blocks,table,{})==(2,1)
    print(json.dumps(dict(test="two unreported single-byte errors",repaired=2)),flush=True)
    # Six different blocks touched at disjoint cell positions.
    ids=[x*GROUPS+16 for x in range(6)]
    cells={i:1<<k for k,i in enumerate(ids)}
    for k,i in enumerate(ids):
        blocks[i,k*CELL:(k+1)*CELL]^=255
    try: fix(blocks,table,cells,whole=True)
    except TooMany: pass
    else: raise AssertionError("Whole-block strategy should fail")
    assert fix(blocks,table,cells)==(6,1) and finish(blocks)==SOURCE
    # A whole-file byte comparison is an oracle only, not part of decoding.
    with reference.open('rb') as src:
        data=blocks.reshape(-1)
        for offset in range(0,LENGTH,1<<20):
            stop=min(offset+(1<<20),LENGTH)
            assert data[offset:stop].tobytes()==src.read(stop-offset)
        assert not src.read(1)
    print(json.dumps(dict(test="six disjoint 2KiB cells in one group",whole_rejected=True,
                          cell_strategy="recovered",compared_bytes=LENGTH,sha256=SOURCE)),flush=True)
    # Six losses in the *same* byte column have no unique recovery.
    for i in ids:
        blocks[i,:]=0
    try: fix(blocks,table,{})
    except TooMany as e:
        print(json.dumps(dict(test="six data blocks without any replica",status="refused",reason=str(e))))
    else: raise AssertionError("Should report uncorrectable damage")
    for scenario,ranges in [
        ("no anchors",[(a,a+16) for a in plan["anchors"]]),
        ("no indices",[(LBA,layout.first),tuple(plan["index"][0])]),
        ("no hash tables",[tuple(x[0]) for x in plan["tables"]])]:
        with Disc(image,fail=ranges) as media:
            try:media.open_protected()
            except ValueError as e:print(json.dumps(dict(test=scenario,status="refused",reason=str(e))))
            else:raise AssertionError("Unusable metadata was accepted")
    print("PASS")

if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("master",type=Path)
    parser.add_argument("reference",type=Path)
    parser.add_argument("--accelerator",type=Path)
    args=parser.parse_args()
    if args.accelerator:accelerate(args.accelerator)
    check(args.master,args.reference)
