using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using WinTimer = System.Windows.Forms.Timer;

// PhoneCam 2 — приложение с интерфейсом: регистрация камеры «Phone Cam»
// и сервер трансляции видео с телефона на ПК.
//
// Возможности:
//   * окно с адресом для телефона и состоянием сервера/камеры/телефона;
//   * значок в трее: закрытие окна = сворачивание в трей (настраивается);
//   * автозапуск вместе с Windows (настраивается);
//   * запуск/остановка сервера кнопкой; журнал сервера — server.log.
//
// Режимы: PhoneCam.exe | PhoneCam.exe /autostart | PhoneCam.exe /uninstall
// Защита: один экземпляр за раз (mutex), сервер не остаётся сиротой (Job Object).

class PhoneCamLauncher
{
    internal const string Clsid = "{A3FCE0F5-3493-419F-958A-ABA1250EC20B}";
    // категория DirectShow «Video Input Devices» — отсюда приложения берут имя камеры
    internal const string CategoryVideoIn = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}";
    internal const string CamName = "Phone Cam 2";
    const string TargetDirName = "PhoneCam2";
    internal const string RuleName = "PhoneCam";
    internal const int HttpPort = 8444;
    internal const int HttpsPort = 8443;

    static Mutex _mutex;

    // ---------- Job Object: сервер умирает вместе с PhoneCam ----------
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll")] static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr info, uint cbInfo);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    const int JobObjectExtendedLimitInformation = 9;
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [STAThread]
    static void Main(string[] args)
    {
        try
        {
            RunMain(args);
        }
        catch (Exception ex)
        {
            // необработанное исключение пишем в файл — иначе окно гаснет молча
            try
            {
                string log = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    TargetDirName, "crash.log");
                Directory.CreateDirectory(Path.GetDirectoryName(log));
                File.WriteAllText(log, ex.ToString());
            }
            catch { }
        }
    }

    static void RunMain(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        string baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        string target = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), TargetDirName);

        if (args.Length > 0 && args[0].ToLowerInvariant() == "/uninstall")
        {
            Uninstall(target);
            return;
        }

        // один экземпляр за раз
        bool createdNew;
        _mutex = new Mutex(true, @"PhoneCam2Instance", out createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "Phone Cam 2 уже запущен.\n\n" +
                "Смотри окно Phone Cam 2 или значок Phone Cam 2 в трее.",
                "Phone Cam 2", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.Run(new MainForm(baseDir, target, args));
    }

    internal static void ReleaseInstanceMutex()
    {
        try { if (_mutex != null) _mutex.ReleaseMutex(); } catch { }
    }

    // убивает «сироты» server.exe (дочерние процессы PyInstaller,
    // оставшиеся после жёсткого закрытия PhoneCam) — только наш путь
    internal static void KillOrphanServers(string serverExePath)
    {
        try
        {
            Process[] procs = Process.GetProcessesByName("Phone Cam 2 server");
            foreach (Process p in procs)
            {
                try
                {
                    string path = p.MainModule != null ? p.MainModule.FileName : null;
                    if (path != null && path.Equals(serverExePath, StringComparison.OrdinalIgnoreCase))
                        p.Kill();
                }
                catch { }
            }
        }
        catch { }
    }

    internal static void AssignToJob(Process p)
    {
        try
        {
            IntPtr job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return;
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            int size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr buf = Marshal.AllocHGlobal(size);
            Marshal.StructureToPtr(info, buf, false);
            SetInformationJobObject(job, JobObjectExtendedLimitInformation, buf, (uint)size);
            Marshal.FreeHGlobal(buf);
            AssignProcessToJobObject(job, p.Handle);
        }
        catch { }
    }

    static void Uninstall(string target)
    {
        TryDeleteKey(@"Software\Classes\CLSID\" + Clsid);
        TryDeleteKey(@"Software\Classes\WOW6432Node\CLSID\" + Clsid);
        TryDeleteKey(@"Software\Classes\CLSID\" + CategoryVideoIn + @"\Instance\" + Clsid);
        TryDeleteKey(@"Software\Classes\WOW6432Node\CLSID\" + CategoryVideoIn + @"\Instance\" + Clsid);
        SetAutostart(false);
        try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch { }
        MessageBox.Show(
            "Камера «" + CamName + "» удалена из системы.\nАвтозапуск выключен.",
            "Phone Cam 2", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    internal static void SetAutostart(bool on)
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (on)
                    k.SetValue("PhoneCam2", "\"" + Application.ExecutablePath + "\" /autostart");
                else
                    k.DeleteValue("PhoneCam2", false);
            }
        }
        catch { }
    }

    static void TryDeleteKey(string path)
    {
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(path, false); }
        catch { }
    }

    internal static bool PortInUse(int port)
    {
        try
        {
            using (var c = new TcpClient())
            {
                c.Connect(IPAddress.Loopback, port);
                return true;
            }
        }
        catch { return false; }
    }

    internal static string LanIp()
    {
        try
        {
            using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                s.Connect("8.8.8.8", 80);
                var ep = s.LocalEndPoint as IPEndPoint;
                return ep != null ? ep.Address.ToString() : "127.0.0.1";
            }
        }
        catch { return "127.0.0.1"; }
    }

    internal static string HttpGet(string url)
    {
        var req = WebRequest.Create(url) as HttpWebRequest;
        req.Proxy = null;   // без поиска системного прокси: быстрая ошибка, когда сервера нет
        req.Timeout = 600;
        using (HttpWebResponse resp = req.GetResponse() as HttpWebResponse)
        using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            return sr.ReadToEnd();
    }

    internal static byte[] HttpGetBytes(string url)
    {
        var req = WebRequest.Create(url) as HttpWebRequest;
        req.Proxy = null;
        req.Timeout = 1500;
        using (HttpWebResponse resp = req.GetResponse() as HttpWebResponse)
        using (MemoryStream ms = new MemoryStream())
        {
            resp.GetResponseStream().CopyTo(ms);
            return ms.ToArray();
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // тёмная строка заголовка (Windows 10/11); на старых сборках молча игнорируется
    internal static void MakeTitleDark(IntPtr hwnd)
    {
        try
        {
            int on = 1;
            DwmSetWindowAttribute(hwnd, 20, ref on, 4);
            DwmSetWindowAttribute(hwnd, 19, ref on, 4);
        }
        catch { }
    }

    internal static string RegStr(string s, string key)
    {
        var m = Regex.Match(s, "\"" + key + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static string RegNum(string s, string key)
    {
        var m = Regex.Match(s, "\"" + key + "\"\\s*:\\s*(-?[0-9.]+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    internal static bool RegBool(string s, string key)
    {
        var m = Regex.Match(s, "\"" + key + "\"\\s*:\\s*(true|false)");
        return m.Success && m.Groups[1].Value == "true";
    }

    internal static int RunHidden(string exe, string arguments)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var p = Process.Start(psi))
        {
            p.WaitForExit();
            return p.ExitCode;
        }
    }

    internal static string RunCaptured(string exe, string arguments)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using (var p = Process.Start(psi))
        {
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return o;
        }
    }

    internal static Icon LoadAppIcon()
    {
        try
        {
            string p = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "phonecam.ico");
            if (File.Exists(p)) return new Icon(p);
        }
        catch { }
        return MakeTrayIcon();
    }

    // значок рисуется на ходу: тёмный корпус камеры с зелёным объективом
    static Icon MakeTrayIcon()
    {
        using (var bmp = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var body = new SolidBrush(Color.FromArgb(52, 60, 74)))
                {
                    g.FillRectangle(body, 2, 9, 28, 17);  // корпус
                    g.FillRectangle(body, 10, 4, 10, 6);  // «горб» видоискателя
                }
                using (var ring = new SolidBrush(Color.FromArgb(18, 22, 28)))
                    g.FillEllipse(ring, 9, 11, 14, 14);  // объектив
                using (var lens = new SolidBrush(Color.FromArgb(61, 220, 132)))
                    g.FillEllipse(lens, 13, 15, 6, 6);   // зелёная линза
            }
            IntPtr hicon = bmp.GetHicon();
            using (Icon tmp = Icon.FromHandle(hicon))
                return (Icon)tmp.Clone();
        }
    }
}

// ---------- настройки (файл settings.json рядом с DLL-ками) ----------

class Settings
{
    public bool AutoStart;        // запускать PhoneCam вместе с Windows
    public bool StartMinimized;   // стартовать свёрнутым в трей
    public bool MinimizeToTray = true; // сворачивать в трей при закрытии окна
    public bool AutoStartServer = true; // запускать сервер при старте PhoneCam

    public static Settings Load(string target)
    {
        var s = new Settings();
        try
        {
            string txt = File.ReadAllText(Path.Combine(target, "settings.json"));
            s.AutoStart = GetBool(txt, "autoStart", false);
            s.StartMinimized = GetBool(txt, "startMinimized", false);
            s.MinimizeToTray = GetBool(txt, "minimizeToTray", true);
            s.AutoStartServer = GetBool(txt, "autoStartServer", true);
        }
        catch { }
        return s;
    }

    static bool GetBool(string txt, string key, bool def)
    {
        var m = Regex.Match(txt, "\"" + key + "\"\\s*:\\s*(true|false)");
        return m.Success ? m.Groups[1].Value == "true" : def;
    }

    public void Save(string target)
    {
        string json = "{\n" +
            "  \"autoStart\": " + (AutoStart ? "true" : "false") + ",\n" +
            "  \"startMinimized\": " + (StartMinimized ? "true" : "false") + ",\n" +
            "  \"minimizeToTray\": " + (MinimizeToTray ? "true" : "false") + ",\n" +
            "  \"autoStartServer\": " + (AutoStartServer ? "true" : "false") + "\n}\n";
        try
        {
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "settings.json"), json);
        }
        catch { }
    }
}

// ---------- главное окно ----------

class MainForm : Form
{
    readonly string _baseDir;
    readonly string _target;
    Settings _settings;
    Process _server;
    NotifyIcon _tray;
    ToolStripMenuItem _miServer;
    WinTimer _poll;
    bool _exiting;
    bool _trayHintShown;
    bool _startHidden;
    bool _demoOverlay;
    long _lastFrames = -1;
    DateTime _lastPollAt = DateTime.MinValue;

    Label _lblServer, _lblCam, _lblPhone, _lblStats, _lblLog, _lblAddrNote;
    DarkButton _btnStartStop, _btnPreview, _btnSettings, _btnExit;
    PictureBox _qrPic;
    MemoryStream _qrStream;
    OverlayPanel _overlay;
    bool _busyAwaitStatus;
    DateTime _busyStart = DateTime.MinValue;
    bool _qrBusy;
    string _qrUrl;

    static readonly Color Green = Color.FromArgb(61, 220, 132);
    static readonly Color Yellow = Color.FromArgb(245, 185, 66);
    static readonly Color Red = Color.FromArgb(255, 92, 92);
    static readonly Color Gray = Color.FromArgb(154, 161, 171);
    static readonly Color Blue = Color.FromArgb(108, 196, 255);

    public MainForm(string baseDir, string target, string[] args)
    {
        _baseDir = baseDir;
        _target = target;
        _settings = Settings.Load(target);
        bool autoStartArg = args.Length > 0 && args[0].ToLowerInvariant() == "/autostart";
        _demoOverlay = args.Length > 0 && args[0].ToLowerInvariant() == "/demo-overlay";
        _startHidden = _settings.StartMinimized || autoStartArg;

        Text = "Phone Cam 2";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(560, 460);
        Font = new Font("Segoe UI", 9.5F);
        BackColor = Color.FromArgb(24, 27, 32);
        ForeColor = Color.FromArgb(232, 234, 237);
        try { Icon = PhoneCamLauncher.LoadAppIcon(); } catch { }
        HandleCreated += delegate { PhoneCamLauncher.MakeTitleDark(Handle); };

        BuildUi();
        SetupTray();

        // автозапуск должен соответствовать сохранённой настройке
        PhoneCamLauncher.SetAutostart(_settings.AutoStart);

        _poll = new WinTimer();
        _poll.Interval = 1500;
        _poll.Tick += PollTick;
        _poll.Start();

        RegisterCamera();
        EnsureFirewallRule();
        ClearConnectionInfo();

        FormClosing += OnFormClosing;
        Shown += OnShown;
        FormClosed += OnFormClosed;

        if (_settings.AutoStartServer)
            StartServer();
        else
            SetServerState("Phone Cam 2 выключен — автозапуск можно включить в «Настройках»", Gray);
    }

    void BuildUi()
    {
        Color fill = Color.FromArgb(32, 37, 45);   // подложка блоков

        var pnlStatus = new RoundedPanel();
        pnlStatus.Left = 16; pnlStatus.Top = 12; pnlStatus.Width = 528; pnlStatus.Height = 64;
        Controls.Add(pnlStatus);

        _lblServer = new Label();
        _lblServer.Left = 12; _lblServer.Top = 8; _lblServer.AutoSize = true;
        _lblServer.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
        _lblServer.Text = "Phone Cam 2: выключен";
        _lblServer.BackColor = fill;
        pnlStatus.Controls.Add(_lblServer);

        _lblCam = new Label();
        _lblCam.Left = 12; _lblCam.Top = 38; _lblCam.AutoSize = true;
        _lblCam.ForeColor = Gray;
        _lblCam.BackColor = fill;
        _lblCam.Text = "Камера «Phone Cam 2»: пока не работает";
        pnlStatus.Controls.Add(_lblCam);

        var pnlQr = new RoundedPanel();
        pnlQr.Left = 16; pnlQr.Top = 84; pnlQr.Width = 528; pnlQr.Height = 116;
        Controls.Add(pnlQr);

        var lblQrTitle = new Label();
        lblQrTitle.AutoSize = true;
        lblQrTitle.Left = 12; lblQrTitle.Top = 8;
        lblQrTitle.Font = new Font("Segoe UI", 8F, FontStyle.Bold);
        lblQrTitle.ForeColor = Gray;
        lblQrTitle.BackColor = fill;
        lblQrTitle.Text = "КОД ДЛЯ ТЕЛЕФОНА — ТЕЛЕФОН И ПК ДОЛЖНЫ БЫТЬ В ОДНОЙ СЕТИ";
        pnlQr.Controls.Add(lblQrTitle);

        _qrPic = new PictureBox();
        _qrPic.Left = 224; _qrPic.Top = 30; _qrPic.Size = new Size(80, 80);
        _qrPic.SizeMode = PictureBoxSizeMode.Zoom;
        _qrPic.BackColor = fill;
        _qrPic.Visible = false;
        pnlQr.Controls.Add(_qrPic);

        _lblAddrNote = new Label();
        _lblAddrNote.Left = 24; _lblAddrNote.Top = 44;
        _lblAddrNote.Width = 480; _lblAddrNote.Height = 32;
        _lblAddrNote.ForeColor = Gray;
        _lblAddrNote.BackColor = fill;
        _lblAddrNote.TextAlign = ContentAlignment.MiddleCenter;
        _lblAddrNote.Text = "Код появится после включения Phone Cam 2";
        pnlQr.Controls.Add(_lblAddrNote);

        _lblPhone = new Label();
        _lblPhone.Left = 16; _lblPhone.Top = 208; _lblPhone.AutoSize = true;
        _lblPhone.Text = "Трансляция: ожидает подключения…";
        _lblPhone.ForeColor = Gray;
        Controls.Add(_lblPhone);

        _lblStats = new Label();
        _lblStats.Left = 16; _lblStats.Top = 234; _lblStats.AutoSize = true;
        _lblStats.ForeColor = Gray;
        _lblStats.Font = new Font("Segoe UI", 8.5F);
        _lblStats.Text = "Кадры с телефона: —";
        Controls.Add(_lblStats);

        var pnlLog = new RoundedPanel();
        pnlLog.Left = 16; pnlLog.Top = 260; pnlLog.Width = 528; pnlLog.Height = 140;
        Controls.Add(pnlLog);

        _lblLog = new Label();
        _lblLog.Left = 10; _lblLog.Top = 8; _lblLog.Width = 508; _lblLog.Height = 124;
        _lblLog.ForeColor = Yellow;
        _lblLog.BackColor = fill;
        _lblLog.Font = new Font("Segoe UI", 8.5F);
        pnlLog.Controls.Add(_lblLog);

        _btnStartStop = new DarkButton();
        _btnStartStop.Left = 16; _btnStartStop.Top = 410; _btnStartStop.Width = 180; _btnStartStop.Height = 36;
        _btnStartStop.Text = "Включить Phone Cam 2";
        _btnStartStop.Accent = Green;
        _btnStartStop.Click += delegate { ToggleServer(); };
        Controls.Add(_btnStartStop);

        _btnPreview = new DarkButton();
        _btnPreview.Left = 206; _btnPreview.Top = 410; _btnPreview.Width = 150; _btnPreview.Height = 36;
        _btnPreview.Text = "Открыть превью";
        _btnPreview.Click += delegate
        {
            try { Process.Start("http://127.0.0.1:" + PhoneCamLauncher.HttpPort + "/preview"); }
            catch { }
        };
        Controls.Add(_btnPreview);

        _btnSettings = new DarkButton();
        _btnSettings.Left = 366; _btnSettings.Top = 410; _btnSettings.Width = 110; _btnSettings.Height = 36;
        _btnSettings.Text = "Настройки…";
        _btnSettings.Click += delegate { OpenSettings(); };
        Controls.Add(_btnSettings);

        _btnExit = new DarkButton();
        _btnExit.Left = 486; _btnExit.Top = 410; _btnExit.Width = 58; _btnExit.Height = 36;
        _btnExit.Text = "Выход";
        _btnExit.Click += delegate { ExitApp(); };
        Controls.Add(_btnExit);

        // модальная «вуаль» поверх всего окна: блокирует клики, показывает индикатор
        _overlay = new OverlayPanel();
        _overlay.Dock = DockStyle.Fill;
        Controls.Add(_overlay);
    }

    void SetupTray()
    {
        _tray = new NotifyIcon();
        try { _tray.Icon = PhoneCamLauncher.LoadAppIcon(); }
        catch { _tray.Icon = SystemIcons.Application; }
        _tray.Text = "Phone Cam 2 — камера телефона на ПК";
        _tray.Visible = true;

        var menu = new ContextMenuStrip();

        var miShow = new ToolStripMenuItem("Показать Phone Cam 2");
        miShow.Click += delegate { ShowFromTray(); };
        menu.Items.Add(miShow);

        _miServer = new ToolStripMenuItem("Включить Phone Cam 2");
        _miServer.Click += delegate { ToggleServer(); };
        menu.Items.Add(_miServer);

        var miSettings = new ToolStripMenuItem("Настройки…");
        miSettings.Click += delegate { OpenSettings(); };
        menu.Items.Add(miSettings);

        menu.Items.Add(new ToolStripSeparator());

        var miExit = new ToolStripMenuItem("Выход");
        miExit.Click += delegate { ExitApp(); };
        menu.Items.Add(miExit);

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += delegate { ShowFromTray(); };
    }

    void ShowFromTray()
    {
        ShowInTaskbar = true;
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void ShowTrayHint()
    {
        if (_trayHintShown) return;
        _trayHintShown = true;
        try
        {
            _tray.ShowBalloonTip(4000, "Phone Cam 2 работает в трее",
                "Камера и трансляция продолжают работать. Открыть окно — двойной клик по значку.",
                ToolTipIcon.Info);
        }
        catch { }
    }

    void OnShown(object sender, EventArgs e)
    {
        if (_demoOverlay)
        {
            // служебный режим проверки индикатора: окно поверх всего, вуаль на 4 секунды
            TopMost = true;
            ShowFromTray();
            BeginBusy("Включение Phone Cam 2…");
            var t = new WinTimer();
            t.Interval = 4000;
            t.Tick += delegate { t.Stop(); t.Dispose(); EndBusy(); };
            t.Start();
            return;
        }
        if (_startHidden)
        {
            ShowInTaskbar = false;
            Hide();
            ShowTrayHint();
        }
    }

    void OnFormClosing(object sender, FormClosingEventArgs e)
    {
        if (_exiting) return;
        if (_settings.MinimizeToTray)
        {
            e.Cancel = true;
            ShowInTaskbar = false;
            Hide();
            ShowTrayHint();
        }
    }

    void OnFormClosed(object sender, FormClosedEventArgs e)
    {
        StopServer(false);
        _poll.Stop();
        try { if (_tray != null) { _tray.Visible = false; _tray.Dispose(); } } catch { }
        try { PhoneCamLauncher.ReleaseInstanceMutex(); } catch { }
    }

    void ExitApp()
    {
        _exiting = true;
        StopServer(false);
        try { _tray.Visible = false; } catch { }
        Close();
    }

    void ToggleServer()
    {
        if (_server != null && !_server.HasExited) StopServer();
        else StartServer();
    }

    void SetServerState(string text, Color color)
    {
        _lblServer.Text = text;
        _lblServer.ForeColor = color;
        bool running = _server != null && !_server.HasExited;
        string bt = running ? "Выключить Phone Cam 2" : "Включить Phone Cam 2";
        _btnStartStop.Text = bt;
        if (_miServer != null) _miServer.Text = bt;
    }

    // сервер остановлен: код для телефона больше не актуален — убираем с экрана
    void ClearConnectionInfo()
    {
        _qrUrl = null;
        try
        {
            if (_qrPic.Image != null) { Image old = _qrPic.Image; _qrPic.Image = null; old.Dispose(); }
            if (_qrStream != null) { _qrStream.Dispose(); _qrStream = null; }
        }
        catch { }
        _qrPic.Visible = false;
        _lblAddrNote.Visible = true;
    }

    void BeginBusy(string text)
    {
        _busyStart = DateTime.Now;
        try { _overlay.ShowBusy(text); } catch { }
    }

    void EndBusy()
    {
        _busyAwaitStatus = false;
        try { _overlay.HideBusy(); } catch { }
    }

    void StartServer()
    {
        if (_server != null && !_server.HasExited) return;
        string serverExe = Path.Combine(_baseDir, "Phone Cam 2 server.exe");
        if (!File.Exists(serverExe))
        {
            AppendLog("Phone Cam 2 server.exe не найден — переустанови Phone Cam 2.", Red);
            SetServerState("Phone Cam 2 выключен — рядом нет Phone Cam 2 server.exe", Gray);
            return;
        }
        BeginBusy("Включение Phone Cam 2…");
        // все долгие шаги (проверка портов, прибитие сирот, старт процесса) — в фоне,
        // UI-поток свободен, а пользователь видит индикатор
        ThreadPool.QueueUserWorkItem(delegate
        {
            Process proc = null;
            Exception err = null;
            bool portBusy = false;
            try
            {
                if (PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpPort) || PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpsPort))
                {
                    // если PhoneCam когда-то закрыли жёстко, дочерний процесс server.exe
                    // мог остаться сиротой и держать порты — убираем его
                    PhoneCamLauncher.KillOrphanServers(serverExe);
                    Thread.Sleep(700);
                }
                portBusy = PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpPort) || PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpsPort);
                if (!portBusy)
                {
                    Directory.CreateDirectory(_target);
                    var psi = new ProcessStartInfo(serverExe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = _baseDir,
                        CreateNoWindow = true
                    };
                    proc = Process.Start(psi);
                    PhoneCamLauncher.AssignToJob(proc);
                }
            }
            catch (Exception ex) { err = ex; }
            Exception pe = err;
            Process pp = proc;
            bool pb = portBusy;
            try
            {
                BeginInvoke((MethodInvoker)delegate { FinishStart(pp, pe, pb); });
            }
            catch { }
        });
    }

    void FinishStart(Process proc, Exception err, bool portBusy)
    {
        if (err != null)
        {
            EndBusy();
            AppendLog("Не удалось включить Phone Cam 2: " + err.Message, Red);
            SetServerState("Phone Cam 2: выключен", Gray);
            return;
        }
        if (portBusy)
        {
            EndBusy();
            AppendLog("Другая программа занимает тот же адрес — Phone Cam 2 не включён.", Red);
            SetServerState("Phone Cam 2: адрес занят другой программой", Yellow);
            return;
        }
        _server = proc;
        SetServerState("Phone Cam 2: включается…", Yellow);
        SetLog("Phone Cam 2 включён. Наведи камеру телефона на код выше.", Green);
        // индикатор снимется, когда сервер ответит на /status (см. ApplyStatus)
        _busyAwaitStatus = true;
    }

    void StopServer()
    {
        StopServer(true);
    }

    void StopServer(bool interactive)
    {
        bool wasRunning = _server != null && !_server.HasExited;
        if (!wasRunning)
        {
            _server = null;
            SetServerState("Phone Cam 2: выключен", Gray);
            return;
        }
        Process srv = _server;
        _server = null;
        if (!interactive)
        {
            // при выходе приложения убиваем дерево синхронно, чтобы процесс не убежал
            try
            {
                PhoneCamLauncher.RunHidden("taskkill", "/PID " + srv.Id + " /T /F");
                srv.WaitForExit(3000);
            }
            catch { }
            SetServerState("Phone Cam 2: выключен", Gray);
            return;
        }
        BeginBusy("Выключение Phone Cam 2…");
        // server.exe — родитель загрузчика PyInstaller: убиваем всё дерево,
        // иначе дочерний процесс продолжит держать порты и виртуальную камеру
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                PhoneCamLauncher.RunHidden("taskkill", "/PID " + srv.Id + " /T /F");
                srv.WaitForExit(3000);
            }
            catch { }
            // пока идёт остановка, проверяем что всё действительно остановлено:
            // процесс мёртв и оба порта свободны
            int guard = 0;
            while (guard++ < 15)
            {
                bool dead = true;
                try { dead = srv.HasExited; } catch { }
                bool portsFree = false;
                try { portsFree = !PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpPort) && !PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpsPort); }
                catch { portsFree = true; }
                if (dead && portsFree) break;
                Thread.Sleep(300);
            }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    EndBusy();
                    SetServerState("Phone Cam 2: выключен", Gray);
                    SetLog("Phone Cam 2 выключен.", Gray);
                    ClearConnectionInfo();
                });
            }
            catch { }
        });
    }

    bool _pollBusy;

    void PollTick(object sender, EventArgs e)
    {
        // опрос в фоне: сетевые запросы не должны трогать UI-поток,
        // иначе интерфейс подвешивается, пока сервер не поднят
        if (_pollBusy) return;
        _pollBusy = true;
        Process srv = _server;
        ThreadPool.QueueUserWorkItem(delegate
        {
            string json = null;
            try { json = PhoneCamLauncher.HttpGet("http://127.0.0.1:" + PhoneCamLauncher.HttpPort + "/status"); }
            catch { }
            bool portFree = false;
            try { portFree = !PhoneCamLauncher.PortInUse(PhoneCamLauncher.HttpPort); } catch { }
            try
            {
                BeginInvoke((MethodInvoker)delegate { ApplyStatus(json, srv, portFree); });
            }
            catch { }
            finally { _pollBusy = false; }
        });
    }

    void ApplyStatus(string json, Process srv, bool portFree)
    {
        if (srv != null && srv.HasExited)
        {
            SetLog("Phone Cam 2 выключился с ошибкой. Подробности в файле server.log.", Red);
            _server = null;
            SetServerState("Phone Cam 2: выключен", Gray);
            ClearConnectionInfo();
            srv = null;
        }

        DateTime now = DateTime.Now;

        if (json == null)
        {
            _lastFrames = -1;
            if (srv == null && portFree)
                SetServerState("Phone Cam 2: выключен", Gray);
            SetText(_lblPhone, "Трансляция: Phone Cam 2 не отвечает", Gray);
            SetText(_lblCam, "Камера «Phone Cam 2»: пока не работает", Gray);
            SetText(_lblStats, "Кадры с телефона: —", Gray);
            ClearConnectionInfo();
            _lastPollAt = now;
            // сервер так и не поднялся — снимаем индикатор, чтобы окно не блокировало навсегда
            if (_busyAwaitStatus && (now - _busyStart).TotalSeconds > 20)
            {
                EndBusy();
                AppendLog("Phone Cam 2 не ответил за 20 секунд. Подробности в файле server.log.", Red);
                SetServerState("Phone Cam 2: не отвечает", Yellow);
            }
            // сервера нет — опрашиваем реже, интерфейс остаётся свободным
            if (_poll.Interval < 5000) _poll.Interval += 1000;
            return;
        }
        if (_poll.Interval != 1500) _poll.Interval = 1500;
        if (_busyAwaitStatus) EndBusy();   // сервер отвечает — индикатор больше не нужен

        long frames = 0;
        string fs = PhoneCamLauncher.RegNum(json, "frames");
        if (fs != null) long.TryParse(fs, out frames);
        bool camActive = PhoneCamLauncher.RegBool(json, "cam_active");
        string camError = PhoneCamLauncher.RegStr(json, "cam_error");
        string resolution = PhoneCamLauncher.RegStr(json, "resolution");
        string fpsTarget = PhoneCamLauncher.RegNum(json, "fps_target");
        string camFrames = PhoneCamLauncher.RegNum(json, "cam_frames_sent");
        string phoneUrl = PhoneCamLauncher.RegStr(json, "phone_url");
        string phoneUrlHttps = PhoneCamLauncher.RegStr(json, "phone_url_https");
        string srcResolution = PhoneCamLauncher.RegStr(json, "src_resolution");
        string recvFpsStr = PhoneCamLauncher.RegNum(json, "recv_fps");
        double recvFps = 0;
        if (recvFpsStr != null)
            double.TryParse(recvFpsStr, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out recvFps);

        // QR-код для телефона: грузим один раз на адрес, в фоне
        if (phoneUrl != null && phoneUrl.Length > 0 && phoneUrl != _qrUrl && !_qrBusy)
        {
            _qrBusy = true;
            string qurl = phoneUrl;
            ThreadPool.QueueUserWorkItem(delegate
            {
                byte[] bytes = null;
                try { bytes = PhoneCamLauncher.HttpGetBytes("http://127.0.0.1:" + PhoneCamLauncher.HttpPort + "/qr.png"); }
                catch { }
                try
                {
                    BeginInvoke((MethodInvoker)delegate { ShowQr(qurl, bytes); });
                }
                catch { }
                finally { _qrBusy = false; }
            });
        }

        bool fresh;
        if (_lastFrames < 0)
            fresh = frames > 0;
        else
            fresh = frames > _lastFrames;
        _lastFrames = frames;
        _lastPollAt = now;

        if (srv != null && !srv.HasExited)
            SetServerState("Phone Cam 2: включён — телефон может подключиться", Green);
        else if (srv == null)
            SetServerState("Phone Cam 2 уже работает", Yellow);

        if (camActive)
        {
            _lblCam.Text = "Камера «Phone Cam 2»: работает";
            _lblCam.ForeColor = Green;
        }
        else if (camError != null && camError.Length > 0)
        {
            _lblCam.Text = "Камера «Phone Cam 2»: ошибка — " + camError;
            _lblCam.ForeColor = Red;
        }
        else
        {
            _lblCam.Text = "Камера «Phone Cam 2»: пока не работает";
            _lblCam.ForeColor = Gray;
        }

        if (fresh)
        {
            // фактический режим передачи с телефона: разрешение + fps
            string mode = "";
            if (srcResolution != null && srcResolution.Length > 0 && srcResolution != "0x0")
            {
                mode = " — " + srcResolution;
                if (recvFps > 0) mode += " @ " + FormatFps(recvFps) + " к/с";
            }
            else if (recvFps > 0)
            {
                mode = " — " + FormatFps(recvFps) + " к/с";
            }
            _lblPhone.Text = "Трансляция видео" + mode;
            _lblPhone.ForeColor = Green;
        }
        else if (frames > 0)
        {
            _lblPhone.Text = "Трансляция: сигнал пропал — телефон отключился";
            _lblPhone.ForeColor = Yellow;
        }
        else
        {
            _lblPhone.Text = "Трансляция: ожидает подключения…";
            _lblPhone.ForeColor = Gray;
        }

        string stats = "Кадры с телефона: " + frames;
        if (camFrames != null) stats += " · отдано камере: " + camFrames;
        _lblStats.Text = stats;
    }

    static string FormatFps(double v)
    {
        if (v >= 10) return ((int)Math.Round(v)).ToString();
        return v.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
    }

    void AppendLog(string msg)
    {
        AppendLog(msg, Yellow);
    }

    // журнал показывает текущее состояние: при смене состояния сервера
    // строка заменяется, а не дополняется старыми сообщениями
    void SetLog(string msg, Color color)
    {
        if (InvokeRequired)
        {
            try { BeginInvoke((MethodInvoker)delegate { SetLog(msg, color); }); }
            catch { }
            return;
        }
        _lblLog.Text = msg;
        _lblLog.ForeColor = color;
    }

    // меняет текст/цвет метки только при реальном изменении — без лишних перерисовок
    static void SetText(Label lbl, string text, Color color)
    {
        if (lbl.Text != text) lbl.Text = text;
        if (lbl.ForeColor != color) lbl.ForeColor = color;
    }

    void ShowQr(string url, byte[] bytes)
    {
        if (bytes == null || bytes.Length < 64) return;
        try
        {
            if (_qrPic.Image != null) { Image old = _qrPic.Image; _qrPic.Image = null; old.Dispose(); }
            if (_qrStream != null) _qrStream.Dispose();
            _qrStream = new MemoryStream(bytes);
            _qrPic.Image = Image.FromStream(_qrStream);
            _qrUrl = url;
            _qrPic.Visible = true;
            _lblAddrNote.Visible = false;
        }
        catch { }
    }

    void AppendLog(string msg, Color color)
    {
        if (_lblLog == null) return;
        if (InvokeRequired)
        {
            try { BeginInvoke((MethodInvoker)delegate { AppendLog(msg, color); }); }
            catch { }
            return;
        }
        string merged = _lblLog.Text.Length == 0 ? msg : _lblLog.Text + "\n" + msg;
        string[] lines = merged.Split('\n');
        if (lines.Length > 4)
        {
            var sb = new StringBuilder();
            for (int i = lines.Length - 4; i < lines.Length; i++)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(lines[i]);
            }
            merged = sb.ToString();
        }
        _lblLog.Text = merged;
        _lblLog.ForeColor = color;
    }

    void RegisterCamera()
    {
        string src64 = Path.Combine(_baseDir, "dll", "obs-virtualcam-module64.dll");
        string src32 = Path.Combine(_baseDir, "dll", "obs-virtualcam-module32.dll");
        if (!File.Exists(src64) || !File.Exists(src32))
        {
            AppendLog("ОШИБКА: нет DLL-файлов в папке dll — распакуй архив целиком.", Red);
            return;
        }
        try
        {
            Directory.CreateDirectory(_target);
            string dst64 = Path.Combine(_target, "obs-virtualcam-module64.dll");
            string dst32 = Path.Combine(_target, "obs-virtualcam-module32.dll");
            // DLL может быть занята другим процессом (например Discord, если в нём
            // выбрана камера Phone Cam) — тогда копируем только если файла ещё нет
            bool copied64, copied32;
            try { File.Copy(src64, dst64, true); copied64 = true; } catch (IOException) { copied64 = false; }
            try { File.Copy(src32, dst32, true); copied32 = true; } catch (IOException) { copied32 = false; }
            if ((!copied64 && !File.Exists(dst64)) || (!copied32 && !File.Exists(dst32)))
            {
                AppendLog("ОШИБКА: не удалось установить DLL-файлы в " + _target + ".", Red);
                return;
            }

            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + PhoneCamLauncher.Clsid))
                k.SetValue(null, PhoneCamLauncher.CamName);
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + PhoneCamLauncher.Clsid + @"\InprocServer32"))
            {
                k.SetValue(null, dst64);
                k.SetValue("ThreadingModel", "Both");
            }
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\WOW6432Node\CLSID\" + PhoneCamLauncher.Clsid))
                k.SetValue(null, PhoneCamLauncher.CamName);
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\WOW6432Node\CLSID\" + PhoneCamLauncher.Clsid + @"\InprocServer32"))
            {
                k.SetValue(null, dst32);
                k.SetValue("ThreadingModel", "Both");
            }
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\CLSID\" + PhoneCamLauncher.CategoryVideoIn + @"\Instance\" + PhoneCamLauncher.Clsid))
                k.SetValue("FriendlyName", PhoneCamLauncher.CamName);
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\WOW6432Node\CLSID\" + PhoneCamLauncher.CategoryVideoIn + @"\Instance\" + PhoneCamLauncher.Clsid))
                k.SetValue("FriendlyName", PhoneCamLauncher.CamName);
        }
        catch (Exception e)
        {
            AppendLog("ОШИБКА регистрации камеры: " + e.Message, Red);
        }
    }

    void EnsureFirewallRule()
    {
        try
        {
            string outp = PhoneCamLauncher.RunCaptured("netsh",
                "advfirewall firewall show rule name=\"" + PhoneCamLauncher.RuleName + "\"");
            if (outp != null && outp.IndexOf(PhoneCamLauncher.RuleName, StringComparison.OrdinalIgnoreCase) >= 0)
                return;
            int code = PhoneCamLauncher.RunHidden("netsh",
                "advfirewall firewall add rule name=\"" + PhoneCamLauncher.RuleName +
                "\" dir=in action=allow protocol=TCP localport=8443,8444");
            if (code != 0)
                AppendLog("Нет прав администратора для правила брандмауэра. Если появится окно «Брандмауэр Windows» — нажми «Разрешить доступ».", Yellow);
        }
        catch { }
    }

    void OpenSettings()
    {
        using (var dlg = new Form())
        {
            dlg.Text = "Настройки Phone Cam 2";
            dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.ClientSize = new Size(460, 252);
            dlg.ShowInTaskbar = false;
            dlg.MinimizeBox = false;
            dlg.MaximizeBox = false;
            dlg.BackColor = Color.FromArgb(24, 27, 32);
            dlg.ForeColor = Color.FromArgb(232, 234, 237);
            dlg.Font = new Font("Segoe UI", 9.5F);
            dlg.HandleCreated += delegate { PhoneCamLauncher.MakeTitleDark(dlg.Handle); };

            var cbAuto = new DarkCheckBox();
            cbAuto.SetBounds(16, 16, 420, 24);
            cbAuto.Text = "Запускать Phone Cam 2 вместе с Windows";
            cbAuto.Checked = _settings.AutoStart;

            var cbMinStart = new DarkCheckBox();
            cbMinStart.SetBounds(16, 44, 420, 24);
            cbMinStart.Text = "Запускать свёрнутым в трей";
            cbMinStart.Checked = _settings.StartMinimized;

            var cbTray = new DarkCheckBox();
            cbTray.SetBounds(16, 72, 420, 24);
            cbTray.Text = "Сворачивать в трей при закрытии окна";
            cbTray.Checked = _settings.MinimizeToTray;

            var cbAutoServer = new DarkCheckBox();
            cbAutoServer.SetBounds(16, 100, 420, 24);
            cbAutoServer.Text = "Включать Phone Cam 2 автоматически при запуске программы";
            cbAutoServer.Checked = _settings.AutoStartServer;

            var lblInfo = new Label();
            lblInfo.Left = 16; lblInfo.Top = 130; lblInfo.AutoSize = false;
            lblInfo.Width = 428; lblInfo.Height = 62;
            lblInfo.ForeColor = Gray;
            lblInfo.Font = new Font("Segoe UI", 8.5F);
            lblInfo.Text = "В трее Phone Cam 2 продолжает работать: камера и трансляция не прерываются.\nВыход: правый клик по значку в трее → «Выход».";

            var ok = new DarkButton();
            ok.Left = 276; ok.Top = 204; ok.Width = 84; ok.Height = 28;
            ok.Text = "Сохранить";
            ok.DialogResult = DialogResult.OK;

            var cancel = new DarkButton();
            cancel.Left = 364; cancel.Top = 204; cancel.Width = 80; cancel.Height = 28;
            cancel.Text = "Отмена";
            cancel.DialogResult = DialogResult.Cancel;

            dlg.Controls.Add(cbAuto);
            dlg.Controls.Add(cbMinStart);
            dlg.Controls.Add(cbTray);
            dlg.Controls.Add(cbAutoServer);
            dlg.Controls.Add(lblInfo);
            dlg.Controls.Add(ok);
            dlg.Controls.Add(cancel);
            dlg.AcceptButton = ok;
            dlg.CancelButton = cancel;

            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                _settings.AutoStart = cbAuto.Checked;
                _settings.StartMinimized = cbMinStart.Checked;
                _settings.MinimizeToTray = cbTray.Checked;
                _settings.AutoStartServer = cbAutoServer.Checked;
                _settings.Save(_target);
                PhoneCamLauncher.SetAutostart(_settings.AutoStart);
                AppendLog(_settings.AutoStart
                    ? "Настройки сохранены: автозапуск с Windows включён."
                    : "Настройки сохранены.", Green);
            }
        }
    }
}

// общая геометрия: скруглённый прямоугольник
static class Ui
{
    public static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

// тёмная кнопка с подсветкой при наведении/нажатии
class DarkButton : Button
{
    bool _hover;
    bool _down;
    public Color Accent = Color.Empty;

    public DarkButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        BackColor = Color.FromArgb(42, 49, 59);
        ForeColor = Color.FromArgb(232, 234, 237);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; _down = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        // UserPaint не стирает фон сам: красим подложку родителя, иначе углы и
        // предыдущие кадры остаются мусором
        Color bg = Parent != null ? Parent.BackColor : BackColor;
        using (SolidBrush b0 = new SolidBrush(bg)) g.FillRectangle(b0, ClientRectangle);
        int c = _down ? 33 : (_hover ? 51 : 42);
        Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (GraphicsPath path = Ui.RoundRect(r, 8))
        using (SolidBrush b = new SolidBrush(Color.FromArgb(c, c + 7, c + 14)))
        using (Pen pen = new Pen(Accent.IsEmpty ? Color.FromArgb(58, 66, 77) : Accent, 1))
        {
            g.FillPath(b, path);
            g.DrawPath(pen, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }
}

// тёмный флажок: квадрат со скруглением и галочкой
class DarkCheckBox : CheckBox
{
    public DarkCheckBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        ForeColor = Color.FromArgb(232, 234, 237);
        BackColor = Color.FromArgb(24, 27, 32);
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color bg = Parent != null ? Parent.BackColor : BackColor;
        using (SolidBrush b0 = new SolidBrush(bg)) g.FillRectangle(b0, ClientRectangle);
        int box = 18;
        int y = (Height - box) / 2;
        Color fill = Checked ? Color.FromArgb(61, 220, 132) : Color.FromArgb(29, 35, 43);
        Color border = Checked ? Color.FromArgb(61, 220, 132) : Color.FromArgb(58, 66, 77);
        using (GraphicsPath path = Ui.RoundRect(new Rectangle(0, y, box, box), 4))
        using (SolidBrush b = new SolidBrush(fill))
        using (Pen pen = new Pen(border, 1))
        {
            g.FillPath(b, path);
            g.DrawPath(pen, path);
        }
        if (Checked)
        {
            using (Pen pen = new Pen(Color.FromArgb(11, 31, 20), 2))
            {
                g.DrawLines(pen, new Point[]
                {
                    new Point(4, y + 9), new Point(7, y + 13), new Point(13, y + 5)
                });
            }
        }
        TextRenderer.DrawText(g, Text, Font,
            new Rectangle(box + 8, 0, Width - box - 8, Height), ForeColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    // AutoSize стандартного CheckBox считает ширину впритык — добавляем запас под наш отступ
    public override Size GetPreferredSize(Size proposedSize)
    {
        Size s = base.GetPreferredSize(proposedSize);
        return new Size(s.Width + 10, s.Height);
    }
}

// подложка блока: скруглённая панель с рамкой
class RoundedPanel : Panel
{
    public Color Fill = Color.FromArgb(32, 37, 45);
    public Color Border = Color.FromArgb(44, 51, 61);
    public int Radius = 10;

    public RoundedPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(24, 27, 32);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Color bg = Parent != null ? Parent.BackColor : BackColor;
        using (SolidBrush b0 = new SolidBrush(bg)) g.FillRectangle(b0, ClientRectangle);
        Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
        using (GraphicsPath path = Ui.RoundRect(r, Radius))
        using (SolidBrush b = new SolidBrush(Fill))
        using (Pen pen = new Pen(Border, 1))
        {
            g.FillPath(b, path);
            g.DrawPath(pen, path);
        }
    }
}

// модальная «вуаль»: блокирует все клики, затемняет окно, показывает индикатор и подпись
class OverlayPanel : Panel
{
    readonly WinTimer _anim = new WinTimer();
    readonly Label _wheel = new Label();   // Label, не PictureBox: у него перерисовка гарантирована
    readonly Label _txt = new Label();

    public OverlayPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(17, 19, 24);
        Visible = false;

        _wheel.Size = new Size(44, 44);
        _wheel.BackColor = Color.FromArgb(17, 19, 24);
        Controls.Add(_wheel);

        _txt.AutoSize = false;
        _txt.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
        _txt.ForeColor = Color.FromArgb(232, 234, 237);
        _txt.TextAlign = ContentAlignment.MiddleCenter;
        _txt.BackColor = Color.Transparent;
        Controls.Add(_txt);

        // колесо — PictureBox: таймер подменяет его Image, это самый надёжный
        // путь перерисовки в WinForms (своя отрисовка оверлея не давала кадров)
        _anim.Interval = 50;
        _anim.Tick += delegate
        {
            Bitmap next = MakeWheelFrame((Environment.TickCount / 50) % 12);
            Bitmap old = _wheel.Image as Bitmap;
            _wheel.Image = next;
            if (old != null) old.Dispose();
            _wheel.Invalidate();
        };
    }

    static Bitmap MakeWheelFrame(int head)
    {
        Bitmap bmp = new Bitmap(44, 44);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(17, 19, 24));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = 22f;
            float cy = 22f;
            float radius = 16f;
            for (int k = 0; k < 12; k++)
            {
                // позиции фиксированы, а яркость зависит от «свежести» относительно head —
                // иначе узор одинаков при любом head и вращение не видно
                double a = Math.PI * 2 * k / 12 - Math.PI / 2;
                int idx = (k - head + 24) % 12;
                int alpha = 35 + (int)(220 * (11 - idx) / 11);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(alpha, 61, 220, 132)))
                    g.FillEllipse(b, cx + radius * (float)Math.Cos(a) - 4,
                                  cy + radius * (float)Math.Sin(a) - 4, 8, 8);
            }
        }
        return bmp;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutContent();
    }

    void LayoutContent()
    {
        _wheel.Location = new Point(Width / 2 - 22, Height / 2 - 44);
        _txt.SetBounds(20, Height / 2 + 10, Width - 40, 26);
    }

    public void ShowBusy(string text)
    {
        _txt.Text = text;
        LayoutContent();
        Visible = true;
        BringToFront();
        _anim.Start();
    }

    public void HideBusy()
    {
        _anim.Stop();
        Visible = false;
    }
}