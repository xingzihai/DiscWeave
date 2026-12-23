# Contributing to DiscWeave

Use a Linux x86-64 checkout, the .NET 10 SDK, Python 3.10+, a C compiler, libc development files, OpenSSL 3 and zlib headers and static archives. Install the GUI and boot dependencies listed in the [quick start](README.en.md) and [examples](examples/README.md) if needed.

```bash
sudo apt install build-essential zlib1g-dev libssl-dev
./linux-gui/build-local.sh
python3 -B tests/test_dvd_blend.py -v
./linux-gui/run.sh
```

Set DIS_UBUNTU_ISO to the local path of the Ubuntu Server 26.04.1 amd64 ISO for the four optional original-layout tests. Never commit OS images, local calibration photographs, build outputs or personal paths. Use synthetic volumes for automated tests. Any change to a boot adapter should include a read-only virtual optical boot test and record the exact distribution, firmware and last successful step.

The release bundles the CLI Release DLLs, the static bin/dis-live built by build-local.sh, and a Linux x64 .NET 10 runtime. See tools/package-discweave.sh. Run the same tests on an extracted build. Upstream Windows development notes are in [CONTRIBUTING.upstream.md](CONTRIBUTING.upstream.md).

For media reports include the MID, ring code, drive model, recording speed, preset and readback result. Share only images and calibration data you have permission to publish.

To package a clean, committed source checkout after building, run `./tools/package-discweave.sh /path/to/dotnet-runtime-10-linux-x64`. Use a standalone runtime directory containing dotnet, host, shared and the runtime notices. The binary download omits the upstream Windows UI and large reference media. Use the matching source archive for the full tree.

## Desktop releases

On Ubuntu 24.04 with .NET 10 SDK, gcc, libssl-dev, zlib1g-dev, curl, zip and unzip, run these separately from a clean commit.

```sh
tools/build-linux-release.sh v0.2.0
tools/package-windows.sh v0.2.0
```

The Linux packaging script archives HEAD. Cross-publish Windows from Linux to include the native Linux readers. The Windows package pins the CPython embedded archive by SHA-256. Run the extracted DiscWeave.exe with `--smoke-test` on Windows x64 with WebView2. It loads a DIS preset and sample artwork, writes a small protected archive and checks both recovered files.

Run **Desktop builds** without a version for validation only. Supply a fresh vX.Y.Z on main to create a preview after tests pass, or push a matching tag. The publish job alone gets write permission. Pull requests build and test without publishing.
