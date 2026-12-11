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
    readonly Color background = Hex("0C1017"), panel = Hex("151B25"), edge = Hex("2B323D"),
        ink = Hex("F3F6FB"), muted = Hex("A2ADBF"), mint = Hex("54E8BF"), violet = Hex("B399FF"),
        gold = Hex("FFBC66"), blue = Hex("69BDFF");
    Graphics canvas;
    float scale, offsetX, offsetY;
    int height = 800;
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
            if (p.time < now - span) continue;
            if (value < 0)
            {
                Stroke(points, y+h, h, color);
                points.Clear();
                continue;
            }
            points.Add(new PointF(x+w*(float)(1-(now-p.time)/span),y+h*(float)(1-value/max)));
        }
        Stroke(points,y+h,h,color);
    }

    void Stroke(List<PointF> points, float baseline, float plotHeight, Color color)
    {
        if (points.Count == 0) return;
        var end = points.Last();
        if (points.Count > 1)
        {
            using (var pen = new Pen(color,2.2f) { LineJoin = LineJoin.Round })
            using (var fill = new LinearGradientBrush(new PointF(0,baseline-plotHeight-1),new PointF(0,baseline+1),
                Color.FromArgb(52,color),Color.FromArgb(4,color)))
            {
                canvas.DrawLines(pen, points.ToArray());
                points.Add(new PointF(end.X,baseline));
                points.Add(new PointF(points[0].X,baseline));
                canvas.FillPolygon(fill,points.ToArray());
            }
        }
        Box(end.X-3,end.Y-3,6,6,3,color);
    }

    int hover = -1;
    float cursorX = -1;
    readonly bool[] visibleMetrics = { true, true, true };
    readonly int[] periods = { 30, 60, 300 };
    readonly Color raised = Hex("28323F"), grid = Hex("29313C");
    readonly Dictionary<int, RectangleF> targets = new Dictionary<int, RectangleF>();

    void Center(string text, float x, float y, float w, float size, Color color, bool bold = true)
    {
        format.Alignment = StringAlignment.Center;
        using (var font = new Font("Segoe UI",size,bold ? FontStyle.Bold : FontStyle.Regular,GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(color))
            canvas.DrawString(text,font,brush,new RectangleF(x,y-size,w,size*2),format);
    }

    void Button(int id, string caption, int x, int y, int width, int h, bool active = false)
    {
        targets[id] = new RectangleF(x,y,width,h);
        Color fill = active ? mint : (hover == id ? raised : panel);
        Box(x,y,width,h,9,fill,!active);
        Center(caption,x,y+h/2-1,width,14,active ? background : ink);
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

    void Header()
    {
        Wave(canvas,32,21,37,mint);
        LabelAt("Pulse",81,38,116,29,ink,true);
        Box(182,26,1,26,1,edge);
        LabelAt("System monitor",202,38,180,16,muted);
        Button(4,"",586,20,126,40);
        LabelAt("Overlay",601,39,66,14,ink,true);
        Box(664,31,34,18,9,overlay.Visible ? mint : Hex("475365"));
        Box(overlay.Visible ? 683 : 667,34,12,12,6,overlay.Visible ? background : ink);
        Button(5,recording ? "Press keys · Esc cancels" : "Change key    " + ShortcutName,724,20,256,40);
        Button(3,paused ? "▶   Resume" : "Ⅱ   Pause",992,20,136,40,paused);
        Line(32,79,1128,edge);
        LabelAt("Overview",32,118,180,29,ink,true);
        var status = paused ? gold : mint;
        Box(184,115,8,8,4,status);
        LabelAt(paused ? "Paused" : "Live",200,118,80,14,status,true);
        string hint = localOnly && notice == "" ? "Shortcut works only while Pulse has focus." : notice;
        LabelAt(hint,294,118,564,14,gold);
        var uptime = TimeSpan.FromMilliseconds(GetTickCount64());
        LabelAt(string.Format("Uptime    {0}d  {1:00}h  {2:00}m",uptime.Days,uptime.Hours,uptime.Minutes),
            862,118,266,15,muted,false,true);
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

    static string Usage(double value)
    {
        return value < 0 ? "—" : value.ToString("0") + "%";
    }

    void Card(int index, string title, string model, Color color, double usage,
        string key, string value, string key2, string value2)
    {
        int x = 32 + index*370;
        Box(x,156,356,194,18,panel,true);
        Box(x+20,177,38,38,11,Color.FromArgb(28,color));
        Chip(x+27,184,index,color);
        LabelAt(title,x+70,195,150,20,ink,true);
        LabelAt(model,x+20,240,214,14,muted);
        int cx = x+287;
        const int cy = 222;
        using (var track = new Pen(raised,9))
        using (var arc = new Pen(color,9) {StartCap=LineCap.Round,EndCap=LineCap.Round})
        {
            canvas.DrawEllipse(track,cx-45,cy-45,90,90);
            if (usage > 0) canvas.DrawArc(arc,cx-45,cy-45,90,90,-90,(float)Math.Min(360,usage*3.6));
        }
        Center(Usage(usage),cx-42,cy-1,84,usage >= 99.5 ? 23 : 27,ink);
        Line(x+20,282,x+336,edge);
        LabelAt(key,x+20,300,146,13,muted);
        LabelAt(value,x+20,323,148,16,ink,true);
        LabelAt(key2,x+178,300,158,13,muted);
        LabelAt(value2,x+178,323,158,16,ink,true);
    }

    static string Rate(double bytes)
    {
        if (bytes < 0) return "—";
        return bytes >= 1000000 ? (bytes/1000000).ToString("0.00")+" MB/s" :
            (bytes/1000).ToString("0.0")+" KB/s";
    }

    double span;

    void HistoryPanel(Sample s)
    {
        Box(32,366,694,height-440,18,panel,true);
        LabelAt("Performance history",56,401,340,20,ink,true);
        Box(517,383,187,38,11,background);
        for (int i=0;i<3;i++)
        {
            int x = 521+i*60;
            targets[i] = new RectangleF(x,386,59,32);
            bool selected = seconds == periods[i];
            if (selected || hover == i) Box(x,386,59,32,8,selected ? raised : panel);
            Center(new[]{"30s","1m","5m"}[i],x,401,59,14,selected ? ink : muted);
        }
        Color[] colors = {mint,violet,gold};
        string[] names = {"CPU","GPU","RAM"};
        Func<Sample,double>[] metrics = {p=>p.cpu,p=>p.gpu,p=>p.ram};
        int bottom = height-122;
        int graphHeight = bottom-485;
        for (int i=0;i<=4;i++)
        {
            float y = 485+graphHeight*i/4f;
            LabelAt((100-i*25)+"%",45,y,49,13,muted,false,true);
            using (var pen = new Pen(grid) { DashPattern = new float[]{4,5} })
                canvas.DrawLine(pen,108,y,694,y);
        }
        for (int i=0;i<3;i++)
        {
            int x = 56+i*113;
            targets[7+i] = new RectangleF(x-5,428,108,32);
            if (hover == 7+i) Box(x-5,428,108,32,8,raised);
            Box(x+2,440,9,9,5,visibleMetrics[i] ? colors[i] : muted);
            LabelAt(names[i],x+19,443,46,14,visibleMetrics[i] ? ink : muted,true);
            LabelAt(visibleMetrics[i] ? Usage(metrics[i](s)) : "Off",x+62,443,44,14,muted);
            if (visibleMetrics[i]) Plot(108,485,586,graphHeight,metrics[i],100,colors[i]);
        }
        for (int i=0;i<=4;i++)
        {
            int age = (int)Math.Round(span*(4-i)/4);
            Center(i==4 ? "Now" : age+"s ago",73+i*146.5f,bottom+23,70,12,muted,false);
        }
        if (cursorX < 108 || cursorX > 694) return;
        double target = s.time - span*(694-cursorX)/586;
        if (target < history[0].time - 0.5) return;
        var sample = history.Where(p=>p.time >= s.time-span).OrderBy(p=>Math.Abs(p.time-target)).First();
        float px = 694-(float)((s.time-sample.time)*586/span);
        using (var pen = new Pen(muted)) canvas.DrawLine(pen,px,485,px,bottom);
        float left = px > 536 ? px-155 : px+10;
        Box(left,493,145,116,10,background,true);
        LabelAt(Math.Round(s.time-sample.time)+"s ago",left+14,512,115,13,muted);
        for (int i=0;i<3;i++)
        {
            LabelAt(names[i],left+14,538+i*24,55,14,colors[i],true);
            LabelAt(Usage(metrics[i](sample)),left+68,538+i*24,62,14,ink,true,true);
        }
    }

    void DrawDashboard()
    {
        var s = history.Last();
        targets.Clear();
        Header();
        var recent = history.Where(p => p.time >= s.time-seconds).ToArray();
        span = Math.Min(seconds,Math.Max(8,Math.Ceiling((s.time-history[0].time)/4)*4));
        Card(0,"CPU",processor,mint,s.cpu,"Logical processors",Environment.ProcessorCount.ToString(),
            "Peak usage",Usage(recent.Max(p=>p.cpu)));
        Card(1,"GPU",s.graphics,violet,s.gpu,"Temperature",s.temperature,"Video memory",s.vram);
        Card(2,"Memory",s.total > 0 ? s.total.ToString("0.0")+" GiB usable RAM" : "Physical RAM",gold,
            s.ram,"In use",s.total > 0 ? s.used.ToString("0.0")+" GiB" : "—",
            "Available",s.total > 0 ? (s.total-s.used).ToString("0.0")+" GiB" : "—");
        HistoryPanel(s);

        Box(742,366,386,160,18,panel,true);
        LabelAt("Network",764,396,170,19,ink,true);
        LabelAt("All adapters",950,396,156,13,muted,false,true);
        for (int i=0;i<2;i++)
        {
            int x = 764+i*183;
            var color = i==0 ? blue : violet;
            LabelAt(i==0 ? "↓  Download" : "↑  Upload",x,430,155,14,color,true);
            LabelAt(Rate(i==0 ? s.down : s.up),x,457,168,21,ink,true);
            Func<Sample,double> metric = p=>i==0 ? p.down : p.up;
            Line(x,509,x+155,edge);
            Plot(x,481,155,28,metric,Math.Max(1000,recent.Max(metric)*1.1),color);
        }

        Box(742,542,386,height-616,18,panel,true);
        LabelAt("Storage",764,572,165,19,ink,true);
        LabelAt("Used / Total",950,572,156,13,muted,false,true);
        int y = 606;
        foreach (var disk in s.disks)
        {
            float ratio = (float)(disk.used/disk.total);
            var color = ratio >= .9 ? Hex("FF906B") : blue;
            LabelAt(disk.name,764,y,32,15,ink,true);
            LabelAt(ratio.ToString("0%"),798,y,68,14,color,true);
            LabelAt(string.Format("{0:0.0} / {1:0.0} GiB",disk.used,disk.total),870,y,236,14,muted,false,true);
            Box(764,y+15,342,6,3,raised);
            Box(764,y+15,342*ratio,6,3,color);
            y += 42;
        }
        int footer = height-38;
        LabelAt("Pulse   v" + currentVersion.ToString(3),34,footer,235,14,muted,true);
        LabelAt(updateStatus,420,footer,506,14,muted,false,true);
        Button(6,checking ? "Checking…" : pending == null ? "Check for updates" : "Restart to update",
            946,footer-18,182,38,pending != null);
        if (checking) targets.Remove(6);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        canvas = e.Graphics;
        canvas.Clear(background);
        canvas.SmoothingMode = SmoothingMode.AntiAlias;
        canvas.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        height = 800 + (history.Count == 0 ? 0 : Math.Max(0,history.Last().disks.Count-3)*42);
        scale = Math.Min(ClientSize.Width/1160f,ClientSize.Height/(float)height);
        if (scale <= 0) return;
        offsetX = (ClientSize.Width-1160*scale)/2;
        offsetY = (ClientSize.Height-height*scale)/2;
        canvas.TranslateTransform(offsetX,offsetY);
        canvas.ScaleTransform(scale,scale);
        if (history.Count > 0) DrawDashboard();
        else LabelAt("Reading system data…",32,55,600,22,ink,true);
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
        float nextX = y >= 485 && y <= height-122 ? (point.X-offsetX)/scale : -1;
        if (nextX < 108 || nextX > 694) nextX = -1;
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
            BackColor = owner.background;
            Opacity = 0.93;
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

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Wave(g,12,10,19,dashboard.mint);
            var s = dashboard.history.LastOrDefault();
            using (var bold = new Font("Segoe UI",14,FontStyle.Bold,GraphicsUnit.Pixel))
            using (var regular = new Font("Segoe UI",13,FontStyle.Regular,GraphicsUnit.Pixel))
            {
                TextRenderer.DrawText(g,"Pulse",bold,new Point(36,9),dashboard.ink);
                TextRenderer.DrawText(g,dashboard.paused ? "Paused" : dashboard.ShortcutName,regular,
                    new Rectangle(84,8,186,23),dashboard.muted,TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                if (s == null) return;
                double[] values = {s.cpu,s.gpu,s.ram};
                Color[] colors = {dashboard.mint,dashboard.violet,dashboard.gold};
                string[] details = { "",s.temperature,s.total > 0 ? s.used.ToString("0.0")+" GiB" : "" };
                string[] labels = {"CPU","GPU","RAM"};
                for (int i=0;i<3;i++)
                {
                    int y = 38+i*24;
                    TextRenderer.DrawText(g,labels[i],bold,new Point(10,y),colors[i]);
                    TextRenderer.DrawText(g,Usage(values[i]),bold,new Point(55,y),dashboard.ink);
                    using (var track = new Pen(dashboard.raised,5))
                    using (var bar = new Pen(colors[i],5))
                    {
                        g.DrawLine(track,112,y+10,193,y+10);
                        if (values[i] > 0) g.DrawLine(bar,112,y+10,112+(float)values[i]*.81f,y+10);
                    }
                    TextRenderer.DrawText(g,details[i],regular,new Rectangle(197,y,73,20),
                        dashboard.ink,TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                }
                TextRenderer.DrawText(g,"↓ "+Rate(s.down),bold,new Point(10,114),dashboard.blue);
                TextRenderer.DrawText(g,"↑ "+Rate(s.up),bold,new Point(147,114),dashboard.violet);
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
        int dark = 1;
        DwmSetWindowAttribute(Handle,20,ref dark,sizeof(int));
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
            Wave(graphics,6,6,52,mint);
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
        Text = "Pulse  •  PC Dashboard";
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = background;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(740,540);
        var area = Screen.PrimaryScreen.WorkingArea;
        ClientSize = new Size(Math.Min(1160,area.Width-40),Math.Min(800,area.Height-70));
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
