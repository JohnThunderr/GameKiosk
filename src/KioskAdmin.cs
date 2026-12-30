// KioskAdmin - the supplier's program for GameKiosk (office PC only).
//   Stations       : every station's reported version, downloads and last contact (Azure Table)
//   Unlock station : approve a forgotten password for one station (one-time, expiring)
//   Publish        : publish a new KioskUser version, or change the website / master password
//   Settings       : GitHub repository + access token, signing key file
// Everything is signed with the private key and uploaded to GitHub in one commit.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("KioskAdmin")]
[assembly: AssemblyProduct("GameKiosk")]
[assembly: AssemblyVersion("1.0.3.0")]

public static class KioskAdmin
{
    private const string DefaultRepo = "JohnThunderr/GameKiosk";
    private const string DefaultBranch = "main";
    private const string DefaultWebsite = "https://nfsu2.xyz";

    private static string SettingsDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KioskAdmin"); } }
    private static string SettingsPath { get { return Path.Combine(SettingsDir, "settings.cfg"); } }
    private static string ExeDir { get { return Path.GetDirectoryName(Path.GetFullPath(Assembly.GetExecutingAssembly().Location)); } }

    private static Dictionary<string, string> _settings;
    private static Form _form;
    private static TextBox _log;
    private static List<Control> _actions = new List<Control>();

    [STAThread]
    public static void Main()
    {
        try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2
        Application.EnableVisualStyles();
        LoadSettings();
        BuildForm();
        Application.Run(_form);
    }

    // ------------------------------------------------------------------ settings
    private static void LoadSettings()
    {
        _settings = File.Exists(SettingsPath) ? Signing.ParseKv(File.ReadAllText(SettingsPath))
                                              : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (S("Repo").Length == 0) _settings["Repo"] = DefaultRepo;
        if (S("Branch").Length == 0) _settings["Branch"] = DefaultBranch;
        if (S("Website").Length == 0) _settings["Website"] = DefaultWebsite;
        if (S("KeyFile").Length == 0) _settings["KeyFile"] = Path.Combine(ExeDir, "kioskadmin-private.xml");
    }

    private static string S(string key) { return Signing.Get(_settings, key); }

    private static void SaveSettings()
    {
        Directory.CreateDirectory(SettingsDir);
        List<string> lines = new List<string>();
        foreach (KeyValuePair<string, string> kv in _settings) lines.Add(kv.Key + "=" + kv.Value);
        File.WriteAllLines(SettingsPath, lines.ToArray(), Signing.Utf8NoBom);
    }

    // The GitHub token is stored encrypted for this Windows user (DPAPI)
    private static string GetToken()
    {
        string enc = S("Token");
        if (enc.Length == 0) return "";
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(enc), null, DataProtectionScope.CurrentUser)); }
        catch { return ""; }
    }

    private static void SetToken(string token)
    {
        _settings["Token"] = token.Length == 0 ? "" :
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
        SaveSettings();
    }

    private static string PrivateKey()
    {
        string path = S("KeyFile");
        if (!File.Exists(path)) throw new Exception("Signing key not found: " + path + "\nSet it on the Settings tab.");
        string xml = File.ReadAllText(path);
        if (!xml.Contains("<D>")) throw new Exception("The selected key file is not a private key: " + path);
        return xml;
    }

    // ------------------------------------------------------------------ form
    private static Label L(string text, int x, int y, int w)
    {
        Label l = new Label(); l.Text = text; l.SetBounds(x, y, w, 18); return l;
    }

    private static TextBox T(int x, int y, int w, string text, bool password)
    {
        TextBox t = new TextBox(); t.SetBounds(x, y, w, 24); t.Text = text; t.UseSystemPasswordChar = password; return t;
    }

    private static Button B(string text, int x, int y, int w)
    {
        Button b = new Button(); b.Text = text; b.SetBounds(x, y, w, 30); return b;
    }

    private static void BuildForm()
    {
        _form = new Form();
        _form.Text = "KioskAdmin - GameKiosk";
        _form.StartPosition = FormStartPosition.CenterScreen;
        _form.FormBorderStyle = FormBorderStyle.FixedSingle;
        _form.MaximizeBox = false;
        _form.ClientSize = new Size(610, 620);
        _form.Font = new Font("Segoe UI", 9f);

        TabControl tabs = new TabControl();
        tabs.SetBounds(10, 10, 590, 400);
        tabs.TabPages.Add(StationsTab(tabs));
        tabs.TabPages.Add(UnlockTab());
        tabs.TabPages.Add(PublishTab());
        tabs.TabPages.Add(SettingsTab());
        _form.Controls.Add(tabs);

        _form.Controls.Add(L("Activity", 12, 416, 200));
        _log = new TextBox();
        _log.Multiline = true; _log.ReadOnly = true; _log.ScrollBars = ScrollBars.Vertical;
        _log.SetBounds(10, 436, 590, 174);
        _form.Controls.Add(_log);

        if (GetToken().Length == 0 || !File.Exists(S("KeyFile")))
        {
            tabs.SelectedIndex = 3;
            Log("First start: enter the GitHub token and select the signing key on the Settings tab.");
        }
    }

    private static TabPage StationsTab(TabControl tabs)
    {
        TabPage p = new TabPage("Stations");
        ListView lv = new ListView();
        lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true; lv.MultiSelect = false; lv.HideSelection = false;
        lv.SetBounds(8, 8, 566, 284);
        string[] cols = { "Station", "Computer", "Version", "Downloaded", "Last seen", "Website", "Master" };
        int[] widths = { 70, 105, 58, 78, 120, 90, 50 };
        for (int i = 0; i < cols.Length; i++) lv.Columns.Add(cols[i], widths[i]);
        p.Controls.Add(lv);

        Button refresh = B("Refresh", 8, 300, 110);
        Button unlock = B("Unlock selected", 128, 300, 140);
        Button remove = B("Remove selected", 278, 300, 140);
        p.Controls.Add(refresh); p.Controls.Add(unlock); p.Controls.Add(remove);
        Label legend = L("", 8, 336, 566); legend.ForeColor = SystemColors.GrayText;
        p.Controls.Add(legend);

        MethodInvoker load = delegate
        {
            RunTask("Loading stations", delegate
            {
                List<Dictionary<string, object>> rows = StationTable.List(ListUrlOrThrow());
                rows.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b) { return string.Compare(V(a, "RowKey"), V(b, "RowKey"), StringComparison.Ordinal); });
                string latest = S("PublishedVersion");
                _form.BeginInvoke((MethodInvoker)delegate
                {
                    lv.BeginUpdate();
                    lv.Items.Clear();
                    int offline = 0, behind = 0;
                    foreach (Dictionary<string, object> r in rows)
                    {
                        DateTime seen;
                        bool hasSeen = DateTime.TryParse(V(r, "LastSeen"), CultureInfo.InvariantCulture,
                                                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out seen);
                        string seenText = hasSeen ? seen.ToLocalTime().ToString("dd.MM HH:mm") + " (" + Ago(DateTime.UtcNow - seen) + ")" : "";
                        ListViewItem it = new ListViewItem(new string[] {
                            V(r, "RowKey"), V(r, "Computer"), V(r, "Version"), V(r, "Downloaded"), seenText, V(r, "Website"), V(r, "MasterSet") });
                        it.ToolTipText = "Event: " + V(r, "Event") + "  Installed: " + V(r, "InstalledAt") + "  " + V(r, "Windows");
                        if (latest.Length > 0 && Signing.IsNewer(latest, V(r, "Version"))) { it.BackColor = Color.FromArgb(255, 235, 205); behind++; }
                        if (!hasSeen || (DateTime.UtcNow - seen).TotalHours > 3) { it.ForeColor = Color.Gray; offline++; }
                        lv.Items.Add(it);
                    }
                    lv.EndUpdate();
                    lv.ShowItemToolTips = true;
                    legend.Text = rows.Count + " station(s)" + (latest.Length > 0 ? ", latest published " + latest : "") +
                                  ".  Orange = older version (" + behind + ").  Gray = not seen for 3 h (" + offline + ").";
                });
                Log("Loaded " + rows.Count + " station(s).");
            });
        };

        refresh.Click += delegate { load(); };
        tabs.SelectedIndexChanged += delegate { if (tabs.SelectedTab == p && S("ListUrl").Length > 0) load(); };
        unlock.Click += delegate
        {
            if (lv.SelectedItems.Count == 0) { MessageBox.Show(_form, "Select a station first.", "KioskAdmin"); return; }
            string id = lv.SelectedItems[0].Text;
            if (MessageBox.Show(_form, "Approve an unlock for station " + id + " (" + lv.SelectedItems[0].SubItems[1].Text + ")?\n\n" +
                                "Staff must have the \"Forgot password\" window open on that station.",
                                "KioskAdmin", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            RunTask("Approving unlock for station " + id, delegate { ApproveUnlock(id, 24); });
        };
        remove.Click += delegate
        {
            if (lv.SelectedItems.Count == 0) { MessageBox.Show(_form, "Select a station first.", "KioskAdmin"); return; }
            string id = lv.SelectedItems[0].Text;
            if (MessageBox.Show(_form, "Remove station " + id + " from the list?\n\nIf it is still running, it appears again at its next report.",
                                "KioskAdmin", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            RunTask("Removing station " + id, delegate { StationTable.Delete(ListUrlOrThrow(), id); Log("Removed " + id + ". Click Refresh."); });
        };
        _actions.Add(refresh); _actions.Add(unlock); _actions.Add(remove);
        if (S("ListUrl").Length > 0) _form.Shown += delegate { load(); };
        return p;
    }

    private static string ListUrlOrThrow()
    {
        string u = S("ListUrl");
        if (u.Length == 0) throw new Exception("No station list address. Enter the Azure Table SAS URL (Read, Delete) on the Settings tab.");
        return u;
    }

    private static string V(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) && v != null ? v.ToString() : ""; }

    private static string Ago(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return "now";
        if (t.TotalHours < 1) return (int)t.TotalMinutes + " min ago";
        if (t.TotalDays < 1) return (int)t.TotalHours + " h ago";
        return (int)t.TotalDays + " d ago";
    }

    private static TabPage UnlockTab()
    {
        TabPage p = new TabPage("Unlock station");
        p.Controls.Add(L("Staff press Ctrl+Shift+F12, click \"Forgot password?\" and read you the Station ID.", 14, 14, 500));
        p.Controls.Add(L("Station ID", 14, 48, 200));
        TextBox id = T(14, 68, 160, "", false);
        id.CharacterCasing = CharacterCasing.Upper; id.MaxLength = 6;
        id.Font = new Font("Consolas", 14f, FontStyle.Bold); id.Height = 32;
        p.Controls.Add(id);

        p.Controls.Add(L("Approval valid for (hours)", 200, 48, 200));
        NumericUpDown hours = new NumericUpDown();
        hours.Minimum = 1; hours.Maximum = 168; hours.Value = 24; hours.SetBounds(200, 72, 80, 24);
        p.Controls.Add(hours);

        Button approve = B("Approve unlock", 14, 116, 160);
        p.Controls.Add(approve);
        p.Controls.Add(L("The station unlocks within about 5 minutes and opens setup for a new password.", 14, 156, 500));
        p.Controls.Add(L("Each approval works once, for this station only.", 14, 176, 500));

        Button cleanup = B("Remove old approvals", 14, 220, 160);
        p.Controls.Add(cleanup);
        p.Controls.Add(L("Deletes all approval files from GitHub (used or not).", 184, 227, 330));

        approve.Click += delegate
        {
            string station = id.Text.Trim().ToUpperInvariant();
            if (station.Length != 6) { MessageBox.Show(_form, "The Station ID has 6 characters.", "KioskAdmin"); return; }
            int h = (int)hours.Value;
            RunTask("Approving unlock for station " + station, delegate { ApproveUnlock(station, h); });
        };
        cleanup.Click += delegate
        {
            if (MessageBox.Show(_form, "Delete all unlock approvals from GitHub?", "KioskAdmin", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            RunTask("Removing old approvals", RemoveApprovals);
        };
        _actions.Add(approve); _actions.Add(cleanup);
        return p;
    }

    private static TabPage PublishTab()
    {
        TabPage p = new TabPage("Publish");
        p.Controls.Add(L("Website shown on all stations", 14, 14, 300));
        TextBox web = T(14, 34, 500, S("Website"), false);
        p.Controls.Add(web);

        CheckBox changeMaster = new CheckBox(); changeMaster.Text = "Change the master password"; changeMaster.SetBounds(14, 70, 300, 22);
        p.Controls.Add(changeMaster);
        p.Controls.Add(L("New master password (at least 8 characters)", 30, 96, 260));
        TextBox m1 = T(30, 116, 230, "", true);
        p.Controls.Add(L("Repeat", 280, 96, 200));
        TextBox m2 = T(280, 116, 234, "", true);
        p.Controls.Add(m1); p.Controls.Add(m2);
        m1.Enabled = m2.Enabled = false;
        changeMaster.CheckedChanged += delegate { m1.Enabled = m2.Enabled = changeMaster.Checked; };
        Label mState = L(S("Master").Length > 0 ? "A master password is set." : "No master password set yet.", 30, 144, 400);
        mState.ForeColor = SystemColors.GrayText;
        p.Controls.Add(mState);

        p.Controls.Add(L("New KioskUser.exe (only for a new program version)", 14, 176, 400));
        TextBox exe = T(14, 196, 410, "", false);
        Button browse = B("Browse...", 430, 193, 84);
        p.Controls.Add(exe); p.Controls.Add(browse);
        Label ver = L("", 14, 222, 500); ver.ForeColor = SystemColors.GrayText;
        p.Controls.Add(ver);

        Button pubSettings = B("Publish settings only", 14, 252, 240);
        Button pubVersion = B("Publish new version", 274, 252, 240);
        p.Controls.Add(L("Settings = website, master password and the status-report address (Settings tab).", 14, 290, 520));
        p.Controls.Add(pubSettings); p.Controls.Add(pubVersion);

        browse.Click += delegate
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "KioskUser.exe|KioskUser.exe|Programs (*.exe)|*.exe";
                if (d.ShowDialog(_form) == DialogResult.OK) exe.Text = d.FileName;
            }
        };
        exe.TextChanged += delegate
        {
            try { ver.Text = File.Exists(exe.Text) ? "Version " + ExeVersion(exe.Text) : ""; }
            catch { ver.Text = "Not a KioskUser program"; }
        };

        EventHandler publish = null;
        publish = delegate(object sender, EventArgs e)
        {
            bool withExe = sender == pubVersion;
            string website = web.Text.Trim();
            Uri u;
            if (!Uri.TryCreate(website, UriKind.Absolute, out u) || (u.Scheme != "http" && u.Scheme != "https"))
            { MessageBox.Show(_form, "Enter a full web address, e.g. https://nfsu2.xyz", "KioskAdmin"); return; }
            string master = S("Master");
            if (changeMaster.Checked)
            {
                if (m1.Text.Length < 8) { MessageBox.Show(_form, "Use at least 8 characters for the master password.", "KioskAdmin"); return; }
                if (m1.Text != m2.Text) { MessageBox.Show(_form, "The master passwords do not match.", "KioskAdmin"); return; }
                master = Signing.MakeMaster(m1.Text);
            }
            string exePath = exe.Text.Trim();
            if (withExe && !File.Exists(exePath)) { MessageBox.Show(_form, "Select the new KioskUser.exe first.", "KioskAdmin"); return; }

            string what = withExe ? "version " + ExeVersion(exePath) : "settings (website, master password, reporting)";
            if (MessageBox.Show(_form, "Publish " + what + " to all stations?\n\nWebsite: " + website +
                                (changeMaster.Checked ? "\nMaster password: changed" : ""),
                                "KioskAdmin", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            RunTask("Publishing " + what, delegate
            {
                Publish(withExe ? exePath : null, website, master);
                _settings["Website"] = website;
                _settings["Master"] = master;
                SaveSettings();
                _form.BeginInvoke((MethodInvoker)delegate
                {
                    m1.Text = ""; m2.Text = ""; changeMaster.Checked = false;
                    mState.Text = master.Length > 0 ? "A master password is set." : "No master password set yet.";
                });
            });
        };
        pubSettings.Click += publish;
        pubVersion.Click += publish;
        _actions.Add(pubSettings); _actions.Add(pubVersion);
        return p;
    }

    private static TabPage SettingsTab()
    {
        TabPage p = new TabPage("Settings");
        p.Controls.Add(L("GitHub repository (owner/name)", 14, 14, 250));
        TextBox repo = T(14, 34, 250, S("Repo"), false);
        p.Controls.Add(L("Branch", 280, 14, 100));
        TextBox branch = T(280, 34, 100, S("Branch"), false);
        p.Controls.Add(repo); p.Controls.Add(branch);

        p.Controls.Add(L("GitHub access token (fine-grained: this repository, Contents read and write)", 14, 68, 500));
        TextBox token = T(14, 88, 366, GetToken().Length > 0 ? "********" : "", true);
        Button test = B("Save and test", 390, 85, 124);
        p.Controls.Add(token); p.Controls.Add(test);
        token.Enter += delegate { if (token.Text == "********") token.Text = ""; };

        p.Controls.Add(L("Signing key file (kioskadmin-private.xml)", 14, 130, 400));
        TextBox key = T(14, 150, 366, S("KeyFile"), false);
        Button browse = B("Browse...", 390, 147, 124);
        p.Controls.Add(key); p.Controls.Add(browse);
        Label keyState = L("", 14, 176, 500);
        p.Controls.Add(keyState);
        MethodInvoker refreshKey = delegate
        {
            bool ok = File.Exists(key.Text) && File.ReadAllText(key.Text).Contains("<D>");
            keyState.Text = ok ? "Key found." : "Key not found - select your existing kioskadmin-private.xml.";
            keyState.ForeColor = ok ? SystemColors.GrayText : Color.Firebrick;
        };
        refreshKey();

        p.Controls.Add(L("Keep one offline copy of the key file (USB stick). Never upload or share it.", 14, 204, 500));

        Button newKey = B("Create new key...", 14, 228, 150);
        p.Controls.Add(newKey);
        p.Controls.Add(L("Only if the key is lost. Stations must then be reinstalled.", 174, 235, 360));

        p.Controls.Add(L("Station reports - Azure Table SAS URL for stations (permissions: Add, Update)", 14, 268, 560));
        TextBox repW = T(14, 288, 560, S("ReportUrl"), false);
        p.Controls.Add(L("Station list - Azure Table SAS URL for KioskAdmin (permissions: Read, Delete)", 14, 318, 560));
        TextBox repR = T(14, 338, 560, S("ListUrl"), false);
        p.Controls.Add(repW); p.Controls.Add(repR);
        repW.Leave += delegate
        {
            string v = repW.Text.Trim();
            if (v != S("ReportUrl"))
            {
                _settings["ReportUrl"] = v; SaveSettings();
                Log("Report address saved. Publish tab -> \"Publish settings only\" sends it to the stations.");
            }
        };
        repR.Leave += delegate { _settings["ListUrl"] = repR.Text.Trim(); SaveSettings(); };

        test.Click += delegate
        {
            _settings["Repo"] = repo.Text.Trim();
            _settings["Branch"] = branch.Text.Trim().Length > 0 ? branch.Text.Trim() : DefaultBranch;
            if (token.Text.Length > 0 && token.Text != "********") SetToken(token.Text.Trim());
            SaveSettings();
            token.Text = GetToken().Length > 0 ? "********" : "";
            RunTask("Testing GitHub access", delegate { Log(Hub().CheckAccess()); });
        };
        browse.Click += delegate
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "Private key (*.xml)|*.xml";
                if (d.ShowDialog(_form) == DialogResult.OK) { key.Text = d.FileName; _settings["KeyFile"] = d.FileName; SaveSettings(); refreshKey(); }
            }
        };
        key.Leave += delegate { _settings["KeyFile"] = key.Text.Trim(); SaveSettings(); refreshKey(); };
        newKey.Click += delegate
        {
            if (File.Exists(key.Text))
            { MessageBox.Show(_form, "A key file already exists at this location. It was not changed.", "KioskAdmin"); return; }
            if (MessageBox.Show(_form, "Create a NEW signing key?\n\nStations built with the old key will reject everything signed with the new key. " +
                                "KioskUser must be rebuilt with the new public key and every station reinstalled.\n\nContinue?",
                                "KioskAdmin", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            string priv, pub;
            Signing.NewKeyPair(out priv, out pub);
            File.WriteAllText(key.Text, priv, Signing.Utf8NoBom);
            string pubPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(key.Text)), "update-key.pub");
            File.WriteAllText(pubPath, pub, Signing.Utf8NoBom);
            _settings["KeyFile"] = key.Text; SaveSettings(); refreshKey();
            Log("New key created: " + key.Text + ". Public key saved to " + pubPath + " - KioskUser must be rebuilt with it.");
        };
        return p;
    }

    // ------------------------------------------------------------------ background work
    private static void Log(string text)
    {
        MethodInvoker add = delegate { _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + text + Environment.NewLine); };
        if (_log.InvokeRequired) _log.BeginInvoke(add); else add();
    }

    private static void RunTask(string title, ThreadStart work)
    {
        foreach (Control c in _actions) c.Enabled = false;
        _form.Cursor = Cursors.WaitCursor;
        Log(title + "...");
        ThreadPool.QueueUserWorkItem(delegate
        {
            string error = null;
            try { work(); }
            catch (Exception ex) { error = ex.Message; }
            _form.BeginInvoke((MethodInvoker)delegate
            {
                foreach (Control c in _actions) c.Enabled = true;
                _form.Cursor = Cursors.Default;
                if (error != null)
                {
                    Log("FAILED: " + error);
                    MessageBox.Show(_form, error, "KioskAdmin", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            });
        });
    }

    private static GitHub Hub()
    {
        string token = GetToken();
        if (token.Length == 0) throw new Exception("No GitHub token saved. Enter it on the Settings tab.");
        string[] parts = S("Repo").Split(new char[] { '/' });
        if (parts.Length != 2) throw new Exception("Repository must be written as owner/name.");
        return new GitHub(parts[0], parts[1], S("Branch"), token);
    }

    private static long Serial()
    {
        return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
    }

    private static string ExeVersion(string path)
    {
        Version v = AssemblyName.GetAssemblyName(path).Version;
        return v.Major + "." + v.Minor + "." + v.Build;
    }

    // ------------------------------------------------------------------ actions
    private static void ApproveUnlock(string station, int hours)
    {
        string privateKey = PrivateKey();
        byte[] nb = new byte[12];
        using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(nb);
        StringBuilder t = new StringBuilder();
        t.Append("Type=Unlock\n");
        t.Append("Station=" + station + "\n");
        t.Append("Expires=" + DateTime.UtcNow.AddHours(hours).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\n");
        t.Append("Nonce=" + BitConverter.ToString(nb).Replace("-", "").ToLowerInvariant() + "\n");
        byte[] token = Signing.Utf8NoBom.GetBytes(t.ToString());
        byte[] sig = Encoding.ASCII.GetBytes(Signing.Sign(token, privateKey));

        Dictionary<string, byte[]> files = new Dictionary<string, byte[]>();
        files["unlock/" + station + ".txt"] = token;
        files["unlock/" + station + ".sig"] = sig;
        Hub().Commit("Unlock approval for station " + station, files, new List<string>());
        Log("Approved. Station " + station + " unlocks within about 5 minutes (valid " + hours + " h, one use).");
    }

    private static void RemoveApprovals()
    {
        GitHub hub = Hub();
        List<string> del = new List<string>();
        foreach (string path in hub.ListFiles("unlock"))
            if (!path.EndsWith("README.md", StringComparison.OrdinalIgnoreCase)) del.Add(path);
        if (del.Count == 0) { Log("No approvals to remove."); return; }
        hub.Commit("Remove unlock approvals", new Dictionary<string, byte[]>(), del);
        Log("Removed " + del.Count + " approval file(s).");
    }

    // exePath == null: change website / master only, keep the current program
    private static void Publish(string exePath, string website, string master)
    {
        string privateKey = PrivateKey();
        GitHub hub = Hub();
        string version, exeSha;
        byte[] exe = null;

        byte[] current = hub.GetFile("stable/manifest.txt");
        Dictionary<string, string> cur = current != null ? Signing.ParseKv(Encoding.UTF8.GetString(current))
                                                         : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (exePath != null)
        {
            exe = File.ReadAllBytes(exePath);
            version = ExeVersion(exePath);
            exeSha = Signing.Sha256Hex(exe);
            Log("Program " + version + " (stations install it only if their version is lower).");
        }
        else
        {
            version = Signing.Get(cur, "Version");
            exeSha = Signing.Get(cur, "ExeSha256");
            if (version.Length == 0 || exeSha.Length == 0)
                throw new Exception("No program published yet. Use \"Publish new version\" first.");
        }

        StringBuilder m = new StringBuilder();
        m.Append("Type=Release\n");
        m.Append("Version=" + version + "\n");
        m.Append("Serial=" + Serial().ToString(CultureInfo.InvariantCulture) + "\n");
        m.Append("Published=" + DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) + "\n");
        m.Append("ExeSha256=" + exeSha + "\n");
        m.Append("Url=" + website + "\n");
        if (master.Length > 0) m.Append("Master=" + master + "\n");
        if (S("ReportUrl").Length > 0) m.Append("ReportUrl=" + S("ReportUrl") + "\n");
        byte[] manifest = Signing.Utf8NoBom.GetBytes(m.ToString());

        Dictionary<string, byte[]> files = new Dictionary<string, byte[]>();
        if (exe != null) files["stable/KioskUser.exe"] = exe;
        files["stable/manifest.txt"] = manifest;
        files["stable/manifest.sig"] = Encoding.ASCII.GetBytes(Signing.Sign(manifest, privateKey));
        hub.Commit(exe != null ? "Release " + version : "Settings: website / master password / reporting", files, new List<string>());
        _settings["PublishedVersion"] = version;
        Log("Published. Stations pick it up within 6 hours and apply it at their next start or at 05:00.");
    }
}

// ---------------------------------------------------------------------- GitHub REST API (one commit per action)
public class GitHub
{
    private readonly string _owner, _repo, _branch, _token;
    private readonly JavaScriptSerializer _js = new JavaScriptSerializer();

    public GitHub(string owner, string repo, string branch, string token)
    {
        _owner = owner; _repo = repo; _branch = branch; _token = token;
        _js.MaxJsonLength = int.MaxValue;
    }

    private string Call(string method, string path, object body)
    {
        using (WebClient wc = new WebClient())
        {
            wc.Encoding = Encoding.UTF8;
            wc.Headers[HttpRequestHeader.Authorization] = "token " + _token;
            wc.Headers[HttpRequestHeader.UserAgent] = "KioskAdmin";
            wc.Headers[HttpRequestHeader.Accept] = "application/vnd.github+json";
            string url = "https://api.github.com/repos/" + _owner + "/" + _repo + path;
            try
            {
                if (method == "GET") return wc.DownloadString(url);
                wc.Headers[HttpRequestHeader.ContentType] = "application/json";
                return wc.UploadString(url, method, _js.Serialize(body));
            }
            catch (WebException ex) { throw new Exception(Describe(ex)); }
        }
    }

    private static string Describe(WebException ex)
    {
        HttpWebResponse r = ex.Response as HttpWebResponse;
        if (r == null) return "No connection to GitHub: " + ex.Message;
        string body = "";
        try { using (StreamReader sr = new StreamReader(r.GetResponseStream())) body = sr.ReadToEnd(); } catch { }
        int code = (int)r.StatusCode;
        if (code == 401) return "GitHub rejected the token (401). Check or renew it on the Settings tab.";
        if (code == 403) return "The token has no write access to this repository (403). It needs Contents: read and write.";
        if (code == 404) return "Repository or branch not found, or the token cannot see it (404).";
        return "GitHub error " + code + ": " + body;
    }

    private Dictionary<string, object> Obj(string json) { return (Dictionary<string, object>)_js.DeserializeObject(json); }

    private static string Str(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) && v != null ? v.ToString() : ""; }

    public string CheckAccess()
    {
        Dictionary<string, object> r = Obj(Call("GET", "", null));
        Dictionary<string, object> perms = r.ContainsKey("permissions") ? r["permissions"] as Dictionary<string, object> : null;
        bool push = perms != null && perms.ContainsKey("push") && Convert.ToBoolean(perms["push"]);
        if (!push) throw new Exception("The token can read " + Str(r, "full_name") + " but cannot write to it. It needs Contents: read and write.");
        Obj(Call("GET", "/git/ref/heads/" + _branch, null));
        return "OK: write access to " + Str(r, "full_name") + ", branch " + _branch + ".";
    }

    public byte[] GetFile(string path)
    {
        try
        {
            Dictionary<string, object> r = Obj(Call("GET", "/contents/" + path + "?ref=" + _branch, null));
            return Convert.FromBase64String(Str(r, "content").Replace("\n", "").Replace("\r", ""));
        }
        catch (Exception ex)
        {
            if (ex.Message.Contains("(404)")) return null;
            throw;
        }
    }

    public List<string> ListFiles(string dir)
    {
        List<string> result = new List<string>();
        object[] items;
        try { items = (object[])_js.DeserializeObject(Call("GET", "/contents/" + dir + "?ref=" + _branch, null)); }
        catch (Exception ex) { if (ex.Message.Contains("(404)")) return result; throw; }
        foreach (object o in items)
        {
            Dictionary<string, object> d = (Dictionary<string, object>)o;
            if (Str(d, "type") == "file") result.Add(Str(d, "path"));
        }
        return result;
    }

    // Adds/replaces 'files' and deletes 'deletes' in a single commit on the branch
    public void Commit(string message, Dictionary<string, byte[]> files, List<string> deletes)
    {
        string head = Str((Dictionary<string, object>)Obj(Call("GET", "/git/ref/heads/" + _branch, null))["object"], "sha");
        string baseTree = Str((Dictionary<string, object>)Obj(Call("GET", "/git/commits/" + head, null))["tree"], "sha");

        List<object> entries = new List<object>();
        foreach (KeyValuePair<string, byte[]> f in files)
        {
            Dictionary<string, object> blobReq = new Dictionary<string, object>();
            blobReq["content"] = Convert.ToBase64String(f.Value);
            blobReq["encoding"] = "base64";
            string blob = Str(Obj(Call("POST", "/git/blobs", blobReq)), "sha");
            Dictionary<string, object> e = new Dictionary<string, object>();
            e["path"] = f.Key; e["mode"] = "100644"; e["type"] = "blob"; e["sha"] = blob;
            entries.Add(e);
        }
        foreach (string path in deletes)
        {
            Dictionary<string, object> e = new Dictionary<string, object>();
            e["path"] = path; e["mode"] = "100644"; e["type"] = "blob"; e["sha"] = null;
            entries.Add(e);
        }

        Dictionary<string, object> treeReq = new Dictionary<string, object>();
        treeReq["base_tree"] = baseTree;
        treeReq["tree"] = entries.ToArray();
        string tree = Str(Obj(Call("POST", "/git/trees", treeReq)), "sha");

        Dictionary<string, object> commitReq = new Dictionary<string, object>();
        commitReq["message"] = message + " (KioskAdmin)";
        commitReq["tree"] = tree;
        commitReq["parents"] = new object[] { head };
        string commit = Str(Obj(Call("POST", "/git/commits", commitReq)), "sha");

        Dictionary<string, object> refReq = new Dictionary<string, object>();
        refReq["sha"] = commit;
        refReq["force"] = false;
        Call("PATCH", "/git/refs/heads/" + _branch, refReq);
    }
}

// ---------------------------------------------------------------------- Azure Table with SAS (station status)
public static class StationTable
{
    private static void Split(string sasUrl, out string baseUrl, out string query)
    {
        int q = sasUrl.IndexOf('?');
        baseUrl = q < 0 ? sasUrl : sasUrl.Substring(0, q);
        query = q < 0 ? "" : sasUrl.Substring(q + 1);
        if (baseUrl.EndsWith("/stations", StringComparison.OrdinalIgnoreCase)) baseUrl = baseUrl.Substring(0, baseUrl.Length - "stations".Length);
        if (!baseUrl.EndsWith("/")) baseUrl += "/";
    }

    private static HttpWebRequest Request(string url, string method)
    {
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.Accept = "application/json;odata=nometadata";
        req.Headers["x-ms-version"] = "2019-02-02";
        req.Headers["DataServiceVersion"] = "3.0;NetFx";
        req.Headers["MaxDataServiceVersion"] = "3.0;NetFx";
        req.Timeout = 30000;
        return req;
    }

    private static string Describe(WebException ex)
    {
        HttpWebResponse r = ex.Response as HttpWebResponse;
        if (r == null) return "No connection to Azure: " + ex.Message;
        int code = (int)r.StatusCode;
        if (code == 403) return "Azure refused the station list address (403): wrong permissions or expired. Create a new SAS URL with Read and Delete.";
        if (code == 404) return "Table \"stations\" not found (404). Create it in the storage account.";
        return "Azure error " + code + ": " + r.StatusDescription;
    }

    public static List<Dictionary<string, object>> List(string sasUrl)
    {
        string baseUrl, query;
        Split(sasUrl, out baseUrl, out query);
        JavaScriptSerializer js = new JavaScriptSerializer();
        js.MaxJsonLength = int.MaxValue;
        List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
        string next = "";
        for (int page = 0; page < 50; page++)
        {
            HttpWebRequest req = Request(baseUrl + "stations()?" + query + next, "GET");
            string json, npk, nrk;
            try
            {
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    json = sr.ReadToEnd();
                    npk = resp.Headers["x-ms-continuation-NextPartitionKey"];
                    nrk = resp.Headers["x-ms-continuation-NextRowKey"];
                }
            }
            catch (WebException ex) { throw new Exception(Describe(ex)); }
            Dictionary<string, object> d = (Dictionary<string, object>)js.DeserializeObject(json);
            object v;
            if (d.TryGetValue("value", out v) && v is object[])
                foreach (object o in (object[])v) rows.Add((Dictionary<string, object>)o);
            if (string.IsNullOrEmpty(npk)) break;
            next = "&NextPartitionKey=" + Uri.EscapeDataString(npk) + (string.IsNullOrEmpty(nrk) ? "" : "&NextRowKey=" + Uri.EscapeDataString(nrk));
        }
        return rows;
    }

    public static void Delete(string sasUrl, string stationId)
    {
        string baseUrl, query;
        Split(sasUrl, out baseUrl, out query);
        HttpWebRequest req = Request(baseUrl + "stations(PartitionKey='station',RowKey='" + Uri.EscapeDataString(stationId) + "')?" + query, "DELETE");
        req.Headers["If-Match"] = "*";
        try { using (WebResponse resp = req.GetResponse()) { } }
        catch (WebException ex) { throw new Exception(Describe(ex)); }
    }
}
