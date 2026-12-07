// DeepSeek Harness 管理器 (DeepSeek-Harness-Manager)
// 编译: csc /nologo /target:winexe /optimize+ /win32icon:DeepSeek-Harness.ico
//       /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
//       /r:System.Net.Http.dll /r:System.Web.Extensions.dll /r:Microsoft.Win32... (no)
//       Manager.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

[assembly: AssemblyTitle("DeepSeek Harness 管理器")]
[assembly: AssemblyDescription("DeepSeek Harness 本地服务管理器：启停/重启/日志/多实例/诊断")]
[assembly: AssemblyProduct("DeepSeek Harness Manager")]
[assembly: AssemblyCompany("DeepSeek Harness")]
[assembly: AssemblyCopyright("Copyright © 2026 DeepSeek Harness")]
[assembly: AssemblyVersion("1.2.9.0")]
[assembly: AssemblyFileVersion("1.2.9.0")]

namespace DshManager
{
    // ───────────────────────────────────────────────────────────── 程序入口
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch { try { SetProcessDPIAware(); } catch { } }

            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            { LogCrash(e.ExceptionObject as Exception); };
            Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
            { LogCrash(e.Exception); };
            try
            {
                Run(args);
            }
            catch (Exception ex)
            {
                LogCrash(ex);
                throw;
            }
        }

        static void Run(string[] args)
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) { Ui.S = Math.Max(1f, g.DpiX / 96f); }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool minimized = args.Any(a => a == "--minimized");

            if (args.Any(a => a == "--cli"))
            {
                Cli.Run(args);
                return;
            }

            // 单实例保护：静态持有互斥体直到进程退出，避免局部变量被 GC 回收后保护失效
            bool createdNew;
            SingleMutex = new Mutex(true, "DeepSeekHarnessManager.SingleInstance", out createdNew);
            if (!createdNew) return; // 已有一个实例

            Settings.Load();
            CleanupOldLogs(); // 清理 30 天前的旧日志，避免 logs 目录无限增长
            Application.Run(new AppContext(minimized));
        }

        static Mutex SingleMutex; // 静态持有，防止被 GC 释放导致"单实例"失效

        public static void ReleaseSingleMutex()
        {
            try { if (SingleMutex != null) { SingleMutex.ReleaseMutex(); } } catch { }
        }

        // 删除 logs 目录下超过 30 天的日志文件
        static void CleanupOldLogs()
        {
            try
            {
                string dir = Settings.LogsDir;
                if (!Directory.Exists(dir)) return;
                DateTime cutoff = DateTime.Now.AddDays(-30);
                foreach (string f in Directory.GetFiles(dir))
                {
                    try
                    {
                        if (File.GetLastWriteTime(f) < cutoff) File.Delete(f);
                    }
                    catch { }
                }
            }
            catch { }
        }


        static void LogCrash(Exception ex)
        {
            try
            {
                string dir = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "logs");
                Directory.CreateDirectory(dir);
                string f = Path.Combine(dir, "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
                File.WriteAllText(f, ex == null ? "unknown exception" : ex.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();
    }

    // ───────────────────────────────────────────────────────────── 统一度量
    static class Ui
    {
        public static float S = 1f;
        public static int P(float v) { return (int)Math.Round(v * S); }
    }

    // ───────────────────────────────────────────────────────────── 轻量动画器（UI 线程，16ms/帧）
    static class Anim
    {
        class Run { public float dur; public long start; public Action<float> tick; public Action done; }
        static Timer timer;
        static List<Run> runs = new List<Run>();

        public static void Start(float durMs, Action<float> tick, Action done)
        {
            if (timer == null)
            {
                timer = new Timer();
                timer.Interval = 16;
                timer.Tick += delegate { Tick(); };
            }
            runs.Add(new Run { dur = durMs, start = Environment.TickCount, tick = tick, done = done });
            if (!timer.Enabled) timer.Start();
        }

        static void Tick()
        {
            // 用真实流逝时间计算进度（不再假定 16ms/帧），系统定时器频率变化时动画速度仍准确
            long now = Environment.TickCount;
            for (int i = runs.Count - 1; i >= 0; i--)
            {
                Run r = runs[i];
                long elapsed = now - r.start;
                if (elapsed < 0) elapsed = (long)r.dur; // TickCount 回绕（约 49.7 天）：按已完成处理，避免动画永不结束
                float p = Math.Min(1f, (float)elapsed / r.dur);
                try { if (r.tick != null) r.tick(p); } catch { }
                if (p >= 1f)
                {
                    try { if (r.done != null) r.done(); } catch { }
                    runs.RemoveAt(i);
                }
            }
            if (runs.Count == 0 && timer != null) timer.Stop();
        }
    }

    // ───────────────────────────────────────────────────────────── 颜色插值
    static class ColorX
    {
        public static Color Lerp(Color a, Color b, float t)
        {
            if (t <= 0f) return a;
            if (t >= 1f) return b;
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t),
                (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t),
                (int)(a.B + (b.B - a.B) * t));
        }
    }

    // ───────────────────────────────────────────────────────────── 主题
    class Theme
    {
        public string Key;
        public Color Page, Surface, SurfaceAlt, Sidebar, Border, BorderStrong, Text, TextMuted, TextFaint;
        public Color Accent, AccentHover, AccentSoft, Ok, Warn, Err;
        public Color LogBack, LogText, LogErr, LogWarn, LogStderr;
        public bool IsDark;

        public static Theme Current = Light;

        public static readonly Theme Light = new Theme
        {
            Key = "light", IsDark = false,
            Page = Color.FromArgb(246, 247, 251),
            Surface = Color.FromArgb(214, 255, 255, 255),
            SurfaceAlt = Color.FromArgb(243, 244, 248),
            Sidebar = Color.FromArgb(239, 241, 246),
            Border = Color.FromArgb(24, 15, 23, 42),
            BorderStrong = Color.FromArgb(48, 15, 23, 42),
            Text = Color.FromArgb(24, 28, 42),
            TextMuted = Color.FromArgb(132, 140, 156),
            TextFaint = Color.FromArgb(168, 174, 188),
            Accent = Color.FromArgb(77, 107, 254),
            AccentHover = Color.FromArgb(59, 90, 246),
            AccentSoft = Color.FromArgb(30, 77, 107, 254),
            Ok = Color.FromArgb(34, 197, 94),
            Warn = Color.FromArgb(245, 158, 11),
            Err = Color.FromArgb(239, 68, 68),
            LogBack = Color.FromArgb(250, 250, 252),
            LogText = Color.FromArgb(66, 72, 88),
            LogErr = Color.FromArgb(214, 62, 62),
            LogWarn = Color.FromArgb(196, 128, 20),
            LogStderr = Color.FromArgb(203, 96, 72), // stderr 专属色（锈红，区别于错误红/警告橙）
        };

        public static readonly Theme Dark = new Theme
        {
            Key = "dark", IsDark = true,
            Page = Color.FromArgb(20, 22, 28),
            Surface = Color.FromArgb(218, 30, 33, 42),
            SurfaceAlt = Color.FromArgb(34, 37, 46),
            Sidebar = Color.FromArgb(24, 27, 34),
            Border = Color.FromArgb(42, 255, 255, 255),
            BorderStrong = Color.FromArgb(64, 255, 255, 255),
            Text = Color.FromArgb(237, 239, 244),
            TextMuted = Color.FromArgb(154, 161, 176),
            TextFaint = Color.FromArgb(110, 117, 132),
            Accent = Color.FromArgb(107, 133, 255),
            AccentHover = Color.FromArgb(126, 150, 255),
            AccentSoft = Color.FromArgb(48, 107, 133, 255),
            Ok = Color.FromArgb(61, 214, 140),
            Warn = Color.FromArgb(245, 184, 76),
            Err = Color.FromArgb(255, 107, 107),
            LogBack = Color.FromArgb(17, 18, 23),
            LogText = Color.FromArgb(196, 202, 216),
            LogErr = Color.FromArgb(255, 129, 129),
            LogWarn = Color.FromArgb(240, 197, 116),
            LogStderr = Color.FromArgb(255, 173, 138), // stderr 专属色（浅橙，区别于错误红/警告橙）
        };

        public static void Apply(string key)
        {
            if (key == "dark") Current = Dark;
            else if (key == "system") Current = SystemDark() ? Dark : Light;
            else Current = Light;
        }

        public static bool SystemDark()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v != null && (int)v == 0;
                }
            }
            catch { return false; }
        }
    }

    // ───────────────────────────────────────────────────────────── 玻璃/圆角/DPI 互操作
    static class Native
    {

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // 设置标准窗口标题栏的深色模式（DWMWA_USE_IMMERSIVE_DARK_MODE）
        public static void DwmSetAttribute(IntPtr hwnd, int attr, int value)
        {
            try
            {
                DwmSetWindowAttribute(hwnd, attr, ref value, 4);
            }
            catch { }
        }

        // 强制刷新窗口框架（非客户区/标题栏），让 DWMWA 属性立即生效
        public static void RefreshFrame(IntPtr hwnd)
        {
            try
            {
                const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }
            catch { }
        }

        // 强制整窗（含标题栏与所有子控件）立即重绘
        public static void RedrawAll(IntPtr hwnd)
        {
            try
            {
                const uint RDW_INVALIDATE = 0x1, RDW_UPDATENOW = 0x100, RDW_ALLCHILDREN = 0x80, RDW_FRAME = 0x400;
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero,
                    RDW_INVALIDATE | RDW_UPDATENOW | RDW_ALLCHILDREN | RDW_FRAME);
            }
            catch { }
        }

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        static extern bool RedrawWindow(IntPtr hWnd, IntPtr rect, IntPtr region, uint flags);


        [DllImport("uxtheme.dll", EntryPoint = "#135")]
        public static extern int SetPreferredAppMode(int mode); // 0=Default 1=AllowDark 2=ForceDark 3=ForceLight

        [DllImport("uxtheme.dll", EntryPoint = "#133")]
        public static extern bool AllowDarkModeForWindow(IntPtr hwnd, bool allow);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        public static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

        // 让某个窗口（含对话框）在深色主题下也用深色标题栏/边框。
        // 主窗体有 ApplyChrome 处理，但对话框（编辑实例/三选一删除/消息框…）不会自动跟随——
        // 实测深色下对话框标题栏仍是 255,255,255 的白条，而主窗口是 43,43,43。
        public static void ApplyDarkTitleBar(IntPtr hwnd, bool dark)
        {
            try
            {
                int v = dark ? 1 : 0;
                DwmSetAttribute(hwnd, 19, v);
                DwmSetAttribute(hwnd, 20, v);
                AllowDarkModeForWindow(hwnd, dark);
                RefreshFrame(hwnd);
            }
            catch { }
        }

        // 让标准控件的"非客户区"部件（滚动条等）跟随深色：RichTextBox 的滚动条默认是系统浅色。
        // DarkMode_Explorer 是 Win10 1809+ 的非公开主题名，失败时无副作用。
        public static void ApplyDarkScrollbars(IntPtr hwnd, bool dark)
        {
            try { SetWindowTheme(hwnd, dark ? "DarkMode_Explorer" : "Explorer", null); }
            catch { }
        }


        [DllImport("iphlpapi.dll", SetLastError = true)]
        static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int TableClass, int Reserved);

        [StructLayout(LayoutKind.Sequential)]
        struct MibTcpRowOwnerPid { public uint state, localAddr, localPort, remoteAddr, remotePort, owningPid; }

        // 返回监听指定端口的进程 PID；0 = 端口上没有监听者；-1 = 查询失败（区别于"没有监听者"，
        // 调用方据此决定能否做"无监听=已停止"的快速判定）
        public static int GetPidByPort(int port)
        {
            const int AF_INET = 2, TCP_TABLE_OWNER_PID_ALL = 5, ERROR_INSUFFICIENT_BUFFER = 122;
            // 两次调用协议：先取所需缓冲区大小，再取数据。两次调用之间 TCP 表可能增长，
            // 此时第二次调用返回 ERROR_INSUFFICIENT_BUFFER——必须重试，否则会被误判成"端口上没有监听者"。
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (size <= 0) return -1;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint rc = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (rc == ERROR_INSUFFICIENT_BUFFER) continue;
                    if (rc != 0) return -1;
                    int num = Marshal.ReadInt32(buf);
                    int stride = Marshal.SizeOf(typeof(MibTcpRowOwnerPid));
                    for (int i = 0; i < num; i++)
                    {
                        IntPtr row = new IntPtr(buf.ToInt64() + 4 + (long)i * stride);
                        MibTcpRowOwnerPid r = (MibTcpRowOwnerPid)Marshal.PtrToStructure(row, typeof(MibTcpRowOwnerPid));
                        ushort p = (ushort)((r.localPort >> 8) | ((r.localPort & 0xFF) << 8));
                        if (p == (ushort)port && r.state == 2) return (int)r.owningPid; // 2 = LISTEN
                    }
                    return 0; // 查询成功且无监听者
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return -1; // 重试后仍拿不到稳定的表
        }

        // 返回 pid → 该进程正在监听的端口列表（IPv4 TCP 表）。
        // 用途：扫描本机正在运行的 DSH 服务时，判断某个 node 进程是不是"对外提供服务的那个"
        // （dsh 会派生子进程 runner.js，它不监听任何端口，靠这一点可以把它排除掉）。
        public static Dictionary<int, List<int>> GetListeningPortsByPid()
        {
            Dictionary<int, List<int>> map = new Dictionary<int, List<int>>();
            const int AF_INET = 2, TCP_TABLE_OWNER_PID_ALL = 5, ERROR_INSUFFICIENT_BUFFER = 122;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int size = 0;
                GetExtendedTcpTable(IntPtr.Zero, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                if (size <= 0) break;
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    uint rc = GetExtendedTcpTable(buf, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (rc == ERROR_INSUFFICIENT_BUFFER) continue; // 表变大了，重试
                    if (rc != 0) break;
                    int num = Marshal.ReadInt32(buf);
                    int stride = Marshal.SizeOf(typeof(MibTcpRowOwnerPid));
                    for (int i = 0; i < num; i++)
                    {
                        IntPtr row = new IntPtr(buf.ToInt64() + 4 + (long)i * stride);
                        MibTcpRowOwnerPid r = (MibTcpRowOwnerPid)Marshal.PtrToStructure(row, typeof(MibTcpRowOwnerPid));
                        if (r.state != 2) continue; // 2 = LISTEN
                        int p = (ushort)((r.localPort >> 8) | ((r.localPort & 0xFF) << 8));
                        int pid = (int)r.owningPid;
                        List<int> ports;
                        if (!map.TryGetValue(pid, out ports)) { ports = new List<int>(); map[pid] = ports; }
                        if (!ports.Contains(p)) ports.Add(p);
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
                break;
            }
            return map;
        }
    }

    // ───────────────────────────────────────────────────────────── 配置模型
    class InstanceConfig
    {
        public string Name = "";
        public string Host = "127.0.0.1";
        public int Port = 3080;
        public bool AutoOpenBrowser = true;
        public bool Watchdog = false;
        public bool ManualStopped = false;

        public string Url { get { return "http://" + Host + ":" + Port; } }

        public string Slug
        {
            get
            {
                string s = Regex.Replace(Name, "[^a-zA-Z0-9]", "-");
                return s.ToLowerInvariant() + "-" + Port;
            }
        }
    }

    class SettingsData
    {
        public string Theme = "light";
        public bool Autostart = false;
        public bool CloseExits = false;
        public string NodePath = ""; // 用户手动指定的 node.exe（可选，适配非标准安装）
        public string DshPath = "";  // 用户手动指定的 dsh 入口脚本（可选，适配源码/自建安装）
        public string AutoNodePath = ""; // 从运行实例自动发现并持久化的 node.exe（停止后重启仍可用）
        public string AutoDshPath = "";  // 从运行实例自动发现并持久化的 dsh 入口
        public List<InstanceConfig> Instances = new List<InstanceConfig>();
    }

    static class Settings
    {
        public static SettingsData Data = new SettingsData();
        static readonly string FilePath = Path.Combine(AppDir, "config.json");
        public static string AppDir
        {
            get
            {
                string d = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                return string.IsNullOrEmpty(d) ? "." : d;
            }
        }
        public static string LogsDir { get { return Path.Combine(AppDir, "logs"); } }

        static readonly JavaScriptSerializer Js = new JavaScriptSerializer();

        public static void Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    Data = Js.Deserialize<SettingsData>(File.ReadAllText(FilePath, Encoding.UTF8));
                    if (Data.Instances == null) Data.Instances = new List<InstanceConfig>();
                    if (Data.Instances.Count == 0)
                        Data.Instances.Add(DefaultInstance());
                    foreach (InstanceConfig c in Data.Instances)
                    {
                        if (c.Name == null) c.Name = "";
                        if (c.Host == null || c.Host.Length == 0) c.Host = "127.0.0.1";
                        if (c.Port <= 0 || c.Port > 65535) c.Port = 3080;
                    }
                }
                else
                {
                    Data = new SettingsData();
                    Data.Instances.Add(DefaultInstance());
                }
            }
            catch { Data = new SettingsData(); Data.Instances.Add(DefaultInstance()); }
            Theme.Apply(Data.Theme);
        }

        static InstanceConfig DefaultInstance()
        {
            return new InstanceConfig { Name = "本地实例", Host = "127.0.0.1", Port = 3080, AutoOpenBrowser = true, Watchdog = true };
        }

        public static void Save()
        {
            try
            {
                lock (typeof(Settings))
                {
                    File.WriteAllText(FilePath, Js.Serialize(Data), Encoding.UTF8);
                }
            }
            catch { }
        }

        // 追加一行到 logs\manager.log（带时间戳）；供 SafeInvoke 等吞异常处记录现场，避免问题完全隐形
        public static void Log(string msg)
        {
            try
            {
                if (!Directory.Exists(LogsDir)) Directory.CreateDirectory(LogsDir);
                File.AppendAllText(Path.Combine(LogsDir, "manager.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }

    // ───────────────────────────────────────────────────────────── 服务控制
    enum SvcState { Unknown, Stopped, Starting, Running, Occupied, Error }

    class InstanceRuntime
    {
        public InstanceConfig Cfg;
        public SvcState State = SvcState.Unknown;
        public int Pid;
        public DateTime StartedAt;
        public DateTime LastOkStart; // 最近一次成功启动的时间（看门狗据此判断"崩溃恢复"）
        public int FailCount;        // 连续启动失败次数（看门狗据此停止骚扰）
        public string DiscNode = ""; // 运行中自动发现的 node.exe（本次会话缓存）
        public string DiscDsh = "";  // 运行中自动发现的 dsh 入口
        public bool DiscTried;       // 是否已尝试过发现（避免每轮轮询重复 WMI 查询）
        public long MemMb;
        public bool Busy;
        public string LastError = "";
        public Process Proc;
        public StreamWriter SwOut, SwErr;
        public string AuthUrl = ""; // dsh 0.1.2-rc+ 启动时打印的带令牌访问 URL（http://host:port/?token=...）
        public readonly object LogLock = new object(); // 保护 SwOut/SwErr 的写入与 Dispose，避免回调线程与 Stop/Detect 并发
        public long DetectSeq;       // 已发出的探测序号（仅 UI 线程读写）
        public long DetectApplied;   // 已回写 UI 的最大探测序号（仅 UI 线程读写）：丢弃更旧的乱序结果
        public bool Detecting;       // 是否已有探测在途（仅 UI 线程读写）：避免同一实例探测叠加
        public int DetectStart;      // 在途探测的发起时刻（Environment.TickCount，仅 UI 线程读写）

        // 作废所有在途探测结果（启停/安装等已直接改状态的操作前调用）：
        // 把"已回写序号"抬到当前发出的序号之上，任何此前发出的探测回来都会被丢弃。
        public void InvalidateProbes() { DetectApplied = ++DetectSeq; }
    }

    static class DshService
    {
        public static string NodeExe = "";
        public static string BinJs = "";
        public static string NodeVersion = "";
        public static string DshVersion = "";
        public static string ResolveError = "";
        public static string ResolveWarn = ""; // 手动路径失效/回退等非致命提示（诊断页黄字展示）
        static readonly object ResolveLock = new object(); // Resolve 会写静态解析结果，串行化避免并发覆盖

        public static string FindNodeExe()
        {
            // 1. 用户手动指定的路径
            try
            {
                if (Settings.Data.NodePath.Length > 0 && File.Exists(Settings.Data.NodePath)) return Settings.Data.NodePath;
            }
            catch { }
            // 2. 随包分发的便携 Node（runtime\node\node.exe），对方无需安装 Node.js
            try
            {
                string bundled = Path.Combine(Settings.AppDir, "runtime", "node", "node.exe");
                if (File.Exists(bundled)) return bundled;
            }
            catch { }
            // 3. 系统 PATH
            try
            {
                var c = Environment.GetEnvironmentVariable("PATH");
                if (c != null)
                {
                    foreach (string dir in c.Split(';'))
                    {
                        if (dir.Length == 0) continue;
                        string p = Path.Combine(dir.Trim('"'), "node.exe");
                        if (File.Exists(p)) return p;
                    }
                }
            }
            catch { }
            return "";
        }

        public static string FindBinJs()
        {
            // 1. 用户手动指定的路径（适配源码仓库/自建安装等非标准方式）
            try
            {
                if (Settings.Data.DshPath.Length > 0 && File.Exists(Settings.Data.DshPath)) return Settings.Data.DshPath;
            }
            catch { }
            // 2. PATH 上的 dsh 命令 → npm 安装布局
            try
            {
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string dir in path.Split(';'))
                {
                    if (dir.Length == 0) continue;
                    string d = dir.Trim('"');
                    if (!File.Exists(Path.Combine(d, "dsh.cmd")) && !File.Exists(Path.Combine(d, "dsh"))) continue;
                    string bin = Path.GetFullPath(Path.Combine(d, "..", "@deepseek-ai", "dsh", "lib", "bin.js"));
                    if (File.Exists(bin)) return bin;
                }
            }
            catch { }
            // 3. npm 全局安装目录（npm root -g 探测）——常驻安装，清理 npm 缓存不受影响，无需用户配 PATH
            try
            {
                string node = FindNodeExe();
                if (node.Length > 0)
                {
                    string npm = Path.Combine(Path.GetDirectoryName(node), "npm.cmd");
                    if (File.Exists(npm))
                    {
                        string globalRoot = RunCapture(npm, "root -g").Trim();
                        if (globalRoot.Length > 0)
                        {
                            string bin = Path.Combine(globalRoot, "@deepseek-ai", "dsh", "lib", "bin.js");
                            if (File.Exists(bin)) return bin;
                        }
                    }
                }
            }
            catch { }
            // 4. npx 缓存（旧版安装布局，向后兼容）
            try
            {
                string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "npm-cache", "_npx");
                if (Directory.Exists(local))
                {
                    foreach (string dir in Directory.GetDirectories(local).OrderByDescending(x => Directory.GetLastWriteTime(x)))
                    {
                        string bin = Path.Combine(dir, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js");
                        if (File.Exists(bin)) return bin;
                    }
                }
            }
            catch { }
            return "";
        }

        // 读取指定进程的命令行（WMI）
        public static string GetProcessCommandLine(int pid)
        {
            try
            {
                using (var searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
                {
                    foreach (var o in searcher.Get())
                    {
                        object v = o["CommandLine"];
                        if (v != null) return v.ToString();
                    }
                }
            }
            catch { }
            return "";
        }

        // 从命令行解析出 node.exe 与 dsh 入口脚本。
        // 典型形态：node.exe "<...>\@deepseek-ai\dsh\lib\bin.js" web --host ... --port ...
        //           或：node.exe "<仓库>\packages\dsh\dist\bin.js" web ...
        public static void ParseLaunchCommand(string cmd, out string node, out string dsh)
        {
            node = "";
            dsh = "";
            if (string.IsNullOrEmpty(cmd)) return;
            List<string> tokens = new List<string>();
            StringBuilder cur = new StringBuilder();
            bool inQ = false;
            for (int i = 0; i < cmd.Length; i++)
            {
                char ch = cmd[i];
                if (ch == '"') { inQ = !inQ; if (!inQ && cur.Length > 0) { tokens.Add(cur.ToString()); cur.Length = 0; } }
                else if (ch == ' ' && !inQ) { if (cur.Length > 0) { tokens.Add(cur.ToString()); cur.Length = 0; } }
                else cur.Append(ch);
            }
            if (cur.Length > 0) tokens.Add(cur.ToString());

            // 找 node.exe
            foreach (string t in tokens)
            {
                string tt = t.Trim();
                if (tt.Length > 0 && tt.EndsWith("node.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(tt))
                {
                    node = tt;
                    break;
                }
            }
            // 找 dsh 入口：node 之后第一个存在的 .js/.mjs/.cjs 文件；否则任何含 bin.js 或名为 dsh 的脚本
            int startIdx = 0;
            for (int i = 0; i < tokens.Count; i++) { if (tokens[i] == node) { startIdx = i + 1; break; } }
            for (int i = startIdx; i < tokens.Count; i++)
            {
                string t = tokens[i].Trim();
                if (t.Length == 0) continue;
                if (t.StartsWith("-")) continue; // 跳过参数
                if (t.EndsWith(".js") || t.EndsWith(".mjs") || t.EndsWith(".cjs"))
                {
                    if (File.Exists(t)) { dsh = t; break; }
                }
            }
            if (dsh.Length == 0)
            {
                foreach (string t in tokens)
                {
                    string tt = t.Trim();
                    if (tt.Length > 0 && (tt.EndsWith(".js") || tt.EndsWith(".mjs") || tt.EndsWith(".cjs")) &&
                        File.Exists(tt) && (tt.IndexOf("bin.js", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                            tt.IndexOf("dsh", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        dsh = tt;
                        break;
                    }
                }
            }
        }

        // 从"正在运行的实例"反向发现 node 与 dsh 路径（适配任意安装方式：源码仓库/绿色包等）
        // 发现结果同时持久化到配置，供停止后重启 / 管理器重启后使用。
        public static void DiscoverFromRunning(InstanceRuntime rt)
        {
            try
            {
                int pid = rt.Pid != 0 ? rt.Pid : Native.GetPidByPort(rt.Cfg.Port);
                if (pid <= 0) return; // <=0：没有监听者，或 TCP 表查询失败（-1）
                string cmd = GetProcessCommandLine(pid);
                string node, dsh;
                ParseLaunchCommand(cmd, out node, out dsh);
                rt.DiscTried = true;
                if (rt.DiscNode.Length == 0 && node.Length > 0) rt.DiscNode = node;
                if (rt.DiscDsh.Length == 0 && dsh.Length > 0) rt.DiscDsh = dsh;
                if (NodeExe.Length == 0 && node.Length > 0) NodeExe = node;
                if (BinJs.Length == 0 && dsh.Length > 0) BinJs = dsh;
                // 持久化（供停止后重启/下次启动使用）
                bool changed = false;
                if (node.Length > 0 && Settings.Data.AutoNodePath != node) { Settings.Data.AutoNodePath = node; changed = true; }
                if (dsh.Length > 0 && Settings.Data.AutoDshPath != dsh) { Settings.Data.AutoDshPath = dsh; changed = true; }
                if (changed) Settings.Save();
                if (NodeExe.Length > 0 && BinJs.Length > 0)
                {
                    try { NodeVersion = RunCapture(NodeExe, "--version").Trim(); } catch { }
                    try { DshVersion = RunCapture(NodeExe, "\"" + BinJs + "\" --version").Trim(); } catch { }
                }
            }
            catch { }
        }

        public static bool Resolve() { return Resolve(null); }

        public static bool Resolve(InstanceRuntime rt)
        {
            string node, dsh;
            return Resolve(rt, out node, out dsh);
        }

        // 解析并返回本次成对的 node/dsh：启动等调用方使用局部值，
        // 避免“解析返回后再读静态字段”的窗口里被其它线程的解析覆盖（导致 node/dsh 组合错配）。
        public static bool Resolve(InstanceRuntime rt, out string node, out string dsh)
        {
            lock (ResolveLock)
            {
                bool ok = ResolveCore(rt);
                node = NodeExe;
                dsh = BinJs;
                return ok;
            }
        }

        static bool ResolveCore(InstanceRuntime rt)
        {
            // 优先级（node 与 dsh 尽量成对匹配，避免"发现到仓库 dsh 却用自带 node"的错配）：
            // 1) 用户手动指定  2) 运行实例发现（已知能工作的组合）  3) 持久化的自动发现  4) 标准查找(自带node/PATH/npx缓存)  5) 实时发现
            ResolveWarn = "";
            string node = "";
            string dsh = "";
            // 1) 用户手动指定（文件不存在时记录回退原因，诊断页黄字提示，避免用户误以为手动路径仍生效）
            if (Settings.Data.NodePath.Length > 0)
            {
                if (File.Exists(Settings.Data.NodePath)) node = Settings.Data.NodePath;
                else ResolveWarn = "手动指定的 node.exe 不存在：" + Settings.Data.NodePath + "（已回退到自动查找）";
            }
            if (Settings.Data.DshPath.Length > 0)
            {
                if (File.Exists(Settings.Data.DshPath)) dsh = Settings.Data.DshPath;
                else ResolveWarn += (ResolveWarn.Length > 0 ? "\n" : "") +
                    "手动指定的 dsh 入口不存在：" + Settings.Data.DshPath + "（已回退到自动查找）";
            }
            // 2) 本次会话运行实例发现（成对）
            if (rt != null)
            {
                if (node.Length == 0 && rt.DiscNode.Length > 0 && File.Exists(rt.DiscNode)) node = rt.DiscNode;
                if (dsh.Length == 0 && rt.DiscDsh.Length > 0 && File.Exists(rt.DiscDsh)) dsh = rt.DiscDsh;
            }
            // 3) 之前持久化的自动发现（管理器重启后仍可用）
            if (node.Length == 0 && Settings.Data.AutoNodePath.Length > 0 && File.Exists(Settings.Data.AutoNodePath)) node = Settings.Data.AutoNodePath;
            if (dsh.Length == 0 && Settings.Data.AutoDshPath.Length > 0 && File.Exists(Settings.Data.AutoDshPath)) dsh = Settings.Data.AutoDshPath;
            // 4) 标准查找：自带便携 Node / PATH / npm 缓存
            if (node.Length == 0) node = FindNodeExe();
            if (dsh.Length == 0) dsh = FindBinJs();
            // 5) 实时反向发现（实例正在运行时）
            if ((node.Length == 0 || dsh.Length == 0) && rt != null)
            {
                DiscoverFromRunning(rt);
                if (node.Length == 0 && rt.DiscNode.Length > 0 && File.Exists(rt.DiscNode)) node = rt.DiscNode;
                if (dsh.Length == 0 && rt.DiscDsh.Length > 0 && File.Exists(rt.DiscDsh)) dsh = rt.DiscDsh;
            }
            NodeExe = node;
            BinJs = dsh;
            if (NodeExe.Length == 0 && BinJs.Length == 0)
            {
                ResolveError = "未找到 node.exe 和 dsh。请确认程序自带 runtime\\node 目录完整（便携版已内置 Node.js）；" +
                               "或在「诊断」页点击「一键安装 dsh」（需联网一次）。";
                return false;
            }
            if (NodeExe.Length == 0)
            {
                ResolveError = "未找到 node.exe。请确认程序自带 runtime\\node 目录完整（便携版已内置 Node.js），" +
                               "或安装 Node.js 并加入系统 PATH。";
                return false;
            }
            if (BinJs.Length == 0)
            {
                ResolveError = "已找到 node（" + NodeExe + "），但未找到 dsh（@deepseek-ai/dsh）。" +
                               "请在「诊断」页点击「一键安装 dsh」（需联网一次）。";
                return false;
            }
            try
            {
                NodeVersion = RunCapture(NodeExe, "--version").Trim();
                DshVersion = RunCapture(NodeExe, "\"" + BinJs + "\" --version").Trim();
            }
            catch { }
            ResolveError = "";
            return true;
        }

        public static string RunCapture(string file, string args, int timeoutMs = 8000)
        {
            bool timedOut;
            return RunCapture(file, args, timeoutMs, out timedOut);
        }

        // 带超时标记的版本：调用方需要区分“超时无响应”和“输出无效”时使用
        public static string RunCapture(string file, string args, int timeoutMs, out bool timedOut)
        {
            timedOut = false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = file;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8; // npx/npm 输出 UTF-8，避免中文乱码
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (Process p = Process.Start(psi))
                {
                    // 异步同时读 stdout/stderr，避免管道缓冲写满导致的死锁；WaitForExit(timeout) 才是真超时
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs))
                    {
                        timedOut = true;
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(2000); } catch { }
                        return ""; // 超时，丢弃不完整输出
                    }
                    string o = outTask.Result; // 进程已退出，流已关闭，Result 立即返回
                    string e = errTask.Result;
                    return (o + e).Trim();
                }
            }
            catch { return ""; }
        }

        // 流式运行：stdout/stderr 逐行回调（后台线程触发），进程结束后回调 onExit(timedOut)。
        // 用于安装等长耗时命令：让用户实时看到输出，而不是长时间静默。
        // timeoutMs > 0 时启用整体超时：超时后强制 Kill 进程并回调 onExit(true)，避免永久卡住。
        public static void RunStream(string file, string args, Action<string> onStdout, Action<string> onStderr, Action<bool> onExit, int timeoutMs = 0)
        {
            bool exited = false; // 防重入：正常退出 / 超时 / 启动失败 三路径只回调一次 onExit
            System.Threading.Timer killTimer = null;
            Process p = null;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = file;
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8; // npx/npm 输出 UTF-8，避免中文乱码
                psi.StandardErrorEncoding = Encoding.UTF8;
                p = Process.Start(psi);
                if (timeoutMs > 0)
                {
                    killTimer = new System.Threading.Timer(delegate
                    {
                        if (exited) return;
                        exited = true;
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(2000); } catch { }
                        try { p.Dispose(); } catch { }
                        try { if (killTimer != null) killTimer.Dispose(); } catch { }
                        if (onExit != null) onExit(true);
                    }, null, timeoutMs, System.Threading.Timeout.Infinite);
                }
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null && onStdout != null) onStdout(e.Data);
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null && onStderr != null) onStderr(e.Data);
                };
                p.EnableRaisingEvents = true;
                p.Exited += delegate
                {
                    if (exited) return;
                    exited = true;
                    // 稍等片刻让最后的输出行排空，再收尾
                    try { p.WaitForExit(800); } catch { }
                    try { if (killTimer != null) killTimer.Dispose(); } catch { }
                    try { p.Dispose(); } catch { } // 显式释放进程句柄
                    if (onExit != null) onExit(false);
                };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
            catch
            {
                if (!exited)
                {
                    exited = true;
                    try { if (killTimer != null) killTimer.Dispose(); } catch { }
                    if (onExit != null) onExit(false);
                }
            }
        }

        // 探测 URL 是否为 DSH 实例。
        // dsh 0.1.2-rc 起新增令牌鉴权：根路径无 token/无 Cookie 一律 401
        // （"dsh web authentication required..."——该响应本身即证明 dsh web 已在线）；
        // 带 token 访问会被 303 种会话 Cookie 后跳转到干净根路径，需用 CookieContainer
        // 跟随重定向并携带 Cookie，最终 200 页面含 __DSH_BOOT__ 标记。
        // 兼容：旧版无鉴权，直接 200 + 标记。
        public static bool Probe(string url)
        {
            int code = 0;
            string body = "";
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 2500;
                req.ReadWriteTimeout = 2500;
                req.UserAgent = "DSH-Manager/1.0";
                req.CookieContainer = new CookieContainer(); // 跟随 303 重定向时保留服务端种下的 Cookie
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    code = (int)resp.StatusCode;
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        body = sr.ReadToEnd();
                }
            }
            catch (WebException wex)
            {
                try
                {
                    using (HttpWebResponse er = (HttpWebResponse)wex.Response)
                    {
                        if (er == null) return false;
                        code = (int)er.StatusCode;
                        using (StreamReader sr = new StreamReader(er.GetResponseStream(), Encoding.UTF8))
                            body = sr.ReadToEnd();
                    }
                }
                catch { return false; }
            }
            catch { return false; }

            // dsh 在线判定：
            // 1) 200 + 应用标记（旧版根路径 / 新版带 Cookie 握手后的页面）
            if (code >= 200 && code < 300 &&
                (body.IndexOf("__DSH_BOOT__", StringComparison.Ordinal) >= 0 ||
                 body.IndexOf("@deepseek-ai", StringComparison.Ordinal) >= 0))
                return true;
            // 2) dsh 鉴权服务器自身的 401：无 token 时也证明 dsh web 已在线（0.1.2-rc+）
            if (code == 401 && body.IndexOf("authentication required", StringComparison.Ordinal) >= 0)
                return true;
            return false;
        }

        // 从最新 .out.log 解析 dsh 打印的带令牌 URL（http://host:port/?token=...）。
        // 覆盖"管理器重启后服务已在运行"等启动时 stdout 未捕获到令牌的场景；
        // 已捕获则立即返回。令牌按进程激活生成，最新日志对应最新一次运行。
        public static void EnsureAuthUrl(InstanceRuntime rt)
        {
            if (rt.AuthUrl.Length > 0 || rt.Pid == 0) return;
            try
            {
                string pat = rt.Cfg.Slug + "-*.out.log";
                string[] files = Directory.GetFiles(Settings.LogsDir, pat);
                Array.Sort(files, delegate(string a, string b)
                {
                    return Directory.GetLastWriteTime(a).CompareTo(Directory.GetLastWriteTime(b));
                });
                for (int i = files.Length - 1; i >= 0 && rt.AuthUrl.Length == 0; i--)
                {
                    try
                    {
                        // 日志文件可能正被管理器自己的 StreamWriter(FileShare.ReadWrite) 写入：
                        // File.ReadAllLines 默认 FileShare.Read 会撞共享冲突抛 IOException（被外层吞掉，
                        // 兜底抓令牌实际失效）。必须用 FileShare.ReadWrite 流式读。
                        using (FileStream fs = new FileStream(files[i], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                        {
                            string l;
                            while (rt.AuthUrl.Length == 0 && (l = sr.ReadLine()) != null)
                            {
                                Match m = Regex.Match(l, @"https?://[^\s'""><\u001b]+");
                                if (m.Success && m.Value.IndexOf("?token=", StringComparison.Ordinal) >= 0)
                                    rt.AuthUrl = m.Value;
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

                // 绑定地址是否为 IPv4 字面量（127.0.0.1 / 0.0.0.0 / 192.168.x.x …）。
        // 只有 IPv4 字面量才可用 IPv4 TCP 表判定"端口上有没有监听者"；主机名/IPv6 监听
        // 不出现在 IPv4 表中，此时必须走 HTTP 探测，否则会误报"已停止"。
        static bool IsIpv4Literal(string host)
        {
            IPAddress a;
            return IPAddress.TryParse(host, out a) && a.AddressFamily == AddressFamily.InterNetwork;
        }

        public static SvcState Detect(InstanceRuntime rt)
        {
            try
            {
                if (rt.Proc != null && rt.Proc.HasExited)
                {
                    try { rt.Proc.Dispose(); } catch { }
                    rt.Proc = null;
                    lock (rt.LogLock)
                    {
                        if (rt.SwOut != null) { try { rt.SwOut.Dispose(); } catch { } rt.SwOut = null; }
                        if (rt.SwErr != null) { try { rt.SwErr.Dispose(); } catch { } rt.SwErr = null; }
                    }
                }

                // 先读本机 TCP 监听表判断端口有没有监听者（本地 API，耗时 ~0ms）。
                // 没有监听者时不必再做 HTTP 探测：向未监听的端口发 HTTP 请求要等 TCP 连接失败，
                // 本机实测单次约 2.05s（长于 2s 轮询间隔），正是"未启动服务时一直显示检测中"的成因。
                // pid < 0 = 查询失败：此时不能断言"端口无人监听"，退回 HTTP 探测保证不漏判。
                int pid = Native.GetPidByPort(rt.Cfg.Port);
                if (pid == 0 && IsIpv4Literal(rt.Cfg.Host))
                {
                    if (rt.Proc != null) return SvcState.Starting; // 进程已起但尚未监听：仍在启动中
                    rt.Pid = 0;
                    return SvcState.Stopped;
                }

                if (Probe(rt.AuthUrl.Length > 0 ? rt.AuthUrl : rt.Cfg.Url))
                {
                    if (rt.Pid == 0 && pid > 0) rt.Pid = pid;
                    EnsureAuthUrl(rt); // 补抓带令牌 URL（启动时漏抓/管理器重启后服务已在跑）
                    return SvcState.Running;
                }
                if (rt.Proc != null) return SvcState.Starting;
                if (pid > 0)
                {
                    rt.Pid = pid;
                    return SvcState.Occupied;
                }
                return SvcState.Stopped;
            }
            catch { return SvcState.Error; }
        }

        public static bool Start(InstanceRuntime rt, Action<string> log)
        {
            rt.LastError = "";
            rt.AuthUrl = ""; // 每次启动进程都会生成新的访问令牌，旧令牌作废
            try
            {
                string node, dsh;
                if (!Resolve(rt, out node, out dsh))
                {
                    rt.LastError = ResolveError;
                    return false;
                }
                if (!Directory.Exists(Settings.LogsDir)) Directory.CreateDirectory(Settings.LogsDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string outFile = Path.Combine(Settings.LogsDir, rt.Cfg.Slug + "-" + stamp + ".out.log");
                string errFile = Path.Combine(Settings.LogsDir, rt.Cfg.Slug + "-" + stamp + ".err.log");

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = node;
                psi.Arguments = "\"" + dsh + "\" web --host " + rt.Cfg.Host + " --port " + rt.Cfg.Port;
                psi.WorkingDirectory = Settings.AppDir;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                Process p = Process.Start(psi);
                rt.Proc = p;
                rt.Pid = p.Id;
                rt.StartedAt = DateTime.Now;

                FileStream fo = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                rt.SwOut = new StreamWriter(fo, new UTF8Encoding(false));
                rt.SwOut.AutoFlush = true;
                FileStream fe = new FileStream(errFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                rt.SwErr = new StreamWriter(fe, new UTF8Encoding(false));
                rt.SwErr.AutoFlush = true;

                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    try
                    {
                        if (e.Data == null) return;
                        // 写日志与 Stop/Detect 的 Dispose 可能并发：锁内判空，且整体 try/catch，
                        // 避免 .NET 4.8 线程池线程上的未处理异常终止管理器进程
                        lock (rt.LogLock)
                        {
                            if (rt.SwOut != null) rt.SwOut.WriteLine(e.Data);
                        }
                        // dsh 0.1.2-rc+ 启动时打印带令牌 URL（http://host:port/?token=...），捕获供探测/打开浏览器使用
                        if (rt.AuthUrl.Length == 0)
                        {
                            Match m = Regex.Match(e.Data, @"https?://[^\s'""><\u001b]+");
                            if (m.Success && m.Value.IndexOf("?token=", StringComparison.Ordinal) >= 0)
                                rt.AuthUrl = m.Value;
                        }
                    }
                    catch { }
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    try
                    {
                        if (e.Data == null) return;
                        lock (rt.LogLock)
                        {
                            if (rt.SwErr != null) rt.SwErr.WriteLine(e.Data);
                        }
                    }
                    catch { }
                };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                if (log != null) log("已启动进程 PID " + p.Id + "：" + rt.Cfg.Url);
                return true;
            }
            catch (Exception ex)
            {
                rt.LastError = ex.Message;
                return false;
            }
        }

        // 结束整棵进程树（dsh 会派生子进程，只杀父进程会留下孤儿继续占用端口）。
        // 停服与"停止未纳管的 DSH 服务"共用这一条路径。
        public static bool KillProcessTree(int pid)
        {
            if (pid <= 0) return false;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "taskkill.exe";
                psi.Arguments = "/PID " + pid + " /T /F";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                using (Process tp = Process.Start(psi)) { tp.WaitForExit(5000); }
                return true;
            }
            catch { return false; }
        }

        public static void Stop(InstanceRuntime rt, bool manual)
        {
            // 先取本地引用并摘掉 rt.Proc：在途探测（Detect）可能同时检查/Dispose 并置空 rt.Proc，
            // 直接用 rt.Proc 会在"判空之后、使用之前"变成 null 抛异常，
            // 而下面整体是一个 try/catch —— 异常会导致 taskkill/ManualStopped 全被跳过。
            Process proc = rt.Proc;
            rt.Proc = null;
            // 手动停止的标记在 UI 线程（StopAsync）已先置位；这里再兜一次，逻辑与 manual 参数一致
            if (manual) rt.Cfg.ManualStopped = true;
            try
            {
                int pid = 0;
                if (proc != null && !proc.HasExited) pid = proc.Id;
                else
                {
                    int byPort = Native.GetPidByPort(rt.Cfg.Port);
                    if (byPort > 0) pid = byPort; // -1 = 查询失败，不做处理
                }
                if (pid != 0) KillProcessTree(pid);
                if (proc != null)
                {
                    try { proc.CancelOutputRead(); proc.CancelErrorRead(); } catch { }
                    try { proc.Kill(); } catch { }
                    try { proc.WaitForExit(2000); } catch { }
                    try { proc.Dispose(); } catch { }
                }
                lock (rt.LogLock)
                {
                    if (rt.SwOut != null) { try { rt.SwOut.Dispose(); } catch { } rt.SwOut = null; }
                    if (rt.SwErr != null) { try { rt.SwErr.Dispose(); } catch { } rt.SwErr = null; }
                }
                rt.Pid = 0;
            }
            catch { }
        }

        // ── 扫描本机正在运行的 DSH 服务 ──
        // 背景：管理器只认 config.json 里的实例，删掉实例（或从别的启动器/命令行起的服务）
        // 就成了"看不见的服务"——进程还在跑、端口还占着，但界面上无处可查。
        // 判据（两级，缺一不可）：
        //   1) 命令行是 dsh 的 CLI 入口（.../@deepseek-ai/dsh/lib/bin.js，排除 dsh 自己派生的
        //      node_modules\...\runner.js 子进程——实测它会作为另一个 node.exe 出现）；
        //   2) 该进程确实在监听 TCP 端口（runner.js 不监听）。
        public class LocalDshService
        {
            public int Pid;
            public int Port;        // 0 = 未识别到监听端口
            public long MemMb;
            public DateTime StartedAt;
            public string CmdLine = "";
        }

        public static List<LocalDshService> ScanLocalServices()
        {
            List<LocalDshService> res = new List<LocalDshService>();
            try
            {
                Dictionary<int, List<int>> listeners = Native.GetListeningPortsByPid();
                using (System.Management.ManagementObjectSearcher searcher = new System.Management.ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine, WorkingSetSize, CreationDate FROM Win32_Process WHERE Name='node.exe'"))
                {
                    foreach (System.Management.ManagementBaseObject mo in searcher.Get())
                    {
                        try
                        {
                            int pid = Convert.ToInt32(mo["ProcessId"]);
                            string cmd = (mo["CommandLine"] as string) ?? "";
                            if (cmd.Length == 0) continue;

                            string node, entry;
                            ParseLaunchCommand(cmd, out node, out entry);
                            if (entry.Length == 0) continue;
                            string e = entry.ToLowerInvariant();
                            // 只认 dsh CLI 入口（bin.js）；runner.js 之类的内部子进程在此被排除
                            if (!e.EndsWith("bin.js") || e.IndexOf("dsh", StringComparison.Ordinal) < 0) continue;

                            List<int> ports;
                            bool hasPort = listeners.TryGetValue(pid, out ports) && ports != null && ports.Count > 0;
                            if (!hasPort) continue; // 不监听端口 = 不是对外服务

                            // 端口优先取启动命令里的 --port（更权威），否则用监听表中的端口
                            int port = ports[0];
                            Match pm = Regex.Match(cmd, @"--port\s+(\d{1,5})");
                            if (pm.Success)
                            {
                                int p2;
                                if (int.TryParse(pm.Groups[1].Value, out p2) && p2 > 0) port = p2;
                            }

                            LocalDshService s = new LocalDshService();
                            s.Pid = pid;
                            s.Port = port;
                            s.CmdLine = cmd;
                            try { s.MemMb = Convert.ToInt64(mo["WorkingSetSize"]) / (1024 * 1024); } catch { }
                            try { s.StartedAt = System.Management.ManagementDateTimeConverter.ToDateTime(mo["CreationDate"] as string); } catch { }
                            res.Add(s);
                        }
                        catch { }
                    }
                }
            }
            catch { }
            res.Sort(delegate(LocalDshService a, LocalDshService b) { return a.Port.CompareTo(b.Port); });
            return res;
        }
    }

    // ───────────────────────────────────────────────────────────── 更新检测
    // 检测 dsh（npm registry）与管理器自身（GitHub Releases）是否有新版本；
    // 版本比较用数字段 semver（支持 0.1.0-rc.7 / 1.1.1.0，rc.9 vs rc.10 不会比错）。
    static class UpdateService
    {
        public static string DshLatest = "";        // npm latest 标签版本（默认升级轨，稳定/推荐版，""=未查到）
        public static string DshNext = "";          // npm next 标签版本（可选预览轨，含破坏性变更，仅当高于 latest 时非空）
        public static string ManagerLatest = "";    // GitHub 最新管理器版本，无 v 前缀
        public static string ManagerLatestUrl = ""; // 便携包 zip 下载地址
        public static string ManagerChecksumsUrl = ""; // checksums.txt 资产地址（可能为空）
        public static bool Checked;                 // 本次会话是否已自动检查过

        // ── HTTP 工具 ──
        public static string HttpGet(string url)
        {
            try
            {
                // .NET Framework 4.8 默认 TLS 协商可能过低，npm registry / GitHub API 均要求
                // TLS 1.2+，不显式启用会报"未能创建 SSL/TLS 安全通道"，导致检查失败。
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Timeout = 10000;
                req.ReadWriteTimeout = 10000;
                req.UserAgent = "DSH-Manager/" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch { return ""; }
        }

        // ── 版本比较：a < b 返回 -1，相等 0，a > b 返回 1 ──
        // 规则：先比主版本数字段；主版本相同则 正式版 > 预发布(rc)；同为预发布比 rc 序号。
        public static int CompareVersions(string a, string b)
        {
            if (a == b) return 0;
            string coreA = a, coreB = b, preA = "", preB = "";
            int da = a.IndexOf('-'), db = b.IndexOf('-');
            if (da >= 0) { coreA = a.Substring(0, da); preA = a.Substring(da + 1); }
            if (db >= 0) { coreB = b.Substring(0, db); preB = b.Substring(db + 1); }
            int c = CompareCore(coreA, coreB);
            if (c != 0) return c;
            bool hasA = preA.Length > 0, hasB = preB.Length > 0;
            if (hasA != hasB) return hasA ? -1 : 1; // 正式版(无预发布)更大
            if (!hasA) return 0;
            return LastNum(preA).CompareTo(LastNum(preB));
        }

        static int CompareCore(string a, string b)
        {
            string[] sa = a.Split('.'), sb = b.Split('.');
            int n = Math.Max(sa.Length, sb.Length);
            for (int i = 0; i < n; i++)
            {
                int x = 0, y = 0;
                if (i < sa.Length) int.TryParse(sa[i], out x);
                if (i < sb.Length) int.TryParse(sb[i], out y);
                if (x != y) return x < y ? -1 : 1;
            }
            return 0;
        }

        static int LastNum(string pre)
        {
            string[] parts = pre.Split('.');
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                int n; if (int.TryParse(parts[i], out n)) return n;
            }
            return 0;
        }

        // ── 查 dsh 版本（npm registry，公开接口）──
        // 双轨检测：@deepseek-ai/dsh 只发布 0.1.0-rc.x 预发布版本，官方把推荐版挂在 latest 标签、
        // 预览版挂在 next 标签（实测 rc.8=next、rc.7=latest）。默认升级只跟随 latest（稳定轨），
        // next（预览轨）作为"可选更新"，由用户自行决定是否冒险升级。
        // 因此读取完整 packument：DshLatest=latest 标签版本（缺失时取全部版本最高者），
        // DshNext=next 标签版本（仅当确实高于 latest 时才视为可选预览版）。
        // 返回 DshLatest，供既有调用兼容。
        public static string CheckDsh()
        {
            string body = HttpGet("https://registry.npmjs.org/@deepseek-ai/dsh");
            if (body.Length == 0) { DshLatest = ""; DshNext = ""; return ""; }
            try
            {
                // JavaScriptSerializer 非线程安全，检测可能在后台线程并发调用，每次新建
                Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(body) as Dictionary<string, object>;
                if (d == null) { DshLatest = ""; DshNext = ""; return ""; }
                string latest = "", next = "";
                object tagsObj;
                if (d.TryGetValue("dist-tags", out tagsObj))
                {
                    Dictionary<string, object> tags = tagsObj as Dictionary<string, object>;
                    if (tags != null)
                    {
                        object v;
                        if (tags.TryGetValue("latest", out v) && v != null) latest = v.ToString().Trim();
                        if (tags.TryGetValue("next", out v) && v != null) next = v.ToString().Trim();
                    }
                }
                // 兜底：latest 标签缺失/为空时，取全部已发布版本中语义版本最高者
                if (latest.Length == 0)
                {
                    object verObj;
                    if (d.TryGetValue("versions", out verObj))
                    {
                        Dictionary<string, object> versions = verObj as Dictionary<string, object>;
                        if (versions != null)
                            foreach (string v in versions.Keys)
                                if (latest.Length == 0 || CompareVersions(v, latest) > 0) latest = v;
                    }
                }
                // next 只有确实高于 latest 才作为"可选预览版"；否则视为没有预览更新
                if (next.Length > 0 && latest.Length > 0 && CompareVersions(next, latest) <= 0) next = "";
                DshLatest = latest;
                DshNext = next;
                return latest;
            }
            catch { DshLatest = ""; DshNext = ""; return ""; }
        }

        // ── 查管理器最新版本（GitHub Releases，公开接口）──
        // 返回最新版本号（无 v 前缀）；同时填充便携包下载地址/大小/校验文件地址
        public static string CheckManager()
        {
            string body = HttpGet("https://api.github.com/repos/wuxingyuyouxing/DeepSeek-Harness-Manager/releases/latest");
            if (body.Length == 0) return "";
            try
            {
                // 同上：每次新建，避免并发线程共享同一 JavaScriptSerializer
                Dictionary<string, object> d = new JavaScriptSerializer().DeserializeObject(body) as Dictionary<string, object>;
                if (d == null || !d.ContainsKey("tag_name")) return "";
                string tag = d["tag_name"].ToString();
                object[] assets = d["assets"] as object[];
                if (assets != null)
                {
                    foreach (object o in assets)
                    {
                        Dictionary<string, object> ad = o as Dictionary<string, object>;
                        if (ad == null || !ad.ContainsKey("name")) continue;
                        string name = ad["name"].ToString();
                        if (name == "checksums.txt")
                            ManagerChecksumsUrl = ad.ContainsKey("browser_download_url") ? ad["browser_download_url"].ToString() : "";
                        else if (name.IndexOf("Portable", StringComparison.OrdinalIgnoreCase) >= 0 && name.EndsWith(".zip"))
                        {
                            ManagerLatestUrl = ad.ContainsKey("browser_download_url") ? ad["browser_download_url"].ToString() : "";
                        }
                    }
                }
                return tag.TrimStart('v');
            }
            catch { return ""; }
        }

        // ── 一次性后台检查 dsh + 管理器，结果写入静态字段 ──
        public static void CheckAllAsync(Action done)
        {
            Task.Run(delegate
            {
                DshLatest = CheckDsh();
                ManagerLatest = CheckManager();
                Checked = true;
                if (done != null) done();
            });
        }
    }

    // ───────────────────────────────────────────────────────────── CLI 自测模式
    static class Cli
    {
        public static void Run(string[] args)
        {
            Settings.Load(); // CLI 模式也需要加载配置（含持久化的自动发现路径）
            int port = 3080;
            string host = "127.0.0.1";
            string cmd = "status";
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--port" && i + 1 < args.Length) int.TryParse(args[i + 1], out port);
                else if (args[i] == "--host" && i + 1 < args.Length) host = args[i + 1];
                else if (args[i] == "--cli") { }
                else if (args[i] == "status" || args[i] == "start" || args[i] == "stop" || args[i] == "restart" || args[i] == "doctor") cmd = args[i];
            }

            DshService.Resolve();

            if (cmd == "doctor")
            {
                // 标准查找失败时，尝试从指定端口正在运行的实例反向发现（适配源码仓库/自建安装）
                if (DshService.NodeExe.Length == 0 || DshService.BinJs.Length == 0)
                {
                    InstanceRuntime drt = new InstanceRuntime();
                    drt.Cfg = new InstanceConfig { Name = "discover", Host = host, Port = port };
                    DshService.DiscoverFromRunning(drt);
                }
                Console.WriteLine("node:   " + (DshService.NodeExe.Length > 0 ? DshService.NodeExe + " (" + DshService.NodeVersion + ")" : "未找到"));
                Console.WriteLine("dsh:    " + (DshService.BinJs.Length > 0 ? DshService.BinJs + " (" + DshService.DshVersion + ")" : "未找到"));
                Console.WriteLine("DSH_HOME: " + (Environment.GetEnvironmentVariable("DSH_HOME") ?? "(未设置)"));
                Console.WriteLine("appDir: " + Settings.AppDir);
                Console.WriteLine("logsDir:" + Settings.LogsDir);
                Environment.ExitCode = (DshService.NodeExe.Length > 0 && DshService.BinJs.Length > 0) ? 0 : 1;
                return;
            }

            InstanceConfig cfg = new InstanceConfig { Name = "cli", Host = host, Port = port, AutoOpenBrowser = false, Watchdog = false };
            InstanceRuntime rt = new InstanceRuntime();
            rt.Cfg = cfg;

            if (cmd == "status")
            {
                SvcState st = DshService.Detect(rt);
                Console.WriteLine("state=" + st + " pid=" + rt.Pid);
                Environment.ExitCode = (st == SvcState.Running) ? 0 : 1;
                return;
            }
            if (cmd == "start")
            {
                bool ok = DshService.Start(rt, delegate(string s) { Console.WriteLine(s); });
                if (!ok) { Console.WriteLine("FAIL: " + rt.LastError); Environment.ExitCode = 1; return; }
                DateTime deadline = DateTime.Now.AddSeconds(60);
                SvcState st = SvcState.Starting;
                while (DateTime.Now < deadline)
                {
                    Thread.Sleep(800);
                    st = DshService.Detect(rt);
                    if (st == SvcState.Running) break;
                    if (st == SvcState.Occupied || st == SvcState.Error) break;
                }
                Console.WriteLine("state=" + st + " pid=" + rt.Pid);
                Environment.ExitCode = (st == SvcState.Running) ? 0 : 1;
                return;
            }
            if (cmd == "stop")
            {
                DshService.Stop(rt, false);
                Thread.Sleep(800);
                SvcState st = DshService.Detect(rt);
                Console.WriteLine("state=" + st);
                Environment.ExitCode = (st == SvcState.Stopped) ? 0 : 1;
                return;
            }
            if (cmd == "restart")
            {
                DshService.Stop(rt, false);
                Thread.Sleep(800);
                bool ok = DshService.Start(rt, delegate(string s) { Console.WriteLine(s); });
                DateTime deadline = DateTime.Now.AddSeconds(60);
                SvcState st = SvcState.Starting;
                while (DateTime.Now < deadline)
                {
                    Thread.Sleep(800);
                    st = DshService.Detect(rt);
                    if (st == SvcState.Running) break;
                }
                Console.WriteLine("state=" + st + " pid=" + rt.Pid);
                Environment.ExitCode = (st == SvcState.Running) ? 0 : 1;
            }
        }
    }

    // ───────────────────────────────────────────────────────────── 绘制工具
    static class Draw
    {
        public static GraphicsPath Rounded(RectangleF r, float rad)
        {
            GraphicsPath gp = new GraphicsPath();
            if (rad <= 0.5f)
            {
                gp.AddRectangle(r);
                return gp;
            }
            float d = rad * 2f;
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            return gp;
        }

        public static void FillRound(Graphics g, Brush b, RectangleF r, float rad)
        {
            using (GraphicsPath gp = Rounded(r, rad)) g.FillPath(b, gp);
        }

        public static void StrokeRound(Graphics g, Pen p, RectangleF r, float rad)
        {
            using (GraphicsPath gp = Rounded(r, rad)) g.DrawPath(p, gp);
        }

        public static void Text(Graphics g, string s, Font f, Color c, RectangleF r, ContentAlignment align)
        {
            StringFormat sf = new StringFormat();
            sf.Alignment = (align == ContentAlignment.MiddleLeft || align == ContentAlignment.TopLeft || align == ContentAlignment.BottomLeft) ? StringAlignment.Near
                         : (align == ContentAlignment.MiddleRight || align == ContentAlignment.TopRight || align == ContentAlignment.BottomRight) ? StringAlignment.Far
                         : StringAlignment.Center;
            sf.LineAlignment = (align == ContentAlignment.TopLeft || align == ContentAlignment.TopCenter || align == ContentAlignment.TopRight) ? StringAlignment.Near
                             : (align == ContentAlignment.BottomLeft || align == ContentAlignment.BottomCenter || align == ContentAlignment.BottomRight) ? StringAlignment.Far
                             : StringAlignment.Center;
            sf.FormatFlags = StringFormatFlags.NoWrap; // 禁止换行：超出即裁剪，杜绝文字溢出/重叠
            using (SolidBrush b = new SolidBrush(c))
            {
                g.SetClip(r);
                g.DrawString(s, f, b, r, sf);
                g.ResetClip();
            }
            sf.Dispose();
        }
    }

    // ───────────────────────────────────────────────────────────── 基础控件
    class BaseControl : Control
    {
        public BaseControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
        }

        // 每个自绘控件都要擦掉自己的背景（用主题底色），否则控件移动/重绘时
        // 旧位置的文字会残留成"残影"，表现为文字重叠、文字出现在别的位置。
        // 背景色跟随父级：侧栏内的子控件用 Sidebar 色，避免露出白色框。
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Color fill = T.Page;
            if (Parent != null && Parent.Dock == DockStyle.Left) fill = T.Sidebar;
            using (SolidBrush b = new SolidBrush(fill))
                e.Graphics.FillRectangle(b, ClientRectangle);
        }
    }

    class PillButton : BaseControl
    {
        public enum Variant { Primary, Ghost }
        public Variant Kind = Variant.Primary;
        public string Glyph = "";
        public string Label = "";

        float hoverP, downP;

        public PillButton()
        {
            Cursor = Cursors.Hand;
            Height = (int)Ui.P(34);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            Anim.Start(90, delegate(float p) { hoverP = p; Invalidate(); }, null);
            base.OnMouseEnter(e);
        }
        protected override void OnMouseLeave(EventArgs e)
        {
            Anim.Start(90, delegate(float p) { hoverP = 1f - p; Invalidate(); }, null);
            base.OnMouseLeave(e);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            Anim.Start(70, delegate(float p) { downP = p; Invalidate(); }, null);
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            Anim.Start(90, delegate(float p) { downP = 1f - p; Invalidate(); }, null);
            base.OnMouseUp(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            RectangleF rc = new RectangleF(1, 1, Width - 2, Height - 2);
            float rad = (float)Math.Min(10, Height / 2) * Ui.S;

            Color fill = Color.Transparent, text = T.Text, border = T.Border;
            switch (Kind)
            {
                case Variant.Primary:
                    fill = ColorX.Lerp(T.Accent, T.AccentHover, Math.Max(hoverP, downP));
                    text = Color.White; border = Color.Empty; break;
                case Variant.Ghost:
                    fill = Color.FromArgb((int)(ColorX.Lerp(Color.FromArgb(0, 0, 0, 0), T.SurfaceAlt, Math.Max(hoverP, downP)).A), T.SurfaceAlt.R, T.SurfaceAlt.G, T.SurfaceAlt.B);
                    text = T.Text; border = T.BorderStrong; break;
            }
            // 禁用态：弱化文字与填充，让用户明确感知按钮不可点
            if (!Enabled)
            {
                fill = Color.Transparent;
                text = T.TextFaint;
                border = T.Border;
            }

            if (fill != Color.Transparent) Draw.FillRound(g, new SolidBrush(fill), rc, rad);
            if (border != Color.Empty) Draw.StrokeRound(g, new Pen(border), rc, rad);

            // 图标用 MDL2 字体、文字用正文字体分开绘制，并按内容自适应居中 + 裁剪，避免溢出重叠
            Font glyphFont = new Font("Segoe MDL2 Assets", 9.5f, FontStyle.Regular);
            Font labelFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
            using (SolidBrush tb = new SolidBrush(text))
            {
                float gap = Ui.P(6);
                float gw = Glyph.Length > 0 ? g.MeasureString(Glyph, glyphFont).Width : 0f;
                float lw = g.MeasureString(Label, labelFont).Width;
                float total = gw + (gw > 0 ? gap : 0) + lw;
                float x0 = rc.X + (rc.Width - total) / 2f;
                float th = Math.Max(glyphFont.GetHeight(g), labelFont.GetHeight(g));
                float y0 = rc.Y + (rc.Height - th) / 2f;

                using (GraphicsPath clip = Draw.Rounded(rc, rad)) g.SetClip(clip);
                if (Glyph.Length > 0)
                {
                    g.DrawString(Glyph, glyphFont, tb, x0, y0);
                    x0 += gw + gap;
                }
                g.DrawString(Label, labelFont, tb, x0, y0);
                g.ResetClip();
            }
            glyphFont.Dispose();
            labelFont.Dispose();
        }
    }

    class SwitchControl : BaseControl
    {
        bool _checked;
        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked != value)
                {
                    _checked = value;
                    AnimateTo(_checked ? 1f : 0f);
                }
            }
        }
        public event EventHandler Changed;
        public string Label = "";

        float knobP; // 0=关, 1=开（动画插值）

        public SwitchControl()
        {
            Cursor = Cursors.Hand;
            Height = (int)Ui.P(30);
        }

        void AnimateTo(float target)
        {
            Anim.Start(150, delegate(float p)
            {
                knobP = target * p + (1f - p) * knobP; // 从当前位置插值到目标
                Invalidate();
            }, null);
        }

        protected override void OnClick(EventArgs e)
        {
            _checked = !_checked;
            AnimateTo(_checked ? 1f : 0f);
            if (Changed != null) Changed(this, EventArgs.Empty);
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            float trackH = Ui.P(22), trackW = Ui.P(40);
            float y = (Height - trackH) / 2f;
            RectangleF track = new RectangleF(Ui.P(4), y, trackW, trackH);
            Color tc = ColorX.Lerp(T.BorderStrong, T.Accent, knobP);
            Draw.FillRound(g, new SolidBrush(tc), track, trackH / 2f);

            float knob = trackH - Ui.P(6);
            float kx = track.X + Ui.P(3) + (track.Width - knob - Ui.P(6)) * knobP;
            g.FillEllipse(new SolidBrush(Color.White), kx, track.Y + Ui.P(3), knob, knob);

            if (Label.Length > 0)
            {
                Font f = new Font("Segoe UI", 9.5f, FontStyle.Regular);
                Draw.Text(g, Label, f, T.Text, new RectangleF(track.Right + Ui.P(10), 0, Width - track.Right - Ui.P(16), Height), ContentAlignment.MiddleLeft);
                f.Dispose();
            }
        }
    }

    class StatusPill : BaseControl
    {
        SvcState _state = SvcState.Unknown;
        public SvcState State
        {
            get { return _state; }
            set
            {
                if (_state != value)
                {
                    _state = value;
                    TriggerPulse();
                    Invalidate();
                }
            }
        }
        public string Label = "";
        float pulseP = 1f; // 0→1 脉冲进度

        public StatusPill()
        {
            Height = (int)Ui.P(26);
        }

        // 状态变化时触发脉冲光晕
        public void TriggerPulse()
        {
            pulseP = 0f;
            Anim.Start(650, delegate(float p) { pulseP = p; Invalidate(); }, null);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Color dot = T.TextFaint, bg = T.SurfaceAlt, fg = T.TextMuted;
            switch (State)
            {
                case SvcState.Running: dot = T.Ok; bg = Blend(T.Ok, 26); fg = T.Ok; break;
                case SvcState.Starting: dot = T.Warn; bg = Blend(T.Warn, 26); fg = T.Warn; break;
                case SvcState.Occupied: dot = T.Err; bg = Blend(T.Err, 24); fg = T.Err; break;
                case SvcState.Error: dot = T.Err; bg = Blend(T.Err, 24); fg = T.Err; break;
                case SvcState.Stopped: dot = T.TextFaint; bg = T.SurfaceAlt; fg = T.TextMuted; break;
            }

            Font f = new Font("Segoe UI Semibold", 9f, FontStyle.Regular);
            SizeF szf = g.MeasureString(Label, f);
            float w = Math.Max(Width, Ui.P(14) + szf.Width + Ui.P(24));
            RectangleF rc = new RectangleF(0, (Height - Ui.P(24)) / 2f, w, Ui.P(24));
            Draw.FillRound(g, new SolidBrush(bg), rc, Ui.P(12));

            // 状态变化脉冲：扩散的透明圆环
            if (pulseP < 1f)
            {
                float cx = rc.X + Ui.P(10.5f), cy = rc.Y + Ui.P(12);
                float r = Ui.P(4) + pulseP * Ui.P(9);
                using (Pen ring = new Pen(Color.FromArgb((int)((1f - pulseP) * 170), dot.R, dot.G, dot.B), Ui.P(2)))
                    g.DrawEllipse(ring, cx - r, cy - r, r * 2, r * 2);
            }

            g.FillEllipse(new SolidBrush(dot), rc.X + Ui.P(8), rc.Y + Ui.P(10), Ui.P(5), Ui.P(5));
            Draw.Text(g, Label, f, fg, new RectangleF(rc.X + Ui.P(18), rc.Y, rc.Width - Ui.P(18), rc.Height), ContentAlignment.MiddleLeft);
            f.Dispose();
        }

        // 按文字调整宽度（在设置 Label 后调用一次）
        public void FitWidth()
        {
            try
            {
                using (Font f = new Font("Segoe UI Semibold", 9f, FontStyle.Regular))
                using (Graphics g = CreateGraphics())
                {
                    SizeF szf = g.MeasureString(Label, f);
                    Width = (int)(Ui.P(14) + szf.Width + Ui.P(24));
                }
            }
            catch { }
        }

        static Color Blend(Color c, int alpha)
        {
            return Color.FromArgb(alpha, c.R, c.G, c.B);
        }
    }

    class StatCard : BaseControl
    {
        public string Title = "";
        public string Value = "";
        public string Sub = "";
        public bool SubWrap;        // 描述允许换行（最多两行）
        public Color ValueColor = Color.Empty;

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            RectangleF rc = new RectangleF(0, 0, Width - 1, Height - 1);
            Draw.FillRound(g, new SolidBrush(T.Surface), rc, Ui.P(12));
            Draw.StrokeRound(g, new Pen(T.Border), rc, Ui.P(12));

            Font ft = new Font("Segoe UI", 9f, FontStyle.Regular);
            Draw.Text(g, Title, ft, T.TextMuted, new RectangleF(Ui.P(14), Ui.P(12), Width - Ui.P(28), Ui.P(18)), ContentAlignment.MiddleLeft);
            // 值过长（如 "192.168.135.145:3099"）时逐级缩小字号，避免被裁成 "192.168.135.145:30"
            float vSize = 15f;
            Font fv = new Font("Segoe UI Semibold", vSize, FontStyle.Regular);
            while (vSize > 9f && g.MeasureString(Value, fv).Width > Width - Ui.P(28))
            {
                vSize -= 1f;
                fv.Dispose();
                fv = new Font("Segoe UI Semibold", vSize, FontStyle.Regular);
            }
            Draw.Text(g, Value, fv, ValueColor == Color.Empty ? T.Text : ValueColor,
                new RectangleF(Ui.P(14), Ui.P(30), Width - Ui.P(28), Ui.P(26)), ContentAlignment.MiddleLeft);
            Font fs = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            if (SubWrap)
            {
                using (SolidBrush b = new SolidBrush(T.TextFaint))
                {
                    StringFormat sf = new StringFormat();
                    sf.Alignment = StringAlignment.Near;
                    sf.LineAlignment = StringAlignment.Near;
                    g.DrawString(Sub, fs, b, new RectangleF(Ui.P(14), Ui.P(58), Width - Ui.P(28), Ui.P(34)), sf);
                    sf.Dispose();
                }
            }
            else
            {
                Draw.Text(g, Sub, fs, T.TextFaint, new RectangleF(Ui.P(14), Ui.P(56), Width - Ui.P(28), Ui.P(16)), ContentAlignment.MiddleLeft);
            }
            ft.Dispose(); fv.Dispose(); fs.Dispose();
        }
    }

    // 自绘文本控件：绘制时实时读取当前主题色，天然适配浅色/深色切换
    class SectionLabel : BaseControl
    {
        public string Caption = "";
        public float FontSize = 9f;
        public bool Faint;          // 弱化文字（TextFaint）
        public bool UseTextColor;   // 用正文色（Text）
        public bool Semibold = true;
        public Color CustomColor = Color.Empty; // 非空时优先使用（如"发现更新"的警告色）

        public SectionLabel()
        {
            Height = (int)Ui.P(22);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Color c = CustomColor != Color.Empty ? CustomColor : (UseTextColor ? T.Text : (Faint ? T.TextFaint : T.TextMuted));
            Font f = new Font(Semibold ? "Segoe UI Semibold" : "Segoe UI", FontSize, FontStyle.Regular);
            Draw.Text(e.Graphics, Caption, f, c, ClientRectangle, ContentAlignment.MiddleLeft);
            f.Dispose();
        }
    }

    // 标签页淡入图层：按透明度绘制页面快照
    class FadeOverlay : BaseControl
    {
        Bitmap bmp;
        float alpha;

        public FadeOverlay(Bitmap b) { bmp = b; }

        public void SetAlpha(float a) { alpha = a; }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (bmp == null || alpha <= 0.02f) return;
            using (System.Drawing.Imaging.ImageAttributes ia = new System.Drawing.Imaging.ImageAttributes())
            {
                System.Drawing.Imaging.ColorMatrix cm = new System.Drawing.Imaging.ColorMatrix();
                cm.Matrix33 = alpha;
                ia.SetColorMatrix(cm);
                e.Graphics.DrawImage(bmp, ClientRectangle, 0, 0, bmp.Width, bmp.Height, GraphicsUnit.Pixel, ia);
            }
        }
    }

    class SidebarItem : BaseControl
    {
        public string Title = "";
        public string Sub = "";
        public SvcState State = SvcState.Unknown;
        public bool Selected;
        bool hover;

        public event EventHandler ItemClick;

        public SidebarItem()
        {
            Height = (int)Ui.P(58);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (ItemClick != null) ItemClick(this, EventArgs.Empty);
            base.OnMouseClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            RectangleF rc = new RectangleF(Ui.P(4), 1, Width - Ui.P(8), Height - 2);
            if (Selected) Draw.FillRound(g, new SolidBrush(T.AccentSoft), rc, Ui.P(10));
            else if (hover) Draw.FillRound(g, new SolidBrush(T.SurfaceAlt), rc, Ui.P(10));

            Color dot = T.TextFaint;
            switch (State)
            {
                case SvcState.Running: dot = T.Ok; break;
                case SvcState.Starting: dot = T.Warn; break;
                case SvcState.Occupied: dot = T.Err; break;
                case SvcState.Error: dot = T.Err; break;
            }
            g.FillEllipse(new SolidBrush(dot), rc.X + Ui.P(12), rc.Y + (Height - Ui.P(8)) / 2f, Ui.P(8), Ui.P(8));

            Font fn = new Font("Segoe UI Semibold", 9.5f, FontStyle.Regular);
            Draw.Text(g, Title, fn, Selected ? T.Accent : T.Text,
                new RectangleF(rc.X + Ui.P(28), rc.Y + Ui.P(8), rc.Width - Ui.P(34), Ui.P(20)), ContentAlignment.MiddleLeft);
            Font fs = new Font("Segoe UI", 8.5f, FontStyle.Regular);
            Draw.Text(g, Sub, fs, T.TextMuted,
                new RectangleF(rc.X + Ui.P(28), rc.Y + Ui.P(28), rc.Width - Ui.P(34), Ui.P(18)), ContentAlignment.MiddleLeft);
            fn.Dispose(); fs.Dispose();
        }
    }

    // 自绘日志控件：完全主题化（无 RichTextBox 在深色下的灰色怪癖），支持滚轮与自动滚动
    class LogView : BaseControl
    {
        class Line { public string Text; public int Level; public bool IsErr; } // 0=普通 1=警告 2=错误；IsErr=来自 stderr(.err.log)
        List<Line> lines = new List<Line>();
        int scrollTop;
        bool autoScroll = true;
        Font mono = new Font("Consolas", 9f);

        public bool AutoScroll
        {
            get { return autoScroll; }
            set { autoScroll = value; if (value) ScrollToEnd(); Invalidate(); }
        }

        public LogView()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            DoubleBuffered = true;
            BackColor = Color.Black; // 防闪烁，实际底色在 OnPaint 中按主题绘制
        }

        public void AppendLine(string text, int level, bool isErr = false)
        {
            if (lines.Count > 3000) lines.RemoveAt(0);
            lines.Add(new Line { Text = text, Level = level, IsErr = isErr });
            if (autoScroll) ScrollToEnd();
            Invalidate();
        }

        public void ClearAll()
        {
            lines.Clear();
            scrollTop = 0;
            Invalidate();
        }

        int LineHeight { get { return mono.Height; } }

        void ScrollToEnd()
        {
            int visible = Math.Max(1, Height / LineHeight);
            scrollTop = Math.Max(0, lines.Count - visible);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = Math.Max(0, lines.Count - Math.Max(1, Height / LineHeight));
            scrollTop -= Math.Sign(e.Delta) * 3;
            if (scrollTop < 0) scrollTop = 0;
            if (scrollTop > max) scrollTop = max;
            Invalidate();
            base.OnMouseWheel(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Theme T = Theme.Current;
            Graphics g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush b = new SolidBrush(T.LogBack)) g.FillRectangle(b, ClientRectangle);

            int lh = LineHeight;
            int visible = Math.Max(1, Height / lh);
            int n = Math.Min(lines.Count, scrollTop + visible + 1);
            int y = 2;
            for (int i = scrollTop; i < n; i++)
            {
                Line ln = lines[i];
                // stderr 行整体用专属色（不依赖关键字），错误/警告关键字仍优先用红/橙强调
                Color c;
                if (ln.IsErr && ln.Level == 0) c = T.LogStderr;
                else if (ln.Level == 2) c = T.LogErr;
                else if (ln.Level == 1) c = T.LogWarn;
                else c = T.LogText;
                using (SolidBrush tb = new SolidBrush(c))
                    g.DrawString(ln.Text, mono, tb, 6f, y);
                y += lh;
            }
        }
    }

    // ───────────────────────────────────────────────────────────── 实例编辑对话框（标准对话框）
    class InstanceEditorDialog : ThemedForm
    {
        TextBox tbName, tbHost, tbPort;
        SwitchControl swOpen, swWatch;
        public InstanceConfig Result;
        // 由调用方（MainForm）注入的额外校验：返回非空字符串表示不通过，对话框保持打开并提示，
        // 这样用户已填的内容不会丢（用于"同地址+端口只能有一个实例"这类跨实例校验）
        // 命名避开 Control/ContainerControl 自带的 Validate() 方法（同名会产生 CS0108 隐藏警告）
        public Func<InstanceConfig, string> Validator;

        public InstanceEditorDialog(InstanceConfig edit)
        {
            Text = edit == null ? "添加实例" : "编辑实例";
            FormBorderStyle = FormBorderStyle.FixedDialog; // 标准对话框：原生边框/标题栏/关闭按钮
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size((int)Ui.P(400), (int)Ui.P(322));
            BackColor = Theme.Current.Page;
            ShowInTaskbar = false;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Panel body = new Panel();
            body.Dock = DockStyle.Fill;
            Controls.Add(body);

            // 显式坐标布局。注意：子控件是手工定位的，Panel.Padding 只影响停靠布局、不影响手写坐标；
            // 之前三个标签都没设置 Location（Label 默认 AutoSize，Size 也不生效），全部叠在 (0,0)，
            // 只有最先添加的"名称"可见——"绑定地址"/"端口"标签实际是隐形的，端口框还被放到了
            // 地址框下方 22px 处，看起来就是"错位且没有提示"。
            int padX = (int)Ui.P(20);
            int fieldW = ClientSize.Width - padX * 2;
            int lh = (int)Ui.P(18);   // 标签高
            int boxH = (int)Ui.P(28); // 输入框高
            int lbGap = (int)Ui.P(4); // 标签与其输入框的间距
            int groupGap = (int)Ui.P(22); // 组与组的间距
            int portW = (int)Ui.P(114);
            int colGap = (int)Ui.P(14);

            int y = (int)Ui.P(14);
            Label lbName = MkLabel("名称");
            lbName.Location = new Point(padX, y);
            lbName.Size = new Size(fieldW, lh);
            body.Controls.Add(lbName);

            tbName = MkTextBox(edit != null ? edit.Name : "新实例");
            tbName.Location = new Point(padX, y + lh + lbGap);
            tbName.Size = new Size(fieldW, boxH);
            body.Controls.Add(tbName);

            // 地址与端口同一行：各自的标签位于各自输入框正上方，输入框底边对齐
            int rowY = tbName.Bottom + groupGap;
            Label lbHost = MkLabel("绑定地址");
            lbHost.Location = new Point(padX, rowY);
            lbHost.Size = new Size(fieldW - portW - colGap, lh);
            body.Controls.Add(lbHost);

            Label lbPort = MkLabel("端口");
            lbPort.Location = new Point(padX + fieldW - portW, rowY);
            lbPort.Size = new Size(portW, lh);
            body.Controls.Add(lbPort);

            tbHost = MkTextBox(edit != null ? edit.Host : "127.0.0.1");
            tbHost.Location = new Point(padX, rowY + lh + lbGap);
            tbHost.Size = new Size(fieldW - portW - colGap, boxH);
            body.Controls.Add(tbHost);

            tbPort = MkTextBox(edit != null ? edit.Port.ToString() : "3080");
            tbPort.Location = new Point(padX + fieldW - portW, rowY + lh + lbGap);
            tbPort.Size = new Size(portW, boxH);
            body.Controls.Add(tbPort);

            // 明确写出可用范围，避免填了主机名/IPv6 后被 dsh 拒绝启动却不知道原因
            Label lbHint = MkLabel("仅支持 127.0.0.1（DSH 当前版本不支持局域网绑定）");
            lbHint.Font = new Font("Segoe UI", 8f, FontStyle.Regular);
            lbHint.Location = new Point(padX, tbHost.Bottom + (int)Ui.P(8));
            lbHint.Size = new Size(fieldW, (int)Ui.P(16));
            body.Controls.Add(lbHint);

            int swY = lbHint.Bottom + (int)Ui.P(18);
            swOpen = new SwitchControl();
            swOpen.Label = "启动成功后自动打开浏览器";
            swOpen.Location = new Point((int)Ui.P(14), swY);
            swOpen.Size = new Size(ClientSize.Width - (int)Ui.P(28), (int)Ui.P(30));
            swOpen.Checked = edit == null || edit.AutoOpenBrowser;
            body.Controls.Add(swOpen);

            swWatch = new SwitchControl();
            swWatch.Label = "看门狗：意外退出自动重启";
            swWatch.Location = new Point((int)Ui.P(14), swY + (int)Ui.P(38));
            swWatch.Size = new Size(ClientSize.Width - (int)Ui.P(28), (int)Ui.P(30));
            swWatch.Checked = edit != null && edit.Watchdog;
            body.Controls.Add(swWatch);

            // 按钮贴在对话框右下角（之前用 ClientSize.Height - 56 定位，而按钮是加在有 Padding 的
            // Panel 里、坐标以 Panel 客户区为原点，底部会被裁掉一截）
            int btnW = (int)Ui.P(72), btnH = (int)Ui.P(32), btnGap = (int)Ui.P(10);
            int btnY = ClientSize.Height - (int)Ui.P(20) - btnH;
            PillButton ok = new PillButton();
            ok.Kind = PillButton.Variant.Primary;
            ok.Label = "保存";
            ok.Location = new Point(ClientSize.Width - (int)Ui.P(20) - btnW - btnGap - btnW, btnY);
            ok.Size = new Size(btnW, btnH);
            ok.Click += delegate
            {
                int port;
                if (!int.TryParse(tbPort.Text.Trim(), out port) || port < 1 || port > 65535)
                {
                    MsgBox.Show(this, "端口必须是 1-65535 的数字。", "输入有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (tbName.Text.Trim().Length == 0) tbName.Text = "实例";
                string host = tbHost.Text.Trim();
                if (host.Length == 0) host = "127.0.0.1";
                // 绑定地址仅允许主机名/IP 字符，防止拼入启动命令时注入额外参数。
                // 注意：该值会原样传给 `dsh web --host`，而 DSH 0.1.x 只接受 127.0.0.1 / 0.0.0.0，
                // 填主机名或 IPv6 会被 dsh 拒绝启动，因此提示里明确只推荐 127.0.0.1。
                if (!Regex.IsMatch(host, @"^[A-Za-z0-9\.\-:\[\]]+$"))
                {
                    MsgBox.Show(this, "绑定地址只能包含字母、数字、点、横线、冒号。\n推荐使用 127.0.0.1（DSH 当前版本仅支持 127.0.0.1 / 0.0.0.0）。",
                        "输入有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Result = new InstanceConfig();
                Result.Name = tbName.Text.Trim();
                Result.Host = host;
                Result.Port = port;
                Result.AutoOpenBrowser = swOpen.Checked;
                Result.Watchdog = swWatch.Checked;
                Result.ManualStopped = edit != null && edit.ManualStopped;
                if (Validator != null)
                {
                    string err = Validator(Result);
                    if (!string.IsNullOrEmpty(err))
                    {
                        MsgBox.Show(this, err, "输入有误", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return; // 保持对话框打开，已填内容不丢
                    }
                }
                DialogResult = DialogResult.OK;
                Close();
            };
            body.Controls.Add(ok);

            PillButton cancel = new PillButton();
            cancel.Kind = PillButton.Variant.Ghost;
            cancel.Label = "取消";
            cancel.Location = new Point(ClientSize.Width - (int)Ui.P(20) - btnW, btnY);
            cancel.Size = new Size(btnW, btnH);
            cancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            body.Controls.Add(cancel);
        }

        Label MkLabel(string s)
        {
            Label l = new Label();
            l.Text = s;
            l.AutoSize = false;              // 默认 AutoSize=true 会让设置的 Size 失效，布局不可控
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.BackColor = Color.Transparent; // Label 默认灰底，必须透明（深色主题下尤其明显）
            l.Font = new Font("Segoe UI", 9f, FontStyle.Regular);
            l.ForeColor = Theme.Current.TextMuted;
            return l;
        }

        TextBox MkTextBox(string text)
        {
            TextBox t = new TextBox();
            t.Font = new Font("Segoe UI", 10f);
            t.Text = text;
            t.BackColor = Theme.Current.SurfaceAlt;
            t.ForeColor = Theme.Current.Text;
            t.BorderStyle = BorderStyle.FixedSingle;
            return t;
        }
    }

    // ───────────────────────────────────────────────────────────── 删除实例：服务在跑时三选一
    enum InstanceDeleteChoice { Cancel, DeleteOnly, StopAndDelete }

    // 标准 MessageBox 只有 是/否/取消 且不能改按钮文字，这里用主题风格的小对话框给出三个明确选项
    class InstanceDeleteDialog : ThemedForm
    {
        InstanceDeleteChoice Choice = InstanceDeleteChoice.Cancel;

        public static InstanceDeleteChoice Ask(IWin32Window owner, string message, string instanceName)
        {
            using (InstanceDeleteDialog d = new InstanceDeleteDialog(message, instanceName))
            {
                d.ShowDialog(owner);
                return d.Choice;
            }
        }

        InstanceDeleteDialog(string message, string instanceName)
        {
            Text = "删除实例";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size((int)Ui.P(500), (int)Ui.P(226));
            BackColor = Theme.Current.Page;
            ShowInTaskbar = false;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Label body = new Label();
            body.Text = message;
            body.AutoSize = false;
            body.BackColor = Color.Transparent;
            body.ForeColor = Theme.Current.Text;
            body.Font = new Font("Segoe UI", 9f);
            body.Location = new Point((int)Ui.P(20), (int)Ui.P(18));
            body.Size = new Size(ClientSize.Width - (int)Ui.P(40), (int)Ui.P(150));
            Controls.Add(body);

            int btnW = (int)Ui.P(120), btnH = (int)Ui.P(32), gap = (int)Ui.P(10);
            int y = ClientSize.Height - (int)Ui.P(20) - btnH;

            PillButton cancel = new PillButton();
            cancel.Kind = PillButton.Variant.Ghost;
            cancel.Label = "取消";
            cancel.Size = new Size((int)Ui.P(72), btnH);
            cancel.Location = new Point(ClientSize.Width - (int)Ui.P(20) - cancel.Width, y);
            cancel.Click += delegate { Choice = InstanceDeleteChoice.Cancel; Close(); };
            Controls.Add(cancel);

            PillButton only = new PillButton();
            only.Kind = PillButton.Variant.Ghost;
            only.Label = "仅删除";
            only.Size = new Size(btnW, btnH);
            only.Location = new Point(cancel.Left - gap - btnW, y);
            only.Click += delegate { Choice = InstanceDeleteChoice.DeleteOnly; Close(); };
            Controls.Add(only);

            PillButton stop = new PillButton();
            stop.Kind = PillButton.Variant.Primary;
            stop.Label = "停止并删除";
            stop.Size = new Size(btnW, btnH);
            stop.Location = new Point(only.Left - gap - btnW, y);
            stop.Click += delegate { Choice = InstanceDeleteChoice.StopAndDelete; Close(); };
            Controls.Add(stop);
        }
    }

    // ───────────────────────────────────────────────────────────── 局域网地址探测
    // 背景：dsh 0.1.x-rc 拒绝 --host 0.0.0.0；0.2.x 的策略是"必须绑某个具体 IPv4/IPv6"，
    // 所以"局域网访问"= 把实例的绑定地址改成某个真实网卡 IP（不是猜一个 IP 显示出来）。
    // 这里负责列出可用网卡地址：排除回环/APIPA(169.254)/虚拟网卡(VirtualBox、VMware、Hyper-V、
    // Docker、WSL、TAP 等)，默认网关所在网卡优先。原实现取 Dns.GetHostEntry 的第一个非回环 IPv4，
    // 实测在本机会选到 VirtualBox Host-Only 的 192.168.56.1（别的机器根本到不了）。
    class LanCandidate
    {
        public string Ip = "";
        public string Adapter = "";
        public string Description = "";
        public bool Virtual;
        public bool HasGateway;
        public string Label
        {
            get { return Ip + "   ·   " + (Adapter.Length > 0 ? Adapter : Description) + (Virtual ? "（虚拟网卡）" : "") + (HasGateway ? "" : "（无网关）"); }
        }
    }

    static class Lan
    {
        static readonly string[] VirtualHints = new string[]
        {
            "virtual", "vmware", "virtualbox", "hyper-v", "vethernet", "docker", "wsl",
            "tap-", "tun", "npcap", "loopback", "vmnet", "vbox", "zerotier", "tailscale"
        };

        public static List<LanCandidate> Candidates()
        {
            List<LanCandidate> res = new List<LanCandidate>();
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string desc = (ni.Description ?? "") + " " + (ni.Name ?? "");
                    string low = desc.ToLowerInvariant();
                    bool virt = false;
                    foreach (string h in VirtualHints) { if (low.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0) { virt = true; break; } }
                    bool gw = false;
                    try
                    {
                        foreach (GatewayIPAddressInformation g in ni.GetIPProperties().GatewayAddresses)
                        {
                            if (g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetwork) { gw = true; break; }
                        }
                    }
                    catch { }
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address == null || ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue; // 回环 / APIPA 自动地址
                        LanCandidate c = new LanCandidate();
                        c.Ip = ip;
                        c.Adapter = ni.Name;
                        c.Description = ni.Description;
                        c.Virtual = virt;
                        c.HasGateway = gw;
                        res.Add(c);
                    }
                }
            }
            catch { }
            // 排序：真实网卡 + 有网关 > 真实网卡 > 虚拟网卡；同组内按 IP 稳定排序
            res.Sort(delegate(LanCandidate a, LanCandidate b)
            {
                int ra = a.Virtual ? (a.HasGateway ? 2 : 3) : (a.HasGateway ? 0 : 1);
                int rb = b.Virtual ? (b.HasGateway ? 2 : 3) : (b.HasGateway ? 0 : 1);
                if (ra != rb) return ra.CompareTo(rb);
                return string.CompareOrdinal(a.Ip, b.Ip);
            });
            return res;
        }

        // 推荐的局域网地址（无可用地址时返回 null）
        public static LanCandidate Best()
        {
            List<LanCandidate> all = Candidates();
            return all.Count > 0 ? all[0] : null;
        }

        public static bool IsLoopback(string host)
        {
            string h = (host ?? "").Trim().ToLowerInvariant();
            return h.Length == 0 || h == "127.0.0.1" || h == "localhost" || h == "::1" || h == "[::1]";
        }

        // 该 host 是否仍是本机某个网卡上的地址（防止配置里留着已拔掉的网卡 IP）
        public static bool IsLocalAddress(string host)
        {
            string h = (host ?? "").Trim();
            if (h.Length == 0) return false;
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address != null && string.Equals(ua.Address.ToString(), h, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
            }
            catch { }
            return false;
        }
    }

    // ───────────────────────────────────────────────────────────── 局域网访问配置对话框
    // 只负责选择/确认，真正的改绑定地址与重启由主窗体做（它才有 StartAsync/StopAsync 上下文）
    class LanAccessDialog : ThemedForm
    {
        public enum Action { Cancel, Enable, Disable }
        public Action Chosen = Action.Cancel;
        public string ChosenIp = "";

        List<PillButton> nicButtons = new List<PillButton>();
        List<LanCandidate> nics;
        int picked;

        public LanAccessDialog(InstanceConfig cfg, bool running, string authUrl)
        {
            bool lanOn = !Lan.IsLoopback(cfg.Host);
            Text = "局域网访问";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size((int)Ui.P(520), (int)Ui.P(300));
            ShowInTaskbar = false;

            Theme T = Theme.Current;
            int pad = (int)Ui.P(20);
            int y = (int)Ui.P(16);

            SectionLabel cur = MkLine("");
            cur.Caption = lanOn
                ? "当前：已开启 —— 绑定 " + cfg.Host + ":" + cfg.Port
                : "当前：仅本机可访问 —— 绑定 " + cfg.Host + ":" + cfg.Port;
            cur.UseTextColor = true;
            cur.Location = new Point(pad, y);
            cur.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(20));
            Controls.Add(cur);
            y += (int)Ui.P(28);

            if (lanOn)
            {
                SectionLabel url = MkLine("");
                url.Caption = authUrl.Length > 0
                    ? "局域网内设备访问地址（已捕获带令牌链接，可复制）："
                    : "局域网内设备访问地址（首次访问需带令牌）：";
                url.Faint = true;
                url.Location = new Point(pad, y);
                url.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(20));
                Controls.Add(url);
                y += (int)Ui.P(24);

                SectionLabel l2 = MkLine("");
                l2.Caption = "http://" + cfg.Host + ":" + cfg.Port + "/?token=…";
                l2.FontSize = 9.5f;
                l2.UseTextColor = true;
                l2.Location = new Point(pad, y);
                l2.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(22));
                Controls.Add(l2);
                y += (int)Ui.P(36);
            }
            else
            {
                nics = Lan.Candidates();
                SectionLabel pick = MkLine("");
                pick.Caption = nics.Count > 0 ? "选择用于局域网访问的网卡地址：" : "未检测到可用的局域网地址（只有回环/虚拟网卡）。";
                pick.Location = new Point(pad, y);
                pick.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(20));
                Controls.Add(pick);
                y += (int)Ui.P(26);

                picked = nics.Count > 0 ? 0 : -1;
                for (int i = 0; i < nics.Count && i < 4; i++)
                {
                    LanCandidate c = nics[i];
                    PillButton b = new PillButton();
                    b.Kind = i == 0 ? PillButton.Variant.Primary : PillButton.Variant.Ghost;
                    b.Label = c.Label;
                    b.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(30));
                    b.Location = new Point(pad, y);
                    int idx = i;
                    b.Click += delegate { Pick(idx); };
                    Controls.Add(b);
                    nicButtons.Add(b);
                    y += (int)Ui.P(34);
                }
                y += (int)Ui.P(2);
            }

            // 安全提示（拆两行：SectionLabel 单行绘制，长文案会被裁掉）
            SectionLabel warn = MkLine("");
            warn.Caption = "⚠ dsh 不接受 0.0.0.0（通配地址），只能绑具体网卡 IP。";
            warn.FontSize = 8.5f;
            warn.CustomColor = T.Warn;
            warn.Location = new Point(pad, y);
            warn.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(18));
            Controls.Add(warn);

            SectionLabel warn2 = MkLine("");
            warn2.Caption = lanOn
                ? "服务以明文 HTTP 暴露在局域网，访问链接里带令牌，请仅在可信网络使用。"
                : "服务为明文 HTTP 且令牌在 URL 中，请仅在可信网络开启。";
            warn2.FontSize = 8.5f;
            warn2.CustomColor = T.Warn;
            warn2.Location = new Point(pad, y + (int)Ui.P(18));
            warn2.Size = new Size(ClientSize.Width - pad * 2, (int)Ui.P(18));
            Controls.Add(warn2);

            int btnH = (int)Ui.P(32);
            int by = ClientSize.Height - (int)Ui.P(18) - btnH;
            int x = ClientSize.Width - pad - (int)Ui.P(84);

            PillButton cancel = new PillButton();
            cancel.Kind = PillButton.Variant.Ghost;
            cancel.Label = "取消";
            cancel.Size = new Size((int)Ui.P(84), btnH);
            cancel.Location = new Point(x, by);
            cancel.Click += delegate { Chosen = Action.Cancel; DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(cancel);

            if (lanOn)
            {
                int wOff = (int)Ui.P(108), wCopy = (int)Ui.P(124);
                PillButton copy = new PillButton();
                copy.Kind = PillButton.Variant.Primary;
                copy.Label = "复制访问链接";
                copy.Size = new Size(wCopy, btnH);
                copy.Location = new Point(x - (int)Ui.P(10) - wCopy - (int)Ui.P(10) - wOff, by);
                copy.Enabled = authUrl.Length > 0;
                copy.Click += delegate
                {
                    try { Clipboard.SetText(authUrl.Length > 0 ? authUrl : "http://" + cfg.Host + ":" + cfg.Port); } catch { }
                    Chosen = Action.Cancel;
                    DialogResult = DialogResult.Cancel;
                    Close();
                };
                Controls.Add(copy);

                PillButton off = new PillButton();
                off.Kind = PillButton.Variant.Ghost;
                off.Label = "关闭局域网";
                off.Size = new Size(wOff, btnH);
                off.Location = new Point(x - (int)Ui.P(10) - wOff, by);
                off.Click += delegate
                {
                    Chosen = Action.Disable;
                    ChosenIp = "127.0.0.1";
                    DialogResult = DialogResult.OK;
                    Close();
                };
                Controls.Add(off);
            }
            else
            {
                PillButton on = new PillButton();
                on.Kind = PillButton.Variant.Primary;
                on.Label = "开启并重启";
                on.Size = new Size((int)Ui.P(108), btnH);
                on.Location = new Point(x - (int)Ui.P(10) - (int)Ui.P(108), by);
                on.Enabled = nics != null && nics.Count > 0;
                on.Click += delegate
                {
                    if (picked < 0 || nics == null || picked >= nics.Count) return;
                    Chosen = Action.Enable;
                    ChosenIp = nics[picked].Ip;
                    DialogResult = DialogResult.OK;
                    Close();
                };
                Controls.Add(on);
            }
        }

        void Pick(int idx)
        {
            picked = idx;
            for (int i = 0; i < nicButtons.Count; i++)
            {
                nicButtons[i].Kind = i == idx ? PillButton.Variant.Primary : PillButton.Variant.Ghost;
                nicButtons[i].Invalidate();
            }
        }

        static SectionLabel MkLine(string caption)
        {
            SectionLabel l = new SectionLabel();
            l.Caption = caption;
            l.Semibold = false;
            l.FontSize = 9f;
            return l;
        }
    }

    // ───────────────────────────────────────────────────────────── 主题化对话框基类
    // 深色主题下对话框（编辑实例、三选一删除、消息框…）默认只有客户区变深，标题栏仍是系统白条。
    // 统一在这里处理：主题底色 + 深色标题栏；新建对话框只需继承本类。
    class ThemedForm : Form
    {
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            BackColor = Theme.Current.Page;
            Native.ApplyDarkTitleBar(Handle, Theme.Current.IsDark);
        }
    }

    // ───────────────────────────────────────────────────────────── 主题化下拉菜单渲染器
    // WinForms 的 ContextMenuStrip 默认走系统主题：深色界面下弹出一个白底菜单（实测背景 253,253,253）。
    // 全部颜色在绘制时读取 Theme.Current，所以切换主题后无需重建菜单。
    class ThemedMenuRenderer : ToolStripProfessionalRenderer
    {
        public ThemedMenuRenderer() : base(new ProfessionalColorTable()) { RoundedEdges = false; }

        static Color MenuBack() { Theme T = Theme.Current; return T.IsDark ? Color.FromArgb(37, 40, 50) : Color.White; }
        static Color MenuHover() { Theme T = Theme.Current; return T.IsDark ? Color.FromArgb(52, 58, 74) : Color.FromArgb(238, 241, 247); }
        static Color MenuBorder() { Theme T = Theme.Current; return T.IsDark ? Color.FromArgb(70, 78, 96) : Color.FromArgb(214, 219, 228); }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(MenuBack())) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        // 左侧图标栏：默认会填一块浅色，必须与菜单底色一致
        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(MenuBack())) e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(MenuBorder()))
            {
                Rectangle r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
                e.Graphics.DrawRectangle(p, r);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            bool hot = e.Item.Selected || e.Item.Pressed;
            using (SolidBrush b = new SolidBrush(hot ? MenuHover() : MenuBack()))
                e.Graphics.FillRectangle(b, new Rectangle(Point.Empty, e.Item.Size));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            Theme T = Theme.Current;
            e.TextColor = e.Item.Enabled ? T.Text : T.TextFaint;
            // 必须回调基类：真正画文字的是基类实现（只设颜色不调用 base 会出现"菜单空白无字"）
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (Pen p = new Pen(MenuBorder()))
            {
                int y = e.Item.Height / 2;
                e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
            }
        }
    }

    // 菜单渲染器共用一个实例（ToolStripRenderer 无状态，可被多个菜单复用）
    static class MenuTheme
    {
        public static readonly ThemedMenuRenderer Renderer = new ThemedMenuRenderer();
    }

    // ───────────────────────────────────────────────────────────── 主题化消息框
    // 系统 MessageBox 无法换肤：深色主题下会弹出系统浅色对话框（实测背景 255,255,255），
    // 与深色界面格格不入。这里用与主界面同一套主题色的自绘对话框替代，
    // 调用形态与 MessageBox.Show 保持一致（本项目只用到了 owner/text/caption/buttons/icon 这一种）。
    static class MsgBox
    {
        public static DialogResult Show(string text)
        {
            return Show(null, text, "", MessageBoxButtons.OK, MessageBoxIcon.None);
        }
        public static DialogResult Show(IWin32Window owner, string text)
        {
            return Show(owner, text, "", MessageBoxButtons.OK, MessageBoxIcon.None);
        }
        public static DialogResult Show(IWin32Window owner, string text, string caption)
        {
            return Show(owner, text, caption, MessageBoxButtons.OK, MessageBoxIcon.None);
        }
        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons)
        {
            return Show(owner, text, caption, buttons, MessageBoxIcon.None);
        }
        public static DialogResult Show(IWin32Window owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            try
            {
                using (ThemedMsgDialog d = new ThemedMsgDialog(text, caption, buttons, icon))
                {
                    if (owner != null) return d.ShowDialog(owner);
                    Form f = Form.ActiveForm;
                    return f != null ? d.ShowDialog(f) : d.ShowDialog();
                }
            }
            catch
            {
                // 极端情况（句柄创建失败等）退化为系统消息框，保证功能不丢
                return System.Windows.Forms.MessageBox.Show(owner, text, caption, buttons, icon);
            }
        }
    }

    class ThemedMsgDialog : ThemedForm
    {

        public ThemedMsgDialog(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            Text = string.IsNullOrEmpty(caption) ? "DeepSeek Harness" : caption;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Theme T = Theme.Current;
            Font textFont = new Font("Segoe UI", 9.5f);
            int pad = (int)Ui.P(20);
            int iconW = (int)Ui.P(34);
            int maxTextW = (int)Ui.P(440);

            Size measured = TextRenderer.MeasureText(text, textFont,
                new Size(maxTextW, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);
            int textW = Math.Min(maxTextW, Math.Max(measured.Width, (int)Ui.P(160)));
            int textH = measured.Height;

            int btnH = (int)Ui.P(32), btnGap = (int)Ui.P(10);
            int bodyH = Math.Max(textH, (int)Ui.P(34));
            int clientW = pad * 2 + iconW + (int)Ui.P(10) + textW;
            int minW = (int)Ui.P(300);
            if (clientW < minW) clientW = minW;
            int clientH = pad + bodyH + (int)Ui.P(22) + btnH + (int)Ui.P(18);
            ClientSize = new Size(clientW, clientH);
            BackColor = T.Page;

            // 图标（Segoe MDL2 字形，颜色随语义）
            string glyph = "";
            Color glyphColor = T.Accent;
            switch (icon)
            {
                case MessageBoxIcon.Information: glyph = "\uE946"; glyphColor = T.Accent; break;
                case MessageBoxIcon.Warning: glyph = "\uE7BA"; glyphColor = T.Warn; break;
                case MessageBoxIcon.Error: glyph = "\uEA39"; glyphColor = T.Err; break;
                case MessageBoxIcon.Question: glyph = "\uE897"; glyphColor = T.Accent; break;
            }
            if (glyph.Length > 0)
            {
                Label ic = new Label();
                ic.Text = glyph;
                ic.AutoSize = false;
                ic.TextAlign = ContentAlignment.TopCenter;
                ic.BackColor = Color.Transparent;
                ic.ForeColor = glyphColor;
                ic.Font = new Font("Segoe MDL2 Assets", 17f);
                ic.Location = new Point(pad, pad);
                ic.Size = new Size(iconW, (int)Ui.P(34));
                Controls.Add(ic);
            }

            Label body = new Label();
            body.Text = text;
            body.AutoSize = false;
            body.BackColor = Color.Transparent;
            body.ForeColor = T.Text;
            body.Font = textFont;
            body.TextAlign = ContentAlignment.TopLeft;
            body.Location = new Point(pad + iconW + (int)Ui.P(10), pad);
            body.Size = new Size(textW + (int)Ui.P(4), textH + (int)Ui.P(4));
            Controls.Add(body);

            // 按钮：第一个为默认（Primary），其余 Ghost；右侧对齐
            string[] labels;
            DialogResult[] results;
            switch (buttons)
            {
                case MessageBoxButtons.YesNo:
                    labels = new string[] { "是", "否" }; results = new DialogResult[] { DialogResult.Yes, DialogResult.No }; break;
                case MessageBoxButtons.YesNoCancel:
                    labels = new string[] { "是", "否", "取消" }; results = new DialogResult[] { DialogResult.Yes, DialogResult.No, DialogResult.Cancel }; break;
                case MessageBoxButtons.OKCancel:
                    labels = new string[] { "确定", "取消" }; results = new DialogResult[] { DialogResult.OK, DialogResult.Cancel }; break;
                default:
                    labels = new string[] { "确定" }; results = new DialogResult[] { DialogResult.OK }; break;
            }
            int bw = (int)Ui.P(84);
            int x = clientW - pad - bw;
            int by = clientH - (int)Ui.P(18) - btnH;
            for (int i = 0; i < labels.Length; i++)
            {
                DialogResult r = results[i];
                PillButton b = new PillButton();
                b.Kind = i == 0 ? PillButton.Variant.Primary : PillButton.Variant.Ghost;
                b.Label = labels[i];
                b.Size = new Size(bw, btnH);
                b.Location = new Point(x, by);
                b.Click += delegate { DialogResult = r; Close(); };
                Controls.Add(b);
                x -= bw + btnGap;
            }
        }

        // Esc 行为对齐系统消息框：OK→OK、OKCancel/YesNoCancel→Cancel、YesNo→No；Enter/空格 = 默认按钮
        protected override bool ProcessDialogKey(Keys keyData)
        {
            if (keyData == Keys.Enter || keyData == Keys.Space)
            {
                foreach (Control c in Controls)
                {
                    PillButton pb = c as PillButton;
                    if (pb != null && pb.Kind == PillButton.Variant.Primary)
                    {
                        DialogResult = DefaultResult();
                        Close();
                        return true;
                    }
                }
                return true;
            }
            if (keyData == Keys.Escape)
            {
                DialogResult = EscResult();
                Close();
                return true;
            }
            return base.ProcessDialogKey(keyData);
        }

        // 默认按钮的返回值（第一个按钮）
        DialogResult DefaultResult()
        {
            foreach (Control c in Controls)
            {
                PillButton pb = c as PillButton;
                if (pb == null || pb.Kind != PillButton.Variant.Primary) continue;
                if (pb.Label == "是") return DialogResult.Yes;
                if (pb.Label == "否") return DialogResult.No;
                if (pb.Label == "取消") return DialogResult.Cancel;
                return DialogResult.OK;
            }
            return DialogResult.OK;
        }

        DialogResult EscResult()
        {
            foreach (Control c in Controls)
            {
                PillButton pb = c as PillButton;
                if (pb == null) continue;
                if (pb.Label == "取消") return DialogResult.Cancel;
                if (pb.Label == "否") return DialogResult.No;
            }
            return DialogResult.OK;
        }
    }

    // ───────────────────────────────────────────────────────────── 主窗体
    class MainForm : Form
    {
        List<InstanceRuntime> runtimes = new List<InstanceRuntime>();
        InstanceRuntime selected;
        Timer pollTimer, logTimer, watchTimer, scanTimer;
        NotifyIcon tray;
        ContextMenuStrip trayMenu;
        bool reallyExit;
        bool firstHide = true;
        bool themeAnimating;
        bool installingDsh; // 防止「一键安装 dsh」重复点击
        bool resolveKicked; // 环境卡首次后台解析 node/dsh 已触发（防止每 2s 轮询重复触发）

        // 关于页
        SectionLabel lblAboutDshVer, lblAboutDshStatus, lblAboutMgrVer, lblAboutMgrStatus;
        PillButton btnDshCheck, btnDshUpgrade, btnDshNext, btnMgrCheck, btnMgrUpdate;
        Label lblEnvInfo;
        bool aboutBusy; // 更新检查/下载进行中

        // 布局
        int SideW = 226;
        int TabH = 44;
        Panel contentPanel;
        List<SidebarItem> sideItems = new List<SidebarItem>();
        Dictionary<string, Control> tabPages = new Dictionary<string, Control>();
        string activeTab = "overview";
        Control tabBar;

        // 动态元素引用
        StatusPill headPill;
        PillButton btnStart, btnStop, btnRestart, btnBrowser;
        StatCard stState, stPort, stProc, stLan, stEnv;
        LogView logView;
        SwitchControl swAutoOpen, swWatch, swAutostart, swCloseExits;
        SectionLabel lblTheme;
        RichTextBox diagBox;
        BaseControl servicesBar;    // 诊断页：未纳管服务的动作条
        SectionLabel lblSvcBar;     // 诊断页：动作条左侧汇总
        SectionLabel lblSvcSummary; // 概览页：本机 DSH 服务汇总/告警（点击跳到诊断页）
        TextBox tbNodePath, tbDshPath;
        PillButton btnNodeBrowse, btnDshBrowse; // 路径行「选择」（校验期间两行一起锁定）
        PillButton btnNodeAuto, btnDshAuto; // 「自动」：清除对应手动路径，恢复自动发现
        bool resolvingPaths;     // 后台重新解析 node/dsh 进行中
        bool pendingPathResolve; // 解析途中又有新请求：完成后补跑一次，避免连点丢失

        public MainForm(bool minimized)
        {
            Text = "DeepSeek Harness 管理器";
            FormBorderStyle = FormBorderStyle.Sizable; // 标准窗口：原生标题栏/按钮/动画
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size((int)Ui.P(920), (int)Ui.P(640));
            MinimumSize = new Size((int)Ui.P(860), (int)Ui.P(560));
            BackColor = Theme.Current.Page;
            DoubleBuffered = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { } // 标题栏/任务栏鲸鱼图标

            foreach (InstanceConfig c in Settings.Data.Instances)
            {
                InstanceRuntime rt = new InstanceRuntime();
                rt.Cfg = c;
                runtimes.Add(rt);
            }
            if (runtimes.Count > 0) selected = runtimes[0];

            BuildTray();
            BuildLayout();
            ApplyChrome();

            pollTimer = new Timer();
            pollTimer.Interval = 2000;
            pollTimer.Tick += delegate { PollStates(); };
            pollTimer.Start();

            logTimer = new Timer();
            logTimer.Interval = 1200;
            logTimer.Tick += delegate { RefreshLogs(); };
            logTimer.Start();

            watchTimer = new Timer();
            watchTimer.Interval = 4000;
            watchTimer.Tick += delegate { Watchdog(); };
            watchTimer.Start();

            // 本机 DSH 服务扫描：每 30 秒一次（WMI + TCP 表，放后台线程，不阻塞 UI），
            // 用于发现"未纳管"的服务（删掉实例但服务还在跑、别的启动器起的、命令行手起的）
            scanTimer = new Timer();
            scanTimer.Interval = 30000;
            scanTimer.Tick += delegate { ScanServices(); };
            scanTimer.Start();

            if (minimized) { Hide(); }
            else { Show(); }

            // 启动即刷新当前实例信息与设置，无需等首次轮询（~2s）或手动点击实例
            UpdateSelectedUi();
            RefreshSettings();
            PollStates(); // 立即探测一次：状态（运行/停止）在 ~100ms 内就绪，几乎不出现"检测中"

            // 存量重复实例（早期版本允许创建）在窗口可见时提示清理；托盘启动（minimized）不打扰
            if (!minimized) CheckDuplicateInstances();

            ScanServices(); // 启动即扫描一次本机 DSH 服务（未纳管时概览页会给提示）

            AutoCheckUpdates(); // 启动后静默检查一次 dsh/管理器更新（异步，失败静默）
        }

        // ── 托盘 ──
        void BuildTray()
        {
            tray = new NotifyIcon();
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }
            tray.Text = "DeepSeek Harness 管理器";
            tray.Visible = true;

            trayMenu = new ContextMenuStrip();
            trayMenu.Renderer = MenuTheme.Renderer; // 与实例右键菜单一致：深色主题下不出现白底菜单
            ToolStripMenuItem mShow = new ToolStripMenuItem("打开主界面");
            mShow.Click += delegate { ShowWindow(); };
            ToolStripMenuItem mStart = new ToolStripMenuItem("启动服务");
            mStart.Click += delegate { if (selected != null) StartAsync(selected); };
            ToolStripMenuItem mStop = new ToolStripMenuItem("停止服务");
            mStop.Click += delegate { if (selected != null) StopAsync(selected); };
            ToolStripMenuItem mExit = new ToolStripMenuItem("退出");
            mExit.Click += delegate { ReallyExit(); };
            trayMenu.Items.Add(mShow);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(mStart);
            trayMenu.Items.Add(mStop);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(mExit);
            tray.ContextMenuStrip = trayMenu;
            tray.DoubleClick += delegate { ShowWindow(); };
        }

        void ShowWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        void ReallyExit()
        {
            reallyExit = true;
            try { tray.Visible = false; } catch { }
            try { pollTimer.Stop(); logTimer.Stop(); watchTimer.Stop(); scanTimer.Stop(); } catch { }
            try { pollTimer.Dispose(); logTimer.Dispose(); watchTimer.Dispose(); scanTimer.Dispose(); } catch { }
            try { tray.Dispose(); trayMenu.Dispose(); } catch { }
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit)
            {
                if (Settings.Data.CloseExits) { ReallyExit(); return; }
                e.Cancel = true;
                Hide();
                if (firstHide)
                {
                    firstHide = false;
                    try
                    {
                        tray.ShowBalloonTip(2500, "DeepSeek Harness 管理器",
                            "服务仍在后台运行。右键托盘图标可启停服务，双击可打开主界面。",
                            ToolTipIcon.Info);
                    }
                    catch { }
                }
                return;
            }
            try { tray.Visible = false; } catch { }
            base.OnFormClosing(e);
        }

        // ── 玻璃 ──
        // 标准窗口：标题栏是否跟随深色模式。
        // Win10 上运行时改 DWMWA 属性不立即生效。这里设属性后用 1px 尺寸往返强制重算非客户区，
        // 窗口始终可见（无隐藏/重显闪烁）。
        void ApplyChrome()
        {
            try
            {
                bool dark = Theme.Current.IsDark;
                int darkInt = dark ? 1 : 0;
                Native.SetPreferredAppMode(dark ? 2 : 0);
                Native.AllowDarkModeForWindow(Handle, dark);
                Native.DwmSetAttribute(Handle, 19, darkInt);
                Native.DwmSetAttribute(Handle, 20, darkInt);
                Native.RefreshFrame(Handle);
                ForceFrameRefresh();
                Native.RedrawAll(Handle);
            }
            catch { }
        }

        // 强制重算非客户区：1px 高度往返，窗口保持可见（几乎无感知）
        void ForceFrameRefresh()
        {
            try
            {
                if (WindowState != FormWindowState.Normal) return;
                IntPtr h = Handle;
                const uint SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;
                Native.SetWindowPos(h, IntPtr.Zero, 0, 0, Width, Height + 1, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                Native.SetWindowPos(h, IntPtr.Zero, 0, 0, Width, Height, SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE);
                Native.RefreshFrame(h);
            }
            catch { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyChrome();
        }

        // ── 布局 ──
        void BuildLayout()
        {
            SuspendLayout();

            tabBar = new BaseControl();
            tabBar.Dock = DockStyle.Top;   // 标签栏占顶部条带
            tabBar.Height = (int)Ui.P(TabH); // 必须随 DPI 缩放，否则高 DPI（如 200% 缩放）下按钮被下方页面遮住

            contentPanel = new Panel();
            contentPanel.Dock = DockStyle.Fill;
            contentPanel.BackColor = Color.Transparent; // Panel 支持透明，让玻璃底色透出

            // 添加顺序即 Dock 优先级：后添加的先停靠。
            // contentPanel(Fill) 最先添加 → 最后停靠 → 占据剩余空间；side(Left)、bar(Top) 依次优先。
            Controls.Add(contentPanel);
            contentPanel.Controls.Add(BuildOverview());
            contentPanel.Controls.Add(BuildLogs());
            contentPanel.Controls.Add(BuildSettings());
            contentPanel.Controls.Add(BuildDiag());
            contentPanel.Controls.Add(BuildAbout());
            contentPanel.Controls.Add(tabBar);

            // 初始只显示激活页：否则 5 个 Fill 页全部 Visible 叠在一起，
            // 实际最上层显示的页面与标签栏高亮不一致（首页"空白"、需点击后才刷新）
            foreach (KeyValuePair<string, Control> kv in tabPages)
                kv.Value.Visible = (kv.Key == activeTab);

            // 标签栏
            BuildTabBar();

            // 侧栏
            BuildSidebar();

            ResumeLayout(false);
            RefreshSidebar();
        }

        void BuildSidebar()
        {
            BaseControl side = new BaseControl();
            side.Dock = DockStyle.Left;
            side.Width = (int)Ui.P(SideW);
            side.Paint += delegate(object s, PaintEventArgs e)
            {
                Theme T = Theme.Current;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                // 独立的侧栏背景色，与内容区拉开层次
                using (SolidBrush b = new SolidBrush(T.Sidebar))
                    e.Graphics.FillRectangle(b, ClientRectangle);
                // 右侧内阴影渐变，强化分区
                using (LinearGradientBrush lg = new LinearGradientBrush(
                    new Rectangle(Width - (int)Ui.P(10), 0, (int)Ui.P(10), Height),
                    Color.FromArgb(28, 15, 23, 42), Color.FromArgb(0, 15, 23, 42), LinearGradientMode.Horizontal))
                    e.Graphics.FillRectangle(lg, Width - (int)Ui.P(10), 0, (int)Ui.P(10), Height);
                // 右缘 1px 分界线
                using (Pen p = new Pen(T.BorderStrong))
                    e.Graphics.DrawLine(p, Width - 1, 0, Width - 1, Height);
                Font f = new Font("Segoe UI Semibold", 9f, FontStyle.Regular);
                Draw.Text(e.Graphics, "实 例", f, T.TextMuted, new RectangleF(Ui.P(20), Ui.P(14), Ui.P(120), Ui.P(20)), ContentAlignment.MiddleLeft);
                f.Dispose();
            };
            // 实例行 + 添加按钮 作为 side 的子控件（重建一次，之后仅随尺寸变化重新摆放）
            Controls.Add(side);
            RebuildSidebarChildren(side);
            side.Resize += delegate { LayoutSidebarChildren(side); };
        }

        void RebuildSidebarChildren(Control side)
        {
            side.Controls.Clear();
            sideItems.Clear();

            int y = Ui.P(44);
            foreach (InstanceRuntime rt in runtimes)
            {
                SidebarItem it = new SidebarItem();
                it.Title = rt.Cfg.Name;
                it.Sub = rt.Cfg.Url;
                it.Selected = (rt == selected);
                it.Location = new Point(Ui.P(8), y);
                it.Size = new Size(side.Width - (int)Ui.P(16), (int)Ui.P(58));
                it.ItemClick += delegate { SelectInstance(rt); };
                it.MouseUp += delegate(object s, MouseEventArgs e)
                {
                    if (e.Button == MouseButtons.Right) ShowInstanceMenu(rt, (Control)s, e.Location);
                };
                side.Controls.Add(it);
                sideItems.Add(it);
                y += Ui.P(62);
            }

            PillButton add = new PillButton();
            add.Kind = PillButton.Variant.Ghost;
            add.Glyph = "\uE710";
            add.Label = "添加实例";
            add.Location = new Point(Ui.P(14), y + Ui.P(6));
            add.Size = new Size(side.Width - (int)Ui.P(28), (int)Ui.P(34));
            add.Click += delegate { AddInstance(); };
            side.Controls.Add(add);

            SectionLabel ver = new SectionLabel();
            ver.Caption = "v" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3); // 显示完整版本(如 v1.1.1)，随 AssemblyVersion 自动更新
            ver.Faint = true;
            ver.Semibold = false;
            ver.FontSize = 8f;
            ver.Location = new Point(Ui.P(20), side.Height - Ui.P(26));
            ver.Size = new Size(side.Width - (int)Ui.P(40), (int)Ui.P(18));
            side.Controls.Add(ver);
        }

        // 仅按当前尺寸重新摆放（不重建控件，避免 Resize 期间清空子控件）
        void LayoutSidebarChildren(Control side)
        {
            int y = Ui.P(44);
            foreach (SidebarItem it in sideItems)
            {
                it.Location = new Point(Ui.P(8), y);
                it.Size = new Size(side.Width - (int)Ui.P(16), (int)Ui.P(58));
                y += Ui.P(62);
            }
            foreach (Control c in side.Controls)
            {
                if (c is PillButton) { c.Location = new Point(Ui.P(14), y + Ui.P(6)); c.Size = new Size(side.Width - (int)Ui.P(28), (int)Ui.P(34)); }
                else if (c is SectionLabel) { c.Location = new Point(Ui.P(20), side.Height - Ui.P(26)); }
            }
        }

        void ShowInstanceMenu(InstanceRuntime rt, Control host, Point at)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Renderer = MenuTheme.Renderer; // 深色主题下也保持深色菜单（默认是系统白底）
            ToolStripMenuItem edit = new ToolStripMenuItem("编辑实例");
            ToolStripMenuItem del = new ToolStripMenuItem("删除实例");
            // 动作与菜单释放都必须延后到"菜单的关闭流程彻底结束"之后（BeginInvoke 排到 UI 队列），原因：
            // 1) 在菜单项的 Click 里同步弹模态框（编辑对话框/删除确认框）会与 ToolStrip 的
            //    ModalMenuFilter 冲突，表现为"点了没反应"；
            // 2) v1.2.6 曾在 Closed 里同步 Dispose：Closed 触发时菜单自身仍在处理这次点击，
            //    释放后它继续走 SetVisibleCore → CreateHandle 会抛 ObjectDisposedException
            //    （logs\crash-*.log 里连刷 23 条），菜单点击全部失效而进程不崩，极难察觉；
            // 3) 关键坑：实测事件顺序是 **Closed 先于 Click**（Closed 在关闭流程开始时就触发），
            //    所以"在 Click 里记录选中项、在 Closed 里执行"的写法会把动作丢掉——
            //    必须在各自的处理器里直接 Defer，不能跨事件传递状态。
            edit.Click += delegate { DeferMenuAction(delegate { EditInstance(rt); }); };
            del.Click += delegate { DeferMenuAction(delegate { DeleteInstance(rt); }); };
            m.Items.Add(edit);
            m.Items.Add(del);
            m.Closed += delegate { DeferMenuAction(delegate { try { m.Dispose(); } catch { } }); };
            m.Show(host, at);
        }

        // 把动作排到 UI 消息队列稍后执行：此时菜单的关闭流程（含这次点击的处理）已完全结束
        void DeferMenuAction(Action act)
        {
            try { BeginInvoke(act); }
            catch { } // 窗口正在销毁（BeginInvoke 失败）：交给 GC，不再冒险同步执行
        }

        void SelectInstance(InstanceRuntime rt)
        {
            selected = rt;
            RefreshSidebar();
            RefreshOverview();
            RefreshSettings();
            // 切换实例需重置日志位置：否则 logPos/logFile 仍指向旧实例 EOF，
            // 切回时 RefreshLogs 读到"0 新增内容"，页面会显示空白
            logView.ClearAll();
            logPos.Clear();
            logFile.Clear();
            logCarry.Clear();
            logEmptyHintShown = false;
        }

        void RefreshSidebar()
        {
            foreach (SidebarItem it in sideItems)
            {
                InstanceRuntime rt = FindRt(it);
                if (rt != null) { it.Selected = (rt == selected); it.State = rt.State; it.Invalidate(); }
            }
            RefreshHeadPill();
        }

        InstanceRuntime FindRt(SidebarItem it)
        {
            int i = sideItems.IndexOf(it);
            if (i >= 0 && i < runtimes.Count) return runtimes[i];
            return null;
        }

        // ── 实例唯一性 ──
        // 同一个 host:port 只能有一个实例：它对应的是同一个服务（同一个监听进程/状态/日志），
        // 重复实例只会互相干扰（启动第二个必然 EADDRINUSE、看门狗可能重复拉起、"真身"分不清）。
        // localhost 与 127.0.0.1 指向同一服务，比较时归一化。
        static string NormalizeHost(string h)
        {
            h = (h ?? "").Trim().ToLowerInvariant();
            if (h.Length == 0) h = "127.0.0.1";
            if (h == "localhost") h = "127.0.0.1";
            return h;
        }

        // 返回非空字符串 = 校验不通过的原因（editing 为被编辑的实例，允许保持自身不变）
        string ValidateInstanceConfig(InstanceConfig cfg, InstanceRuntime editing)
        {
            foreach (InstanceRuntime rt in runtimes)
            {
                if (rt == editing) continue;
                if (rt.Cfg.Port == cfg.Port && NormalizeHost(rt.Cfg.Host) == NormalizeHost(cfg.Host))
                    return "已存在使用相同地址和端口的实例「" + rt.Cfg.Name + "」（" + rt.Cfg.Host + ":" + rt.Cfg.Port + "）。\n\n"
                         + "同一个端口只对应一个服务，重复的实例会互相干扰（启动时端口冲突、状态与日志重复）。\n"
                         + "请换一个端口，或直接编辑那个实例。";
            }
            return null;
        }

        // 实例名重名时自动加后缀（侧栏要能分辨），editing 为被编辑实例（自身不算重名）
        string UniqueInstanceName(string name, InstanceRuntime editing)
        {
            string baseName = (name ?? "").Trim();
            if (baseName.Length == 0) baseName = "实例";
            string candidate = baseName;
            for (int n = 2; n < 1000; n++)
            {
                bool taken = false;
                foreach (InstanceRuntime rt in runtimes)
                {
                    if (rt == editing) continue;
                    if (string.Equals(rt.Cfg.Name, candidate, StringComparison.OrdinalIgnoreCase)) { taken = true; break; }
                }
                if (!taken) return candidate;
                candidate = baseName + " " + n;
            }
            return candidate;
        }

        // 启动时检查配置里的存量重复实例（v1.2.6 之前允许创建），征得同意后移除多余的
        void CheckDuplicateInstances()
        {
            List<InstanceRuntime> dupes = new List<InstanceRuntime>();
            List<string> seen = new List<string>();
            foreach (InstanceRuntime rt in runtimes)
            {
                string key = NormalizeHost(rt.Cfg.Host) + ":" + rt.Cfg.Port;
                if (seen.Contains(key)) dupes.Add(rt);
                else seen.Add(key);
            }
            if (dupes.Count == 0) return;

            string msg = "检测到 " + dupes.Count + " 个重复实例（相同地址+端口只对应同一个服务）：\n\n";
            seen.Clear();
            foreach (InstanceRuntime rt in runtimes)
            {
                string key = NormalizeHost(rt.Cfg.Host) + ":" + rt.Cfg.Port;
                if (seen.Contains(key)) msg += "  将移除：" + rt.Cfg.Name + "（" + rt.Cfg.Host + ":" + rt.Cfg.Port + "）\n";
                else { seen.Add(key); msg += "  将保留：" + rt.Cfg.Name + "（" + rt.Cfg.Host + ":" + rt.Cfg.Port + "）\n"; }
            }
            msg += "\n是否现在移除多余的重复项？\n（只删除管理器里的实例条目，不会停止正在运行的服务）";

            if (MsgBox.Show(this, msg, "发现重复实例", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            bool selectedRemoved = dupes.Contains(selected);
            foreach (InstanceRuntime rt in dupes)
            {
                runtimes.Remove(rt);
                Settings.Data.Instances.Remove(rt.Cfg);
            }
            Settings.Save();
            if (selectedRemoved || selected == null) selected = runtimes[0];
            RebuildSidebarControl();
            SelectInstance(selected);
        }

        void AddInstance()
        {
            InstanceEditorDialog d = new InstanceEditorDialog(null);
            d.Validator = delegate(InstanceConfig c) { return ValidateInstanceConfig(c, null); };
            if (d.ShowDialog(this) == DialogResult.OK && d.Result != null)
            {
                d.Result.Name = UniqueInstanceName(d.Result.Name, null); // 重名自动加后缀，避免侧栏出现多个同名项
                InstanceRuntime rt = new InstanceRuntime();
                rt.Cfg = d.Result;
                runtimes.Add(rt);
                Settings.Data.Instances.Add(rt.Cfg);
                Settings.Save();
                SelectInstance(rt);
                RebuildSidebarControl();
            }
        }

        void EditInstance(InstanceRuntime rt)
        {
            InstanceEditorDialog d = new InstanceEditorDialog(rt.Cfg);
            d.Validator = delegate(InstanceConfig c) { return ValidateInstanceConfig(c, rt); };
            if (d.ShowDialog(this) == DialogResult.OK && d.Result != null)
            {
                rt.Cfg.Name = UniqueInstanceName(d.Result.Name, rt);
                rt.Cfg.Host = d.Result.Host;
                rt.Cfg.Port = d.Result.Port;
                rt.Cfg.AutoOpenBrowser = d.Result.AutoOpenBrowser;
                rt.Cfg.Watchdog = d.Result.Watchdog;
                Settings.Save();
                SelectInstance(rt);
                RebuildSidebarControl();
            }
        }

        void DeleteInstance(InstanceRuntime rt)
        {
            if (runtimes.Count <= 1)
            {
                MsgBox.Show(this, "至少保留一个实例。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (rt.Busy)
            {
                MsgBox.Show(this, "该实例正在启动/停止/安装中，请稍后再删除。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 删除只删配置、不停服务，于是很容易留下"看不见的 DSH 服务"（进程还跑着、界面里没有了）。
            // 服务确实在运行时，明确问一句要怎么办。
            int pid = rt.Pid != 0 ? rt.Pid : Native.GetPidByPort(rt.Cfg.Port);
            bool serviceRunning = (rt.State == SvcState.Running || rt.Proc != null) && pid > 0;
            if (serviceRunning)
            {
                string msg = "实例「" + rt.Cfg.Name + "」的服务正在运行：\n\n"
                    + "  地址 " + rt.Cfg.Host + ":" + rt.Cfg.Port + " · PID " + pid + "\n\n"
                    + "删除实例只会从管理器里移除这个条目：\n"
                    + "  ・「停止并删除」先停止服务，再删除实例（推荐）\n"
                    + "  ・「仅删除」服务继续在后台运行，管理器里不再显示它\n"
                    + "    （之后可在「诊断」页的「本机 DSH 服务」里重新纳入管理）";
                InstanceDeleteChoice choice = InstanceDeleteDialog.Ask(this, msg, rt.Cfg.Name);
                if (choice == InstanceDeleteChoice.Cancel) return;
                if (choice == InstanceDeleteChoice.StopAndDelete)
                {
                    try { DshService.Stop(rt, true); } catch { }
                    Thread.Sleep(400);
                }
            }
            else
            {
                DialogResult dr = MsgBox.Show(this, "删除实例「" + rt.Cfg.Name + "」？不会停止其正在运行的服务。", "确认删除",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (dr != DialogResult.Yes) return;
            }
            runtimes.Remove(rt);
            Settings.Data.Instances.Remove(rt.Cfg);
            Settings.Save();
            selected = runtimes[0];
            RebuildSidebarControl();
            SelectInstance(selected);
            ScanServices(); // 服务可能已被停止/变成未纳管，重扫一次
        }

        void RebuildSidebarControl()
        {
            foreach (Control c in Controls)
            {
                if (c is BaseControl && c.Dock == DockStyle.Left) { RebuildSidebarChildren(c); break; }
            }
            RefreshSidebar();
        }

        // ── 标签栏 ──
        void BuildTabBar()
        {
            tabBar.Paint += delegate(object s, PaintEventArgs e)
            {
                Theme T = Theme.Current;
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

                string[] tabs = { "概览", "日志", "设置", "诊断", "关于" };
                float x = Ui.P(18);
                float w = Ui.P(72);
                for (int i = 0; i < tabs.Length; i++)
                {
                    bool act = (activeTab == (i == 0 ? "overview" : i == 1 ? "logs" : i == 2 ? "settings" : i == 3 ? "diag" : "about"));
                    Font f = new Font("Segoe UI", 9.5f, act ? FontStyle.Bold : FontStyle.Regular);
                    Color c = act ? T.Accent : T.TextMuted;
                    RectangleF rc = new RectangleF(x, Ui.P(6), w, Ui.P(32));
                    if (act)
                    {
                        Draw.FillRound(g, new SolidBrush(T.AccentSoft), rc, Ui.P(8));
                    }
                    Draw.Text(g, tabs[i], f, c, rc, ContentAlignment.MiddleCenter);
                    f.Dispose();
                    x += w + Ui.P(6);
                }
            };
            tabBar.MouseClick += delegate(object s, MouseEventArgs e)
            {
                float x = Ui.P(18);
                float w = Ui.P(72);
                string[] tabs = { "overview", "logs", "settings", "diag", "about" };
                for (int i = 0; i < tabs.Length; i++)
                {
                    RectangleF rc = new RectangleF(x, Ui.P(6), w, Ui.P(32));
                    if (rc.Contains(e.Location)) { SwitchTab(tabs[i]); return; }
                    x += w + Ui.P(6);
                }
            };
        }

        void SwitchTab(string name)
        {
            if (activeTab == name) return;
            activeTab = name;
            Control page = null;
            foreach (KeyValuePair<string, Control> kv in tabPages)
            {
                kv.Value.Visible = (kv.Key == name);
                if (kv.Key == name) page = kv.Value;
            }
            tabBar.Invalidate();
            if (name == "diag") RunDiag();
            if (name == "logs") RefreshLogs();
            if (name == "settings") RefreshSettings();
            if (name == "about") RefreshAbout();
            FadeInPage(page);
        }

        // 标签页淡入：截取页面快照并以透明度渐显（~170ms）
        void FadeInPage(Control page)
        {
            if (page == null || page.Width <= 0 || page.Height <= 0) return;
            try
            {
                Bitmap snap = new Bitmap(page.Width, page.Height);
                page.DrawToBitmap(snap, new Rectangle(0, 0, page.Width, page.Height));
                page.Visible = false;
                FadeOverlay overlay = new FadeOverlay(snap);
                overlay.Dock = DockStyle.Fill;
                contentPanel.Controls.Add(overlay);
                overlay.BringToFront();
                Anim.Start(170, delegate(float p)
                {
                    overlay.SetAlpha(p);
                    overlay.Invalidate();
                }, delegate
                {
                    contentPanel.Controls.Remove(overlay);
                    overlay.Dispose();
                    snap.Dispose();
                    page.Visible = true;
                    page.Invalidate();
                });
            }
            catch { }
        }

        // ── 概览页 ──
        Control BuildOverview()
        {
            BaseControl page = new BaseControl();
            page.Dock = DockStyle.Fill;
            tabPages["overview"] = page;

            // 实例名（自绘，避免与下方按钮重叠）
            page.Paint += delegate(object s, PaintEventArgs e)
            {
                Theme T = Theme.Current;
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                if (selected == null) return;
                Font f = new Font("Segoe UI Semibold", 12f, FontStyle.Regular);
                Draw.Text(g, selected.Cfg.Name, f, T.Text, new RectangleF(Ui.P(20), Ui.P(10), Ui.P(180), Ui.P(28)), ContentAlignment.MiddleLeft);
                f.Dispose();
            };

            // 按钮（右侧对齐，随页面宽度重排）
            btnStart = new PillButton();
            btnStart.Glyph = "\uE768";
            btnStart.Label = "启动";
            btnStart.Size = new Size((int)Ui.P(84), (int)Ui.P(32));
            btnStart.Click += delegate { if (selected != null) StartAsync(selected); };
            page.Controls.Add(btnStart);

            btnStop = new PillButton();
            btnStop.Kind = PillButton.Variant.Ghost;
            btnStop.Glyph = "\uE71A";
            btnStop.Label = "停止";
            btnStop.Size = new Size((int)Ui.P(84), (int)Ui.P(32));
            btnStop.Click += delegate { if (selected != null) StopAsync(selected); };
            page.Controls.Add(btnStop);

            btnRestart = new PillButton();
            btnRestart.Kind = PillButton.Variant.Ghost;
            btnRestart.Glyph = "\uE72C";
            btnRestart.Label = "重启";
            btnRestart.Size = new Size((int)Ui.P(84), (int)Ui.P(32));
            btnRestart.Click += delegate { if (selected != null) RestartAsync(selected); };
            page.Controls.Add(btnRestart);

            btnBrowser = new PillButton();
            btnBrowser.Kind = PillButton.Variant.Ghost;
            btnBrowser.Glyph = "\uE774";
            btnBrowser.Label = "打开浏览器";
            btnBrowser.Size = new Size((int)Ui.P(112), (int)Ui.P(32));
            btnBrowser.Click += delegate
            {
                if (selected == null) return;
                InstanceRuntime rt = selected;
                if (rt.State != SvcState.Running && rt.State != SvcState.Starting)
                {
                    DialogResult dr = MsgBox.Show(this,
                        "服务当前未运行，浏览器会显示“无法连接”。仍要打开吗？",
                        "打开浏览器", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                    if (dr != DialogResult.Yes) return;
                }
                // 即时反馈 + 后台启动浏览器（不阻塞 UI）
                btnBrowser.Label = "打开中…";
                btnBrowser.Enabled = false;
                btnBrowser.Invalidate();
                Task.Run(delegate
                {
                    // 服务已在运行时从日志补抓带令牌 URL（dsh 0.1.2-rc+），否则打开的是 401 页
                    if (rt.AuthUrl.Length == 0) DshService.EnsureAuthUrl(rt);
                    string open = rt.AuthUrl.Length > 0 ? rt.AuthUrl : rt.Cfg.Url;
                    try { Process.Start(open); } catch { }
                    SafeInvoke(delegate
                    {
                        btnBrowser.Label = "打开浏览器";
                        btnBrowser.Enabled = true;
                        btnBrowser.Invalidate();
                    });
                });
            };
            page.Controls.Add(btnBrowser);

            headPill = new StatusPill();
            headPill.Width = (int)Ui.P(120);
            page.Controls.Add(headPill);

            // 本机 DSH 服务汇总 / 未纳管告警（点击跳到诊断页处理）
            lblSvcSummary = new SectionLabel();
            lblSvcSummary.FontSize = 8.5f;
            lblSvcSummary.Semibold = false;
            lblSvcSummary.Visible = false;
            lblSvcSummary.Cursor = Cursors.Hand;
            lblSvcSummary.Click += delegate { SwitchTab("diag"); };
            page.Controls.Add(lblSvcSummary);

            // 统计卡片
            stState = new StatCard();
            stPort = new StatCard();
            stProc = new StatCard();
            StatCard[] cards = { stState, stPort, stProc };
            for (int i = 0; i < cards.Length; i++)
            {
                cards[i].Size = new Size((int)Ui.P(220), (int)Ui.P(80));
                page.Controls.Add(cards[i]);
            }
            stState.Title = "服务状态";
            stState.Value = "—";
            stState.Sub = "上次探测";
            stPort.Title = "监听地址";
            stPort.Value = "—";
            stPort.Sub = "绑定";
            stProc.Title = "进程";
            stProc.Value = "—";
            stProc.Sub = "内存占用";

            stLan = new StatCard();
            stLan.Size = new Size((int)Ui.P(454), (int)Ui.P(96));
            stLan.Title = "局域网访问";
            stLan.Value = "—";
            stLan.Sub = "点此设置：把绑定地址改成某个网卡 IP，供局域网内其他设备访问";
            stLan.Cursor = Cursors.Hand;
            stLan.Click += delegate { ShowLanAccess(); };
            page.Controls.Add(stLan);

            stEnv = new StatCard();
            stEnv.Size = new Size((int)Ui.P(454), (int)Ui.P(96));
            stEnv.Title = "环境信息";
            stEnv.Value = "—";
            stEnv.Sub = "";
            page.Controls.Add(stEnv);

            // 诊断信息小字
            SectionLabel note = new SectionLabel();
            note.Caption = "DeepSeek Harness · 本地服务管理器";
            note.Faint = true;
            note.Semibold = false;
            note.FontSize = 8.5f;
            note.Location = new Point((int)Ui.P(22), (int)Ui.P(286));
            note.Size = new Size((int)Ui.P(400), (int)Ui.P(18));
            page.Controls.Add(note);

            // 响应式布局：按钮与卡片随页面宽度重排，任何窗口大小都不溢出
            LayoutOverview(page);
            page.Resize += delegate { LayoutOverview(page); };

            return page;
        }

        // 概览页汇总行的位置依赖状态胶囊的宽度，而胶囊宽度是随文案（"运行中 · PID 1234"）
        // 在 RefreshOverview 里 FitWidth 变化的——所以每次刷新都要重算，否则会被胶囊压住。
        void LayoutSvcSummary()
        {
            if (lblSvcSummary == null || headPill == null) return;
            Control page = lblSvcSummary.Parent;
            if (page == null) return;
            int M = (int)Ui.P(20);
            int sx = M + headPill.Width + (int)Ui.P(14);
            int sw = page.Width - M - sx;
            if (sw < (int)Ui.P(120)) sw = (int)Ui.P(120);
            lblSvcSummary.Location = new Point(sx, (int)Ui.P(50));
            lblSvcSummary.Size = new Size(sw, (int)Ui.P(24));
        }

        void LayoutOverview(Control page)
        {
            int W = page.Width;
            int M = (int)Ui.P(20);
            int G = (int)Ui.P(14);
            int by = (int)Ui.P(10);

            // 按钮行：右侧对齐（最小 X 让出左侧标题区）
            int minX = M + (int)Ui.P(188);
            int bx = W - M - btnBrowser.Width;
            btnBrowser.Location = new Point(bx, by);
            bx -= (int)Ui.P(8) + btnRestart.Width;
            btnRestart.Location = new Point(bx, by);
            bx -= (int)Ui.P(8) + btnStop.Width;
            btnStop.Location = new Point(bx, by);
            bx -= (int)Ui.P(8) + btnStart.Width;
            btnStart.Location = new Point(bx < minX ? minX : bx, by);

            headPill.Location = new Point(M, (int)Ui.P(48));
            LayoutSvcSummary();

            // 三张统计卡：平分可用宽度
            int cw = (W - M * 2 - G * 2) / 3;
            if (cw < (int)Ui.P(150)) cw = (int)Ui.P(150);
            stState.Location = new Point(M, (int)Ui.P(84));
            stPort.Location = new Point(M + cw + G, (int)Ui.P(84));
            stProc.Location = new Point(M + 2 * (cw + G), (int)Ui.P(84));
            stState.Size = new Size(cw, (int)Ui.P(80));
            stPort.Size = new Size(cw, (int)Ui.P(80));
            stProc.Size = new Size(cw, (int)Ui.P(80));

            // 两张宽卡：各占一半
            int ww = (W - M * 2 - G) / 2;
            if (ww < (int)Ui.P(180)) ww = (int)Ui.P(180);
            stLan.Location = new Point(M, (int)Ui.P(178));
            stEnv.Location = new Point(M + ww + G, (int)Ui.P(178));
            stLan.Size = new Size(ww, (int)Ui.P(100));
            stEnv.Size = new Size(ww, (int)Ui.P(100));
            stLan.SubWrap = true;
            stEnv.SubWrap = true;
        }

        // ── 日志页 ──
        Control BuildLogs()
        {
            BaseControl page = new BaseControl();
            page.Dock = DockStyle.Fill;
            tabPages["logs"] = page;

            logView = new LogView();
            logView.Dock = DockStyle.Fill;
            page.Controls.Add(logView);

            BaseControl bar = new BaseControl();
            bar.Dock = DockStyle.Top;
            bar.Height = (int)Ui.P(46);
            page.Controls.Add(bar);

            SwitchControl swAuto = new SwitchControl();
            swAuto.Label = "自动滚动";
            swAuto.Location = new Point((int)Ui.P(14), (int)Ui.P(8));
            swAuto.Size = new Size((int)Ui.P(140), (int)Ui.P(30));
            swAuto.Checked = true;
            swAuto.Changed += delegate { logView.AutoScroll = swAuto.Checked; };
            bar.Controls.Add(swAuto);

            PillButton btnClear = new PillButton();
            btnClear.Kind = PillButton.Variant.Ghost;
            btnClear.Label = "清空显示";
            btnClear.Location = new Point((int)Ui.P(170), (int)Ui.P(7));
            btnClear.Size = new Size((int)Ui.P(84), (int)Ui.P(32));
            btnClear.Click += delegate { logView.ClearAll(); logPos.Clear(); logFile.Clear(); logCarry.Clear(); logEmptyHintShown = false; };
            bar.Controls.Add(btnClear);

            PillButton btnOpen = new PillButton();
            btnOpen.Kind = PillButton.Variant.Ghost;
            btnOpen.Glyph = "\uE8B7";
            btnOpen.Label = "日志文件夹";
            btnOpen.Location = new Point((int)Ui.P(262), (int)Ui.P(7));
            btnOpen.Size = new Size((int)Ui.P(104), (int)Ui.P(32));
            btnOpen.Click += delegate
            {
                try
                {
                    if (!Directory.Exists(Settings.LogsDir)) Directory.CreateDirectory(Settings.LogsDir);
                    Process.Start("explorer.exe", "\"" + Settings.LogsDir + "\"");
                }
                catch { }
            };
            bar.Controls.Add(btnOpen);

            return page;
        }

        // ── 设置页 ──
        Control BuildSettings()
        {
            BaseControl page = new BaseControl();
            page.Dock = DockStyle.Fill;
            tabPages["settings"] = page;

            // 当前实例卡片
            SectionLabel lInst = new SectionLabel();
            lInst.Caption = "当前实例";
            lInst.Location = new Point((int)Ui.P(20), (int)Ui.P(18));
            lInst.Size = new Size((int)Ui.P(200), (int)Ui.P(20));
            page.Controls.Add(lInst);

            swAutoOpen = new SwitchControl();
            swAutoOpen.Label = "启动成功后自动打开浏览器";
            swAutoOpen.Location = new Point((int)Ui.P(20), (int)Ui.P(46));
            swAutoOpen.Size = new Size((int)Ui.P(320), (int)Ui.P(30));
            swAutoOpen.Changed += delegate { if (selected != null) { selected.Cfg.AutoOpenBrowser = swAutoOpen.Checked; Settings.Save(); } };
            page.Controls.Add(swAutoOpen);

            swWatch = new SwitchControl();
            swWatch.Label = "看门狗：意外退出自动重启";
            swWatch.Location = new Point((int)Ui.P(20), (int)Ui.P(82));
            swWatch.Size = new Size((int)Ui.P(320), (int)Ui.P(30));
            swWatch.Changed += delegate { if (selected != null) { selected.Cfg.Watchdog = swWatch.Checked; Settings.Save(); } };
            page.Controls.Add(swWatch);

            // 通用卡片
            SectionLabel lGen = new SectionLabel();
            lGen.Caption = "通用";
            lGen.Location = new Point((int)Ui.P(20), (int)Ui.P(140));
            lGen.Size = new Size((int)Ui.P(200), (int)Ui.P(20));
            page.Controls.Add(lGen);

            swAutostart = new SwitchControl();
            swAutostart.Label = "开机自启动（登录后最小化到托盘）";
            swAutostart.Location = new Point((int)Ui.P(20), (int)Ui.P(168));
            swAutostart.Size = new Size((int)Ui.P(340), (int)Ui.P(30));
            swAutostart.Changed += delegate { ApplyAutostart(swAutostart.Checked); };
            page.Controls.Add(swAutostart);

            swCloseExits = new SwitchControl();
            swCloseExits.Label = "关闭窗口时直接退出（否则最小化到托盘）";
            swCloseExits.Location = new Point((int)Ui.P(20), (int)Ui.P(204));
            swCloseExits.Size = new Size((int)Ui.P(340), (int)Ui.P(30));
            swCloseExits.Changed += delegate { Settings.Data.CloseExits = swCloseExits.Checked; Settings.Save(); };
            page.Controls.Add(swCloseExits);

            // 主题：分节标题 → 当前主题文字 → 切换按钮（上下排列，互不遮挡）
            SectionLabel lTheme = new SectionLabel();
            lTheme.Caption = "主题";
            lTheme.Location = new Point((int)Ui.P(20), (int)Ui.P(240));
            lTheme.Size = new Size((int)Ui.P(200), (int)Ui.P(20));
            page.Controls.Add(lTheme);

            lblTheme = new SectionLabel();
            lblTheme.UseTextColor = true;
            lblTheme.Semibold = false;
            lblTheme.FontSize = 9.5f;
            lblTheme.Location = new Point((int)Ui.P(20), (int)Ui.P(268));
            lblTheme.Size = new Size((int)Ui.P(220), (int)Ui.P(22));
            page.Controls.Add(lblTheme);

            PillButton btnTheme = new PillButton();
            btnTheme.Kind = PillButton.Variant.Ghost;
            btnTheme.Label = "切换主题";
            btnTheme.Location = new Point((int)Ui.P(20), (int)Ui.P(296));
            btnTheme.Size = new Size((int)Ui.P(92), (int)Ui.P(32));
            btnTheme.Click += delegate
            {
                if (themeAnimating) return;
                themeAnimating = true;

                // 平滑过渡：整体淡暗(90ms) → 在底部瞬间切换主题 → 平滑恢复(150ms)。
                // 不做内容快照混合，避免浅色↔深色交叉产生灰色泥浆感。
                Anim.Start(90, delegate(float p) { Opacity = 1f - 0.8f * p; }, delegate
                {
                    try
                    {
                        // 循环：浅色 → 深色 → 跟随系统 → 浅色
                        string k = Settings.Data.Theme;
                        if (k == "light") Settings.Data.Theme = "dark";
                        else if (k == "dark") Settings.Data.Theme = "system";
                        else Settings.Data.Theme = "light";
                        Theme.Apply(Settings.Data.Theme);
                        Settings.Save();
                        ApplyChrome();
                        ApplyTheme();
                        UpdateSelectedUi(); // 让状态卡/胶囊按新主题刷新颜色
                        RefreshSettings();
                        Native.RedrawAll(Handle); // 强制整窗立即重绘，标题栏/状态区同步变色
                    }
                    finally
                    {
                        Anim.Start(150, delegate(float p) { Opacity = 0.2f + 0.8f * p; },
                            delegate { Opacity = 1f; themeAnimating = false; });
                    }
                });
            };
            page.Controls.Add(btnTheme);

            return page;
        }

        void ApplyAutostart(bool on)
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (k == null) return;
                    if (on) k.SetValue("DeepSeekHarnessManager", "\"" + Application.ExecutablePath + "\" --minimized");
                    else k.DeleteValue("DeepSeekHarnessManager", false);
                }
                Settings.Data.Autostart = on;
                Settings.Save();
            }
            catch { }
        }

        void ApplyTheme()
        {
            BackColor = Theme.Current.Page;
            ApplyThemeRec(Controls);
            Invalidate(true);
        }

        void ApplyThemeRec(Control.ControlCollection coll)
        {
            foreach (Control c in coll)
            {
                if (c is Label)
                {
                    c.BackColor = Color.Transparent; // Label 默认是系统灰底，一律透明以透出页面底色
                    string tag = (c.Tag as string) ?? "muted";
                    if (tag == "faint") c.ForeColor = Theme.Current.TextFaint;
                    else if (tag == "text") c.ForeColor = Theme.Current.Text;
                    else if (tag == "accent") c.ForeColor = Theme.Current.Accent;
                    else c.ForeColor = Theme.Current.TextMuted;
                }
                else if (c is RichTextBox)
                {
                    c.BackColor = Theme.Current.LogBack;
                    c.ForeColor = Theme.Current.LogText;
                    // RichTextBox 的滚动条属于"非客户区"，不跟随深色主题：单独通知 uxtheme 换深色部件
                    if (c.IsHandleCreated)
                    {
                        Native.AllowDarkModeForWindow(c.Handle, Theme.Current.IsDark);
                        Native.ApplyDarkScrollbars(c.Handle, Theme.Current.IsDark);
                    }
                }
                else if (c is TextBox)
                {
                    // Tag="page" 的输入框与页面底色完全一致（诊断页路径框，避免灰色底纹）
                    c.BackColor = (c.Tag as string) == "page" ? Theme.Current.Page : Theme.Current.SurfaceAlt;
                    c.ForeColor = Theme.Current.Text;
                }
                c.Invalidate(true);
                if (c.Controls.Count > 0) ApplyThemeRec(c.Controls);
            }
        }

        // ── 诊断页 ──
        Control BuildDiag()
        {
            BaseControl page = new BaseControl();
            page.Dock = DockStyle.Fill;
            tabPages["diag"] = page;

            diagBox = new RichTextBox();
            diagBox.ReadOnly = true;
            diagBox.BorderStyle = BorderStyle.None;
            diagBox.BackColor = Theme.Current.LogBack;
            diagBox.ForeColor = Theme.Current.LogText;
            diagBox.Font = new Font("Consolas", 9.5f);
            diagBox.Dock = DockStyle.Fill;
            diagBox.Padding = new Padding((int)Ui.P(8));
            page.Controls.Add(diagBox);

            BaseControl bar = new BaseControl();
            bar.Dock = DockStyle.Top;
            bar.Height = (int)Ui.P(46);
            page.Controls.Add(bar);

            PillButton btnRe = new PillButton();
            btnRe.Kind = PillButton.Variant.Ghost;
            btnRe.Glyph = "\uE72C";
            btnRe.Label = "重新检测";
            btnRe.Location = new Point((int)Ui.P(14), (int)Ui.P(7));
            btnRe.Size = new Size((int)Ui.P(96), (int)Ui.P(32));
            btnRe.Click += delegate { ReresolveAndRefresh(); ScanServices(); }; // 重新解析路径 + 重新扫描本机 DSH 服务
            bar.Controls.Add(btnRe);

            PillButton btnCopy = new PillButton();
            btnCopy.Kind = PillButton.Variant.Ghost;
            btnCopy.Glyph = "\uE8C8";
            btnCopy.Label = "复制启动命令";
            btnCopy.Location = new Point((int)Ui.P(118), (int)Ui.P(7));
            btnCopy.Size = new Size((int)Ui.P(116), (int)Ui.P(32));
            btnCopy.Click += delegate
            {
                if (selected == null) return;
                string cmd = "dsh web --host " + selected.Cfg.Host + " --port " + selected.Cfg.Port;
                try { Clipboard.SetText(cmd); } catch { }
            };
            bar.Controls.Add(btnCopy);

            // 一键安装 dsh（用自带/本机 Node 的 npx，需联网一次）
            PillButton btnInstall = new PillButton();
            btnInstall.Kind = PillButton.Variant.Primary;
            btnInstall.Glyph = "\uE895";
            btnInstall.Label = "一键安装 dsh";
            btnInstall.Location = new Point((int)Ui.P(242), (int)Ui.P(7));
            btnInstall.Size = new Size((int)Ui.P(116), (int)Ui.P(32));
            btnInstall.Click += delegate { InstallDsh(btnInstall, "一键安装 dsh", UpdateService.DshLatest); };
            bar.Controls.Add(btnInstall);

            // 手动指定 node/dsh 路径（适配源码仓库/自建安装等非标准方式）
            // 与"未纳管服务"动作条一起放进底部容器，避免多个 Dock=Bottom 控件的叠放顺序不确定
            BaseControl bottomStack = new BaseControl();
            bottomStack.Dock = DockStyle.Bottom;
            bottomStack.Height = (int)Ui.P(92 + 46);
            page.Controls.Add(bottomStack);

            // 未纳管的 DSH 服务：动作条（纳入管理 / 停止），内容每次扫描后重建
            servicesBar = new BaseControl();
            servicesBar.Dock = DockStyle.Top;
            servicesBar.Height = (int)Ui.P(46);
            bottomStack.Controls.Add(servicesBar);

            lblSvcBar = new SectionLabel();
            lblSvcBar.Caption = "本机 DSH 服务：扫描中…";
            lblSvcBar.FontSize = 8.5f;
            // 宽度必须小于按钮起始 x（190）：SectionLabel 是普通控件，会用页面底色刷自己的矩形，
            // 一旦与按钮重叠就会把按钮"擦"掉一截（实测把 Primary 按钮刷成上下两条蓝边）。
            lblSvcBar.Location = new Point((int)Ui.P(14), (int)Ui.P(13));
            lblSvcBar.Size = new Size((int)Ui.P(168), (int)Ui.P(20));
            servicesBar.Controls.Add(lblSvcBar);

            BaseControl pathBar = new BaseControl();
            pathBar.Dock = DockStyle.Bottom;
            pathBar.Height = (int)Ui.P(92);
            bottomStack.Controls.Add(pathBar);

            Label lNode = new Label();
            lNode.Text = "node.exe（可选）";
            // Label 默认 BackColor 是系统灰(SystemColors.Control)，深色页面上就是灰底块，
            // 必须设透明以透出父级页面底色
            lNode.BackColor = Color.Transparent;
            lNode.ForeColor = Theme.Current.TextMuted;
            lNode.Font = new Font("Segoe UI", 8.5f);
            lNode.Location = new Point((int)Ui.P(14), (int)Ui.P(8));
            lNode.AutoSize = true;
            pathBar.Controls.Add(lNode);

            tbNodePath = new TextBox();
            tbNodePath.ReadOnly = true;
            // ReadOnly 输入框默认背景是系统灰，必须显式用主题色。
            // 这里用与页面完全一致的 Page 色（Tag="page"），深色/浅色下都与页面融为一体，
            // 只留细边框区分，不再有任何灰色底纹观感。
            tbNodePath.Tag = "page";
            tbNodePath.BackColor = Theme.Current.Page;
            tbNodePath.ForeColor = Theme.Current.Text;
            tbNodePath.BorderStyle = BorderStyle.FixedSingle;
            tbNodePath.Text = Settings.Data.NodePath;
            tbNodePath.Location = new Point((int)Ui.P(14), (int)Ui.P(26));
            tbNodePath.Size = new Size((int)Ui.P(430), (int)Ui.P(22));
            pathBar.Controls.Add(tbNodePath);

            btnNodeBrowse = new PillButton();
            btnNodeBrowse.Kind = PillButton.Variant.Ghost;
            btnNodeBrowse.Label = "选择";
            btnNodeBrowse.Location = new Point((int)Ui.P(452), (int)Ui.P(24));
            btnNodeBrowse.Size = new Size((int)Ui.P(56), (int)Ui.P(26));
            btnNodeBrowse.Click += delegate
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Title = "选择 node.exe";
                    d.Filter = "node.exe|node.exe";
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    string picked = d.FileName;
                    // 先校验再保存：选错文件（改了名的 exe 等）不应写进配置，否则要到启动服务才暴露
                    btnNodeBrowse.Enabled = false;
                    btnDshBrowse.Enabled = false; // 同一时间只允许校验一行，避免 dsh 用尚未保存的新 node
                    btnNodeBrowse.Label = "校验中";
                    btnNodeBrowse.Invalidate();
                    btnNodeAuto.Enabled = false; // 校验期间禁止「自动」，避免结果回写与清除操作打架
                    Task.Run(delegate
                    {
                        bool timedOut;
                        // 校验给 15s：冷启动/慢盘下 node 也可能明显慢于默认 8s
                        string ver = DshService.RunCapture(picked, "--version", 15000, out timedOut).Trim();
                        bool ok = Regex.IsMatch(ver, @"^v\d+\.\d+\.\d+");
                        SafeInvoke(delegate
                        {
                            btnNodeBrowse.Enabled = true;
                            btnDshBrowse.Enabled = true;
                            btnNodeBrowse.Label = "选择";
                            btnNodeBrowse.Invalidate();
                            UpdatePathButtons();
                            if (!ok)
                            {
                                if (timedOut)
                                {
                                    // 超时不等同于“文件无效”：慢环境里可能是有效的，交用户决定是否仍然保存
                                    if (MsgBox.Show(this, "校验 node.exe 超时（15 秒内未返回版本号）：\n" + picked +
                                        "\n\n是否仍然保存该路径？", "校验超时",
                                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                                }
                                else
                                {
                                    MsgBox.Show(this, "所选文件不是有效的 node.exe：\n" + picked +
                                        "\n\n无法获取版本号（返回：" + (ver.Length == 0 ? "无响应" : ver) + "）。",
                                        "路径无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                    return;
                                }
                            }
                            Settings.Data.NodePath = picked;
                            Settings.Save();
                            tbNodePath.Text = picked;
                            UpdatePathButtons();
                            ReresolveAndRefresh();
                        });
                    });
                }
            };
            pathBar.Controls.Add(btnNodeBrowse);

            btnNodeAuto = new PillButton();
            btnNodeAuto.Kind = PillButton.Variant.Ghost;
            btnNodeAuto.Label = "自动";
            btnNodeAuto.Location = new Point((int)Ui.P(512), (int)Ui.P(24));
            btnNodeAuto.Size = new Size((int)Ui.P(52), (int)Ui.P(26));
            btnNodeAuto.Enabled = Settings.Data.NodePath.Length > 0;
            btnNodeAuto.Click += delegate
            {
                Settings.Data.NodePath = "";
                Settings.Save();
                tbNodePath.Text = "";
                UpdatePathButtons();
                ReresolveAndRefresh();
            };
            pathBar.Controls.Add(btnNodeAuto);

            Label lDsh = new Label();
            lDsh.Text = "dsh 入口（可选）";
            // 同上：Label 默认灰底，必须透明
            lDsh.BackColor = Color.Transparent;
            lDsh.ForeColor = Theme.Current.TextMuted;
            lDsh.Font = new Font("Segoe UI", 8.5f);
            lDsh.Location = new Point((int)Ui.P(14), (int)Ui.P(50));
            lDsh.AutoSize = true;
            pathBar.Controls.Add(lDsh);

            tbDshPath = new TextBox();
            tbDshPath.ReadOnly = true;
            // 同上：用页面色（Tag="page"），与页面完全一致，无灰色底纹
            tbDshPath.Tag = "page";
            tbDshPath.BackColor = Theme.Current.Page;
            tbDshPath.ForeColor = Theme.Current.Text;
            tbDshPath.BorderStyle = BorderStyle.FixedSingle;
            tbDshPath.Text = Settings.Data.DshPath;
            tbDshPath.Location = new Point((int)Ui.P(14), (int)Ui.P(68));
            tbDshPath.Size = new Size((int)Ui.P(430), (int)Ui.P(22));
            pathBar.Controls.Add(tbDshPath);

            btnDshBrowse = new PillButton();
            btnDshBrowse.Kind = PillButton.Variant.Ghost;
            btnDshBrowse.Label = "选择";
            btnDshBrowse.Location = new Point((int)Ui.P(452), (int)Ui.P(66));
            btnDshBrowse.Size = new Size((int)Ui.P(56), (int)Ui.P(26));
            btnDshBrowse.Click += delegate
            {
                using (OpenFileDialog d = new OpenFileDialog())
                {
                    d.Title = "选择 dsh 入口脚本（bin.js）";
                    d.Filter = "JS 文件|*.js;*.mjs;*.cjs|所有文件|*.*";
                    if (d.ShowDialog(this) != DialogResult.OK) return;
                    string picked = d.FileName;
                    btnDshBrowse.Enabled = false;
                    btnNodeBrowse.Enabled = false; // 同一时间只允许校验一行
                    btnDshBrowse.Label = "校验中";
                    btnDshBrowse.Invalidate();
                    btnDshAuto.Enabled = false; // 校验期间禁止「自动」，避免结果回写与清除操作打架
                    Task.Run(delegate
                    {
                        // 校验 dsh 入口需要 node：优先手动指定的 node，其次当前解析结果/自动查找
                        string node = Settings.Data.NodePath;
                        if (node.Length == 0 || !File.Exists(node)) node = DshService.NodeExe;
                        if (node.Length == 0 || !File.Exists(node)) node = DshService.FindNodeExe();
                        string ver = "";
                        bool ok = false;
                        bool timedOut = false;
                        if (node.Length > 0 && File.Exists(node))
                        {
                            ver = DshService.RunCapture(node, "\"" + picked + "\" --version", 15000, out timedOut).Trim();
                            ok = Regex.IsMatch(ver, @"^\d+\.\d+\.\d+");
                        }
                        SafeInvoke(delegate
                        {
                            btnDshBrowse.Enabled = true;
                            btnNodeBrowse.Enabled = true;
                            btnDshBrowse.Label = "选择";
                            btnDshBrowse.Invalidate();
                            UpdatePathButtons();
                            if (!ok)
                            {
                                if (timedOut)
                                {
                                    // 超时不等同于“文件无效”：慢环境里可能是有效的，交用户决定是否仍然保存
                                    if (MsgBox.Show(this, "校验 dsh 入口超时（15 秒内未返回版本号）：\n" + picked +
                                        "\n\n是否仍然保存该路径？", "校验超时",
                                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
                                }
                                else
                                {
                                    string msg = (node.Length == 0 || !File.Exists(node))
                                        ? "尚未找到可用的 node.exe，无法校验 dsh 入口。\n请先在上一行指定 node.exe，再选择 dsh 入口。"
                                        : "所选文件不是有效的 dsh 入口：\n" + picked +
                                          "\n\n无法通过 node 执行 --version（返回：" + (ver.Length == 0 ? "无响应" : ver) + "）。";
                                    MsgBox.Show(this, msg, "路径无效", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                                    return;
                                }
                            }
                            Settings.Data.DshPath = picked;
                            Settings.Save();
                            tbDshPath.Text = picked;
                            UpdatePathButtons();
                            ReresolveAndRefresh();
                        });
                    });
                }
            };
            pathBar.Controls.Add(btnDshBrowse);

            btnDshAuto = new PillButton();
            btnDshAuto.Kind = PillButton.Variant.Ghost;
            btnDshAuto.Label = "自动";
            btnDshAuto.Location = new Point((int)Ui.P(512), (int)Ui.P(66));
            btnDshAuto.Size = new Size((int)Ui.P(52), (int)Ui.P(26));
            btnDshAuto.Enabled = Settings.Data.DshPath.Length > 0;
            btnDshAuto.Click += delegate
            {
                Settings.Data.DshPath = "";
                Settings.Save();
                tbDshPath.Text = "";
                UpdatePathButtons();
                ReresolveAndRefresh();
            };
            pathBar.Controls.Add(btnDshAuto);

            return page;
        }

        // ── 关于页：版本信息 / 更新检查 / 运行环境 / 链接 ──
        // 布局说明：控件直接放在页面上（页面底色），卡片区域只画圆角边框、不填充 Surface，
        // 因此所有文字/按钮背景都与页面一致，任何主题下都不会出现灰色底纹。
        Control BuildAbout()
        {
            BaseControl page = new BaseControl();
            page.Dock = DockStyle.Fill;
            tabPages["about"] = page;

            // 标题区：鲸鱼图标 + 名称 + 副标题
            PictureBox logo = new PictureBox();
            try { logo.Image = Icon.ExtractAssociatedIcon(Application.ExecutablePath).ToBitmap(); } catch { }
            logo.SizeMode = PictureBoxSizeMode.StretchImage;
            logo.BackColor = Color.Transparent; // PictureBox 默认灰底(SystemColors.Control)，必须透明
            logo.Size = new Size((int)Ui.P(40), (int)Ui.P(40));
            logo.Location = new Point((int)Ui.P(20), (int)Ui.P(16));
            page.Controls.Add(logo);

            SectionLabel title = new SectionLabel();
            title.Caption = "DeepSeek Harness 管理器";
            title.UseTextColor = true;
            title.Semibold = true;
            title.FontSize = 15f;
            title.Location = new Point((int)Ui.P(70), (int)Ui.P(18));
            title.Size = new Size((int)Ui.P(320), (int)Ui.P(28));
            page.Controls.Add(title);

            SectionLabel subtitle = new SectionLabel();
            subtitle.Caption = "管理 dsh web 本地服务 · 版本 v" + Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            subtitle.Faint = true;
            subtitle.Semibold = false;
            subtitle.FontSize = 9f;
            subtitle.Location = new Point((int)Ui.P(70), (int)Ui.P(44));
            subtitle.Size = new Size((int)Ui.P(420), (int)Ui.P(20));
            page.Controls.Add(subtitle);

            // ── 更新检查区 ──
            SectionLabel lUpd = new SectionLabel();
            lUpd.Caption = "更新检查";
            lUpd.Location = new Point((int)Ui.P(34), (int)Ui.P(88));
            lUpd.Size = new Size((int)Ui.P(200), (int)Ui.P(20));
            page.Controls.Add(lUpd);

            SectionLabel lDsh = new SectionLabel();
            lDsh.Caption = "dsh 版本";
            lDsh.Semibold = false;
            lDsh.FontSize = 9.5f; // 与右侧版本值同字号同控件，保证水平齐平
            lDsh.Location = new Point((int)Ui.P(34), (int)Ui.P(116));
            lDsh.Size = new Size((int)Ui.P(64), (int)Ui.P(22)); // 宽度按文字收窄，绝不给右侧版本值重叠
            page.Controls.Add(lDsh);

            lblAboutDshVer = new SectionLabel();
            lblAboutDshVer.UseTextColor = true;
            lblAboutDshVer.Semibold = false;
            lblAboutDshVer.FontSize = 9.5f;
            lblAboutDshVer.Location = new Point((int)Ui.P(110), (int)Ui.P(116));
            lblAboutDshVer.Size = new Size((int)Ui.P(200), (int)Ui.P(22));
            page.Controls.Add(lblAboutDshVer);

            btnDshUpgrade = new PillButton();
            btnDshUpgrade.Kind = PillButton.Variant.Primary;
            btnDshUpgrade.Label = "一键升级 dsh";
            btnDshUpgrade.Size = new Size((int)Ui.P(116), (int)Ui.P(30));
            btnDshUpgrade.Click += delegate { UpgradeDsh(btnDshUpgrade, UpdateService.DshLatest, "一键升级 dsh"); };
            page.Controls.Add(btnDshUpgrade);

            btnDshCheck = new PillButton();
            btnDshCheck.Kind = PillButton.Variant.Ghost;
            btnDshCheck.Label = "检查更新";
            btnDshCheck.Size = new Size((int)Ui.P(88), (int)Ui.P(30));
            btnDshCheck.Click += delegate { CheckUpdates(); };
            page.Controls.Add(btnDshCheck);

            // 「升级到预览版」：next 轨可选升级（含破坏性变更，需用户确认），默认隐藏
            btnDshNext = new PillButton();
            btnDshNext.Kind = PillButton.Variant.Ghost;
            btnDshNext.Label = "升级到预览版";
            btnDshNext.Size = new Size((int)Ui.P(116), (int)Ui.P(30));
            btnDshNext.Visible = false;
            btnDshNext.Click += delegate { UpgradeDsh(btnDshNext, UpdateService.DshNext, "升级到预览版"); };
            page.Controls.Add(btnDshNext);

            lblAboutDshStatus = new SectionLabel();
            lblAboutDshStatus.Faint = true;
            lblAboutDshStatus.Semibold = false;
            lblAboutDshStatus.FontSize = 8.5f;
            lblAboutDshStatus.Location = new Point((int)Ui.P(34), (int)Ui.P(146));
            lblAboutDshStatus.Size = new Size((int)Ui.P(560), (int)Ui.P(20));
            page.Controls.Add(lblAboutDshStatus);

            SectionLabel lMgr = new SectionLabel();
            lMgr.Caption = "管理器版本";
            lMgr.Semibold = false;
            lMgr.FontSize = 9.5f; // 与右侧版本值同字号同控件，保证水平齐平
            lMgr.Location = new Point((int)Ui.P(34), (int)Ui.P(176));
            lMgr.Size = new Size((int)Ui.P(72), (int)Ui.P(22)); // 宽度按文字收窄(5字≈66px)，绝不给右侧版本值重叠
            page.Controls.Add(lMgr);

            lblAboutMgrVer = new SectionLabel();
            lblAboutMgrVer.UseTextColor = true;
            lblAboutMgrVer.Semibold = false;
            lblAboutMgrVer.FontSize = 9.5f;
            lblAboutMgrVer.Location = new Point((int)Ui.P(110), (int)Ui.P(176));
            lblAboutMgrVer.Size = new Size((int)Ui.P(200), (int)Ui.P(22));
            page.Controls.Add(lblAboutMgrVer);

            btnMgrUpdate = new PillButton();
            btnMgrUpdate.Kind = PillButton.Variant.Primary;
            btnMgrUpdate.Label = "下载并更新";
            btnMgrUpdate.Size = new Size((int)Ui.P(116), (int)Ui.P(30));
            btnMgrUpdate.Click += delegate { UpdateManager(btnMgrUpdate); };
            page.Controls.Add(btnMgrUpdate);

            btnMgrCheck = new PillButton();
            btnMgrCheck.Kind = PillButton.Variant.Ghost;
            btnMgrCheck.Label = "检查更新";
            btnMgrCheck.Size = new Size((int)Ui.P(88), (int)Ui.P(30));
            btnMgrCheck.Click += delegate { CheckUpdates(); };
            page.Controls.Add(btnMgrCheck);

            lblAboutMgrStatus = new SectionLabel();
            lblAboutMgrStatus.Faint = true;
            lblAboutMgrStatus.Semibold = false;
            lblAboutMgrStatus.FontSize = 8.5f;
            lblAboutMgrStatus.Location = new Point((int)Ui.P(34), (int)Ui.P(206));
            lblAboutMgrStatus.Size = new Size((int)Ui.P(560), (int)Ui.P(20));
            page.Controls.Add(lblAboutMgrStatus);

            // ── 运行环境区 ──
            SectionLabel lEnv = new SectionLabel();
            lEnv.Caption = "运行环境";
            lEnv.Location = new Point((int)Ui.P(34), (int)Ui.P(246));
            lEnv.Size = new Size((int)Ui.P(200), (int)Ui.P(20));
            page.Controls.Add(lEnv);

            lblEnvInfo = new Label();
            lblEnvInfo.BackColor = Color.Transparent;
            lblEnvInfo.ForeColor = Theme.Current.TextMuted;
            lblEnvInfo.Font = new Font("Consolas", 9f);
            lblEnvInfo.Location = new Point((int)Ui.P(34), (int)Ui.P(270));
            lblEnvInfo.Size = new Size((int)Ui.P(560), (int)Ui.P(92)); // 一行一项：最多 5 行（含 DSH_WEB_URL/提示）
            page.Controls.Add(lblEnvInfo);

            PillButton btnLogOpen = new PillButton();
            btnLogOpen.Kind = PillButton.Variant.Ghost;
            btnLogOpen.Label = "打开日志目录";
            btnLogOpen.Size = new Size((int)Ui.P(110), (int)Ui.P(28));
            btnLogOpen.Click += delegate
            {
                try
                {
                    if (!Directory.Exists(Settings.LogsDir)) Directory.CreateDirectory(Settings.LogsDir);
                    Process.Start("explorer.exe", "\"" + Settings.LogsDir + "\"");
                }
                catch { }
            };
            page.Controls.Add(btnLogOpen);

            // ── 链接行 ──
            int ly = (int)Ui.P(374);
            PillButton btnDoc = LinkButton(page, "DeepSeek Harness 文档", "https://www.npmjs.com/package/@deepseek-ai/dsh", ly);
            PillButton btnRepo = LinkButton(page, "GitHub 仓库", "https://github.com/wuxingyuyouxing/DeepSeek-Harness-Manager", ly);
            PillButton btnRel = LinkButton(page, "更新记录", "https://github.com/wuxingyuyouxing/DeepSeek-Harness-Manager/releases", ly);
            btnDoc.Location = new Point((int)Ui.P(20), ly);
            btnRepo.Location = new Point((int)Ui.P(208), ly); // 按钮宽176 + 12px 间距
            btnRel.Location = new Point((int)Ui.P(396), ly);

            // 版权
            SectionLabel copy = new SectionLabel();
            copy.Caption = "Copyright © 2026 DeepSeek Harness · MIT License";
            copy.Faint = true;
            copy.Semibold = false;
            copy.FontSize = 8.5f;
            copy.Location = new Point((int)Ui.P(20), ly + (int)Ui.P(52));
            copy.Size = new Size((int)Ui.P(400), (int)Ui.P(18));
            page.Controls.Add(copy);

            SectionLabel tm = new SectionLabel();
            tm.Caption = "鲸鱼 Logo 为 DeepSeek 商标，仅用于标识本工具管理的目标产品";
            tm.Faint = true;
            tm.Semibold = false;
            tm.FontSize = 8f;
            tm.Location = new Point((int)Ui.P(20), ly + (int)Ui.P(70));
            tm.Size = new Size((int)Ui.P(500), (int)Ui.P(18));
            page.Controls.Add(tm);

            // 分组圆角边框（只描边不填充：控件背景与页面一致，无底纹）
            page.Paint += delegate(object s, PaintEventArgs e)
            {
                Theme T = Theme.Current;
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                RectangleF rc1 = new RectangleF((int)Ui.P(14), (int)Ui.P(78), page.Width - (int)Ui.P(28), (int)Ui.P(150));
                using (Pen p = new Pen(T.Border)) Draw.StrokeRound(e.Graphics, p, rc1, Ui.P(10));
                RectangleF rc2 = new RectangleF((int)Ui.P(14), (int)Ui.P(236), page.Width - (int)Ui.P(28), (int)Ui.P(130));
                using (Pen p = new Pen(T.Border)) Draw.StrokeRound(e.Graphics, p, rc2, Ui.P(10));
            };

            // 按钮右对齐 + 动态宽度跟随
            page.Resize += delegate
            {
                int bx = page.Width - (int)Ui.P(28) - btnDshCheck.Width;
                btnDshCheck.Location = new Point(bx, (int)Ui.P(114));
                btnDshUpgrade.Location = new Point(bx - (int)Ui.P(8) - btnDshUpgrade.Width, (int)Ui.P(114));
                btnDshNext.Location = new Point(btnDshUpgrade.Left - (int)Ui.P(8) - btnDshNext.Width, (int)Ui.P(114));
                int bx2 = page.Width - (int)Ui.P(28) - btnMgrCheck.Width;
                btnMgrCheck.Location = new Point(bx2, (int)Ui.P(174));
                btnMgrUpdate.Location = new Point(bx2 - (int)Ui.P(8) - btnMgrUpdate.Width, (int)Ui.P(174));
                lblAboutDshStatus.Width = page.Width - (int)Ui.P(68);
                lblAboutMgrStatus.Width = page.Width - (int)Ui.P(68);
                lblEnvInfo.Width = page.Width - (int)Ui.P(198); // 收窄，给右侧按钮留位
                btnLogOpen.Location = new Point(page.Width - (int)Ui.P(28) - (int)Ui.P(20) - btnLogOpen.Width, (int)Ui.P(300));
            };

            RefreshAbout();
            return page;
        }

        PillButton LinkButton(Control page, string label, string url, int y)
        {
            PillButton b = new PillButton();
            b.Kind = PillButton.Variant.Ghost;
            b.Label = label;
            b.Size = new Size((int)Ui.P(176), (int)Ui.P(30)); // 加宽：长文案（如"DeepSeek Harness 文档"）不被裁剪
            b.Click += delegate { try { Process.Start(url); } catch { } };
            page.Controls.Add(b);
            return b;
        }

        // 刷新关于页：版本显示 / 检查状态 / 环境信息
        void RefreshAbout()
        {
            if (lblAboutDshVer == null) return;
            Theme T = Theme.Current;
            string localDsh = DshService.DshVersion.Length > 0 ? DshService.DshVersion : "未知";
            lblAboutDshVer.Caption = localDsh;
            lblAboutDshVer.Invalidate();
            // 双轨：latest（稳定轨）默认提示；next（预览轨）作为可选更新，明确标注风险
            bool latestUp = UpdateService.DshLatest.Length > 0 && localDsh != "未知" &&
                UpdateService.CompareVersions(UpdateService.DshLatest, localDsh) > 0;
            bool nextUp = UpdateService.DshNext.Length > 0 && localDsh != "未知" &&
                UpdateService.CompareVersions(UpdateService.DshNext, localDsh) > 0;
            if (UpdateService.DshLatest.Length > 0)
            {
                if (latestUp)
                {
                    lblAboutDshStatus.Caption = "发现新版本 " + UpdateService.DshLatest + "（当前 " + localDsh + "）→ 点击「一键升级 dsh」";
                    lblAboutDshStatus.CustomColor = T.Warn;
                }
                else if (nextUp)
                {
                    lblAboutDshStatus.Caption = "已是最新稳定版 " + localDsh + " · 可选预览版 " + UpdateService.DshNext + "（含破坏性变更）";
                    lblAboutDshStatus.CustomColor = T.Warn;
                }
                else
                {
                    lblAboutDshStatus.Caption = "已是最新版本 " + localDsh;
                    lblAboutDshStatus.CustomColor = Color.Empty;
                }
            }
            else
            {
                lblAboutDshStatus.Caption = UpdateService.Checked ? "检查失败（可能离线）" : "尚未检查";
                lblAboutDshStatus.CustomColor = Color.Empty;
            }
            lblAboutDshStatus.Invalidate();

            string cur = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            lblAboutMgrVer.Caption = "v" + cur;
            lblAboutMgrVer.Invalidate();
            if (UpdateService.ManagerLatest.Length > 0)
            {
                if (UpdateService.CompareVersions(UpdateService.ManagerLatest, cur) > 0)
                {
                    lblAboutMgrStatus.Caption = "发现新版本 v" + UpdateService.ManagerLatest + " → 点击「下载并更新」";
                    lblAboutMgrStatus.CustomColor = T.Warn;
                    btnMgrUpdate.Enabled = true;
                }
                else
                {
                    lblAboutMgrStatus.Caption = "已是最新版本";
                    lblAboutMgrStatus.CustomColor = Color.Empty;
                    btnMgrUpdate.Enabled = false;
                }
            }
            else
            {
                lblAboutMgrStatus.Caption = UpdateService.Checked ? "检查失败（可能离线）" : "尚未检查";
                lblAboutMgrStatus.CustomColor = Color.Empty;
                btnMgrUpdate.Enabled = false;
            }
            lblAboutMgrStatus.Invalidate();

            // 运行环境（完整信息放这里，不限行数；概览卡只保留两行摘要）
            string home = Environment.GetEnvironmentVariable("DSH_HOME");
            bool homeExplicit = !string.IsNullOrEmpty(home);
            if (!homeExplicit) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
            string url = Environment.GetEnvironmentVariable("DSH_WEB_URL");
            // 一行一项：之前把 node/dsh/DSH_HOME 挤在同一行，宽度不够时会在词中间折断（"（默 / 认）"）
            string envInfo = "node " + (DshService.NodeVersion.Length > 0 ? DshService.NodeVersion : "未知")
                + "   ·   dsh " + (localDsh != "未知" ? localDsh : "未知") + "\n"
                + "DSH_HOME: " + home + (homeExplicit ? "" : "（默认）") + "\n"
                + (!string.IsNullOrEmpty(url) ? "DSH_WEB_URL: " + url + "\n" : "") // 环境变量可能不存在(null)，勿直接 .Length
                + "应用目录: " + Settings.AppDir + "\n"
                + "日志目录: " + Settings.LogsDir;
            if (!homeExplicit) envInfo += "\n提示：DSH_HOME 未显式设置，可在系统环境变量中设置后重启管理器。";
            lblEnvInfo.Text = envInfo;

            // 一键升级可用性：dsh 可升级（npm 全局安装 / npx 缓存安装）且确实发现新版才可点；
            // 已是最新 / 检查失败 / 版本未知 → 禁用（避免白跑一次安装）
            bool canUpgrade = DshUpgradeable() && latestUp;
            btnDshUpgrade.Enabled = canUpgrade;
            btnDshUpgrade.Invalidate();
            // 「升级到预览版」：仅当存在高于本地的 next 预览版时可点
            bool canNext = DshUpgradeable() && nextUp;
            btnDshNext.Visible = canNext;
            btnDshNext.Enabled = canNext;
            btnDshNext.Invalidate();
        }

        // dsh 是否可一键升级：按当前生效入口判断——npm 全局安装 或 npx 缓存安装均可
        // （全局升级用 npm install -g，升级后管理器自动改指到全局路径）；
        // 源码仓库/自定义等非标准路径则引导手动更新，不做一键升级
        static bool DshUpgradeable()
        {
            string bin = DshService.BinJs;
            if (bin.Length == 0) bin = Settings.Data.AutoDshPath;
            if (bin.Length == 0) return true; // 尚无路径：允许安装/升级
            bool npxCache = bin.IndexOf("_npx", StringComparison.OrdinalIgnoreCase) >= 0;
            bool npmGlobal = bin.IndexOf("\\node_modules\\@deepseek-ai\\dsh\\lib\\bin.js", StringComparison.OrdinalIgnoreCase) >= 0;
            return npxCache || npmGlobal;
        }

        // 手动检查 dsh + 管理器更新
        void CheckUpdates()
        {
            if (aboutBusy) return;
            aboutBusy = true;
            if (lblAboutDshStatus != null) { lblAboutDshStatus.Caption = "正在检查…"; lblAboutDshStatus.CustomColor = Color.Empty; lblAboutDshStatus.Invalidate(); }
            if (lblAboutMgrStatus != null) { lblAboutMgrStatus.Caption = "正在检查…"; lblAboutMgrStatus.CustomColor = Color.Empty; lblAboutMgrStatus.Invalidate(); }
            UpdateService.CheckAllAsync(delegate
            {
                SafeInvoke(delegate { aboutBusy = false; RefreshAbout(); });
            });
        }

        // 启动时静默检查一次：有更新弹托盘气泡
        void AutoCheckUpdates()
        {
            UpdateService.CheckAllAsync(delegate
            {
                SafeInvoke(delegate
                {
                    RefreshAbout();
                    string msg = "";
                    string localDsh = DshService.DshVersion;
                    if (UpdateService.DshLatest.Length > 0 && localDsh.Length > 0 &&
                        UpdateService.CompareVersions(UpdateService.DshLatest, localDsh) > 0)
                        msg = "dsh 新版本 " + UpdateService.DshLatest + " 可用";
                    string cur = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
                    if (UpdateService.ManagerLatest.Length > 0 && UpdateService.CompareVersions(UpdateService.ManagerLatest, cur) > 0)
                        msg = (msg.Length > 0 ? msg + "；" : "") + "管理器新版本 v" + UpdateService.ManagerLatest + " 可用";
                    if (msg.Length > 0)
                    {
                        try { tray.ShowBalloonTip(5000, "发现更新", msg + "\n到「关于」页查看详情。", ToolTipIcon.Info); } catch { }
                    }
                });
            });
        }

        // 一键升级 dsh（targetVersion：目标版本；trackLabel：按钮/弹窗文案，如"一键升级 dsh"/"升级到预览版"）
        // 停服安全（先停止运行中的全部实例、装完自动重启）统一由 InstallDsh 内部处理。
        void UpgradeDsh(PillButton btn, string targetVersion, string trackLabel)
        {
            if (!DshUpgradeable())
            {
                MsgBox.Show(this, "当前 dsh 来自手动指定/自定义路径，无法一键升级。\n请到「诊断」页查看 dsh 入口路径并自行更新。", trackLabel, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 兜底：目标版本不高于本地时不白跑安装
            string localDsh = DshService.DshVersion;
            if (targetVersion.Length > 0 && localDsh.Length > 0 &&
                UpdateService.CompareVersions(targetVersion, localDsh) <= 0)
            {
                MsgBox.Show(this, "dsh 已是最新版本（" + localDsh + "），无需升级。", trackLabel, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            InstallDsh(btn, trackLabel, targetVersion);
        }

        // 管理器半自动自更新：下载便携包 → 校验 → 解压 → update.bat 替换 → 自动重启
        void UpdateManager(PillButton btn)
        {
            if (aboutBusy) return;
            if (UpdateService.ManagerLatestUrl.Length == 0)
            {
                CheckUpdates();
                MsgBox.Show(this, "正在检查更新，请稍后在「关于」页查看结果。", "更新管理器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string cur = Assembly.GetExecutingAssembly().GetName().Version.ToString(3);
            if (UpdateService.ManagerLatest.Length == 0 || UpdateService.CompareVersions(UpdateService.ManagerLatest, cur) <= 0)
            {
                MsgBox.Show(this, "当前已是最新版本。", "更新管理器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 安装版：不自动替换（避免破坏安装器/卸载入口），引导走 Setup 升级
            if (IsInstalledVersion())
            {
                MsgBox.Show(this, "检测到当前为安装版安装。为避免破坏安装器与卸载功能，请下载 Setup 安装包重新运行安装向导完成升级（配置与日志会保留）。\n\n即将打开下载页…",
                    "更新管理器", MessageBoxButtons.OK, MessageBoxIcon.Information);
                OpenUrl("https://github.com/wuxingyuyouxing/DeepSeek-Harness-Manager/releases/latest");
                return;
            }
            if (MsgBox.Show(this, "发现新版本 v" + UpdateService.ManagerLatest + "。\n将下载便携包（约 36MB）并替换当前程序，完成后自动重启管理器。\n\n继续吗？",
                "更新管理器", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            aboutBusy = true;
            btn.Label = "下载中 0%";
            btn.Enabled = false;
            btn.Invalidate();

            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            string tmpDir = Path.Combine(exeDir, ".update-tmp");
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true); } catch { }
            try { Directory.CreateDirectory(tmpDir); } catch { }
            string zipPath = Path.Combine(tmpDir, "manager.zip");
            string newExe = Path.Combine(tmpDir, "DeepSeek-Harness-Manager.exe");

            WebClient wc = new WebClient();
            wc.DownloadProgressChanged += delegate(object s, DownloadProgressChangedEventArgs e)
            {
                SafeInvoke(delegate { btn.Label = "下载中 " + e.ProgressPercentage + "%"; btn.Invalidate(); });
            };
            wc.DownloadFileCompleted += delegate(object s, System.ComponentModel.AsyncCompletedEventArgs e)
            {
                if (e.Error != null)
                {
                    try { wc.Dispose(); } catch { }
                    SafeInvoke(delegate { FinishUpdateUi(btn, false, "下载失败：" + e.Error.Message); });
                    return;
                }
                // 校验(可能联网) + 解压放后台线程，避免卡 UI
                Task.Run(delegate
                {
                    string err = VerifyAndExtract(zipPath, newExe, tmpDir);
                    SafeInvoke(delegate
                    {
                        try { wc.Dispose(); } catch { }
                        if (err.Length > 0) { FinishUpdateUi(btn, false, err); return; }
                        // 生成 update.bat 并启动，然后退出主程序（bat 等进程退出后替换并重启）
                        WriteUpdateBat(tmpDir, newExe);
                        btn.Label = "更新就绪，即将重启…";
                        btn.Invalidate();
                        try
                        {
                            Process.Start(new ProcessStartInfo("cmd.exe", "/c \"" + Path.Combine(tmpDir, "update.bat") + "\"")
                            { UseShellExecute = false, CreateNoWindow = true });
                        }
                        catch { }
                        ReallyExit();
                    });
                });
            };
            try { wc.DownloadFileAsync(new Uri(UpdateService.ManagerLatestUrl), zipPath); }
            catch (Exception ex) { try { wc.Dispose(); } catch { } FinishUpdateUi(btn, false, "无法开始下载：" + ex.Message); }
        }

        // 下载/更新结束后的按钮与状态复位；err 为空表示成功进入重启
        void FinishUpdateUi(PillButton btn, bool ok, string err)
        {
            aboutBusy = false;
            btn.Enabled = true;
            btn.Label = "下载并更新";
            btn.Invalidate();
            if (err.Length > 0)
            {
                if (lblAboutMgrStatus != null) { lblAboutMgrStatus.Caption = err; lblAboutMgrStatus.Invalidate(); }
                MsgBox.Show(this, err, "更新管理器", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        // 校验下载的 zip（有 checksums.txt 时比对 SHA-256）并解压出主程序
        static string VerifyAndExtract(string zipPath, string newExe, string tmpDir)
        {
            if (UpdateService.ManagerChecksumsUrl.Length > 0)
            {
                string cs = UpdateService.HttpGet(UpdateService.ManagerChecksumsUrl);
                string hash = Sha256(zipPath);
                if (cs.Length > 0 && hash.Length > 0 && cs.IndexOf(hash, StringComparison.OrdinalIgnoreCase) < 0)
                    return "下载文件校验失败（SHA-256 不匹配），已取消更新。";
            }
            try
            {
                using (FileStream fs = File.OpenRead(zipPath))
                using (System.IO.Compression.ZipArchive za = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read))
                {
                    System.IO.Compression.ZipArchiveEntry entry = null;
                    foreach (System.IO.Compression.ZipArchiveEntry en in za.Entries)
                        if (en.FullName.Equals("DeepSeek-Harness-Manager.exe", StringComparison.OrdinalIgnoreCase)) { entry = en; break; }
                    if (entry == null) return "便携包中未找到主程序，已取消更新。";
                    using (Stream es = entry.Open())
                    using (FileStream ofs = new FileStream(newExe, FileMode.Create, FileAccess.Write))
                        es.CopyTo(ofs);
                }
            }
            catch (Exception ex) { return "解压失败：" + ex.Message; }
            return "";
        }

        // 生成 update.bat：等主进程退出 → copy 覆盖 exe → 启动新 exe → 清理临时目录。
        // 不先 del：copy 失败（杀软锁定/磁盘满）时旧 exe 仍在，可继续运行，绝不"静默卸载"。
        static void WriteUpdateBat(string tmpDir, string newExe)
        {
            string exe = Application.ExecutablePath;
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine(":loop");
            sb.AppendLine("tasklist /fi \"imagename eq DeepSeek-Harness-Manager.exe\" 2>nul | find /i \"DeepSeek-Harness-Manager.exe\" >nul");
            sb.AppendLine("if %errorlevel%==0 (");
            sb.AppendLine("  timeout /t 1 /nobreak >nul");
            sb.AppendLine("  goto loop");
            sb.AppendLine(")");
            sb.AppendLine("copy /y \"" + newExe + "\" \"" + exe + "\" >nul");
            sb.AppendLine("if %errorlevel%==0 (");
            sb.AppendLine("  start \"\" \"" + exe + "\"");
            sb.AppendLine(") else (");
            sb.AppendLine("  echo update copy failed at %date% %time% > \"" + Path.Combine(tmpDir, "update-error.log") + "\"");
            sb.AppendLine("  start \"\" \"" + exe + "\"");
            sb.AppendLine(")");
            sb.AppendLine("rd /s /q \"" + tmpDir + "\"");
            // bat 需与系统代码页一致才能正确解析中文路径
            File.WriteAllText(Path.Combine(tmpDir, "update.bat"), sb.ToString(), Encoding.Default);
        }

        static string Sha256(string file)
        {
            try
            {
                using (FileStream fs = File.OpenRead(file))
                using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
            }
            catch { return ""; }
        }

        // 当前是否安装版安装（注册表有安装记录且 exe 位于安装目录）
        static bool IsInstalledVersion()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeepSeekHarnessManager"))
                {
                    if (k == null) return false;
                    string loc = (string)k.GetValue("InstallLocation") ?? "";
                    return loc.Length > 0 && Application.ExecutablePath.StartsWith(loc, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { return false; }
        }

        static void OpenUrl(string url)
        {
            try { Process.Start(url); } catch { }
        }

        // 通过 npm 全局安装/升级 dsh CLI（后台执行，输出实时流式显示在诊断框，按钮显示已用秒数）
        // 全局安装常驻在 npm 全局目录（npm root -g），用户清理 npm 缓存不会把 dsh 清掉。
        // targetVersion：目标版本号（"" 表示装 npm latest 标签）。
        // 安全原则（唯一的安防点）：安装/升级会替换 dsh 程序文件，若检测到实例正在运行，
        // 一律先停止全部（绝不覆盖运行中的文件），完成后自动重启。升级与「一键安装」共用本方法。
        void InstallDsh(PillButton btn, string doneLabel, string targetVersion)
        {
            if (DshService.NodeExe.Length == 0) DshService.Resolve();
            if (DshService.NodeExe.Length == 0)
            {
                MsgBox.Show(this, "未找到 node.exe，无法安装 dsh。", "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (installingDsh) return;
            installingDsh = true;
            btn.Enabled = false;
            btn.Label = "安装中 0s";
            btn.Invalidate();
            // 停服安全：收集全部运行中实例 → 弹窗确认 → 打 Busy/ManualStopped 标记（双保险阻断看门狗）→ 停止
            List<InstanceRuntime> toRestart = new List<InstanceRuntime>();
            foreach (InstanceRuntime rt in runtimes)
            {
                if (rt.State == SvcState.Running || rt.State == SvcState.Starting) toRestart.Add(rt);
            }
            if (toRestart.Count > 0)
            {
                string msg = "检测到 " + toRestart.Count + " 个 dsh 实例正在运行。\n"
                    + "安装/升级将替换 dsh 程序文件，为避免破坏正在运行的服务，会先停止这些实例，完成后自动重启。\n\n继续吗？";
                if (MsgBox.Show(this, msg, doneLabel, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    btn.Enabled = true;
                    btn.Label = doneLabel;
                    btn.Invalidate();
                    installingDsh = false;
                    return;
                }
            }
            // 停服在后台执行（taskkill 等待等可能数秒/实例），避免 UI 线程冻结；
            // 停服完成后再回到 UI 线程开始安装（AppendDiag/计时器/RunStream 均需 UI 线程）
            if (toRestart.Count == 0)
            {
                StartInstallAfterStop(btn, doneLabel, targetVersion, toRestart);
            }
            else
            {
                Task.Run(delegate
                {
                    foreach (InstanceRuntime rt in toRestart)
                    {
                        rt.Busy = true;              // 阻断看门狗轮询自动拉起
                        rt.Cfg.ManualStopped = true; // 阻断看门狗（双保险）
                        DshService.Stop(rt, false);
                        SafeInvoke(delegate { rt.InvalidateProbes(); rt.State = SvcState.Stopped; UpdateSelectedUi(); });
                    }
                }).ContinueWith(delegate
                {
                    SafeInvoke(delegate { StartInstallAfterStop(btn, doneLabel, targetVersion, toRestart); });
                }, TaskScheduler.Default);
            }
        }

        // 停服完成后开始 npm 安装/升级（在 UI 线程执行）
        void StartInstallAfterStop(PillButton btn, string doneLabel, string targetVersion, List<InstanceRuntime> toRestart)
        {
            UpdateSelectedUi();

            // 显式指定目标版本：@deepseek-ai/dsh 只发 rc 预发布版，npm 的 latest 标签停在较早的 rc，
            // 不指定版本会装 latest（如 rc.7），导致"升级完成但版本没变"。
            string pkg = "@deepseek-ai/dsh";
            if (targetVersion.Length > 0) pkg += "@" + targetVersion;
            AppendDiag("正在安装 " + pkg + "（需要联网，首次约 1-2 分钟）…", Theme.Current.LogWarn);
            AppendDiag("安装进度会实时显示在下方，请耐心等待。", Theme.Current.LogText);

            // 按钮上显示已用秒数，让用户明确知道"正在安装、没有卡死"
            DateTime start = DateTime.Now;
            Timer ticker = new Timer();
            ticker.Interval = 1000;
            ticker.Tick += delegate
            {
                int sec = (int)(DateTime.Now - start).TotalSeconds;
                btn.Label = "安装中 " + sec + "s";
                btn.Invalidate();
            };
            ticker.Start();

            string npm = Path.Combine(Path.GetDirectoryName(DshService.NodeExe), "npm.cmd");
            // npm 全局安装：常驻在 npm 全局目录（npm root -g），清理 npm 缓存不影响 dsh。
            // ⚠ 不能用 --prefer-offline：它会命中过期的 packument 缓存，dsh 升级到新版本后，
            //   npm 仍按旧清单解析，直接 ETARGET "No matching version found" 秒失败；
            //   而旧 dsh 还在，若不校验版本会误报"安装完成"（实测 0.1.1-rc.2 升级踩过这个坑）。
            // --dangerously-allow-all-scripts：npm 11+ 默认不执行安装脚本，而 dsh 依赖 node-pty、
            //   koffi 等原生模块，必须跑其 install/postinstall 脚本才能构建完整；该开关恢复
            //   npm 11 之前的默认行为（安装的是官方信任包，属预期行为）。
            // --no-audit/--no-fund 减少无谓网络请求；整棵依赖树较慢时由 30 分钟超时兜底。
            string installCmd = "/c \"" + npm + "\" install -g " + pkg + " --dangerously-allow-all-scripts --no-audit --no-fund";
            // cmd /c 包装确保 .cmd 可执行；stdout/stderr 逐行追加到诊断框（实时进度）
            // 整体超时 30 分钟：网络卡死时自动终止安装进程并复位界面，避免永久"安装中"
            // 恢复安装前停止的实例（无论安装成败都调用，保证服务不被长时间中断）
            Action restoreInstances = delegate
            {
                foreach (InstanceRuntime rt in toRestart)
                {
                    if (rt == null) continue;
                    if (!runtimes.Contains(rt)) continue; // 安装期间该实例可能已被删除，不再拉起
                    rt.Busy = false;
                    rt.Cfg.ManualStopped = false;
                    StartAsync(rt);
                }
            };
            DshService.RunStream("cmd.exe", installCmd,
                delegate(string line)
                {
                    string ln = line.Trim();
                    if (ln.Length == 0) return;
                    SafeInvoke(delegate { AppendDiag("  " + ln, Theme.Current.LogText); });
                },
                delegate(string line)
                {
                    string ln = line.Trim();
                    if (ln.Length == 0) return;
                    SafeInvoke(delegate { AppendDiag("  " + ln, Theme.Current.LogWarn); });
                },
                delegate(bool timedOut)
                {
                    SafeInvoke(delegate
                    {
                        try { ticker.Stop(); ticker.Dispose(); } catch { }
                        btn.Enabled = true;
                        btn.Label = doneLabel;
                        btn.Invalidate();
                        installingDsh = false;
                        if (timedOut)
                        {
                            AppendDiag("安装超时（30 分钟），已终止安装进程。请检查网络后重试。", Theme.Current.LogErr);
                            MsgBox.Show(this, "安装超时（30 分钟），已终止安装进程。\n请检查网络后重试。", "安装失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            restoreInstances(); // 安装未完成，dsh 未被改动，按原版本恢复服务
                            RefreshAbout();
                            return;
                        }
                        // 全局安装后：通过 npm root -g 定位全局 node_modules，把 dsh 路径指向全局安装并持久化
                        // （Resolve 的持久化路径优先，若不清掉/更新旧路径会继续用旧版本）
                        string globalRoot = "";
                        try { globalRoot = DshService.RunCapture(npm, "root -g").Trim(); } catch { }
                        if (globalRoot.Length > 0)
                        {
                            string bin = Path.Combine(globalRoot, "@deepseek-ai", "dsh", "lib", "bin.js");
                            if (File.Exists(bin))
                            {
                                Settings.Data.AutoDshPath = bin;
                                Settings.Data.AutoNodePath = DshService.NodeExe;
                                Settings.Save();
                            }
                        }
                        DshService.Resolve(); // 重新解析并刷新版本
                        RunDiag();
                        // 校验安装结果：只有安装后的 dsh 版本与目标一致才算成功。
                        // （npm 失败时旧 dsh 仍被 Resolve 解析出，若不校验版本会误报"安装完成"，
                        //   实测旧版 0.1.1-rc.2 升级：--prefer-offline 秒失败却提示"安装完成 0.1.0-rc.7"）
                        bool ok = DshService.BinJs.Length > 0;
                        if (ok && targetVersion.Length > 0)
                            ok = UpdateService.CompareVersions(DshService.DshVersion, targetVersion) == 0;
                        if (ok)
                        {
                            AppendDiag("安装完成：" + DshService.BinJs + "（版本 " + DshService.DshVersion + "）", Theme.Current.LogText);
                            MsgBox.Show(this, "dsh 安装成功：" + DshService.BinJs + "\n版本：" + DshService.DshVersion, "安装完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        else
                        {
                            AppendDiag("升级未成功：dsh 当前仍为 " + DshService.DshVersion + "，目标 " + targetVersion + "。请查看上方 npm 日志（常见原因：网络问题或 npm 缓存过期）。", Theme.Current.LogErr);
                            MsgBox.Show(this, "升级未成功：dsh 当前仍为 " + DshService.DshVersion + "，目标 " + targetVersion + "。\n请查看诊断日志中的 npm 报错，可稍后重试。", "升级失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                        restoreInstances(); // 无论成败都恢复服务（失败则按旧版本继续运行，服务不中断）
                        RefreshAbout();     // 完成后立即刷新 About 页版本显示
                    });
                },
                1800000); // 30 分钟整体超时
        }

        // 手动路径变更后重新解析：Resolve 内含 node --version 等进程调用（各最长 8s），必须放后台线程；
        // 完成后统一刷新诊断页 / 概览环境卡 / 关于页版本。解析期间只保留最后一次请求（pending），避免连点丢更新。
        void ReresolveAndRefresh()
        {
            if (resolvingPaths) { pendingPathResolve = true; return; }
            resolvingPaths = true;
            if (activeTab == "diag" && diagBox != null) AppendDiag("正在重新检测 node / dsh …", Theme.Current.TextMuted);
            Task.Run(delegate
            {
                DshService.Resolve();
                SafeInvoke(delegate
                {
                    resolvingPaths = false;
                    resolveKicked = true; // 概览环境卡的懒加载解析无需再跑
                    if (activeTab == "diag") RunDiag();
                    RefreshOverview();
                    RefreshAbout();
                    UpdatePathButtons();
                    if (pendingPathResolve)
                    {
                        pendingPathResolve = false;
                        ReresolveAndRefresh();
                    }
                });
            });
        }

        void UpdatePathButtons()
        {
            if (btnNodeAuto != null) { btnNodeAuto.Enabled = Settings.Data.NodePath.Length > 0; btnNodeAuto.Invalidate(); }
            if (btnDshAuto != null) { btnDshAuto.Enabled = Settings.Data.DshPath.Length > 0; btnDshAuto.Invalidate(); }
        }

        void RunDiag()
        {
            if (diagBox == null) return;
            // 诊断框此刻一定已创建句柄（切到本页时）：补一次深色滚动条设置
            if (diagBox.IsHandleCreated)
            {
                Native.AllowDarkModeForWindow(diagBox.Handle, Theme.Current.IsDark);
                Native.ApplyDarkScrollbars(diagBox.Handle, Theme.Current.IsDark);
            }
            diagBox.Clear();
            // 标准查找失败时，尝试从运行中的实例反向发现（适配源码仓库等安装方式）
            if (DshService.NodeExe.Length == 0 || DshService.BinJs.Length == 0)
            {
                if (selected != null) DshService.DiscoverFromRunning(selected);
            }
            bool ok = DshService.NodeExe.Length > 0 && DshService.BinJs.Length > 0;
            string dshHome = Environment.GetEnvironmentVariable("DSH_HOME");
            if (string.IsNullOrEmpty(dshHome)) dshHome = "(未设置，默认 ~/.dsh)";
            AppendDiag("环境自检", Theme.Current.Accent);
            AppendDiag("  node  : " + (DshService.NodeExe.Length > 0 ? DshService.NodeExe + "  (" + DshService.NodeVersion + ")" : "未找到 ✗"), ok ? Theme.Current.LogText : Theme.Current.LogErr);
            AppendDiag("  dsh   : " + (DshService.BinJs.Length > 0 ? DshService.BinJs + "  (" + DshService.DshVersion + ")" : "未找到 ✗"), ok ? Theme.Current.LogText : Theme.Current.LogErr);
            if (DshService.ResolveWarn.Length > 0)
            {
                foreach (string w in DshService.ResolveWarn.Split('\n'))
                    if (w.Trim().Length > 0) AppendDiag("  " + w.Trim(), Theme.Current.LogWarn);
            }
            AppendDiag("  DSH_HOME: " + dshHome, Theme.Current.LogText);
            AppendDiag("  应用目录: " + Settings.AppDir, Theme.Current.LogText);
            AppendDiag("  日志目录: " + Settings.LogsDir, Theme.Current.LogText);
            AppendDiag("", Theme.Current.LogText);
            if (!ok)
            {
                AppendDiag("提示：可在下方手动指定 node.exe / dsh 入口路径，或点击「一键安装 dsh」（需联网）。", Theme.Current.LogErr);
            }
            if (selected != null)
            {
                AppendDiag("启动命令", Theme.Current.Accent);
                AppendDiag("  dsh web --host " + selected.Cfg.Host + " --port " + selected.Cfg.Port, Theme.Current.LogText);
                // 局域网访问：dsh 0.2.x 的策略是"只允许绑具体网卡 IP"（0.0.0.0 会被拒绝）
                AppendDiag("局域网访问", Theme.Current.Accent);
                if (!Lan.IsLoopback(selected.Cfg.Host))
                {
                    AppendDiag("  已开启：绑定 " + selected.Cfg.Host + ":" + selected.Cfg.Port, Theme.Current.LogText);
                    AppendDiag("  局域网内设备访问：http://" + selected.Cfg.Host + ":" + selected.Cfg.Port + "/?token=<启动日志里的令牌>", Theme.Current.LogText);
                }
                else
                {
                    AppendDiag("  当前仅本机可访问（绑定 " + selected.Cfg.Host + "）", Theme.Current.LogText);
                    AppendDiag("  开启方式：概览页「局域网访问」卡 → 选一个网卡地址 → 开启并重启（等价于 --host <网卡IP>）", Theme.Current.LogText);
                }
                List<LanCandidate> lan = Lan.Candidates();
                if (lan.Count == 0)
                {
                    AppendDiag("  本机可用网卡地址：未检测到（只有回环/虚拟网卡）", Theme.Current.LogWarn);
                }
                else
                {
                    string ips = "";
                    foreach (LanCandidate c in lan)
                    {
                        if (ips.Length > 0) ips += "、";
                        ips += c.Ip + (c.Virtual ? "（虚拟网卡）" : "");
                    }
                    AppendDiag("  本机可用网卡地址：" + ips, Theme.Current.LogText);
                }
                AppendDiag("  注意：dsh 不接受 --host 0.0.0.0（通配地址，会被拒绝）；服务是明文 HTTP 且令牌在 URL 里，请仅在可信网络开启。", Theme.Current.LogText);
            }
            AppendDiag("", Theme.Current.LogText);
            AppendDiag("本机 DSH 服务", Theme.Current.Accent);
            if (svcScanning && svcList == null)
            {
                AppendDiag("  正在扫描…", Theme.Current.LogText);
            }
            else if (svcList == null || svcList.Count == 0)
            {
                AppendDiag("  未检测到正在运行的 DSH 服务。", Theme.Current.LogText);
            }
            else
            {
                foreach (DshService.LocalDshService s in svcList)
                {
                    InstanceRuntime owner = HostingInstance(s.Port);
                    string line = "  端口 " + s.Port + " · PID " + s.Pid + " · " + s.MemMb + " MB";
                    if (s.StartedAt != DateTime.MinValue) line += " · 启动 " + s.StartedAt.ToString("MM-dd HH:mm:ss");
                    line += owner != null ? " · 已纳管（" + owner.Cfg.Name + "）" : " · 未纳管";
                    AppendDiag(line, owner != null ? Theme.Current.LogText : Theme.Current.LogWarn);
                }
                AppendDiag("  判据：node 进程 + 命令行是 dsh 的 bin.js 入口 + 正在监听端口（dsh 的内部子进程不计）。", Theme.Current.TextMuted);
            }
            RefreshServiceActions();
        }

        // 本机 DSH 服务扫描结果（UI 线程读写）
        List<DshService.LocalDshService> svcList;
        bool svcScanning;

        // 该端口是否已被某个实例纳管（同端口即同一服务）
        InstanceRuntime HostingInstance(int port)
        {
            foreach (InstanceRuntime rt in runtimes) if (rt.Cfg.Port == port) return rt;
            return null;
        }

        // 后台扫描（WMI + TCP 表，不阻塞 UI）；扫描完成后刷新概览汇总与诊断页
        void ScanServices()
        {
            if (svcScanning) return;
            svcScanning = true;
            Task.Run(delegate
            {
                List<DshService.LocalDshService> found = DshService.ScanLocalServices();
                SafeInvoke(delegate
                {
                    svcScanning = false;
                    svcList = found;
                    RefreshServiceSummary();
                    if (activeTab == "diag") RunDiag();
                });
            });
        }

        int UnmanagedCount()
        {
            if (svcList == null) return 0;
            int n = 0;
            foreach (DshService.LocalDshService s in svcList) if (HostingInstance(s.Port) == null) n++;
            return n;
        }

        // 概览页一行汇总：本机有几个 DSH 服务、有几个没纳管（未纳管时点一下跳到诊断页）
        void RefreshServiceSummary()
        {
            if (lblSvcSummary == null) return;
            if (svcList == null)
            {
                lblSvcSummary.Caption = svcScanning ? "正在扫描本机 DSH 服务…" : "";
                lblSvcSummary.CustomColor = Theme.Current.TextMuted;
            }
            else if (svcList.Count == 0)
            {
                lblSvcSummary.Caption = "本机未检测到运行中的 DSH 服务";
                lblSvcSummary.CustomColor = Theme.Current.TextMuted;
            }
            else
            {
                int un = UnmanagedCount();
                if (un == 0)
                {
                    lblSvcSummary.Caption = "本机 DSH 服务 " + svcList.Count + " 个 · 全部已纳管";
                    lblSvcSummary.CustomColor = Theme.Current.TextMuted;
                }
                else
                {
                    string ports = "";
                    foreach (DshService.LocalDshService s in svcList)
                    {
                        if (HostingInstance(s.Port) != null) continue;
                        if (ports.Length > 0) ports += "、";
                        ports += s.Port;
                    }
                    lblSvcSummary.Caption = "⚠ 本机 DSH 服务 " + svcList.Count + " 个 · " + un + " 个未纳管（端口 " + ports + "）· 点此处到「诊断」页处理";
                    lblSvcSummary.CustomColor = Theme.Current.Warn;
                }
            }
            lblSvcSummary.Visible = lblSvcSummary.Caption.Length > 0;
            lblSvcSummary.Invalidate();
        }

        // 诊断页动作条：为每个"未纳管"的服务生成 [纳入管理] [停止] 两个按钮
        void RefreshServiceActions()
        {
            if (servicesBar == null) return;
            List<Control> kill = new List<Control>();
            foreach (Control c in servicesBar.Controls) if (c is PillButton) kill.Add(c);
            foreach (Control c in kill) { servicesBar.Controls.Remove(c); c.Dispose(); }

            if (lblSvcBar != null)
            {
                int un = UnmanagedCount();
                lblSvcBar.Caption = svcList == null ? "本机 DSH 服务：扫描中…"
                    : (un == 0 ? "本机 DSH 服务均已纳管" : "未纳管 " + un + " 个 →");
                lblSvcBar.CustomColor = un > 0 ? Theme.Current.Warn : Theme.Current.TextMuted;
                lblSvcBar.Invalidate();
            }
            if (svcList == null || servicesBar == null) return;

            int x = (int)Ui.P(190);
            int maxX = servicesBar.Width - (int)Ui.P(20);
            int shown = 0, total = 0;
            foreach (DshService.LocalDshService s in svcList)
            {
                if (HostingInstance(s.Port) != null) continue;
                total++;
                if (total > 4) continue; // 极端情况下（一堆未纳管服务）不铺满整行
                int w1 = (int)Ui.P(104), w2 = (int)Ui.P(84);
                if (x + w1 + w2 + (int)Ui.P(8) > maxX) break;
                DshService.LocalDshService cap = s;
                PillButton adopt = new PillButton();
                adopt.Kind = PillButton.Variant.Primary;
                adopt.Label = "纳入管理 " + s.Port;
                adopt.Location = new Point(x, (int)Ui.P(7));
                adopt.Size = new Size(w1, (int)Ui.P(32));
                adopt.Click += delegate { AdoptService(cap); };
                servicesBar.Controls.Add(adopt);
                x += w1 + (int)Ui.P(8);

                PillButton stop = new PillButton();
                stop.Kind = PillButton.Variant.Ghost;
                stop.Label = "停止 " + s.Port;
                stop.Location = new Point(x, (int)Ui.P(7));
                stop.Size = new Size(w2, (int)Ui.P(32));
                stop.Click += delegate { StopUnmanagedService(cap); };
                servicesBar.Controls.Add(stop);
                x += w2 + (int)Ui.P(14);
                shown++;
            }
            if (total > shown && shown > 0)
            {
                SectionLabel more = new SectionLabel();
                more.Caption = "（还有 " + (total - shown) + " 个未纳管服务，见上方列表）";
                more.FontSize = 8f;
                more.Location = new Point(x, (int)Ui.P(13));
                more.Size = new Size((int)Ui.P(240), (int)Ui.P(18));
                servicesBar.Controls.Add(more);
            }
            // 汇总标签置底：即便文案变长也不允许它盖住按钮（见上面 lblSvcBar 的说明）
            if (lblSvcBar != null) lblSvcBar.SendToBack();
        }

        // 把扫描到的服务纳入管理：按该端口建一个实例，之后就能正常启停/看日志
        void AdoptService(DshService.LocalDshService s)
        {
            if (HostingInstance(s.Port) != null)
            {
                MsgBox.Show(this, "端口 " + s.Port + " 已经由实例「" + HostingInstance(s.Port).Cfg.Name + "」管理。", "纳入管理", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            InstanceConfig cfg = new InstanceConfig();
            cfg.Name = UniqueInstanceName("DSH-" + s.Port, null);
            cfg.Host = "127.0.0.1";
            cfg.Port = s.Port;
            cfg.AutoOpenBrowser = false;
            cfg.Watchdog = false;
            cfg.ManualStopped = false;
            InstanceRuntime rt = new InstanceRuntime();
            rt.Cfg = cfg;
            runtimes.Add(rt);
            Settings.Data.Instances.Add(cfg);
            Settings.Save();
            SelectInstance(rt);
            RebuildSidebarControl();
            PollStates(); // 立即探测，状态/ PID 秒出
            ScanServices(); // 重新扫描：该服务变为"已纳管"
            try { tray.ShowBalloonTip(4000, "已纳入管理", "实例「" + cfg.Name + "」（127.0.0.1:" + s.Port + "）已加入实例列表。", ToolTipIcon.Info); } catch { }
        }

        // 停止一个未被纳管的 DSH 服务（直接结束进程树）
        void StopUnmanagedService(DshService.LocalDshService s)
        {
            string msg = "停止本机 DSH 服务？\n\n"
                + "  端口 " + s.Port + " · PID " + s.Pid + "\n"
                + "  启动于 " + (s.StartedAt != DateTime.MinValue ? s.StartedAt.ToString("MM-dd HH:mm:ss") : "未知") + "\n\n"
                + "该进程不在实例列表里（未纳管），将直接结束它的进程树（含子进程）。";
            if (MsgBox.Show(this, msg, "停止服务", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            int pid = s.Pid;
            Task.Run(delegate
            {
                DshService.KillProcessTree(pid);
                Thread.Sleep(600);
                SafeInvoke(delegate { ScanServices(); RefreshOverview(); });
            });
        }

        void AppendDiag(string line, Color c)
        {
            if (diagBox == null) return;
            diagBox.SelectionStart = diagBox.TextLength;
            diagBox.SelectionColor = c;
            diagBox.AppendText(line + "\n");
            diagBox.SelectionStart = diagBox.TextLength;
            diagBox.ScrollToCaret();
        }

        // ── 状态轮询 ──
        void PollStates()
        {
            foreach (InstanceRuntime rt in runtimes)
            {
                if (rt.Busy) continue;
                // 上一轮探测还没回来：本轮跳过，避免探测叠加与结果乱序。
                // 但探测本身可能卡住（WMI 拿命令行、主机名配置下的慢解析），若超过 30s 仍未回来，
                // 视为该次探测已失效并重新发起，避免该实例的状态永久冻结在旧值上。
                if (rt.Detecting)
                {
                    if (Environment.TickCount - rt.DetectStart < 30000) continue;
                    rt.InvalidateProbes(); // 作废卡住的那次探测，其迟到结果不再回写
                    rt.Detecting = false;
                }
                rt.Detecting = true;        // 以下 Detecting/DetectSeq/DetectApplied/DetectStart 只在 UI 线程读写
                rt.DetectStart = Environment.TickCount;
                long seq = ++rt.DetectSeq;
                InstanceRuntime cap = rt;
                try
                {
                    Task.Run(delegate
                    {
                        SvcState st = SvcState.Error;
                        long mem = 0;
                        DateTime started = DateTime.MinValue;
                        try
                        {
                            st = DshService.Detect(cap);
                            if (st == SvcState.Running && cap.Pid != 0)
                            {
                                // 运行中：反向发现 node/dsh 并持久化（停止后重启仍可用，适配源码/自建安装）
                                if (!cap.DiscTried)
                                {
                                    DshService.DiscoverFromRunning(cap);
                                }
                                try
                                {
                                    using (Process p = Process.GetProcessById(cap.Pid))
                                    {
                                        mem = p.WorkingSet64 / (1024 * 1024);
                                        started = p.StartTime;
                                    }
                                }
                                catch { }
                            }
                        }
                        catch { }
                        SafeInvoke(delegate
                        {
                            cap.Detecting = false;
                            // 只回写比"已回写序号"更新的结果：更旧的（探测慢/已被启停操作作废）直接丢弃。
                            // 注意不能与"最新发出的序号"比较——若单次探测慢于轮询间隔，那样会永远丢弃，
                            // 状态就永远停在"检测中…"。
                            if (seq <= cap.DetectApplied) return;
                            cap.DetectApplied = seq;
                            cap.State = st;
                            if (st == SvcState.Running)
                            {
                                cap.MemMb = mem;
                                if (started != DateTime.MinValue) cap.StartedAt = started;
                            }
                            if (st == SvcState.Stopped) cap.MemMb = 0;
                            UpdateSelectedUi();
                        });
                    });
                }
                catch { rt.Detecting = false; }
            }
        }

        void SafeInvoke(Action a)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch (Exception ex)
            {
                // 不能吞掉异常后完全无痕：记录到日志，便于定位 UI 线程内的隐性 bug
                try { Settings.Log("SafeInvoke: " + ex); } catch { }
            }
        }

        // ── 局域网访问 ──
        // 打开配置对话框 → 按选择改绑定地址 → 重启服务生效
        void ShowLanAccess()
        {
            if (selected == null) return;
            InstanceRuntime rt = selected;
            bool running = rt.State == SvcState.Running || rt.Proc != null;
            using (LanAccessDialog d = new LanAccessDialog(rt.Cfg, running, rt.AuthUrl))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (d.Chosen == LanAccessDialog.Action.Enable && d.ChosenIp.Length > 0)
                {
                    ApplyBindHost(rt, d.ChosenIp, "已开启局域网访问：" + d.ChosenIp + ":" + rt.Cfg.Port);
                }
                else if (d.Chosen == LanAccessDialog.Action.Disable)
                {
                    ApplyBindHost(rt, "127.0.0.1", "已关闭局域网访问（改回 127.0.0.1）");
                }
            }
        }

        // 改绑定地址：dsh 的 --host 只在启动时生效，所以服务在跑就必须重启
        void ApplyBindHost(InstanceRuntime rt, string host, string msg)
        {
            if (rt.Cfg.Host == host)
            {
                RefreshOverview();
                return;
            }
            rt.Cfg.Host = host;
            Settings.Save();
            rt.AuthUrl = ""; // 换地址后令牌链接会变，等重启后重新捕获
            RefreshOverview();
            bool running = rt.State == SvcState.Running || rt.Proc != null || rt.State == SvcState.Starting;
            if (running) RestartAsync(rt);
            else PollStates();
            try { tray.ShowBalloonTip(4000, "局域网访问", msg, ToolTipIcon.Info); } catch { }
        }

        void UpdateSelectedUi()
        {
            if (selected == null) return;
            RefreshSidebar();
            RefreshOverview();
        }

        void RefreshOverview()
        {
            if (selected == null) return;
            Theme T = Theme.Current;
            SvcState st = selected.State;

            string stText = "检测中…"; // Unknown=启动后尚未完成首次探测
            switch (st)
            {
                case SvcState.Running: stText = "运行中"; break;
                case SvcState.Stopped: stText = "已停止"; break;
                case SvcState.Starting: stText = "启动中"; break;
                case SvcState.Occupied: stText = "端口被占用"; break;
                case SvcState.Error: stText = "错误"; break;
            }
            if (headPill != null)
            {
                headPill.State = st;
                headPill.Label = stText + (st == SvcState.Running && selected.Pid != 0 ? " · PID " + selected.Pid : "");
                headPill.FitWidth();
                headPill.Invalidate();
                LayoutSvcSummary();
            }

            if (stState != null)
            {
                stState.Value = stText;
                stState.Sub = selected.Busy ? "操作进行中…" : "每 2 秒自动探测";
                stState.ValueColor = st == SvcState.Running ? T.Ok : (st == SvcState.Occupied || st == SvcState.Error ? T.Err : (st == SvcState.Starting ? T.Warn : Color.Empty));
                stState.Invalidate();
            }
            if (stPort != null)
            {
                stPort.Value = selected.Cfg.Host + ":" + selected.Cfg.Port;
                stPort.Sub = "DSH Web 服务";
                stPort.Invalidate();
            }
            if (stProc != null)
            {
                if (st == SvcState.Running && selected.Pid != 0)
                {
                    stProc.Value = "PID " + selected.Pid;
                    stProc.Sub = "内存 " + selected.MemMb + " MB · " + (selected.StartedAt != DateTime.MinValue ? selected.StartedAt.ToString("HH:mm:ss") : "");
                }
                else if (st == SvcState.Occupied && selected.Pid != 0)
                {
                    stProc.Value = "PID " + selected.Pid;
                    stProc.Sub = "由其他进程监听";
                }
                else
                {
                    stProc.Value = "—";
                    stProc.Sub = "无运行进程";
                }
                stProc.Invalidate();
            }
            if (stLan != null)
            {
                // 如实反映"实例绑定在哪"：dsh 0.2.x 只接受具体网卡 IP（拒绝 0.0.0.0），
                // 所以局域网能不能用，取决于绑定地址本身，而不是"猜一个 IP 显示出来"。
                string host = selected.Cfg.Host;
                int port = selected.Cfg.Port;
                if (host == "0.0.0.0" || host == "::" || host == "*")
                {
                    stLan.Value = "绑定地址无效";
                    stLan.Sub = "dsh 拒绝 0.0.0.0（通配地址）· 点此改绑某个具体网卡 IP";
                    stLan.ValueColor = Theme.Current.Err;
                }
                else if (!Lan.IsLoopback(host))
                {
                    stLan.Value = "http://" + host + ":" + port;
                    if (!Lan.IsLocalAddress(host))
                    {
                        stLan.Sub = "该地址已不在本机网卡上（换过网络？）· 点此重新设置";
                        stLan.ValueColor = Theme.Current.Warn;
                    }
                    else
                    {
                        stLan.Sub = "局域网内其他设备用此地址访问（需带令牌）· 点此复制带令牌链接 / 关闭";
                        stLan.ValueColor = Theme.Current.Ok;
                    }
                }
                else
                {
                    stLan.Value = "仅本机可访问";
                    LanCandidate best = Lan.Best();
                    stLan.Sub = best != null
                        ? "点此开启局域网访问（推荐 " + best.Ip + " · " + best.Adapter + "）"
                        : "点此设置局域网访问（未检测到可用网卡地址）";
                    stLan.ValueColor = Color.Empty;
                }
                stLan.Invalidate();
            }
            if (stEnv != null)
            {
                // 懒加载：首次展示环境信息时后台解析 node/dsh 版本
                //（Resolve 内含两次最长 8s 的进程调用，不能在 UI 线程同步执行）
                if (DshService.NodeExe.Length == 0 && !resolveKicked)
                {
                    resolveKicked = true;
                    Task.Run(delegate
                    {
                        DshService.Resolve();
                        SafeInvoke(delegate { RefreshOverview(); });
                    });
                }
                string home = Environment.GetEnvironmentVariable("DSH_HOME");
                bool homeExplicit = !string.IsNullOrEmpty(home);
                if (!homeExplicit)
                {
                    home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");
                }
                stEnv.Value = home;
                // 卡片 Sub 区仅 2 行（超出会被裁切）：第 1 行 DSH_HOME 状态，第 2 行 node/dsh 版本
                string env = homeExplicit ? "DSH_HOME 已显式设置" : "DSH_HOME 未显式设置 · 使用默认目录";
                string ver = "node " + (DshService.NodeExe.Length > 0 && DshService.NodeVersion.Length > 0 ? DshService.NodeVersion : "未解析");
                if (DshService.BinJs.Length > 0 && DshService.DshVersion.Length > 0)
                    ver += " · dsh " + DshService.DshVersion;
                stEnv.Sub = env + "\n" + ver;
                stEnv.Invalidate();
            }

            bool busy = selected.Busy;
            btnStart.Enabled = !busy && (st != SvcState.Running && st != SvcState.Starting);
            btnStop.Enabled = !busy && (st == SvcState.Running || st == SvcState.Occupied || st == SvcState.Starting);
            btnRestart.Enabled = !busy && st != SvcState.Starting;
            btnBrowser.Enabled = true;

            // 概览页左上角的实例名是在页面的 Paint 里画的（不是控件），上面这些 Invalidate 只重绘卡片，
            // 页面本身不会重绘 —— 切实例后标题会一直停在上一个实例的名字上。这里显式让页面重绘。
            // （DoubleBuffered，代价就是一次全页重绘，很便宜）
            Control ov;
            if (tabPages != null && tabPages.TryGetValue("overview", out ov) && ov != null) ov.Invalidate();
        }

        void RefreshHeadPill()
        {
            if (headPill == null || selected == null) return;
            headPill.State = selected.State;
            string stText = "检测中…"; // Unknown=启动后尚未完成首次探测
            switch (selected.State)
            {
                case SvcState.Running: stText = "运行中"; break;
                case SvcState.Stopped: stText = "已停止"; break;
                case SvcState.Starting: stText = "启动中"; break;
                case SvcState.Occupied: stText = "端口被占用"; break;
                case SvcState.Error: stText = "错误"; break;
            }
            headPill.Label = stText;
            headPill.FitWidth();
            headPill.Invalidate();
        }

        void RefreshSettings()
        {
            if (selected == null) return;
            swAutoOpen.Checked = selected.Cfg.AutoOpenBrowser;
            swWatch.Checked = selected.Cfg.Watchdog;
            swAutostart.Checked = Settings.Data.Autostart;
            swCloseExits.Checked = Settings.Data.CloseExits;
            if (lblTheme != null)
            {
                if (Settings.Data.Theme == "dark") lblTheme.Caption = "深色";
                else if (Settings.Data.Theme == "system") lblTheme.Caption = "跟随系统（" + (Theme.SystemDark() ? "深色" : "浅色") + "）";
                else lblTheme.Caption = "浅色";
                lblTheme.Invalidate();
            }
        }

        // ── 日志 ──
        Dictionary<string, long> logPos = new Dictionary<string, long>();
        Dictionary<string, string> logFile = new Dictionary<string, string>();
        Dictionary<string, byte[]> logCarry = new Dictionary<string, byte[]>(); // 跨轮询保留的 UTF-8 不完整尾部字节
        const int LogChunk = 64 * 1024; // 单次最多读取的日志字节数（避免整读超大日志分配大数组）
        bool logEmptyHintShown;         // 日志页是否已显示"暂无日志"占位说明（有日志/切换实例/清空时复位）
        // ANSI 转义：颜色(CSI SGR)、光标移动/清屏(CSI)、OSC、其他 C1/双字节转义全部剔除，避免日志页出现乱码
        static readonly Regex AnsiRe = new Regex(
            "\u001b\\[[0-9;?]*[ -/]*[@-~]|\u001b\\][^\u0007\u001b]*(\u0007|\u001b\\\\)|\u001b[@-Z\\\\_-]");

        // 单个日志文件源：Path=文件路径；IsErr=true 表示 stderr(.err.log)，否则 stdout(.out.log)
        class LogSrc
        {
            public string Path; public bool IsErr;
            public LogSrc(string p, bool e) { Path = p; IsErr = e; }
        }

        // 按时间先后收集所选实例的 stdout(.out.log) + stderr(.err.log) 全部日志文件。
        // 匹配用**端口**而不是实例名（slug）：日志文件名是 <名字slug>-<端口>-<yyyyMMdd>-<HHmmss>.{out,err}.log，
        // 端口是稳定标识，而改名会让 slug 变化——实测实例从"本地实例"改名成"DSH-1"后，
        // logs 里 17 组 -----3080-*.log（含当时正在跑的服务的日志）在日志页全部消失。
        // 管理器已强制 host:port 唯一，按端口归属不会串台。
        LogSrc[] GetLogFiles(int port)
        {
            List<LogSrc> res = new List<LogSrc>();
            try
            {
                if (!Directory.Exists(Settings.LogsDir)) return res.ToArray();
                // 不用 "*-<port>-*.log" 宽松通配（实例名叫 x-3080、端口 6090 时会误匹配），
                // 枚举后按正则锁定文件名结尾
                Regex pat = new Regex("-" + port + "-\\d{8}-\\d{6}\\.(out|err)\\.log$", RegexOptions.IgnoreCase);
                foreach (string f in Directory.GetFiles(Settings.LogsDir, "*.log"))
                {
                    Match m = pat.Match(Path.GetFileName(f));
                    if (!m.Success) continue;
                    res.Add(new LogSrc(f, m.Groups[1].Value.Equals("err", StringComparison.OrdinalIgnoreCase)));
                }
                if (res.Count == 0) // 兼容外部启动器布局（dsh-web-*.log 文件名不含端口，无法归属具体实例）
                {
                    res.AddRange(Directory.GetFiles(Settings.LogsDir, "dsh-web-*.out.log").Select(f => new LogSrc(f, false)));
                    res.AddRange(Directory.GetFiles(Settings.LogsDir, "dsh-web-*.err.log").Select(f => new LogSrc(f, true)));
                }
                res.Sort((a, b) => Directory.GetLastWriteTime(a.Path).CompareTo(Directory.GetLastWriteTime(b.Path)));
            }
            catch { }
            return res.ToArray();
        }

        void RefreshLogs()
        {
            if (selected == null || logView == null || !logView.Visible) return;
            int port = selected.Cfg.Port;
            string slug = selected.Cfg.Slug;
            LogSrc[] files = GetLogFiles(port);
            if (files.Length > 0 && logEmptyHintShown)
            {
                // 之前只有"暂无日志"占位说明，现在有日志了：清掉占位并从头读，避免两者混在一起
                logView.ClearAll();
                logPos.Clear();
                logFile.Clear();
                logCarry.Clear();
                logEmptyHintShown = false;
            }
            if (files.Length == 0)
            {
                // 空状态也要给一句说明，否则用户对着空白面板不知道是没日志还是坏了
                if (!logEmptyHintShown)
                {
                    logEmptyHintShown = true;
                    logView.AppendLine("（暂无日志：该实例还没有运行日志。点「启动」后，服务输出会实时显示在这里）", 0, false);
                }
                return;
            }
            foreach (LogSrc s in files)
            {
                string f = s.Path;
                string key = port + "|" + (s.IsErr ? "e" : "o") + "|" + Path.GetFileName(f);
                long pos = 0;
                logPos.TryGetValue(key, out pos);
                string prev = "";
                logFile.TryGetValue(key, out prev);
                bool firstLoad = (prev != f); // 本次会话首次读到该文件：整读并插分隔线
                if (firstLoad) pos = 0;
                try
                {
                    using (FileStream fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (fs.Length < pos) pos = 0;
                        // 首次读到该文件时直接定位到末尾附近：单次只读 64KB，若从 0 开始续读，
                        // 1MB 的历史日志要 ~20 秒才追上（旧版整读没这问题），用户会觉得日志"不动"
                        bool skipped = false;
                        if (firstLoad && fs.Length - pos > LogChunk)
                        {
                            pos = fs.Length - LogChunk;
                            skipped = true;
                        }
                        fs.Seek(pos, SeekOrigin.Begin);
                        if (skipped)
                        {
                            // 从中间开始会切到半行：跳到下一行边界，避免首行是残缺内容
                            int b;
                            while (pos < fs.Length && (b = fs.ReadByte()) >= 0)
                            {
                                pos++;
                                if (b == '\n') break;
                            }
                            fs.Seek(pos, SeekOrigin.Begin);
                        }
                        // 单次最多读 64KB：超大日志不再一次性整读分配大数组，剩余内容下个周期续读
                        int take = (int)Math.Min(fs.Length - pos, LogChunk);
                        byte[] carry = null;
                        logCarry.TryGetValue(key, out carry);
                        byte[] buf = new byte[(carry != null ? carry.Length : 0) + take];
                        if (carry != null) Buffer.BlockCopy(carry, 0, buf, 0, carry.Length);
                        int got = fs.Read(buf, carry != null ? carry.Length : 0, take);
                        int dataLen = (carry != null ? carry.Length : 0) + got;
                        if (dataLen > 0)
                        {
                            // 保留末尾可能不完整的 UTF-8 多字节序列到下次，避免跨轮询截断产生乱码
                            int tail = IncompleteUtf8Tail(buf, dataLen);
                            byte[] newCarry = tail > 0 ? new byte[tail] : null;
                            if (newCarry != null) Buffer.BlockCopy(buf, dataLen - tail, newCarry, 0, tail);
                            logCarry[key] = newCarry;

                            string text = Encoding.UTF8.GetString(buf, 0, dataLen - tail);
                            if (pos == 0 && text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1); // 去 BOM
                            text = AnsiRe.Replace(text, "");
                            string[] lines = text.Split('\n');
                            if (firstLoad && lines.Length > 0) // 每次运行一条分隔线，便于区分多次运行
                                logView.AppendLine("──── " + Directory.GetLastWriteTime(f).ToString("yyyy-MM-dd HH:mm:ss")
                                    + (s.IsErr ? " · stderr ────" : " ────"), 0, false);
                            if (firstLoad && skipped)
                                logView.AppendLine("──── 已跳过更早内容，从最近 " + (LogChunk / 1024) + "KB 处开始显示 ────", 0, false);
                            foreach (string ln in lines)
                            {
                                if (ln.Length == 0) continue;
                                string low = ln.ToLowerInvariant();
                                int level = 0;
                                if (low.Contains("error") || low.Contains("fail") || low.Contains("exception")) level = 2;
                                else if (low.Contains("warn")) level = 1;
                                logView.AppendLine(ln.TrimEnd('\r'), level, s.IsErr);
                            }
                        }
                        logPos[key] = pos + got;
                        logFile[key] = f;
                    }
                }
                catch { }
            }
        }

        // 计算字节块末尾不完整 UTF-8 多字节序列的字节数（0=末尾是完整字符/ASCII）
        static int IncompleteUtf8Tail(byte[] b, int len)
        {
            int i = len;
            int cont = 0;
            while (i > 0 && (b[i - 1] & 0xC0) == 0x80) { cont++; i--; }
            // 整块都是 continuation 字节 = 数据异常（日志里混入二进制）。最多只保留 3 个：
            // 合法 UTF-8 序列的后续字节最多 3 个，返回 cont 会让 carry 每轮最多涨 64KB 且永远吐不出内容。
            if (i == 0) return Math.Min(cont, 3);
            int lead = b[i - 1];
            int need;
            if ((lead & 0xE0) == 0xC0) need = 2;
            else if ((lead & 0xF0) == 0xE0) need = 3;
            else if ((lead & 0xF8) == 0xF0) need = 4;
            else return 0; // ASCII 或非法前导字节
            int have = 1 + cont;
            return have < need ? have : 0;
        }

        // ── 看门狗 ──
        // 只做"崩溃恢复"：仅当服务最近成功运行过又意外退出时才自动重启。
        // 从未成功启动（如环境缺失、手动启动失败）时绝不自动重试，避免弹窗轰炸。
        void Watchdog()
        {
            foreach (InstanceRuntime rt in runtimes)
            {
                if (!rt.Cfg.Watchdog) continue;
                if (rt.Cfg.ManualStopped) continue;
                if (rt.Busy) continue;
                if (rt.State != SvcState.Stopped) continue;
                if (rt.FailCount >= 3) continue; // 连续失败多次，停止自动重试
                if (rt.LastOkStart == default(DateTime)) continue; // 从未成功启动过
                if ((DateTime.Now - rt.LastOkStart).TotalMinutes > 10) continue; // 停止已久，视为手动停止
                StartAsync(rt, true); // 静默重启：失败不弹窗
            }
        }

        // ── 启停 ──
        void StartAsync(InstanceRuntime rt) { StartAsync(rt, false); }

        void StartAsync(InstanceRuntime rt, bool silent)
        {
            if (rt.Busy) return;
            rt.Busy = true;
            rt.InvalidateProbes(); // 作废在途探测：避免旧结果在启动过程中把状态改回"已停止/运行中"
            rt.Cfg.ManualStopped = false;
            UpdateSelectedUi();
            Task.Run(delegate
            {
                bool ok = DshService.Start(rt, delegate(string s) { });
                DateTime deadline = DateTime.Now.AddSeconds(90);
                SvcState st = SvcState.Starting;
                if (ok)
                {
                    while (DateTime.Now < deadline)
                    {
                        Thread.Sleep(800);
                        st = DshService.Detect(rt);
                        if (st == SvcState.Running) break;
                        // 快速跳出：端口被占用/探测出错，或进程已退出（新快速路径下 Stopped 即"子进程已消失"），
                        // 不再空转满 90s 才告诉用户失败
                        if (st == SvcState.Occupied || st == SvcState.Error || st == SvcState.Stopped) break;
                    }
                }
                else st = SvcState.Error;

                SvcState final = st;
                bool okStart = ok;
                if (final == SvcState.Running)
                {
                    // 稍候捕获 dsh 0.1.2-rc+ 打印的带令牌 URL（启动初期可能尚未打印），供打开浏览器使用
                    for (int i = 0; i < 12 && rt.AuthUrl.Length == 0; i++)
                    {
                        Thread.Sleep(200);
                        DshService.EnsureAuthUrl(rt);
                    }
                }
                SafeInvoke(delegate
                {
                    rt.Busy = false;
                    rt.State = final;
                    if (final == SvcState.Running)
                    {
                        rt.LastOkStart = DateTime.Now; // 记录成功启动时间（看门狗依据）
                        rt.FailCount = 0;
                    }
                    UpdateSelectedUi();
                    if (!okStart)
                    {
                        rt.FailCount++;
                        if (!silent)
                        {
                            // 手动启动失败：抑制看门狗自动重试，直到用户再次手动操作
                            rt.Cfg.ManualStopped = true;
                            MsgBox.Show(this, "启动失败：" + rt.LastError +
                                "\n\n可到「诊断」页查看 node/dsh 状态，或点击「一键安装 dsh」。",
                                "DeepSeek Harness", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                        // 静默失败（看门狗触发）：只计数，不打扰
                    }
                    else if (final == SvcState.Running)
                    {
                        // 启动成功：明确告知访问地址（优先带令牌 URL，dsh 0.1.2-rc+ 必须用它才能访问）
                        string open = rt.AuthUrl.Length > 0 ? rt.AuthUrl : rt.Cfg.Url;
                        if (rt.Cfg.AutoOpenBrowser)
                        {
                            try { Process.Start(open); } catch { }
                            if (!silent)
                            {
                                try { tray.ShowBalloonTip(4000, "DeepSeek Harness", "服务已启动：" + open + "\n已在浏览器中打开。", ToolTipIcon.Info); } catch { }
                            }
                        }
                        else if (!silent)
                        {
                            try { tray.ShowBalloonTip(4000, "DeepSeek Harness", "服务已启动：" + open + "\n在「概览」页点击「打开浏览器」即可使用。", ToolTipIcon.Info); } catch { }
                        }
                    }
                    else if (final == SvcState.Occupied)
                        MsgBox.Show(this, "端口 " + rt.Cfg.Port + " 已被其他进程占用。", "DeepSeek Harness", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    else if (final == SvcState.Stopped || final == SvcState.Starting)
                    {
                        // 启动超时 / 进程启动后即退出：如实反馈，避免状态悬在"启动中"无人知晓
                        rt.FailCount++;
                        if (!silent)
                        {
                            rt.Cfg.ManualStopped = true;
                            MsgBox.Show(this, "服务未能启动（当前状态：" + (final == SvcState.Starting ? "仍在启动中，已超过 90 秒" : "进程已退出") + "）。\n请查看「日志」页了解详情。",
                                "DeepSeek Harness", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        }
                    }
                });
            });
        }

        void StopAsync(InstanceRuntime rt)
        {
            if (rt.Busy) return;
            rt.Busy = true;
            rt.InvalidateProbes(); // 作废在途探测：避免旧结果在停止过程中把状态改回"运行中"
            rt.Cfg.ManualStopped = true; // 用户主动停止：立刻在 UI 线程置位，确保后置的停服逻辑异常也不会被看门狗拉起
            UpdateSelectedUi();
            Task.Run(delegate
            {
                DshService.Stop(rt, true);
                Thread.Sleep(600);
                SvcState st = DshService.Detect(rt);
                SafeInvoke(delegate
                {
                    rt.Busy = false;
                    rt.State = st;
                    UpdateSelectedUi();
                });
            });
        }

        void RestartAsync(InstanceRuntime rt)
        {
            if (rt.Busy) return;
            rt.Busy = true;
            rt.InvalidateProbes(); // 作废在途探测：避免旧结果在重启过程中回写陈旧状态
            UpdateSelectedUi();
            Task.Run(delegate
            {
                DshService.Stop(rt, false);
                Thread.Sleep(600);
                bool ok = DshService.Start(rt, delegate(string s) { });
                DateTime deadline = DateTime.Now.AddSeconds(90);
                SvcState st = SvcState.Starting;
                if (ok)
                {
                    while (DateTime.Now < deadline)
                    {
                        Thread.Sleep(800);
                        st = DshService.Detect(rt);
                        if (st == SvcState.Running) break;
                        // 快速跳出（含进程已退出=Stopped），避免失败时空转满 90s
                        if (st == SvcState.Occupied || st == SvcState.Error || st == SvcState.Stopped) break;
                    }
                }
                else st = SvcState.Error;
                SvcState final = st;
                SafeInvoke(delegate
                {
                    rt.Busy = false;
                    rt.State = final;
                    if (final != SvcState.Running)
                    {
                        rt.FailCount++;
                        rt.Cfg.ManualStopped = true; // 失败后抑制看门狗自动重试
                        string why = final == SvcState.Stopped ? "进程已退出" : (final == SvcState.Starting ? "仍在启动中，已超过 90 秒" : final.ToString());
                        MsgBox.Show(this, "重启失败：服务未能启动（当前状态：" + why + "）。\n请查看「日志」页了解详情。",
                            "DeepSeek Harness", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    UpdateSelectedUi();
                });
            });
        }

        // ── 窗口绘制 ──
        protected override void OnPaint(PaintEventArgs e)
        {
            // 用实色主题底色铺满整个窗口（OnPaint 中绘制，最可靠）：
            // 保证浅色/深色主题明确可见，不受亚克力在部分系统上渲染异常的影响。
            using (SolidBrush b = new SolidBrush(Theme.Current.Page))
                e.Graphics.FillRectangle(b, ClientRectangle);
            base.OnPaint(e);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Invalidate(true);
        }
    }

    // ───────────────────────────────────────────────────────────── 应用上下文（托盘生命周期）
    class AppContext : ApplicationContext
    {
        MainForm form;

        public AppContext(bool minimized)
        {
            form = new MainForm(minimized);
            form.FormClosed += delegate { Program.ReleaseSingleMutex(); ExitThread(); };
        }
    }
}
