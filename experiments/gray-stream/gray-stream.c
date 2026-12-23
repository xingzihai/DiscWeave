// SPDX-License-Identifier: GPL-3.0-or-later
// Read-only, local block view of DISGRAY1 or DISGRAY2 (DIS_PORTABLE).
// The default command reads from a file. Only the initramfs build offers
// the read-only virtual ISO file to the live system via /dev/fuse.
#define _GNU_SOURCE
#define _FILE_OFFSET_BITS 64
#include <errno.h>
#include <fcntl.h>
#include <openssl/evp.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <zlib.h>

#ifdef DIS_PORTABLE
enum { S=2048, CHUNK=65536, BATCH=256, CACHE=512 };
static uint64_t LENGTH;
#define COUNT ((LENGTH+CHUNK-1)/CHUNK)
static unsigned char *mask, physical[S*BATCH];
#else
enum { S = 2048, INDEX = 816, CHUNK = 262144, CACHE = 128, BATCH = 256 };
#define LENGTH UINT64_C(2927861760)
#define COUNT ((LENGTH+CHUNK-1)/CHUNK)
static unsigned char table[COUNT][32], *mask, physical[S*BATCH];
#endif
static uint32_t first, end, *prefix;
static int disc;
static uint64_t fetched, requests, misses;
static struct { uint32_t key; unsigned char bytes[CHUNK]; } cache[CACHE];
#define ensure(x) do { if (!(x)) { fprintf(stderr, "Gray Stream: check %d failed\n", __LINE__); exit(1); } } while (0)

static int read_at(int fd, void *dst, size_t n, uint64_t at) {
    unsigned char *b=dst;
    while (n) {
        ssize_t r=pread(fd,b,n,at);
        if (r<0 && errno==EINTR) continue;
        if (r<=0) return 0;
        n-=(size_t)r; b+=r; at+=r;
    }
    return 1;
}
static int emit(int fd, const void *src, size_t n) {
    const unsigned char *b=src;
    while (n) {
        ssize_t r=write(fd,b,n);
        if (r<0 && errno==EINTR) continue;
        if (r<=0) return 0;
        b+=r; n-=(size_t)r;
    }
    return 1;
}
static uint32_t le(const unsigned char *p) {
    return p[0]|((uint32_t)p[1]<<8)|((uint32_t)p[2]<<16)|((uint32_t)p[3]<<24);
}
static int verified(const void *data, size_t len, const unsigned char *expected) {
    unsigned char digest[32];
    return EVP_Digest(data,len,digest,NULL,EVP_sha256(),NULL) && !memcmp(expected,digest,32);
}
#ifdef DIS_PORTABLE
#include "portable-map.h"
#else
#include "live-map.h"
static void prepare(const char *image, const char *hashes) {
    int f=open(hashes,O_RDONLY);
    ensure(f>=0 && read_at(f,table,sizeof table,0));
    close(f);
    disc=open(image,O_RDONLY);
    ensure(disc>=0 && (read_index(0) || read_index(1)));
#endif
    // Number of logical 8-byte words preceding each sector, including
    // repeated ranks for ink-only sectors and the bootstrap area.
    prefix=calloc(end+1,sizeof *prefix);
    ensure(prefix);
    for (uint32_t i=first; i<end; ++i) {
        unsigned count=0;
        for (int j=0;j<4;j++) {
            uint64_t bits;
            memcpy(&bits,mask+i*32+j*8,8);
            count+=__builtin_popcountll(bits);
        }
        prefix[i+1]=prefix[i]+count;
    }
#ifdef DIS_PORTABLE
    ensure((uint64_t)prefix[end]*8>=(uint64_t)N*GROUPS*BLOCK);
#else
    ensure((uint64_t)prefix[end]*8>=LENGTH);
#endif
}
static uint32_t locate(uint32_t word) {
    uint32_t left=first, right=end;
    while (left+1<right) {
        uint32_t mid=left+(right-left)/2;
        if (prefix[mid]<=word) left=mid; else right=mid;
    }
    return left;
}
// Isolate reported I/O errors to sector precision only during recovery.
// A clean read always takes the original bulk path.
static void split_read(uint32_t lba, unsigned count, unsigned char *out, unsigned char *bad) {
    if (count==1) {
        memset(out,0,S);
        *bad=1;
        fprintf(stderr,"DISLIVE unreadable lba=%u\n",lba);
        return;
    }
    unsigned mid=count/2;
    for (unsigned i=0;i<count;) {
        unsigned n=i ? count-mid : mid;
        if (!read_at(disc,out+i*S,n*S,(uint64_t)(lba+i)*S))
            split_read(lba+i,n,out+i*S,bad+i);
        i+=n;
    }
}
static int unpack(uint64_t offset, size_t len, unsigned char *dst, uint32_t *loss) {
    uint32_t word=offset/8, lba=locate(word), stop=locate(word+len/8-1)+1;
    size_t skip=(word-prefix[lba])*8, pos=0;
    for (;lba<stop && pos<len;) {
        if (prefix[lba]==prefix[lba+1]) { lba++; continue; }
        uint32_t step=stop-lba>BATCH ? BATCH : stop-lba;
        // Skip large holes without seeking once per tiny run.
        for (uint32_t j=1; j+16<=step; ++j)
            if (prefix[lba+j]==prefix[lba+j+16]) { step=j; break; }
        if (!read_at(disc,physical,step*S,(uint64_t)lba*S)) {
            if (!loss || len!=BLOCK) return 0;
            unsigned char bad[BATCH]={0};
            split_read(lba,step,physical,bad);
            for (unsigned j=0;j<step;j++) if (bad[j]) {
                uint32_t lo=prefix[lba+j],hi=prefix[lba+j+1];
                if (lo<word) lo=word;
                if (hi>word+BLOCK/8) hi=word+BLOCK/8;
                if (hi<=lo) continue;
                for (unsigned bit=(lo-word)/(S/8);bit<=(hi-word-1)/(S/8);bit++)
                    *loss|=UINT32_C(1)<<bit;
            }
        }
        fetched+=step*S;
        for (uint32_t i=0; i<step*32 && pos<len; ++i) {
            unsigned bits=mask[lba*32+i];
            const unsigned char *src=physical+i*64;
            if (bits==255 && !skip && pos+64<=len) {
                memcpy(dst+pos,src,64);
                pos+=64;
            } else while (bits && pos<len) {
                if (skip) skip-=8;
                else { memcpy(dst+pos,src+8*__builtin_ctz(bits),8); pos+=8; }
                bits&=bits-1;
            }
        }
        lba+=step;
    }
    return pos==len;
}
#include "live-repair.h"
static const unsigned char *load(uint32_t k) {
    unsigned slot=k%CACHE;
    unsigned char *dst=cache[slot].bytes;
    if (cache[slot].key==k+1) return dst;
    cache[slot].key=0;
    misses++;
#ifdef DIS_PORTABLE
    uint32_t damage;
    if (!read_repaired(k,dst,BLOCK) &&
        (!fetch_block(k,dst,&damage) || (damage && !recover_chunk(k,dst,BLOCK)))) {
        fprintf(stderr,"DISLIVE failed block %u\n",k);
        return NULL;
    }
#else
    uint64_t offset=(uint64_t)k*CHUNK;
    size_t len=LENGTH-offset<CHUNK ? LENGTH-offset : CHUNK;
    if (!read_repaired(k,dst,len) &&
        (!unpack(offset,len,dst,NULL) || !verified(dst,len,table[k])) &&
        !recover_chunk(k,dst,len)) {
        fprintf(stderr,"Gray Stream: invalid Ubuntu chunk %u\n",k);
        return NULL;
    }
#endif
    cache[slot].key=k+1;
    return dst;
}
static int get_bytes(uint64_t offset, size_t len, unsigned char *out) {
    if (offset>LENGTH || len>LENGTH-offset) return 0;
    requests++;
    while (len) {
        size_t start=offset%CHUNK, take=CHUNK-start;
        if (take>len) take=len;
        const unsigned char *p=load(offset/CHUNK);
        if (!p) return 0;
        memcpy(out,p+start,take);
        offset+=take; out+=take; len-=take;
    }
    return 1;
}
#ifdef INITRAMFS
#include "local-device.h"
#endif
int main(int argc, char **argv) {
#ifdef INITRAMFS
    if (argc==3 && !strcmp(argv[1],"--initramfs")) {
#ifdef DIS_PORTABLE
        ensure(!strcmp(argv[2],"/dev/sr0"));
        prepare(argv[2],"/dis-info");
#else
        ensure(!strcmp(argv[2],"/dev/sr0") && access("/scripts/casper",F_OK)==0);
        prepare(argv[2],"/etc/dis-chunks");
#endif
        return local_device();
    }
#endif
    if (argc!=3) {
        fprintf(stderr,"Usage: gray-stream IMAGE TABLE < ranges.txt > data.bin\n");
        return 2;
    }
    prepare(argv[1],argv[2]);
    unsigned long long off, bytes;
    unsigned char out[CHUNK];
    int rc;
    while ((rc=scanf("%llu %llu",&off,&bytes))==2) {
        ensure(off<=LENGTH && bytes<=LENGTH-off);
        while (bytes) {
            size_t n=bytes>CHUNK?CHUNK:bytes;
            ensure(get_bytes(off,n,out) && emit(1,out,n));
            off+=n; bytes-=n;
        }
    }
    ensure(rc==EOF && !ferror(stdin));
    fprintf(stderr,"requests=%llu misses=%llu physical_bytes=%llu\n",
        (unsigned long long)requests,(unsigned long long)misses,(unsigned long long)fetched);
    return 0;
}
