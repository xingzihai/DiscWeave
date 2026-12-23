# DiscWeave · 光织

**把文件织进图案，让 Linux 从画中启动。**

[下载 Windows / Linux x64 预览版](https://github.com/xingzihai/DiscWeave/releases) · [English](README.en.md) · [工作台手册](linux-gui/README.md) · [盘片标定](#换一款光盘) · [参与开发](CONTRIBUTING.md)

DiscWeave 在可刻录 DVD 的数据面上绘图。下方三张照片拍的是《月下双鹤》。换个角度，山峰、鹤翼和月亮就会从反光中显现。彩虹来自光盘本身，软件控制的是明暗。

| 月与山 | 双鹤 | 鹤翼细节 |
|:---:|:---:|:---:|
| ![月与山峰](docs/discweave/cranes-1.jpg) | ![双鹤在光盘上的反光](docs/discweave/cranes-2.jpg) | ![鹤翼局部](docs/discweave/cranes-3.jpg) |

普通刻录机会沿螺旋轨道连续写入。DiscWeave 先按盘片标定参数计算位置，再把图案量化成黑、灰、白三种目标色阶。真实数据在盘面上通常呈灰色。纠错归档和融合启动模式把文件拆成 8 字节的小段，分散放进这些灰点。整个排布过程在本地完成，无需联网或 AI。

![DiscWeave 工作台精确排布实测](docs/discweave/studio.png)

## 五分钟体验

### Windows x64

下载 [Windows ZIP 和 SHA256SUMS](https://github.com/xingzihai/DiscWeave/releases)。在 PowerShell 中用 `Get-FileHash .\DiscWeave-v0.2.0-windows-x64.zip` 核对 SHA-256。完整解压后打开 `DiscWeave.exe`，保留所有子目录。预览版未签名，已附 .NET 和归档还原所需的 Python。若提示缺少 WebView2，请安装 [微软运行时](https://developer.microsoft.com/microsoft-edge/webview2/)。

工作台会加载《月下双鹤》。选择「纠错归档」，添加 `examples\letters` 文件夹，选好盘片或导入 DIS 标定，再按下方步骤预览。导出完整 DVD 请使用 NTFS 或 exFAT，FAT32 的单文件限制会导致写入失败。跨发行版的「Linux 融合启动」需要 Linux 版，Windows 可用「保留启动 ISO」和实验性 Ubuntu 模式。

### Linux x64

从 [Releases](https://github.com/xingzihai/DiscWeave/releases) 下载 Linux 包和同目录的 SHA256SUMS。桌面环境需 Python 3.10+、PyGObject、Pillow、GTK 3 和 WebKitGTK 4.1。以 Ubuntu 24.04 或 Linux Mint 22 为例，在下载目录执行以下命令。

```bash
sha256sum --ignore-missing -c SHA256SUMS
tar -xzf DiscWeave-v0.2.0-linux-x64.tar.gz
cd DiscWeave
sudo apt install python3-gi python3-pil gir1.2-gtk-3.0 gir1.2-webkit2-4.1
./linux-gui/run.sh --format guard-archive --fit-ink --input examples/letters
```

1. 点击「精确排布」，切换「成品模拟」和「文件落点」。打开「容量不足时自动增加灰点」会在需要时牺牲部分反差。
2. 先选对盘片再导出。即使只有两封示例信，12 cm DVD 镜像也约占 4.7 GB。程序只写文件，不操作刻录机。
3. 点击「从归档 ISO 或索引还原文件」试读导出的镜像。核对结果后，再用外部软件按镜像方式刻录。重要文件请另存备份。

## 选择格式

| 想做什么 | 推荐模式 | 取舍 |
| --- | --- | --- |
| 插盘直接浏览照片或文档 | ISO 9660 + Joliet 或 UDF 2.01 | 按文件或扇区排布，可能覆盖笔画 |
| 让画面铺满盘面并保护文件 | 纠错归档 | 需要先还原，带双份索引与每组 5 个校验块 |
| 从整幅图案中启动 Linux | Linux 融合启动 | 按需读取并自动修复内层 ISO，外层 GRUB 和内核仍需连续空间 |
| 保留其他系统的光盘启动菜单 | 保留启动 ISO | 保留原始镜像字节，余下外圈绘图，需验证启动兼容性 |

[三个可复现的示例](examples/README.md) · [引导适配器](experiments/live-boot/README.md) · [测试记录与限制](docs/discweave/validation.md)

## 换一款光盘

工作台包含 23 项上游 DVD 预设，另保留一项实刻时使用的铼德 RITEKF1 参数。选择右侧「导入 DIS 标定」，可在本次会话中载入以下文件。

- DIS 的 `disc-presets.json`。只读取启用的 DVD 条目。使用总扇区数计算轨道，用可写扇区数限制输出。旧预设缺少可写容量时沿用 DIS 的保守回退规则。
- DIS 的 `*.calibration.json`。优先采用已确认的候选参数。没有确认记录时只读取标定靶的初始参数，界面会标为「初始参数」。照片和观测点不会在导入时自动拟合。

请核对 MID、盘芯圈码和批次。若没有匹配项，请按 [DIS 标定教程](docs/CALIBRATION_TUTORIAL.md) 获取参数。融合模式目前限单层 DVD，未支持 CD、蓝光和双层盘。预览不模拟实际染料和照明。

## 项目来源

DiscWeave 是基于 [Disc Image Studio](https://github.com/JiaFeiMiao-K-Cat/DiscImageStudio/tree/c6a25b2bd48961e87b033fb41349c4a7cb99fe32) 的独立衍生项目。感谢上游贡献者提供的光盘编码、轨道几何、标定和实测预设。继承的 Windows 工程与[原版文档](UPSTREAM.md)保留原名。本项目的新增工作台在 Windows / Linux x64 上发布。

[GPL-3.0-or-later](LICENSE) · [修改记录](CHANGELOG.md) · [许可说明](LICENSE-NOTICE.md) · [第三方组件](THIRD-PARTY-NOTICES.txt) · [安全反馈](SECURITY.md)
