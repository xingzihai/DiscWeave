// SPDX-License-Identifier: GPL-3.0-or-later
// Read-only DISFEC01 repair. One 105-column stripe is held at a time.
// The FUSE loop is single threaded. No unverified bytes enter its cache.
enum { SAVED=32 };
static struct { uint32_t key; unsigned char data[CHUNK]; } saved[SAVED];
static uint32_t next_saved;
static int read_repaired(uint32_t k, unsigned char *dst, size_t length) {
    for (unsigned i=0;i<SAVED;i++) if (saved[i].key==k+1) {
        memcpy(dst,saved[i].data,length);
        return verified(dst,length,table[k]);
    }
    return 0;
}
static unsigned char gf[256][256], inv[256], stripe[105][BLOCK];
static void make_field(void) {
    if (inv[1]) return;
    for (unsigned i=1;i<256;i++) for (unsigned j=1;j<256;j++) {
        unsigned x=i,y=j,r=0;
        while (y) {
            if (y&1) r^=x;
            x<<=1;
            if (x&256) x^=0x11d;
            y>>=1;
        }
        gf[i][j]=(unsigned char)r;
        if (r==1) inv[i]=(unsigned char)j;
    }
}
static void add_scaled(unsigned char *dst, const unsigned char *src, unsigned coeff) {
    const unsigned char *row=gf[coeff];
    for (unsigned i=0;i<S;i++) dst[i]^=row[src[i]];
}
// Solve just the requested data column in this cell. Each row of the
// systematic Cauchy matrix uses inverse(parity_column XOR data_column).
static int solve(unsigned group, unsigned target, const uint32_t *lost, unsigned cell) {
    const uint32_t bit=UINT32_C(1)<<cell;
    if (!(lost[target]&bit)) return 1;
    unsigned cols[M], rows[M], n=0,r=0,want=0;
    for (unsigned c=0;c<K;c++) if (lost[c]&bit) {
        if (n==M) goto insufficient;
        if (c==target) want=n;
        cols[n++]=c;
    }
    for (unsigned c=K;c<N && r<n;c++) if (!(lost[c]&bit)) rows[r++]=c;
    if (r<n) goto insufficient;
    unsigned char a[M][2*M]={{0}};
    for (unsigned i=0;i<n;i++) {
        for (unsigned j=0;j<n;j++) a[i][j]=inv[rows[i]^cols[j]];
        a[i][n+i]=1;
    }
    for (unsigned j=0;j<n;j++) {
        // Every square submatrix is invertible, including each leading minor.
        unsigned factor=inv[a[j][j]];
        if (!factor) return 0;
        for (unsigned k=0;k<2*n;k++) a[j][k]=gf[factor][a[j][k]];
        for (unsigned i=0;i<n;i++) if (i!=j) {
            unsigned f=a[i][j];
            for (unsigned k=0;k<2*n;k++) a[i][k]^=gf[f][a[j][k]];
        }
    }
    unsigned char *out=stripe[target]+cell*S;
    memset(out,0,S);
    for (unsigned j=0;j<n;j++) add_scaled(out,stripe[rows[j]]+cell*S,a[want][n+j]);
    for (unsigned c=0;c<K;c++) if (!(lost[c]&bit)) {
        unsigned f=0;
        for (unsigned j=0;j<n;j++) f^=gf[a[want][n+j]][inv[rows[j]^c]];
        add_scaled(out,stripe[c]+cell*S,f);
    }
    return 1;
insufficient:
    fprintf(stderr,"DISLIVE beyond budget group=%u cell=%u column=%u\n",group,cell,target);
    return 0;
}
static int fetch_block(unsigned id, unsigned char *dst, uint32_t *loss) {
    *loss=0;
    if (!unpack((uint64_t)id*BLOCK,BLOCK,dst,loss)) return 0;
    if (verified(dst,BLOCK,hashes[id])) *loss=0;
    else if (!*loss) *loss=UINT32_MAX;
    return 1;
}
static int repair_block(unsigned id, unsigned char *dst, uint32_t damage) {
    unsigned g=id%GROUPS, col=id/GROUPS;
    if (col>=K) return 0;
    uint32_t lost[105]={0};
    lost[col]=damage;
    memcpy(stripe[col],dst,BLOCK);
    make_field();
    for (unsigned i=0;i<N;i++) if (i!=col) {
        if (!fetch_block(i*GROUPS+g,stripe[i],lost+i)) return 0;
    }
    for (unsigned pass=0;pass<2;pass++) {
        // An unreported error may coexist with a sector error. Retry using
        // the full block for every hash mismatch, then verify again.
        if (pass) for (unsigned i=0;i<N;i++) if (lost[i]) lost[i]=UINT32_MAX;
        for (unsigned cell=0;cell<CELLS;cell++) if (!solve(g,col,lost,cell)) return 0;
        if (verified(stripe[col],BLOCK,hashes[id])) {
            memcpy(dst,stripe[col],BLOCK);
            fprintf(stderr,"DISLIVE recovered block=%u group=%u column=%u cells=%08x\n",id,g,col,lost[col]);
            return 1;
        }
    }
    return 0;
}
static int recover_chunk(uint32_t k, unsigned char *dst, size_t len) {
    if (!load_hashes()) return 0;
    for (unsigned p=0;p<len;p+=BLOCK) {
        unsigned id=k*(CHUNK/BLOCK)+p/BLOCK;
        uint32_t loss;
        if (!fetch_block(id,dst+p,&loss) || (loss && !repair_block(id,dst+p,loss))) return 0;
    }
    // The original 256 KiB hashes are in the initramfs, independent of the
    // disc-tail repair maps. Check only actual bytes of the last short chunk.
    if (!verified(dst,len,table[k])) return 0;
    unsigned i=next_saved++%SAVED;
    memcpy(saved[i].data,dst,len);
    saved[i].key=k+1;
    fprintf(stderr,"DISLIVE verified chunk=%u bytes=%zu\n",k,len);
    return 1;
}
