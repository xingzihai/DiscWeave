"""Validate CLI recovery and map known physical loss back to inner ISO files.
Supply xorriso -indev ORIGINAL -find / -type f -exec report_lba -- > files.lba
"""
import argparse, csv, hashlib, json, os, re, subprocess, sys, tempfile
from pathlib import Path
from format_v1 import Disc, LENGTH, SOURCE, S, GROUPS, require
from stripes import BLOCK

def main():
    p=argparse.ArgumentParser(description=__doc__)
    for name in ('image','original','extents','fault_log'):
        p.add_argument(name,type=Path)
    args=p.parse_args()
    failures=json.loads(args.fault_log.read_text().splitlines()[0])['ranges']
    with Disc(args.image) as src:
        layout,_,_=src.open_protected()
    affected=[]
    last=0
    for a,b in sorted(failures):
        require(0<=a<b<=layout.end and a>=last,'Overlapping or invalid failure range')
        last=b
        lo,hi=int(layout.prefix[a]),min(LENGTH,int(layout.prefix[b]))
        if lo<hi:
            left,right=layout.positions(lo,hi)
            require(a<=left<right<=b and layout.prefix[left]==lo and layout.prefix[right]==hi,
                    'Logical and physical offsets disagree')
            affected.append((lo,hi))
    with tempfile.TemporaryDirectory(dir='.') as tmp:
        out=Path(tmp)/"recovered.iso"
        def run(ranges):
            cmd=[sys.executable,'-B',Path(__file__).with_name("fec.py"),'recover',args.image,'--output',out]
            for a,b in ranges:cmd+=['--lost',str(a),str(b)]
            return subprocess.run(cmd,capture_output=True,text=True)
        fatal=[layout.positions(i*BLOCK,(i+1)*BLOCK) for i in (16+c*GROUPS for c in range(6))]
        r=run(fatal)
        require(r.returncode==1 and "Group 16," in r.stderr and not os.path.lexists(out),r.stderr)
        print(json.dumps(dict(rejected=fatal,reason=r.stderr.strip(),output=False)),file=sys.stderr,flush=True)
        r=run(failures)
        require(r.returncode==0,r.stderr)
        print(r.stdout,file=sys.stderr)
        with out.open('rb') as copy, args.original.open('rb') as source:
            require(hashlib.file_digest(source,'sha256').hexdigest()==SOURCE,'Unexpected reference')
            source.seek(0)
            for _ in range(0,LENGTH,1<<20):
                require(copy.read(1<<20)==source.read(1<<20),'Reconstructed bytes differ')
            require(copy.tell()==source.tell()==LENGTH,'Size mismatch')
            writer=csv.writer(sys.stdout)
            writer.writerow(['file','original_lba','bytes','lost_slot_bytes','recovered_sha256','matches_reference'])
            n=hits=total=0
            for line in args.extents.read_text().splitlines():
                if not line.startswith("File data lba:"):continue
                item=re.fullmatch(r"File data lba:\s*0\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*,\s*'(.*)'",line)
                require(item is not None,'Expected single-extent files')
                start,blocks,length=map(int,item.groups()[:3])
                lo=start*S
                hi=lo+length
                require(length<=blocks*S and hi<=LENGTH,'Invalid extent')
                lost=sum(max(0,min(hi,b)-max(lo,a)) for a,b in affected)
                n+=1
                hits+=int(lost>0)
                total+=lost
                copy.seek(lo)
                source.seek(lo)
                h=hashlib.sha256()
                for offset in range(lo,hi,1<<20):
                    take=min(1<<20,hi-offset)
                    data=copy.read(take)
                    require(len(data)==take and data==source.read(take),'File mismatch')
                    h.update(data)
                writer.writerow([item[4],start,length,lost,h.hexdigest(),True])
            require(n>0 and hits>0,'No affected files in report')
            print(json.dumps(dict(files=n,affected_files=hits,lost_file_bytes=total,
                    lost_payload_bytes=sum(b-a for a,b in affected),compared=LENGTH)),file=sys.stderr)

if __name__=='__main__': main()
