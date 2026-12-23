# 从同一张图生成三种 DVD

从项目根目录运行。默认图案为[月下双鹤](moon-cranes.png)，[创作记录](prompt.md)保留了原画生成步骤。以下命令仅打开工作台，导出前可反复预览。

### 直接浏览文件

```bash
./linux-gui/run.sh --format udf --image examples/moon-cranes.png --input examples/letters
```

### 带纠错的归档

[示例预设](dis-presets.json)选自 DIS 内置库，标定贡献者为 bczhc。对应铼德 RITEKF1、圈码 DR5F6O-PW104。只试预览时可以直接使用。

```bash
./linux-gui/run.sh --format guard-archive --preset-file examples/dis-presets.json --fit-ink --input examples/letters
```

将成品保存为项目外的 `../cranes.iso` 后，可以离线还原并比较文件。输出目录需尚不存在。

```bash
python3 src/DiscImageStudio.Dvd/restore.py ../recovered --image ../cranes.iso
diff -r examples/letters ../recovered/letters
```

### Linux 按需启动

准备可信的 Debian Live Standard amd64 ISO。另需 GRUB、xorriso 与 genisoimage。软件包不含发行版镜像。

```bash
sudo apt install grub-common grub-pc-bin grub-efi-amd64-bin xorriso genisoimage
./linux-gui/run.sh --format linux-live --fit-ink --boot-iso /path/to/debian-live-amd64-standard.iso
```

导出后请先在虚拟机里以 DVD 方式启动。查看[技术说明](../experiments/live-boot/README.md)了解其他适配器。
