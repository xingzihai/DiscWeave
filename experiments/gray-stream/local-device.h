// SPDX-License-Identifier: GPL-3.0-or-later
// A single read-only file, used only in the live session. Do not expose
// an extra virtual disk to the installer's disk discovery service.
#include <linux/fuse.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <sys/uio.h>

#ifdef DIS_PORTABLE
#define DIS_NAME "system.iso"
#else
#define DIS_NAME "ubuntu.iso"
#endif
static int answer(int fd, const struct fuse_in_header *in, int err, void *data, size_t size) {
    struct fuse_out_header head={.unique=in->unique,.error=-err,.len=sizeof head+size};
    struct iovec vec[2]={{&head,sizeof head},{data,size}};
    for (;;) {
        ssize_t n=writev(fd,vec,size?2:1);
        if (n<0 && errno==EINTR) continue;
        return n==(ssize_t)head.len || (n<0 && errno==ENOENT);
    }
}
static struct fuse_attr file_attr(uint64_t id) {
    struct fuse_attr attr={.ino=id,.nlink=id==1?2:1,.size=id==1?0:LENGTH,
        .blocks=id==1?0:LENGTH/512,.blksize=4096,.mode=id==1?S_IFDIR|0500:S_IFREG|0400};
    return attr;
}
static int local_device(void) {
    struct stat st;
    ensure(fstat(disc,&st)==0 && S_ISBLK(st.st_mode));
    ensure(load(0) && load(COUNT-1));
    int fd=open("/dev/fuse",O_RDWR|O_CLOEXEC);
    ensure(fd>=0);
    char opts[160];
    snprintf(opts,sizeof opts,"fd=%d,rootmode=40000,user_id=0,group_id=0,default_permissions,max_read=131072",fd);
    ensure(mount("dis-iso","/run/dis-lazy","fuse",MS_RDONLY|MS_NOSUID|MS_NODEV|MS_NOEXEC,opts)==0);
#ifdef DIS_TRACE
    int trace=open("/run/dis-requests",O_CREAT|O_TRUNC|O_WRONLY,0600);
#endif
    static _Alignas(8) unsigned char input[160*1024], reply[128*1024];
    for (;;) {
        ssize_t n=read(fd,input,sizeof input);
        if (n<0 && errno==EINTR) continue;
        if (n<0 && errno==ENODEV) break;
        ensure(n>=(ssize_t)sizeof(struct fuse_in_header));
        struct fuse_in_header *h=(void*)input;
        ensure(h->len==(size_t)n);
        void *body=h+1;
        size_t len=h->len-sizeof *h;
        int err=0;
        switch (h->opcode) {
        case FUSE_INIT: {
            struct fuse_init_in *i=body;
            ensure(len>=16 && i->major==FUSE_KERNEL_VERSION && i->minor>=23);
            struct fuse_init_out out={.major=FUSE_KERNEL_VERSION,.minor=i->minor<31?i->minor:31,
                .max_readahead=i->max_readahead,.max_write=131072,.time_gran=1,
                .flags=i->flags&(FUSE_ASYNC_READ|FUSE_BIG_WRITES)};
            ensure(answer(fd,h,0,&out,sizeof out));
            continue;
        }
        case FUSE_LOOKUP: {
            if (h->nodeid!=1 || len!=sizeof DIS_NAME || memcmp(body,DIS_NAME,len)) {
                err=ENOENT; break;
            }
            struct fuse_entry_out out={.nodeid=2,.generation=1,.entry_valid=86400,
                .attr_valid=86400,.attr=file_attr(2)};
            ensure(answer(fd,h,0,&out,sizeof out));
            continue;
        }
        case FUSE_GETATTR: {
            if (h->nodeid!=1 && h->nodeid!=2) {err=ENOENT;break;}
            struct fuse_attr_out out={.attr_valid=86400,.attr=file_attr(h->nodeid)};
            ensure(answer(fd,h,0,&out,sizeof out));
            continue;
        }
        case FUSE_OPEN: {
            struct fuse_open_in *i=body;
            if (len<sizeof *i || h->nodeid!=2 || (i->flags&O_ACCMODE)!=O_RDONLY) {err=EROFS;break;}
            struct fuse_open_out out={.fh=2,.open_flags=FOPEN_KEEP_CACHE};
            ensure(answer(fd,h,0,&out,sizeof out));
            continue;
        }
        case FUSE_READ: {
            struct fuse_read_in *i=body;
            if (len<sizeof *i || i->size>sizeof reply || i->fh!=2 || h->nodeid!=2) {err=EINVAL;break;}
            size_t amount=i->offset>=LENGTH?0:(LENGTH-i->offset<i->size?LENGTH-i->offset:i->size);
#ifdef DIS_TRACE
            if (trace>=0) dprintf(trace,"%llu %zu\n",(unsigned long long)i->offset,amount);
#endif
            if (amount && !get_bytes(i->offset,amount,reply)) {err=EIO;break;}
            ensure(answer(fd,h,0,reply,amount));
            continue;
        }
        case FUSE_STATFS: {
            struct fuse_statfs_out out={.st={.blocks=LENGTH/S,.files=2,.bsize=S,.frsize=S,.namelen=255}};
            ensure(answer(fd,h,0,&out,sizeof out));
            continue;
        }
        case FUSE_DESTROY: return 0;
        case FUSE_RELEASE: case FUSE_FLUSH: case FUSE_FSYNC: break;
        case FUSE_FORGET: case FUSE_BATCH_FORGET: continue;
        case FUSE_INTERRUPT: err=EAGAIN; break;
        default: err=ENOSYS; break;
        }
        ensure(answer(fd,h,err,NULL,0));
    }
    return 0;
}
