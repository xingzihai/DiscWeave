"""Experimental DISFEC01, append redundancy to unallocated DISGRAY1 slots.
All offsets are in DVD sectors unless explicitly in bytes. Regular files only.
"""
import hashlib, json, struct, zlib, math
import numpy as np
from pathlib import Path
from stripes import K,M,BLOCK

S=2048
WINDOW=16
LBA=816
MAGIC=b'DISFEC01'
HEADER=struct.Struct("<8sI32s")
SOURCE="cc8a95cde20f6ced61a322420de00f10cc3c90ced545daa46cb9c1a117f1d927"
LENGTH=2927861760
GROUPS=math.ceil(LENGTH/(K*BLOCK))
CODED=GROUPS*(K+M)*BLOCK
TABLE=(K+M)*GROUPS*32
BITCOUNT=np.array([x.bit_count()*8 for x in range(256)],dtype=np.uint8)

def require(test,msg):
    if not test: raise ValueError(msg)

def digest(b):
    return hashlib.sha256(b).hexdigest()

class Layout:
    def __init__(self,raw,end):
        magic,start,total,m,n=struct.unpack_from("<8s4I",raw)
        require(magic==b'DISGRAY1' and start==LBA+(len(raw)+S-1)//S and total==end and
                0<start<end<=2300000 and len(raw)==56+m+n,"Invalid slot header")
        require(hashlib.sha256(raw[:24]+bytes(32)+raw[56:]).digest()==raw[24:56],"Index SHA-256 failure")
        doc=json.loads(raw[56:56+m])
        require(len(doc['files'])==1 and doc['files'][0]['size']==LENGTH and
                doc['files'][0]['sha256'].lower()==SOURCE,"Unsupported payload")
        dec=zlib.decompressobj()
        data=dec.decompress(raw[56+m:],end*32+1)
        require(dec.eof and not dec.unused_data and len(data)==end*32,"Invalid slot mask")
        self.raw,self.first,self.end=raw,start,end
        self.mask=np.frombuffer(data,dtype=np.uint8).reshape(-1,32)
        size=np.zeros(end,np.int32)
        for i in range(start,end,8192):
            size[i:i+8192]=BITCOUNT[self.mask[i:i+8192]].sum(axis=1)
        self.prefix=np.r_[0,np.cumsum(size,dtype=np.int64)]
        budget=CODED+WINDOW*S*(2+math.ceil(len(raw)/(WINDOW*S))+2*math.ceil(TABLE/(WINDOW*S)))
        deficit=budget-int(self.prefix[-1])
        require(deficit<=0,f"100+5 needs at least {deficit} more gray bytes before alignment")
        self.tail_start=int(self.prefix.searchsorted(LENGTH,side='right')-1)
        self.meta_start=int(self.prefix.searchsorted(CODED))
        self.plan=self.allocate(size)

    def allocate(self,size):
        # Use complete, previously unassigned 16-sector windows for independent metadata.
        flags=size.reshape(-1,WINDOW).min(axis=1)==S
        flags[:max(math.ceil(self.meta_start/WINDOW),(self.end-16384)//WINDOW)]=False
        blocks=np.flatnonzero(flags).tolist()
        need=2+math.ceil(len(self.raw)/(WINDOW*S))+2*math.ceil(TABLE/(WINDOW*S))
        require(len(blocks)>=need,f"Short {(need-len(blocks))*WINDOW*S} aligned bytes in final 32 MiB")
        anchors=[blocks.pop(0)*WINDOW,blocks.pop()*WINDOW]
        # The reader scans the last 32 MiB without consulting the main index.
        require(anchors[0]>=self.end-16384,"Anchors exceed scan window")
        def take(n):
            need=math.ceil(n/(WINDOW*S))
            require(len(blocks)>=need,"Insufficient aligned windows for backup")
            spans=[]
            for x in blocks[:need]:
                if spans and spans[-1][1]==x*WINDOW: spans[-1][1]+=WINDOW
                else: spans.append([x*WINDOW,(x+1)*WINDOW])
            del blocks[:need]
            return spans
        idx=take(len(self.raw))
        tables=[take(TABLE),take(TABLE)]
        return dict(index=idx,tables=tables,anchors=anchors)

    def metadata(self,table_hash):
        doc=dict(version=1,k=K,m=M,block=BLOCK,groups=GROUPS,end=self.end,
                 source=SOURCE,bytes=LENGTH,index_bytes=len(self.raw),
                 index_sha256=digest(self.raw),table_sha256=table_hash,**self.plan)
        raw=json.dumps(doc,separators=(',',':'),sort_keys=True).encode()
        require(len(raw)+HEADER.size<=WINDOW*S,"Anchor too large")
        return HEADER.pack(MAGIC,len(raw),hashlib.sha256(raw).digest())+raw

    def live_map(self,table_hash):
        """Compact independent directory in the last sector of each anchor.
        Fixed-width fields let the initramfs reader avoid a JSON dependency.
        """
        paths=[self.plan["index"],*self.plan["tables"]]
        windows=[(x-self.end+16384)//WINDOW for path in paths for a,b in path
                 for x in range(a,b,WINDOW)]
        require(len(windows)<=1024 and all(0<=i<1024 for i in windows),"Invalid repair directory")
        data=struct.pack("<II32s32s",self.end,len(self.raw),
                         hashlib.sha256(self.raw).digest(),bytes.fromhex(table_hash))
        data+=struct.pack("<%dH"%len(windows),*windows)
        require(len(data)<=S-40,"Repair directory too long")
        data=data.ljust(S-40,b"\0")
        return b"DISLIVE1"+hashlib.sha256(data).digest()+data

    def positions(self,begin,finish):
        require(0<=begin<finish<=CODED,"Invalid logical range")
        first=int(self.prefix.searchsorted(begin,'right')-1)
        stop=int(self.prefix.searchsorted(finish))
        return first,stop

    def pieces(self,begin,finish):
        # Range alignment is always 8 bytes. Skip the original file's final
        # partial sector up to and including its last used word.
        require(begin%8==finish%8==0,"Unaligned slot range")
        start,stop=self.positions(begin,finish)
        for i in range(start,stop,2048):
            j=min(stop,i+2048)
            base=int(self.prefix[i])
            lo,hi=max(begin,base),min(finish,int(self.prefix[j]))
            if hi<=lo: continue
            slots=np.unpackbits(self.mask[i:j],bitorder="little").view(np.bool_)
            yield i,j,slots,(lo-base)//8,(hi-base)//8,lo,hi

class Disc:
    """The optional suffix is a contiguous replacement for the tail of a read-only base."""
    def __init__(self,path,tail=None,fail=()):
        require(path.is_file() and (not tail or tail.is_file()),"Regular images only")
        size=path.stat().st_size
        require(size%(WINDOW*S)==0 and 1000000<=size//S<=2300000,"Invalid image length")
        self.end=size//S
        self.start=self.end-(tail.stat().st_size//S if tail else 0)
        require(0<self.start<=self.end and (not tail or tail.stat().st_size%S==0),"Invalid suffix")
        self.base=path.open("rb")
        self.tail=tail.open("rb") if tail else None
        self.fail=sorted(fail)
        for a,b in self.fail: require(0<=a<b<=self.end,"Bad erasure extent")

    def __enter__(self): return self
    def __exit__(self,*args):
        self.base.close()
        if self.tail:self.tail.close()

    def read(self,a,b):
        require(0<=a<b<=self.end,"Read outside disc")
        result=bytearray()
        if a<self.start:
            self.base.seek(a*S)
            result+=self.base.read((min(b,self.start)-a)*S)
        if b>self.start:
            pos=max(a,self.start)
            self.tail.seek((pos-self.start)*S)
            result+=self.tail.read((b-pos)*S)
        require(len(result)==(b-a)*S,"Short image read")
        for lo,hi in self.fail:
            if lo>=b: break
            if hi<=a: continue
            left,right=(max(lo,a)-a)*S,(min(hi,b)-a)*S
            result[left:right]=bytes(right-left)
        return result

    def primary(self):
        h=self.read(LBA,LBA+1)
        magic,first,end,m,n=struct.unpack_from("<8s4I",h)
        require(magic==b'DISGRAY1' and LBA<first<end==self.end and first==LBA+math.ceil((56+m+n)/S)
                and m+n<=(80<<20),"No primary index")
        return bytes(self.read(LBA,first)[:56+m+n])

    def from_spans(self,spans,length,sha):
        require(0<length<=(80<<20) and isinstance(spans,list) and 0<len(spans)<=1024,"Bad metadata size")
        raw=bytearray()
        for a,b in spans:
            require(self.end-16384<=a<b<=self.end and len(raw)+(b-a)*S<=length+WINDOW*S,
                    "Invalid metadata extent")
            raw.extend(self.read(a,b))
        require(len(raw)>=length and digest(raw[:length])==sha,"Metadata checksum failed")
        return bytes(raw[:length])

    def open_protected(self):
        start=self.end-16384
        buf=self.read(start,self.end)
        for offset in range(len(buf)-S*WINDOW,-1,-S*WINDOW):
            if buf[offset:offset+8]!=MAGIC:continue
            magic,length,sha=HEADER.unpack_from(buf,offset)
            raw=buf[offset+HEADER.size:offset+HEADER.size+length]
            if length>WINDOW*S-HEADER.size or hashlib.sha256(raw).digest()!=sha:continue
            doc=json.loads(raw)
            require(doc.get("version")==1,"Unknown recovery version")
            try:
                idx=self.primary()
                require(digest(idx)==doc["index_sha256"],"Wrong primary")
                origin="primary"
            except ValueError:
                idx=self.from_spans(doc["index"],doc["index_bytes"],doc["index_sha256"])
                origin="backup"
            layout=Layout(idx,self.end)
            require(layout.metadata(doc['table_sha256'])==bytes(buf[offset:offset+HEADER.size+length])
                    and start+offset//S in layout.plan["anchors"],"Noncanonical recovery layout")
            for i,spans in enumerate(layout.plan["tables"]):
                try: table=self.from_spans(spans,TABLE,doc["table_sha256"])
                except ValueError: continue
                return layout,table,dict(index=origin,anchor=start+offset//S,table=i)
            raise ValueError("Both block hash tables unreadable")
        raise ValueError("No usable DISFEC01 anchor")
