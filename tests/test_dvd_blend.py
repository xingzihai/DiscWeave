"""Offline integration checks for dvd-blend. Uses a temporary, scaled-down volume."""
import json
import sys
import os
import shutil
from pathlib import Path
import struct
import subprocess
import tempfile
import unittest
import zlib


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "bin/disc-image-studio"
APP = ROOT / "src/DiscImageStudio.Cli/bin/Release/net10.0/disc-image-studio.dll"
SECTOR = 2048


def solid_png(path, value):
    """A single gray test pixel at the requested level."""
    def chunk(name, body):
        return struct.pack(">I", len(body)) + name + body + struct.pack(">I", zlib.crc32(name + body))
    path.write_bytes(b"\x89PNG\r\n\x1a\n" +
                     chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 0, 0, 0, 0)) +
                     chunk(b"IDAT", zlib.compress(bytes([0, value]))) + chunk(b"IEND", b""))


def joliet(iso):
    """Independently follow on-disc Joliet addresses instead of trusting the JSON."""
    vd = iso[17*SECTOR:18*SECTOR]
    if vd[:7] != b"\x02CD001\x01" or vd[88:90] != b"%/":
        raise ValueError("Missing Joliet descriptor")
    todo = [("", vd[156:190])]
    result = {}
    while todo:
        prefix, record = todo.pop()
        start, length = (struct.unpack_from("<I", record, i)[0] for i in (2, 10))
        data = iso[start*SECTOR:start*SECTOR+length]
        if not record[25] & 2:
            result[prefix] = (start, data)
            continue
        i = 0
        while i < len(data):
            if not data[i]:
                i += SECTOR - i % SECTOR
                continue
            entry = data[i:i + data[i]]
            i += len(entry)
            if entry[32] == 1:
                continue
            name = entry[33:33 + entry[32]].decode("utf-16-be").removesuffix(";1")
            todo.append(((prefix + "/" + name).lstrip("/"), entry))
    return result


class BlendTest(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.disc = json.loads((ROOT / "linux-gui/presets.json").read_text())[0]
        self.disc.update(sectors=8192, linear=0, quadratic=0, cubic=0)
        self.image = ROOT / "examples/moon-cranes.png"
        self.folder = self.root / "文档"
        self.folder.mkdir()
        self.payload = self.folder / "说明.txt"
        self.payload.write_bytes(("白云\n" * 800).encode())
        self.empty = self.folder / "空"
        self.empty.touch()
        self.extra = self.root / "extra.bin"
        self.extra.write_bytes(bytes(range(256)) * 39)
        self.inputs = [self.folder, self.extra]

    def blend(self, name, export=False, fail=False, **options):
        base = self.root / name
        base.mkdir(exist_ok=True)
        cfg = dict(image=str(self.image), geometry=self.disc, label="CRANES",
                   inputs=list(map(str, self.inputs)), preview=str(base / "preview.png"),
                   map=str(base / "map.png"), report=str(base / "report.json"),
                   output=str(base / "disc.iso") if export else "")
        cfg.update(options)
        req = base / "request.json"
        req.write_text(json.dumps(cfg))
        command = [CLI] if os.access(CLI, os.X_OK) else ["dotnet", APP]
        result = subprocess.run([*command, "dvd-blend", "--request", req],
                                capture_output=True, text=True, timeout=90)
        self.assertFalse(list(base.glob(".blend-*")))
        if fail:
            self.assertNotEqual(0, result.returncode)
            return
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(1, json.loads(result.stdout.splitlines()[-1])["value"])
        self.assertEqual(export, (base / "disc.iso").exists())
        return json.loads((base / "report.json").read_text())

    def test_dis_profiles(self):
        def read(path):
            command = [CLI] if os.access(CLI, os.X_OK) else ["dotnet", APP]
            return subprocess.run([*command, "dvd-presets", path], capture_output=True, timeout=30)
        built = json.loads(read(ROOT/"src/DiscImageStudio.Core/Presets/built-in-disc-presets.json").stdout)
        self.assertEqual(built, json.loads((ROOT/"linux-gui/presets.json").read_text())[1:])
        ritek, = json.loads(read(ROOT/"examples/dis-presets.json").stdout)
        self.assertEqual((ritek['totalSectors'],ritek['sectors']), (2298496,2297888))
        for session in (ROOT/"docs/examples").glob("*/*.calibration.json"):
            p, = json.loads(read(session).stdout)
            self.assertGreaterEqual(p['totalSectors'],p['sectors'])
        invalid = self.root/'invalid.json'
        doc = json.loads((ROOT/'examples/dis-presets.json').read_text())
        doc["disabledDvdPresetIds"] = [doc["dvdPresets"][0]["id"]]
        invalid.write_text(json.dumps(doc))
        self.assertNotEqual(read(invalid).returncode,0)
        self.blend("bad-total", fail=True, geometry=dict(self.disc,totalSectors=8000))
        self.blend("full-track", export=True, geometry=dict(self.disc,totalSectors=8800))
        self.assertEqual((self.root/'full-track/disc.iso').stat().st_size,8192*SECTOR)
        self.blend("short-track", export=True)
        self.assertNotEqual((self.root/'short-track/disc.iso').read_bytes(), (self.root/'full-track/disc.iso').read_bytes())

    def test_live_profiles(self):
        import runpy
        helpers = runpy.run_path(str(ROOT / "experiments/live-boot/live.py"))
        detect = helpers["detect"]
        paths = set()
        for profile, (kernel, initrd, marker, _) in helpers["PROFILES"].items():
            sample = {kernel, initrd, marker.replace("*","base")}
            self.assertEqual(detect(sample), profile)
            paths.update(sample)
            with self.assertRaises(ValueError):
                detect(sample - {initrd})
        with self.assertRaises(ValueError):
            detect(paths)

    def test_live_cross_distribution_reader(self):
        # A small stand-in for GRUB's PVD and reserved initrd descriptor.
        # Tests the exact encoder, optical reader and offline restore path.
        import hashlib
        import runpy
        reader = ROOT / 'bin/dis-live'
        if not reader.is_file():
            self.skipTest('Build the Linux reader with linux-gui/build-local.sh')
        template = bytearray(64 * SECTOR)
        template[32768:32774] = b'\x01CD001'
        struct.pack_into('<I', template, 32768+80, 64)
        source = self.root/'example.iso'
        data = bytes(range(256)) * (8192*4+8)
        source.write_bytes(data)
        marker = 36*SECTOR
        digest = hashlib.sha256(data).digest()
        struct.pack_into('<16sQ32s', template, marker, b'DIS_LIVE_SLOT_V1', len(data), digest)
        prefix = self.root/'prefix.iso'
        prefix.write_bytes(template)
        gray = self.root/'gray.png'
        solid_png(gray,128)
        options = dict(inputs=[], image=str(gray), format="linux-live", bootIso=str(source),
                       bootPrefix=str(prefix), bootProfile="debian-live")
        report = self.blend("portable", export=True, **options)
        self.assertEqual(report["stats"]["indexLba"],65)
        self.assertEqual(report["stats"]["protectionColumns"],65)
        self.assertEqual(report["stats"]["protectionGroups"],2)
        image = self.root/'portable/disc.iso'
        desc = self.root/'desc'
        with image.open('r+b') as f:
            f.seek(marker)
            desc.write_bytes(f.read(96+70*2*32))
            f.seek(65*SECTOR)
            f.write(b'bad index')
            for i in range(5):
                f.seek(report['first']*SECTOR+i*2*65536)
                f.write(b'bad')
        def request():
            return subprocess.run([reader,image,desc], input=f'0 32\n{len(data)-4097} 4097\n'.encode(),
                                  capture_output=True, timeout=20)
        result = request()
        self.assertEqual(result.returncode,0,result.stderr)
        self.assertEqual(result.stdout,data[:32]+data[-4097:])
        self.assertIn(b'index=1',result.stderr)
        self.assertIn(b'recovered block=0',result.stderr)
        decoder = runpy.run_path(str(ROOT / 'src/DiscImageStudio.Dvd/restore.py'))
        decoder['unpack'](self.root/'ok',image=image)
        self.assertEqual((self.root/'ok/example.iso').read_bytes(),data)
        with image.open('r+b') as f:
            f.seek(report['first']*SECTOR+10*65536)
            f.write(b'bad')
        result = request()
        self.assertNotEqual(result.returncode,0)
        self.assertEqual(result.stdout,b'')
        self.assertIn(b'beyond budget',result.stderr)
        template[marker+24] ^= 1
        prefix.write_bytes(template)
        self.blend('invalid-live', export=True,fail=True, **options)
        self.assertFalse((self.root/'invalid-live/disc.iso').exists())

    def test_archive_sequential_restore(self):
        (self.folder / "空目录").mkdir()
        self.payload.write_bytes(bytes(range(251))*22121)
        self.extra.write_bytes(b"odd")
        report = self.blend("tape", export=True, format="archive", strategy="auto")
        stats = report["stats"]
        self.assertEqual(stats["selectedScale"], 1)
        self.assertEqual(stats["lostSamples"], 0)
        self.assertGreater(stats["mixedBytes"], 0)
        self.assertGreater(stats["grayBytes"], stats["graySectors"] * SECTOR)
        img = self.root / "tape/disc.iso"
        tree = joliet(img.read_bytes())
        out = self.root / "copied"
        out.mkdir()
        for name, (_, data) in tree.items():
            (out / name).write_bytes(data)
        # Check physical artwork bytes, not just the rendered preview.
        empty = self.blend("tape-empty", export=True, format="archive", inputs=[])
        bare = (self.root / "tape-empty/disc.iso").read_bytes()
        filled = img.read_bytes()
        index = tree["INDEX.BIN"][1]
        m, n = struct.unpack_from("<II", index, 16)
        mask = zlib.decompress(index[56+m:56+m+n])
        pos = max(report["first"], empty["first"]) * (SECTOR // 8)
        for i in range(pos, len(filled)//8):
            if not (mask[i//8] & (1 << (i%8))) and bare[8*i:8*i+8] != filled[8*i:8*i+8]:
                self.fail("A file overwrote marked artwork")
        script = out / "RESTORE.PY"
        self.assertEqual(script.read_bytes(), (ROOT / "src/DiscImageStudio.Dvd/restore.py").read_bytes())
        def recover(name, *args, fail=False):
            path = self.root / name
            res = subprocess.run([sys.executable, "-I", script, path, *args],
                                 capture_output=True, text=True, timeout=45)
            self.assertEqual(res.returncode == 0, not fail, res.stderr)
            if not fail:
                for original in (self.payload, self.empty, self.extra):
                    self.assertEqual(original.read_bytes(), (path / original.relative_to(self.root)).read_bytes())
                self.assertTrue((path / "文档/空目录").is_dir())
            return path
        recover("restored")
        recover("from-image", "--image", img)
        recover("restored", fail=True)
        self.assertEqual((self.root / "restored/extra.bin").read_bytes(), b"odd")
        part = out / "SLOT00.BIN"
        with part.open("r+b") as f:
            f.write(bytes(131072))
        self.assertFalse(recover("bad-data", fail=True).exists())
        with (out / "INDEX.BIN").open("r+b") as f:
            f.seek(24)
            f.write(bytes(32))
        self.assertFalse(recover("bad-index", fail=True).exists())

    def test_guard_archive_recovery(self):
        # A short group, multiple files, blank directory and partial blocks.
        (self.folder / "子目录").mkdir()
        self.payload.write_bytes(bytes(range(251))*438)
        self.extra.write_bytes(b"xy")
        plain = self.root / "gray.png"
        solid_png(plain,128)
        options = dict(format="guard-archive",image=str(plain))
        preview = self.blend("protected-preview",**options)
        report = self.blend("protected",export=True,**options)
        self.assertEqual(preview["stats"],report["stats"])
        stats = report["stats"]
        self.assertEqual(stats["protectionBlock"],2048)
        self.assertLess(stats["protectionColumns"],100)
        self.assertEqual(stats["indexCopies"],2)
        img = self.root/"protected/disc.iso"
        tree = joliet(img.read_bytes())
        self.assertEqual(tree["INDEX.BIN"][1],tree["BACKUP.BIN"][1])
        mount = self.root/"mount"
        mount.mkdir()
        for name,(_,content) in tree.items():
            (mount/name).write_bytes(content)
        def restore(name, *args, fail=False):
            dest = self.root/name
            proc = subprocess.run([sys.executable,"-I",mount/"RESTORE.PY",dest,*args],
                                  text=True,capture_output=True,timeout=25)
            self.assertEqual(proc.returncode==0,not fail,proc.stderr)
            if fail:
                self.assertFalse(dest.exists())
            else:
                self.assertTrue((dest/"文档/子目录").is_dir())
                for f in [self.payload,self.extra,self.empty]:
                    self.assertEqual((dest/f.relative_to(self.root)).read_bytes(),f.read_bytes())
            return proc
        restore("from-iso","--image",img)
        (mount/"INDEX.BIN").unlink()
        part = mount/"SLOT00.BIN"
        def damage(i):
            with part.open("r+b") as f:
                f.seek(i*2048)
                b=f.read(1)[0]
                f.seek(i*2048)
                f.write(bytes([b^123]))
        k=stats["protectionColumns"]
        for i in (0,1,2,k,k+3): damage(i)
        fixed=restore("from-parts")
        self.assertIn("Recovered index",fixed.stdout)
        self.assertIn("Repaired group",fixed.stdout)
        damage(3)
        self.assertIn("more than five",restore("too-many",fail=True).stderr)
        # Loss of the primary magic must also work directly on the raw image.
        with img.open("r+b") as f:
            f.seek(64*SECTOR)
            f.write(bytes(56))
        restore("damaged-iso","--image",img)
        with img.open("r+b") as f:
            f.seek((64+(report["first"]-64)//2)*SECTOR)
            f.write(bytes(56))
        restore("no-index","--image",img,fail=True)

    def test_guard_gray_budget(self):
        self.image = self.root/"binary.png"
        solid_png(self.image,255)
        options = dict(format="guard-archive",inputs=[str(self.extra)])
        self.blend("strict",export=True,fail=True,**options)
        self.assertFalse((self.root/"strict/disc.iso").exists())
        report=self.blend("dither",export=True,autoGray=True,**options)
        stats=report["stats"]
        self.assertGreater(stats["convertedSamples"],0)
        self.assertGreater(stats["markedSamples"],0)
        self.assertGreaterEqual(stats["grayBytes"],stats["fileBytes"]+stats["recoveryBytes"])
        dest=self.root/"from-dither"
        subprocess.run([sys.executable,"-I",ROOT/"src/DiscImageStudio.Dvd/restore.py",dest,
                        "--image",self.root/"dither/disc.iso"],check=True,capture_output=True)
        self.assertEqual((dest/"extra.bin").read_bytes(),self.extra.read_bytes())
        self.blend("empty-guard",export=True,autoGray=True,format="guard-archive",inputs=[str(self.empty)])
        subprocess.run([sys.executable,"-I",ROOT/"src/DiscImageStudio.Dvd/restore.py",self.root/"zero",
                        "--image",self.root/"empty-guard/disc.iso"],check=True,capture_output=True)
        self.assertEqual((self.root/"zero/空").read_bytes(),b"")

    def test_keep_optical_iso(self):
        # Minimal synthetic catalog for layout tests only, no executable stub.
        data=bytearray(64*SECTOR)
        for sector,kind in ((16,1),(17,0),(18,255)):
            struct.pack_into("B5sB",data,sector*SECTOR,kind,b"CD001",1)
        struct.pack_into("<I",data,16*SECTOR+80,64)
        struct.pack_into("<H",data,16*SECTOR+128,SECTOR)
        struct.pack_into("23s",data,17*SECTOR+7,b"EL TORITO SPECIFICATION")
        struct.pack_into("<I",data,17*SECTOR+71,32)
        cat=32*SECTOR
        struct.pack_into("<BB",data,cat,1,0)
        struct.pack_into("<HH",data,cat+28,0x55aa,0xaa55)
        struct.pack_into("<B5xHI",data,cat+32,0x88,4,34)
        struct.pack_into("<BBH",data,cat+64,0x91,0xef,1)
        struct.pack_into("<B5xHI",data,cat+96,0x88,4,35)
        boot=self.root/"generic.iso"
        boot.write_bytes(data)
        options=dict(format="keep-boot",bootIso=str(boot),inputs=[])
        report=self.blend("kept",export=True,**options)
        self.assertEqual(report["stats"]["platforms"],["BIOS","UEFI"])
        iso=self.root/"kept/disc.iso"
        with iso.open("rb") as stream:
            self.assertEqual(data,stream.read(len(data)))
        self.assertEqual(iso.stat().st_size,self.disc["sectors"]*SECTOR)
        struct.pack_into("<I",data,cat+40,1025)
        boot.write_bytes(data)
        self.blend("out-of-range",fail=True,export=True,**options)
        self.assertFalse((self.root/"out-of-range/disc.iso").exists())
        data[cat+30]=0
        boot.write_bytes(data)
        self.blend("bad-catalog",fail=True,**options)
        self.blend("not-an-iso",inputs=[],format="keep-boot",bootIso=str(self.extra),fail=True)

    def test_archive_never_overwrites_art(self):
        self.image = self.root / "solid.png"
        solid_png(self.image, 255)
        self.blend("cannot-fit", format="archive", export=True, fail=True)
        self.assertFalse((self.root / "cannot-fit/disc.iso").exists())
        self.blend("no-scale", format="archive", scale=.75, fail=True)
        self.blend("no-hybrid", format="hybrid-full", inputs=[], fail=True)

    def test_report_and_joliet_roundtrip(self):
        preview = self.blend("preview")
        saved = self.blend("export", export=True)
        self.assertEqual(preview, saved)
        folder = self.root / "export"
        self.assertEqual(saved, json.loads((folder / "disc.iso.json").read_text()))
        for png in ("preview.png", "map.png"):
            self.assertEqual((self.root / "preview" / png).read_bytes(), (folder / png).read_bytes())
        iso = (folder / "disc.iso").read_bytes()
        self.assertEqual(len(iso), SECTOR * self.disc["sectors"])
        tree = joliet(iso)
        self.assertEqual(len(tree), 3)
        for file in saved["files"]:
            name = file["relativePath"]
            self.assertEqual(tree[name], (file["start"], (self.root / name).read_bytes()))
        self.assertEqual(0, saved["stats"]["changedSectors"])
        self.blend("export", export=True, fail=True)
        self.assertEqual(iso, (folder / "disc.iso").read_bytes())

    def test_gray_and_fallback(self):
        self.image = self.root / "solid.png"
        solid_png(self.image, 128)
        gray = self.blend("gray")["stats"]
        self.assertEqual(gray["graySectors"], gray["totalSectors"] - gray["metadataSectors"])
        for tone in (0, 255):
            solid_png(self.image, tone)
            stats = self.blend(str(tone))["stats"]
            self.assertEqual(0, stats["graySectors"])
            self.assertEqual(stats["placedSectors"] * 256, stats["lostSamples"])
        self.assertEqual(0, self.blend("blank", inputs=[])["stats"]["fileCount"])

    def test_reject_invalid_inputs(self):
        self.blend("duplicate", inputs=[str(self.extra)] * 2, fail=True)
        self.blend("overlap", output=str(self.folder / "new.iso"), fail=True)
        self.blend("invalid", low=250, high=2, fail=True)
        self.blend("reserved", first=8191, fail=True)
        with self.extra.open("wb") as f:
            f.truncate(self.disc["sectors"] * SECTOR)
        self.blend("full", export=True, fail=True)
        self.assertFalse((self.root / "full/disc.iso").exists())

    def test_many_sizes_do_not_overlap(self):
        self.image = self.root / "dark.png"
        solid_png(self.image, 0)
        for n in range(1, 70):
            with (self.folder / f"{n}.bin").open("wb") as stream:
                stream.truncate(n * SECTOR)
        report = self.blend("batch")
        prev = report["first"]
        for file in sorted(report["files"], key=lambda f: f["start"]):
            if file["length"]:
                self.assertGreaterEqual(file["start"], prev)
                prev = file["start"] + file["sectors"]
        self.assertLessEqual(prev, report["end"])
        self.assertEqual(report["stats"]["placedSectors"], report["stats"]["changedSectors"])

    def test_auto_preserves_full_size_when_possible(self):
        report = self.blend("fits", strategy="auto", includeGrayRuns=True)
        self.assertEqual(report["stats"]["trials"], 1)
        self.assertEqual(report["stats"]["selectedScale"], 1)
        self.assertEqual(sum(length for _, length in report["grayRuns"]), report["stats"]["graySectors"])

    def test_auto_reduces_visible_loss(self):
        self.image = self.root / "paper.png"
        solid_png(self.image, 255)
        with self.extra.open("wb") as f:
            f.truncate(3700 * SECTOR)
        a = self.blend("optimize", strategy="auto")
        b = self.blend("optimized", strategy="auto", export=True)
        self.assertEqual(a, b)
        stats = b["stats"]
        self.assertGreater(stats["originalLostSamples"], 0)
        self.assertEqual(stats["lostSamples"], 0)
        self.assertLess(stats["selectedScale"], 1)
        self.assertGreater(b["stats"]["markedSamples"], 0)
        self.assertEqual(joliet((self.root / "optimized/disc.iso").read_bytes())["extra.bin"][1],
                         self.extra.read_bytes())

    def test_udf_roundtrip_and_minimum_loss(self):
        self.extra.write_bytes(bytes(range(251)) * 40001)
        report = self.blend("udf", format="udf", strategy="spread", export=True)
        self.assertEqual(report, self.blend("udf-preview", format="udf", strategy="spread"))
        self.assertEqual(report["format"], "udf")
        stats = report["stats"]
        self.assertEqual(stats["changedSectors"], max(0, stats["placedSectors"] - stats["graySectors"]))
        iso = (self.root / "udf/disc.iso").read_bytes()
        self.assertIn(b"NSR03", iso[16*SECTOR:20*SECTOR])
        self.assertEqual(len(report["files"]), 3)
        used = set()
        for file in report["files"]:
            data = bytearray()
            for part in file["extents"]:
                start, size = part["start"], part["sectors"]
                self.assertGreaterEqual(start, report["first"])
                self.assertLessEqual(start + size, report["end"])
                used.update(range(start, start + size))
                data.extend(iso[start*SECTOR:(start+size)*SECTOR])
            self.assertEqual(data[:file["length"]], (self.root / file["relativePath"]).read_bytes())
        self.assertEqual(len(used), stats["placedSectors"])

    def test_invalid_formats_and_boot_inputs(self):
        self.blend("invalid-format", format="other", fail=True)
        self.blend("bad-udf", format="udf", multiExtent=True, fail=True)
        self.blend("mixed-boot", format="boot", bootIso=str(self.extra), fail=True)
        self.disc["sectors"] = 2297888
        self.blend("unknown-boot", inputs=[], format="boot", bootIso=str(self.extra), export=True, fail=True)
        self.assertFalse((self.root / "unknown-boot/disc.iso").exists())
        self.blend("ram-data", format="ram-boot", bootIso=str(self.extra), fail=True)
        self.blend("guard-data", format="guard-boot", bootIso=str(self.extra), fail=True)
        self.blend("guard-missing", format="guard-boot", inputs=[], fail=True)
        self.blend("stream-data", format="stream-boot", bootIso=str(self.extra), fail=True)
        self.blend("stream-missing", format="stream-boot", inputs=[], fail=True)
        self.blend("ram-missing", format="ram-boot", inputs=[], fail=True)
        self.blend("hybrid-data", format="hybrid", bootIso=str(self.extra), fail=True)
        self.blend("hybrid-missing", inputs=[], format="hybrid", fail=True)
        self.blend("hybrid-unknown", inputs=[], format="hybrid", bootIso=str(self.extra), fail=True)

    @unittest.skipUnless(os.environ.get("DIS_UBUNTU_ISO"), "requires the official Ubuntu Server ISO")
    def test_guard_boot_budgets_recovery_without_covering_art(self):
        self.disc = json.loads((ROOT / "linux-gui/presets.json").read_text())[0]
        data = self.blend("guard", inputs=[], format="guard-boot", fitInk=True, bootIso=os.environ["DIS_UBUNTU_ISO"])
        stats = data["stats"]
        self.assertEqual(data["format"], "guard-boot")
        self.assertEqual(stats["reservedSamples"] + stats["lostSamples"], 0)
        unit = 16*2048
        metadata = 2 + (stats["indexBytes"]+unit-1)//unit + 2*((105*447*32+unit-1)//unit)
        self.assertEqual(stats["fileBytes"] + stats["recoveryBytes"], 105*447*65536 + metadata*unit)
        self.assertGreaterEqual(stats["grayBytes"], stats["fileBytes"] + stats["recoveryBytes"])

    @unittest.skipUnless(os.environ.get("DIS_UBUNTU_ISO"), "requires the official Ubuntu Server ISO")
    def test_stream_boot_preserves_ink(self):
        self.disc = json.loads((ROOT / "linux-gui/presets.json").read_text())[0]
        data = self.blend("stream", inputs=[], format="stream-boot", fitInk=True, bootIso=os.environ["DIS_UBUNTU_ISO"])
        self.assertEqual(data["format"], "stream-boot")
        stats = data["stats"]
        self.assertGreater(stats["selectedScale"], 1.07)
        self.assertEqual(stats["reservedSamples"] + stats["lostSamples"], 0)
        self.assertGreater(stats["grayBytes"], stats["fileBytes"])
        self.assertGreater(stats["bootstrapEnd"] - stats["bootstrapStart"], 63467)

    @unittest.skipUnless(os.environ.get("DIS_UBUNTU_ISO"), "requires the official Ubuntu Server ISO")
    def test_ram_boot_preserves_ink(self):
        self.disc = json.loads((ROOT / "linux-gui/presets.json").read_text())[0]
        options = dict(inputs=[], format="ram-boot", bootIso=os.environ["DIS_UBUNTU_ISO"])
        data = self.blend("ram", **options)
        stats = data["stats"]
        self.assertEqual(data["format"], "ram-boot")
        self.assertEqual(stats["selectedScale"], 1)
        self.assertEqual(stats["lostSamples"] + stats["reservedSamples"], 0)
        self.assertGreater(stats["mixedBytes"], 0)
        self.assertGreater(stats["grayBytes"], stats["fileBytes"])
        self.assertGreater(stats["bootstrapStart"], data["first"])
        self.assertLess(stats["bootstrapStart"], data["end"])
        edge = self.blend("edge", fitInk=True, **options)["stats"]
        self.assertGreater(edge["selectedScale"], 1.07)
        self.assertLess(edge["outerMarginMm"], .05)
        self.assertLess(edge["bootstrapEnd"], data["end"] // 4)
        self.assertEqual(edge["reservedSamples"] + edge["lostSamples"], 0)
        self.assertGreater(edge["markedSamples"], stats["markedSamples"])
        self.blend("reference", inputs=[], format="archive")
        self.assertEqual((self.root / "reference/preview.png").read_bytes(),
                         (self.root / "ram/preview.png").read_bytes())
        solid_png(self.root / "black.png", 0)
        self.blend("blocked", fail=True, image=str(self.root / "black.png"), **options)

    @unittest.skipUnless(os.environ.get("DIS_UBUNTU_ISO"), "requires the official Ubuntu Server ISO")
    def test_ubuntu_hybrid_capacity(self):
        self.disc = json.loads((ROOT / "linux-gui/presets.json").read_text())[0]
        options = dict(inputs=[], format="hybrid", bootIso=os.environ["DIS_UBUNTU_ISO"])
        full = self.blend("full", format="hybrid-full", inputs=[], strategy="auto",
                          bootIso=os.environ["DIS_UBUNTU_ISO"])
        self.assertEqual(full["stats"]["selectedScale"], 1)
        self.assertLess(full["stats"]["lostSamples"] / full["stats"]["markedSamples"], .025)
        self.assertEqual(full["stats"]["splitFiles"], 187)
        for file in full["files"]:
            if len(file["extents"]) > 1:
                self.assertTrue(file["relativePath"].startswith("pool/") or
                                file["relativePath"] == "casper/ubuntu-server-minimal.squashfs")
        for name, opt in [("target", dict(strategy="original", scale=.89)),
                          ("auto", dict(strategy="auto"))]:
            plan = self.blend(name, **options, **opt)
            stats = plan["stats"]
            self.assertGreaterEqual(stats["selectedScale"], .89)
            self.assertEqual(stats["lostSamples"], 0)
            self.assertEqual(stats["splitFiles"], 186)
            boot, packages = [], []
            for file in plan["files"]:
                if file["relativePath"].startswith("pool/"):
                    packages.extend(file["extents"])
                else:
                    self.assertEqual(len(file["extents"]), 1)
                    boot.extend(file["extents"])
            self.assertEqual(len(boot), 642)
            self.assertGreater(len(packages), 100000)
            boot.sort(key=lambda e: e["start"])
            for a,b in zip(boot,boot[1:]):
                self.assertEqual(a["start"]+a["sectors"], b["start"])
            cursor = plan["first"]
            for e in sorted(boot + packages, key=lambda e: e["start"]):
                self.assertGreaterEqual(e["start"], cursor)
                cursor = e["start"] + e["sectors"]
            self.assertLessEqual(cursor, plan["end"])

    def test_gray_file_and_filler_have_equal_preview_weight(self):
        self.blend("empty-udf", format="udf", inputs=[], first=1024)
        report = self.blend("some-udf", format="udf", first=1024)
        self.assertEqual(report["stats"]["changedSectors"], 0)
        self.assertEqual((self.root / "empty-udf/preview.png").read_bytes(),
                         (self.root / "some-udf/preview.png").read_bytes())

    def test_multi_extent_order_and_external_reader(self):
        self.image = self.root / "solid.png"
        solid_png(self.image, 128)
        self.extra.write_bytes(bytes(range(251)) * 11731)
        report = self.blend("multi", strategy="spread", multiExtent=True, export=True)
        self.assertEqual(report["stats"]["splitFiles"], 1)
        path = self.root / "multi/disc.iso"
        image = path.read_bytes()
        record = next(f for f in report["files"] if f["relativePath"] == "extra.bin")
        parts = record["extents"]
        self.assertGreater(len(parts), 1)
        self.assertLessEqual(len(parts), 32)
        stream = b"".join(image[e["start"]*SECTOR:(e["start"]+e["sectors"])*SECTOR] for e in parts)
        self.assertEqual(stream[:record["length"]], self.extra.read_bytes())
        self.assertFalse(any(stream[record["length"]:]))
        if shutil.which("7z"):
            out = subprocess.check_output(["7z", "x", "-so", str(path), "extra.bin"])
            self.assertEqual(len(out), record["length"])
            self.assertEqual(out, self.extra.read_bytes())


if __name__ == "__main__":
    unittest.main()
