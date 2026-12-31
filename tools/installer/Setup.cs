// Talos Desk 的自解压安装器。
//
// 用系统自带的 .NET Framework 4.x 编译(工程里没有 MSVC,也没有 Inno Setup),
// 所以目标机只要装了 Windows 就能直接跑,不需要预装 .NET 10。
// 载荷是一个 zip,构建脚本会把它拼在 exe 末尾,尾部是标记加 8 字节长度:
//     [安装器 exe][TALOSDESKPAYLOAD 标记][载荷 zip][8 字节 little-endian 长度]
// 签名后的 exe 末尾还会追加 Authenticode 证书表(前面可能有 0~7 字节对齐填充),
// 所以读取载荷要按 PE 安全目录避开证书表,不能直接看文件末尾。
// 安装动作:解到 %LOCALAPPDATA%\Programs\TalosDesk,建快捷方式和卸载项,然后启动。
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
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
        TryInstallService(exe);
        form.Refresh();
    }

    // 服务以 LocalSystem 常驻：RDP 断开后才能把会话切回物理控制台；Win10 家庭版无 RDP 服务端时服务同样可用。
    // 安装或授权被取消不阻断安装完成，界面手动开启协助时还会再尝试一次，或回退进程内共享。
    private const string ServiceName = "TalosDeskTalosLink";
    private const string InstallServiceSwitch = "--install-service";

    private static bool IsElevated()
    {
        try
        {
            var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception) { return false; }
    }

    private static void TryInstallService(string exe)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = InstallServiceSwitch,
                UseShellExecute = !IsElevated(),
                CreateNoWindow = IsElevated(),
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            if (psi.UseShellExecute) psi.Verb = "runas";
            using (var proc = Process.Start(psi))
            {
                if (proc == null) return;
                var waitMs = psi.UseShellExecute ? 120000 : 45000;
                if (!proc.WaitForExit(waitMs))
                {
                    try { proc.Kill(); } catch (Exception) { }
                }
            }
        }
        catch (Win32Exception ex)
        {
            // 1223 = 用户取消 UAC，安装结果仍然有效。
            Debug.WriteLine("TalosLink service install skipped: " + ex.Message);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("TalosLink service install failed: " + ex.Message);
        }
    }

    private static void StopService()
    {
        if (QueryServiceState() != 4) return; // 4 = SERVICE_RUNNING
        RunScStop(false);
        if (QueryServiceState() == 4 && !IsElevated()) RunScStop(true);
        for (var i = 0; i < 40 && QueryServiceState() != 1; i++) Thread.Sleep(200);
    }

    private static void RunScStop(bool elevate)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = "stop " + ServiceName,
                UseShellExecute = elevate,
                CreateNoWindow = !elevate,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            if (elevate) psi.Verb = "runas";
            using (var proc = Process.Start(psi))
            {
                if (proc != null) proc.WaitForExit(elevate ? 60000 : 10000);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Stop TalosLink service failed: " + ex.Message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string machineName, string databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceStatus", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    private static uint QueryServiceState()
    {
        var scm = OpenSCManagerW(null, null, 1);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            var service = OpenServiceW(scm, ServiceName, 4);
            if (service == IntPtr.Zero) return 0;
            try
            {
                ServiceStatus status;
                return QueryServiceStatus(service, out status) ? status.CurrentState : 0;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>
    /// 取出拼在 exe 尾部的 zip。数据末尾是 8 字节长度,往前是标记,再往前是 zip 数据。
    /// 未签名时数据末尾就是文件末尾;签名后末尾跟着证书表与 0~7 字节对齐填充,
    /// 要从证书表起点逐个回退尝试。
    /// </summary>
    private static byte[] ReadPayload()
    {
        var bytes = File.ReadAllBytes(Assembly.GetExecutingAssembly().Location);
        var dataEnd = bytes.Length;
        var certOffset = CertTableOffset(bytes);
        if (certOffset > 0 && certOffset <= bytes.Length) dataEnd = certOffset;

        var markLength = System.Text.Encoding.ASCII.GetByteCount(PayloadMark);
        for (var pad = 0; pad <= 7; pad++)
        {
            var end = dataEnd - pad;
            if (end < 8 + markLength) break;
            var length = BitConverter.ToInt64(bytes, end - 8);
            if (length <= 0 || length > end - 8 - markLength) continue;
            var start = end - 8 - (int)length;
            var markStart = start - markLength;
            if (markStart < 0) continue;
            if (System.Text.Encoding.ASCII.GetString(bytes, markStart, markLength) != PayloadMark) continue;

            var zip = new byte[length];
            Buffer.BlockCopy(bytes, start, zip, 0, (int)length);
            return zip;
        }

        throw new InvalidDataException("安装包不完整,请重新下载。");
    }

    /// <summary>读 PE 安全目录(证书表)的文件偏移;未签名或结构异常时返回 0。</summary>
    private static int CertTableOffset(byte[] bytes)
    {
        try
        {
            if (bytes.Length < 0x40) return 0;
            var pe = BitConverter.ToInt32(bytes, 0x3C);
            if (pe <= 0 || pe + 24 + 96 > bytes.Length) return 0;
            if (bytes[pe] != (byte)'P' || bytes[pe + 1] != (byte)'E' ||
                bytes[pe + 2] != 0 || bytes[pe + 3] != 0) return 0;
            var optional = pe + 24;
            var magic = BitConverter.ToUInt16(bytes, optional);
            // 数据目录:PE32 在可选头 +96,PE32+ 在 +112;安全目录是第 5 项(索引 4)。
            var dataDirs = magic == 0x20B ? optional + 112 : magic == 0x10B ? optional + 96 : 0;
            if (dataDirs == 0 || dataDirs + 5 * 8 > bytes.Length) return 0;
            var count = BitConverter.ToUInt32(bytes, dataDirs - 4);
            if (count <= 4) return 0;
            var offset = BitConverter.ToUInt32(bytes, dataDirs + 4 * 8);
            var size = BitConverter.ToUInt32(bytes, dataDirs + 4 * 8 + 4);
            if (offset == 0 || size < 8 || (long)offset + size > bytes.Length) return 0;
            return offset > int.MaxValue ? 0 : (int)offset;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static void StopRunning()
    {
        // 先停服务再杀进程：服务配置了失败 5 秒自动拉起，不先 sc stop 会在覆盖解压时把新删掉的 exe 又拉起来锁住目录。
        StopService();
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
