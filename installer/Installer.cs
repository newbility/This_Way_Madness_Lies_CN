using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace TwmlChinese {
public class PatchFile { public string Path, SourceSha256, TargetSha256, Delta, DeltaSha256; public long SourceSize, TargetSize; }
public class Dependency { public string Path, Sha256; public long Size; }
public class Package { public string Version, Runner, RunnerSha256; public PatchFile[] Files; public Dependency[] Dependencies; }
public class OwnedFile { public string Path, OriginalSha256, TargetSha256, BeforeSha256, Backup, BeforeBackup; public long OriginalSize; }
public class Receipt { public string Version, State, Transaction, UpdatedUtc; public OwnedFile[] Files; }
public class CheckResult { public string State, Summary; public bool CanInstall, NeedsRiskConsent; public List<string> Details=new List<string>(); }
public class OperationResult { public bool Success; public string Action, Message, State; public object Detail; }

public sealed class Engine {
    public readonly string PackageRoot; public readonly Package Manifest; public readonly List<string> Log=new List<string>();
    public Action<string> Notify; const string AdminDir=".twml-cn";
    static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength=16*1024*1024 }; }
    public static string Hash(string p) { using(var s=File.OpenRead(p)) using(var h=SHA256.Create()) return BitConverter.ToString(h.ComputeHash(s)).Replace("-","").ToLowerInvariant(); }
    static string Q(string s) { if(s.IndexOf('"')>=0) throw new IOException("路径包含无效引号。"); return "\""+s+"\""; }
    public void Say(string s) { Log.Add(s); if(Notify!=null) Notify(s); }
    public static string Safe(string root,string relative) {
        if(String.IsNullOrWhiteSpace(relative)||System.IO.Path.IsPathRooted(relative)) throw new IOException("无效的相对路径。");
        string r=System.IO.Path.GetFullPath(root).TrimEnd('\\','/');
        string p=System.IO.Path.GetFullPath(System.IO.Path.Combine(r,relative.Replace('/',System.IO.Path.DirectorySeparatorChar)));
        if(!p.StartsWith(r+System.IO.Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) throw new IOException("路径越界，已拒绝操作。");
        string test=r;
        if((Directory.Exists(test)||File.Exists(test))&&(File.GetAttributes(test)&FileAttributes.ReparsePoint)!=0) throw new IOException("不支持符号链接或目录联接。");
        foreach(string part in p.Substring(r.Length+1).Split(System.IO.Path.DirectorySeparatorChar)) {
            test=System.IO.Path.Combine(test,part);
            if((File.Exists(test)||Directory.Exists(test))&&(File.GetAttributes(test)&FileAttributes.ReparsePoint)!=0) throw new IOException("不支持符号链接或目录联接。");
        }
        return p;
    }
    static void WriteJson(string p,object o) {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(p)); string temp=p+"."+Guid.NewGuid().ToString("N")+".tmp";
        File.WriteAllText(temp,Json().Serialize(o),new UTF8Encoding(false));
        if(File.Exists(p)) File.Replace(temp,p,null); else File.Move(temp,p);
    }
    public static void Report(string p,object o) { File.WriteAllText(p,Json().Serialize(o),new UTF8Encoding(false)); }
    public Engine(string root) {
        PackageRoot=System.IO.Path.GetFullPath(root); string p=Safe(PackageRoot,"payload/manifest.json");
        if(Hash(p)!=BuildInfo.ManifestSha256) throw new IOException("安装清单校验失败，请重新下载完整压缩包。");
        Manifest=Json().Deserialize<Package>(File.ReadAllText(p,Encoding.UTF8));
        if(Manifest==null||Manifest.Files==null||Manifest.Files.Length==0||Manifest.Version!=BuildInfo.Version) throw new IOException("安装清单无效。");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in Manifest.Files) {
            Safe(PackageRoot,f.Delta); Safe(PackageRoot,f.Path);
            if(!seen.Add(f.Path)||!f.Path.StartsWith("This Way Madness Lies_Data/",StringComparison.Ordinal)) throw new IOException("安装清单含重复或不允许修改的文件。");
        }
    }
    void VerifyPayload() {
        if(Hash(Safe(PackageRoot,Manifest.Runner))!=Manifest.RunnerSha256) throw new IOException("差分工具校验失败，请重新下载。");
        foreach(var f in Manifest.Files) if(Hash(Safe(PackageRoot,f.Delta))!=f.DeltaSha256) throw new IOException("补丁载荷损坏："+f.Path);
    }
    static void Closed(string root) {
        string exe=System.IO.Path.Combine(root,"This Way Madness Lies.exe");
        foreach(var p in Process.GetProcessesByName("This Way Madness Lies")) {
            try { if(String.Equals(p.MainModule.FileName,exe,StringComparison.OrdinalIgnoreCase)) throw new IOException("请先关闭这个目录中的游戏，再安装或恢复。"); }
            catch(System.ComponentModel.Win32Exception) { throw new IOException("无法确认游戏是否已关闭，请关闭游戏后重试。"); }
            finally { p.Dispose(); }
        }
    }
    static string Root(string path) {
        string p=System.IO.Path.GetFullPath(path.Trim().Trim('"')).TrimEnd('\\','/');
        Safe(p,"This Way Madness Lies.exe");
        if(!File.Exists(System.IO.Path.Combine(p,"This Way Madness Lies.exe"))||!Directory.Exists(System.IO.Path.Combine(p,"This Way Madness Lies_Data"))) throw new IOException("请选择包含 This Way Madness Lies.exe 的游戏目录。");
        return p;
    }
    static string RecordPath(string r) { return Safe(r,AdminDir+"/installation.json"); }
    Receipt ReadReceipt(string r) {
        string p=RecordPath(r); if(!File.Exists(p)) return null;
        Receipt x=Json().Deserialize<Receipt>(File.ReadAllText(p,Encoding.UTF8));
        if(x==null||x.Files==null||x.Files.Length==0) throw new IOException("安装记录损坏，已停止自动操作。");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var f in x.Files) {
            if(!seen.Add(f.Path)||!f.Path.StartsWith("This Way Madness Lies_Data/",StringComparison.Ordinal)) throw new IOException("安装记录路径无效。");
            Safe(r,f.Path); Safe(r,f.Backup); Safe(r,f.BeforeBackup);
            if(!f.Backup.StartsWith(AdminDir+"/transactions/",StringComparison.Ordinal)||!f.BeforeBackup.StartsWith(AdminDir+"/transactions/",StringComparison.Ordinal)) throw new IOException("安装记录备份路径无效。");
            string prefix=AdminDir+"/transactions/";string txroot=Safe(r,AdminDir+"/transactions");Safe(txroot,f.Backup.Substring(prefix.Length));Safe(txroot,f.BeforeBackup.Substring(prefix.Length));
            if(!Manifest.Files.Any(g=>String.Equals(g.Path,f.Path,StringComparison.OrdinalIgnoreCase)))throw new IOException("安装记录包含本补丁不拥有的文件。");
        }
        return x;
    }
    public CheckResult Check(string path) {
        string root=Root(path); VerifyPayload(); var c=new CheckResult();
        foreach(var d in Manifest.Dependencies) {
            string p=Safe(root,d.Path);
            if(!File.Exists(p)||new FileInfo(p).Length!=d.Size||Hash(p)!=d.Sha256) {
                c.State="Incompatible"; c.Summary="运行依赖不兼容，不能安装。"; c.Details.Add("必要运行依赖缺失或不同："+d.Path); return c;
            }
        }
        // Engine binary is not overwritten. Validate its actual architecture,
        // not an unrelated whole-executable hash or Steam BuildID.
        string engine=Safe(root,"UnityPlayer.dll");
        if(!File.Exists(engine)) throw new IOException("缺少 UnityPlayer.dll。");
        using(var b=new BinaryReader(File.OpenRead(engine))) { b.BaseStream.Position=0x3c; int pe=b.ReadInt32(); b.BaseStream.Position=pe; if(b.ReadUInt32()!=0x4550||b.ReadUInt16()!=0x014c) throw new IOException("此补丁适配的原游戏运行器是 Windows x86；当前运行器架构不同。"); }
        Receipt record=ReadReceipt(root);
        if(record!=null&&record.State!="Restored") {
            foreach(var f in record.Files) {
                string p=Safe(root,f.Path);
                if(!File.Exists(p)||Hash(p)!=f.TargetSha256) {
                    c.State=record.State=="Installed"?"Modified":"Interrupted";
                    c.Summary=record.State=="Installed"?"已安装文件被其他程序修改，请先处理冲突。":"检测到未完成的事务，可尝试恢复原版。";
                    c.Details.Add("差异文件："+f.Path); return c;
                }
            }
            bool same=record.Version==Manifest.Version&&Manifest.Files.All(f=>record.Files.Any(g=>g.Path==f.Path&&g.TargetSha256==f.TargetSha256));
            c.State=same?"Installed":"OldVersion"; c.Summary=same?"本版本汉化已安装，文件校验通过。":"检测到已安装的旧版汉化，可安全升级。";c.CanInstall=true;return c;
        }
        bool mismatch=false;
        foreach(var f in Manifest.Files) {
            string p=Safe(root,f.Path);
            if(!File.Exists(p)) { c.State="Incompatible";c.Summary="必要游戏文件缺失，不能安装。";c.Details.Add("缺少："+f.Path);return c; }
            string actual=Hash(p); bool match=actual==f.SourceSha256&&new FileInfo(p).Length==f.SourceSize;
            c.Details.Add((match?"匹配：":"源文件不同：")+f.Path+(match?"":"；预期SHA256 "+f.SourceSha256+"，实测 "+actual)); mismatch|=!match;
        }
        c.State=mismatch?"Unknown":"Compatible";c.NeedsRiskConsent=mismatch;c.CanInstall=true;
        c.Summary=mismatch?"必要资源存在差异：确认风险后可在临时区尝试；输出不匹配会拒绝安装。":"必要资源与运行依赖匹配，可以安装。平台标识或无关文件差异不影响此判定。";
        return c;
    }
    void Decode(string source,PatchFile f,string output) {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(output));
        var p=new ProcessStartInfo(Safe(PackageRoot,Manifest.Runner),"-d -s "+Q(source)+" "+Q(Safe(PackageRoot,f.Delta))+" "+Q(output));
        p.UseShellExecute=false;p.CreateNoWindow=true;p.RedirectStandardError=true;p.RedirectStandardOutput=true;
        using(var child=new Process {StartInfo=p}) { var errors=new StringBuilder();child.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)lock(errors)errors.AppendLine(e.Data);};child.OutputDataReceived+=(s,e)=>{};child.Start();child.BeginErrorReadLine();child.BeginOutputReadLine();if(!child.WaitForExit(180000)){child.Kill();child.WaitForExit();throw new IOException("差分解码超时，未提交游戏文件。");}child.WaitForExit();if(child.ExitCode!=0)throw new IOException("差分解码失败，未提交游戏文件："+f.Path+"；"+errors.ToString().Trim()); }
        if(new FileInfo(output).Length!=f.TargetSize||Hash(output)!=f.TargetSha256) throw new IOException("输出校验失败，未提交游戏文件："+f.Path);
    }
    static void VerifiedCopy(string src,string dest,string hash) {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest));File.Copy(src,dest,false);
        if(Hash(dest)!=hash) throw new IOException("备份/暂存文件校验失败。");
    }
    static void ReplaceFrom(string src,string dest,string expected) {
        string temp=dest+".twml-"+Guid.NewGuid().ToString("N")+".tmp";
        try { File.Copy(src,temp,false);if(Hash(temp)!=expected) throw new IOException("提交前文件校验失败。");File.Replace(temp,dest,null);if(Hash(dest)!=expected) throw new IOException("提交后校验失败。"); }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
    public OperationResult Install(string path,bool accepted,bool tryUnknown) {
        if(!accepted) throw new IOException("请先阅读并同意使用说明及免责声明。");
        string root=Root(path);Closed(root);CheckResult check=Check(root);
        if(check.State=="Installed") return new OperationResult {Success=true,Action="install",State="Installed",Message="本版本已经安装并通过校验。",Detail=check};
        if(!check.CanInstall) throw new IOException(check.Summary);
        if(check.NeedsRiskConsent&&!tryUnknown) throw new IOException("兼容性未知。尚未获得尝试强制安装的明确确认，未修改游戏文件。");
        Receipt previous=ReadReceipt(root); bool upgrade=previous!=null&&previous.State=="Installed";
        if(upgrade&&(!new HashSet<string>(previous.Files.Select(f=>f.Path),StringComparer.OrdinalIgnoreCase).SetEquals(Manifest.Files.Select(f=>f.Path)))) throw new IOException("升级文件范围不同，请先使用旧版安装器恢复原版。");
        string work=Safe(root,AdminDir);Directory.CreateDirectory(work);
        using(var mutex=new FileStream(Safe(root,AdminDir+"/transaction.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)) {
            Closed(root);
            // Recheck under the per-game lock to reject concurrent changes.
            check=Check(root);if(!check.CanInstall) throw new IOException(check.Summary);
            if(check.NeedsRiskConsent&&!tryUnknown)throw new IOException("源文件已变化，需要重新检查并确认未知版本风险。");
            previous=ReadReceipt(root);upgrade=previous!=null&&previous.State=="Installed";
            if(upgrade&&!new HashSet<string>(previous.Files.Select(f=>f.Path),StringComparer.OrdinalIgnoreCase).SetEquals(Manifest.Files.Select(f=>f.Path)))throw new IOException("升级范围不同，请先用旧版恢复。");
            long need=Manifest.Files.Sum(f=>new FileInfo(Safe(root,f.Path)).Length+f.TargetSize)+32L*1024*1024;
            if(new DriveInfo(System.IO.Path.GetPathRoot(root)).AvailableFreeSpace<need) throw new IOException("空间不足，至少需要 "+(need/1048576+1)+" MiB 临时空间。");
            string id=Guid.NewGuid().ToString("N");string tx=AdminDir+"/transactions/"+id;var files=new List<OwnedFile>();
            Receipt next=new Receipt {Version=Manifest.Version,State="Preparing",Transaction=id,UpdatedUtc=DateTime.UtcNow.ToString("o")};
            var committed=new List<OwnedFile>();
            try {
                foreach(var f in Manifest.Files) {
                    Say("生成并校验："+f.Path); string current=Safe(root,f.Path),actual=Hash(current);OwnedFile prior=upgrade?previous.Files.Single(g=>g.Path==f.Path):null;
                    string original=prior==null?actual:prior.OriginalSha256;string input=prior==null?current:Safe(root,prior.Backup);
                    if(Hash(input)!=original) throw new IOException("原始备份不完整，停止升级。");
                    if(!tryUnknown&&original!=f.SourceSha256) throw new IOException("实际安装前源字节不同，需要明确确认未知版本试安装。");
                    string stage=Safe(root,tx+"/stage/"+f.Path);Decode(input,f,stage);
                    string backup=tx+"/before/"+f.Path;VerifiedCopy(current,Safe(root,backup),actual);
                    files.Add(new OwnedFile {Path=f.Path,OriginalSha256=original,OriginalSize=new FileInfo(input).Length,TargetSha256=f.TargetSha256,BeforeSha256=actual,Backup=prior==null?backup:prior.Backup,BeforeBackup=backup});
                }
                next.Files=files.ToArray();next.State="Installing";
                if(previous!=null) WriteJson(Safe(root,tx+"/previous-installation.json"),previous);
                WriteJson(RecordPath(root),next);
                foreach(var f in files) {
                    if(Hash(Safe(root,f.Path))!=f.BeforeSha256) throw new IOException("提交前源文件发生变化，停止安装。");
                    Say("安装："+f.Path);committed.Add(f);ReplaceFrom(Safe(root,tx+"/stage/"+f.Path),Safe(root,f.Path),f.TargetSha256);
                }
                next.State="Installed";next.UpdatedUtc=DateTime.UtcNow.ToString("o");WriteJson(RecordPath(root),next);
                Say("汉化安装完成。请通过原来的 Steam 入口启动游戏。");
                return new OperationResult {Success=true,Action="install",State="Installed",Message="安装完成；原存档位置和 Steam 入口保持。备份及日志已保存。",Detail=check};
            } catch {
                bool rollback=true;
                for(int i=committed.Count-1;i>=0;i--) try { var f=committed[i];string actual=Hash(Safe(root,f.Path));if(actual==f.BeforeSha256)continue;if(actual!=f.TargetSha256) throw new IOException("目标文件已变动");ReplaceFrom(Safe(root,f.BeforeBackup),Safe(root,f.Path),f.BeforeSha256); } catch { rollback=false; }
                if(next.Files!=null) { if(rollback&&previous!=null) WriteJson(RecordPath(root),previous);else { next.State=rollback?"Restored":"Interrupted";WriteJson(RecordPath(root),next); } }
                Say(rollback?"安装失败，已核对并恢复本次提交前文件；未删除备份。":"安装中断，备份已保留，请使用恢复原版入口检查。");throw;
            }
        }
    }
    public OperationResult Restore(string path) {
        string root=Root(path);Closed(root);Receipt record=ReadReceipt(root);
        if(record==null||record.State=="Restored") return new OperationResult {Success=true,Action="restore",State="Restored",Message="没有需要恢复的已安装汉化。"};
        using(var mutex=new FileStream(Safe(root,AdminDir+"/transaction.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None)) {
            record=ReadReceipt(root);
            // Validate all files/backups before replacing even one file.
            foreach(var f in record.Files) {
                if(!File.Exists(Safe(root,f.Path))||Hash(Safe(root,f.Backup))!=f.OriginalSha256) throw new IOException("原文件或备份缺失/损坏，已停止恢复："+f.Path);
                string actual=Hash(Safe(root,f.Path));
                if(actual!=f.TargetSha256&&actual!=f.BeforeSha256&&actual!=f.OriginalSha256) throw new IOException("检测到游戏更新或其他补丁修改，未覆盖未知文件："+f.Path);
            }
            record.State="Restoring";WriteJson(RecordPath(root),record);
            foreach(var f in record.Files) {
                string p=Safe(root,f.Path);if(Hash(p)!=f.OriginalSha256) { Say("恢复："+f.Path);ReplaceFrom(Safe(root,f.Backup),p,f.OriginalSha256); }
            }
            record.State="Restored";record.UpdatedUtc=DateTime.UtcNow.ToString("o");WriteJson(RecordPath(root),record);
            Say("已恢复安装前文件。存档、设置、未知文件和备份均未删除。");
            return new OperationResult {Success=true,Action="restore",State="Restored",Message="恢复完成，安装前文件SHA256已验证。备份与日志保留。"};
        }
    }
}

public class InstallerForm:Form {
    readonly TextBox directory=new TextBox(); readonly RichTextBox output=new RichTextBox(); readonly CheckBox consent=new CheckBox(),risk=new CheckBox();
    readonly Button browse=new Button(),check=new Button(),install=new Button(),restore=new Button(),export=new Button();readonly ProgressBar progress=new ProgressBar();readonly Label status=new Label();Engine engine;bool busy;
    public InstallerForm(string selected) {
        Text="This Way Madness Lies 简体中文补丁 "+BuildInfo.Version;Name="TWMLInstaller";StartPosition=FormStartPosition.CenterScreen;MinimumSize=new Size(840,600);ClientSize=new Size(880,620);Font=new Font("Microsoft YaHei UI",10F);AutoScaleMode=AutoScaleMode.Dpi;BackColor=Color.FromArgb(246,247,250);
        var title=new Label {Text="This Way Madness Lies · 简体中文",Font=new Font(Font.FontFamily,18F,FontStyle.Bold),AutoSize=true,Location=new Point(24,20)};Controls.Add(title);
        var subtitle=new Label {Text="Steam Windows · "+BuildInfo.Version+" 公共测试版　|　安装与恢复不会修改存档",AutoSize=true,Location=new Point(26,64)};Controls.Add(subtitle);
        var label=new Label {Text="游戏目录（包含 This Way Madness Lies.exe）",AutoSize=true,Location=new Point(26,104)};Controls.Add(label);
        var help=new LinkLabel {Text="阅读使用说明",AutoSize=true,Location=new Point(738,104),Anchor=AnchorStyles.Top|AnchorStyles.Right};help.Click+=(s,e)=>{try{Process.Start(new ProcessStartInfo(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"使用说明.txt")){UseShellExecute=true});}catch(Exception ex){status.Text="打开说明失败："+ex.Message;}};Controls.Add(help);
        directory.Name="GameDirectory";directory.AccessibleName="游戏目录";directory.SetBounds(26,132,700,30);directory.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;directory.Text=selected??"";Controls.Add(directory);
        browse.Text="浏览…";browse.Name="Browse";browse.SetBounds(738,129,116,36);browse.Anchor=AnchorStyles.Top|AnchorStyles.Right;Controls.Add(browse);
        browse.Click+=(s,e)=>{using(var d=new FolderBrowserDialog {Description="选择包含 This Way Madness Lies.exe 的游戏目录",ShowNewFolderButton=false,SelectedPath=Directory.Exists(directory.Text)?directory.Text:""})if(d.ShowDialog(this)==DialogResult.OK)directory.Text=d.SelectedPath;};
        consent.Text="我已阅读使用说明和四条版权／免责声明，并同意遵守。";consent.Name="AcceptNotices";consent.AutoSize=true;consent.SetBounds(26,180,820,30);Controls.Add(consent);
        risk.Text="兼容性未知时，允许在临时区尝试强制安装（输出校验失败仍会拒绝）";risk.Name="TryUnknown";risk.AutoSize=true;risk.Enabled=false;risk.SetBounds(26,216,820,30);Controls.Add(risk);
        var buttons=new[]{check,install,restore,export};var names=new[]{"检查兼容性","安装汉化","恢复原版","导出兼容日志"};var ids=new[]{"Check","Install","Restore","ExportLog"};
        for(int i=0;i<buttons.Length;i++){buttons[i].Text=names[i];buttons[i].Name=ids[i];buttons[i].SetBounds(26+i*210,264,196,42);Controls.Add(buttons[i]);}
        install.BackColor=Color.FromArgb(32,88,160);install.ForeColor=Color.White;install.FlatStyle=FlatStyle.Flat;
        status.Text="请选择游戏目录，然后检查兼容性。";status.Name="Status";status.AccessibleName="状态";status.SetBounds(26,324,828,40);status.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;Controls.Add(status);
        progress.SetBounds(26,366,828,8);progress.Anchor=AnchorStyles.Top|AnchorStyles.Left|AnchorStyles.Right;Controls.Add(progress);
        output.Name="CompatibilityLog";output.ReadOnly=true;output.BackColor=Color.White;output.SetBounds(26,392,828,202);output.Anchor=AnchorStyles.Top|AnchorStyles.Bottom|AnchorStyles.Left|AnchorStyles.Right;Controls.Add(output);
        check.Click+=(s,e)=>{string path=directory.Text;Run(()=>{var c=engine.Check(path);foreach(var line in c.Details)engine.Say(line);return new OperationResult {Success=true,State=c.State,Message=c.Summary,Detail=c};});};
        install.Click+=(s,e)=>{string path=directory.Text;bool accept=consent.Checked,attempt=risk.Checked;Run(()=>engine.Install(path,accept,attempt));};
        restore.Click+=(s,e)=>{string path=directory.Text;Run(()=>engine.Restore(path));};
        export.Click+=(s,e)=>{using(var d=new SaveFileDialog {Filter="文本日志|*.txt",FileName="TWML-CN-compatibility.txt"})if(d.ShowDialog(this)==DialogResult.OK)File.WriteAllLines(d.FileName,engine==null?new string[0]:engine.Log.ToArray(),new UTF8Encoding(false));};
        FormClosing+=(s,e)=>{if(busy){e.Cancel=true;status.Text="文件操作尚未结束，请稍候。";}};
        try { engine=new Engine(AppDomain.CurrentDomain.BaseDirectory);engine.Notify=x=>BeginInvoke((Action)(()=>{output.AppendText(x+Environment.NewLine);output.ScrollToCaret();})); }
        catch(Exception ex){status.Text="安装包无法使用："+ex.Message;check.Enabled=install.Enabled=restore.Enabled=false;}
    }
    void Run(Func<OperationResult> operation) {
        if(engine==null||busy)return;busy=true;directory.Enabled=browse.Enabled=check.Enabled=install.Enabled=restore.Enabled=export.Enabled=consent.Enabled=risk.Enabled=false;status.Text="正在处理，请稍候…";progress.Style=ProgressBarStyle.Marquee;
        ThreadPool.QueueUserWorkItem(_=>{
            OperationResult result;try{result=operation();}catch(Exception ex){result=new OperationResult {Success=false,State="Error",Message=ex.Message};engine.Say(ex.Message);}
            BeginInvoke((Action)(()=>{busy=false;directory.Enabled=browse.Enabled=check.Enabled=install.Enabled=restore.Enabled=export.Enabled=consent.Enabled=true;risk.Enabled=result.State=="Unknown";if(!risk.Enabled)risk.Checked=false;progress.Style=ProgressBarStyle.Blocks;status.Text=result.Message;output.AppendText(result.Message+Environment.NewLine);}));
        });
    }
}
public static class Program {
    [STAThread] public static int Main(string[] args) {
        if(args.Length==0||(args.Length==2&&args[0]=="--gui-path")) { Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);Application.Run(new InstallerForm(args.Length==2?args[1]:null));return 0; }
        string report=null;
        for(int i=0;i<args.Length-1;i++) if(args[i]=="--report")report=args[i+1];
        try {
            if(args.Length<2)throw new IOException("用法：--check/--install/--restore 游戏目录 [--accept-notices] [--try-unknown] [--report 路径]");
            var engine=new Engine(AppDomain.CurrentDomain.BaseDirectory);OperationResult result;
            switch(args[0]) {
                case "--check":var c=engine.Check(args[1]);result=new OperationResult {Success=true,Action="check",State=c.State,Message=c.Summary,Detail=c};break;
                case "--install":result=engine.Install(args[1],args.Contains("--accept-notices"),args.Contains("--try-unknown"));break;
                case "--restore":result=engine.Restore(args[1]);break;
                default:throw new IOException("未知操作。");
            }
            if(report!=null)Engine.Report(report,new {Result=result,Log=engine.Log});return 0;
        } catch(Exception ex) { if(report!=null)Engine.Report(report,new {Result=new OperationResult {Success=false,Action=args[0],State="Error",Message=ex.Message}});return 2; }
    }
}
}
