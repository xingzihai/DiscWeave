"""Interleaved systematic Cauchy erasure codes for optical files, GF(256)."""
from pathlib import Path
import ctypes
import numpy as np

K, M, BLOCK = 100, 5, 65536
CELL = 2048

def product(a,b):
    v=0
    while b:
        if b&1:
            v ^= a
        a <<= 1
        if a & 256:
            a ^= 0x11d
        b >>= 1
    return v

MUL = np.array([[product(a,b) for b in range(256)] for a in range(256)],dtype=np.uint8)
INV = (MUL==1).argmax(axis=1).astype(np.uint8)
FACTORS = INV[np.arange(K,K+M)[:,None] ^ np.arange(K)[None,:]]
native = None

def accelerate(path):
    global native
    native = ctypes.CDLL(str(Path(path).resolve())).madd
    native.argtypes=[ctypes.c_void_p]*3+[ctypes.c_size_t]
    native.restype=None

def madd(dst,src,coef):
    if not coef:
        return
    if native and src.flags.c_contiguous and dst.flags.c_contiguous:
        if src.dtype!=np.uint8 or dst.dtype!=np.uint8 or not dst.flags.writeable or src.size!=dst.size:
            raise ValueError("Invalid erasure coding buffers")
        native(dst.ctypes.data,src.ctypes.data,MUL[coef].ctypes.data,dst.size)
    else:
        dst ^= MUL[coef,src]

def encode(data, rows=range(M)):
    # The trailing dimensions may include all groups or a single byte range.
    out=np.zeros((len(rows),*data[0].shape),dtype=np.uint8)
    for i in range(K):
        for j,row in enumerate(rows):
            madd(out[j],data[i],FACTORS[row,i])
    return out

class TooMany(ValueError):
    pass

def restore_range(stripe,missing):
    """Use only surviving symbols. Recreate missing parity as well as data."""
    lost=sorted(set(missing))
    if not lost: return
    if lost[0]<0 or lost[-1]>=K+M: raise ValueError("Invalid column")
    if len(lost)>M: raise TooMany(f"{len(lost)} erasures in one stripe, maximum {M}")
    data=[x for x in lost if x<K]
    parity=[x-K for x in lost if x>=K]
    if data:
        rows=[r for r in range(M) if r not in parity][:len(data)]
        rhs=stripe[[K+r for r in rows]].copy()
        for i in range(K):
            if i not in data:
                for j,row in enumerate(rows):
                    madd(rhs[j],stripe[i],FACTORS[row,i])
        a=FACTORS[rows][:,data].copy()
        for i in range(len(data)):
            pivot=i+int(np.flatnonzero(a[i:,i])[0])
            a[[i,pivot]]=a[[pivot,i]]
            rhs[[i,pivot]]=rhs[[pivot,i]]
            x=INV[a[i,i]]
            a[i]=MUL[x,a[i]]
            rhs[i]=MUL[x,rhs[i]]
            for j in range(len(data)):
                if j!=i:
                    x=a[j,i]
                    a[j]^=MUL[x,a[i]]
                    madd(rhs[j],rhs[i],x)
        stripe[data]=rhs
    if parity:
        stripe[[r+K for r in parity]]=encode(stripe[:K],parity)

def repair_group(stripe, damage, group):
    """damage maps damaged columns to bit masks of missing 2 KiB cells."""
    cells=BLOCK//CELL
    start=0
    while start<cells:
        def pattern(i):
            return tuple(col for col,bits in damage.items() if (bits>>i)&1)
        lost=pattern(start)
        stop=start+1
        while stop<cells and pattern(stop)==lost: stop+=1
        if len(lost)>M:
            raise TooMany(f"Group {group}, cells {start}..{stop-1}, erased columns {lost}")
        if lost: restore_range(stripe[:,start*CELL:stop*CELL],lost)
        start=stop
