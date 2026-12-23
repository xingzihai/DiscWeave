#!/usr/bin/env python3
"""Offline comparison of Ubuntu Server 26.04.1 hybrid DVD masters, using regular files only."""
import argparse
import hashlib
import os
import re
import shutil
import struct
import subprocess
import zlib
from collections import Counter
from pathlib import Path

if not __debug__:
    raise RuntimeError('Verification requires normal Python without -O')

EXPECTED = 'cc8a95cde20f6ced61a322420de00f10cc3c90ced545daa46cb9c1a117f1d927'
BIOS = '/boot/grub/i386-pc/eltorito.img'
MD5 = '/md5sum.txt'
SEC = 2048


def read(f, lba, size=SEC):
    f.seek(lba * SEC)
    data = f.read(size)
    assert len(data) == size, f'Short read at {lba} from {f.name}'
    return data


def parse_layout(report, count=833):
    files = {}
    for line in report.splitlines():
        if not line.startswith('File data lba:'):
            continue
        _, lba, sectors, length, name = line.split(',', 4)
        name = name.strip()[1:-1]
        assert name not in files and int(sectors) == (int(length) + SEC - 1) // SEC, line
        files[name] = int(lba), int(length)
    assert len(files) == count
    return files


def inspect(path, count=833):
    assert path.is_file(), f'Expected regular ISO file: {path}'
    exe = shutil.which('xorriso')
    if not exe:
        raise RuntimeError('xorriso is required')
    env = dict(os.environ, LC_ALL='C')
    cmd = [exe, '-no_rc', '-indev', 'stdio:' + str(path.resolve()),
           '-report_el_torito', 'plain', '-find', '/', '-type', 'f', '-exec', 'report_lba', '--']
    report = subprocess.check_output(cmd, env=env, text=True)
    files = parse_layout(report, count)
    assert 'boot-info-table grub2-boot-info' in report
    catalog = int(re.search(r'El Torito catalog\s*:\s*(\d+)', report)[1])
    bios, efi = re.findall(r'El Torito boot img\s*:\s*\d+\s+(\w+)\s+y\s+none\s+\S+\s+\S+\s+(\d+)\s+(\d+)', report)
    assert bios == ('BIOS', '4', str(files[BIOS][0])) and efi[:2] == ('UEFI', '10296')
    return report, files, catalog, int(efi[2])


def number(data, start):
    value = int.from_bytes(data[start:start + 4], 'little')
    assert value == int.from_bytes(data[start + 4:start + 8], 'big'), 'ISO byte order mismatch'
    return value


def read_tree(f, vd, origin):
    descriptor = read(f, vd)
    joliet = vd in (18, 33)
    assert descriptor[:7] == (b'\2' if joliet else b'\1') + b'CD001\1'
    if joliet:
        assert descriptor[88:91] in (b'%/@', b'%/C', b'%/E')
    stack = [((), origin + number(descriptor, 158), number(descriptor, 166))]
    visited = set()
    files = {}
    empty = set()
    while stack:
        path, sector, size = stack.pop()
        assert sector not in visited and sector > 0 and 0 < size < 1024 * 1024
        visited.add(sector)
        data = read(f, sector, size)
        i = 0
        while i < size:
            if not data[i]:
                i = (i // SEC + 1) * SEC
                continue
            record = data[i:i + data[i]]
            assert 34 <= len(record) == data[i]
            i += len(record)
            name = record[33:33 + record[32]]
            if name in (b'\0', b'\1'):
                continue
            if joliet:
                name = name.decode('utf-16be')
            key = path + (name,)
            lba, length = origin + number(record, 2), number(record, 10)
            if record[25] & 2:
                stack.append((key, lba, length))
            elif length:
                assert key not in files and not record[25] & 128
                files[key] = (lba, length)
            else:
                empty.add(key)
    return files, empty

def check_trees(src, out, old, new, old_catalog, catalog):
    mapping = {old[name]: new[name] for name in old if old[name][1]}
    mapping[old_catalog, SEC] = (catalog, SEC)
    assert len(mapping) == 830
    by_kind = {}
    for vd, origin in ((16, 0), (18, 0), (32, 16), (33, 16)):
        current, empty = read_tree(out, vd, origin)
        assert Counter(current.values()) == Counter(mapping.values()), vd
        joliet = vd in (18, 33)
        if joliet:
            reference, original_empty = read_tree(src, vd, origin)
            assert empty == original_empty, vd
            assert current == {key: mapping[extent] for key, extent in reference.items()}, vd
        if origin:
            assert by_kind[joliet] == (current, empty)
        by_kind[joliet] = (current, empty)
    print('ISO 9660 and Joliet: four directory trees agree, including the offset-16 volume.')


def check_headers(f, efi, bios):
    end = 4 * number(read(f, 16), 80)
    length = os.fstat(f.fileno()).st_size
    pad = length - end * 512
    assert pad in (0, 18 * SEC)
    assert not any(read(f, end // 4, pad))
    mbr = read(f, 0, 512)
    assert mbr[510:] == b'\x55\xaa' and mbr[450] == 238
    assert struct.unpack_from('<II', mbr, 454) == (1, end - 1)
    assert struct.unpack_from('<Q', mbr, 432)[0] == bios * 4 + 4
    previous = None
    for lba, backup in [(1, end - 1), (end - 1, 1)]:
        f.seek(lba * 512)
        header = f.read(92)
        sig, version, size, crc, reserved, pos, alt, first, last, guid, start, count, width, table_crc = struct.unpack('<8s4I4Q16sQ3I', header)
        assert (sig, version, size, reserved) == (b'EFI PART', 65536, 92, 0)
        assert zlib.crc32(header[:16] + bytes(4) + header[20:]) == crc
        assert (pos, alt, first, last) == (lba, backup, 64, end - 64)
        assert start == (2 if lba == 1 else last + 1)
        assert count == 248 and width == 128
        f.seek(start * 512)
        entries = f.read(count * width)
        assert zlib.crc32(entries) == table_crc
        if previous is not None:
            assert (guid, entries) == previous
        previous = guid, entries
        assert entries[128:144] == bytes.fromhex('28732ac11ff8d211ba4b00a0c93ec93b')
        assert not any(entries[384:])
        intervals = [struct.unpack_from('<QQ', entries, i * width + 32) for i in range(3)]
        assert intervals == [(64, efi * 4 - 1), (efi * 4, efi * 4 + 10295), (efi * 4 + 10296, last - 1)]
    print('Protective MBR, GRUB pointer, both GPT headers and tables, EFI range and CRCs passed.')
    print('Zero padding after backup GPT:', pad // SEC, 'DVD sectors (GPT ends at declared ISO boundary).')


def check_boot(src, out, old, new, old_catalog, catalog, old_efi, efi):
    check_headers(out, efi, new[BIOS][0])
    assert read(src, 0, 432) == read(out, 0, 432), 'GRUB MBR code'
    assert read(src, old_efi, 2574 * SEC) == read(out, efi, 2574 * SEC)
    assert old_catalog == catalog == 798 and old[BIOS] == new[BIOS] and new[BIOS][0] == 799
    reference = bytearray(read(src, old_catalog))
    struct.pack_into('<I', reference, 104, efi)
    assert read(out, catalog) == reference
    assert struct.unpack_from('<I', read(out, 17), 71)[0] == catalog
    print('UEFI partition identical. Catalog references relocated EFI image. BIOS position unchanged.')


def check_files(src, out, old, new, efi):
    assert old.keys() == new.keys()
    manifest = read(src, *old[MD5]).decode()
    listed = {name: digest for digest, name in (s.split('  .', 1) for s in manifest.splitlines())}
    assert len(listed) == 831 and new.keys() - listed.keys() == {MD5, BIOS}
    end = 0
    for name, (lba, size) in sorted(new.items(), key=lambda pair: pair[1]):
        assert old[name][1] == size, name
        if size:
            assert end <= lba and lba + (size + SEC - 1) // SEC <= efi, name
            end = lba + (size + SEC - 1) // SEC
        src.seek(old[name][0] * SEC)
        out.seek(lba * SEC)
        digest = hashlib.md5()
        while size:
            n = min(size, 1024 * 1024)
            block = out.read(n)
            assert len(block) == n and block == src.read(n), name
            digest.update(block)
            size -= n
        if name not in (MD5, BIOS):
            assert digest.hexdigest() == listed[name], name
    print('833 files byte-identical including BIOS, 831 MD5s matched.')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('original', type=Path)
    parser.add_argument('target', type=Path)
    args = parser.parse_args()
    _, new, catalog, efi = inspect(args.target)
    _, old, old_catalog, old_efi = inspect(args.original)
    with args.original.open('rb') as src, args.target.open('rb') as out:
        digest = hashlib.sha256()
        while block := src.read(2**20):
            digest.update(block)
        assert digest.hexdigest() == EXPECTED, 'Original Ubuntu 26.04.1 server image SHA-256 differs'
        print('Original ISO SHA-256 confirmed.')
        check_boot(src, out, old, new, old_catalog, catalog, old_efi, efi)
        check_trees(src, out, old, new, old_catalog, catalog)
        check_files(src, out, old, new, efi)


if __name__ == '__main__':
    main()
