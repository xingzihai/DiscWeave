# DISFEC01 离线救援实验

适用于 RAM-Guard.iso 和新版按需自动修复镜像 Stream-Guard.iso 内的 Ubuntu Server 26.04.1 amd64，原版 SHA-256 为 `cc8a95cde20f6ced61a322420de00f10cc3c90ced545daa46cb9c1a117f1d927`。程序只读普通文件。请先在硬盘上准备完整长度的读盘镜像，维持坏扇区的位置，用零等占位并保存读错范围。不要把初版 RAM-Full 或无冗余的 Stream-FUSE当成有冗余的镜像。

## 救援

Linux，Python 3.11+，NumPy。推荐至少 5 GiB 空闲内存，导出还需约 3 GB 可用磁盘空间。解压后在本目录运行。下列参数为文件路径。单独运行第一条命令即可验证。

```bash
python3 fec.py recover RAM-Guard.iso
python3 fec.py recover RAM-Guard.iso --output ubuntu-recovered.iso
```

已知坏区可以重复提供 `--lost 起始LBA 结束LBA`。每个扇区 2048 字节，从零计数，含起点、不含终点。此选项会在内存中把指定区域全部当成零。下例故意模拟主索引和一段灰区丢失。

```bash
python3 fec.py recover RAM-Guard.iso --lost 816 3413 --lost 5237 5269 --output test-recovered.iso
```

工具先查找定位记录、索引及校验表，再逐块验证。未知位置的变化按整块处理。已知读错按受影响的逻辑 2 KiB 区间处理。`--whole` 强制整块判失，适用于同块还有未报告损坏时的复试。恢复后核验整份原版 SHA-256，临时输出回读通过才用硬链接创建最终文件。目的目录需支持硬链接，已有同名文件会拒绝覆盖。

单组同一位置最多可丢 5 列，数据和校验合计。六列重叠、两份定位记录或索引或校验表同时损坏，都可能使救援失败。两份定位记录都在最后 32 MiB，集中受损风险仍在。纠错保护内层 ISO，无法修补外层引导或盘面图案。只有带 DISLIVE1 目录及新版读取器的 guard-boot 支持启动和安装时按需修复，RAM-Guard 仅支持离线救援。只支持本文指定的原版。无保护的 DISGRAY1 仍用原有读取器还原。

## 复现编码与故障实验

```bash
cc -O3 -Wall -Wextra -fPIC -shared axpy.c -o axpy.so
python3 fec.py --accelerator ./axpy.so build RAM-Full.iso ubuntu-original.iso protected.tail > plan.json
python3 fec.py materialize RAM-Full.iso protected.tail RAM-Guard.iso
python3 test_full.py RAM-Guard.iso ubuntu-original.iso --accelerator ./axpy.so > erasure.log
xorriso -indev ubuntu-original.iso -find / -type f -exec report_lba -- > files.lba
python3 audit_files.py RAM-Guard.iso ubuntu-original.iso files.lba erasure.log > files.csv
```

本地编译的加速库可选，省略编译步骤和两处 `--accelerator ./axpy.so` 即用 NumPy。差分尾部只与本次同一基底配合使用。成品可独立读取。审计脚本在当前目录短暂写出恢复的 ISO，原版仅供事后比对。文件级审计用于本次原版的单段文件清单。

格式按 64 KiB 分块，447 组交错，第 g 组第 c 列对应灰区逻辑偏移 `(c × 447 + g) × 65536`。前 100 列为原版数据和末尾补零，后 5 列为 GF(256) 上的 Cauchy 校验。每块保存 SHA-256。盘尾还有一份 DISGRAY1 索引、两份校验表和两份带版本的定位记录。新增字节仅使用未分配的灰色槽，定位与元数据区要求连续对齐的 16 扇区窗口。恢复时无需原版、差分或外部索引。
