// SPDX-License-Identifier: GPL-3.0-or-later
// Included by gray-stream.c. No per-disc lookup on the healthy read path.
#include <sys/ioctl.h>
#include <linux/fs.h>
#include <sys/stat.h>
enum { K=100, M=5, N=K+M, GROUPS=447, BLOCK=65536, CELLS=BLOCK/S,
       WINDOWS=1024, WIN=16, WBYTES=WIN*S, HASH_BYTES=N*GROUPS*32,
       HASH_WINS=(HASH_BYTES+WBYTES-1)/WBYTES };
_Static_assert((LENGTH+K*BLOCK-1)/(K*BLOCK)==GROUPS && CHUNK% BLOCK==0 && CELLS==32,"layout");
static unsigned char hashes[N*GROUPS][32];
static int have_hashes;
static unsigned char directory[S];
static uint32_t map_end, index_size, index_wins;
static unsigned window_number(unsigned i) {
    return directory[112+i*2] | ((unsigned)directory[113+i*2]<<8);
}
static int accept_map(const unsigned char *sector, uint32_t limit) {
    if (memcmp(sector,"DISLIVE1",8) || !verified(sector+40,S-40,sector+8)) return 0;
    uint32_t size=le(sector+44);
    if (le(sector+40)!=limit || size<56 || size>WINDOWS*WBYTES) return 0;
    unsigned count=(size+WBYTES-1)/WBYTES, total=count+2*HASH_WINS;
    if (112+total*2>S || total>WINDOWS) return 0;
    memcpy(directory,sector,S);
    for (unsigned i=0;i<total;i++)
        if (window_number(i)>=WINDOWS || (i && window_number(i)<=window_number(i-1))) return 0;
    map_end=limit;
    index_size=size;
    index_wins=count;
    return 1;
}
static int find_map(void) {
    if (map_end) return 1;
    uint64_t bytes=0;
    struct stat st;
    if (fstat(disc,&st)<0) return 0;
    if (S_ISREG(st.st_mode)) bytes=st.st_size;
    else if (ioctl(disc,BLKGETSIZE64,&bytes)<0) bytes=0;
    // Some drives report the lead-out rather than the last recorded LBA.
    uint32_t limits[]={end,bytes/S<=2300000 ? (uint32_t)(bytes/S) : 0,2297888};
    for (unsigned t=0;t<sizeof limits/sizeof *limits;t++) {
        uint32_t limit=limits[t];
        if (limit<1000000 || limit%WIN || (t && (limit==limits[0] || (t==2 && limit==limits[1])))) continue;
        for (unsigned off=0;off<WINDOWS*WIN;off+=BATCH) {
            uint32_t start=limit-off-BATCH;
            int good=read_at(disc,physical,BATCH*S,(uint64_t)start*S);
            for (int i=BATCH-1;i>=0;i-=WIN) {
                unsigned char *p=physical+i*S;
                if (!good && !read_at(disc,p,S,(uint64_t)(start+i)*S)) continue;
                if (accept_map(p,limit)) {
                    fprintf(stderr,"DISLIVE directory lba=%u\n",start+i);
                    return 1;
                }
            }
        }
    }
    return 0;
}
static int from_windows(unsigned start, unsigned char *out, size_t size, const unsigned char *sha) {
    size_t used=0;
    for (unsigned i=start;used<size;i++) {
        uint32_t lba=map_end-WINDOWS*WIN+window_number(i)*WIN;
        size_t take=size-used<WBYTES ? size-used : WBYTES;
        if (!read_at(disc,out+used,take,(uint64_t)lba*S)) return 0;
        used+=take;
    }
    return verified(out,size,sha);
}
static int load_hashes(void) {
    if (have_hashes) return 1;
    if (!find_map() || map_end!=end || (uint64_t)prefix[end]*8<(uint64_t)N*GROUPS*BLOCK) return 0;
    for (unsigned copy=0;copy<2;copy++) {
        if (from_windows(index_wins+copy*HASH_WINS,(unsigned char *)hashes,HASH_BYTES,directory+80)) {
            fprintf(stderr,"DISLIVE using block table=%u\n",copy);
            return have_hashes=1;
        }
    }
    fprintf(stderr,"DISLIVE both block tables unavailable\n");
    return 0;
}
static int read_index(int backup) {
    unsigned char h[56], *idx=NULL;
    if (backup) {
        if (!find_map()) return 0;
        idx=malloc(index_size);
        if (!idx || !from_windows(0,idx,index_size,directory+48)) { free(idx); return 0; }
        memcpy(h,idx,56);
    } else if (!read_at(disc,h,sizeof h,INDEX*S)) return 0;
    uint32_t start=le(h+8), limit=le(h+12), m=le(h+16), n=le(h+20);
    size_t size=56UL+m+n;
    if (memcmp(h,"DISGRAY1",8) || m>1048576 || n>(80U<<20) ||
        start>=limit || limit>2300000 || start!=INDEX+(size+S-1)/S ||
        (backup && (limit!=map_end || size!=index_size))) goto fail;
    if (!backup) {
        idx=malloc(size);
        if (!idx || !read_at(disc,idx,size,INDEX*S) || memcmp(h,idx,56)) goto fail;
    }
    memset(idx+24,0,32);
    if (!verified(idx,size,h+24)) goto fail;
    uLongf bytes=limit*32UL;
    mask=malloc(bytes);
    if (!mask || uncompress(mask,&bytes,idx+56+m,n)!=Z_OK || bytes!=limit*32UL) {
        free(mask); mask=NULL; goto fail;
    }
    end=limit;
    first=start;
    free(idx);
    if (backup) fprintf(stderr,"DISLIVE backup index verified\n");
    return 1;
fail:
    free(idx);
    return 0;
}
