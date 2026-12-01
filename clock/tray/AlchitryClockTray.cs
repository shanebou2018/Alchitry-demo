// Alchitry Clock Tray: keeps the Alchitry Cu clock project set to this PC's time.
//
// Lives in the Windows notification area (next to the clock). Every 10 seconds
// it asks the board whether its time is set ("?" -> "S"/"U") and syncs it when
// it isn't (after plug-in or the reset button), plus every 30 minutes.
//
// Serial protocol (1,000,000 baud, 8N1), see clock/source/clock.luc:
//   "T" + HHMMSS + "\n"  set the time      -> "K" ok / "E" rejected
//   "?"                  is the time set?  -> "S" / "U"
//   "R"                  read back         -> HHMMSS + "S"/"U"
//
// Build with clock/tray/build.cmd (uses the C# compiler that ships with
// Windows' .NET Framework 4, so it is written for C# 5).

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Ports;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main()
    {
        bool firstInstance;
        using (var mutex = new Mutex(true, "AlchitryClockTray", out firstInstance))
        {
            if (!firstInstance) return;     // already running
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
        }
    }
}

class TrayApp : ApplicationContext
{
    const int Baud = 1000000;
    const int CheckSeconds = 10;
    const int ResyncMinutes = 30;
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "AlchitryClockTray";

    readonly NotifyIcon tray;
    readonly ToolStripMenuItem statusItem;
    readonly ToolStripMenuItem boardItem;
    readonly ToolStripMenuItem startupItem;
    readonly Control invoker;               // marshals updates onto the UI thread
    readonly System.Threading.Timer timer;
    readonly Icon iconOk, iconWaiting, iconProblem;
    readonly string logPath;

    int busy;                               // 1 while a check is running
    DateTime lastSync = DateTime.MinValue;
    string lastLoggedState = "";

    public TrayApp()
    {
        string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AlchitryClockSync");
        Directory.CreateDirectory(logDir);
        logPath = Path.Combine(logDir, "sync.log");
        try
        {
            if (File.Exists(logPath) && new FileInfo(logPath).Length > 1024 * 1024)
            {
                File.Copy(logPath, logPath + ".old", true);     // keep one old log
                File.WriteAllText(logPath, "");
            }
        }
        catch { }

        invoker = new Control();
        invoker.CreateControl();

        iconOk = MakeIcon(Color.FromArgb(46, 160, 67));       // green: synced
        iconWaiting = MakeIcon(Color.FromArgb(128, 128, 128)); // grey: no board
        iconProblem = MakeIcon(Color.FromArgb(219, 137, 20));  // orange: needs attention

        statusItem = new ToolStripMenuItem("Starting...") { Enabled = false };
        boardItem = new ToolStripMenuItem("Board time: -") { Enabled = false };
        var syncItem = new ToolStripMenuItem("Sync now", null, delegate { QueueCheck(true); });
        syncItem.Font = new Font(syncItem.Font, FontStyle.Bold);
        var logItem = new ToolStripMenuItem("Open log", null, delegate { OpenLog(); });
        startupItem = new ToolStripMenuItem("Start with Windows", null, delegate { ToggleStartup(); });
        if (LegacyRunEntryExists())
        {
            // move an older registry Run entry over to the startup task
            Log(EnableStartup() ? "Moved Start with Windows to a startup task"
                                : "Couldn't create the startup task");
            RemoveLegacyRunEntry();
        }
        startupItem.Checked = StartupEnabled();
        var exitItem = new ToolStripMenuItem("Exit", null, delegate { ExitThread(); });

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[] {
            statusItem, boardItem, new ToolStripSeparator(),
            syncItem, logItem, startupItem, new ToolStripSeparator(),
            exitItem });

        tray = new NotifyIcon
        {
            Icon = iconWaiting,
            Text = "Alchitry clock: starting",
            ContextMenuStrip = menu,
            Visible = true
        };
        tray.DoubleClick += delegate { QueueCheck(true); };

        Log("Tray app started (pid " + Process.GetCurrentProcess().Id + ")");
        timer = new System.Threading.Timer(delegate { Check(false); }, null, 500, CheckSeconds * 1000);
    }

    protected override void ExitThreadCore()
    {
        timer.Dispose();
        tray.Visible = false;
        tray.Dispose();
        Log("Tray app exited");
        base.ExitThreadCore();
    }

    // ---------------- checking and syncing (background thread) ----------------

    void QueueCheck(bool force)
    {
        ThreadPool.QueueUserWorkItem(delegate { Check(force); });
    }

    void Check(bool force)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return;     // one at a time
        try
        {
            string port = FindClockPort();
            if (port == null)
            {
                Show("No board connected", iconWaiting, null);
                return;
            }

            using (var sp = OpenPort(port))
            {
                char? status = Query(sp, "?");
                if (status != 'S' && status != 'U')
                {
                    Show("Board on " + port + " isn't running the clock project", iconProblem, null);
                    return;
                }

                bool due = (DateTime.Now - lastSync).TotalMinutes >= ResyncMinutes;
                if (status == 'U' || force || due)
                {
                    if (status == 'U') Log("Clock on " + port + " is not set, syncing");
                    else if (force) Log("Sync requested");
                    if (!SendTime(sp))
                    {
                        Show("Sync failed, see log", iconProblem, ReadBack(sp));
                        return;
                    }
                    lastSync = DateTime.Now;
                }

                Show("Synced at " + lastSync.ToString("HH:mm:ss") + " on " + port, iconOk, ReadBack(sp));
            }
        }
        catch (Exception ex)
        {
            Show("Error: " + ex.Message, iconProblem, null);
        }
        finally
        {
            Interlocked.Exchange(ref busy, 0);
        }
    }

    static string FindClockPort()
    {
        // Alchitry boards use an FTDI FT2232 (USB ID 0403:6010) with two ports:
        // channel A programs the FPGA, channel B is the FPGA's serial link.
        string best = null, bestId = null;
        using (var search = new ManagementObjectSearcher("SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'"))
        {
            foreach (ManagementObject dev in search.Get())
            {
                string id = (dev["PNPDeviceID"] ?? "").ToString();
                string name = (dev["Name"] ?? "").ToString();
                if (!id.StartsWith(@"FTDIBUS\VID_0403+PID_6010", StringComparison.OrdinalIgnoreCase)) continue;
                Match m = Regex.Match(name, @"\((COM\d+)\)");
                if (!m.Success) continue;
                if (bestId == null || string.CompareOrdinal(id, bestId) > 0)
                {
                    bestId = id;
                    best = m.Groups[1].Value;
                }
            }
        }
        return best;
    }

    static SerialPort OpenPort(string name)
    {
        var sp = new SerialPort(name, Baud, Parity.None, 8, StopBits.One);
        sp.ReadTimeout = 500;
        sp.Open();
        return sp;
    }

    static char? ReadChar(SerialPort sp)
    {
        try { return (char)sp.ReadChar(); }
        catch (TimeoutException) { return null; }
    }

    static char? Query(SerialPort sp, string cmd)
    {
        sp.DiscardInBuffer();
        sp.Write(cmd);
        return ReadChar(sp);
    }

    static string ReadBack(SerialPort sp)
    {
        // "R" -> HHMMSS + S/U, e.g. "164557S"
        try
        {
            sp.DiscardInBuffer();
            sp.Write("R");
            string s = "";
            for (int i = 0; i < 7; i++)
            {
                char? c = ReadChar(sp);
                if (c == null) return null;
                s += c.Value;
            }
            return s;
        }
        catch { return null; }
    }

    bool SendTime(SerialPort sp)
    {
        // Send the time of the next whole second, exactly when that second starts.
        DateTime now = DateTime.Now;
        DateTime target = now.Date.AddSeconds(Math.Floor(now.TimeOfDay.TotalSeconds) + 1);
        int wait = (int)((target - DateTime.Now).TotalMilliseconds) - 30;
        if (wait > 0) Thread.Sleep(wait);
        while (DateTime.Now < target) { }       // spin for the last few milliseconds

        string sent = target.ToString("HHmmss");
        sp.DiscardInBuffer();
        sp.Write("T" + sent + "\n");
        char? reply = ReadChar(sp);

        if (reply == 'K')
        {
            string back = ReadBack(sp);
            if (back != null && back.Length == 7 && back.Substring(0, 4) == sent.Substring(0, 4) && back[6] == 'S')
            {
                Log("Clock set to " + target.ToString("HH:mm:ss") + " (confirmed)");
                return true;
            }
            Log("Clock accepted " + sent + " but reads back '" + back + "'");
        }
        else if (reply == 'E') Log("The clock rejected the time message");
        else Log("No reply from the clock on " + sp.PortName);
        return false;
    }

    // ---------------- UI updates ----------------

    void Show(string status, Icon icon, string boardTime)
    {
        if (status != lastLoggedState && !status.StartsWith("Synced"))
            Log(status);
        lastLoggedState = status;

        string board = "Board time: -";
        if (boardTime != null && boardTime.Length == 7)
            board = "Board time: " + boardTime.Substring(0, 2) + ":" + boardTime.Substring(2, 2) + ":" + boardTime.Substring(4, 2);

        invoker.BeginInvoke((MethodInvoker)delegate
        {
            statusItem.Text = status;
            boardItem.Text = board;
            tray.Icon = icon;
            string tip = "Alchitry clock: " + status;
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        });
    }

    void OpenLog()
    {
        if (!File.Exists(logPath)) File.WriteAllText(logPath, "");
        Process.Start("notepad.exe", "\"" + logPath + "\"");
    }

    // ---------------- start with Windows ----------------
    // A Task Scheduler task for this user (no admin needed) that starts the
    // app 30s after sign-in and whenever the PC is unlocked, and retries if
    // it fails to start. More reliable than the registry Run list, which only
    // tries once at sign-in (and was missed after a Windows Update restart).

    const string TaskName = "Alchitry Clock Tray";

    static int Schtasks(string args)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using (var p = Process.Start(psi))
        {
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode;
        }
    }

    static bool StartupEnabled()
    {
        return Schtasks("/Query /TN \"" + TaskName + "\"") == 0;
    }

    static bool EnableStartup()
    {
        string user = Environment.UserDomainName + "\\" + Environment.UserName;
        string exe = Application.ExecutablePath;
        string xml =
@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Starts Alchitry Clock Tray, which keeps the Alchitry Cu clock set to this PC's time.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>" + SecurityElement(user) + @"</UserId>
      <Delay>PT30S</Delay>
    </LogonTrigger>
    <SessionStateChangeTrigger>
      <Enabled>true</Enabled>
      <StateChange>SessionUnlock</StateChange>
      <UserId>" + SecurityElement(user) + @"</UserId>
    </SessionStateChangeTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>" + SecurityElement(user) + @"</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <RestartOnFailure>
      <Interval>PT1M</Interval>
      <Count>10</Count>
    </RestartOnFailure>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>" + SecurityElement(exe) + @"</Command>
    </Exec>
  </Actions>
</Task>";
        string tmp = Path.Combine(Path.GetTempPath(), "AlchitryClockTray-task.xml");
        File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
        try
        {
            return Schtasks("/Create /TN \"" + TaskName + "\" /XML \"" + tmp + "\" /F") == 0;
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    static string SecurityElement(string s)
    {
        return System.Security.SecurityElement.Escape(s);
    }

    static void RemoveLegacyRunEntry()
    {
        // earlier versions used the registry Run list
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            if (key != null && key.GetValue(RunName) != null) key.DeleteValue(RunName, false);
    }

    static bool LegacyRunEntryExists()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
            return key != null && key.GetValue(RunName) != null;
    }

    void ToggleStartup()
    {
        if (StartupEnabled())
        {
            Schtasks("/Delete /TN \"" + TaskName + "\" /F");
            Log("Start with Windows turned off");
        }
        else if (EnableStartup())
        {
            Log("Start with Windows turned on");
        }
        else
        {
            Log("Couldn't create the startup task");
        }
        RemoveLegacyRunEntry();
        startupItem.Checked = StartupEnabled();
    }

    void Log(string msg)
    {
        try
        {
            lock (this)
                File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine);
        }
        catch { }
    }

    // A small round clock face in the given color.
    static Icon MakeIcon(Color color)
    {
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        using (var bmp = new Bitmap(size, size))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float pad = size / 16f;
                using (var fill = new SolidBrush(color))
                    g.FillEllipse(fill, pad, pad, size - 2 * pad, size - 2 * pad);
                float c = size / 2f;
                using (var hand = new Pen(Color.White, Math.Max(1.5f, size / 10f)))
                {
                    hand.StartCap = LineCap.Round;
                    hand.EndCap = LineCap.Round;
                    g.DrawLine(hand, c, c, c, size * 0.22f);      // minute hand
                    g.DrawLine(hand, c, c, size * 0.72f, c);      // hour hand
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }
    }
}
