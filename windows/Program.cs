// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using DiscImageStudio.Cli;
using DiscImageStudio.Dvd;

namespace DiscWeave;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        using var studio = new Studio(args.SequenceEqual(new[] { "--smoke-test" }));
        Application.Run(studio);
        return studio.Status;
    }
}

internal sealed class Studio : Form
{
    const string Page = "https://discweave.local/index.html";
    const string Png = "data:image/png;base64,";
    static readonly string Root = AppContext.BaseDirectory;
    static string Asset(string name) => Path.Combine(Root, name);
    readonly WebView2 web = new() { Dock = DockStyle.Fill };
    readonly List<JsonElement> presets = JsonSerializer.Deserialize<List<JsonElement>>(
        File.ReadAllText(Asset("ui/presets.json")))!;
    readonly List<(string path, object info)> inputs = new();
    readonly bool smoke;
    string picture = "", name = "", last = "";
    string? boot;
    CancellationTokenSource? job;
    bool closing;
    public int Status { get; private set; }

    public Studio(bool test)
    {
        smoke = test;
        Status = test ? 1 : 0;
        Text = "DiscWeave · 光织";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(980, 690);
        ClientSize = new Size(1320, 850);
        Controls.Add(web);
        FormClosing += (_, e) => {
            if (job == null) return;
            closing = e.Cancel = true;
            job.Cancel();
        };
        Shown += async (_, _) => {
            try
            {
                var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                         "DiscWeave", "WebView2");
                var env = await CoreWebView2Environment.CreateAsync(userDataFolder:cache);
                await web.EnsureCoreWebView2Async(env);
                var view = web.CoreWebView2;
                view.Settings.AreHostObjectsAllowed = false;
                view.Settings.AreDefaultContextMenusEnabled = false;
                view.Settings.AreDevToolsEnabled = false;
                view.SetVirtualHostNameToFolderMapping("discweave.local", Asset("ui"), CoreWebView2HostResourceAccessKind.Deny);
                view.NavigationStarting += (_, e) => e.Cancel = e.Uri != Page;
                view.NewWindowRequested += (_, e) => e.Handled = true;
                view.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
                view.WebMessageReceived += (_, e) => {
                    if (e.Source != Page) return;
                    string message = e.WebMessageAsJson;
                    BeginInvoke(new Action(() => HandleMessage(message)));
                };
                view.Navigate(Page);
            }
            catch (Exception ex)
            {
                Error(ex, "请检查 Microsoft Edge WebView2 Runtime 和解压目录。");
                Close();
            }
        };
    }

    void Error(Exception ex, string hint = "")
    {
        if (smoke) File.WriteAllText("smoke-error.txt",ex.ToString());
        else MessageBox.Show(this,hint + Environment.NewLine + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    void Send(object data)
    {
        if (!closing && !IsDisposed) web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(data));
    }

    void State() => Send(new {
        type = "state", smoke, image = picture, name, presets, items = inputs.Select(x => x.info),
        boot = boot == null ? null : new { name = Path.GetFileName(boot), bytes = new FileInfo(boot).Length, count = 1 },
        format = smoke ? "guard-archive" : "iso"
    });

    static string Picture(string path)
    {
        using var source = Image.FromFile(path);
        if ((long)source.Width * source.Height > 100_000_000) throw new IOException("图片过大。");
        if (source.PropertyIdList.Contains(274) && source.GetPropertyItem(274)?.Value is {Length: >= 2} bytes)
        {
            var rotate = BitConverter.ToUInt16(bytes) switch {
                2 => RotateFlipType.RotateNoneFlipX, 3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.Rotate180FlipX, 5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone, 7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone, _ => RotateFlipType.RotateNoneFlipNone };
            source.RotateFlip(rotate);
        }
        double scale = Math.Min(1,4096.0 / Math.Max(source.Width,source.Height));
        using var image = new Bitmap(source,Math.Max(1,(int)(source.Width*scale)),Math.Max(1,(int)(source.Height*scale)));
        using var stream = new MemoryStream();
        image.Save(stream,ImageFormat.Png);
        return Png + Convert.ToBase64String(stream.ToArray());
    }

    static object Scan(string path, CancellationToken token)
    {
        int count = 0;
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var file))
        {
            token.ThrowIfCancellationRequested();
            var attrs = File.GetAttributes(file);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("请移除符号链接或重解析点。");
            if (attrs.HasFlag(FileAttributes.Directory))
                foreach (string child in Directory.EnumerateFileSystemEntries(file)) pending.Push(child);
            else { count++; bytes += new FileInfo(file).Length; }
        }
        return new { name = Path.GetFileName(path), count, bytes, folder = Directory.Exists(path) };
    }

    string? Folder()
    {
        using var dialog = new FolderBrowserDialog();
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    string[] Pick(string action)
    {
        using var dialog = new OpenFileDialog {
            Multiselect = action == "files",
            Filter = action switch {
                "image" => "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff",
                "profiles" => "DIS JSON|*.json",
                "boot" => "ISO|*.iso",
                "restore" => "归档 ISO 或索引|*.iso;INDEX.BIN;BACKUP.BIN",
                _ => "所有文件|*.*" }
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileNames : [];
    }

    async void HandleMessage(string message)
    {
        using var doc = JsonDocument.Parse(message);
        var data = doc.RootElement;
        string action = data.GetProperty("action").GetString()!;
        if (smoke) File.AppendAllText("smoke-trace.txt", action + Environment.NewLine);
        if (action == "cancel") { job?.Cancel(); return; }
        if (job != null) return;
        using var cancel = new CancellationTokenSource();
        job = cancel;
        try
        {
            switch (action)
            {
                case "ready": case "image": case "sample":
                    string? path = action == "image" ? Pick(action).FirstOrDefault() : Asset("examples/moon-cranes.png");
                    if (path == null) return;
                    picture = await Task.Run(() => Picture(path));
                    name = Path.GetFileName(path);
                    if (smoke)
                    {
                        string sample = Asset("examples/letters");
                        inputs.Add((sample,Scan(sample,cancel.Token)));
                        presets.Insert(0,JsonSerializer.Deserialize<JsonElement[]>(DvdProfiles.Read(Asset("examples/dis-presets.json")))![0]);
                    }
                    break;
                case "boot":
                    boot = Pick(action).FirstOrDefault() ?? boot;
                    break;
                case "profiles":
                    if (Pick(action).FirstOrDefault() is string file)
                    {
                        var rows = JsonSerializer.Deserialize<JsonElement[]>(DvdProfiles.Read(file))!;
                        presets.AddRange(rows);
                        Send(new { type="profiles",presets,count=rows.Length });
                    }
                    return;
                case "folder": case "files":
                    string[] paths = action == "files" ? Pick(action) : Folder() is string dir ? [dir] : [];
                    var additions = new List<(string path,object info)>();
                    Send(new { type="progress",value=0,message="正在统计文件…" });
                    foreach (string p in paths)
                    {
                        if (inputs.Concat(additions).Any(x => string.Equals(Path.GetFileName(x.path),Path.GetFileName(p),StringComparison.OrdinalIgnoreCase)))
                            throw new IOException("根目录重名，请先重命名。");
                        additions.Add((p,await Task.Run(() => Scan(p,cancel.Token))));
                    }
                    inputs.AddRange(additions);
                    break;
                case "remove": inputs.RemoveAt(data.GetProperty("index").GetInt32()); break;
                case "clear": inputs.Clear(); break;
                case "reveal":
                    if (Directory.Exists(last)) Process.Start(new ProcessStartInfo(last){UseShellExecute=true});
                    return;
                case "restore":
                    if (Pick(action).FirstOrDefault() is not string archive || Folder() is not string parent)
                        throw new OperationCanceledException();
                    await Restore(archive,parent,cancel.Token);
                    return;
                case "export": case "preview":
                    await Blend(data,action=="export",cancel.Token);
                    return;
                default: return;
            }
            State();
        }
        catch (OperationCanceledException) { Send(new {type="cancelled"}); }
        catch (Exception ex)
        {
            if (smoke) { Error(ex); closing = true; }
            else Send(new {type="error",message=ex.Message});
        }
        finally
        {
            job = null;
            if (closing) Close();
        }
    }

    async Task Blend(JsonElement request, bool export, CancellationToken token)
    {
        var settings = request.GetProperty("settings");
        string format = settings.GetProperty("format").GetString()!;
        bool startup = format is not ("iso" or "udf" or "archive" or "guard-archive");
        string? output = null;
        using var temp = new Scratch();
        if (smoke) output = temp.File("test.iso");
        else if (export)
        {
            using var dialog = new SaveFileDialog {Filter="DVD ISO|*.iso",FileName="DiscWeave.iso",OverwritePrompt=false};
            if (dialog.ShowDialog(this)!=DialogResult.OK) throw new OperationCanceledException();
            output = dialog.FileName;
        }
        string preview = output == null ? temp.File("preview.png") : output+".preview.png";
        string map = output == null ? temp.File("map.png") : output+".map.png";
        string report = temp.File("report.json"), image = temp.File("art.png");
        string art = request.GetProperty("artwork").GetString()!;
        if (!art.StartsWith(Png,StringComparison.Ordinal)) throw new IOException("缺少画布。");
        var geometry = JsonSerializer.Deserialize<Dictionary<string,object>>(presets[settings.GetProperty("preset").GetInt32()])!;
        if (smoke) { geometry["sectors"]=8192; geometry["totalSectors"]=8192; }
        var config = new {
            format, image, preview, map, output, report, geometry,
            inputs = startup ? Array.Empty<string>() : inputs.Select(x=>x.path).ToArray(),
            bootIso = startup ? boot : null,
            label = settings.GetProperty("label"), strategy = settings.GetProperty("strategy"),
            fitInk = settings.GetProperty("fitInk"), multiExtent = settings.GetProperty("multiExtent"),
            autoGray = settings.GetProperty("autoGray")
        };
        var progress = new Progress<(double value,string message)>(p => {
            if (job != null) Send(new { type="progress", p.value,p.message });
        });
        await Task.Run(() => {
            File.WriteAllBytes(image,Convert.FromBase64String(art[Png.Length..]));
            var path = temp.File("request.json");
            File.WriteAllText(path,JsonSerializer.Serialize(config));
            DvdBlend.Run(path,token,(v,m)=>((IProgress<(double,string)>)progress).Report((v,m)));
        });
        if (smoke)
        {
            await Restore(output!,temp.Dir,token);
            foreach (var file in Directory.GetFiles(Asset("examples/letters")))
                if (!File.ReadAllBytes(file).SequenceEqual(File.ReadAllBytes(Path.Combine(last,"letters",Path.GetFileName(file)))))
                    throw new IOException("Archive mismatch");
            Status = 0;
            closing = true;
            return;
        }
        if (output != null) last = Path.GetDirectoryName(output)!;
        using var summary = JsonDocument.Parse(File.ReadAllBytes(report));
        Send(new { type="result",preview=Png+Convert.ToBase64String(File.ReadAllBytes(preview)),
            map=Png+Convert.ToBase64String(File.ReadAllBytes(map)),stats=summary.RootElement.GetProperty("stats"),path=output });
    }

    async Task Restore(string archive, string parent, CancellationToken token)
    {
        var dest = Path.Combine(parent,"DiscWeave-"+Guid.NewGuid().ToString("N")[..8]);
        var start = new ProcessStartInfo(Asset("python/python.exe")) {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true,
            StandardErrorEncoding=System.Text.Encoding.UTF8
        };
        bool folder = Path.GetExtension(archive).Equals(".bin",StringComparison.OrdinalIgnoreCase);
        foreach (var arg in new[] {"-I","-X","utf8","-u",Asset("restore.py"),dest,
                                    folder?"--folder":"--image",folder?Path.GetDirectoryName(archive)!:archive})
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var registration = token.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) {} });
        var errors = process.StandardError.ReadToEndAsync();
        int repaired = 0;
        bool backup = false;
        while (await process.StandardOutput.ReadLineAsync() is string line)
        {
            if (line.StartsWith("Recovered index")) backup=true;
            if (line.StartsWith("Repaired group")) repaired++;
            if (line.Split(' ') is ["Read",var used,"/",var total] && double.TryParse(total,out var size) && size>0)
                Send(new {type="progress",value=double.Parse(used)/size,message="正在还原并核验文件…"});
        }
        await process.WaitForExitAsync();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode!=0) throw new IOException(await errors);
        last = dest;
        Send(new {type="restored",path=dest,repaired,backup});
    }

    sealed class Scratch : IDisposable
    {
        public string Dir { get; } = Directory.CreateTempSubdirectory("DiscWeave-").FullName;
        public string File(string name) => Path.Combine(Dir,name);
        public void Dispose() { Directory.Delete(Dir,true); }
    }
}
