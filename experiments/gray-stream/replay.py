"""Replay trace ranges through the exact DVD slot schedule, without reading a device."""
from pathlib import Path
import argparse, csv, sys
import numpy as np
sys.path.insert(0, str(Path(__file__).resolve().parents[2]/"src/DiscImageStudio.Dvd"))
import restore

SEC=2048
BATCH=256

def chunks(prefix, size, chunk):
    # Replicate gray-stream.c::load down to the batch boundary and 16-sector skips.
    offsets=np.arange(0,size,chunk)
    starts=np.searchsorted(prefix,offsets,side='right')-1
    stops=np.searchsorted(prefix,np.minimum(offsets+chunk,size),side='left')
    p=prefix.tolist()
    schedule=[]
    for a,b in zip(starts.tolist(),stops.tolist()):
        windows=[]
        while a<b:
            if p[a]==p[a+1]:
                a+=1
                continue
            end=min(a+BATCH,b)
            for j in range(a+1,end-15):
                if p[j]==p[j+16]:
                    end=j
                    break
            windows.append((a,end))
            a=end
        schedule.append(windows)
    return schedule

def run(schedule, requests, mem, chunk, prefetch):
    cache=[-1]*(mem//chunk)
    speculative=set()
    count=miss=ops=fetched=unused=large=back=total_distance=0
    last=None
    def load(k,extra):
        nonlocal count,miss,ops,fetched,last,large,back,total_distance,unused
        slot=k%len(cache)
        if not extra:
            count+=1
            speculative.discard(k)
        if cache[slot]==k:return
        if cache[slot] in speculative:
            speculative.remove(cache[slot])
            unused+=1
        if extra:speculative.add(k)
        else:miss+=1
        cache[slot]=k
        for a,b in schedule[k]:
            ops+=1
            fetched+=SEC*(b-a)
            if last is not None:
                d=a-last
                large+=abs(d)>=512
                back+=d<=-512
                total_distance+=abs(d)
            last=b
    load(0,False)
    load(len(schedule)-1,False)
    previous=-1
    for offset,size in requests:
        if not size:continue
        for k in range(offset//chunk,(offset+size-1)//chunk+1):
            load(k,False)
            if prefetch and previous+1==k and previous>=0 and k+1<len(schedule):
                load(k+1,True)
            previous=k
    return dict(chunk_KiB=chunk//1024,cache_MiB=mem//2**20,prefetch=int(prefetch),
                table_bytes=len(schedule)*32,physical_bytes=fetched,read_ops=ops,large_jumps=large,
                backwards=back,travel_sectors=total_distance,unused_prefetch=unused+len(speculative),
                demand_misses=miss)

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image",type=Path)
    parser.add_argument("trace",type=Path)
    parser.add_argument("--cut",type=int,default=0,help="Prefix request count for pre-install phase")
    parser.add_argument("--baseline",type=Path,help="Native replay output, to cross-check the simulation")
    args=parser.parse_args()
    first,end,doc,mask=restore.header(args.image,None)
    size=doc['files'][0]['size']
    req=[tuple(map(int,row.split())) for row in args.trace.read_text().splitlines()]
    if not req or any(off<0 or n<0 or off+n>size for off,n in req):raise ValueError("Bad trace")
    raw=np.frombuffer(mask,dtype=np.uint8).reshape(end,32)
    lookup=np.array([8*i.bit_count() for i in range(256)],dtype=np.uint8)
    counts=np.zeros(end,dtype=np.int64)
    for i in range(first,end,8192):
        counts[i:i+8192]=lookup[raw[i:i+8192]].sum(axis=1)
    prefix=np.r_[0,counts.cumsum()]
    writer=None
    for n in [64,256,1024]:
        chunk=n*1024
        schedule=chunks(prefix,size,chunk)
        for mem in [16,32,64]:
            for prefetch in [False,True]:
                for scope,trace in [('all',req)]+([('early',req[:args.cut])] if args.cut else []):
                    row=run(schedule,trace,mem*1024**2,chunk,prefetch)
                    row.update(scope=scope,requests=len(trace),logical_bytes=sum(n for _,n in trace))
                    if scope=='all' and n==256 and mem==32 and not prefetch and args.baseline:
                        expected=dict(s.split('=') for s in args.baseline.read_text().strip().split())
                        if (int(expected['requests'])!=len(trace) or int(expected['physical_bytes'])!=row['physical_bytes']
                                or int(expected['misses'])!=row['demand_misses']):
                            raise ValueError("Baseline differs from native replay")
                    if writer is None:
                        writer=csv.DictWriter(sys.stdout,fieldnames=row.keys())
                        writer.writeheader()
                    writer.writerow(row)
if __name__=='__main__':
    main()
