// Test-only optical read faults. Linked only by test-live.py on Linux x64.
#define _GNU_SOURCE
#include <unistd.h>
#include <stdlib.h>
#include <errno.h>
#include <stdio.h>

extern ssize_t __real_pread64(int,void *,size_t,off64_t);
ssize_t __wrap_pread64(int fd,void *dst,size_t len,off64_t off) {
    if (off < 816*2048) return __real_pread64(fd,dst,len,off);
    const char *spec=getenv("DIS_TEST_LBA");
    if (!spec) return __real_pread64(fd,dst,len,off);
    for (int pass=0;pass<2;pass++) {
        const char *p=spec;
        while (*p) {
            char mode;
            unsigned long long lba;
            int used;
            if (sscanf(p,"%c%llu,%n",&mode,&lba,&used)!=2) abort();
            p+=used;
            off64_t start=lba*2048;
            if (off>=start+2048 || off+(off64_t)len<=start) continue;
            if (!pass && mode=='E') { errno=EIO; return -1; }
            if (pass && mode=='X') {
                off64_t first=off>start ? off : start;
                off64_t stop=off+(off64_t)len<start+2048 ? off+(off64_t)len : start+2048;
                for (off64_t i=first;i<stop;i++) ((unsigned char *)dst)[i-off]^=0x5a;
            }
        }
        if (!pass) {
            ssize_t n=__real_pread64(fd,dst,len,off);
            if (n<=0) return n;
            len=n;
        }
    }
    return len;
}
