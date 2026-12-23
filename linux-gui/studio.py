#!/usr/bin/python3
"""Local Linux front end for Disc Image Studio's dvd-blend command."""
import argparse
import base64
import io
import json
import os
from pathlib import Path
import signal
import stat
import subprocess
import sys
import tempfile
import threading
import warnings

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("WebKit2", "4.1")
gi.require_version("GdkPixbuf", "2.0")
from gi.repository import GdkPixbuf, Gio, GLib, Gtk, WebKit2
from PIL import Image, ImageOps, UnidentifiedImageError

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
INDEX = (HERE / "index.html").as_uri()
SAMPLE = ROOT / "examples/moon-cranes.png"
PNG = "data:image/png;base64,"
CLI = ROOT / "bin/disc-image-studio"
DLL = ROOT / "src/DiscImageStudio.Cli/bin/Release/net10.0/disc-image-studio.dll"


BOOT_FORMATS = ("linux-live", "keep-boot", "boot", "hybrid", "hybrid-full", "ram-boot", "stream-boot", "guard-boot")
DATA_FORMATS = ("iso", "udf", "archive", "guard-archive")


class Cancelled(Exception):
    pass


def png_url(data):
    return PNG + base64.b64encode(data).decode("ascii")


def image_url(path):
    if not path.is_file():
        raise ValueError(f"找不到图片 {path.name}")
    try:
        with warnings.catch_warnings():
            warnings.simplefilter("error", Image.DecompressionBombWarning)
            with Image.open(path) as source:
                source.draft("RGB", (4096, 4096))
                image = ImageOps.exif_transpose(source)
                image.thumbnail((4096, 4096), Image.Resampling.LANCZOS)
                buf = io.BytesIO()
                image.convert("RGBA").save(buf, "PNG", compress_level=2)
                return png_url(buf.getvalue())
    except UnidentifiedImageError:
        # Use the desktop's additional codecs (including SVG). Feeding a byte
        # stream without a base URI prevents lookup of linked local resources.
        with path.open("rb") as f:
            raw = f.read(64 * 1024 * 1024 + 1)
        if len(raw) > 64 * 1024 * 1024:
            raise ValueError("图片格式无法识别或文件过大。")
        stream = Gio.MemoryInputStream.new_from_bytes(GLib.Bytes.new(raw))
        pix = GdkPixbuf.Pixbuf.new_from_stream_at_scale(stream, 4096, 4096, True, None)
        ok, data = pix.apply_embedded_orientation().save_to_bufferv("png", [], [])
        if not ok:
            raise ValueError("无法解码图片。")
        return png_url(data)


def file_info(path, cancelled):
    count = size = 0
    pending = [path]
    while pending:
        if cancelled.is_set():
            raise Cancelled()
        p = pending.pop()
        info = p.lstat()
        if stat.S_ISREG(info.st_mode):
            size += info.st_size
            count += 1
        elif stat.S_ISDIR(info.st_mode):
            pending.extend(p.iterdir())
        else:
            raise ValueError(f"不支持符号链接或特殊文件 {p.name}")
    return {"name": path.name, "bytes": size, "count": count, "folder": path.is_dir()}


def validate_target(path, inputs):
    if path.suffix.lower() != ".iso":
        path = path.with_name(path.name + ".iso")
    # Resolve the parent only. A dangling symlink at the target also counts as
    # an existing file and must never be followed.
    path = path.parent.resolve(strict=True) / path.name
    for suffix in ("", ".json", ".preview.png", ".map.png"):
        output = Path(str(path) + suffix)
        if os.path.lexists(output):
            raise ValueError(f"{output.name} 已存在，请另选文件名。")
    if any(p.resolve() in path.parents for p in inputs):
        raise ValueError("请将镜像保存在随盘文件夹之外。")
    return path


def save_artwork(url, dest):
    if not isinstance(url, str) or not url.startswith(PNG):
        raise ValueError("缺少图案，请重新载入图片。")
    data = base64.b64decode(url[len(PNG):], validate=True)
    with Image.open(io.BytesIO(data), formats=["PNG"]) as img:
        if img.size != (4096, 4096):
            raise ValueError("请重新生成 4096 × 4096 的画布。")
        img.verify()
    dest.write_bytes(data)


def engine_command():
    if CLI.is_file() and os.access(CLI, os.X_OK):
        return [str(CLI)]
    return ["dotnet", str(DLL)]


def read_profiles(path):
    result = subprocess.run([*engine_command(), "dvd-presets", str(path)], capture_output=True,
                            encoding="utf-8", errors="replace", timeout=45)
    if result.returncode:
        raise ValueError(result.stderr.strip()[-600:])
    return json.loads(result.stdout)


class Job:
    """One cancellable worker. All WebKit/GTK interactions stay on the UI thread."""
    def __init__(self, progress):
        self.cancelled = threading.Event()
        self.proc = None
        self.progress = progress

    def check(self):
        if self.cancelled.is_set():
            raise Cancelled()

    def cancel(self):
        self.cancelled.set()
        self.interrupt(signal.SIGINT)
        GLib.timeout_add(4500, self.interrupt, signal.SIGTERM)
        GLib.timeout_add(8000, self.interrupt, signal.SIGKILL)

    def interrupt(self, sig):
        proc = self.proc
        if proc is not None and proc.poll() is None:
            try:
                proc.send_signal(sig)
            except ProcessLookupError:
                pass
        return False

    def restore(self, archive, dest):
        # Always use our installed decoder, never run a file from the disc.
        script = ROOT / "src/DiscImageStudio.Dvd/restore.py"
        option = ["--folder", archive.parent] if archive.name.lower() in ("index.bin", "backup.bin") else ["--image", archive]
        command = [sys.executable, "-I", "-u", script, dest, *option]
        self.check()
        repaired = 0
        mirror = False
        with tempfile.TemporaryFile() as errors:
            with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=errors,
                                  text=True, encoding="utf-8", start_new_session=True) as proc:
                self.proc = proc
                if self.cancelled.is_set():
                    self.interrupt(signal.SIGINT)
                for line in proc.stdout:
                    if line.startswith("Repaired group"):
                        repaired += 1
                    elif line.startswith("Recovered index"):
                        mirror = True
                    elif line.startswith("Read "):
                        _, used, _, total = line.split()
                        self.progress(int(used) / max(1, int(total)), "正在顺序还原并核验文件…")
                code = proc.wait()
                self.proc = None
            if code:
                self.check()
                errors.seek(0)
                raise ValueError("还原失败，未发布输出目录。 " + errors.read().decode("utf-8", "replace")[-500:])
        return {"type": "restored", "path": str(dest), "repaired": repaired, "backup": mirror}

    def blend(self, artwork, inputs, label, preset, target, strategy="auto", multi_extent=False,
              fmt="iso", boot_iso=None, fit_ink=False, auto_gray=False):
        with tempfile.TemporaryDirectory(prefix="disc-image-studio-") as folder:
            tmp = Path(folder)
            save_artwork(artwork, tmp / "art.png")
            self.check()
            preview = Path(str(target) + ".preview.png") if target else tmp / "preview.png"
            overlay = Path(str(target) + ".map.png") if target else tmp / "map.png"
            request = {
                "image": str(tmp / "art.png"), "inputs": [] if fmt in BOOT_FORMATS else [str(p) for p in inputs],
                "format": fmt, "bootIso": str(boot_iso) if fmt in BOOT_FORMATS else None,
                "label": label, "geometry": preset, "output": str(target) if target else "",
                "strategy": strategy, "fitInk": fit_ink, "autoGray": auto_gray, "multiExtent": multi_extent,
                "preview": str(preview), "map": str(overlay),
                "report": str(tmp / "report.json"),
            }
            path = tmp / "request.json"
            path.write_text(json.dumps(request, ensure_ascii=False), encoding="utf-8")
            with tempfile.TemporaryFile() as errors:
                command = ([sys.executable, "-I", ROOT / "experiments/live-boot/live.py", path, *engine_command()]
                           if fmt == "linux-live" else engine_command() + ["dvd-blend", "--request", str(path)])
                self.check()
                with subprocess.Popen(command, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                      stderr=errors, text=True, encoding="utf-8", errors="replace",
                                      start_new_session=True) as proc:
                    self.proc = proc
                    if self.cancelled.is_set():
                        self.interrupt(signal.SIGINT)
                    for line in proc.stdout:
                        try:
                            obj = json.loads(line)
                            value = max(0, min(1, float(obj["value"])))
                            self.progress(value, str(obj["message"]))
                        except (ValueError, TypeError, KeyError):
                            continue
                    code = proc.wait()
                    self.proc = None
                if code:
                    self.check()
                    errors.seek(0)
                    detail = errors.read().decode("utf-8", "replace").strip()
                    raise RuntimeError(detail[-1800:] or f"排布引擎退出，代码 {code}")
            report = json.loads((tmp / "report.json").read_text(encoding="utf-8-sig"))
            return {"type": "result", "preview": png_url(preview.read_bytes()),
                    "map": png_url(overlay.read_bytes()), "stats": report["stats"],
                    "path": request["output"]}


class Studio:
    def __init__(self, args):
        self.args = args
        self.presets = json.loads((HERE / "presets.json").read_text(encoding="utf-8-sig"))
        if args.preset_file:
            self.presets[:0] = read_profiles(args.preset_file)
        self.inputs = {}
        self.boot = args.boot_iso.absolute() if args.boot_iso else None
        self.image = ""
        self.name = ""
        self.last_dir = None
        self.job = None
        self.closing = False
        self.exit_code = 0
        self.smoke_step = "waiting"
        self.window = Gtk.Window(title="DiscWeave · 光织")
        self.window.set_default_size(1320, 850)
        self.window.connect("delete-event", self.close)
        self.window.connect("destroy", lambda *_: Gtk.main_quit())
        context = WebKit2.WebContext.new_ephemeral()
        context.connect("download-started", lambda _, download: download.cancel())
        bridge = WebKit2.UserContentManager()
        bridge.connect("script-message-received::studio", self.on_message)
        bridge.register_script_message_handler("studio")
        settings = WebKit2.Settings()
        settings.set_allow_universal_access_from_file_urls(False)
        settings.set_javascript_can_open_windows_automatically(False)
        settings.set_enable_webrtc(False)
        settings.set_enable_media(False)
        settings.set_enable_developer_extras(False)
        settings.set_enable_webgl(False)
        self.view = WebKit2.WebView(
            web_context=context, user_content_manager=bridge, settings=settings,
            default_content_security_policy=(
                "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
                "img-src data:; connect-src 'none'; form-action 'none'; base-uri 'none'"
            ),
        )
        self.view.connect("decide-policy", self.navigation)
        self.view.connect("context-menu", lambda *_: True)
        self.view.connect("permission-request", self.deny)
        self.view.connect("web-process-terminated", self.web_failed)
        self.window.add(self.view)
        self.window.show_all()
        if args.smoke_test:
            self.view.connect("load-changed", self.check_page)
            self.view.connect("load-failed", self.load_failed)
            GLib.timeout_add_seconds(300, self.smoke_fail, "预览自检超时。")
        self.view.load_uri(INDEX)

    @staticmethod
    def navigation(view, decision, kind):
        if kind == WebKit2.PolicyDecisionType.NAVIGATION_ACTION:
            uri = decision.get_navigation_action().get_request().get_uri()
            if uri == INDEX:
                decision.use()
                return True
        elif kind == WebKit2.PolicyDecisionType.RESPONSE:
            if decision.get_request().get_uri() == INDEX:
                decision.use()
                return True
        decision.ignore()
        return True

    @staticmethod
    def deny(view, request):
        request.deny()
        return True

    def web_failed(self, view, reason):
        print(f"WebKit 进程意外退出 {reason}", file=sys.stderr)
        self.exit_code = 1
        self.close()

    def close(self, *_):
        self.closing = True
        if self.job:
            self.job.cancel()
            return True
        Gtk.main_quit()
        return False

    def script(self, js, callback=None):
        self.view.evaluate_javascript(js, -1, None, None, None, callback, None)

    def send(self, obj):
        if self.closing:
            return False
        self.script("window.receive(" + json.dumps(obj, ensure_ascii=True) + ");void 0;")
        if self.args.smoke_test:
            if obj["type"] == "state" and self.smoke_step == "waiting":
                self.smoke_step = "plan"
                GLib.timeout_add(300, self.smoke_poll)
            elif obj["type"] == "result":
                self.smoke_step = "proof"
                GLib.timeout_add(300, self.smoke_poll)
            elif obj["type"] in ("error", "cancelled"):
                self.smoke_fail(obj.get("message", "已取消"))
        return False

    def state(self):
        self.send({"type": "state", "image": self.image, "name": self.name,
                   "format": self.args.format, "fitInk": self.args.fit_ink,
                   "boot": None if not self.boot else {"name": self.boot.name,
                           "bytes": self.boot.stat().st_size, "count": 1},
                   "items": list(self.inputs.values()), "presets": self.presets})

    def start(self, work):
        def progress(value, message):
            GLib.idle_add(self.send, {"type": "progress", "value": value, "message": message})

        def run():
            try:
                result = work(job)
            except Cancelled:
                result = {"type": "cancelled"}
            except Exception as exc:
                result = {"type": "error", "message": str(exc)}
            GLib.idle_add(self.completed, result)

        self.job = job = Job(progress)
        threading.Thread(target=run, daemon=True).start()

    def completed(self, result):
        self.job = None
        if self.closing:
            Gtk.main_quit()
            return False
        if result["type"] == "selection":
            self.image, self.name, self.inputs = result["image"], result["name"], result["inputs"]
            self.state()
        else:
            if result["type"] == "restored":
                self.last_dir = Path(result["path"])
            elif result["type"] == "result" and result["path"]:
                self.last_dir = Path(result["path"]).parent
            self.send(result)
        return False

    def select(self, picture=None, additions=()):
        def work(job):
            image, name = self.image, self.name
            inputs = self.inputs.copy()
            if picture:
                job.progress(0, "正在载入图片…")
                image, name = image_url(picture), picture.name
            for i, path in enumerate(additions):
                job.check()
                if i % 50 == 0:
                    job.progress(i / len(additions), "正在统计随盘文件…")
                path = path.absolute()
                if path in inputs:
                    continue
                if any(p.name.casefold() == path.name.casefold() for p in inputs):
                    raise ValueError(f"根目录有同名项目 {path.name}，请先重命名。")
                inputs[path] = file_info(path, job.cancelled)
            job.check()
            return {"type": "selection", "image": image, "name": name, "inputs": inputs}

        self.start(work)

    def choose(self, mode, label=""):
        action = {"folder": Gtk.FileChooserAction.SELECT_FOLDER, "export": Gtk.FileChooserAction.SAVE}
        action["destination"] = Gtk.FileChooserAction.SELECT_FOLDER
        titles = {"profiles": "导入 DIS 盘片预设或 .calibration.json", "restore": "选择归档 ISO 或盘上的 INDEX.BIN、BACKUP.BIN", "destination": "选择保存位置，程序会新建还原目录",
                  "folder": "添加随盘文件夹", "files": "添加随盘文件",
                  "image": "更换图片", "export": "导出 ISO 镜像", "boot": "选择可启动的光盘 ISO"}
        dialog = Gtk.FileChooserDialog(title=titles[mode], transient_for=self.window,
                                       action=action.get(mode, Gtk.FileChooserAction.OPEN))
        dialog.set_local_only(True)
        dialog.add_buttons("取消", Gtk.ResponseType.CANCEL, "保存" if mode == "export" else "选择",
                           Gtk.ResponseType.ACCEPT)
        dialog.set_default_response(Gtk.ResponseType.ACCEPT)
        if mode in ("files", "folder"):
            dialog.set_select_multiple(True)
        if mode in ("boot", "restore"):
            iso = Gtk.FileFilter()
            iso.set_name("ISO 或归档索引" if mode == "restore" else "ISO 镜像")
            if mode == "restore":
                iso.add_pattern("[iI][nN][dD][eE][xX].[bB][iI][nN]")
                iso.add_pattern("[bB][aA][cC][kK][uU][pP].[bB][iI][nN]")
            iso.add_pattern("*.[iI][sS][oO]")
            dialog.add_filter(iso)
        if mode == "export":
            safe = "".join(c for c in label if c.isalnum() or c in "-_")
            dialog.set_current_name((safe[:32] or "ART_DVD") + ".iso")
            if self.last_dir:
                dialog.set_current_folder(str(self.last_dir))
        if mode == "image":
            images = Gtk.FileFilter()
            images.set_name("图片")
            images.add_mime_type("image/*")
            dialog.add_filter(images)
            other = Gtk.FileFilter()
            other.set_name("所有文件")
            other.add_pattern("*")
            dialog.add_filter(other)
        try:
            return [Path(s) for s in dialog.get_filenames()] if dialog.run() == Gtk.ResponseType.ACCEPT else []
        finally:
            dialog.destroy()

    def on_message(self, _, result):
        try:
            data = json.loads(result.get_js_value().to_string())
            action = data["action"]
            if self.job:
                if action == "cancel":
                    self.job.cancel()
                return
            if action == "ready":
                if self.image:
                    self.state()
                else:
                    self.select(self.args.image or SAMPLE, self.args.input)
            elif action == "profiles":
                chosen = self.choose("profiles")
                if chosen:
                    profiles = read_profiles(chosen[0])
                    self.presets.extend(profiles)
                    self.send({"type": "profiles", "presets": self.presets, "count": len(profiles)})
            elif action == "sample":
                self.select(SAMPLE)
            elif action == "restore":
                archive = self.choose("restore")
                folder = self.choose("destination") if archive else []
                if not folder:
                    self.send({"type": "cancelled"})
                    return
                dest = folder[0] / "DiscImageStudio-Restored"
                n = 1
                while os.path.lexists(dest):
                    n += 1
                    dest = folder[0] / f"DiscImageStudio-Restored-{n}"
                self.start(lambda job: job.restore(archive[0], dest))
            elif action == "boot":
                chosen = self.choose("boot")
                if chosen:
                    if not chosen[0].is_file():
                        raise ValueError("请选择本地光盘 ISO 文件。")
                    self.boot = chosen[0].absolute()
                    self.state()
            elif action in ("image", "folder", "files"):
                chosen = self.choose(action)
                if chosen:
                    if action == "image":
                        self.select(chosen[0])
                    else:
                        self.select(additions=chosen)
            elif action == "clear":
                self.inputs.clear()
                self.state()
            elif action == "remove":
                index = int(data["index"])
                if 0 <= index < len(self.inputs):
                    del self.inputs[list(self.inputs)[index]]
                self.state()
            elif action == "reveal" and self.last_dir:
                Gio.AppInfo.launch_default_for_uri(self.last_dir.as_uri(), None)
            elif action in ("preview", "export"):
                settings = data["settings"]
                index = int(settings["preset"])
                if not 0 <= index < len(self.presets):
                    raise ValueError("请选择有效的盘片参数。")
                label = str(settings.get("label", "ART_DVD"))
                fmt = settings.get("format", "iso")
                if fmt not in DATA_FORMATS + BOOT_FORMATS or (fmt in BOOT_FORMATS and not self.boot):
                    raise ValueError("请检查镜像格式和启动镜像。")
                target = None
                if action == "export":
                    chosen = self.choose("export", {"linux-live": "Linux-Live-Guard", "keep-boot": "Original-Art", "guard-boot": "Ubuntu-Guard", "stream-boot": "Ubuntu-Stream", "ram-boot": "Ubuntu-RAM", "hybrid": "Ubuntu-Hybrid", "hybrid-full": "Ubuntu-100",
                                                     "boot": "Ubuntu-reflow"}.get(fmt, label))
                    if not chosen:
                        self.send({"type": "cancelled"})
                        return
                    target = validate_target(chosen[0], self.inputs)
                self.start(lambda job: job.blend(data["artwork"], self.inputs, label,
                                                 self.presets[index], target, settings.get("strategy", "auto"),
                                                 settings.get("multiExtent") is True, fmt, self.boot, settings.get("fitInk") is True,
                                                 fmt in ("guard-archive", "linux-live") and settings.get("autoGray") is True))
            elif action == "cancel":
                self.send({"type": "cancelled"})
        except Exception as exc:
            self.send({"type": "error", "message": str(exc)})

    def smoke_fail(self, message):
        self.exit_code = 1
        print(message, file=sys.stderr)
        self.close()
        return False

    def load_failed(self, view, event, uri, error):
        self.smoke_fail(f"无法载入工作台 {error.message}")
        return True

    def check_page(self, view, event):
        if event != WebKit2.LoadEvent.FINISHED:
            return

        def checked(view, result, *_):
            try:
                if not view.evaluate_javascript_finish(result).to_boolean():
                    self.smoke_fail("未能初始化工作台，请检查 app.js 及 WebKit 消息接口。")
            except Exception as exc:
                self.smoke_fail(str(exc))

        self.script("typeof window.receive === 'function' && !!window.webkit?.messageHandlers?.studio",
                    checked)

    def smoke_poll(self):
        def checked(view, result, *_):
            try:
                if not view.evaluate_javascript_finish(result).to_boolean():
                    GLib.timeout_add(300, self.smoke_poll)
                elif self.smoke_step == "plan":
                    self.smoke_step = "running"
                    self.script("document.getElementById('plan').click();void 0;")
                else:
                    GLib.timeout_add(650, self.snapshot)
            except Exception as exc:
                self.smoke_fail(str(exc))

        self.script("!document.getElementById('" + self.smoke_step + "').disabled", checked)
        return False

    def snapshot(self):
        def done(view, result, *_):
            try:
                surface = view.get_snapshot_finish(result)
                with self.args.smoke_test.open("xb") as out:
                    surface.write_to_png(out)
                print("精算预览自检通过", self.args.smoke_test)
                self.close()
            except Exception as exc:
                self.smoke_fail(str(exc))

        self.view.get_snapshot(WebKit2.SnapshotRegion.VISIBLE, WebKit2.SnapshotOptions.NONE,
                               None, done, None)
        return False


def main():
    parser = argparse.ArgumentParser(description="DiscWeave · 光织")
    parser.add_argument("--preset-file", type=Path, help="DIS 预设文件或 .calibration.json 标定会话")
    parser.add_argument("--image", type=Path, help="启动时打开的图片")
    parser.add_argument("--boot-iso", type=Path, help="导入可启动光盘 ISO，通用保留模式为 keep-boot")
    parser.add_argument("--fit-ink", action="store_true", help="8 字节混排时按最外笔画贴边放大")
    parser.add_argument("--format", choices=DATA_FORMATS + BOOT_FORMATS, default="iso", help="初始镜像格式，hybrid 用于 UDF 启动盘")
    parser.add_argument("--input", type=Path, action="append", default=[], help="随盘文件或目录，可重复")
    parser.add_argument("--smoke-test", type=Path, metavar="PNG", help="自动运行精确排布，保存预览截图后退出")
    args = parser.parse_args()
    if args.boot_iso and not args.boot_iso.is_file():
        parser.error("请选择本地光盘 ISO 文件。")
    if args.boot_iso and args.format == "iso":
        args.format = "boot" if args.boot_iso.stat().st_size == 2927861760 else "keep-boot"
    if args.smoke_test and os.path.lexists(args.smoke_test):
        parser.error("截图路径已存在，请使用新路径。")
    if not Gtk.init_check()[0]:
        parser.error("未连接图形显示器，请在 Linux 图形桌面中启动。")
    try:
        app = Studio(args)
    except (ValueError, OSError, subprocess.TimeoutExpired) as exc:
        parser.error(str(exc))
    Gtk.main()
    return app.exit_code


if __name__ == "__main__":
    sys.exit(main())
