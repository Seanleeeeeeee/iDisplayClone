using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace iDisplaySender
{
    /// <summary>
    /// 自动把接收端变成 Windows 的「真正扩展显示器」：
    /// 1) 已存在主屏之外的显示器（物理或虚拟）时直接使用；
    /// 2) 否则以管理员权限一次性安装内置签名虚拟显示驱动（MttVDD / IddCx），
    ///    创建 Root\MttVDD 设备，并把该虚拟显示器放到主屏右侧、启用为扩展桌面。
    /// 用户选择「扩展」模式时自动完成，无需手动安装或点额外按钮。
    /// </summary>
    internal static class VirtualDisplayManager
    {
        public const string SetupArg = "--setup-virtual-display";
        private static readonly Guid DevClassDisplay = new Guid("4D36E968-E325-11CE-BFC1-08002BE10318");
        private static readonly object SetupLock = new object();
        private static string _lastStatus = "";

        private static string StatusFile
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "iDisplayClone");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return Path.Combine(dir, "virtual_display_setup.txt");
            }
        }

        /// <summary>主屏右侧的第一块独立显示器（物理或虚拟），不存在则 null。</summary>
        public static Screen FindExtendScreen()
        {
            Screen primary = Screen.PrimaryScreen;
            if (primary == null) return null;
            int edge = primary.Bounds.Right;
            Screen best = null;
            foreach (Screen s in Screen.AllScreens)
            {
                if (s.Primary || s.Bounds.Width < 64 || s.Bounds.Height < 64) continue;
                if (s.Bounds.Left >= edge - 4 && s.Bounds.Right > edge + 4)
                {
                    if (best == null || s.Bounds.Left < best.Bounds.Left) best = s;
                }
            }
            return best;
        }

        /// <summary>判断某个显示器是否为虚拟显示驱动创建的显示器（熄屏时应跳过，避免接收端黑屏）。</summary>
        public static bool IsVirtualMonitor(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName)) return false;
            try
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = (uint)Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (!EnumDisplayDevices(deviceName, 0, ref dd, 0)) return false;
                string id = dd.DeviceID ?? "";
                return id.IndexOf("MTTVDD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       id.IndexOf(@"ROOT\PARSEC", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       id.IndexOf(@"ROOT\DISPLAY", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        /// <summary>任意一块主屏之外的显示器。</summary>
        public static Screen FindAnySecondaryScreen()
        {
            foreach (Screen s in Screen.AllScreens)
                if (!s.Primary && s.Bounds.Width >= 64 && s.Bounds.Height >= 64) return s;
            return null;
        }

        /// <summary>扩展模式首选目标：主屏右侧独立显示器，否则其他位置的副屏。</summary>
        public static Screen FindTargetScreen()
        {
            return FindExtendScreen() ?? FindAnySecondaryScreen();
        }

        public static string LastStatus { get { return _lastStatus; } }

        /// <summary>主进程持续保活 Parsec VDD 虚拟屏，避免提权安装子进程退出后虚拟显示器被自动拔出。</summary>
        public static void EnsureKeepAlive()
        {
            try { ParsecVddClient.StartKeepAlive(); } catch { }
        }

        /// <summary>离开「扩展」模式时拔出虚拟扩展屏，避免「仅电脑屏幕」把主屏+虚拟屏一起投出去。</summary>
        public static void RemoveExtendDisplay(Action<string> log = null)
        {
            try { ParsecVddClient.Deactivate(log); } catch (Exception ex) { if (log != null) log("拔出虚拟扩展屏异常: " + ex.Message); }
            for (int i = 0; i < 15; i++)
            {
                bool virtualLeft = false;
                foreach (Screen s in Screen.AllScreens)
                    if (IsVirtualMonitor(s.DeviceName)) { virtualLeft = true; break; }
                if (!virtualLeft) break;
                Thread.Sleep(200);
            }
        }

        /// <summary>
        /// 确保扩展桌面就绪（可在后台线程调用）。返回当前可用的扩展显示器，失败时返回 null。
        /// </summary>
        public static Screen EnsureExtendDisplay(Action<string> log, int clientW, int clientH)
        {
            Screen existing = FindTargetScreen();
            if (existing != null)
            {
                EnsureKeepAlive();
                _lastStatus = "已存在扩展显示器 " + existing.Bounds.Width + "x" + existing.Bounds.Height;
                return existing;
            }

            lock (SetupLock)
            {
                existing = FindTargetScreen();
                if (existing != null) return existing;

                if (IsElevated())
                {
                    RunSetup(log ?? AppLog.Write, clientW, clientH);
                }
                else
                {
                    string status = StatusFile;
                    try { if (File.Exists(status)) File.Delete(status); } catch { }
                    string exe = Application.ExecutablePath;
                    try
                    {
                        ProcessStartInfo psi = new ProcessStartInfo(exe, SetupArg + " " + clientW + " " + clientH);
                        psi.Verb = "runas"; // 仅首次安装虚拟显示驱动时弹出一次 UAC
                        psi.UseShellExecute = true;
                        Process p = Process.Start(psi);
                        if (log != null) log("正在自动创建 Windows 虚拟扩展屏（请在 UAC 弹窗中点击「是」）...");
                        if (p != null && !p.WaitForExit(60000))
                        {
                            if (log != null) log("虚拟扩展屏安装等待超时，请检查 UAC 弹窗");
                        }
                    }
                    catch (Exception ex)
                    {
                        _lastStatus = "无法启动虚拟扩展屏安装: " + ex.Message;
                        if (log != null) log(_lastStatus);
                        return null;
                    }
                    if (File.Exists(status))
                    {
                        try { _lastStatus = File.ReadAllText(status, Encoding.UTF8).Trim(); }
                        catch { }
                        if (log != null) log("虚拟扩展屏安装结果: " + _lastStatus);
                    }
                }
                // 提权安装子进程即将退出：主进程立即接管 Parsec VDD 保活，否则虚拟屏会在 ~1 秒内自动拔出
                EnsureKeepAlive();

                // 等待 Windows 完成显示拓扑切换
                for (int i = 0; i < 20; i++)
                {
                    EnsureKeepAlive();
                    Screen found = FindTargetScreen();
                    if (found != null) return found;
                    Thread.Sleep(250);
                }
                return FindTargetScreen();
            }
        }

        /// <summary>启动时尽力放行 TCP 入站（跨网手动 IP 连接所需）；非管理员时静默跳过，提权安装驱动时会再次添加。</summary>
        public static void EnsureFirewallRule(int port)
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    string rule = "iDisplayClone TCP " + port;
                    RunNetsh("advfirewall firewall delete rule name=\"" + rule + "\"");
                    ProcessStartInfo psi = new ProcessStartInfo("netsh.exe",
                        "advfirewall firewall add rule name=\"" + rule +
                        "\" dir=in action=allow protocol=TCP localport=" + port);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    using (Process p = Process.Start(psi))
                    {
                        if (p == null) return;
                        p.StandardOutput.ReadToEnd();
                        p.StandardError.ReadToEnd();
                        p.WaitForExit(5000);
                    }
                }
                catch { }
            });
        }

        private static void RunNetsh(string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("netsh.exe", args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return;
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    p.WaitForExit(5000);
                }
            }
            catch { }
        }

        private static bool IsElevated()
        {
            try
            {
                using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    var principal = new System.Security.Principal.WindowsPrincipal(id);
                    return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        /// <summary>以管理员身份运行的一次性静默安装流程。</summary>
        public static void RunSetup(Action<string> log, int clientW, int clientH)
        {
            string result = "FAIL|未知错误";
            bool elevated = IsElevated();
            log("虚拟显示安装进程: " + (Environment.Is64BitProcess ? "64-bit" : "32-bit") +
                " · 管理员=" + elevated);
            if (!elevated)
                throw new UnauthorizedAccessException("安装虚拟显示驱动需要管理员权限（请在 UAC 弹窗点击「是」）");
            if (!Environment.Is64BitProcess)
                throw new InvalidOperationException("创建虚拟显示设备需要 64 位进程（32 位进程会返回 ERROR_IN_WOW64），请以 64 位方式启动 iDisplaySender.exe");
            try
            {
                // 允许跨网段手动 IP 直连 TCP 端口（Win10 防火墙默认阻止入站）；先删旧规则避免重复堆积
                int tcpPort = AppSettings.Load().TcpPort;
                string fwRule = "iDisplayClone TCP " + tcpPort;
                RunNetsh("advfirewall firewall delete rule name=\"" + fwRule + "\"");
                RunProcess("netsh.exe", "advfirewall firewall add rule name=\"" + fwRule +
                           "\" dir=in action=allow protocol=TCP localport=" + tcpPort, 10000);
                log("已放行 TCP " + tcpPort + " 入站（跨网手动 IP 连接所需）");

                string pf64 = Environment.GetEnvironmentVariable("ProgramW6432");
                if (string.IsNullOrEmpty(pf64)) pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string dst = Path.Combine(pf64, "iDisplayClone", "VirtualDisplay");
                if (!Directory.Exists(dst)) Directory.CreateDirectory(dst);

                // 首选 WHQL 签名的 Parsec VDD 0.41（UMDF 2.15 + IddCx 1.2，Win10 全版本兼容，
                // 由 IOCTL 主动插屏并保活）；失败时再尝试 0.45，最后回退 MttVDD
                string parsecResult = TryParsecVdd(dst, log, clientW, clientH, "parsec041", "Parsec041");
                if (string.IsNullOrEmpty(parsecResult))
                    parsecResult = TryParsecVdd(dst, log, clientW, clientH, "parsec", "Parsec045");
                if (!string.IsNullOrEmpty(parsecResult))
                {
                    _lastStatus = parsecResult;
                    try { File.WriteAllText(StatusFile, parsecResult, Encoding.UTF8); } catch { }
                    return;
                }
                log("Parsec VDD 未就绪，回退 MttVDD 流程...");

                string inf = LocateDriverDir();
                if (string.IsNullOrEmpty(inf) || !File.Exists(Path.Combine(inf, "MttVDD.inf")))
                    throw new FileNotFoundException("未找到虚拟显示驱动文件 MttVDD.inf");

                foreach (string f in Directory.GetFiles(inf))
                {
                    try { File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true); } catch { }
                }
                string dstInf = Path.Combine(dst, "MttVDD.inf");
                log("虚拟显示驱动目录: " + dst);

                string pnputil = FindPnpUtil();
                if (string.IsNullOrEmpty(pnputil)) throw new FileNotFoundException("未找到 64 位 pnputil.exe");

                // 驱动配置必须放在驱动能读到的位置；否则不会按接收端比例枚举显示器
                InstallDriverSettings(dst, clientW, clientH, log);

                // 若系统装的是新版本（如 26.12.3 依赖 d3d12 / IddCx 1.11，Win10 上会 0xC00000E5），
                // 必须先卸载旧驱动包再安装随包的 Win10 兼容版本，否则 pnputil 不会自动降级。
                string umdfDll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                                              "drivers", "UMDF", "MttVDD.dll");
                string bundledDll = Path.Combine(dst, "MttVDD.dll");
                bool needUpdate = !File.Exists(umdfDll) || !File.Exists(bundledDll) ||
                                  new FileInfo(umdfDll).Length != new FileInfo(bundledDll).Length;
                if (needUpdate)
                {
                    string oldOem = FindPublishedMttVddInf(pnputil);
                    if (!string.IsNullOrEmpty(oldOem))
                    {
                        int delHr = RunProcess(pnputil, "/delete-driver " + oldOem + " /uninstall /force", 30000);
                        log("卸载旧虚拟显示驱动 " + oldOem + " 返回 " + delHr);
                    }
                    Thread.Sleep(500);
                }

                int addHr = RunProcess(pnputil, "/add-driver \"" + dstInf + "\" /install", 30000);
                log("pnputil /add-driver 返回 " + addHr + "（已存在驱动包时也会返回 5，继续创建设备）");
                if (addHr == -2) throw new TimeoutException("pnputil 安装驱动超时");

                if (!HasRootDevice())
                {
                    int devHr = CreateRootDevice(dstInf);
                    log("创建 Root\\MttVDD 设备返回 " + devHr + DescribeWin32Error(devHr));
                    if (devHr != 0)
                    {
                        throw new InvalidOperationException("创建虚拟显示设备失败 (Win32=" + devHr +
                            DescribeWin32Error(devHr) + ")");
                    }
                    Thread.Sleep(1500); // 等 UMDF 设备完成首次初始化
                }
                else
                {
                    log("Root\\MttVDD 设备已存在");
                    if (needUpdate)
                    {
                        // 强制把已有设备重新绑定到刚降级的驱动版本
                        bool reboot;
                        if (UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, "Root\\MttVDD", dstInf,
                                                              INSTALLFLAG_FORCE, out reboot))
                            log("已将 Root\\MttVDD 重新绑定到 Win10 兼容驱动");
                    }
                }

                // 关键：先禁用再启用 Root\MTTVDD，强制 UMDF 驱动重新执行 EvtDeviceStart ->
                // IddCxMonitorArrival。仅 pnputil /add-driver 或 /restart-device 时，Windows
                // 常只枚举出适配器与分辨率模式，但 targetAvailable=0（无监视器到达桌面），
                // 表现为「扩展投屏黑屏」。
                RunProcess(pnputil, "/disable-device \"ROOT\\MTTVDD\\0000\"", 20000);
                Thread.Sleep(600);
                int enHr = RunProcess(pnputil, "/enable-device \"ROOT\\MTTVDD\\0000\"", 30000);
                log("重新启用 Root\\MTTVDD 设备返回 " + enHr);
                string adapter = FindVirtualAdapter();
                log("MttVDD 显示适配器: " + (adapter ?? "尚未枚举"));

                // 等待 IddCx 报告监视器可用（targetAvailable=1）
                for (int i = 0; i < 40; i++)
                {
                    if (HasAvailableVirtualTarget()) break;
                    Thread.Sleep(250);
                }
                log("IddCx 虚拟监视器目标: " + (HasAvailableVirtualTarget() ? "已到达" : "未到达（需重启 WUDFRd）"));

                if (string.IsNullOrEmpty(adapter) || !HasAvailableVirtualTarget())
                {
                    // WUDFRd 反射器加载失败时，所有 UMDF 虚拟显示驱动都无法枚举；
                    // 以管理员身份重启反射器服务再重新触发设备枚举。
                    log("UMDF 反射器未枚举出虚拟显示目标，尝试重启 WUDFRd 服务...");
                    RunProcess("sc.exe", "stop WUDFRd", 10000);
                    RunProcess("sc.exe", "start WUDFRd", 10000);
                    Thread.Sleep(1500);
                    RunProcess(pnputil, "/disable-device \"ROOT\\MTTVDD\\0000\"", 20000);
                    RunProcess(pnputil, "/enable-device \"ROOT\\MTTVDD\\0000\"", 30000);
                    for (int i = 0; i < 40; i++)
                    {
                        if (HasAvailableVirtualTarget()) break;
                        Thread.Sleep(250);
                    }
                    adapter = FindVirtualAdapter();
                    log("重启 WUDFRd 后 MttVDD 显示适配器: " + (adapter ?? "尚未枚举") +
                        "，目标: " + (HasAvailableVirtualTarget() ? "已到达" : "未到达"));
                }

                // 优先用现代 DisplayConfig API 把虚拟目标激活为主屏右侧的扩展桌面
                int dcHr = ActivateVirtualDisplay(clientW, clientH);
                log("DisplayConfig 激活虚拟扩展屏返回 " + dcHr);
                if (FindTargetScreen() == null)
                {
                    int cfgHr = ConfigureExtendTopology(clientW, clientH);
                    log("配置扩展桌面拓扑(ChangeDisplaySettingsEx)返回 " + cfgHr);
                }
                Screen s = FindTargetScreen();
                result = s != null
                    ? "OK|虚拟扩展屏已就绪 " + s.Bounds.Width + "x" + s.Bounds.Height + " @" + s.Bounds.X + "," + s.Bounds.Y
                    : "FAIL|驱动已安装但 Windows 尚未枚举出扩展显示器（" + DiagnoseWudfFailure(adapter, dcHr) +
                      "）；请重启电脑后重选「扩展」";
            }
            catch (Exception ex)
            {
                result = "FAIL|" + ex.GetType().Name + ": " + ex.Message;
                log("虚拟扩展屏安装失败: " + ex.Message);
            }
            _lastStatus = result;
            try { File.WriteAllText(StatusFile, result, Encoding.UTF8); } catch { }
        }

        /// <summary>尝试用 Parsec VDD 创建真实 Windows 扩展桌面；成功返回 OK 状态串，否则 null。</summary>
        private static string TryParsecVdd(string dst, Action<string> log, int clientW, int clientH,
                                           string assetDir, string installedDir)
        {
            string src = LocateParsecDriverDir(assetDir);
            if (string.IsNullOrEmpty(src)) return null;
            try
            {
                string dir = Path.Combine(dst, installedDir);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                foreach (string f in Directory.GetFiles(src))
                {
                    try { File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true); } catch { }
                }
                log("Parsec VDD 驱动目录: " + dir);
                if (!ParsecVddClient.InstallAndActivate(dir, log, clientW, clientH)) return null;
                for (int i = 0; i < 40; i++)
                {
                    if (FindTargetScreen() != null) break;
                    Thread.Sleep(250);
                }
                Screen s = FindTargetScreen();
                if (s == null)
                {
                    int dcHr = ActivateVirtualDisplay(clientW, clientH);
                    log("Parsec VDD DisplayConfig 激活返回 " + dcHr);
                    s = FindTargetScreen();
                }
                if (s == null)
                {
                    int cfgHr = ConfigureExtendTopology(clientW, clientH);
                    log("Parsec VDD 配置扩展桌面拓扑返回 " + cfgHr);
                    s = FindTargetScreen();
                }
                if (s != null)
                {
                    string status = "OK|Parsec 虚拟扩展屏已就绪 " + s.Bounds.Width + "x" + s.Bounds.Height +
                                    " @" + s.Bounds.X + "," + s.Bounds.Y;
                    log(status);
                    return status;
                }
                log("Parsec VDD 已插屏但 Windows 尚未枚举出副屏");
            }
            catch (Exception ex) { log("Parsec VDD 安装异常: " + ex.Message); }
            return null;
        }

        private static string LocateParsecDriverDir(string assetDir)
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 8 && dir != null; i++)
            {
                string[] candidates = new string[] {
                    Path.Combine(dir, "VirtualDisplay", assetDir),
                    Path.Combine(dir, "assets", "virtual-display", assetDir),
                    Path.Combine(dir, "windows", "iDisplaySender", "bin", "Release", "VirtualDisplay", assetDir)
                };
                foreach (string c in candidates)
                    if (File.Exists(Path.Combine(c, "mm.inf")) &&
                        (File.Exists(Path.Combine(c, "devcon.exe")) || File.Exists(Path.Combine(c, "nefconw.exe"))))
                        return c;
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
            }
            return null;
        }

        /// <summary>把 vdd_settings.xml 写到驱动实际读取的目录，并按接收端屏幕比例补充分辨率。</summary>
        private static void InstallDriverSettings(string driverDir, int clientW, int clientH, Action<string> log)
        {
            try
            {
                string src = Path.Combine(driverDir, "vdd_settings.xml");
                if (!File.Exists(src)) return;
                string xml = File.ReadAllText(src, Encoding.UTF8);
                // 驱动按注册表 VDDPATH 查找；未设置时读取 %SystemRoot%\System32\drivers\UMDF
                string umdfDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                                              "drivers", "UMDF");
                string customDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                                                "VirtualDisplayDriver");
                foreach (string dir in new string[] { umdfDir, customDir })
                {
                    try
                    {
                        if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        File.Copy(src, Path.Combine(dir, "vdd_settings.xml"), true);
                    }
                    catch (Exception ex) { log("写入虚拟显示配置到 " + dir + " 失败: " + ex.Message); }
                }
                try
                {
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(
                        @"SOFTWARE\MikeTheTech\VirtualDisplayDriver"))
                    {
                        if (key != null) key.SetValue("VDDPATH", umdfDir, Microsoft.Win32.RegistryValueKind.String);
                    }
                }
                catch { }
                log("虚拟显示配置已就绪: " + umdfDir + "\\vdd_settings.xml（接收端 " +
                    clientW + "x" + clientH + "）");
            }
            catch (Exception ex) { log("配置虚拟显示失败: " + ex.Message); }
        }

        /// <summary>从 pnputil /enum-drivers 找出已发布的 MttVDD 驱动包名称（如 oem76.inf）。</summary>
        private static string FindPublishedMttVddInf(string pnputil)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(pnputil, "/enum-drivers");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return null;
                    string output = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(10000);
                    string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        string line = lines[i].Trim();
                        if (line.IndexOf("mttvdd.inf", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        for (int j = Math.Max(0, i - 4); j <= Math.Min(lines.Length - 1, i + 3); j++)
                        {
                            string cand = lines[j].Trim();
                            int pos = cand.IndexOf("oem", StringComparison.OrdinalIgnoreCase);
                            if (pos >= 0 && cand.IndexOf(".inf", pos, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                string name = cand.Substring(pos);
                                int end = name.IndexOfAny(new char[] { ' ', '\t', ':' });
                                if (end > 0) name = name.Substring(0, end);
                                if (name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)) return name;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string DescribeWin32Error(int code)
        {
            switch (code)
            {
                case unchecked((int)0xE0000235): return " / ERROR_IN_WOW64（32 位进程不能创建虚拟显示设备）";
                case 5: return " / ERROR_ACCESS_DENIED（未获得管理员权限）";
                case 2: return " / ERROR_FILE_NOT_FOUND（驱动文件缺失）";
                case 87: return " / ERROR_INVALID_PARAMETER（硬件 ID 或 INF 不匹配）";
                default: return "";
            }
        }

        /// <summary>从系统 PnP 事件定位虚拟显示枚举失败原因（区分系统 UMDF 反射器故障与单个驱动故障）。</summary>
        private static string DiagnoseWudfFailure(string adapter, int cfgHr)
        {
            try
            {
                using (EventLog sys = new EventLog("System"))
                {
                    for (int i = sys.Entries.Count - 1; i >= Math.Max(0, sys.Entries.Count - 200); i--)
                    {
                        EventLogEntry e = sys.Entries[i];
                        if (e.EventID != 219 || e.TimeGenerated < DateTime.Now.AddMinutes(-10)) continue;
                        string msg = e.Message ?? "";
                        if (msg.IndexOf("WudfRd", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (msg.IndexOf("0xC00000E5", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            msg.IndexOf("3221226341", StringComparison.Ordinal) >= 0)
                            return "虚拟显示驱动未能加载 0xC00000E5（通常是驱动版本要求高于本机 UMDF/IddCx，需随包 Win10 兼容版本）";
                        return "系统 UMDF 反射器 WUDFRd 加载失败：" + msg.Replace("\r", " ").Replace("\n", " ");
                    }
                }
            }
            catch { }
            return "适配器=" + (adapter ?? "无") + "，拓扑返回=" + cfgHr;
        }

        private static string FindPnpUtil()
        {
            string[] candidates = new string[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative", "pnputil.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "pnputil.exe")
            };
            foreach (string c in candidates) if (File.Exists(c)) return c;
            return null;
        }

        private static string LocateDriverDir()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 8 && dir != null; i++)
            {
                string[] candidates = new string[] {
                    Path.Combine(dir, "VirtualDisplay"),
                    Path.Combine(dir, "assets", "virtual-display", "driver"),
                    Path.Combine(dir, "windows", "iDisplaySender", "bin", "Release", "VirtualDisplay")
                };
                foreach (string c in candidates)
                    if (File.Exists(Path.Combine(c, "MttVDD.inf"))) return c;
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
            }
            return null;
        }

        private static int RunProcess(string file, string args, int timeoutMs)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(file, args);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = false; // 避免顺序读取 stdout/stderr 造成管道死锁
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    string output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return -2; }
                    if (!string.IsNullOrEmpty(output)) AppLog.Write("pnputil: " + output.Replace("\r", " ").Replace("\n", " ").Trim());
                    return p.ExitCode;
                }
            }
            catch (Exception ex) { AppLog.Write("执行安装命令失败: " + ex.Message); return -3; }
        }

        #region SetupAPI (Root\MttVDD 设备创建)

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        private const uint DIGCF_PRESENT = 0x00000002;
        private const uint DICD_GENERATE_ID = 0x00000001;
        private const uint SPDRP_HARDWAREID = 0x00000001;
        private const uint DIF_INSTALLDEVICE = 0x00000012;
        private const uint DIF_REGISTERDEVICE = 0x00000019;
        private const uint INSTALLFLAG_FORCE = 0x00000001;

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator,
                                                          IntPtr hwndParent, uint flags);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex,
                                                          ref SP_DEVINFO_DATA deviceInfoData);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
                                                               StringBuilder deviceInstanceId, uint size, out uint required);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiCreateDeviceInfo(IntPtr deviceInfoSet, string deviceName, ref Guid classGuid,
                                                            string deviceDescription, IntPtr hwndParent,
                                                            uint creationFlags, ref SP_DEVINFO_DATA deviceInfoData);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiSetDeviceRegistryProperty(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
                                                                     uint property, byte[] buffer, uint bufferSize);
        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiCallClassInstaller(uint installFunction, IntPtr deviceInfoSet,
                                                              ref SP_DEVINFO_DATA deviceInfoData);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr hwndParent, string hardwareId,
                                                                      string fullInfPath, uint installFlags,
                                                                      out bool rebootRequired);

        private static bool HasRootDevice()
        {
            Guid cls = DevClassDisplay;
            IntPtr set = SetupDiGetClassDevs(ref cls, null, IntPtr.Zero, DIGCF_PRESENT);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return false;
            try
            {
                for (uint i = 0; ; i++)
                {
                    SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                    d.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                    if (!SetupDiEnumDeviceInfo(set, i, ref d)) break;
                    StringBuilder sb = new StringBuilder(256);
                    uint req;
                    if (SetupDiGetDeviceInstanceId(set, ref d, sb, (uint)sb.Capacity, out req) &&
                        sb.ToString().StartsWith("ROOT\\MTTVDD", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return false;
        }

        private static int CreateRootDevice(string infPath)
        {
            Guid cls = DevClassDisplay;
            IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
            if (set == IntPtr.Zero || set == new IntPtr(-1)) return Marshal.GetLastWin32Error();
            try
            {
                SP_DEVINFO_DATA d = new SP_DEVINFO_DATA();
                d.cbSize = (uint)Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                if (!SetupDiCreateDeviceInfo(set, "MttVDD", ref cls, "iDisplayClone Virtual Display",
                                              IntPtr.Zero, DICD_GENERATE_ID, ref d))
                {
                    int e = Marshal.GetLastWin32Error();
                    AppLog.Write("SetupDiCreateDeviceInfo 失败: " + e.ToString("X8"));
                    return e;
                }
                byte[] hwid = Encoding.Unicode.GetBytes("Root\\MttVDD\0\0");
                if (!SetupDiSetDeviceRegistryProperty(set, ref d, SPDRP_HARDWAREID, hwid, (uint)hwid.Length))
                {
                    int e = Marshal.GetLastWin32Error();
                    AppLog.Write("SetupDiSetDeviceRegistryProperty 失败: " + e.ToString("X8"));
                    return e;
                }
                if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref d))
                {
                    int e = Marshal.GetLastWin32Error();
                    AppLog.Write("DIF_REGISTERDEVICE 失败: " + e.ToString("X8"));
                    return e;
                }
                bool reboot;
                if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, "Root\\MttVDD", infPath,
                                                        INSTALLFLAG_FORCE, out reboot))
                {
                    int e = Marshal.GetLastWin32Error();
                    AppLog.Write("UpdateDriverForPlugAndPlayDevices 失败: " + e.ToString("X8"));
                    return e;
                }
                return 0;
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        #endregion

        #region ChangeDisplaySettingsEx (把虚拟显示器放到主屏右侧并设为扩展)

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public uint cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
            public uint StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
            public uint dmFields;
            public int dmPositionX, dmPositionY;
            public uint dmDisplayOrientation, dmDisplayFixedOutput;
            public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public ushort dmLogPixels;
            public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
            public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2;
            public uint dmPanningWidth, dmPanningHeight;
        }

        private const uint DM_POSITION = 0x00000020;
        private const uint DM_PELSWIDTH = 0x00080000;
        private const uint DM_PELSHEIGHT = 0x00100000;
        private const uint CDS_UPDATEREGISTRY = 0x00000001;
        private const uint CDS_GLOBAL = 0x00000008;
        private const uint DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
        private const int ENUM_CURRENT_SETTINGS = -1;
        private const int DISP_CHANGE_SUCCESSFUL = 0;

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string lpDevice, uint iDevNum,
                                                       ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, ref DEVMODE lpDevMode,
                                                           IntPtr hwnd, uint dwflags, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, IntPtr lpDevMode,
                                                           IntPtr hwnd, uint dwflags, IntPtr lParam);

        /// <summary>在 GDI 显示适配器列表中查找 MttVDD 虚拟显示器适配器（即使尚未连接到桌面）。</summary>
        private static string FindVirtualAdapter()
        {
            for (uint i = 0; ; i++)
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = (uint)Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                string id = dd.DeviceID ?? "";
                if (id.IndexOf("MTTVDD", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    id.IndexOf(@"ROOT\PARSEC", StringComparison.OrdinalIgnoreCase) >= 0)
                    return dd.DeviceName;
            }
            return null;
        }

        private static int ConfigureExtendTopology(int clientW, int clientH)
        {
            Screen primary = Screen.PrimaryScreen;
            if (primary == null) return -1;
            string primaryName = null;
            string secondaryName = FindVirtualAdapter();
            DEVMODE bestMode = new DEVMODE();
            bool foundMode = false;
            double aspect = clientW > 64 && clientH > 64 ? (double)clientW / clientH : 4.0 / 3.0;
            int targetH = clientH >= 2000 ? 1440 : (clientH >= 1200 ? 1200 : 1080);
            double bestScore = double.MaxValue;

            for (uint i = 0; ; i++)
            {
                DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
                dd.cb = (uint)Marshal.SizeOf(typeof(DISPLAY_DEVICE));
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if (string.IsNullOrEmpty(dd.DeviceName)) continue;
                DEVMODE dm = new DEVMODE();
                dm.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                if (EnumDisplaySettings(dd.DeviceName, ENUM_CURRENT_SETTINGS, ref dm) &&
                    dm.dmPositionX == primary.Bounds.X && dm.dmPositionY == primary.Bounds.Y)
                    primaryName = dd.DeviceName;
                if (secondaryName == null &&
                    (dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0 &&
                    !string.Equals(dd.DeviceName, primaryName, StringComparison.OrdinalIgnoreCase))
                    secondaryName = dd.DeviceName;
            }
            if (string.IsNullOrEmpty(secondaryName)) return -2;
            AppLog.Write("配置扩展桌面: " + secondaryName + "（主屏 " + (primaryName ?? "?") + "）");

            // 在驱动支持的分辨率中挑一个与接收端屏幕比例最接近、清晰度最高的模式
            for (int m = 0; ; m++)
            {
                DEVMODE dm = new DEVMODE();
                dm.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                if (!EnumDisplaySettings(secondaryName, m, ref dm)) break;
                if (dm.dmPelsWidth < 1024 || dm.dmPelsHeight < 720) continue;
                double a = (double)dm.dmPelsWidth / dm.dmPelsHeight;
                double score = Math.Abs(a - aspect) * 12.0 + Math.Abs((double)dm.dmPelsHeight - targetH) / 240.0
                               - dm.dmPelsWidth * 0.0003;
                if (score < bestScore) { bestScore = score; bestMode = dm; foundMode = true; }
            }
            if (!foundMode)
            {
                // 未连接的虚拟适配器可能枚举不到当前模式，直接尝试驱动配置中的标准模式
                bestMode = new DEVMODE();
                bestMode.dmSize = (ushort)Marshal.SizeOf(typeof(DEVMODE));
                bestMode.dmPelsWidth = (uint)(aspect > 1.3 ? 1920 : 1600);
                bestMode.dmPelsHeight = (uint)(aspect > 1.3 ? 1080 : 1200);
                bestMode.dmDisplayFrequency = 60;
            }

            bestMode.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT | 0x00000080 /* DM_DISPLAYFREQUENCY */;
            if (bestMode.dmDisplayFrequency < 30) bestMode.dmDisplayFrequency = 60;
            bestMode.dmDeviceName = secondaryName;
            bestMode.dmPositionX = primary.Bounds.Right;
            bestMode.dmPositionY = primary.Bounds.Top;
            int r1 = ChangeDisplaySettingsEx(secondaryName, ref bestMode, IntPtr.Zero,
                                             CDS_UPDATEREGISTRY, IntPtr.Zero);
            int r2 = ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
            return r1 == DISP_CHANGE_SUCCESSFUL ? r2 : r1;
        }

        #endregion

        #region DisplayConfig (Win10 IddCx 虚拟监视器激活)

        [StructLayout(LayoutKind.Sequential)]
        private struct DC_LUID { public uint LowPart; public int HighPart; }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_RATIONAL { public uint Numerator; public uint Denominator; }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_POINTL { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_PATH_SOURCE_INFO
        {
            public DC_LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_PATH_TARGET_INFO
        {
            public DC_LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint outputTechnology;
            public uint rotation;
            public uint scaling;
            public DC_RATIONAL refreshRate;
            public uint scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_PATH_INFO
        {
            public DC_PATH_SOURCE_INFO sourceInfo;
            public DC_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_SOURCE_MODE
        {
            public uint pixelFormat;
            public uint width;
            public uint height;
            public DC_POINTL position;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct DC_MODE_INFO
        {
            public uint infoType;
            public uint id;
            public DC_LUID adapterId;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 40)]
            public byte[] union;
        }

        private const uint QDC_ALL_PATHS = 0x00000001;
        private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
        private const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
        private const uint DISPLAYCONFIG_PATH_MODE_IDX_INVALID = 0xFFFFFFFF;
        private const uint DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE = 1;
        private const uint DISPLAYCONFIG_PIXELFORMAT_32BPP = 4;
        private const uint SDC_APPLY = 0x00000080;
        private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
        private const uint SDC_ALLOW_CHANGES = 0x00000004;
        private const uint SDC_SAVE_TO_DATABASE = 0x00000200;

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);
        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPaths,
            [Out] DC_PATH_INFO[] pathArray, ref uint numModes, [Out] DC_MODE_INFO[] modeArray, IntPtr topologyHandle);
        [DllImport("user32.dll")]
        private static extern int SetDisplayConfig(uint numPaths, DC_PATH_INFO[] pathArray,
            uint numModes, DC_MODE_INFO[] modeArray, uint flags);

        private static int QueryPaths(uint flags, out DC_PATH_INFO[] paths, out DC_MODE_INFO[] modes)
        {
            paths = new DC_PATH_INFO[0];
            modes = new DC_MODE_INFO[0];
            uint n = 0, m = 0;
            int hr = GetDisplayConfigBufferSizes(flags, out n, out m);
            if (hr != 0 || n == 0 || m == 0) return hr;
            paths = new DC_PATH_INFO[n];
            modes = new DC_MODE_INFO[m];
            hr = QueryDisplayConfig(flags, ref n, paths, ref m, modes, IntPtr.Zero);
            if (hr == 0)
            {
                Array.Resize(ref paths, (int)n);
                Array.Resize(ref modes, (int)m);
            }
            return hr;
        }

        /// <summary>虚拟显示驱动是否已通过 IddCx 报告可用监视器目标（targetAvailable=1）。</summary>
        private static bool HasAvailableVirtualTarget()
        {
            DC_PATH_INFO[] active, all;
            DC_MODE_INFO[] activeModes, allModes;
            if (QueryPaths(QDC_ONLY_ACTIVE_PATHS, out active, out activeModes) != 0 ||
                QueryPaths(QDC_ALL_PATHS, out all, out allModes) != 0) return false;
            DC_LUID primaryAdapter = active.Length > 0 ? active[0].targetInfo.adapterId : new DC_LUID();
            foreach (DC_PATH_INFO p in all)
            {
                if (p.targetInfo.targetAvailable == 0) continue;
                if ((p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0) continue;
                if (p.targetInfo.adapterId.LowPart == primaryAdapter.LowPart &&
                    p.targetInfo.adapterId.HighPart == primaryAdapter.HighPart) continue;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 通过 Windows DisplayConfig API 激活 IddCx 虚拟显示器，并放到主屏右侧组成扩展桌面。
        /// 比 ChangeDisplaySettingsEx 更适合 IddCx：显式保留现有活动路径，只新增一条虚拟目标路径。
        /// </summary>
        private static int ActivateVirtualDisplay(int clientW, int clientH)
        {
            DC_PATH_INFO[] active, all;
            DC_MODE_INFO[] activeModes, allModes;
            int hr = QueryPaths(QDC_ONLY_ACTIVE_PATHS, out active, out activeModes);
            if (hr != 0 || active.Length == 0) return hr == 0 ? -1 : hr;
            hr = QueryPaths(QDC_ALL_PATHS, out all, out allModes);
            if (hr != 0) return hr;

            DC_LUID primaryAdapter = active[0].targetInfo.adapterId;
            DC_PATH_INFO candidate = new DC_PATH_INFO();
            bool found = false;
            foreach (DC_PATH_INFO p in all)
            {
                if (p.targetInfo.targetAvailable == 0) continue;
                if ((p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0) continue;
                if (p.targetInfo.adapterId.LowPart == primaryAdapter.LowPart &&
                    p.targetInfo.adapterId.HighPart == primaryAdapter.HighPart) continue;
                candidate = p;
                found = true;
                break;
            }
            if (!found) return -2; // 虚拟监视器尚未到达

            Screen primary = Screen.PrimaryScreen;
            if (primary == null) return -3;
            double aspect = clientW > 64 && clientH > 64 ? (double)clientW / clientH : 4.0 / 3.0;
            int width = aspect > 1.3 ? 1600 : 1280;
            int height = aspect > 1.3 ? 1200 : 960;

            // 保留全部现有活动路径与模式，再追加一条虚拟路径 + 一个源模式
            int totalPaths = active.Length + 1;
            int totalModes = activeModes.Length + 1;
            DC_PATH_INFO[] paths = new DC_PATH_INFO[totalPaths];
            DC_MODE_INFO[] modes = new DC_MODE_INFO[totalModes];
            Array.Copy(active, paths, active.Length);
            Array.Copy(activeModes, modes, activeModes.Length);

            DC_PATH_INFO vp = new DC_PATH_INFO();
            vp.sourceInfo = candidate.sourceInfo;
            vp.targetInfo = candidate.targetInfo;
            vp.sourceInfo.modeInfoIdx = (uint)activeModes.Length;
            vp.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
            vp.flags = DISPLAYCONFIG_PATH_ACTIVE;
            paths[active.Length] = vp;

            DC_SOURCE_MODE sm = new DC_SOURCE_MODE();
            sm.pixelFormat = DISPLAYCONFIG_PIXELFORMAT_32BPP;
            sm.width = (uint)width;
            sm.height = (uint)height;
            sm.position = new DC_POINTL { x = primary.Bounds.Right, y = primary.Bounds.Top };
            DC_MODE_INFO vm = new DC_MODE_INFO();
            vm.infoType = DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE;
            vm.id = candidate.sourceInfo.id;
            vm.adapterId = candidate.sourceInfo.adapterId;
            vm.union = new byte[40];
            byte[] smBytes = new byte[Marshal.SizeOf(typeof(DC_SOURCE_MODE))];
            IntPtr tmp = Marshal.AllocHGlobal(smBytes.Length);
            try
            {
                Marshal.StructureToPtr(sm, tmp, false);
                Marshal.Copy(tmp, smBytes, 0, smBytes.Length);
            }
            finally { Marshal.FreeHGlobal(tmp); }
            Buffer.BlockCopy(smBytes, 0, vm.union, 0, smBytes.Length);
            modes[activeModes.Length] = vm;

            return SetDisplayConfig((uint)totalPaths, paths, (uint)totalModes, modes,
                                    SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
        }

        #endregion
    }
}
