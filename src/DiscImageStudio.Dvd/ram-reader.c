// Offline reader for the signed-off Ubuntu Server 26.04.1 amd64 layout.
// Input is read-only, stdout is a fresh tmpfs file supplied by the hook.
// No installation, device creation, mounting, or writes to the input.
#define _FILE_OFFSET_BITS 64
#include <openssl/evp.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <zlib.h>

enum { SECTOR = 2048, INDEX = 816, BATCH = 512 };
static const uint64_t length = 2927861760ULL;
static const char original[] = "cc8a95cde20f6ced61a322420de00f10cc3c90ced545daa46cb9c1a117f1d927";
static unsigned char in[SECTOR * BATCH], out[SECTOR * BATCH];

static uint32_t le32(const unsigned char *p) {
    return p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

#define require(x) do { if (!(x)) { fprintf(stderr,"DVD restore failed (check %d)\n",__LINE__); return 1; } } while (0)
int main(int argc, char **argv) {
    if (argc != 2) return 2;
    FILE *disc = fopen(argv[1], "rb");
    unsigned char head[56], sum[32], digest[32];
    if (!disc || fseeko(disc, (off_t)INDEX * SECTOR, SEEK_SET) ||
        fread(head, 1, sizeof head, disc) != sizeof head || memcmp(head,"DISGRAY1",8)) return 2;
    uint32_t first = le32(head+8), end = le32(head+12), m = le32(head+16), n = le32(head+20);
    require(m <= (1U<<20) && n <= (80U<<20) && first < end && end <= 2300000);
    uint32_t size = 56 + m + n;
    require(first == INDEX + (size+SECTOR-1)/SECTOR);
    unsigned char *index = malloc(size);
    require(index);
    memcpy(index, head, sizeof head);
    memset(index+24, 0, 32);
    require(fread(index+56,1,m+n,disc) == m+n);
    require(EVP_Digest(index,size,sum,NULL,EVP_sha256(),NULL) && !memcmp(sum,head+24,32));
    uLongf bytes = end * 32UL;
    unsigned char *mask = malloc(bytes);
    require(mask && uncompress(mask,&bytes,index+56+m,n)==Z_OK && bytes==end*32UL);
    free(index);
    require(!fseeko(disc, (off_t)first * SECTOR, SEEK_SET));
    EVP_MD_CTX *ctx = EVP_MD_CTX_new();
    require(ctx && EVP_DigestInit_ex(ctx,EVP_sha256(),NULL));
    uint64_t total = 0;
    unsigned next = 10;
    for (uint32_t lba=first; lba<end && total<length;) {
        uint32_t count = end-lba < BATCH ? end-lba : BATCH;
        size_t got = fread(in,1,count*SECTOR,disc);
        require(got==count*SECTOR);
        const unsigned char *map = mask + lba*32;
        size_t pos=0;
        for (size_t i=0; i<got/64; ++i) {
            unsigned bits=map[i];
            if (bits==255) { memcpy(out+pos, in+i*64, 64); pos+=64; }
            else while (bits) {
                int bin = __builtin_ctz(bits);
                memcpy(out+pos, in+i*64+bin*8, 8);
                pos+=8;
                bits &= bits-1;
            }
        }
        if (pos > length-total) pos = (size_t)(length-total);
        require(EVP_DigestUpdate(ctx,out,pos) && fwrite(out,1,pos,stdout)==pos);
        total += pos;
        lba += count;
        if (total*100 >= length*next) {
            fprintf(stderr,"Disc Image Studio: %u%% restored to RAM\n",next);
            next+=10;
        }
    }
    require(total==length && fflush(stdout)==0 && EVP_DigestFinal_ex(ctx,digest,NULL));
    char hex[65];
    for (int i=0; i<32; i++) snprintf(hex+2*i,3,"%02x",digest[i]);
    require(!strcmp(hex,original));
    fprintf(stderr,"Ubuntu Server ISO verified: SHA-256 %s\n",hex);
    EVP_MD_CTX_free(ctx);
    free(mask);
    fclose(disc);
    return 0;
}
