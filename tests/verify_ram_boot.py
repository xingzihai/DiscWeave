"""Check ISO bootstrap, directory mappings and original installer data without mounting."""
import argparse
from collections import Counter
import hashlib
import importlib.util
from pathlib import Path

import verify_boot_iso as v


def verify(original, image):
    _, old, old_catalog, old_efi = v.inspect(original)
    _, new, catalog, efi = v.inspect(image, 622)
    with original.open("rb") as src, image.open("rb") as out:
        v.check_boot(src, out, old, new, old_catalog, catalog, old_efi, efi)
        mapping = {(old_catalog, v.SEC): (catalog, v.SEC)}
        for name, (lba, size) in new.items():
            start, length = old[name]
            if not length:
                assert not size
                continue
            mapping[start, length] = lba, size
            assert v.read(src, start, length) == v.read(out, lba, length), name
            if name == "/casper/initrd":
                extra = out.read(size - length)
                assert b"scripts/casper-premount/ORDER\0" in extra
                if b"usr/bin/dis-stream\0" in extra:
                    assert b"etc/dis-chunks\0" in extra
                    src.seek(0)
                    hashes = bytearray()
                    while chunk := src.read(256 * 1024):
                        hashes.extend(hashlib.sha256(chunk).digest())
                    assert bytes(hashes) in extra
                    print("On-demand initrd has the correct digest table for every Ubuntu chunk.")
                else:
                    assert b"usr/bin/dis-restore\0" in extra
            else:
                assert size == length
        for vd, origin in ((16, 0), (18, 0), (32, 16), (33, 16)):
            current, empty = v.read_tree(out, vd, origin)
            source, zeros = v.read_tree(src, vd, origin)
            assert Counter(current.values()) == Counter(mapping.values()), vd
            assert empty == zeros and current == {k: mapping[x] for k, x in source.items() if x in mapping}, vd
        print("All four ISO trees, bootstrap files and appended initrd entries passed.")
    path = Path(__file__).resolve().parents[1] / "src/DiscImageStudio.Dvd/restore.py"
    spec = importlib.util.spec_from_file_location("restore", path)
    restore = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(restore)
    first, end, doc, mask = restore.header(image, None)
    assert len(doc["files"]) == 1 and doc["files"][0]["sha256"].lower() == v.EXPECTED
    assert end * v.SEC == image.stat().st_size
    assert not any(mask[efi*32:])
    for lba, size in new.values():
        if size and lba > first:
            assert not any(mask[lba*32:(lba+(size+2047)//2048)*32])
    print("Index and manifest passed. No data slots overlap the bootstrap.")
    with original.open("rb") as src:
        assert hashlib.file_digest(src, "sha256").hexdigest() == v.EXPECTED


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("original", type=Path)
    p.add_argument("image", type=Path)
    args = p.parse_args()
    verify(args.original, args.image)
