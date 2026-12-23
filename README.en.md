# DiscWeave

**Draw on the data side of a DVD and boot Linux from the artwork.**

[简体中文](README.md) · [Windows / Linux x64 downloads](https://github.com/xingzihai/DiscWeave/releases) · [Examples](examples/README.md)

| Physical DVD | Layout preview |
|:--:|:--:|
| ![Cranes in reflected light](docs/discweave/cranes-2.jpg) | ![DiscWeave Studio](docs/discweave/studio.png) |

DiscWeave maps a picture to the spiral of a recordable single-layer DVD. In protected archives and Linux Live images, it interleaves payload bytes and parity in 8-byte gray slots. The artwork is visible in reflected light. Contrast depends on media, drive, lighting and the content itself.

## Try it

### Windows x64

Verify the ZIP with `Get-FileHash .\DiscWeave-v0.2.0-windows-x64.zip` against SHA256SUMS. Extract everything and open `DiscWeave.exe`. The unsigned preview bundles .NET and embedded Python. Install [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) if missing. Select 纠错归档 and add the sample folder `examples\letters`. Export to NTFS or exFAT for full-size DVDs. Multi-distribution Linux Live authoring is Linux-only. Boot ISO preservation and experimental Ubuntu modes are available on Windows.

### Linux x64

Download the tarball and SHA256SUMS from the release. On Ubuntu 24.04 or Mint 22 with a graphical desktop, run the following commands.

```bash
sha256sum --ignore-missing -c SHA256SUMS
tar -xzf DiscWeave-v0.2.0-linux-x64.tar.gz
cd DiscWeave
sudo apt install python3-gi python3-pil gir1.2-gtk-3.0 gir1.2-webkit2-4.1
./linux-gui/run.sh --format guard-archive --fit-ink --input examples/letters
```

The GUI is in Simplified Chinese. Choose your media under **盘片预设**. **导入 DIS 标定** loads a Disc Image Studio preset document or calibration session for this session. Confirmed fits take priority. A session without a confirmed fit provides only the initial target geometry. **精确排布** calculates the preview. **文件落点** shows placement. **导出 ISO** writes a full image, typically 4.7 GB. Use separate burning software after verifying the image.

- Choose ISO 9660 or UDF to browse files directly.
- Use guard-archive for protected storage. Restore with the GUI or Python 3.10+ before using files.
- Linux Live mode uses GRUB, an extra initramfs and a read-only FUSE view. Tested in BIOS and UEFI VMs with Alpine Standard 3.22.8, Debian Live Standard 13.8.0 and Ubuntu Server 26.04.1 on x86-64. Use the first optical drive. Secure Boot, USB and complete installation are unverified. The outer bootstrap is unprotected.
- Keep independent backups. Five missing columns per group are recoverable under the supported damage model. Both index copies can be lost.

Independent derivative of [Disc Image Studio](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio/tree/c6a25b2bd48961e87b033fb41349c4a7cb99fe32). See [build instructions](CONTRIBUTING.md), [changes](CHANGELOG.md), [GPL-3.0-or-later](LICENSE) and [notices](LICENSE-NOTICE.md).
