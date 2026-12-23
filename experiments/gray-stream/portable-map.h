// SPDX-License-Identifier: GPL-3.0-or-later
// Full 64 KiB hashes cover even the zero-padded final data block.
// The descriptor resides in an uncompressed GRUB initramfs overlay.
enum { BLOCK=65536, M=5, CELLS=32 };
static uint32_t K, GROUPS;
#define N (K+M)
static unsigned char (*hashes)[32];
#define table hashes
static int load_hashes(void) { return hashes!=NULL; }
static void prepare(const char *path, const char *descriptor) {
    int fd=open(descriptor,O_RDONLY);
    unsigned char h[96]={0};
    ensure(fd>=0 && read_at(fd,h,sizeof h,0));
    // Split the literal so the executable cannot be mistaken for the slot.
    ensure(le(h)==0x5f534944 && le(h+4)==0x4556494c &&
           le(h+8)==0x4f4c535f && le(h+12)==0x31565f54);
    LENGTH=le(h+16)|((uint64_t)le(h+20)<<32);
    ensure(LENGTH>=8U*1024*1024 && LENGTH<=2300000ULL*S && LENGTH%S==0);
    GROUPS=(COUNT+99)/100;
    K=(COUNT+GROUPS-1)/GROUPS;
    size_t bytes=N*GROUPS*32;
    hashes=malloc(bytes);
    ensure(hashes && read_at(fd,hashes,bytes,sizeof h));
    close(fd);
    uint32_t lba=le(h+56), size=le(h+60);
    ensure(lba>=32 && lba<2300000 && size>56 && size<=112U*1024*1024);
    unsigned span=(size+S-1)/S;
    disc=open(path,O_RDONLY);
    unsigned char *idx=malloc(size);
    ensure(disc>=0 && idx);
    unsigned copy=0;
    for (;copy<2;copy++)
        if (read_at(disc,idx,size,(uint64_t)(lba+copy*span)*S) && verified(idx,size,h+64)) break;
    ensure(copy<2 && !memcmp(idx,"DISGRAY2",8));
    first=le(idx+8); end=le(idx+12);
    uint32_t m=le(idx+16), n=le(idx+20);
    ensure(first==lba+2*span && first<end && end<=2300000 && 56ULL+m+n==size);
    uLongf len=end*32UL;
    mask=malloc(len);
    ensure(mask && uncompress(mask,&len,idx+56+m,n)==Z_OK && len==end*32UL);
    free(idx);
    fprintf(stderr,"DISLIVE index=%u bytes=%llu groups=%u k=%u m=5\n",
            copy,(unsigned long long)LENGTH,GROUPS,K);
