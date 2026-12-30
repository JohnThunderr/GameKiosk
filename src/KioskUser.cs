// KioskUser - the customer program: single-account kiosk lock with built-in setup and signed automatic updates.
// Its partner KioskAdmin.exe (supplier only) signs releases and unlock approvals.
// One exe does both:
//   * Run from anywhere else (e.g. Downloads)  -> Setup window (install / update / uninstall)
//   * Run from %LOCALAPPDATA%\KioskUser\KioskUser.exe -> Kiosk lock
//   * KioskUser.exe /setup                      -> Setup window
//
// Kiosk lock:
//  - Opens the site in browser kiosk mode and reopens it if it is closed
//  - Blocks Windows key, Alt+Tab, Alt+F4, Ctrl+Esc, Ctrl+Shift+Esc, tab/window shortcuts, DevTools, F11
//  - While locked, hides Task Manager, Lock, Change password and Sign out (Ctrl+Alt+Del screen)
//  - Hides the taskbar and keeps the browser covering the whole screen (also after a Windows lock/unlock)
//  - Ctrl+Shift+F12 opens the unlock prompt; the right password gives the normal desktop back
//  - Master password (set by the supplier through a signed release) also unlocks, without internet
//  - "Forgot password?" shows the Station ID; a signed approval from the supplier unlocks it
//  - Checks a GitHub folder for signed updates (program and/or website); installs at next start or 05:00
//  - Reports its status (version, downloads, last seen) to the supplier's Azure Table, if configured
//  - Writes events and errors to kiosk.log next to the exe
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("KioskUser")]
[assembly: AssemblyProduct("KioskUser")]
[assembly: AssemblyVersion("1.0.3.0")]

public static class KioskUser
{
    // ---------- shared ----------
    public const string AppVersion = "1.0.3";
    // Supplier's public signing key (from KioskAdmin). Only files signed with the matching private key are accepted.
    private const string EmbeddedPublicKey = "<RSAKeyValue><Modulus>1Acb/QG3f+kr55LkIibunQacLcr2U3r7/AsQmcUbZjXy9MdvF8nZbsMj5HBw6BnTBji9Eqg6kaMclGMS3I895qvia/RPKTJO8zUjM0bFwhMwfoAuBsb33161EXhS0DYTa184MrIlj0TeSX0TisCgPbHFU2Ay2vnIfFNKCgBtHQttq38qdoS9zcElMs1PqV2X1NGm2mTrlYlU3c2RMLaGN4fhciGNebNWZWq8y4yzWOxt+X0uVm6fJSp8+ToQdBZCCvbwhYihKckgoqPDK5ygha1M4rFYF9g+Bf4/EUWVgnY8xlsaDCEcGGX7F1mVrKoDGaESWzuRcOecIA7K3l0eiQ==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";
    private const string DefaultUrl = "https://nfsu2.xyz";
    private const string DefaultUpdateBase = "https://raw.githubusercontent.com/JohnThunderr/GameKiosk/main/";

    private const string SystemPolicyKey   = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string ExplorerPolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string RunKey            = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private static string InstallDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KioskUser"); } }
    private static string InstalledExe { get { return Path.Combine(InstallDir, "KioskUser.exe"); } }
    private static string BackupExe { get { return Path.Combine(InstallDir, "KioskUser.old.exe"); } }
    private static string ConfigPath { get { return Path.Combine(InstallDir, "kiosk.cfg"); } }
        private static string UpdateDir { get { return Path.Combine(InstallDir, "update"); } }
    private static string StagedManifest { get { return Path.Combine(UpdateDir, "manifest.txt"); } }
    private static string StagedSig { get { return Path.Combine(UpdateDir, "manifest.sig"); } }
    private static string StagedExe { get { return Path.Combine(UpdateDir, "KioskUser.new.exe"); } }
    private static string HealthyFlag { get { return Path.Combine(UpdateDir, "healthy.flag"); } }
    private static string ShortcutPath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Start kiosk.lnk"); } }

    private static readonly string[] ConfigOrder = { "Url", "Browser", "Salt", "Hash", "StationId", "UpdateBase", "GitHubToken", "Master", "ReportUrl", "LastSerial", "UsedNonces", "InstalledVersion", "InstalledAt" };

    [STAThread]
    public static void Main(string[] args)
    {
        try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2 for GitHub
        Application.EnableVisualStyles();
        string self = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        bool setupArg = false, updatedArg = false;
        foreach (string a in args)
        {
            if (a.Equals("/setup", StringComparison.OrdinalIgnoreCase)) setupArg = true;
            if (a.Equals("/updated", StringComparison.OrdinalIgnoreCase)) updatedArg = true;
        }

        if (setupArg || !SamePath(self, InstalledExe))
            RunSetup(self);
        else
            RunKiosk(updatedArg);
    }

    private static bool SamePath(string a, string b)
    {
        return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> ReadConfig()
    {
        if (!File.Exists(ConfigPath)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return Signing.ParseKv(File.ReadAllText(ConfigPath));
    }

    private static void WriteConfig(Dictionary<string, string> cfg)
    {
        List<string> lines = new List<string>();
        foreach (string k in ConfigOrder) if (cfg.ContainsKey(k)) lines.Add(k + "=" + cfg[k]);
        foreach (KeyValuePair<string, string> kv in cfg)
            if (Array.IndexOf(ConfigOrder, kv.Key) < 0) lines.Add(kv.Key + "=" + kv.Value);
        string tmp = ConfigPath + ".tmp";
        File.WriteAllLines(tmp, lines.ToArray(), Signing.Utf8NoBom);
        if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
        File.Move(tmp, ConfigPath);
    }

    private static readonly object _cfgLock = new object();

    private static void SetConfigValue(string key, string value)
    {
        lock (_cfgLock)
        {
            Dictionary<string, string> c = ReadConfig();
            if (Signing.Get(c, key) == value) return;
            c[key] = value;
            WriteConfig(c);
        }
    }

    private static string HashPassword(string salt, string pw)
    {
        return Signing.Sha256Hex(Encoding.UTF8.GetBytes(salt + pw));
    }

    private static string RandomHex(int bytes)
    {
        byte[] b = new byte[bytes];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
    }

    private static string NewStationId()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";   // no 0/O, 1/I
        byte[] b = new byte[6];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        StringBuilder sb = new StringBuilder();
        foreach (byte x in b) sb.Append(alphabet[x % alphabet.Length]);
        return sb.ToString();
    }

    private static long ParseLong(string s)
    {
        long v;
        return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : 0;
    }

    // Lock-time restrictions for the current user (Ctrl+Alt+Del screen and Task Manager)
    private static void SetUserRestrictions(bool on)
    {
        SetDword(SystemPolicyKey, "DisableTaskMgr", on);
        SetDword(SystemPolicyKey, "DisableLockWorkstation", on);
        SetDword(SystemPolicyKey, "DisableChangePassword", on);
        SetDword(ExplorerPolicyKey, "NoLogoff", on);
    }

    private static void SetDword(string keyPath, string name, bool on)
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(keyPath))
            {
                if (on) k.SetValue(name, 1, RegistryValueKind.DWord);
                else k.DeleteValue(name, false);
            }
        }
        catch (Exception ex) { Log("Setting " + name + " failed: " + ex.Message); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    // Hides or shows the taskbar on every monitor
    private static void SetTaskbarHidden(bool hide)
    {
        foreach (string cls in new string[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            IntPtr h = IntPtr.Zero;
            while ((h = FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero)
            {
                bool visible = IsWindowVisible(h);
                if (hide && visible) ShowWindow(h, 0);        // SW_HIDE
                else if (!hide && !visible) ShowWindow(h, 5); // SW_SHOW
            }
        }
    }

    private static string _logPath;
    private static readonly object _logLock = new object();
    private static void Log(string text)
    {
        if (_logPath == null) return;
        lock (_logLock)
        {
            try { File.AppendAllText(_logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text + Environment.NewLine); }
            catch { }
        }
    }

    private static byte[] Download(string url)
    {
        using (WebClient wc = new WebClient())
        {
            wc.Headers[HttpRequestHeader.CacheControl] = "no-cache";
            wc.Headers[HttpRequestHeader.UserAgent] = "KioskUser/" + AppVersion;
            if (!string.IsNullOrEmpty(_token)) wc.Headers[HttpRequestHeader.Authorization] = "token " + _token;   // private repository
            string sep = url.Contains("?") ? "&" : "?";
            return wc.DownloadData(url + sep + "t=" + DateTime.UtcNow.Ticks);
        }
    }

    // =====================================================================
    //  SETUP
    // =====================================================================
    private static bool IsAdmin()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); }
        catch { return false; }
    }

    private static string FindBrowser()
    {
        string pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "";
        string pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = {
            Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf,   @"Microsoft\Edge\Application\msedge.exe"),
            Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(pf,   @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(local, @"Google\Chrome\Application\chrome.exe")
        };
        foreach (string c in candidates) if (c.Length > 0 && File.Exists(c)) return c;
        return null;
    }

    private static void StopRunningKiosk()
    {
        int me = Process.GetCurrentProcess().Id;
        foreach (Process p in Process.GetProcessesByName("KioskUser"))
        {
            try { if (p.Id != me) { p.Kill(); p.WaitForExit(3000); } } catch { }
            finally { p.Dispose(); }
        }
    }

    private static void CreateShortcut(string lnkPath, string target, string icon)
    {
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object shell = Activator.CreateInstance(t);
        object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
        Type lt = lnk.GetType();
        lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { target });
        lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Path.GetDirectoryName(target) });
        if (icon != null) lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { icon + ",0" });
        lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
    }

    private static void SetSwitchUserHidden(bool hidden)
    {
        using (RegistryKey k = Registry.LocalMachine.CreateSubKey(SystemPolicyKey))
        {
            if (hidden) k.SetValue("HideFastUserSwitching", 1, RegistryValueKind.DWord);
            else k.DeleteValue("HideFastUserSwitching", false);
        }
    }

    private static void RunSetup(string self)
    {
        bool admin = IsAdmin();
        string browser = FindBrowser();
        Dictionary<string, string> existing = ReadConfig();
        bool hasPassword = Signing.Get(existing, "Hash").Length > 0;
        bool privateRepo = File.Exists(Path.Combine(Path.GetDirectoryName(self), "github-token.txt")) || Signing.Get(existing, "GitHubToken").Length > 0;

        Form f = new Form();
        f.Text = "KioskUser setup " + AppVersion;
        f.FormBorderStyle = FormBorderStyle.FixedDialog;
        f.MaximizeBox = false;
        f.StartPosition = FormStartPosition.CenterScreen;
        f.ClientSize = new Size(420, 350);
        f.Font = new Font("Segoe UI", 9f);

        int y = 14;
        Label lUrl = new Label(); lUrl.Text = "Website"; lUrl.SetBounds(14, y, 390, 18); y += 20;
        TextBox tUrl = new TextBox(); tUrl.SetBounds(14, y, 390, 24);
        tUrl.Text = existing.ContainsKey("Url") ? existing["Url"] : DefaultUrl; y += 34;

        Label lP1 = new Label(); lP1.SetBounds(14, y, 390, 18); y += 20;
        lP1.Text = hasPassword ? "Unlock password (leave empty to keep the current one)" : "Unlock password (at least 6 characters)";
        TextBox tP1 = new TextBox(); tP1.UseSystemPasswordChar = true; tP1.SetBounds(14, y, 390, 24); y += 34;
        Label lP2 = new Label(); lP2.Text = "Repeat password"; lP2.SetBounds(14, y, 390, 18); y += 20;
        TextBox tP2 = new TextBox(); tP2.UseSystemPasswordChar = true; tP2.SetBounds(14, y, 390, 24); y += 36;

        CheckBox cAuto = new CheckBox(); cAuto.Text = "Start the kiosk automatically at sign-in"; cAuto.Checked = true; cAuto.SetBounds(14, y, 390, 22); y += 26;
        CheckBox cSwitch = new CheckBox(); cSwitch.SetBounds(14, y, 390, 22); y += 30;
        cSwitch.Text = admin ? "Hide \"Switch user\" on this PC (all accounts)" : "Hide \"Switch user\" (run setup as administrator)";
        cSwitch.Checked = admin; cSwitch.Enabled = admin;

        Label lInfo = new Label(); lInfo.SetBounds(14, y, 390, 54);
        string info = browser != null ? "Browser: " + browser : "No Edge or Chrome found. Install one of them first.";
        info += "\nAutomatic updates: on" + (privateRepo ? " (private repository)" : "");
        if (Signing.Get(existing, "StationId").Length > 0) info += "\nStation ID: " + existing["StationId"];
        lInfo.Text = info;
        lInfo.ForeColor = browser != null ? SystemColors.GrayText : Color.Firebrick;
        y += 60;

        Button bInstall = new Button(); bInstall.Text = hasPassword ? "Install / Update" : "Install"; bInstall.SetBounds(14, y, 120, 30); bInstall.Enabled = browser != null;
        Button bRemove = new Button(); bRemove.Text = "Uninstall"; bRemove.SetBounds(144, y, 120, 30);
        Button bClose = new Button(); bClose.Text = "Close"; bClose.SetBounds(284, y, 120, 30); bClose.DialogResult = DialogResult.Cancel;

        f.Controls.AddRange(new Control[] { lUrl, tUrl, lP1, tP1, lP2, tP2, cAuto, cSwitch, lInfo, bInstall, bRemove, bClose });
        f.AcceptButton = bInstall; f.CancelButton = bClose;

        bInstall.Click += delegate
        {
            string url = tUrl.Text.Trim();
            Uri u;
            if (!Uri.TryCreate(url, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))
            { MessageBox.Show(f, "Enter a full web address, e.g. https://nfsu2.xyz", "KioskUser"); return; }
            bool keep = hasPassword && tP1.Text.Length == 0 && tP2.Text.Length == 0;
            if (!keep)
            {
                if (tP1.Text.Length < 6) { MessageBox.Show(f, "Use at least 6 characters for the password.", "KioskUser"); return; }
                if (tP1.Text != tP2.Text) { MessageBox.Show(f, "The passwords do not match.", "KioskUser"); return; }
            }
            try
            {
                string station = Install(self, browser, url, keep ? null : tP1.Text, cAuto.Checked, admin && cSwitch.Checked);
                tP1.Text = ""; tP2.Text = "";
                if (MessageBox.Show(f, "Installed (version " + AppVersion + ").\n\nStation ID: " + station +
                                    "\nUnlock: Ctrl+Shift+F12, then the password.\nA \"Start kiosk\" shortcut is on the desktop.\n\nStart the kiosk now?",
                                    "KioskUser", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                {
                    Process.Start(InstalledExe);
                    f.Close();
                }
            }
            catch (Exception ex) { MessageBox.Show(f, "Install failed:\n" + ex.Message, "KioskUser", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };

        bRemove.Click += delegate
        {
            if (MessageBox.Show(f, "Remove the kiosk from this account?", "KioskUser", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            try
            {
                string note = Uninstall(self, admin);
                MessageBox.Show(f, "Kiosk removed." + note, "KioskUser");
            }
            catch (Exception ex) { MessageBox.Show(f, "Uninstall failed:\n" + ex.Message, "KioskUser", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };

        Application.Run(f);
    }

    // password == null keeps the current password
    private static string Install(string self, string browser, string url, string password, bool autoStart, bool hideSwitchUser)
    {
        Directory.CreateDirectory(InstallDir);
        StopRunningKiosk();

        if (!SamePath(self, InstalledExe)) File.Copy(self, InstalledExe, true);

        Dictionary<string, string> cfg = ReadConfig();
        cfg["Url"] = url;
        cfg["Browser"] = browser;
        if (password != null)
        {
            string salt = RandomHex(16);
            cfg["Salt"] = salt;
            cfg["Hash"] = HashPassword(salt, password);
        }
        if (Signing.Get(cfg, "StationId").Length == 0) cfg["StationId"] = NewStationId();
        if (Signing.Get(cfg, "UpdateBase").Length == 0) cfg["UpdateBase"] = DefaultUpdateBase;
        if (Signing.Get(cfg, "LastSerial").Length == 0) cfg["LastSerial"] = "0";
        string tokenFile = Path.Combine(Path.GetDirectoryName(self), "github-token.txt");
        if (File.Exists(tokenFile))
        {
            string tok = File.ReadAllText(tokenFile).Trim();
            if (tok.Length > 0) cfg["GitHubToken"] = tok;
        }
        WriteConfig(cfg);

        using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (autoStart) run.SetValue("KioskUser", "\"" + InstalledExe + "\"");
            else run.DeleteValue("KioskUser", false);
        }

        CreateShortcut(ShortcutPath, InstalledExe, browser);
        if (hideSwitchUser) SetSwitchUserHidden(true);
        return cfg["StationId"];
    }

    private static string Uninstall(string self, bool admin)
    {
        StopRunningKiosk();
        using (RegistryKey run = Registry.CurrentUser.CreateSubKey(RunKey)) run.DeleteValue("KioskUser", false);
        SetUserRestrictions(false);
        SetTaskbarHidden(false);
        try { File.Delete(ShortcutPath); } catch { }

        string note = "";
        if (admin) { try { SetSwitchUserHidden(false); } catch { } }
        else note += "\n\nIf \"Switch user\" was hidden, run setup as administrator and uninstall again to bring it back.";

        if (SamePath(self, InstalledExe))
        {
            try { File.Delete(ConfigPath); } catch { }
            note += "\n\nThe folder " + InstallDir + " can be deleted by hand.";
        }
        else
        {
            Thread.Sleep(500);
            try { Directory.Delete(InstallDir, true); } catch { note += "\n\nCould not delete " + InstallDir + " (delete it by hand)."; }
        }
        return note;
    }

    // =====================================================================
    //  KIOSK
    // =====================================================================
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_QUIT = 0x0012;
    private const uint LLKHF_ALTDOWN = 0x20;

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode; public uint scanCode; public uint flags; public uint time; public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam;
        public uint time; public int ptX; public int ptY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint ms, IntPtr fn);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);

    private static HookProc _proc = HookCallback;
    private static IntPtr _hook = IntPtr.Zero;
    private static uint _hookThreadId;
    private static Mutex _mutex;
    private static System.Windows.Forms.Timer _timer;
    private static System.Threading.Timer _updateTimer;
    private static int _checking;
    private static volatile bool _unlockRequested;
    private static bool _dialogOpen;
    private static bool _updatedStart, _healthyWritten;
    private static int _tick;
    private static int _myPid;
    private static DateTime _startedAt;
    private static IntPtr _browserWnd = IntPtr.Zero;
    private static DateTime _nextAttempt = DateTime.MinValue;
    private static string _browser, _procName, _url, _dataDir, _salt, _hash, _stationId, _updateBase, _pubKey, _token;
    private static volatile string _master, _reportUrl, _stagedVersion = "";
    private static string _installedAt = "";
    private static volatile string _nextReportEvent = "started";
    private static System.Threading.Timer _reportTimer;

    private static void RunKiosk(bool updatedStart)
    {
        Directory.CreateDirectory(InstallDir);
        _logPath = Path.Combine(InstallDir, "kiosk.log");
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log("Error (kept running): " + e.Exception); };
        AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log("FATAL: " + e.ExceptionObject); };

        _mutex = new Mutex(false, @"Local\KioskUserSingleInstance");
        bool got;
        try { got = _mutex.WaitOne(updatedStart ? 20000 : 0); }
        catch (AbandonedMutexException) { got = true; }
        if (!got) return;   // already running

        Dictionary<string, string> cfg = ReadConfig();
        if (Signing.Get(cfg, "Browser").Length == 0 || Signing.Get(cfg, "Url").Length == 0 ||
            Signing.Get(cfg, "Salt").Length == 0 || Signing.Get(cfg, "Hash").Length == 0)
        {
            Log("kiosk.cfg missing or incomplete - run setup again");
            MessageBox.Show("KioskUser is not set up. Run the setup again.", "KioskUser");
            return;
        }
        _browser = cfg["Browser"]; _url = cfg["Url"]; _salt = cfg["Salt"]; _hash = cfg["Hash"];
        _stationId = Signing.Get(cfg, "StationId");
        _updateBase = Signing.Get(cfg, "UpdateBase");
        if (_updateBase.Length == 0) _updateBase = DefaultUpdateBase;
        if (!_updateBase.EndsWith("/")) _updateBase += "/";
        _pubKey = EmbeddedPublicKey;
        _master = Signing.Get(cfg, "Master");
        _reportUrl = Signing.Get(cfg, "ReportUrl");
        if (Signing.Get(cfg, "InstalledVersion") != AppVersion)
        {
            SetConfigValue("InstalledVersion", AppVersion);
            SetConfigValue("InstalledAt", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        }
        _installedAt = Signing.Get(ReadConfig(), "InstalledAt");
        _token = Signing.Get(cfg, "GitHubToken");
        _procName = Path.GetFileNameWithoutExtension(_browser);
        _dataDir = Path.Combine(InstallDir, "BrowserData");
        _myPid = Process.GetCurrentProcess().Id;
        _startedAt = DateTime.Now;
        _updatedStart = updatedStart;
        Log("KioskUser " + AppVersion + " started, station=" + _stationId + ", master password=" + (_master.Length > 0 ? "set" : "not set yet"));

        SetUserRestrictions(true);
        SetTaskbarHidden(true);

        // A downloaded update waits here for the next start
        if (!updatedStart && TryApplyStaged()) return;

        SystemEvents.SessionSwitch += OnSessionSwitch;

        Thread hookThread = new Thread(HookThreadMain);
        hookThread.IsBackground = true;
        hookThread.Start();

        _timer = new System.Windows.Forms.Timer();
        _timer.Interval = 500;
        _timer.Tick += OnTick;
        _timer.Start();

        if (_pubKey != null)
            _updateTimer = new System.Threading.Timer(CheckForUpdates, null, 60000, 6 * 3600 * 1000);
        _nextReportEvent = updatedStart ? "updated" : "started";
        _reportTimer = new System.Threading.Timer(delegate { SendReport(null); }, null, 15000, 3600 * 1000);

        EnsureBrowser();
        Application.Run();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SendReport("unlocked");   // after the desktop is back; takes at most 20 s
        Log("Kiosk unlocked and closed");
    }

    // ---------- keyboard hook: own thread, does nothing but filter keys ----------
    private static void HookThreadMain()
    {
        _hookThreadId = GetCurrentThreadId();
        InstallHook();
        SetTimer(IntPtr.Zero, UIntPtr.Zero, 30000, IntPtr.Zero);   // re-arm the hook every 30 s
        MSG msg;
        while (GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_TIMER) { RemoveHook(); InstallHook(); }
        }
        RemoveHook();
    }

    private static void InstallHook()
    {
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) Log("Keyboard hook failed, error " + Marshal.GetLastWin32Error());
    }

    private static void RemoveHook()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }

    private static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0)
            {
                int msg = wParam.ToInt32();
                KBDLLHOOKSTRUCT k = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                if (ShouldBlock(k, msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)) return (IntPtr)1;
            }
        }
        catch { }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static bool Down(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    private static bool ShouldBlock(KBDLLHOOKSTRUCT k, bool isDown)
    {
        Keys key = (Keys)(int)k.vkCode;
        bool ctrl = Down(0x11);
        bool shift = Down(0x10);
        bool alt = (k.flags & LLKHF_ALTDOWN) != 0 || Down(0x12);

        // Unlock combination: Ctrl+Shift+F12
        if (ctrl && shift && !alt && key == Keys.F12)
        {
            if (isDown) _unlockRequested = true;
            return true;
        }

        switch (key)
        {
            case Keys.LWin: case Keys.RWin: case Keys.Apps:
            case Keys.F1: case Keys.F6: case Keys.F7: case Keys.F10: case Keys.F11: case Keys.F12:
            case Keys.BrowserBack: case Keys.BrowserForward: case Keys.BrowserHome:
            case Keys.BrowserSearch: case Keys.BrowserFavorites: case Keys.BrowserRefresh:
            case Keys.LaunchMail: case Keys.LaunchApplication1: case Keys.LaunchApplication2:
            case Keys.SelectMedia:
                return true;
        }

        if (alt)
        {
            if (key == Keys.Tab || key == Keys.Escape || key == Keys.F4 || key == Keys.Space) return true;
            if (!ctrl && (key == Keys.Left || key == Keys.Right || key == Keys.Home ||
                          key == Keys.D || key == Keys.F || key == Keys.E)) return true;
        }

        if (ctrl && !alt)
        {
            if (key == Keys.Escape || key == Keys.Tab || key == Keys.PageUp || key == Keys.PageDown ||
                key == Keys.F4 || key == Keys.F5) return true;
            if (key >= Keys.D1 && key <= Keys.D9) return true;
            if (k.vkCode >= 0x41 && k.vkCode <= 0x5A)
            {
                char c = (char)k.vkCode;
                if ("TNWLHJOPSUDEKGBQM".IndexOf(c) >= 0) return true;   // new tab/window, close, history, downloads, print, save...
                if (shift && "IJCR".IndexOf(c) >= 0) return true;       // DevTools, hard reload
            }
            if (shift && key == Keys.Delete) return true;             // clear browsing data
        }
        return false;
    }

    // ---------- UI thread: unlock prompt, browser watchdog, keep browser in front ----------
    private static void OnTick(object sender, EventArgs e)
    {
        if (_dialogOpen) return;
        if (_unlockRequested)
        {
            _unlockRequested = false;
            if (DateTime.Now >= _nextAttempt) ShowUnlock();
            return;
        }
        _tick++;
        if (_tick % 4 == 0) EnsureBrowser();   // every ~2 s
        SetTaskbarHidden(true);
        KeepBrowserFullScreen();
        KeepBrowserInFront();

        if (_updatedStart && !_healthyWritten && BrowserWindowAlive())
        {
            try { File.WriteAllText(HealthyFlag, "ok"); _healthyWritten = true; } catch { }
        }

        // Install a waiting update at 05:00 if the PC runs overnight
        if (_tick % 120 == 0 && DateTime.Now.Hour == 5 && (DateTime.Now - _startedAt).TotalHours > 1 && File.Exists(StagedManifest))
            TryApplyStaged();
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect)
        {
            Log("Windows session unlocked - restoring kiosk view");
            SetTaskbarHidden(true);
            KeepBrowserFullScreen();
            if (BrowserWindowAlive()) BringToFront(_browserWnd);
        }
    }

    // Makes sure the browser window covers the whole monitor it is on
    private static void KeepBrowserFullScreen()
    {
        if (!BrowserWindowAlive() || IsIconic(_browserWnd)) return;
        RECT r;
        if (!GetWindowRect(_browserWnd, out r)) return;
        Rectangle screen = Screen.FromHandle(_browserWnd).Bounds;
        if (r.Left != screen.Left || r.Top != screen.Top || r.Right != screen.Right || r.Bottom != screen.Bottom)
        {
            // HWND_TOP, SWP_SHOWWINDOW | SWP_NOACTIVATE
            SetWindowPos(_browserWnd, IntPtr.Zero, screen.Left, screen.Top, screen.Width, screen.Height, 0x0040 | 0x0010);
        }
    }

    private static bool BrowserWindowAlive()
    {
        return _browserWnd != IntPtr.Zero && IsWindow(_browserWnd) && IsWindowVisible(_browserWnd);
    }

    private static IntPtr FindBrowserWindow()
    {
        foreach (Process p in Process.GetProcessesByName(_procName))
        {
            try { if (p.MainWindowHandle != IntPtr.Zero) return p.MainWindowHandle; }
            catch { }
            finally { p.Dispose(); }
        }
        return IntPtr.Zero;
    }

    private static void EnsureBrowser()
    {
        if (BrowserWindowAlive()) return;
        _browserWnd = FindBrowserWindow();
        if (_browserWnd != IntPtr.Zero) return;
        if (_tick < 0) return;   // still waiting for the last launch
        try
        {
            string args = "--kiosk \"" + _url + "\" --edge-kiosk-type=fullscreen --no-first-run" +
                          " --user-data-dir=\"" + _dataDir + "\"";
            ProcessStartInfo psi = new ProcessStartInfo(_browser, args);
            psi.UseShellExecute = false;
            Process.Start(psi);
            Log("Browser (re)started: " + _url);
            _tick = -16;   // allow ~8 s for the window to appear
        }
        catch (Exception ex) { Log("Browser start failed: " + ex.Message); }
    }

    private static void CloseBrowser()
    {
        foreach (Process p in Process.GetProcessesByName(_procName))
        {
            try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { }
            finally { p.Dispose(); }
        }
        _browserWnd = IntPtr.Zero;
    }

    private static void BringToFront(IntPtr w)
    {
        if (IsIconic(w)) ShowWindow(w, 9);           // SW_RESTORE
        keybd_event(0x12, 0, 0, UIntPtr.Zero);       // Alt tap lets a background app take focus
        keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(w);
    }

    private static void KeepBrowserInFront()
    {
        if (!BrowserWindowAlive()) return;
        IntPtr fg = GetForegroundWindow();
        if (fg == _browserWnd) return;
        uint fgPid, brPid;
        GetWindowThreadProcessId(fg, out fgPid);
        GetWindowThreadProcessId(_browserWnd, out brPid);
        if (fgPid == brPid || fgPid == (uint)_myPid) return;   // browser popup or our own dialog
        BringToFront(_browserWnd);
    }

    // =====================================================================
    //  UPDATES
    // =====================================================================
    private static long StagedSerial()
    {
        try
        {
            if (!File.Exists(StagedManifest)) return 0;
            return ParseLong(Signing.Get(Signing.ParseKv(File.ReadAllText(StagedManifest)), "Serial"));
        }
        catch { return 0; }
    }

    private static void ClearStaged()
    {
        foreach (string f in new string[] { StagedManifest, StagedSig, StagedExe })
        {
            try { File.Delete(f); } catch { }
        }
    }

    // Background thread: download, verify and stage. Nothing is installed here.
    private static void CheckForUpdates(object state)
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            byte[] manifest = Download(_updateBase + "stable/manifest.txt");
            string sig = Encoding.ASCII.GetString(Download(_updateBase + "stable/manifest.sig")).Trim();
            if (!Signing.Verify(manifest, sig, _pubKey)) { Log("Update check: signature not valid - ignored"); return; }

            Dictionary<string, string> m = Signing.ParseKv(Encoding.UTF8.GetString(manifest));
            if (!Signing.Get(m, "Type").Equals("Release", StringComparison.OrdinalIgnoreCase)) return;
            long serial = ParseLong(Signing.Get(m, "Serial"));
            long last = ParseLong(Signing.Get(ReadConfig(), "LastSerial"));
            // Master password and report address take effect at once. For the release already applied
            // (serial == last, e.g. applied by an older version that did not know them) they are saved too.
            if (serial >= last) ApplyLiveSettings(m, serial, serial == last);
            if (serial <= last || serial <= StagedSerial()) { SendReport("online"); return; }   // nothing new

            Directory.CreateDirectory(UpdateDir);
            string version = Signing.Get(m, "Version");
            if (Signing.IsNewer(version, AppVersion))
            {
                byte[] exe = Download(_updateBase + "stable/KioskUser.exe");
                if (Signing.Sha256Hex(exe) != Signing.Get(m, "ExeSha256").ToLowerInvariant())
                { Log("Update check: program file does not match the signed checksum - ignored"); return; }
                File.WriteAllBytes(StagedExe, exe);
            }
            else
            {
                try { File.Delete(StagedExe); } catch { }
            }
            File.WriteAllText(StagedSig, sig);
            File.WriteAllBytes(StagedManifest, manifest);   // written last: marks the stage complete
            if (Signing.IsNewer(version, AppVersion)) _stagedVersion = version;
            Log("Update downloaded: serial " + serial + ", version " + version +
                (Signing.Get(m, "Url").Length > 0 ? ", website " + Signing.Get(m, "Url") : "") + " - installs at next start or 05:00");
            SendReport("downloaded");
        }
        catch (Exception ex) { Log("Update check failed: " + ex.Message); }
        finally { Interlocked.Exchange(ref _checking, 0); }
    }

    private static void ApplyLiveSettings(Dictionary<string, string> m, long serial, bool persist)
    {
        string newMaster = Signing.Get(m, "Master");
        if (newMaster.Length > 0 && newMaster != _master)
        {
            _master = newMaster;
            if (persist) SetConfigValue("Master", newMaster);
            Log("Master password updated by release " + serial);
        }
        string newReport = Signing.Get(m, "ReportUrl");
        if (newReport.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && newReport != _reportUrl)
        {
            _reportUrl = newReport;
            if (persist) SetConfigValue("ReportUrl", newReport);
            Log("Status reporting address updated by release " + serial);
        }
    }

    // ---------- status report to the supplier (Azure Table, insert-or-replace one row per station) ----------
    private static string JsonString(string v)
    {
        StringBuilder sb = new StringBuilder("\"");
        foreach (char c in v ?? "")
        {
            if (c == '"' || c == '\\') { sb.Append('\\'); sb.Append(c); }
            else if (c < ' ') sb.Append("\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    public static string EntityUrl(string reportUrl, string stationId)
    {
        int q = reportUrl.IndexOf('?');
        string baseUrl = q < 0 ? reportUrl : reportUrl.Substring(0, q);
        string query = q < 0 ? "" : reportUrl.Substring(q);
        if (baseUrl.EndsWith("/stations", StringComparison.OrdinalIgnoreCase)) baseUrl = baseUrl.Substring(0, baseUrl.Length - "stations".Length);
        if (!baseUrl.EndsWith("/")) baseUrl += "/";
        return baseUrl + "stations(PartitionKey='station',RowKey='" + Uri.EscapeDataString(stationId) + "')" + query;
    }

    public static string ReportJson(string evt)
    {
        string[][] f = {
            new string[] { "Computer", Environment.MachineName },
            new string[] { "Version", AppVersion },
            new string[] { "Downloaded", _stagedVersion },
            new string[] { "Event", evt },
            new string[] { "LastSeen", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) },
            new string[] { "InstalledAt", _installedAt },
            new string[] { "Website", _url },
            new string[] { "MasterSet", string.IsNullOrEmpty(_master) ? "no" : "yes" },
            new string[] { "Windows", Environment.OSVersion.VersionString }
        };
        StringBuilder sb = new StringBuilder("{");
        for (int i = 0; i < f.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(JsonString(f[i][0])).Append(':').Append(JsonString(f[i][1]));
        }
        return sb.Append('}').ToString();
    }

    // evt == null: the event waiting to be reported (started / updated), then "online"
    private static void SendReport(string evt)
    {
        string url = _reportUrl;
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(_stationId)) return;
        if (evt == null) { evt = _nextReportEvent; _nextReportEvent = "online"; }
        try
        {
            byte[] body = Encoding.UTF8.GetBytes(ReportJson(evt));
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(EntityUrl(url, _stationId));
            req.Method = "PUT";   // insert or replace
            req.ContentType = "application/json";
            req.Accept = "application/json;odata=nometadata";
            req.Headers["x-ms-version"] = "2019-02-02";
            req.Headers["DataServiceVersion"] = "3.0;NetFx";
            req.Headers["MaxDataServiceVersion"] = "3.0;NetFx";
            req.Timeout = 20000;
            req.ContentLength = body.Length;
            using (Stream st = req.GetRequestStream()) st.Write(body, 0, body.Length);
            using (WebResponse resp = req.GetResponse()) { }
        }
        catch (Exception ex) { Log("Status report failed (" + evt + "): " + ex.Message); }
    }

    // UI thread. Applies settings from a staged, verified manifest; hands over to a new program version if there is one.
    // Returns true only if this process handed over (and is exiting).
    private static bool TryApplyStaged()
    {
        try
        {
            if (!File.Exists(StagedManifest) || !File.Exists(StagedSig)) return false;
            byte[] mb = File.ReadAllBytes(StagedManifest);
            string sig = File.ReadAllText(StagedSig).Trim();
            if (_pubKey == null || !Signing.Verify(mb, sig, _pubKey)) { Log("Staged update not valid - removed"); ClearStaged(); return false; }

            Dictionary<string, string> m = Signing.ParseKv(Encoding.UTF8.GetString(mb));
            long serial = ParseLong(Signing.Get(m, "Serial"));
            Monitor.Enter(_cfgLock);
            bool urlChanged = false;
            try
            {
            Dictionary<string, string> cfg = ReadConfig();
            if (serial <= ParseLong(Signing.Get(cfg, "LastSerial"))) { ClearStaged(); return false; }

            string newUrl = Signing.Get(m, "Url");
            if (newUrl.Length > 0 && newUrl != _url)
            {
                Uri u;
                if (Uri.TryCreate(newUrl, UriKind.Absolute, out u) && (u.Scheme == "http" || u.Scheme == "https"))
                { cfg["Url"] = newUrl; _url = newUrl; urlChanged = true; Log("Website changed by update to " + newUrl); }
            }
            string newBase = Signing.Get(m, "UpdateBase");
            if (newBase.Length > 0 && newBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            { cfg["UpdateBase"] = newBase; _updateBase = newBase.EndsWith("/") ? newBase : newBase + "/"; }
            string masterFromRelease = Signing.Get(m, "Master");
            if (masterFromRelease.Length > 0) { cfg["Master"] = masterFromRelease; _master = masterFromRelease; }
            string reportFromRelease = Signing.Get(m, "ReportUrl");
            if (reportFromRelease.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { cfg["ReportUrl"] = reportFromRelease; _reportUrl = reportFromRelease; }
            string newToken = Signing.Get(m, "Token");
            if (newToken.Length > 0 && newToken != _token) { cfg["GitHubToken"] = newToken; _token = newToken; Log("Repository access token replaced by update"); }
            cfg["LastSerial"] = serial.ToString(CultureInfo.InvariantCulture);
            WriteConfig(cfg);
            }
            finally { Monitor.Exit(_cfgLock); }

            string version = Signing.Get(m, "Version");
            bool exeReady = Signing.IsNewer(version, AppVersion) && File.Exists(StagedExe) &&
                            Signing.Sha256Hex(File.ReadAllBytes(StagedExe)) == Signing.Get(m, "ExeSha256").ToLowerInvariant();
            if (exeReady)
            {
                try { File.Delete(StagedManifest); File.Delete(StagedSig); } catch { }
                HandOver(version);   // does not return
                return true;
            }
            ClearStaged();
            if (urlChanged) CloseBrowser();   // watchdog reopens it on the new website
            return false;
        }
        catch (Exception ex) { Log("Applying update failed: " + ex.Message); ClearStaged(); return false; }
    }

    // Swap the program file, start the new version, and roll back if it does not come up within 90 s.
    private static void HandOver(string version)
    {
        Log("Installing update " + version);
        if (_timer != null) _timer.Stop();
        if (_updateTimer != null) _updateTimer.Dispose();
        if (_reportTimer != null) _reportTimer.Dispose();
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        try { File.Delete(HealthyFlag); } catch { }

        bool swapped = false;
        try
        {
            if (File.Exists(BackupExe)) File.Delete(BackupExe);
            File.Move(InstalledExe, BackupExe);     // a running exe can be renamed
            File.Move(StagedExe, InstalledExe);
            swapped = true;
        }
        catch (Exception ex)
        {
            Log("Update swap failed: " + ex.Message);
            try { if (!File.Exists(InstalledExe) && File.Exists(BackupExe)) File.Move(BackupExe, InstalledExe); } catch { }
        }

        try { _mutex.ReleaseMutex(); } catch { }
        Process p = null;
        try { p = Process.Start(InstalledExe, "/updated"); } catch (Exception ex) { Log("Starting new version failed: " + ex.Message); }

        if (swapped && p != null)
        {
            DateTime until = DateTime.Now.AddSeconds(90);
            while (DateTime.Now < until)
            {
                if (File.Exists(HealthyFlag)) { Log("Update " + version + " is running"); Environment.Exit(0); }
                if (p.HasExited) break;
                Thread.Sleep(1000);
            }
            Log("Update " + version + " did not start correctly - rolling back to " + AppVersion);
            try { if (!p.HasExited) p.Kill(); p.WaitForExit(5000); } catch { }
            try
            {
                if (File.Exists(InstalledExe)) File.Delete(InstalledExe);
                File.Move(BackupExe, InstalledExe);
            }
            catch (Exception ex) { Log("Rollback failed: " + ex.Message); }
            try { Process.Start(InstalledExe, "/updated"); } catch { }
        }
        else if (p == null && File.Exists(InstalledExe))
        {
            try { Process.Start(InstalledExe, "/updated"); } catch { }
        }
        Environment.Exit(0);
    }

    // =====================================================================
    //  UNLOCK AND RECOVERY
    // =====================================================================
    private static void ShowUnlock()
    {
        _dialogOpen = true;
        bool ok = false, forgot = false, masterUsed = false;
        try
        {
            using (Form f = new Form())
            {
                f.Text = "Unlock kiosk";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.TopMost = true; f.MinimizeBox = false; f.MaximizeBox = false; f.ShowInTaskbar = false;
                f.ClientSize = new Size(300, 136);

                Label l = new Label(); l.Text = "Password:"; l.SetBounds(12, 12, 276, 20);
                TextBox t = new TextBox(); t.UseSystemPasswordChar = true; t.SetBounds(12, 36, 276, 24);
                Button bOk = new Button(); bOk.Text = "Unlock"; bOk.DialogResult = DialogResult.OK; bOk.SetBounds(132, 72, 75, 26);
                Button bCancel = new Button(); bCancel.Text = "Cancel"; bCancel.DialogResult = DialogResult.Cancel; bCancel.SetBounds(213, 72, 75, 26);
                f.Controls.AddRange(new Control[] { l, t, bOk, bCancel });
                if (_stationId.Length > 0)
                {
                    LinkLabel lnk = new LinkLabel(); lnk.Text = "Forgot password?"; lnk.SetBounds(12, 110, 140, 20);
                    lnk.LinkClicked += delegate { forgot = true; f.DialogResult = DialogResult.Abort; };
                    f.Controls.Add(lnk);
                }
                Label st = new Label(); st.Text = "Station " + _stationId; st.ForeColor = SystemColors.GrayText;
                st.TextAlign = ContentAlignment.MiddleRight; st.SetBounds(150, 110, 138, 20);
                f.Controls.Add(st);
                f.AcceptButton = bOk; f.CancelButton = bCancel;
                f.Shown += delegate { BringToFront(f.Handle); t.Focus(); };

                // Close the prompt by itself after 30 s so it cannot be left open
                System.Windows.Forms.Timer close = new System.Windows.Forms.Timer();
                close.Interval = 30000;
                close.Tick += delegate { close.Stop(); f.DialogResult = DialogResult.Cancel; };
                close.Start();

                if (f.ShowDialog() == DialogResult.OK)
                {
                    ok = HashPassword(_salt, t.Text) == _hash;
                    if (!ok && !string.IsNullOrEmpty(_master) && Signing.VerifyMaster(t.Text, _master)) { ok = true; masterUsed = true; }
                    if (!ok) { _nextAttempt = DateTime.Now.AddSeconds(5); Log("Wrong unlock password"); }
                }
                close.Stop(); close.Dispose();
            }
        }
        finally { _dialogOpen = false; }

        if (masterUsed)
        {
            Log("Unlocked with the master password - opening setup to set a new station password");
            try { Process.Start(InstalledExe, "/setup"); } catch { }
            Unlock();
        }
        else if (ok) Unlock();
        else if (forgot) ShowRecovery();
    }

    // Waits for a signed approval for this station: <UpdateBase>unlock/<StationId>.txt + .sig
    private static void ShowRecovery()
    {
        _dialogOpen = true;
        bool approved = false;
        Log("Password recovery started");
        try
        {
            using (Form f = new Form())
            {
                f.Text = "Forgot password";
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterScreen;
                f.TopMost = true; f.MinimizeBox = false; f.MaximizeBox = false; f.ShowInTaskbar = false;
                f.ClientSize = new Size(340, 210);

                Label l1 = new Label(); l1.Text = "Call your supplier and give this Station ID:"; l1.SetBounds(12, 12, 316, 20);
                Label id = new Label(); id.Text = _stationId; id.Font = new Font("Consolas", 24f, FontStyle.Bold);
                id.TextAlign = ContentAlignment.MiddleCenter; id.SetBounds(12, 36, 316, 50);
                Label l2 = new Label(); l2.Text = "Keep this window open. It unlocks by itself when the supplier approves.";
                l2.SetBounds(12, 94, 316, 36);
                Label status = new Label(); status.Text = "Waiting for approval..."; status.ForeColor = SystemColors.GrayText; status.SetBounds(12, 134, 316, 20);
                Button bCancel = new Button(); bCancel.Text = "Cancel"; bCancel.DialogResult = DialogResult.Cancel; bCancel.SetBounds(253, 170, 75, 26);
                f.Controls.AddRange(new Control[] { l1, id, l2, status, bCancel });
                f.CancelButton = bCancel;
                f.Shown += delegate { BringToFront(f.Handle); };

                string baseUrl = _updateBase + "unlock/" + _stationId;
                bool busy = false;
                DateTime giveUp = DateTime.Now.AddMinutes(30);
                System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer();
                poll.Interval = 30000;
                EventHandler check = null;
                check = delegate
                {
                    if (busy) return;
                    if (DateTime.Now > giveUp) { poll.Stop(); f.DialogResult = DialogResult.Cancel; return; }
                    busy = true;
                    status.Text = "Checking for approval...";
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        bool good = false; string msg;
                        try
                        {
                            byte[] tok = Download(baseUrl + ".txt");
                            string sig = Encoding.ASCII.GetString(Download(baseUrl + ".sig")).Trim();
                            good = CheckUnlockToken(tok, sig, out msg);
                        }
                        catch (WebException) { msg = "Not approved yet - checking again in 30 s"; }
                        catch (Exception ex) { msg = "Check failed: " + ex.Message; }
                        try
                        {
                            f.BeginInvoke((MethodInvoker)delegate
                            {
                                busy = false;
                                status.Text = msg;
                                if (good) { approved = true; poll.Stop(); f.DialogResult = DialogResult.OK; }
                            });
                        }
                        catch { }
                    });
                };
                poll.Tick += check;
                f.Shown += delegate { check(null, EventArgs.Empty); poll.Start(); };
                f.ShowDialog();
                poll.Stop(); poll.Dispose();
            }
        }
        finally { _dialogOpen = false; }

        if (approved)
        {
            Log("Unlocked by supplier approval - opening setup to set a new password");
            try { Process.Start(InstalledExe, "/setup"); } catch { }
            Unlock();
        }
    }

    private static bool CheckUnlockToken(byte[] token, string sig, out string msg)
    {
        msg = "Approval not valid - checking again in 30 s";
        if (_pubKey == null || !Signing.Verify(token, sig, _pubKey)) return false;
        Dictionary<string, string> t = Signing.ParseKv(Encoding.UTF8.GetString(token));
        if (!Signing.Get(t, "Type").Equals("Unlock", StringComparison.OrdinalIgnoreCase)) return false;
        if (!Signing.Get(t, "Station").Equals(_stationId, StringComparison.OrdinalIgnoreCase)) return false;
        DateTime exp;
        if (!DateTime.TryParse(Signing.Get(t, "Expires"), CultureInfo.InvariantCulture,
                               DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out exp)) return false;
        if (exp < DateTime.UtcNow) { msg = "Approval has expired - ask the supplier for a new one"; return false; }
        if (exp > DateTime.UtcNow.AddDays(8)) return false;
        string nonce = Signing.Get(t, "Nonce");
        lock (_cfgLock)
        {
            Dictionary<string, string> cfg = ReadConfig();
            string used = Signing.Get(cfg, "UsedNonces");
            if (nonce.Length == 0 || ("," + used + ",").Contains("," + nonce + ","))
            { msg = "Approval was already used - ask the supplier for a new one"; return false; }
            cfg["UsedNonces"] = used.Length == 0 ? nonce : used + "," + nonce;
            WriteConfig(cfg);
        }
        msg = "Approved";
        return true;
    }

    private static void Unlock()
    {
        _timer.Stop();
        if (_updateTimer != null) _updateTimer.Dispose();
        if (_reportTimer != null) _reportTimer.Dispose();
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        SetUserRestrictions(false);
        SetTaskbarHidden(false);
        CloseBrowser();
        Application.ExitThread();
    }
}
