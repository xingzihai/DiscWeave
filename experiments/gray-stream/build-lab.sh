#!/bin/bash
# Run from a separate working directory containing initrd, vmlinuz and dis-chunks.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
test "$(stat -c %s initrd)" = 99677109
test "$(stat -c %s dis-chunks)" = 357408
mkdir -p extension/{usr/bin,etc,scripts/casper-premount}
cc -O2 -Wall -Wextra -Werror -s "$here/gray-stream.c" -o gray-stream -lcrypto -lz
cc -O2 -Wall -Wextra -Werror -s -DINITRAMFS "$here/gray-stream.c" -o extension/usr/bin/dis-stream -lcrypto -lz
cp "$here/premount.sh" extension/scripts/casper-premount/ORDER
cp dis-chunks extension/etc/dis-chunks
(cd extension; printf '%s\n' scripts/casper-premount/ORDER usr/bin/dis-stream etc/dis-chunks | cpio --reproducible --owner=0:0 --quiet -o -H newc) > stream.cpio
(cat initrd; printf '\0\0\0'; cat stream.cpio) > stream-initrd
stat -c '%n %s' stream-initrd
