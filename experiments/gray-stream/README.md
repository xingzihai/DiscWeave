# 按需启动的只读实验

正式导出入口位于工作台的「按需启动 · 8 字节混排」选项。命令行格式值为 `stream-boot`，使用工作台已验证的 Ubuntu Server 26.04.1 amd64 原版。导出器从原版的完整 SHA-256 校验过程同时生成每块 256 KiB 的 SHA-256 表。Linux x64 构建时需要 C 编译器、Linux UAPI 头文件、zlib 和 OpenSSL 3 的开发包。

## 自动修复

新版顶栏选择「按需启动 + 自动修复」，CLI 格式为 `guard-boot`。软件在导出时逐列计算 100+5 交错校验组，直接写入未使用的 8 字节槽。灰区不足会在预览时提示。仍能使用独立的 [DISFEC01 离线工具](../disc-repair/README.md) 恢复。

读取器只在主索引或分块校验失败时访问盘尾。两份定位记录的最后一个 2048 字节扇区带有 DISLIVE1 二进制目录。前 8 字节为标识，接着是目录其余部分的 SHA-256。偏移 40 开始保存小端 32 位的扇区总数与索引长度、两个 32 字节摘要、按顺序排列的 16 位窗口号。每个窗口为 16 个扇区，零点在盘尾之前 32 MiB。窗口依次存放备用索引、第一份块摘要表和第二份块摘要表。

遇到 I/O 错误时二分定位到驱动器实际报告失败的扇区。先按 2 KiB 子区间解码，有未定位的内容变化时再按整块判失。读取损坏组的其他 104 列，按需解出目标列，先校验 64 KiB 块再用 initrd 的原始分块表独立校验。超过恢复能力时 FUSE 返回 EIO。已验证的修复结果另缓存最近 32 个分块，约 8 MiB。每个损坏组可能触发上百次寻道。实际开销受光驱重试和内核合并读错影响。

纠错从 initramfs 中的阅读器启动后才生效。外层引导、内核和 initrd 本身不在恢复范围内。按需方式只修复实际请求的数据，恢复结果不会写回介质。固件重试或启动脚本等待超时仍可能阻止启动。旧版 DISFEC01 只有离线目录，旧版按需导出也不会自动获得校验块。

Linux x64 下可用下列命令复测。仅测试程序链接模拟故障的辅助文件，正式阅读器不含注入接口。参数 guard 是未损坏的新版成品，original 为原版，exp 是本目录。

```bash
python3 "$exp/make-table.py" "$original" dis-chunks
python3 "$exp/test-live.py" "$guard" "$original" dis-chunks
```

## 读取流程

1. 保留传统 BIOS 和 EFI 引导。GRUB 加载原版内核和带扩展的 initrd。
2. 启动脚本通过 FUSE 在 `/run/dis-lazy/ubuntu.iso` 提供唯一的只读文件。从第一台光驱 `/dev/sr0` 取数，使用只读 loop 交给 casper。安装器不会看到额外的 NBD 设备。旧原型的 NBD 能进安装器，但在 26.04.1 的目标盘扫描阶段触发了磁盘依赖错误。初始内存盘需支持 /dev/fuse 和 loop。
3. 解析 LBA 816 上的 DISGRAY1 索引，验证完整性。按扇区记录此前所有可用 8 字节槽位的累计数。用二分查找把逻辑偏移转换成物理扇区，跨过没有数据的长区段。
4. 将逻辑块完整还原并比对摘要后才交给调用方。只缓存最近映射到 128 个缓存槽的块，合计最多 32 MiB。块校验用于发现读取错误，不能认证来源不明的光盘。安装时必须保持光盘在光驱内。

## 与实盘独立的复现实验

常规导出只需使用工作台。以下命令从临时目录运行，`exp` 为本目录的绝对路径，`original` 为 Ubuntu 官方原版 ISO，`master` 为本轮已验证的 RAM-Full.iso。不要在光驱设备上运行这些脚本。示例需要 7-Zip、Python 3.11+、cpio 及上述编译环境。

```bash
7z e "$original" casper/initrd casper/vmlinuz
python3 "$exp/make-table.py" "$original" dis-chunks
bash "$exp/build-lab.sh"
python3 "$exp/check-ranges.py" ./gray-stream ./dis-chunks "$master" "$original"
```

普通构建的 `gray-stream` 只从标准输入接收十进制的「偏移 长度」字节范围，按行拼接到标准输出，不包含内核设备功能。附带检查涵盖跨块、文件尾、错位、损坏索引和损坏载荷。

`python3 "$exp/make-overlay.py" "$master"` 另需 QEMU 工具，可重建早期引导试验用的 QCOW2 差分镜像。它依赖指定的基底文件和固定布局，仅供虚拟机测试，不能直接刻盘。工作台导出的独立 ISO 自动安排新的引导区，不依赖这个差分文件。用 `tests/verify_ram_boot.py` 可检查独立 ISO 的启动目录、初始内存盘与分块校验表。

本轮 FUSE 版本在 2 GiB BIOS 虚拟机完成离线安装并脱离光盘启动。实体 DVD 的随机请求和介质检查仍可能显著增加启动时间。UEFI 仅测到安装器和介质自检。

## 回放

实验版在编译 initramfs 阅读器时追加 `-DDIS_TRACE`，将读取请求逐行记入临时文件 `/run/dis-requests`。普通产品构建不记录。每行两个十进制数，分别为逻辑偏移、长度，单位均为字节。

```bash
./gray-stream "$master" dis-chunks <requests.txt >/dev/null 2>native.log
python3 "$exp/replay.py" "$master" requests.txt --baseline native.log >ranges.csv
```

回放需要 NumPy 和随项目提供的 restore.py。可选 `--cut N` 同时对前 N 条请求单独统计。跨区跳转为相邻读取首尾间距至少 512 个扇区。预读策略在连续访问下一块时再多取一块。默认配置的总读取字节和缓存未命中数与 C 阅读器交叉校验。数据仅覆盖映射读取，未计外层引导、驱动与光驱缓存。
