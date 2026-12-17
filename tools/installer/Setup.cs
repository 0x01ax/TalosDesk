// Talos Desk 的自解压安装器。
//
// 用系统自带的 .NET Framework 4.x 编译(工程里没有 MSVC,也没有 Inno Setup),
// 所以目标机只要装了 Windows 就能直接跑,不需要预装 .NET 10。
// 载荷是一个 zip,构建脚本会把它拼在 exe 末尾,最后 8 字节记长度:
//     [安装器 exe][载荷 zip][8 字节 little-endian 长度]
// 安装动作:解到 %LOCALAPPDATA%\Programs\TalosDesk,建快捷方式和卸载项,然后启动。
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Setup
{
    private const string AppName = "Talos Desk";
    private const string Version = "__VERSION__";
    private const string PayloadMark = "TALOSDESKPAYLOAD";
    private const string ExeName = "__EXENAME__";
    private const string UninstallName = "uninstall.cmd";
    private const string IconName = "TalosDesk.ico";

    private static readonly string InstallDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.Combine("Programs", "TalosDesk"));

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var form = BuildForm();
        var done = 0;
        Exception failure = null;

        var worker = new Thread(delegate()
        {
            try { Install(form); }
            catch (Exception ex) { failure = ex; }
            finally { done = 1; }
        });
        worker.IsBackground = true;
        worker.Start();

        // 装完之前一直刷新窗口,进度条才不会假死
        while (done == 0)
        {
            Application.DoEvents();
            Thread.Sleep(40);
        }

        if (failure != null)
        {
            form.Close();
            MessageBox.Show("安装失败:" + Environment.NewLine + failure.Message,
                AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        form.Close();
        Process.Start(Path.Combine(InstallDir, ExeName));
        return 0;
    }

    private static Form BuildForm()
    {
        var form = new Form();
        form.Text = AppName + " 安装程序";
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.StartPosition = FormStartPosition.CenterScreen;
        form.MaximizeBox = false;
        form.MinimizeBox = false;
        form.ClientSize = new System.Drawing.Size(430, 110);
        form.BackColor = System.Drawing.Color.FromArgb(32, 34, 38);
        form.ForeColor = System.Drawing.Color.FromArgb(226, 228, 232);
        form.Font = new System.Drawing.Font("Microsoft YaHei UI", 9f);
        try { form.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch (Exception) { }

        var label = new Label();
        label.Text = "正在安装 " + AppName + " " + Version;
        label.AutoSize = true;
        label.Location = new System.Drawing.Point(20, 22);
        form.Controls.Add(label);

        var bar = new ProgressBar();
        bar.Location = new System.Drawing.Point(22, 54);
        bar.Size = new System.Drawing.Size(386, 8);
        bar.Style = ProgressBarStyle.Marquee;
        bar.MarqueeAnimationSpeed = 30;
        form.Controls.Add(bar);

        return form;
    }

    private static void Install(Form form)
    {
        var zip = ReadPayload();
        StopRunning();

        // 覆盖安装:旧目录先清掉,文件被占用时多试几次
        for (var i = 0; ; i++)
        {
            try
            {
                if (Directory.Exists(InstallDir)) Directory.Delete(InstallDir, true);
                break;
            }
            catch (IOException)
            {
                if (i >= 5) throw;
                Thread.Sleep(300);
            }
        }
        Directory.CreateDirectory(InstallDir);

        var files = 0;
        using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                var target = Path.Combine(InstallDir, entry.FullName.Replace('/', '\\'));
                if (entry.Name.Length == 0)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using (var input = entry.Open())
                using (var output = File.Create(target)) input.CopyTo(output);
                files++;

                if (files % 20 == 0) Application.DoEvents();
            }
        }

        File.WriteAllText(Path.Combine(InstallDir, "version.txt"), Version + Environment.NewLine);

        var exe = Path.Combine(InstallDir, ExeName);
        // 图标单独落一份,文件名带版本号:快捷方式直接引它,换了新图标也不会
        // 撞上系统图标缓存里同一路径的旧图(覆盖安装 exe 时缓存常常不刷新)。
        var icon = Path.Combine(InstallDir, "TalosDesk-" + Version + ".ico");
        var payloadIcon = Path.Combine(InstallDir, IconName);
        if (File.Exists(payloadIcon)) File.Move(payloadIcon, icon);
        var iconLocation = (File.Exists(icon) ? icon : exe) + ",0";

        var desktopLink = Path.Combine(DesktopDir(), AppName + ".lnk");
        Shortcut(desktopLink, exe, InstallDir, iconLocation);

        var programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppName);
        Directory.CreateDirectory(programs);
        var programsLink = Path.Combine(programs, AppName + ".lnk");
        Shortcut(programsLink, exe, InstallDir, iconLocation);

        NotifyShell(desktopLink, programsLink);
        Register(TotalSize(InstallDir), iconLocation);
        form.Refresh();
    }

    /// <summary>取出拼在 exe 尾部的 zip。末尾 8 字节是长度,前面紧跟标记,标记前面再是数据。</summary>
    private static byte[] ReadPayload()
    {
        var bytes = File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
        var length = BitConverter.ToInt64(bytes, bytes.Length - 8);
        var start = bytes.Length - 8 - length;
        var markLength = System.Text.Encoding.ASCII.GetByteCount(PayloadMark);
        var markStart = (int)(start - markLength);

        if (markStart < 0 ||
            System.Text.Encoding.ASCII.GetString(bytes, markStart, markLength) != PayloadMark)
            throw new InvalidDataException("安装包不完整,请重新下载。");

        var zip = new byte[length];
        Buffer.BlockCopy(bytes, (int)start, zip, 0, (int)length);
        return zip;
    }

    private static void StopRunning()
    {
        // 新旧壳进程名不同(旧 WPF 为 TalosDesk,现在为 TalosDesk.Avalonia),一并收掉
        foreach (var name in new[] { "TalosDesk", "TalosDesk.Avalonia" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
                catch (Exception)
                {
                    // 进程可能已经退出,或者不是我们能动的那一个
                }
            }
        }
    }

    private static string DesktopDir()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    }

    private static void Shortcut(string linkPath, string target, string workDir, string iconLocation)
    {
        // 旧快捷方式先删掉再重建,让外壳把它当成新文件重新取图标
        try { if (File.Exists(linkPath)) File.Delete(linkPath); }
        catch (IOException) { }

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;

        var shell = Activator.CreateInstance(shellType);
        var link = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
            new object[] { linkPath });
        var linkType = link.GetType();
        linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { target });
        linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { workDir });
        linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { iconLocation });
        linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, new object[0]);
    }

    private const int SHCNE_ASSOCCHANGED = 0x08000000;
    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_PATHW = 0x0005;
    private const uint SHCNF_IDLIST = 0x0000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, string item2);

    private static void NotifyShell(params string[] linkPaths)
    {
        // 通知外壳这些快捷方式变了,再广播一次关联变化,桌面/开始菜单才会立刻重取图标
        try
        {
            foreach (var path in linkPaths)
                SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, path, null);
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, null, null);
        }
        catch (Exception)
        {
            // 刷新失败不影响安装结果,重启资源管理器后自然恢复
        }
    }

    private static void Register(int sizeKb, string displayIcon)
    {
        using (var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TalosDesk"))
        {
            key.SetValue("DisplayName", AppName);
            key.SetValue("DisplayVersion", Version);
            key.SetValue("Publisher", "Talos");
            key.SetValue("DisplayIcon", displayIcon);
            key.SetValue("InstallLocation", InstallDir);
            key.SetValue("UninstallString", "\"" + Path.Combine(InstallDir, UninstallName) + "\"");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            if (sizeKb > 0) key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
        }
    }

    private static int TotalSize(string dir)
    {
        long total = 0;
        foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch (IOException) { }
        }
        return (int)(total / 1024);
    }
}
