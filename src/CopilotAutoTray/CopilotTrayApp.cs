using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Management;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace copilot_auto_tray
{
    public class CopilotTrayApp : ApplicationContext
    {
        /// <summary>启动后等待服务就绪的最长时长（秒）</summary>
        private const int ReadyTimeoutSeconds = 30;
        /// <summary>就绪探测的轮询间隔（毫秒）</summary>
        private const int ReadyPollIntervalMs = 250;
        /// <summary>停止服务后等待端口释放的最长时长（秒）</summary>
        private const int PortReleaseTimeoutSeconds = 8;

        private readonly string _appTitle = GetAppTitle();
        private NotifyIcon _notifyIcon;

        private System.Windows.Forms.Timer _readyTimer;
        private DateTime _readyDeadline;
        private Process _serviceProcess;
        /// <summary>1 = 服务就绪后需要打开窗口</summary>
        private int _openBrowserWhenReady;

        public CopilotTrayApp()
        {
            InitializeComponent();
            StartServiceAndOpenWhenReady();
        }

        /// <summary>
        /// 启动后端服务，并等它真正开始监听后再打开前端界面。
        /// 原来是"起进程 → 立刻开浏览器"，Kestrel 尚未 listen 时浏览器只会拿到
        /// ERR_CONNECTION_REFUSED，而 Edge App 窗口没有地址栏和刷新按钮，
        /// 用户只能看到错误页 —— 这就是"打开界面失败"的主要来源。
        /// </summary>
        private void StartServiceAndOpenWhenReady()
        {
            if (_serviceProcess != null)
            {
                try { _serviceProcess.Dispose(); } catch { }
            }
            StopCmd();
            _serviceProcess = StartCmd();
            if (_serviceProcess == null) return; // 启动失败已在 StartCmd 内提示

            _openBrowserWhenReady = 1;
            if (_readyTimer == null)
            {
                _readyTimer = new System.Windows.Forms.Timer { Interval = ReadyPollIntervalMs };
                _readyTimer.Tick += (s, e) => ReadyTimer_Tick();
            }
            _readyDeadline = DateTime.UtcNow.AddSeconds(ReadyTimeoutSeconds);
            _readyTimer.Start();
        }

        private void ReadyTimer_Tick()
        {
            // 进程已经退出（端口被占用、配置错误、依赖缺失等），不必再等
            if (IsServiceExited())
            {
                StopReadyPolling();
                var exitCode = GetServiceExitCode();
                ShowBalloon(
                    $"服务启动失败{(exitCode.HasValue ? "（退出码 " + exitCode.Value + "）" : "")}，详情见日志: {LogFilePath}",
                    ToolTipIcon.Error);
                return;
            }

            if (IsServerReady())
            {
                StopReadyPolling();
                if (Interlocked.CompareExchange(ref _openBrowserWhenReady, 0, 1) == 1)
                    OpenBrowser(true);
                ShowBalloon("Copilot Auto BYOK 服务已就绪", ToolTipIcon.Info);
                return;
            }

            if (DateTime.UtcNow >= _readyDeadline)
            {
                StopReadyPolling();
                ShowBalloon("服务启动超时，界面可能暂时打不开，请稍后重试或查看日志", ToolTipIcon.Warning);
                if (Interlocked.CompareExchange(ref _openBrowserWhenReady, 0, 1) == 1)
                    OpenBrowser(true);
            }
        }

        private void StopReadyPolling()
        {
            if (_readyTimer != null) _readyTimer.Stop();
        }

        private bool IsServiceExited()
        {
            try { return _serviceProcess == null || _serviceProcess.HasExited; }
            catch { return true; }
        }

        private int? GetServiceExitCode()
        {
            try
            {
                if (_serviceProcess != null && _serviceProcess.HasExited)
                    return _serviceProcess.ExitCode;
            }
            catch { }
            return null;
        }

        private void ShowBalloon(string text, ToolTipIcon icon)
        {
            try { _notifyIcon.ShowBalloonTip(3000, "", text, icon); }
            catch { }
        }

        private string CmdFilePath
        {
            get 
            {
                var ret = Properties.Settings.Default.cmd;
#if DEBUG
                // 默认值：AutoCopilotBYOK\copilot-auto-byok.exe,
                // 这里改成调试时的输出路径，方便直接调试
                ret = "C:\\Users\\liutao\\source\\repos\\copilot-auto-byok\\src\\CopilotAutoBYOK\\bin\\Release\\net10.0\\publish-winx64\\copilot-auto-byok.exe";
#endif
                if (!Path.IsPathRooted(ret))
                {
                    var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    return Path.Combine(baseDir, ret);
                }
                return ret;
            }
        } 

        private static string GetAppTitle()
        {
            object[] attrs = Assembly.GetExecutingAssembly()
                                     .GetCustomAttributes(typeof(AssemblyTitleAttribute), false);
            if (attrs.Length > 0)
            {
                var titleAttr = (AssemblyTitleAttribute)attrs[0];
                return titleAttr.Title;
            }
            return "Copilot Auto Tray";
        }

        private void InitializeComponent()
        {
            var contextMenu = new ContextMenuStrip();
            // 有窗口就聚焦，没有才新建
            contextMenu.Items.Add("打开窗口", null, (s, e) => OpenBrowser(false));
            contextMenu.Items.Add("重启服务", null, (s, e) => RestartCmd());
            contextMenu.Items.Add("清除缓存", null, (s, e) => ClearCache());
            contextMenu.Items.Add("关于", null, (s, e) => ShowAbout());
            contextMenu.Items.Add(new ToolStripSeparator());
            contextMenu.Items.Add("退出", null, (s, e) => ExitApp());

            _notifyIcon = new NotifyIcon
            {
                Icon = LoadIcon(),
                BalloonTipTitle = _appTitle,
                Visible = true,
                ContextMenuStrip = contextMenu
            };

            _notifyIcon.DoubleClick += (s, e) => OpenBrowser(false);
        }

        private void ShowAbout()
        {
            var sbVersion = new System.Text.StringBuilder();

            // 获取 CopilotTray 版本号
            var trayVersion = Assembly.GetExecutingAssembly().GetName().Version;
            sbVersion.AppendLine($"copilot-auto-tray : {trayVersion}");

            // 获取 cmd 程序的路径
            
            if (!string.IsNullOrEmpty(CmdFilePath) &&
                File.Exists(CmdFilePath))
            {
                var filename = Path.GetFileNameWithoutExtension(CmdFilePath);
                sbVersion.Append($"{filename}");
                var fileVersionInfo = FileVersionInfo.GetVersionInfo(CmdFilePath);
                var fileVersion = fileVersionInfo.FileVersion;
                if (!string.IsNullOrEmpty(fileVersion))
                {
                    sbVersion.AppendLine($" : {fileVersion}");
                }
                else
                {
                    sbVersion.AppendLine(" : 未获取到版本号");
                }
            }
            else
            {
                sbVersion.AppendLine("执行程序: 未配置或文件不存在");
            }

            sbVersion.AppendLine();
            sbVersion.AppendLine("访问 https://github.com/towerbit/copilot-auto-byok 了解更多信息");

            _notifyIcon.ShowBalloonTip(6000, "",
                 sbVersion.ToString().Trim(), ToolTipIcon.Info);
        }

        private Icon LoadIcon()
        {
            try
            {
                var resourceName = "copilot_auto_tray.copilot-auto-tray.ico";
                var stream = Assembly.GetExecutingAssembly()
                                     .GetManifestResourceStream(resourceName);
                if (stream != null)
                    return new Icon(stream);
            }
            catch { }

            return CreateDefaultIcon();
        }

        private Icon CreateDefaultIcon()
        {
            using (var bitmap = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Color.FromArgb(0, 120, 212));
                using (var brush = new SolidBrush(Color.White))
                using (var font = new Font("Segoe UI", 14, FontStyle.Bold))
                {
                    var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("C", font, brush, new RectangleF(0, 0, 32, 32), sf);
                }
                return Icon.FromHandle(bitmap.GetHicon());
            }
        }

        private Process StartCmd()
        {
            if (string.IsNullOrEmpty(CmdFilePath))
            {
                ShowBalloon("未配置执行程序，请先在设置中配置 cmd", ToolTipIcon.Warning);
                return null;
            }

            if (!File.Exists(CmdFilePath))
            {
                ShowBalloon($"执行程序不存在: {CmdFilePath}", ToolTipIcon.Error);
                return null;
            }

            try
            {
                ResetServiceLog();
                var psi = new ProcessStartInfo
                {
                    FileName = CmdFilePath,
                    WorkingDirectory = Path.GetDirectoryName(CmdFilePath),
                    Arguments = $"--urls=\"{Properties.Settings.Default.urls}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    // 重定向输出：原先 stdout/stderr 被直接丢弃，服务启动崩溃时
                    // （端口占用、依赖缺失）完全看不到任何线索
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                var process = new Process { StartInfo = psi };
                process.OutputDataReceived += (s, e) => AppendServiceLog(e.Data);
                process.ErrorDataReceived += (s, e) => AppendServiceLog(e.Data);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return process;
            }
            catch (Exception ex)
            {
                ShowBalloon("服务程序启动出错: " + ex.Message, ToolTipIcon.Error);
                return null;
            }
        }

        private void StopCmd()
        {
            try
            {
                KillServiceProcesses();
                // 必须等端口真正释放，否则新实例会因端口占用而启动失败并静默退出，
                // 浏览器随后连到的仍是旧服务（看起来就是"没刷新"）
                WaitForPortRelease();
            }
            catch (Exception ex)
            {
                Debug.Print("WARN: " + ex.Message);
            }
        }

        /// <summary>
        /// 结束所有属于本服务的进程。
        /// 原先只按"进程名 + MainModule 全路径"匹配：旧实例若由 dotnet xxx.dll 启动、
        /// 或读取 MainModule 抛异常（位数不同/权限不足），就杀不掉，新实例绑定端口失败后
        /// 静默退出，界面仍旧打开旧服务。
        /// </summary>
        private void KillServiceProcesses()
        {
            var exeName = Path.GetFileNameWithoutExtension(CmdFilePath);
            if (string.IsNullOrEmpty(exeName)) return;

            var selfPid = Process.GetCurrentProcess().Id;
            var killed = new HashSet<int>();

            // 1) 命令行包含程序名的进程（同时覆盖 exe 直接启动和 dotnet xxx.dll 两种方式）
            foreach (var pair in QueryCommandLines())
            {
                if (pair.Key == selfPid || killed.Contains(pair.Key)) continue;
                if (pair.Value.IndexOf(exeName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    KillProcess(pair.Key);
                    killed.Add(pair.Key);
                }
            }

            // 2) 进程名兜底（命令行读不到时，例如权限受限）
            foreach (var process in Process.GetProcessesByName(exeName))
            {
                try
                {
                    if (process.Id == selfPid || killed.Contains(process.Id)) continue;
                    var mainModulePath = TryGetMainModulePath(process);
                    if (mainModulePath == null ||
                        string.Equals(mainModulePath, CmdFilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        KillProcess(process.Id);
                        killed.Add(process.Id);
                    }
                }
                catch (Exception ex)
                {
                    Debug.Print("WARN: StopCmd " + ex.Message);
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        private static string TryGetMainModulePath(Process process)
        {
            try { return process.MainModule?.FileName; }
            catch { return null; }
        }

        private static void KillProcess(int pid)
        {
            try
            {
                using (var target = Process.GetProcessById(pid))
                {
                    if (target.HasExited) return;
                    target.Kill();
                    target.WaitForExit(3000);
                    Debug.Print($"DEBUG: 进程 {pid} 已被终止");
                }
            }
            catch (Exception ex)
            {
                Debug.Print($"WARN: 终止进程 {pid} 失败: {ex.Message}");
            }
        }

        private static Dictionary<int, string> QueryCommandLines()
        {
            var map = new Dictionary<int, string>();
            try
            {
                using (var searcher = new ManagementObjectSearcher("SELECT ProcessId,CommandLine FROM Win32_Process"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        var pid = obj["ProcessId"];
                        var cmd = obj["CommandLine"] as string;
                        if (pid != null && cmd != null)
                            map[Convert.ToInt32(pid)] = cmd;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.Print("WARN: 查询命令行失败: " + ex.Message);
            }
            return map;
        }

        private static void WaitForPortRelease()
        {
            var deadline = DateTime.UtcNow.AddSeconds(PortReleaseTimeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (!IsEndpointResponsive(500)) return;
                Thread.Sleep(200);
            }
            Debug.Print("WARN: 端口在超时后仍被占用");
        }

        /// <summary>服务监听地址的探测 URL（通配地址统一改走回环）。</summary>
        private static string GetProbeUrl()
        {
            var url = (Properties.Settings.Default.urls ?? "").Trim();
            if (url.Length == 0) return null;
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "http://" + url;
            url = url.Replace("://*", "://127.0.0.1")
                     .Replace("://+", "://127.0.0.1")
                     .Replace("://0.0.0.0", "://127.0.0.1")
                     .Replace("://[::]", "://127.0.0.1");
            return url.TrimEnd('/') + "/api/version";
        }

        /// <summary>GET 探测：Kestrel 已监听且请求管道就绪时返回 true。</summary>
        private static bool IsEndpointResponsive(int timeoutMs)
        {
            var probeUrl = GetProbeUrl();
            if (probeUrl == null) return false;
            try
            {
                // net462 目标没有 HttpClient 的默认引用，这里继续用 HttpWebRequest
#pragma warning disable SYSLIB0014
                var request = (HttpWebRequest)WebRequest.Create(probeUrl);
#pragma warning restore SYSLIB0014
                request.Method = "GET";
                request.Proxy = null;
                request.KeepAlive = false;
                request.AllowAutoRedirect = false;
                request.Timeout = timeoutMs;
                request.ReadWriteTimeout = timeoutMs;
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    var code = (int)response.StatusCode;
                    return code >= 200 && code < 400;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool IsServerReady()
        {
            return IsEndpointResponsive(1500);
        }

        /// <summary>供二次启动的实例使用：等首个实例把服务拉起来再开窗口。</summary>
        internal static bool WaitForServerReady(int timeoutSeconds)
        {
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (IsEndpointResponsive(1000)) return true;
                Thread.Sleep(250);
            }
            return false;
        }

        private static readonly object ServiceLogLock = new object();

        private static string ServiceLogDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Application.ProductName, "logs");
            }
        }

        private static string LogFilePath
        {
            get { return Path.Combine(ServiceLogDirectory, "service.log"); }
        }

        private static void ResetServiceLog()
        {
            try
            {
                Directory.CreateDirectory(ServiceLogDirectory);
                File.WriteAllText(LogFilePath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} ===== 服务启动 ====={Environment.NewLine}");
            }
            catch { }
        }

        private static void AppendServiceLog(string line)
        {
            if (line == null) return;
            lock (ServiceLogLock)
            {
                try
                {
                    // 简单限流，避免长期运行把日志写到无限大
                    var info = new FileInfo(LogFilePath);
                    if (info.Exists && info.Length > 5 * 1024 * 1024) return;
                    File.AppendAllText(LogFilePath, line + Environment.NewLine);
                }
                catch { }
            }
        }

        /// <summary>
        /// 可用于"无地址栏应用窗口"的浏览器。
        /// - Chromium 系：--app= + --app-id + --user-data-dir
        /// - Firefox：-taskbar-tab &lt;id&gt; -new-window &lt;url&gt;（Taskbar Tabs，
        ///   即"将标签页添加到任务栏"背后的同一套实现，受 pref
        ///   browser.taskbarTabs.enabled 控制；该 pref 关闭时 Firefox 会把
        ///   -new-window 的 URL 当普通窗口打开，属于优雅降级）
        /// </summary>
        private sealed class BrowserCandidate
        {
            public BrowserCandidate(string name, string registryExeName, string profileSuffix,
                bool taskbarTabMode, params string[] paths)
            {
                Name = name;
                RegistryExeName = registryExeName;
                ProfileSuffix = profileSuffix;
                TaskbarTabMode = taskbarTabMode;
                Paths = paths;
            }

            public string Name { get; private set; }
            public string RegistryExeName { get; private set; }
            public string ProfileSuffix { get; private set; }
            public bool TaskbarTabMode { get; private set; }
            public string[] Paths { get; private set; }

            /// <summary>该浏览器专用的用户数据目录（隔离缓存，避免与用户日常浏览器互相影响）</summary>
            public string ProfilePath
            {
                get { return ProfileRoot + ProfileSuffix; }
            }

            public string BuildArguments(string appUrl)
            {
                if (TaskbarTabMode)
                {
                    // 与 Firefox 自己创建快捷方式时的参数保持一致
                    return $"-taskbar-tab {TASKBAR_TAB_ID} -new-window \"{appUrl}\" -profile \"{ProfilePath}\" -container 0";
                }
                return $"--app={appUrl} --app-id={APP_ID} --user-data-dir=\"{ProfilePath}\"";
            }

            public string FindExecutable()
            {
                foreach (var path in Paths)
                {
                    if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
                }
                return FindViaAppPaths(RegistryExeName);
            }
        }

        /// <summary>
        /// 按优先级列出可尝试的浏览器：Edge 优先（Windows 自带，命中率最高），
        /// 其次是 Chrome、Chromium、Brave、Vivaldi、Opera，最后是 Firefox。
        /// </summary>
        private static List<BrowserCandidate> GetBrowserCandidates()
        {
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            var list = new List<BrowserCandidate>();
#if !DEBUG
            // Edge 沿用原来的 Profile 目录（后缀为空），升级后已有窗口状态不丢
            list.Add(new BrowserCandidate("Edge", "msedge.exe", "", false,
                Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")));

            list.Add(new BrowserCandidate("Chrome", "chrome.exe", "-chrome", false,
                Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local, @"Google\Chrome\Application\chrome.exe")));

            list.Add(new BrowserCandidate("Chromium", "chrome.exe", "-chromium", false,
                Path.Combine(pf, @"Chromium\Application\chrome.exe"),
                Path.Combine(local, @"Chromium\Application\chrome.exe")));

            list.Add(new BrowserCandidate("Brave", "brave.exe", "-brave", false,
                Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(pf86, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(local, @"BraveSoftware\Brave-Browser\Application\brave.exe")));

            list.Add(new BrowserCandidate("Vivaldi", "vivaldi.exe", "-vivaldi", false,
                Path.Combine(local, @"Vivaldi\Application\vivaldi.exe"),
                Path.Combine(pf, @"Vivaldi\Application\vivaldi.exe")));

            list.Add(new BrowserCandidate("Opera", "opera.exe", "-opera", false,
                Path.Combine(local, @"Programs\Opera\opera.exe"),
                Path.Combine(pf86, @"Opera\opera.exe")));
#endif
            // Firefox 放在最后：Chromium 的 --app 更成熟，没有时才用它
            list.Add(new BrowserCandidate("Firefox", "firefox.exe", "-firefox", true,
                Path.Combine(pf, @"Mozilla Firefox\firefox.exe"),
                Path.Combine(pf86, @"Mozilla Firefox\firefox.exe"),
                Path.Combine(local, @"Mozilla Firefox\firefox.exe")));

            return list;
        }

        /// <summary>从注册表 App Paths 读取浏览器安装路径（HKLM / HKCU 都查）。</summary>
        private static string FindViaAppPaths(string exeName)
        {
            if (string.IsNullOrEmpty(exeName)) return null;
            const string appPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\";
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(appPaths + exeName))
                {
                    var value = key?.GetValue("") as string;
                    if (!string.IsNullOrEmpty(value) && File.Exists(value))
                        return value;
                }
            }
            catch { }

            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(appPaths + exeName))
                {
                    var value = key?.GetValue("") as string;
                    if (!string.IsNullOrEmpty(value) && File.Exists(value))
                        return value;
                }
            }
            catch { }

            return null;
        }

        private const string APP_ID = "copilot-auto-byok";

        /// <summary>
        /// Firefox Taskbar Tab 的注册 ID。schema 要求是 UUID，同时它也是窗口的 AUMID
        /// 和命令行里的识别标记（-taskbar-tab &lt;id&gt;）。
        /// </summary>
        private const string TASKBAR_TAB_ID = "6f1f0c39-3a5c-4d1e-9a2b-0f3a9c1d7e55";

        /// <summary>
        /// 各浏览器独立用户数据目录的前缀，用于隔离缓存并便于查找/关闭窗口。
        /// Edge 用 "Profile"，其他浏览器用 "Profile-chrome" 之类的兄弟目录。
        /// </summary>
        private static string ProfileRoot
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    $"{Application.ProductName}\\Profile");
            }
        }

        internal static void OpenBrowser()
        {
            OpenBrowser(false);
        }

        /// <summary>
        /// 打开（或刷新）前端窗口。
        /// - forceRefresh=false：已有窗口就聚焦（对应"打开窗口"/双击图标/重复运行托盘），
        ///   没有窗口才新建；
        /// - forceRefresh=true：先关掉旧窗口再重新打开，保证服务重启/升级后拿到新页面。
        /// 因为重启路径一定会先关掉旧窗口，新进程加载的必然是首次打开，
        /// 所以不需要再在 URL 上追加时间戳去"骗"浏览器重新导航。
        /// </summary>
        internal static void OpenBrowser(bool forceRefresh)
        {
            if (forceRefresh)
            {
                // 服务重启或程序升级后，页面必须重新加载，不能只聚焦旧窗口
                CloseBrowserWindows();
            }
            else if (TryFocusExistingWindow())
            {
                return;
            }

            var appUrl = (Properties.Settings.Default.urls ?? "").Trim();
            if (appUrl.Length == 0) appUrl = "http://127.0.0.1:15959";

            // 依次尝试各浏览器，第一个能启动的就用它
            foreach (var browser in GetBrowserCandidates())
            {
                var exePath = browser.FindExecutable();
                if (string.IsNullOrEmpty(exePath)) continue;
                try
                {
                    if (browser.TaskbarTabMode)
                    {
                        Directory.CreateDirectory(browser.ProfilePath);
                        EnsureFirefoxTaskbarTab(browser.ProfilePath, appUrl);
                    }

                    var psi = new ProcessStartInfo
                    {
                        FileName = exePath,
                        Arguments = browser.BuildArguments(appUrl),
                        UseShellExecute = false
                    };
                    Process.Start(psi);
                    return;
                }
                catch
                {
                    // 该浏览器启动失败，继续尝试下一个
                }
            }

            // 兜底：默认浏览器（会带地址栏）
            try
            {
                Process.Start(appUrl);
            }
            catch { }
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        /// <summary>
        /// 已有窗口时把它切到前台（最小化则还原），返回是否处理成功。
        /// Chromium 和 Firefox 走同一套判断：进程命令行带本程序标记且 profile 在
        /// 自己的目录下，即为本程序打开的窗口，不会误抢用户自己的浏览器。
        /// </summary>
        private static bool TryFocusExistingWindow()
        {
            var pids = new HashSet<int>();
            foreach (var pair in QueryCommandLines())
            {
                if (pair.Key != 0 &&
                    IsOurBrowserCommandLine(pair.Value) &&
                    pair.Value.IndexOf(ProfileRoot, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    pids.Add(pair.Key);
                }
            }
            if (pids.Count == 0) return false;

            var found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);
                // 标题非空可以过滤掉浏览器内部的隐藏辅助窗口
                if (pids.Contains((int)pid) && IsWindowVisible(hWnd) && GetWindowTextLength(hWnd) > 0)
                {
                    found = hWnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (found == IntPtr.Zero) return false;

            if (IsIconic(found))
                ShowWindow(found, 9); // SW_RESTORE
            SetForegroundWindow(found);
            return true;
        }

        /// <summary>
        /// 写入 Firefox 的 Taskbar Tab 注册表。
        /// -taskbar-tab 只能打开"已注册"的条目（未注册时 Firefox 的重建路径会失败退出），
        /// 所以启动前必须往 &lt;profile&gt;/taskbartabs/taskbartabs.json 写一条记录。
        /// 该 profile 是本程序独占的，直接整份覆盖即可，不会影响用户自己的 Firefox。
        /// </summary>
        private static void EnsureFirefoxTaskbarTab(string profileDir, string appUrl)
        {
            // 与 Firefox 自己创建快捷方式时的参数保持一致
            string host;
            try
            {
                host = new Uri(appUrl).Host;
            }
            catch
            {
                host = "127.0.0.1";
            }

            var dir = Path.Combine(profileDir, "taskbartabs");
            Directory.CreateDirectory(dir);

            var json =
                "{\n" +
                "  \"version\": 1,\n" +
                "  \"taskbarTabs\": [\n" +
                "    {\n" +
                "      \"id\": \"" + TASKBAR_TAB_ID + "\",\n" +
                "      \"scopes\": [ { \"hostname\": \"" + host + "\" } ],\n" +
                "      \"userContextId\": 0,\n" +
                "      \"startUrl\": \"" + appUrl + "\",\n" +
                "      \"name\": \"Copilot Auto BYOK\"\n" +
                "    }\n" +
                "  ]\n" +
                "}\n";

            File.WriteAllText(Path.Combine(dir, "taskbartabs.json"), json);

            // 追加两步：Taskbar Tab 的显示模式是 minimal-ui，地址栏是 Firefox 刻意保留的
            // （窗口控制按钮也在 nav bar 里），没有开关可以关掉。这个 profile 是本程序独占的，
            // 所以用 userChrome.css 把地址栏和工具按钮隐藏，只留 favicon 与窗口控制按钮。
            var chromeDir = Path.Combine(profileDir, "chrome");
            Directory.CreateDirectory(chromeDir);
            // 自绘的第二行工具栏整体隐藏：标题和窗口按钮已经由原生标题栏负责
            // （见下面 user.js 里的 browser.tabs.inTitlebar=0），这一行只剩 favicon
            // 和几个工具按钮，隐藏后就是"标题栏 + 页面内容"的本地应用外观。
            File.WriteAllText(Path.Combine(chromeDir, "userChrome.css"),
                "/* Copilot Auto BYOK: 隐藏 Taskbar Tab 的自绘工具栏 */\n" +
                "/* 标题、图标与窗口按钮都由原生标题栏提供，这一行不再需要。 */\n" +
                ":root[taskbartab] #nav-bar {\n" +
                "  display: none !important;\n" +
                "}\n");

            // user.js 里需要打开两个 pref：
            // 1) legacyUserProfileCustomizations.stylesheets —— 否则 userChrome.css 不生效；
            // 2) browser.tabs.inTitlebar=0 —— 关掉"标签页并入标题栏"。Firefox 自绘标题栏时
            //    nav-bar 里只有 favicon / 地址栏 / 控制按钮，没有任何渲染 <title> 的元素；
            //    关掉后 Windows 会画原生标题栏，<title> 才会显示在标题栏上（位置随主题）。
            File.WriteAllText(Path.Combine(profileDir, "user.js"),
                "user_pref(\"toolkit.legacyUserProfileCustomizations.stylesheets\", true);\n" +
                "user_pref(\"browser.tabs.inTitlebar\", 0);\n");

            EnsureFirefoxTaskbarTabIcon(profileDir, appUrl);
        }

        /// <summary>
        /// 把页面 favicon 放到 Firefox 约定的位置，让标题栏/任务栏用站点图标而不是默认图标。
        /// Firefox 打开 taskbar tab 时会调用 loadSavedTaskbarTabIcon() 读取
        /// &lt;profile&gt;/taskbartabs/icons/&lt;id&gt;.ico，再 WindowsUIUtils.setWindowIcon 设成窗口图标。
        /// </summary>
        private static void EnsureFirefoxTaskbarTabIcon(string profileDir, string appUrl)
        {
            try
            {
                var iconsDir = Path.Combine(profileDir, "taskbartabs", "icons");
                Directory.CreateDirectory(iconsDir);
                var iconPath = Path.Combine(iconsDir, TASKBAR_TAB_ID + ".ico");

                if (File.Exists(iconPath) && new FileInfo(iconPath).Length > 0) return;

                // 优先用页面自己的 favicon.ico，保证标题栏图标和网页一致
                var baseUrl = GetBaseUrl(appUrl);
                if (baseUrl != null)
                {
                    try
                    {
                        // net462 目标没有 HttpClient 的默认引用，这里继续用 HttpWebRequest
#pragma warning disable SYSLIB0014
                        var request = (HttpWebRequest)WebRequest.Create(baseUrl + "/favicon.ico");
#pragma warning restore SYSLIB0014
                        request.Method = "GET";
                        request.Proxy = null;
                        request.KeepAlive = false;
                        request.Timeout = 2000;
                        request.ReadWriteTimeout = 2000;
                        using (var response = (HttpWebResponse)request.GetResponse())
                        using (var stream = response.GetResponseStream())
                        using (var file = File.Create(iconPath))
                        {
                            stream.CopyTo(file);
                        }
                        var info = new FileInfo(iconPath);
                        if (info.Exists && info.Length > 0) return;
                    }
                    catch
                    {
                        // 服务还没起来或没有 favicon.ico，走下面的兜底
                    }
                }

                // 兜底：用托盘自带的图标（同一个应用，视觉上一致）
                using (var resource = Assembly.GetExecutingAssembly()
                           .GetManifestResourceStream("copilot_auto_tray.copilot-auto-tray.ico"))
                {
                    if (resource == null) return;
                    using (var file = File.Create(iconPath))
                    {
                        resource.CopyTo(file);
                    }
                }
            }
            catch
            {
                // 图标只是外观，失败不影响窗口打开
            }
        }

        /// <summary>取 appUrl 的 scheme+host+port（去掉路径与查询串，并把通配地址换成回环）。</summary>
        private static string GetBaseUrl(string appUrl)
        {
            if (string.IsNullOrEmpty(appUrl)) return null;
            var url = appUrl.Trim();
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = "http://" + url;
            url = url.Replace("://*", "://127.0.0.1")
                     .Replace("://+", "://127.0.0.1")
                     .Replace("://0.0.0.0", "://127.0.0.1")
                     .Replace("://[::]", "://127.0.0.1");
            try
            {
                return new Uri(url).GetLeftPart(UriPartial.Authority);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 关闭由本程序打开的浏览器窗口。
        /// Chromium 识别 --app-id，Firefox 识别 -taskbar-tab；
        /// 再叠加独立 Profile 目录前缀，避免误杀用户自己的浏览器。
        /// </summary>
        private void CloseBrowser()
        {
            CloseBrowserWindows();
        }

        private static void CloseBrowserWindows()
        {
            var selfPid = Process.GetCurrentProcess().Id;
            foreach (var pair in QueryCommandLines())
            {
                if (pair.Key == selfPid) continue;
                var cmd = pair.Value;
                if (IsOurBrowserCommandLine(cmd) &&
                    cmd.IndexOf(ProfileRoot, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    KillProcess(pair.Key);
                }
            }
        }

        /// <summary>命令行里是否带本程序的窗口标记（Chromium 的 --app-id 或 Firefox 的 -taskbar-tab）。</summary>
        private static bool IsOurBrowserCommandLine(string cmd)
        {
            if (string.IsNullOrEmpty(cmd)) return false;
            // Chromium: --app-id=copilot-auto-byok
            if (cmd.IndexOf("--app-id=" + APP_ID, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            // Firefox: -taskbar-tab <uuid>（也兼容 -taskbar-tab=xxx 写法）
            if (cmd.IndexOf("-taskbar-tab " + TASKBAR_TAB_ID, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (cmd.IndexOf("-taskbar-tab=" + TASKBAR_TAB_ID, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private void ClearCache()
        {
            CloseBrowser();

            try
            {
                var baseDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Application.ProductName);
                // 覆盖 Profile、Profile-chrome、Profile-brave 等所有浏览器的独立目录
                var profileDirs = Directory.Exists(baseDir)
                    ? Directory.GetDirectories(baseDir, "Profile*")
                    : new string[0];

                if (profileDirs.Length == 0)
                {
                    ShowBalloon("缓存目录不存在，无需清除", ToolTipIcon.Info);
                    return;
                }

                var failed = new List<string>();
                foreach (var dir in profileDirs)
                {
                    if (!TryDeleteDirectory(dir, 6))
                        failed.Add(Path.GetFileName(dir));
                }

                if (failed.Count == 0)
                    ShowBalloon("缓存已清除", ToolTipIcon.Info);
                else
                    ShowBalloon("部分缓存未能清除（浏览器可能仍占用）: " + string.Join(", ", failed),
                        ToolTipIcon.Warning);
            }
            catch (Exception ex)
            {
                ShowBalloon("清除缓存失败: " + ex.Message, ToolTipIcon.Error);
            }
        }

        /// <summary>浏览器退出后文件句柄可能延迟释放，重试几次再判定失败。</summary>
        private static bool TryDeleteDirectory(string path, int attempts)
        {
            for (var i = 0; i < attempts; i++)
            {
                try
                {
                    Directory.Delete(path, true);
                    return true;
                }
                catch
                {
                    if (i == attempts - 1) break;
                    Thread.Sleep(300);
                }
            }
            return false;
        }

        private void RestartCmd()
        {
            // 重启后同样要等服务就绪再刷新窗口，否则会打开一个连不上的页面
            StartServiceAndOpenWhenReady();
        }

        private void ExitApp()
        {
            StopReadyPolling();
            StopCmd();
            CloseBrowser();
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            Application.Exit();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_readyTimer != null)
                {
                    _readyTimer.Stop();
                    _readyTimer.Dispose();
                }
                if (_notifyIcon != null) _notifyIcon.Dispose();
                if (_serviceProcess != null) _serviceProcess.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
