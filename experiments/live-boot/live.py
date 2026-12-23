#!/usr/bin/env python3
"""Build a bootable gray archive from a supported x86-64 optical ISO."""
import gzip
import hashlib
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
PROFILES = {
    'alpine': ('/boot/vmlinuz-lts', '/boot/initramfs-lts', '/apks/x86_64/APKINDEX.tar.gz',
               'modules=loop,squashfs,sd-mod,usb-storage'),
    'debian-live': ('/live/vmlinuz', '/live/initrd.img', '/live/filesystem.squashfs',
                    'boot=live components live-media=/dev/loop0'),
    'casper': ('/casper/vmlinuz', '/casper/initrd', '/casper/*.squashfs', 'boot=casper'),
}


def announce(message):
    print(json.dumps(dict(value=0.01, message=message)), flush=True)


def check(condition, message):
    if not condition:
        raise ValueError(message)


def detect(paths):
    matches = [key for key, (k, i, marker, _) in PROFILES.items()
               if k in paths and i in paths and any(Path(p).match(marker) for p in paths)]
    check(len(matches) == 1, '无法唯一识别 Alpine LTS、Debian Live 或 casper 的引导文件，请改用保留启动 ISO 模式。')
    return matches[0]


def alpine_init(path):
    # Read only the plain "init" entry. No files from the source initramfs
    # are extracted into or executed on the build host.
    with gzip.open(path) as f:
        while f.tell() < 256 << 20:
            header = f.read(110)
            check(header[:6] in (b'070701', b'070702'), 'Alpine initramfs 不是受支持的 newc 格式。')
            length, namesize = int(header[54:62],16), int(header[94:102],16)
            check(0 < namesize < 4096 and length < 128<<20, 'Alpine initramfs 条目异常。')
            name = f.read(namesize).rstrip(b'\0')
            f.read((-110-namesize)%4)
            if name in (b'init', b'./init'):
                check(length < 256 << 10, 'Alpine init 太长。')
                script = f.read(length)
                marker = b'# locate boot media and mount it\n'
                check(script.startswith(b'#!/bin/sh') and script.count(marker) == 1 and
                      b'find_boot_repositories > $repofile' in script, '无法识别此版本的 Alpine init 脚本。')
                # The normal scan expects an unmounted removable device and
                # treats our already mounted loop as "no boot medium".
                begin = script.index(b'$MOCK nlplug-findfs ', script.index(marker))
                end = script.index(b'eend $?', begin)
                check(b'$repoopts -a "$ROOT"/tmp/apkovls' in script[begin:end] and end-begin < 1024,
                      'Alpine 引导介质探测脚本不匹配。')
                return (script[:begin] + b'. /dis-hook\nfind_boot_repositories > "$repofile"\n'
                        + script[end:])
            if name == b'TRAILER!!!':
                break
            f.seek(length+(-length)%4, 1)
    raise ValueError('找不到 Alpine init。')


def overlay(files):
    out = bytearray()
    for ino, (name, data, mode) in enumerate([*files, ('TRAILER!!!', b'', 0)], 1):
        raw = name.encode('ascii') + b'\0'
        fields = [ino, mode, 0, 0, 1, 0, len(data), 0, 0, 0, 0, len(raw), 0]
        out.extend(b'070701' + ''.join(f'{i:08x}' for i in fields).encode('ascii') + raw)
        out.extend(bytes(-len(out)%4))
        out.extend(data)
        out.extend(bytes(-len(out)%4))
    out.extend(bytes(-len(out)%512))
    return out


def tools_env():
    env = os.environ.copy()
    for target in ('i386-pc', 'x86_64-efi'):
        check((Path('/usr/lib/grub')/target/'normal.mod').is_file(), '缺少 GRUB '+target+' 模块。')
    for name in ('grub-mkrescue', 'isoinfo', 'xorriso'):
        check(shutil.which(name, path=env['PATH']), '缺少 '+name+'，请安装 GRUB PC、GRUB EFI、genisoimage 和 xorriso。')
    return env


def build(src, temp):
    env = tools_env()
    reader = ROOT/'bin/dis-live'
    check(reader.is_file(), '请先运行 linux-gui/build-local.sh 构建静态读取器。')
    length = src.stat().st_size
    check(src.is_file() and 8<<20 <= length < 2300000*2048 and length%2048 == 0,
          '请选择至少 8 MiB 且按 2048 字节对齐的 Linux ISO。')
    cmd = ['isoinfo','-R','-i',str(src.resolve())]
    paths = set(subprocess.check_output(cmd+['-f']).decode(errors='replace').splitlines())
    profile = detect(paths)
    kernel, initrd, _, args = PROFILES[profile]
    announce('已识别 '+profile+'，正在提取内核和 initramfs')
    tree = temp/'tree'
    boot = tree/'boot'
    (boot/'grub').mkdir(parents=True)
    for name, target in ((kernel, 'kernel'), (initrd, 'original')):
        with (boot/target).open('xb') as out:
            subprocess.run(cmd+['-x',name], stdout=out, check=True)
            check(0 < out.tell() < 384<<20, '启动文件大小异常。')
    with (boot/'kernel').open('rb') as f:
        hdr = f.read(1024)
    check(hdr[514:518] == b'HdrS' and hdr[566]&1, '目前仅支持 Linux x86-64 bzImage。')
    hook = alpine_init(boot/'original') if profile == 'alpine' else (HERE/'init.sh').read_bytes()
    count = (length+65535)//65536
    groups = (count+99)//100
    k = (count+groups-1)//groups
    with src.open('rb') as f:
        sha = hashlib.sha256()
        while block := f.read(1<<20):
            sha.update(block)
    info = struct.pack('<16sQ32s', b'DIS_LIVE_SLOT_V1', length, sha.digest()) + bytes(40+32*groups*(k+5))
    data = overlay([('dis-init', hook, 0o100755), ('dis-profile', profile.encode(), 0o100444),
                    ('dis-hook', (HERE/'hook.sh').read_bytes(), 0o100444),
                    ('dis-live', reader.read_bytes(), 0o100755), ('dis-info', info, 0o100400)])
    (boot/'overlay').write_bytes(data)
    (boot/'grub/grub.cfg').write_text(
        'set timeout=2\nmenuentry "Disc Image Studio - '+profile+' (protected)" {\n'
        ' linux /boot/kernel rdinit=/dis-init '+args+' console=ttyS0,115200n8 console=tty0\n'
        ' initrd /boot/original /boot/overlay\n}\n')
    image = temp/'bootstrap.iso'
    result = subprocess.run(['grub-mkrescue','-o',image,tree,'-volid','DIS_LIVE'],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env)
    check(result.returncode == 0, result.stdout.decode(errors='replace')[-900:])
    return profile, image


def main():
    request = json.loads(Path(sys.argv[1]).read_text())
    check(request['format']=='linux-live' and not request['inputs'], '跨发行版模式需要单个启动 ISO。')
    with tempfile.TemporaryDirectory(prefix='dis-live-') as name:
        folder = Path(name)
        profile, image = build(Path(request['bootIso']), folder)
        request.update(bootPrefix=str(image), bootProfile=profile)
        path = folder/'request.json'
        path.write_text(json.dumps(request))
        engine = sys.argv[2:] or [ROOT/'bin/disc-image-studio']
        return subprocess.call([*engine,'dvd-blend','--request',path])


if __name__ == '__main__':
    try:
        sys.exit(main())
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        sys.exit(str(exc))
