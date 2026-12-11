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
    static readonly Color background = Hex("09090B"), panel = Hex("111113"), edge = Hex("1F1F23"),
        ink = Hex("EDEDED"), muted = Hex("71717A"), secondary = Hex("A1A1AA"), raised = Hex("18181B");
    static readonly Color[] tones = { ink, secondary, muted };
    static readonly Func<Sample,double>[] metrics = { p=>p.cpu, p=>p.gpu, p=>p.ram };
    static readonly string[] labels = { "CPU", "GPU", "RAM" };

    // Keep each weight in its own collection so GDI+ doesn't merge related faces.
    sealed class Face
    {
        readonly System.Drawing.Text.PrivateFontCollection collection = new System.Drawing.Text.PrivateFontCollection();
        readonly IntPtr memory;
        public readonly FontFamily Family;

        public Face(string name)
        {
            using (var stream = typeof(Pulse).Assembly.GetManifestResourceStream(name))
            using (var reader = new BinaryReader(stream))
            {
                var bytes = reader.ReadBytes((int)stream.Length);
                memory = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes,0,memory,bytes.Length);
                collection.AddMemoryFont(memory,bytes.Length);
                Family = collection.Families[0];
            }
        }
    }

    static readonly Face sans = new Face("Geist-Regular.ttf");
    static readonly Face strong = new Face("Geist-SemiBold.ttf");
    static readonly Face mono = new Face("GeistMono-Regular.ttf");
    Graphics canvas;
    float scale, offsetX, offsetY;
    int height = 648;
    int hover = -1;
    float cursorX = -1;
    double span;
    readonly bool[] visibleMetrics = { true, true, true };
    readonly int[] periods = { 30, 60, 300 };
    readonly Dictionary<int, RectangleF> targets = new Dictionary<int, RectangleF>();

    static void Write(Graphics g, string text, float x, float y, float width, float size,
        Color color, Face face, StringAlignment align = StringAlignment.Near)
    {
        using (var font = new Font(face.Family,size,FontStyle.Regular,GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(color))
        using (var format = new StringFormat(StringFormat.GenericTypographic))
        {
            format.FormatFlags = StringFormatFlags.NoWrap;
            format.Trimming = StringTrimming.EllipsisCharacter;
            format.LineAlignment = StringAlignment.Center;
            format.Alignment = align;
            g.DrawString(text,font,brush,new RectangleF(x,y-size,width,size*2),format);
        }
    }

    void Label(string text, float x, float y, float width, Color color, Face face = null,
        float size = 13, StringAlignment align = StringAlignment.Near)
    {
        Write(canvas,text,x,y,width,size,color,face ?? sans,align);
    }

    const StringAlignment right = StringAlignment.Far, center = StringAlignment.Center;

    void Box(float x, float y, float w, float h, float radius, Color color, bool border = false)
    {
        if (w <= 0) return;
        float d = Math.Min(radius * 2, Math.Min(w,h));
        using (var path = new GraphicsPath())
        using (var brush = new SolidBrush(color))
        using (var pen = new Pen(edge,1f/scale))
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
        using (var pen = new Pen(color,1f/scale)) canvas.DrawLine(pen,x,y,end,y);
    }

    void Plot(float x, float y, float w, float h, Func<Sample,double> metric, double max, Color color, int style = 0)
    {
        var points = new List<PointF>();
        double now = history.Last().time;
        foreach (var p in history)
        {
            double value = metric(p);
            if (p.time < now - span) continue;
            if (value < 0)
            {
                Stroke(points,color,style);
                points.Clear();
                continue;
            }
            points.Add(new PointF(x+w*(float)(1-(now-p.time)/span),y+h*(float)(1-value/max)));
        }
        Stroke(points,color,style);
    }

    static void Wave(Graphics graphics, float x, float y, float size, Color color)
    {
        var state = graphics.Save();
        graphics.TranslateTransform(x,y);
        graphics.ScaleTransform(size/36,size/36);
        using (var pen = new Pen(color,3.8f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            graphics.DrawLines(pen,new Point[] {new Point(2,19),new Point(9,19),new Point(14,4),
                new Point(21,32),new Point(26,15),new Point(30,19),new Point(34,19)});
        graphics.Restore(state);
    }

    void Chip(int x, int y, int index, Color color)
    {
        var state = canvas.Save();
        canvas.TranslateTransform(x,y);
        using (var pen = new Pen(color,1.8f) {LineJoin=LineJoin.Round,StartCap=LineCap.Round,EndCap=LineCap.Round})
        {
            if (index == 0)
            {
                canvas.DrawRectangle(pen,4,4,16,16);
                canvas.DrawRectangle(pen,9,9,6,6);
                for (int i=7;i<=17;i+=5)
                {
                    canvas.DrawLine(pen,i,1,i,4);
                    canvas.DrawLine(pen,i,20,i,23);
                    canvas.DrawLine(pen,1,i,4,i);
                    canvas.DrawLine(pen,20,i,23,i);
                }
            }
            else if (index == 1)
            {
                canvas.DrawRectangle(pen,2,5,20,14);
                canvas.DrawEllipse(pen,5,8,8,8);
                canvas.DrawLine(pen,17,10,17,14);
                canvas.DrawLine(pen,6,22,14,22);
            }
            else
            {
                canvas.DrawRectangle(pen,1,6,22,12);
                for (int i=5;i<=20;i+=5)
                {
                    canvas.DrawLine(pen,i,10,i,14);
                    canvas.DrawLine(pen,i,18,i,21);
                }
            }
        }
        canvas.Restore(state);
    }

    static string Rate(double bytes)
    {
        if (bytes < 0) return "—";
        return bytes >= 1000000 ? (bytes/1000000).ToString("0.00")+" MB/s" :
            (bytes/1000).ToString("0.0")+" KB/s";
    }

    void Button(int id, string text, int x, int y, int width, bool primary = false)
    {
        targets[id] = new RectangleF(x,y,width,32);
        var fill = primary ? (hover == id ? Color.White : ink) : (hover == id ? raised : panel);
        Box(x,y,width,32,6,fill,!primary);
        Label(text,x,y+16,width,primary ? background : ink,sans,13,center);
    }

    void Header()
    {
        Wave(canvas,24,20,24,ink);
        Label("Pulse",58,32,75,ink,strong,19);
        Label("/",124,32,18,muted,mono,15);
        Label("System monitor",149,32,136,secondary);
        Box(285,30,5,5,2.5f,paused ? muted : ink);
        Label(paused ? "Paused" : "Live",298,32,68,secondary,mono,12);
        Button(4,"",592,16,112);
        Label("Overlay",605,32,62,ink);
        Box(668,25,24,14,7,overlay.Visible ? ink : Hex("3F3F46"));
        Box(overlay.Visible ? 680 : 670,27,10,10,5,overlay.Visible ? background : ink);
        Button(5,"",714,16,232);
        Label(recording ? "Press keys · Esc cancels" : "Change key",726,32,206,secondary);
        if (!recording) Label(ShortcutName,803,32,131,ink,mono,12,right);
        Button(3,paused ? "Resume" : "Pause",956,16,100,paused);
        Line(0,64,1080,edge);
    }

    static string Usage(double value)
    {
        return value < 0 ? "—" : value.ToString("0") + "%";
    }

    void Card(int index, string model, string left, string detail)
    {
        int x = 24+index*348;
        if (index > 0)
            using (var pen = new Pen(edge)) canvas.DrawLine(pen,x-6,85,x-6,235);
        Chip(x+16,98,index,secondary);
        Label(labels[index],x+50,110,52,ink,strong,14);
        Label(model,x+97,110,219,secondary,sans,12,right);
        Label(Usage(metrics[index](history.Last())),x+18,160,119,ink,mono,34);
        Plot(x+144,140,171,41,metrics[index],100,secondary);
        Label(left,x+19,210,150,muted,mono,12);
        Label(detail,x+154,210,162,secondary,mono,12,right);
    }

    void Stroke(List<PointF> points, Color color, int style)
    {
        if (points.Count == 0) return;
        if (points.Count > 1)
            using (var pen = SeriesPen(color,style)) canvas.DrawLines(pen,points.ToArray());
        var end = points.Last();
        Box(end.X-2,end.Y-2,4,4,2,color);
    }

    static Pen SeriesPen(Color color, int style)
    {
        var pen = new Pen(color,1.5f) { LineJoin = LineJoin.Round };
        if (style == 1) pen.DashPattern = new float[] {5,3};
        if (style == 2) pen.DashPattern = new float[] {1.5f,2};
        return pen;
    }

    void HistoryPanel(Sample latest)
    {
        Box(24,252,649,height-314,8,panel,true);
        Label("Performance",44,280,195,ink,strong,15);
        Box(504,266,151,29,6,background,true);
        for (int i=0;i<3;i++)
        {
            int x = 506+i*49;
            targets[i] = new RectangleF(x,267,49,27);
            bool selected = seconds == periods[i];
            if (selected || hover == i) Box(x,268,49,25,6,raised);
            Label(new[]{"30s","1m","5m"}[i],x,280,49,selected ? ink : secondary,mono,12,center);
        }
        int bottom = height-105;
        int graphHeight = bottom-354;
        for (int i=0;i<=4;i++)
        {
            float y = (float)Math.Round(354+graphHeight*i/4f);
            Label((100-i*25)+"%",35,y,43,muted,mono,11,right);
            Line(92,y,644,edge);
        }
        for (int i=0;i<3;i++)
        {
            int x = 44+i*116;
            targets[7+i] = new RectangleF(x-5,303,108,30);
            if (hover == 7+i) Box(x-5,303,108,30,6,raised);
            using (var pen = SeriesPen(visibleMetrics[i] ? tones[i] : muted,i))
                canvas.DrawLine(pen,x,318,x+20,318);
            Label(labels[i],x+27,318,33,visibleMetrics[i] ? ink : muted,mono,12);
            Label(visibleMetrics[i] ? Usage(metrics[i](latest)) : "Off",x+62,318,42,secondary,mono,12);
            if (visibleMetrics[i]) Plot(92,354,552,graphHeight,metrics[i],100,tones[i],i);
        }
        for (int i=0;i<=4;i++)
        {
            int age = (int)Math.Round(span*(4-i)/4);
            Label(i==4 ? "Now" : "-"+age+"s",66+i*138,bottom+22,52,muted,mono,11,center);
        }
        if (cursorX < 92 || cursorX > 644) return;
        double target = latest.time - span*(644-cursorX)/552;
        if (target < history[0].time - .5) return;
        var sample = history.Where(p=>p.time >= latest.time-span).OrderBy(p=>Math.Abs(p.time-target)).First();
        float px = 644-(float)((latest.time-sample.time)*552/span);
        using (var pen = new Pen(muted)) canvas.DrawLine(pen,px,354,px,bottom);
        float left = px > 498 ? px-146 : px+10;
        Box(left,365,136,106,6,background,true);
        Label(Math.Round(latest.time-sample.time)+"s ago",left+12,383,110,muted,mono,12);
        for (int i=0;i<3;i++)
        {
            Label(labels[i],left+12,408+i*22,40,secondary,mono,12);
            Label(Usage(metrics[i](sample)),left+55,408+i*22,69,ink,mono,12,right);
        }
    }
    void DrawDashboard()
    {
        var s = history.Last();
        targets.Clear();
        Header();
        var recent = history.Where(p => p.time >= s.time-seconds).ToArray();
        span = Math.Min(seconds,Math.Max(8,Math.Ceiling((s.time-history[0].time)/4)*4));
        Box(24,84,1032,152,8,panel,true);
        Card(0,processor,Environment.ProcessorCount+" threads","Peak "+Usage(recent.Max(p=>p.cpu)));
        Card(1,s.graphics,s.temperature,s.vram);
        Card(2,"Physical memory",s.total > 0 ? s.used.ToString("0.0")+" GiB used" : "—",
            s.total > 0 ? (s.total-s.used).ToString("0.0")+" GiB free" : "—");
        HistoryPanel(s);
        Box(689,252,367,138,8,panel,true);
        Label("Network",707,279,145,ink,strong,15);
        Label("All adapters",877,279,160,muted,sans,12,right);
        for (int i=0;i<2;i++)
        {
            int x = 708+i*177;
            Label(i==0 ? "Download" : "Upload",x,308,148,secondary,sans,12);
            Label(Rate(i==0 ? s.down : s.up),x,332,158,ink,mono,17);
            Func<Sample,double> metric = p=>i==0 ? p.down : p.up;
            Line(x,374,x+150,edge);
            Plot(x,351,150,23,metric,Math.Max(1000,recent.Max(metric)*1.1),secondary);
        }
        Box(689,406,367,height-468,8,panel,true);
        Label("Storage",707,431,130,ink,strong,15);
        Label("Used / Total",889,431,148,muted,sans,12,right);
        int y = 461;
        foreach (var disk in s.disks)
        {
            float ratio = (float)(disk.used/disk.total);
            Label(disk.name,708,y,30,ink,mono);
            Label(ratio.ToString("0%"),744,y,62,ratio >= .9 ? ink : muted,mono,12);
            Label(string.Format("{0:0.0} / {1:0.0} GiB",disk.used,disk.total),817,y,220,secondary,mono,12,right);
            Box(708,y+13,329,4,2,edge);
            Box(708,y+13,329*ratio,4,2,ratio >= .9 ? ink : secondary);
            y += 42;
        }
        int footer = height-31;
        var uptime = TimeSpan.FromMilliseconds(GetTickCount64());
        Label("v"+currentVersion.ToString(3),24,footer,76,muted,mono,12);
        string hint = localOnly && notice == "" ? "Shortcut works only while Pulse has focus." : notice;
        Label(hint == "" ? string.Format("Uptime  {0}d {1:00}h {2:00}m",uptime.Days,uptime.Hours,uptime.Minutes) : hint,
            114,footer,410,secondary,mono,12);
        Label(updateStatus,520,footer,358,muted,mono,12,right);
        Button(6,checking ? "Checking…" : pending == null ? "Check for updates" : "Restart to update",
            895,footer-16,161,pending != null);
        if (checking) targets.Remove(6);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        canvas = e.Graphics;
        canvas.Clear(background);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        height = 648 + (history.Count == 0 ? 0 : Math.Max(0,history.Last().disks.Count-3)*42);
        scale = Math.Min(ClientSize.Width/1080f,ClientSize.Height/(float)height);
        if (scale <= 0) return;
        offsetX = (ClientSize.Width-1080*scale)/2;
        offsetY = (ClientSize.Height-height*scale)/2;
        canvas.TranslateTransform(offsetX,offsetY);
        canvas.ScaleTransform(scale,scale);
        if (history.Count > 0) DrawDashboard();
        else Label("Reading system data…",32,55,600,ink,sans,14);
    }

    int ControlAt(Point point)
    {
        float x = (point.X-offsetX)/scale, y = (point.Y-offsetY)/scale;
        foreach (var target in targets)
            if (target.Value.Contains(x,y)) return target.Key;
        return -1;
    }

    void TrackPointer(Point point)
    {
        int next = ControlAt(point);
        float y = (point.Y-offsetY)/scale;
        float nextX = y >= 354 && y <= height-105 ? (point.X-offsetX)/scale : -1;
        if (nextX < 92 || nextX > 644) nextX = -1;
        if (next == hover && nextX == cursorX) return;
        hover = next;
        cursorX = nextX;
        Cursor = hover >= 0 ? Cursors.Hand : cursorX >= 0 ? Cursors.Cross : Cursors.Default;
        Invalidate();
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
            ClientSize = new Size(282, 144);
            BackColor = background;
            // WinForms initializes the layered window only for opacity below 1.
            Opacity = 0.98;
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
                options.ExStyle |= 0x20 | 0x80 | 0x08000000;
                return options;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(edge)) g.DrawRectangle(pen,0,0,281,143);
            Wave(g,12,11,17,ink);
            Write(g,"Pulse",36,19,66,14,ink,strong);
            Write(g,dashboard.paused ? "Paused" : dashboard.ShortcutName,103,19,166,12,secondary,mono,right);
            var s = dashboard.history.LastOrDefault();
            if (s == null) return;
            string[] details = { "",s.temperature,s.total > 0 ? s.used.ToString("0.0")+" GiB" : "" };
            for (int i=0;i<3;i++)
            {
                int y = 48+i*23;
                double usage = metrics[i](s);
                Write(g,labels[i],13,y,39,13,secondary,mono);
                Write(g,Usage(usage),53,y,42,13,ink,mono,right);
                using (var track = new Pen(edge,3))
                using (var bar = new Pen(ink,3))
                {
                    g.DrawLine(track,111,y,189,y);
                    if (usage > 0) g.DrawLine(bar,111,y,111+(float)usage*.78f,y);
                }
                Write(g,details[i],194,y,75,12,secondary,mono,right);
            }
            Write(g,"↓ "+Rate(s.down),13,123,128,12,ink,mono);
            Write(g,"↑ "+Rate(s.up),141,123,128,12,ink,mono,right);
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
        int dark = 1;
        DwmSetWindowAttribute(Handle,20,ref dark,sizeof(int));
        int caption = ColorTranslator.ToWin32(background);
        int frame = ColorTranslator.ToWin32(edge);
        DwmSetWindowAttribute(Handle,35,ref caption,sizeof(int));
        DwmSetWindowAttribute(Handle,34,ref frame,sizeof(int));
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
            if (installed.Name != "Pulse") throw new InvalidDataException();
            if (installed.Version < currentVersion)
            {
                File.Copy(Application.ExecutablePath, temp);
                File.Replace(temp, target, null);
            }

            // Another updater may have already installed this version while Pulse was closing.
            if (restart)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(target)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(target))
                    });
                }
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

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    Icon PulseIcon()
    {
        using (var bitmap = new Bitmap(64,64))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(background);
            Wave(graphics,6,6,52,ink);
            IntPtr handle = bitmap.GetHicon();
            try { return (Icon)Icon.FromHandle(handle).Clone(); }
            finally { DestroyIcon(handle); }
        }
    }

    public Pulse()
    {
        overlay = new Overlay(this);
        Icon = PulseIcon();
        FormClosed += (sender,e) => { timer.Stop(); updateTimer.Stop(); overlay.Dispose(); InstallOnExit(); };
        Deactivate += (sender,e) => { recording = false; Invalidate(); };
        Text = "Pulse";
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = background;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(880,550);
        var area = Screen.PrimaryScreen.WorkingArea;
        ClientSize = new Size(Math.Min(1080,area.Width-40),Math.Min(648,area.Height-70));
        timer.Tick += (sender,e) => RefreshData();
        updateTimer.Tick += (sender,e) => CheckUpdates();
        Shown += (sender,e) => { RefreshData(); timer.Start(); CheckUpdates(); updateTimer.Start(); };
        MouseMove += (sender,e) => TrackPointer(e.Location);
        MouseLeave += (sender,e) => TrackPointer(new Point(-1,-1));
        MouseClick += (sender,e) => {
            if (history.Count == 0 || e.Button != MouseButtons.Left) return;
            int action = ControlAt(e.Location);
            recording = action == 5 && !recording;
            notice = "";
            Invalidate();
            if (action == 5) return;
            if (action >= 7)
            {
                int index = action-7;
                if (visibleMetrics[index] && visibleMetrics.Count(v=>v) == 1)
                    for (int i=0;i<3;i++) visibleMetrics[i] = true;
                else visibleMetrics[index] = !visibleMetrics[index];
                return;
            }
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
            else if (action >= 0) { seconds = periods[action]; Invalidate(); }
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
