# DiscWeave · DVD 三色混排

这是基于 Disc Image Studio 源码 c6a25b2 的 Linux 衍生项目。上游 Windows 界面保持原样。参见[标定导入](../README.md#换一款光盘)和[测试范围](../docs/discweave/validation.md)。

## 使用

在项目根目录执行 `./linux-gui/run.sh`。默认示例为 [月下双鹤](../examples/moon-cranes.png)，[生成提示词](../examples/prompt.md) 随附。

1. 用「更换图片」选择 PNG、JPEG 或系统解码器支持的其他图片。可以拖动盘面、滚轮缩放、切换铺满或完整适配。透明区域按与中灰合成后的亮度处理。
2. 选择与盘片相符的几何参数。第一项为本次铼德 DVD-R 实验采用的参数。其他预设源自本机 Disc Image Studio 盘片列表，未经本机逐一实刻验证。不同批次的螺旋轨距可能不同。
3. 选择「黑白灰」「白灰」或「黑灰」。调整阈值，观察实时画面和面积百分比。希望隐藏大文件时，可扩大连续的中灰区域。总灰区足够时，最长连续灰区仍可能放不下大文件。
4. 从顶栏选择镜像格式。数据盘可混选文件和文件夹，保留文件夹本身和子目录。启动盘单独选择原版 ISO。点击「精确排布」，在「成品模拟」与「文件落点」之间切换。青色表示真实文件占用，细至一条轨道的落点会放大显示。覆盖比例是被文件替换的黑白采样点数除以原有黑白采样点数。
5. 「导出 ISO」生成一张单层 DVD 的镜像，同时生成 `.iso.json`、`.iso.preview.png`、`.iso.map.png`。输出名不得与现有文件重复，输出目录应位于所选文件夹之外。中途可以取消。软件本身不会写光驱。

### 选择生成方式

- 直接从文件管理器打开照片或文档，选 ISO 9660 或 UDF。
- 愿意先还原到硬盘，希望画面尽量铺满并能修复部分坏块，选「纠错归档」。添加的 ISO 在这里是普通文件。
- 需要在读取系统时纠错，选「Linux 融合启动 · 自动修复」。工作台会识别下文列出的启动环境。希望保留原版引导菜单或无法识别时，选「保留启动 ISO」。

```bash
./linux-gui/run.sh --format guard-archive --image /path/art.png --input /path/photos --input /path/file.zip
./linux-gui/run.sh --format keep-boot --image /path/art.jpg --boot-iso /path/system.iso
```

### 十二种镜像格式

| 顶栏选择 | 读取与启动 | 排布原则 |
|---|---|---|
| ISO 9660 + Joliet | 普通数据盘，默认 | 优先连续存储，可选每文件最多 32 段。 |
| 纠错归档 · 任意文件 | 用工作台或盘内脚本还原文件 | 按 8 字节混排，带两份索引和跨区纠删码。可选择增加灰点。 |
| Linux 融合启动 · 自动修复 | 实验性 x86-64 光盘，支持 Alpine Standard LTS、Debian Live 和 Ubuntu casper 的特定布局 | 使用 GRUB、原内核和额外的 initramfs。原始 ISO 与纠删码按 8 字节混排。 |
| 保留启动 ISO · 外圈绘图 | 有有效 El Torito 启动目录的 ISO 9660 光盘 | 原始字节完整保留在盘头，仅使用剩余外圈绘图。 |
| UDF 2.01 高密度散排 | 实验性数据盘，不继承 ISO 文件的启动能力 | 以 2,048 字节扇区为单位，先选笔画采样点最少的扇区。同分时优先较长区段。均匀分布模式还按各带灰区容量分配。 |
| 启动 ISO 重排 | 仅 Ubuntu Server 26.04.1 LTS amd64 官方原版 | 直接导入一个启动镜像，保留卷标、BIOS 和 EFI 程序，按整文件重排，同步四棵目录树、El Torito、保护性 MBR 和主备 GPT。普通文件列表不参与此模式。 |
| 启动 ISO + UDF 散排 | 实验性可启动 DVD，同一份 Ubuntu 原版 | ISO 9660 和 Joliet 提供引导文件，UDF 提供全部 833 个原始文件。将 186 个软件包散排在灰区，其他非空文件连续存放。 |
| 原尺寸归档 · 8 字节混排 | 顺序还原到硬盘后使用，不可直接启动 | 将多个文件按顺序写进灰色的 8 字节空隙。容量不足时报告差额，不缩小图案。 |
| 按需启动 · 8 字节混排 | 实验性启动 DVD，同一份 Ubuntu 原版 | 将灰区映射成只读设备，每次按需提取和校验 256 KiB。使用第一台光驱。 |
| 按需启动 + 自动修复 | 实验性启动 DVD，同一份 Ubuntu 原版 | 按需读取并在读错时用 100+5 纠删码恢复内层 ISO。容量按实际编码后的灰区和盘尾窗口核算。 |
| 内存启动 · 8 字节混排 | 实验性启动 DVD，同一份 Ubuntu 原版 | 从图案灰区恢复完整 ISO 到内存，自动挂载。 |
| 原尺寸启动 · UDF 散排 | 实验性启动 DVD，同一份 Ubuntu 原版 | 在混合模式基础上把最大的基础 SquashFS 也交给 UDF 散排。保持画布尺寸，允许损失少量笔画。 |

### Linux 融合启动

1. 额外依赖为 `grub-mkrescue`、`/usr/lib/grub` 下的 i386-pc 和 x86_64-efi 模块、`xorriso` 以及 `isoinfo`。Debian 系发行版可使用 grub-common、grub-pc-bin、grub-efi-amd64-bin、xorriso 和 genisoimage。Linux x64 包已附带静态读取器。
2. 选择原版 ISO 和图片，勾选「精确排布时放大至外缘」，查看成品模拟下方的适配器、纠错组数、笔画转灰和保留区覆盖。自动增加灰点会降低反差，可以关闭。原版 ISO、补齐、校验、双索引及引导卷都要占用空间。引导卷位于内缘，图片在此处有笔画时会被覆盖。
3. 导出后请以虚拟光驱方式试启动。使用第一台光驱 `/dev/sr0`，启动和安装期间保留光盘。外层使用新 GRUB 菜单，原版菜单、特殊内核参数、Secure Boot、USB 启动均不保证可用。工作台的归档还原按钮可从导出的完整 ISO 取回原版。
4. 本次 x86-64 虚拟机实测了 Alpine Standard 3.22.8 的 lts、Debian Live 13.8.0 Standard 和 Ubuntu Server 26.04.1。前两项到登录提示，Ubuntu 到安装器。不同版本即使目录匹配也可能缺少 FUSE、loop、光驱驱动或合适的启动钩子。没有测试实际安装到硬盘。

```bash
./linux-gui/run.sh --format linux-live --boot-iso /path/linux.iso --image /path/art.png --fit-ink
```

使用 JSON 时，设定 `"format":"linux-live"`、`"bootIso":"/path/linux.iso"`、`"inputs":[]`，可选 `"fitInk":true` 与 `"autoGray":true`。执行 `python3 -I experiments/live-boot/live.py request.json`，脚本自动构造前缀并调用排布引擎。详见[适配器和限制](../experiments/live-boot/README.md)。

### 保留其他系统的启动布局

`keep-boot` 要求输入为 2,048 字节对齐的光盘 ISO，容量小于选定盘片。程序检查引导目录及入口，导出时校验成品前段与原版的 SHA-256。原版不带的启动方式不会新增。图案沿半径映射到剩余圆环，原版越大，图案越窄，圆形元素可能变形。请查看「成品模拟」再决定是否导出。

该模式保留原版引导程序和所有原始数据，不给系统增加纠错功能。入口存在不保证特定机器能完成启动或安装。某些系统会核对整盘长度或盘尾布局。建议用目标固件和虚拟光驱实测，不建议把扩展后的镜像当成 USB 镜像。

### 纠错归档与容量

`guard-archive` 支持普通文件和文件夹。工作台默认勾选「容量不足时自动增加灰点」。原灰区充足时不改变笔画。空间紧张时会分散地将部分黑白点改为灰点，降低对比度。关闭选项后容量不足会停止。精确排布会报告笔画转灰比例以及盘头保留区覆盖点数。两者都应结合预览判断。

编码器按总字节数选择 2 到 64 KiB 的块长，每组最多 100 个数据块，另有 5 个校验块。大归档校验开销约 5%，还要预留补齐和索引空间。每个块有 SHA-256 校验，按列交错写入。每组最多可缺失 5 块，损坏的校验块也计入。在同组出现更多损坏且无法恢复所需数据时，程序报错并取消输出。每个文件还原后会再校验一次。修复结果保存在硬盘上，光盘内容不变。

格式 `DISGRAY2` 在盘头存放 `INDEX.BIN` 和 `BACKUP.BIN`，两份索引都含灰点位置、文件清单、分组参数和块校验值。按下文的归档还原步骤打开镜像或挂载目录，主索引损坏时自动尝试备份。复制分卷时也请保留两份索引。盘头同时损伤两份索引仍可能无法恢复。旧的普通归档可继续读取，不会因此获得纠错能力。

### 按笔画贴边和三种混排启动方式

六种 8 字节模式都有「精确排布时放大至外缘」选项。实时画布保留手动位置和缩放，精确排布和导出时再测量量化后的黑白像素，按最远像素角点等比放大。灰色画布边缘不参与测量。预览会显示最终倍率和最外笔画距可刻边缘的距离。原图已贴边或延伸到圆外时不会再放大。图案等比放大时，盘心附近的灰区也可能变宽。填不下数据时请减小黑白区域，或取消贴边。

内存启动只接受下文列出的 Ubuntu 原版。引导卷保留 BIOS 和 EFI，内核、GRUB 和扩展后的 initrd 放入能容纳它们的连续灰区。空间不足或保留区挡住笔画会终止导出。启动时从光驱顺序提取原版 ISO 到 tmpfs，校验完整 SHA-256 后交给 casper 只读挂载。整个 ISO 占约 2.73 GiB 内存，建议至少配备 5 GiB，安装时请额外预留内存。光驱读完约 4 GB 数据才能进入系统。挂载外层 ISO 只能看到启动文件，电脑端可用新版还原工具直接打开整盘镜像。

按需启动为低内存电脑保留同样的画面。它通过 FUSE 把灰区数据映射成只读 ISO 文件，再由 loop 挂载，无需网络。原版 ISO 按 256 KiB 分块计算 SHA-256，读取时先校验、再交给安装器。缓存为 32 MiB，另有约 79 MiB 的位置索引和扇区计数表。整张原版 ISO 无需常驻内存。同一读取实现的测试镜像已在 2 GiB BIOS 虚拟机中完成离线安装，移除虚拟 DVD 后从目标盘启动到了登录提示。此结果仅覆盖本次测试配置。

「按需启动 + 自动修复」会在 32 MiB 普通缓存之外保留最多 8 MiB 已修复分块。每次解码只需要一组 105 个 64 KiB 块，约 6.6 MiB 另加分块校验表。读取出错时可能有约百次跨区读取，对实盘耗时影响较大。工作台导出直接编码，无需 Python 科学计算库。精确排布会核算补齐、校验块、两份定位记录、备用索引和两份校验表的空间。只有实际读到的损坏部分才会尝试修复。纠错结果保存在内存，光盘保持只读。

同组同一位置最多可恢复 5 个缺失列，含校验列。损坏过多时会返回 I/O 错误。外层引导和内核、initrd、固件读取阶段不受纠删码保护。盘尾元数据也可能同时丢失。离线救援请使用[独立工具](../experiments/disc-repair/README.md)。已有普通按需盘不含校验块，无法通过更新桌面软件获得自动修复。

按需启动时请把盘放在第一台光驱 /dev/sr0，启动及安装期间持续保留光盘。若初始内存盘缺少 FUSE 或 loop 支持，启动脚本会停止。Ubuntu 的介质自检仍可能读遍安装文件，随机读取也会增加寻道。实体光驱的速度和兼容性尚待实测。三种混排启动方式都修改了 initrd，未测试 Secure Boot。

```bash
./linux-gui/run.sh --format stream-boot --boot-iso /path/original.iso --fit-ink
./linux-gui/run.sh --format guard-boot --boot-iso /path/original.iso --fit-ink
./linux-gui/run.sh --format ram-boot --boot-iso /path/original.iso --fit-ink
python3 tests/verify_ram_boot.py /path/original.iso /path/new.iso
```

### 原尺寸归档与还原

在顶栏选择「原尺寸归档 · 8 字节混排」，载入图片并添加普通文件和目录。精确排布会给出全部可用灰色字节以及混合扇区承载的实际数据量。盘头的目录、脚本和索引仍占空间，报告的 reservedSamples 表示落在这块保留区的黑白采样数。100% 代表保留当前设计的尺寸。预览里的灰色为模拟值，真实文件不一定具有完全均匀的灰度。

归档光盘通过 ISO 9660 / Joliet 暴露 README.TXT、RESTORE.PY、INDEX.BIN 和按顺序编号的 SLOTxx.BIN。每个分卷至多 1 GiB。还原所需的元数据在盘内，外部 JSON 可丢弃。单个分卷不代表一个原始文件。优先使用已安装的软件还原，不要运行来源不明的光盘脚本。

1. 在归档模式点击「从归档 ISO 或索引还原文件」。
2. 选择归档 ISO，或者从挂载的盘和已复制的目录中选择 INDEX.BIN。复制时保留所有分卷。
3. 选择硬盘上的父目录。程序在新的子目录中还原并核对每个文件的 SHA-256。已有目录不会被覆盖。

不用 GUI 时，Python 3.10 或更新版本的标准库即可读取。目的目录必须尚不存在。盘内脚本与下列脚本相同。

```bash
python3 src/DiscImageStudio.Dvd/restore.py /path/new-folder --image /path/archive.iso
python3 src/DiscImageStudio.Dvd/restore.py /path/new-folder --folder /path/mounted-disc
```

本格式保留文件名、目录层级、空目录和文件内容，不备份系统权限、时间戳与符号链接。输入沿用 UDF 源扫描的名称和路径限制，还禁止反斜杠和冒号。跨平台还原需使用支持原有文件名的文件系统。索引和数据摘要用于发现损坏，未提供纠错、身份认证或加密。重要数据仍需独立备份。

**32 段的由来**　这是 ISO 模式为兼容性做的保守选择。[Linux 的 ISO 9660 读取实现](https://github.com/torvalds/linux/blob/master/fs/isofs/inode.c#L1017-L1023) 会在分段计数超过 100 时中止。32 不代表所有设备的承诺。UDF 使用 [ECMA-167 第四部分的分配描述符续链](https://ecma-international.org/wp-content/uploads/ECMA-167_3rd_edition_june_1997.pdf#page=85)，可以跨多个块描述文件的位置。每个文件入口有 234 个短描述符槽位，延长时需用一个槽连接下一块。程序为最坏情况预留目录空间，按实际使用量写入续链。

**读取限制**　长链会显著增加寻道和读取开销。7-Zip 23.01 可列出测试盘文件，但在提取长链文件时报不支持。优先用系统 UDF 驱动或 libudfread，在目标机器验证。请保留原件。Linux 虚拟机挂载通过不等于真实光驱具有相同的读速。

**启动限制**　导入时对源文件进行 SHA-256 校验，目前只支持 `cc8a95cde20f6ced61a322420de00f10cc3c90ced545daa46cb9c1a117f1d927`。未知镜像将被拒绝。启动模式均预留目录、引导区及 EFI 分区。普通重排沿用 ISO 文件系统，混合模式另外生成 UDF 文件树。原尺寸启动模式还会将基础 SquashFS 移出 ISO 视图。当前验证范围是虚拟 DVD 通过 BIOS 和 UEFI 到达安装器，未验证 Secure Boot、USB 启动或完整安装。换图后导出的新镜像仍需独立测试。

### 混合启动盘如何工作

选择「启动 ISO + UDF 散排（实验）」并导入匹配的官方原版 ISO，点击「精确排布」。本模式使用等比缩放，自动搜索没有笔画遮挡的较大尺寸。均匀分布选项只对软件包的数据区段生效。软件不会修改传入的原版镜像。

- 固定 BIOS 及引导目录，把内核、初始内存盘、SquashFS 和其余非 pool 文件排成一个连续区间，减少启动期间的寻道。这是经测试的保守集合，未尝试逐项移除引导依赖。
- 软件包只在 UDF 文件树中可见。仅按 ISO 9660 读取的工具将看到 647 个文件（原尺寸启动模式为 646 个），无法用于提取完整安装介质。UDF 文件树复用连续区的原始内容，同时保留 4 个空文件和 3 个符号链接。
- 原版启动脚本会先识别 ISO。混合模式利用 initrd 末扇区未用空间，向引导视图追加 743 字节的对齐填充和 cpio 内容。它保留两条预挂载钩子，加载 UDF 模块并用 blkid 识别光盘。UDF 视图的 initrd 仍为原始长度，内容与原版一致。混合模式移除偏移 16 的冗余 ISO 目录，保留光盘启动所用的主目录及 Joliet，重新计算 EFI 位置和 GPT。该镜像仅用于 DVD。
- 封盘前请先核验镜像。以下命令需要 xorriso、Python 3.11+ 和 libudfread，检查引导结构、追加内容、ISO 文件和 UDF 全部文件的摘要。真实光驱读取高碎片软件包可能较慢。

```bash
./linux-gui/run.sh --format hybrid --boot-iso /path/original.iso
python3 tests/verify_hybrid.py /path/original.iso /path/hybrid.iso
python3 tests/verify_hybrid.py /path/original.iso /path/full.iso --full-size
DIS_UBUNTU_ISO=/path/original.iso python3 tests/test_dvd_blend.py -v
```

### 三种排布方式

全部排布都在本机用确定性算法完成，无需网络、模型、API 密钥或事先准备的文件清单。

| 选择 | 适合的需求 | 做法 |
|---|---|---|
| 自动优化，默认 | 想尽量保住笔画 | 首先按当前构图试排。只有发生遮挡才试算其他尺寸，通常至多 7 次。比较实际覆盖和画面缩小代价，优先在有收益的候选中保留清晰的大图。盘心附近会略调半径，避免把缩小后的物体截入内孔。 |
| 原图优先 | 希望严格保留自己选定的尺寸 | 固定尺寸并优先寻找能装下完整文件的最小纯灰空隙。文件过大时会占用笔画，精确预览会显示影响。 |
| 均匀分布 | 希望把文件分散到更多半径 | 固定尺寸，先保留可行布局，再依据各区域可用灰区容量分配文件。会留下空间保证尚未处理的文件有地方放。 |

**允许分段存储（实验）**仅用于 ISO 9660 数据盘，默认为关。启用时另算一个把同一文件分成若干连续区段的方案，在相同尺寸下和整文件方案比较。最多每 32 个扇区预留一条记录，向上取整，每个文件最多 32 段，邻接区段会合并。较多目录记录也需要空间。支持 [ECMA-119 多区段记录](https://ecma-international.org/wp-content/uploads/ECMA-119_5th_edition_december_2024.pdf) 的读取器将各段合并为同名文件。已用 7-Zip 和 xorriso 做提取测试，无法保证所有驱动器、文件系统和引导程序都能正确读取。重要数据保留独立备份。

「灰区剩余填充」按完整扇区统计。一个扇区只要有一组黑白绘图字节，其他灰色部分就不计入这里。已导出的镜像中这些空隙有实际内容，封盘后不能追加使用。模拟中的「文件遮挡笔画」计算的是选定构图下被文件替换的采样点，不把缩放导致的面积变化计为遮挡。

### 范围

- 文件内容按原字节保存，ISO 数据盘单文件上限为 4 GiB 减 1 字节，UDF 允许更大的单个文件，整盘还需容纳目录、数据和扇区补齐。整张铼德镜像约占 4.71 GB 硬盘空间，无论文件多少。
- Joliet 文件名最多 58 个 UCS-2 字符，目录名最多 60 个。UDF 支持 CS0 可表示的文件名，最多 254 个单字节或 127 个双字节字符。重名、符号链接、特殊文件及无法无损表示的名称会被拒绝。GUI 卷标使用 1 到 16 位大写字母、数字或下划线。
- 文件灰是统计效果。软件不更改文件内容以制造指定灰阶。投影图用 0、128、255 表示三个目标色阶，不模拟染料、照明和观察角度。请勿将预览当作实测亮度。
- 默认每个文件保持连续，先放较大的文件，优先用最合适的纯灰空隙。空间不足时搜索覆盖笔画最少的连续区间。遇到大量不同文件尺寸时会批量安排，碎片过多时可回退为连续排布。无法保证任意输入零损失，也不保证全局最优。

## 本地构建与验证

便携包使用 Linux x86-64 的 .NET 10.0.16 运行时，包含运行时许可和第三方声明。桌面依赖系统的 `/usr/bin/python3`、`python3-gi`、`python3-pil`、`gir1.2-gtk-3.0`、`gir1.2-webkit2-4.1`，截图自测另需 `python3-gi-cairo`。

在 Linux x64 上构建还需要 C 编译器、zlib 和 OpenSSL 3 开发头文件。预编译包已内置还原器。

在只有源代码的目录安装 .NET 10 SDK 后，从项目根目录运行以下命令。已有本机依赖缓存时可给 build 添加 `--no-restore`。

```bash
./linux-gui/build-local.sh
python3 tests/test_dvd_blend.py -v
dotnet run --project tests/BlendAllocatorTests -c Release
dotnet run --project tests/MixedExtentTests -c Release
dotnet run --project tests/UdfMixedTests -c Release -- --stress
# 已导出启动盘并安装 xorriso 时，可独立比对
python3 tests/verify_boot_iso.py /path/original.iso /path/reflow.iso
./linux-gui/run.sh --input examples --smoke-test /tmp/disc-blend-check.png
```

启动器和测试优先使用 `bin/disc-image-studio`。便携版修改源码后，可执行 `./linux-gui/build-local.sh` 将新编译的程序集更新到便携版。测试以缩小的临时卷检查混排、目录和防覆盖。截图测试需要图形会话和不存在的新输出路径。

## 命令行

执行 `bin/disc-image-studio dvd-blend --request /绝对路径/request.json`。也可用 `dotnet src/DiscImageStudio.Cli/bin/Release/net10.0/disc-image-studio.dll` 调用同名命令。下面是使用标准 DVD 几何的示例。建议直接从 [presets.json](presets.json) 选取与介质匹配的一整项。

```json
{
  "image": "/path/artwork.png",
  "inputs": ["/path/documents", "/path/music.flac"],
  "label": "ART_DVD",
  "geometry": {
    "name": "DVD-5", "inner": 24, "outer": 58, "sectors": 2295104,
    "bitNm": 133.3, "linear": 0, "quadratic": 0, "cubic": 0
  },
  "low": 80, "high": 180, "strategy": "auto", "multiExtent": false,
  "preview": "/path/proof.png", "map": "/path/files.png",
  "report": "/path/layout.json", "output": ""
}
```

参数 `format` 默认为 `iso`。纠错归档用 `guard-archive` 和 `inputs`，JSON 需要显式设置 `"autoGray":true` 才会自动调灰。保留原版启动用 `keep-boot`，设置 `bootIso` 并清空 `inputs`。内存启动使用 `ram-boot`，按需启动使用 `stream-boot`，带在线纠错的按需启动使用 `guard-boot`，启动源参数与 `boot` 相同。六种 8 字节模式可加 `"fitInk":true` 启用贴边。用 `archive` 选择原尺寸归档，用 `hybrid-full` 选择原尺寸启动盘。后者的输入同 hybrid。两种原尺寸方案均跳过自动缩小。UDF 盘用 `"format":"udf"`，无需打开 multiExtent。启动盘用 `"format":"boot","inputs":[],"bootIso":"/path/ubuntu-26.04.1-live-server-amd64.iso"`，multiExtent 必须为 false。混合启动盘改用 `"format":"hybrid"`，其余输入相同。桌面端也可通过 `./linux-gui/run.sh --format udf --input /path/data` 或 `./linux-gui/run.sh --boot-iso /path/original.iso` 直接载入。

空 output 仅预览。指定新的 ISO 路径时，report 和 output 加 `.json` 会各保存一份排布报告。输入不变时，预览与导出使用相同的排布规则。直接 CLI 导入按中心裁切，low 设为 0 表示禁用黑色，high 设为 255 表示禁用白色。

参数 strategy 支持 auto、spread、original，旧请求省略时保持原图。报告 candidates 记录每次尺寸的笔画数、覆盖数及比例。可选 includeGrayRuns 为 true 时，JSON 的 grayRuns 列出分配前每段纯灰区的起始扇区和长度。multiExtent 开启时，按每个文件的 extents 顺序读取各段，最终截到原始文件字节数。手工 scale 缩放与 auto 不同时启用。

预留母版区间时，first 指首个可用 LBA，end 指结束位置且不包含该扇区。仅在专用合成流程中使用这两个选项，区间之外不会写入普通绘图纹理。fitAnnulus 将 innerFraction 到 outerFraction 的图像半径映射到这段轨道。可用 upperScale 和 upperShift 等比例放置上方主体，splitY 为源图上下区域分界，坐标相对图心，单位为半边长，向下为正。分界处应留出空白。

每 8 个有效载荷字节为一组，每扇区 256 组，按实际 SYNC 和纠错码间隔计算位置。螺旋轨道在每扇区中点求值，用局部圆弧近似组中心。黑白复用 DIS 的 WriteSafe Light 模板，未占用灰区用绝对位置索引的 SplitMix64 填充。ISO 目录和原始文件随后按各自 LBA 写入，不对用户文件应用绘图模板。
