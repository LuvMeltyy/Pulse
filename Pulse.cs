using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Net;
using System.Reflection;

[assembly: AssemblyVersion("1.0.0.0")]

class Pulse : Form
{
    [DllImport("kernel32.dll")]
    static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    static extern bool GlobalMemoryStatusEx(ref Memory info);
    [DllImport("kernel32.dll")]
    static extern ulong GetTickCount64();
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    [StructLayout(LayoutKind.Sequential)]
    struct Memory
    {
        public uint length, load;
        public ulong total, free, page, freePage, virtualSize, freeVirtual, extended;
    }

    class Sample
    {
        public double time, cpu = -1, gpu = -1, ram = -1, down, up;
        public double total, used;
        public string graphics = "Waiting for NVIDIA", temperature = "—", vram = "—";
        public List<Disk> disks = new List<Disk>();
    }
    class Disk
    {
        public string name;
        public double used, total;
    }
    class Traffic
    {
        public long received, sent;
    }

    const double GiB = 1073741824;
    long lastIdle, lastTotal;
    Dictionary<string, Traffic> previous = new Dictionary<string, Traffic>();
    readonly Stopwatch clock = Stopwatch.StartNew();
    double lastTime;
    readonly List<Sample> history = new List<Sample>();
    readonly Timer timer = new Timer { Interval = 1000 };
    readonly string processor = ((string)Registry.GetValue(
        @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
        "ProcessorNameString", "Processor")).Replace(" Processor", "").Trim();

    static void ReadGpu(Sample s)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            "--query-gpu=name,temperature.gpu,utilization.gpu,memory.used,memory.total --format=csv,noheader,nounits -i 0")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        s.graphics = "NVIDIA data unavailable";
        try
        {
            using (var process = Process.Start(start))
            {
                if (!process.WaitForExit(1800))
                {
                    process.Kill();
                    return;
                }
                if (process.ExitCode != 0) return;
                var fields = process.StandardOutput.ReadToEnd().Trim().Split(',');
                if (fields.Length != 5) return;
                s.graphics = fields[0];
                int value, capacity;
                if (int.TryParse(fields[1], out value)) s.temperature = value + " °C";
                if (int.TryParse(fields[2], out value)) s.gpu = value;
                if (int.TryParse(fields[3], out value) && int.TryParse(fields[4], out capacity))
                    s.vram = string.Format("{0:0.0} / {1:0.#} GiB", value / 1024.0, capacity / 1024.0);
            }
        }
        catch (System.ComponentModel.Win32Exception) {}
        catch (InvalidOperationException) {}
    }

    Sample Measure()
    {
        var s = new Sample { time = clock.Elapsed.TotalSeconds };
        long idle, kernel, user;
        if (GetSystemTimes(out idle, out kernel, out user))
        {
            long total = kernel + user;
            if (lastTotal > 0 && total > lastTotal)
                s.cpu = Math.Max(0, 100.0 * (total - lastTotal - (idle - lastIdle)) / (total - lastTotal));
            lastTotal = total;
            lastIdle = idle;
        }
        var mem = new Memory { length = (uint)Marshal.SizeOf(typeof(Memory)) };
        if (GlobalMemoryStatusEx(ref mem))
        {
            s.total = mem.total / GiB;
            s.used = s.total - mem.free / GiB;
            s.ram = 100 * s.used / s.total;
        }
        var current = new Dictionary<string, Traffic>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var stats = adapter.GetIPStatistics();
                Traffic old;
                if (previous.TryGetValue(adapter.Id, out old) && s.time > lastTime)
                {
                    s.down += Math.Max(0, stats.BytesReceived - old.received) / (s.time - lastTime);
                    s.up += Math.Max(0, stats.BytesSent - old.sent) / (s.time - lastTime);
                }
                current[adapter.Id] = new Traffic { received = stats.BytesReceived, sent = stats.BytesSent };
            }
        }
        catch (NetworkInformationException) { s.down = s.up = -1; }
        previous = current;
        lastTime = s.time;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                double size = drive.TotalSize / GiB;
                if (size > 0) s.disks.Add(new Disk { name = drive.Name.Substring(0,2),
                    total = size, used = size - drive.TotalFreeSpace / GiB });
            }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }
        ReadGpu(s);
        return s;
    }

    bool busy, paused, breakChart;
    int seconds = 60;
    async void RefreshData()
    {
        if (busy || paused) return;
        busy = true;
        try
        {
            var sample = await System.Threading.Tasks.Task.Run(() => Measure());
            if (!paused && !IsDisposed)
            {
                history.RemoveAll(p => p.time < sample.time - 301);
                if (breakChart)
                {
                    history.Add(new Sample { time = sample.time, down = -1, up = -1 });
                    breakChart = false;
                }
                history.Add(sample);
                overlay.Invalidate();
                Invalidate();
            }
        }
        finally { busy = false; }
    }

    static Color Hex(string hex) { return ColorTranslator.FromHtml("#" + hex); }
    readonly Color background = Hex("101318"), panel = Hex("191E26"), edge = Hex("2B323D"),
        ink = Hex("F3F6FB"), muted = Hex("A2ADBF"), mint = Hex("57E4BB"), violet = Hex("B79AFF"),
        gold = Hex("FFBA71"), blue = Hex("69BDFF");
    Graphics canvas;
    float scale, offsetX, offsetY;
    int height = 750;
    readonly StringFormat format = new StringFormat(StringFormat.GenericTypographic)
        { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter,
          LineAlignment = StringAlignment.Center };

    void LabelAt(string text, float x, float y, float width, float size, Color color,
        bool bold = false, bool right = false)
    {
        format.Alignment = right ? StringAlignment.Far : StringAlignment.Near;
        using (var font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(color))
            canvas.DrawString(text, font, brush, new RectangleF(x, y - size, width, size * 2), format);
    }

    void Box(float x, float y, float w, float h, float radius, Color color, bool border = false)
    {
        if (w <= 0) return;
        float d = Math.Min(radius * 2, Math.Min(w,h));
        using (var path = new GraphicsPath())
        using (var brush = new SolidBrush(color))
        using (var pen = new Pen(edge))
        {
            path.AddArc(x,y,d,d,180,90);
            path.AddArc(x+w-d,y,d,d,270,90);
            path.AddArc(x+w-d,y+h-d,d,d,0,90);
            path.AddArc(x,y+h-d,d,d,90,90);
            path.CloseFigure();
            canvas.FillPath(brush,path);
            if (border) canvas.DrawPath(pen,path);
        }
    }

    void Line(float x, float y, float end, Color color)
    {
        using (var pen = new Pen(color)) canvas.DrawLine(pen,x,y,end,y);
    }

    void Plot(float x, float y, float w, float h, Func<Sample,double> metric, double max, Color color)
    {
        var points = new List<PointF>();
        double now = history.Last().time;
        foreach (var p in history)
        {
            double value = metric(p);
            if (p.time < now - seconds) continue;
            if (value < 0)
            {
                Stroke(points, y+h, color);
                points.Clear();
                continue;
            }
            points.Add(new PointF(x+w*(float)(1-(now-p.time)/seconds),y+h*(float)(1-value/max)));
        }
        Stroke(points,y+h,color);
    }

    void Stroke(List<PointF> points, float baseline, Color color)
    {
        if (points.Count == 0) return;
        var end = points.Last();
        if (points.Count > 1)
        {
            using (var pen = new Pen(color,2.2f) { LineJoin = LineJoin.Round })
            using (var fill = new LinearGradientBrush(new PointF(0,baseline-100),new PointF(0,baseline+1),
                Color.FromArgb(95,color),Color.FromArgb(4,color)))
            {
                canvas.DrawLines(pen, points.ToArray());
                points.Add(new PointF(end.X,baseline));
                points.Add(new PointF(points[0].X,baseline));
                canvas.FillPolygon(fill,points.ToArray());
            }
        }
        Box(end.X-3,end.Y-3,6,6,3,color);
    }

    void Row(int x, int y, string title, string value)
    {
        LabelAt(title,x,y,135,14,muted);
        LabelAt(value,x+106,y,178,14,ink,true,true);
    }

    void Card(int x, string title, string model, Color color, Func<Sample,double> metric,
        string key, string value, string key2, string value2)
    {
        Box(x,144,332,320,16,panel,true);
        x += 24;
        Box(x,171,10,10,5,color);
        LabelAt(title,x+20,175,250,18,ink,true);
        LabelAt(model,x,202,286,14,muted);
        double usage = metric(history.Last());
        LabelAt(usage < 0 ? "—" : usage.ToString("0") + "%",x,251,200,48,ink,true);
        for (int i=0; i<=3; i++) Line(x,292+24*i,x+284,edge);
        Plot(x,292,284,72,metric,100,color);
        Row(x,400,key,value);
        Row(x,430,key2,value2);
    }

    static string Rate(double bytes)
    {
        if (bytes < 0) return "—";
        return bytes >= 1000000 ? (bytes/1000000).ToString("0.00")+" MB/s" :
            (bytes/1000).ToString("0.0")+" KB/s";
    }

    void DrawDashboard()
    {
        var s = history.Last();
        Box(32,26,38,38,11,mint);
        using (var pen = new Pen(background,2.7f) { LineJoin = LineJoin.Round })
            canvas.DrawLines(pen,new Point[] { new Point(38,46),new Point(45,46),new Point(49,36),
                new Point(54,54),new Point(58,44),new Point(64,44) });
        LabelAt("Pulse",82,43,150,29,ink,true);
        Box(204,25,120,40,10,overlay.Visible ? mint : panel,true);
        LabelAt(overlay.Visible ? "Overlay on" : "Overlay off",226,44,96,14,overlay.Visible ? background : ink,true);
        Box(334,25,282,40,10,panel,true);
        LabelAt(recording ? "Press shortcut…   Esc cancels" : "Change key   ·   " + ShortcutName,
            350,44,255,14,recording ? mint : ink,true);
        LabelAt(localOnly && notice == "" ? "Shortcut works only while Pulse has focus." : notice,
            350,79,340,13,gold);
        Box(686,41,8,8,4,paused ? gold : mint);
        LabelAt(paused ? "Paused" : "Live",702,44,74,14,paused ? gold : mint,true);
        Box(778,25,174,40,10,panel,true);
        int[] periods = {30,60,300};
        for (int i=0; i<3; i++)
        {
            int x = 782+i*56;
            bool selected = seconds == periods[i];
            if (selected) Box(x,29,54,32,7,Hex("36404E"));
            LabelAt(new[]{"30s","1m","5m"}[i],x+15,44,40,14,selected ? ink : muted,true);
        }
        Box(966,25,98,40,10,panel,true);
        LabelAt(paused ? "Resume" : "Pause",paused ? 988 : 995,44,75,14,ink,true);
        LabelAt("System overview",32,107,500,24,ink,true);
        LabelAt("v" + currentVersion.ToString(3),261,109,80,14,muted);
        bool ready = pending != null;
        string caption = ready ? "Restart to update" : "Check for updates";
        Box(348,92,168,34,9,ready ? mint : panel,true);
        LabelAt(checking ? "Checking…" : caption,checking ? 392 : 370,108,144,14,
            ready ? background : (checking ? muted : mint),true);
        LabelAt(updateStatus,530,109,320,14,muted);
        var uptime = TimeSpan.FromMilliseconds(GetTickCount64());
        LabelAt(string.Format("Uptime   {0}d  {1:00}h  {2:00}m",uptime.Days,uptime.Hours,uptime.Minutes),
            660,109,404,14,muted,false,true);
        var recent = history.Where(p => p.time >= s.time-seconds).ToArray();
        double peak = recent.Max(p => p.cpu);
        Card(32,"CPU",processor,mint,p=>p.cpu,"Logical processors",Environment.ProcessorCount.ToString(),
            "Peak usage",peak < 0 ? "—" : peak.ToString("0")+"%");
        Card(382,"GPU",s.graphics,violet,p=>p.gpu,"Temperature",s.temperature,"Video memory",s.vram);
        Card(732,"Memory",s.total > 0 ? s.total.ToString("0.0")+" GiB usable RAM" : "Physical RAM",gold,
            p=>p.ram,"In use",s.total > 0 ? s.used.ToString("0.0")+" GiB" : "—",
            "Available",s.total > 0 ? (s.total-s.used).ToString("0.0")+" GiB" : "—");

        Box(32,482,507,height-514,16,panel,true);
        LabelAt("Network",56,514,240,19,ink,true);
        LabelAt("All adapters",310,515,205,14,muted,false,true);
        LabelAt("↓  Download",56,556,200,15,blue,true);
        LabelAt("↑  Upload",290,556,190,15,mint,true);
        LabelAt(Rate(s.down),56,587,225,25,ink,true);
        LabelAt(Rate(s.up),290,587,225,25,ink,true);
        int graphHeight = height-678;
        for (int i=0; i<=3; i++) Line(56,622+graphHeight*i/3f,515,edge);
        double ceiling = Math.Max(1000,recent.Max(p=>Math.Max(p.down,p.up))*1.1);
        Plot(56,622,459,graphHeight,p=>p.down,ceiling,blue);
        Plot(56,622,459,graphHeight,p=>p.up,ceiling,mint);

        Box(557,482,507,height-514,16,panel,true);
        LabelAt("Storage",581,514,230,19,ink,true);
        LabelAt("Used / Total",840,515,200,14,muted,false,true);
        int y = 556;
        foreach (var disk in s.disks)
        {
            float ratio = (float)(disk.used/disk.total);
            LabelAt(disk.name,581,y,45,15,ink,true);
            LabelAt(ratio.ToString("0%"),621,y,95,14,ratio >= .9 ? gold : muted,true);
            LabelAt(string.Format("{0:0.0} / {1:0.0} GiB",disk.used,disk.total),740,y,300,14,muted,false,true);
            Box(581,y+18,459,7,4,edge);
            Box(581,y+18,459*ratio,7,4,ratio >= .9 ? gold : blue);
            y += 54;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        canvas = e.Graphics;
        canvas.Clear(background);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        height = 750 + (history.Count == 0 ? 0 : Math.Max(0,history.Last().disks.Count-3)*54);
        scale = Math.Min(ClientSize.Width/1096f,ClientSize.Height/(float)height);
        if (scale <= 0) return;
        offsetX = (ClientSize.Width-1096*scale)/2;
        offsetY = (ClientSize.Height-height*scale)/2;
        canvas.TranslateTransform(offsetX,offsetY);
        canvas.ScaleTransform(scale,scale);
        if (history.Count > 0) DrawDashboard();
        else LabelAt("Reading system data…",32,55,600,22,ink,true);
    }

    int ControlAt(Point point)
    {
        float x = (point.X-offsetX)/scale, y = (point.Y-offsetY)/scale;
        if (x >= 348 && x <= 516 && y >= 92 && y <= 126) return checking ? -1 : 6;
        if (y < 25 || y > 65) return -1;
        if (x >= 966 && x <= 1064) return 3;
        if (x >= 204 && x <= 324) return 4;
        if (x >= 334 && x <= 616) return 5;
        if (x >= 782 && x < 950) return (int)((x-782)/56);
        return -1;
    }

    void Toggle()
    {
        paused = !paused;
        overlay.Invalidate();
        if (!paused)
        {
            breakChart = true;
            RefreshData();
        }
        Invalidate();
    }

    sealed class Overlay : Form
    {
        readonly Pulse dashboard;

        public Overlay(Pulse owner)
        {
            dashboard = owner;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(288, 122);
            BackColor = owner.background;
            Opacity = 0.9;
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var options = base.CreateParams;
                // Layered, mouse-transparent tool window that cannot take focus.
                options.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000;
                return options;
            }
        }

        static string Percent(double value)
        {
            return value < 0 ? "—" : value.ToString("0") + "%";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var s = dashboard.history.LastOrDefault();
            using (var font = new Font("Segoe UI", 14, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                Action<int, string, string, Color> row = (y, name, value, color) => {
                    TextRenderer.DrawText(e.Graphics, name, font, new Point(9, y), color);
                    TextRenderer.DrawText(e.Graphics, value, font, new Point(64, y), dashboard.ink);
                };
                row(7, "Pulse", dashboard.paused ? "Paused" : dashboard.ShortcutName, dashboard.muted);
                if (s == null) return;
                row(29, "CPU", Percent(s.cpu), dashboard.mint);
                row(51, "GPU", Percent(s.gpu) + "    " + s.temperature, dashboard.violet);
                row(73, "RAM", Percent(s.ram) + "    " + s.used.ToString("0.0") + " GiB", dashboard.gold);
                row(95, "NET", "↓ " + Rate(s.down) + "  ↑ " + Rate(s.up), dashboard.blue);
            }
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr window, int id);

    readonly Overlay overlay;
    readonly string settingsPath = Path.Combine(dataFolder, "Pulse.hotkey");
    Keys shortcut = Keys.Control | Keys.Alt | Keys.O;
    int hotkeyId;
    bool recording, localOnly;
    string notice = "";

    string ShortcutName
    {
        get { return hotkeyId == 0 && !localOnly ? "Set shortcut" : new KeysConverter().ConvertToString(shortcut); }
    }

    static bool ValidShortcut(Keys keys)
    {
        Keys key = keys & Keys.KeyCode;
        if ((keys & ~(Keys.KeyCode | Keys.Control | Keys.Shift | Keys.Alt)) != 0) return false;
        if (key >= Keys.F1 && key <= Keys.F24) return key != Keys.F12;
        return (keys & (Keys.Control | Keys.Alt)) != 0 &&
            ((key >= Keys.A && key <= Keys.Z) || (key >= Keys.D0 && key <= Keys.D9) ||
             (key >= Keys.NumPad0 && key <= Keys.NumPad9) || key == Keys.Insert ||
             key == Keys.Home || key == Keys.End || key == Keys.Space);
    }

    void Bind(Keys keys, bool save)
    {
        if (hotkeyId != 0 && keys == shortcut) return;
        uint flags = 0x4000; // Ignore auto-repeat.
        if ((keys & Keys.Alt) != 0) flags |= 1;
        if ((keys & Keys.Control) != 0) flags |= 2;
        if ((keys & Keys.Shift) != 0) flags |= 4;
        int nextId = hotkeyId == 1 ? 2 : 1;
        bool registered = RegisterHotKey(Handle, nextId, flags, (uint)(keys & Keys.KeyCode));
        int error = registered ? 0 : Marshal.GetLastWin32Error();
        if (!registered && (error != 5 || hotkeyId != 0))
        {
            notice = error == 1409 ? "Shortcut in use. Choose another." :
                "Windows blocked this shortcut (" + error + ").";
            return;
        }
        if (hotkeyId != 0) UnregisterHotKey(Handle, hotkeyId);
        localOnly = !registered;
        hotkeyId = registered ? nextId : 0;
        shortcut = keys;
        overlay.Invalidate();
        if (!save) return;
        try
        {
            Directory.CreateDirectory(dataFolder);
            File.WriteAllText(settingsPath, ((int)keys).ToString());
        }
        catch (IOException) { notice = "Shortcut active for this session only."; }
        catch (UnauthorizedAccessException) { notice = "Shortcut active for this session only."; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int saved;
        try
        {
            string path = File.Exists(settingsPath) ? settingsPath : Path.Combine(Application.StartupPath, "Pulse.hotkey");
            if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out saved)
                && ValidShortcut((Keys)saved)) shortcut = (Keys)saved;
        }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
        Bind(shortcut, false);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (hotkeyId != 0) UnregisterHotKey(Handle, hotkeyId);
        hotkeyId = 0;
        base.OnHandleDestroyed(e);
    }

    void ToggleOverlay()
    {
        if (overlay.Visible) overlay.Hide();
        else
        {
            var screen = Screen.PrimaryScreen.WorkingArea;
            overlay.Location = new Point(screen.Left + 10, screen.Top + 10);
            overlay.Show();
        }
        Invalidate();
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x0312 && hotkeyId != 0 && message.WParam.ToInt32() == hotkeyId)
        {
            if (recording) { recording = false; Invalidate(); }
            else ToggleOverlay();
            return;
        }
        base.WndProc(ref message);
    }

    protected override bool ProcessCmdKey(ref Message message, Keys keys)
    {
        if (!recording)
        {
            if (!localOnly || keys != shortcut) return base.ProcessCmdKey(ref message, keys);
            if ((message.LParam.ToInt64() & (1L << 30)) == 0) ToggleOverlay();
            return true;
        }
        Keys key = keys & Keys.KeyCode;
        if (key == Keys.ControlKey || key == Keys.ShiftKey || key == Keys.Menu) return true;
        recording = false;
        notice = "";
        if (ValidShortcut(keys)) Bind(keys, true);
        else if (key != Keys.Escape) notice = "Use Ctrl or Alt + letter, or F1–F11.";
        Invalidate();
        return true;
    }

    static readonly Version currentVersion = typeof(Pulse).Assembly.GetName().Version;
    static readonly string dataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LuvMeltyy", "Pulse");
    readonly Timer updateTimer = new Timer { Interval = 6 * 60 * 60 * 1000 };
    bool checking, restartAfterUpdate;
    byte[] pending;
    string updateStatus = "";

    public class Release
    {
        public string tag_name { get; set; }
        public bool prerelease { get; set; }
        public bool draft { get; set; }
        public Asset[] assets { get; set; }
    }

    public class Asset
    {
        public string name { get; set; }
        public string digest { get; set; }
        public string browser_download_url { get; set; }
        public int size { get; set; }
    }

    static byte[] Fetch(string address, int limit)
    {
        var request = (HttpWebRequest)WebRequest.Create(address);
        request.UserAgent = "Pulse/" + currentVersion.ToString(3);
        request.Timeout = 20000;
        request.ReadWriteTimeout = 20000;
        using (var response = request.GetResponse())
        using (var stream = response.GetResponseStream())
        using (var buffer = new MemoryStream())
        {
            if (response.ResponseUri.Scheme != "https") throw new InvalidDataException();
            byte[] block = new byte[16384];
            int count;
            while ((count = stream.Read(block, 0, block.Length)) > 0)
            {
                if (buffer.Length + count > limit) throw new InvalidDataException();
                buffer.Write(block, 0, count);
            }
            return buffer.ToArray();
        }
    }

    static void Verify(Asset asset, byte[] bytes)
    {
        using (var hash = System.Security.Cryptography.SHA256.Create())
        {
            string digest = "sha256:" + BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
            if (bytes.Length != asset.size || !digest.Equals(asset.digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Release checksum mismatch");
        }
    }

    static byte[] DownloadUpdate()
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        string json = System.Text.Encoding.UTF8.GetString(Fetch(
            "https://api.github.com/repositories/1492668019/releases/latest", 1048576));
        var release = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Release>(json);
        Version version;
        if (release.draft || release.prerelease || !release.tag_name.StartsWith("v") ||
            !Version.TryParse(release.tag_name.Substring(1), out version)) throw new InvalidDataException();
        if (version <= currentVersion) return null;
        var asset = release.assets.Single(a => a.name == "Pulse.exe");
        string url = "https://github.com/LuvMeltyy/Pulse/releases/download/" + release.tag_name + "/Pulse.exe";
        if (asset.browser_download_url != url) throw new InvalidDataException();
        byte[] bytes = Fetch(url, 16777216);
        Verify(asset, bytes);
        return bytes;
    }

    async void CheckUpdates()
    {
        if (checking || pending != null) return;
        checking = true;
        updateStatus = "";
        Invalidate();
        try
        {
            pending = await System.Threading.Tasks.Task.Run(() => DownloadUpdate());
            updateStatus = pending == null ? "Up to date · " + DateTime.Now.ToString("HH:mm:ss") : "Update ready · installs on exit";
        }
        catch (Exception) { updateStatus = "Update check failed · will retry"; }
        finally
        {
            checking = false;
            if (!IsDisposed) Invalidate();
        }
    }

    void InstallOnExit()
    {
        if (pending == null) return;
        try
        {
            Directory.CreateDirectory(dataFolder);
            string helper = Path.Combine(dataFolder, "update-" + Guid.NewGuid().ToString("N") + ".exe");
            using (var output = new FileStream(helper, FileMode.CreateNew, FileAccess.Write))
                output.Write(pending, 0, pending.Length);
            if (AssemblyName.GetAssemblyName(helper).Version <= currentVersion) throw new InvalidDataException();
            Process.Start(new ProcessStartInfo(helper, (restartAfterUpdate ? "--restart " : "--install ") +
                Process.GetCurrentProcess().Id +
                " \"" + Application.ExecutablePath + "\"") { UseShellExecute = false });
        }
        catch (Exception) { ShowUpdateError(); }
    }

    static void ShowUpdateError()
    {
        MessageBox.Show("Pulse could not install this update. It will retry next time you run it.",
            "Pulse update", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    static void Install(string target, int pid, bool restart)
    {
        string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            try
            {
                using (var parent = Process.GetProcessById(pid))
                    if (!parent.WaitForExit(30000)) throw new IOException();
            }
            catch (ArgumentException) { } // Parent already exited.
            var installed = AssemblyName.GetAssemblyName(target);
            if (installed.Name != "Pulse" || installed.Version >= currentVersion) return;
            File.Copy(Application.ExecutablePath, temp);
            File.Replace(temp, target, null);
            if (restart)
            {
                try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = false }); }
                catch (Exception) { MessageBox.Show("Update installed. Open Pulse again to continue.", "Pulse"); }
            }
        }
        catch (Exception) { ShowUpdateError(); }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }
    }

    static void CleanUpdates()
    {
        try
        {
            if (!Directory.Exists(dataFolder)) return;
            foreach (string file in Directory.GetFiles(dataFolder, "update-*.exe"))
            {
                Guid id;
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file).Substring(7), "N", out id))
                    File.Delete(file);
            }
        }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
    }

    public Pulse()
    {
        overlay = new Overlay(this);
        FormClosed += (sender,e) => { timer.Stop(); updateTimer.Stop(); overlay.Dispose(); InstallOnExit(); };
        Deactivate += (sender,e) => { recording = false; Invalidate(); };
        Text = "Pulse  •  PC Dashboard";
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = background;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(740,540);
        var area = Screen.PrimaryScreen.WorkingArea;
        ClientSize = new Size(Math.Min(1096,area.Width-40),Math.Min(750,area.Height-70));
        timer.Tick += (sender,e) => RefreshData();
        updateTimer.Tick += (sender,e) => CheckUpdates();
        Shown += (sender,e) => { RefreshData(); timer.Start(); CheckUpdates(); updateTimer.Start(); };
        MouseMove += (sender,e) => Cursor = ControlAt(e.Location) >= 0 ? Cursors.Hand : Cursors.Default;
        MouseClick += (sender,e) => {
            if (history.Count == 0 || e.Button != MouseButtons.Left) return;
            int action = ControlAt(e.Location);
            recording = action == 5 && !recording;
            notice = "";
            Invalidate();
            if (action == 5) return;
            if (action == 6)
            {
                if (pending == null) CheckUpdates();
                else
                {
                    restartAfterUpdate = true;
                    Close();
                }
                return;
            }
            if (action == 4) ToggleOverlay();
            else if (action == 3) Toggle();
            else if (action >= 0) { seconds = new[]{30,60,300}[action]; Invalidate(); }
        };
        KeyDown += (sender,e) => { if (e.KeyCode == Keys.Space && history.Count > 0) Toggle(); };
    }

    [STAThread]
    static void Main(string[] args)
    {
        int pid;
        if (args.Length == 3 && (args[0] == "--install" || args[0] == "--restart") && int.TryParse(args[1], out pid))
        {
            Install(args[2], pid, args[0] == "--restart");
            return;
        }
        CleanUpdates();
        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.Run(new Pulse());
    }
}
