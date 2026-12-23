"""Verify a mixed Ubuntu boot DVD against the approved Ubuntu original without mounting it."""
import argparse
import ctypes as ct
import hashlib
import os
import sys
from pathlib import Path
from collections import Counter
from verify_boot_iso import EXPECTED, inspect, check_boot, read_tree

BLOCK = 1 << 20


def read_library(image, expected):
    lib = ct.CDLL('libudfread.so.0')
    ptr = ct.c_void_p
    def bind(name,restype,*argv):
        function = getattr(lib,'udfread_'+name)
        function.argtypes = argv
        function.restype = restype
        return function
    init = bind('init',ptr)
    open_volume = bind('open',ct.c_int,ptr,ct.c_char_p)
    close_volume = bind('close',None,ptr)
    open_file = bind('file_open',ptr,ptr,ct.c_char_p)
    size = bind('file_size',ct.c_int64,ptr)
    read = bind('file_read',ct.c_ssize_t,ptr,ptr,ct.c_size_t)
    close_file = bind('file_close',None,ptr)
    ctx = init()
    if not ctx:
        raise RuntimeError('libudfread init failed')
    result = {}
    try:
        if open_volume(ctx,os.fsencode(image)) != 0:
            raise ValueError('libudfread: could not open UDF image')
        buf = ct.create_string_buffer(BLOCK)
        for path,length in expected.items():
            f = open_file(ctx,str(path).encode())
            if not f:
                raise ValueError(f'libudfread: cannot open {path}')
            try:
                if size(f) != length:
                    raise ValueError(f'{path}: UDF length {size(f)}, expected {length}')
                digest = hashlib.sha256()
                position = 0
                while position < length:
                    n = read(f,buf,min(BLOCK,length-position))
                    if n <= 0:
                        raise ValueError(f'{path}: libudfread short read at {position}/{length}')
                    digest.update(memoryview(buf)[:n])
                    position += n
                    if position % (64*BLOCK) == 0:
                        print(f'libudfread {path}: {position}/{length} bytes',file=sys.stderr,flush=True)
                if read(f,buf,1) != 0:
                    raise ValueError(f'{path}: inconsistent EOF')
                result[path] = digest.hexdigest()
            finally:
                close_file(f)
    finally:
        close_volume(ctx)
    return result



def sha_at(stream, pos, length):
    stream.seek(pos*2048)
    digest = hashlib.sha256()
    while length:
        data = stream.read(min(1048576,length))
        assert data
        digest.update(data)
        length -= len(data)
    return digest.hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("original", type=Path)
    parser.add_argument("target", type=Path)
    parser.add_argument('--full-size', action='store_true', help='Allow UDF-only base SquashFS')
    args = parser.parse_args()
    _, old, old_catalog, old_efi = inspect(args.original)
    visible = {k for k in old if not k.startswith('/pool/')}
    if args.full_size:
        visible.remove('/casper/ubuntu-server-minimal.squashfs')
    _, new, catalog, efi = inspect(args.target, len(visible))
    assert set(new) == visible
    with args.original.open('rb') as src, args.target.open('rb') as out:
        assert hashlib.file_digest(src,'sha256').hexdigest() == EXPECTED
        check_boot(src, out, old, new, old_catalog, catalog, old_efi, efi)
        for vd in [16,18]:
            tree, empty = read_tree(out,vd,0)
            assert Counter(tree.values()) == Counter([v for v in new.values() if v[1]]+[(catalog,2048)])
        expected = {k:sha_at(src,*v) for k,v in old.items()}
        for k,(pos,size) in new.items():
            length = old[k][1]
            if k == '/casper/initrd':
                assert length < size <= (length+2047)//2048*2048
                out.seek(pos*2048+length)
                extra = out.read(size-length)
                assert extra.lstrip(bytes(1)).startswith(b'070701') and b'scripts/casper-premount/ORDER' in extra
                assert hashlib.sha256(extra).hexdigest() == 'fde057769d03bbf3304e25688ad719a76b1c646b086ed32f7a6694356cd2441f'
                print('Boot-only initrd extension:',size-length,'bytes')
            else:
                assert size==length
            assert sha_at(out,pos,length)==expected[k], k
        print(f'ISO boot namespace and Joliet validated, {len(new)} files including extended initrd')
    actual = read_library(args.target, {k:v[1] for k,v in old.items()})
    assert actual == expected
    print('Full UDF SHA-256 comparison passed for all 833 files including 186 packages and original initrd.')


if __name__=='__main__':
    main()
