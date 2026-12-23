#!/usr/bin/env python3
"""Build trusted chunk hashes only from the supported, verified original ISO."""
from pathlib import Path
import hashlib
import sys

EXPECTED = "cc8a95cde20f6ced61a322420de00f10cc3c90ced545daa46cb9c1a117f1d927"
digest = hashlib.sha256()
table = bytearray()
with Path(sys.argv[1]).open("rb") as source:
    while chunk := source.read(262144):
        digest.update(chunk)
        table.extend(hashlib.sha256(chunk).digest())
if digest.hexdigest() != EXPECTED:
    raise SystemExit("Unsupported Ubuntu ISO")
with Path(sys.argv[2]).open("xb") as f:
    f.write(table)
print(len(table)//32, "verified 256 KiB blocks,", len(table), "bytes of reference hashes")
