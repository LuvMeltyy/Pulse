using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Net;
using System.Reflection;
using System.IO.Pipes;
using System.Globalization;

[assembly: AssemblyTitle("Pulse")]
[assembly: AssemblyProduct("Pulse")]
[assembly: AssemblyDescription("Pulse")]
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

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    class FrameStats
    {
        public string app = "Focus a game";
        public double fps = -1, frame = -1, low = -1;
    }

    class FrameReader
    {
        class Chain
        {
            public string name;
            public readonly Queue<Tuple<long,double>> times = new Queue<Tuple<long,double>>();
        }

        readonly Dictionary<string,Chain> chains = new Dictionary<string,Chain>();
        readonly Stopwatch timer = Stopwatch.StartNew();
        int column = -1, target;

        public void Select(int pid)
        {
            lock (chains)
            {
                if (target == pid) return;
                target = pid;
                chains.Clear();
            }
        }

        public void Read(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            var cells = line.Split(',');
            if (column < 0)
            {
                column = Array.FindIndex(cells,c=>c.Trim().Equals("MsBetweenPresents",StringComparison.OrdinalIgnoreCase));
                return;
            }
            int pid;
            double ms;
            if (cells.Length <= column || cells.Length < 3 || !int.TryParse(cells[1],out pid) ||
                !double.TryParse(cells[column],NumberStyles.Float,CultureInfo.InvariantCulture,out ms) ||
                !(ms > 0 && ms < 60000)) return;
            lock (chains)
            {
                if (pid != target) return;
                Chain chain;
                if (!chains.TryGetValue(cells[2],out chain))
                {
                    if (chains.Count >= 128) return;
                    chain = new Chain { name = cells[0].Trim('"') };
                    chains.Add(cells[2],chain);
                }
                chain.times.Enqueue(Tuple.Create(timer.ElapsedMilliseconds,ms));
                while (chain.times.Count > 30000) chain.times.Dequeue();
            }
        }

        public FrameStats Snapshot()
        {
            lock (chains)
            {
                long now = timer.ElapsedMilliseconds;
                foreach (var chain in chains.Values)
                    while (chain.times.Count > 0 && chain.times.Peek().Item1 < now-10000) chain.times.Dequeue();
                foreach (var key in chains.Where(c=>c.Value.times.Count==0).Select(c=>c.Key).ToList()) chains.Remove(key);
                var main = chains.Values.OrderByDescending(c=>c.times.Count(t=>t.Item1 >= now-1000)).FirstOrDefault();
                if (main == null) return new FrameStats();
                var recent = main.times.Where(t=>t.Item1 >= now-1000).ToArray();
                if (recent.Length == 0) return new FrameStats();
                double average = recent.Average(t=>t.Item2);
                var result = new FrameStats { app=main.name, fps=1000/average, frame=average };
                if (main.times.Count >= 100)
                {
                    int count = (main.times.Count+99)/100;
                    result.low = 1000/main.times.Select(t=>t.Item2).OrderByDescending(t=>t).Take(count).Average();
                }
                return result;
            }
        }
    }

    // Only the capture process needs permission to start a Windows trace.
    static void CaptureFrames(string token)
    {
        Guid session;
        if (!Guid.TryParseExact(token,"N",out session)) return;
        using (var pipe = new NamedPipeClientStream(".","PulseFrames"+token,PipeDirection.Out,
            PipeOptions.None,System.Security.Principal.TokenImpersonationLevel.Anonymous))
        {
            pipe.Connect(5000);
            using (var writer = new StreamWriter(pipe) { AutoFlush = true })
            using (var binary = typeof(Pulse).Assembly.GetManifestResourceStream("PresentMon.exe"))
            {
                string folder = Path.Combine(dataFolder,"Capture");
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder,"PresentMon-2.6.1.exe");
                if (!File.Exists(path))
                {
                    string temp = path+"."+token;
                    using (var file = new FileStream(temp,FileMode.CreateNew,FileAccess.Write)) binary.CopyTo(file);
                    try { File.Move(temp,path); }
                    catch (IOException) { File.Delete(temp); if (!File.Exists(path)) throw; }
                }
                using (var file = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                using (var hash = System.Security.Cryptography.SHA256.Create())
                {
                    if (BitConverter.ToString(hash.ComputeHash(file)).Replace("-","") !=
                        "809C339627136CB618B1C702A330045614D90BED42A9A4C74F0D817D8142845A") throw new InvalidDataException();
                    string args = "--session_name Pulse"+token;
                    var info = new ProcessStartInfo(path,args+
                        " --output_stdout --v1_metrics --no_console_stats --no_track_display --no_track_input --no_track_gpu")
                    {
                        UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory,
                        RedirectStandardOutput=true, RedirectStandardError=true
                    };
                    var reader = new FrameReader();
                    using (var process = new Process { StartInfo=info })
                    {
                        process.OutputDataReceived += (sender,e)=>reader.Read(e.Data);
                        process.Start();
                        process.BeginOutputReadLine();
                        var errors = process.StandardError.ReadToEndAsync();
                        try
                        {
                            while (!process.WaitForExit(250))
                            {
                                int foreground;
                                GetWindowThreadProcessId(GetForegroundWindow(),out foreground);
                                if (foreground > 0 && foreground != pulsePid) reader.Select(foreground);
                                var stats = reader.Snapshot();
                                writer.WriteLine(string.Join("|",stats.app,stats.fps.ToString(CultureInfo.InvariantCulture),
                                    stats.frame.ToString(CultureInfo.InvariantCulture),stats.low.ToString(CultureInfo.InvariantCulture)));
                            }
                            writer.WriteLine(errors.Result.IndexOf("access denied",StringComparison.OrdinalIgnoreCase)>=0 ?
                                "denied" : "failed");
                        }
                        finally
                        {
                            if (!process.HasExited)
                            {
                                var stop = new ProcessStartInfo(path,args+" --terminate_existing_session")
                                    {UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Environment.SystemDirectory};
                                using (var closer = Process.Start(stop)) closer.WaitForExit(2500);
                                if (!process.WaitForExit(2500)) process.Kill();
                            }
                        }
                    }
                }
            }
        }
    }

    static int pulsePid;
    NamedPipeServerStream connection;
    FrameStats frames = new FrameStats { app="FPS capture off" };
    bool startingFrames, captureRunning;

    async void StartFrames()
    {
        if (startingFrames || captureRunning) return;
        startingFrames = true;
        frames = new FrameStats { app="Starting capture…" };
        Invalidate();
        string token = Guid.NewGuid().ToString("N");
        try
        {
            using (var pipe = new NamedPipeServerStream("PulseFrames"+token,PipeDirection.In,1,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous))
            {
                connection = pipe;
                var wait = System.Threading.Tasks.Task.Factory.FromAsync(pipe.BeginWaitForConnection,pipe.EndWaitForConnection,null);
                var start = new ProcessStartInfo(Application.ExecutablePath,"--frames "+token+" "+Process.GetCurrentProcess().Id)
                    { UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory };
                using (var helper = Process.Start(start))
                {
                    if (await System.Threading.Tasks.Task.WhenAny(wait,System.Threading.Tasks.Task.Delay(10000)) != wait)
                        throw new IOException();
                    await wait;
                    using (var input = new StreamReader(pipe))
                    {
                        while (!IsDisposed)
                        {
                            var line = await input.ReadLineAsync();
                            if (line == null || line == "failed") throw new IOException();
                            if (line == "denied") { frames = new FrameStats { app="Access denied" }; break; }
                            var fields = line.Split('|');
                            if (fields.Length != 4) continue;
                            frames = new FrameStats { app=fields[0], fps=double.Parse(fields[1],CultureInfo.InvariantCulture),
                                frame=double.Parse(fields[2],CultureInfo.InvariantCulture),low=double.Parse(fields[3],CultureInfo.InvariantCulture) };
                            captureRunning = true;
                            startingFrames = false;
                        }
                    }
                }
            }
        }
        catch (System.ComponentModel.Win32Exception) { frames = new FrameStats { app="FPS capture off" }; }
        catch (Exception) { frames = new FrameStats { app=captureRunning ? "FPS capture off" : "Capture unavailable" }; }
        finally
        {
            connection = null;
            startingFrames = captureRunning = false;
            if (!IsDisposed) Invalidate();
        }
    }

    static readonly string[] fields = {"FPS","Frame time","1% low","Ping","Jitter","Packet loss",
        "CPU","GPU","GPU temp","VRAM","RAM","RAM used","Download","Upload","CPU temp"};
    readonly bool[] shown = {true,false,false,true,false,false,true,true,true,false,true,false,true,true,true};
    string pingTarget = "1.1.1.1";
    readonly Queue<int> replies = new Queue<int>();
    bool editing, frameHistory;
    bool[] previousRows;
    readonly TextBox address = new TextBox { BackColor=raised, ForeColor=ink, BorderStyle=BorderStyle.FixedSingle,
        Font=new Font("Consolas",10), MaxLength=45, Visible=false };
    readonly string preferences = Path.Combine(dataFolder,"display.txt");

    void LoadDisplay()
    {
        try
        {
            if (!File.Exists(preferences)) return;
            var lines = File.ReadAllLines(preferences);
            IPAddress ip;
            if (lines.Length < 2 || !IPAddress.TryParse(lines[0],out ip) ||
                (lines[1].Length != shown.Length && lines[1].Length != shown.Length-1) || !lines[1].Contains('1')) return;
            if (lines.Length >= 3) layout = LayoutOptions.Parse(lines[2],lines[1].Length);
            pingTarget = ip.ToString();
            for (int i=0;i<lines[1].Length;i++) shown[i] = lines[1][i]=='1';
            if (lines[1].Length<shown.Length) shown[14]=shown[8];
        }
        catch (IOException) {}
        catch (UnauthorizedAccessException) {}
    }

    void DisplaySettings()
    {
        if (!editing)
        {
            previousLayout = layout.Copy();
            previousRows = (bool[])shown.Clone();
            editing = true;
            address.Text = pingTarget;
            address.Visible = true;
        }
        else
        {
            IPAddress ip;
            if (!IPAddress.TryParse(address.Text.Trim(),out ip) || ip.Equals(IPAddress.Any) ||
                ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast))
            {
                notice = "Enter a valid IPv4 or IPv6 address.";
                address.Focus();
                return;
            }
            if (ip.ToString()!=pingTarget)
            {
                pingTarget=ip.ToString();
                replies.Clear();
            }
            editing=false;
            address.Visible=false;
            try
            {
                Directory.CreateDirectory(dataFolder);
                string temp = preferences+"."+Guid.NewGuid().ToString("N");
                File.WriteAllLines(temp,new[]{pingTarget,string.Concat(shown.Select(b=>b?"1":"0")),layout.Serialize()});
                if (File.Exists(preferences)) File.Replace(temp,preferences,null);
                else File.Move(temp,preferences);
            }
            catch (Exception) { notice="Settings active for this session only."; }
        }
        Invalidate();
    }

    static int Probe(string target)
    {
        try
        {
            using (var probe = new Ping())
            {
                var response=probe.Send(IPAddress.Parse(target),850);
                return response.Status==IPStatus.Success ? (int)response.RoundtripTime : -1;
            }
        }
        catch (PingException) { return -2; }
        catch (System.Net.Sockets.SocketException) { return -2; }
    }

    void RecordPing(Sample s,int reply)
    {
        if (reply == -2) { s.pingState="Unavailable"; return; }
        replies.Enqueue(reply);
        if (replies.Count>60) replies.Dequeue();
        s.latency=reply;
        s.pingState=reply < 0 ? "Timeout" : "";
        s.loss=100.0*replies.Count(v=>v<0)/replies.Count;
        var ok=replies.Where(v=>v>=0).ToArray();
        if (ok.Length>1) s.jitter=ok.Skip(1).Select((v,i)=>Math.Abs(v-ok[i])).Average();
    }

    static string Value(Sample s,int index)
    {
        switch(index)
        {
            case 0: return s.frames.fps < 0 ? "—" : s.frames.fps.ToString("0");
            case 1: return s.frames.frame < 0 ? "—" : s.frames.frame.ToString("0.0")+" ms";
            case 2: return s.frames.low < 0 ? "—" : s.frames.low.ToString("0");
            case 3: return s.latency < 0 ? s.pingState : s.latency+" ms";
            case 4: return s.jitter < 0 ? "—" : s.jitter.ToString("0.0")+" ms";
            case 5: return s.loss < 0 ? "—" : s.loss.ToString("0.#")+"%";
            case 6: return Usage(s.cpu);
            case 7: return Usage(s.gpu);
            case 8: return s.temperature;
            case 9: return s.vram;
            case 10: return Usage(s.ram);
            case 11: return s.total > 0 ? s.used.ToString("0.0")+" GiB" : "—";
            case 12: return Rate(s.down);
            case 13: return Rate(s.up);
            default: return s.cpuTemperature;
        }
    }

    static readonly string[] sliderLabels = {"Width","Text size","Row height","Background opacity","Text opacity"};
    static readonly int[] minimum = {200,11,16,0,0};
    static readonly int[] maximum = {520,22,42,100,100};
    static readonly string[] corners = {"Top left","Top right","Bottom left","Bottom right"};

    class LayoutOptions
    {
        public int[] order = {0,1,2,3,4,5,6,14,7,8,9,10,11,12,13};
        public int[] sizes = {268,13,22,98};
        public bool header = true;
        public bool showBackground = true;
        public int textOpacity = 100;
        public int corner;
        public bool horizontal;
        public int stripWidth; // Zero follows the available desktop width.
        public int StripLimit
        {
            get
            {
                int available=Screen.PrimaryScreen.WorkingArea.Width-20;
                return stripWidth==0 ? available : Math.Min(available,stripWidth);
            }
        }
        public int Width { get { return Math.Max(sizes[0],sizes[1]*16+24); } }
        public int RowHeight { get { return Math.Max(sizes[2],sizes[1]+5); } }
        public int HeaderHeight { get { return header ? sizes[1]+13 : 0; } }

        public LayoutOptions Copy()
        {
            return new LayoutOptions { order=(int[])order.Clone(), sizes=(int[])sizes.Clone(),
                header=header,corner=corner,textOpacity=textOpacity,showBackground=showBackground,horizontal=horizontal,stripWidth=stripWidth };
        }

        public string Serialize()
        {
            return string.Join(",",order.Concat(sizes).Concat(new[]{header ? 1 : 0,corner,horizontal ? 1 : 0,stripWidth,showBackground ? 1 : 0,textOpacity}));
        }

        public static LayoutOptions Parse(string line,int n)
        {
            var result = new LayoutOptions();
            string[] parts = line.Split(',');
            if (parts.Length != n+6 && parts.Length != n+8 && parts.Length != n+10) return result;
            var numbers = new int[parts.Length];
            for (int i=0;i<parts.Length;i++)
                if (!int.TryParse(parts[i],out numbers[i])) return result;
            if (!numbers.Take(n).OrderBy(v=>v).SequenceEqual(Enumerable.Range(0,n))) return result;
            for (int i=0;i<4;i++)
                if (numbers[n+i]<minimum[i] || numbers[n+i]>maximum[i]) return result;
            if (numbers[n+5]<0 || numbers[n+5]>=corners.Length) return result;
            var order=numbers.Take(n).ToList();
            if (n<fields.Length) order.Insert(order.IndexOf(6)+1,14);
            result.order=order.ToArray();
            Array.Copy(numbers,n,result.sizes,0,4);
            result.header = numbers[n+4]!=0;
            result.corner = numbers[n+5];
            result.textOpacity=result.sizes[3]; // Migrate the previous whole-window opacity.
            if (parts.Length>=n+8)
            {
                result.horizontal = numbers[n+6]==1;
                if (numbers[n+7]>=320) result.stripWidth=numbers[n+7];
            }
            if (parts.Length==n+10)
            {
                result.showBackground=numbers[n+8]!=0;
                result.textOpacity=Math.Max(0,Math.Min(100,numbers[n+9]));
            }
            return result;
        }
    }

    LayoutOptions layout = new LayoutOptions(), previousLayout;
    int dragRow = -1, slider = -1;
    const int listTop = 157, rowStep = 36, railStart = 609, railWidth = 327;

    void MoveRow(int from, int to)
    {
        if (from==to) return;
        int field = layout.order[from];
        if (from<to) Array.Copy(layout.order,from+1,layout.order,from,to-from);
        else Array.Copy(layout.order,to,layout.order,to+1,from-to);
        layout.order[to]=field;
        overlay.ResizeRows();
        Invalidate();
    }

    void DragLayout(Point point)
    {
        if (dragRow>=0)
        {
            int target = (int)(((point.Y-offsetY)/scale-listTop)/rowStep);
            target = Math.Max(0,Math.Min(fields.Length-1,target));
            MoveRow(dragRow,target);
            dragRow = target;
        }
        if (slider>=0)
        {
            double ratio = ((point.X-offsetX)/scale-railStart)/railWidth;
            ratio = Math.Max(0,Math.Min(1,ratio));
            if (slider==0 && layout.horizontal)
            {
                int available = Screen.PrimaryScreen.WorkingArea.Width-20;
                layout.stripWidth = ratio>=0.995 ? 0 : 320+(int)Math.Round(ratio*(available-320));
                overlay.ResizeRows();
                Invalidate();
                return;
            }
            int value = minimum[slider]+(int)Math.Round(ratio*(maximum[slider]-minimum[slider]));
            if (slider==4) layout.textOpacity=value;
            else layout.sizes[slider]=value;
            overlay.ResizeRows();
            Invalidate();
        }
    }

    void BeginLayoutDrag(MouseEventArgs e)
    {
        if (!editing || e.Button!=MouseButtons.Left) return;
        int action = ControlAt(e.Location);
        if (action>=40 && action<40+fields.Length) dragRow=action-40;
        else if (action==68) slider=4;
        else if (action>=60 && action<64) slider=action-60;
        else return;
        Capture=true;
        DragLayout(e.Location);
        Invalidate();
    }

    void EndLayoutDrag()
    {
        if (dragRow<0 && slider<0) return;
        dragRow=slider=-1;
        Capture=false;
        Invalidate();
    }

    void Preview()
    {
        Box(454,84,602,296,8,panel,true);
        Label("Live preview",474,110,183,ink,strong,15);
        Button(66,"Vertical",637,94,96,!layout.horizontal);
        Button(67,"Horizontal",741,94,106,layout.horizontal);
        Label(overlay.Width+" × "+overlay.Height+" px",820,110,216,secondary,mono,12,right);
        Box(470,135,570,229,6,raised);
        using (var bitmap = new Bitmap(overlay.Width,overlay.Height))
        using (var g = Graphics.FromImage(bitmap))
        {
            overlay.Render(g);
            float fit = Math.Min(1f,Math.Min(548f/bitmap.Width,211f/bitmap.Height));
            int w = (int)(bitmap.Width*fit), h = (int)(bitmap.Height*fit);
            var destination = new Rectangle(755-w/2,249-h/2,w,h);
            canvas.DrawImage(bitmap,destination,0,0,bitmap.Width,bitmap.Height,GraphicsUnit.Pixel);
        }
    }

    void SettingsPanel()
    {
        Box(24,84,414,626,8,panel,true);
        Label("Overlay readings",44,111,250,ink,strong,16);
        Label(shown.Count(v=>v)+" / "+fields.Length,313,111,104,secondary,mono,12,right);
        Label("Drag the handles to reorder. Click a row to toggle.",44,136,380,secondary,sans,12);
        for (int i=0;i<fields.Length;i++)
        {
            int id=layout.order[i], y=listTop+i*rowStep;
            targets[40+i]=new RectangleF(36,y,36,35);
            targets[20+id]=new RectangleF(72,y,352,35);
            bool active = dragRow==i || hover==40+i || hover==20+id;
            if (active) Box(36,y,388,35,6,dragRow==i ? edge : raised);
            for (int j=0;j<6;j++)
                Box(49+j%2*5,y+11+j/2*5,2.5f,2.5f,1,active ? ink : muted);
            Box(76,y+10,15,15,4,shown[id] ? ink : raised,true);
            if (shown[id])
                using (var pen=new Pen(background,2))
                    canvas.DrawLines(pen,new[]{new Point(79,y+17),new Point(83,y+21),new Point(89,y+14)});
            Label(fields[id],104,y+17,152,shown[id] ? ink : secondary);
            Label(Value(history.Last(),id),255,y+17,158,shown[id] ? secondary : muted,mono,12,right);
        }
        Preview();
        Box(454,394,602,316,8,panel,true);
        Label("Appearance",474,420,148,ink,strong,15);
        Button(69,layout.showBackground ? "Hide background" : "Show background",616,405,162);
        Button(64,layout.header ? "Hide header" : "Show header",787,405,126);
        Button(65,"Reset layout",921,405,116);
        for (int i=0;i<5;i++)
        {
            int y=453+31*i;
            int value=i==4 ? layout.textOpacity : i==0 ? layout.Width : i==2 ? layout.RowHeight : layout.sizes[i];
            float knob=railStart+railWidth*(value-minimum[i])/(float)(maximum[i]-minimum[i]);
            bool strip=i==0 && layout.horizontal;
            if (strip)
            {
                value=layout.StripLimit;
                knob=railStart+railWidth*(value-320)/(float)Math.Max(1,Screen.PrimaryScreen.WorkingArea.Width-340);
            }
            int id=i==4 ? 68 : 60+i;
            targets[id]=new RectangleF(railStart-9,y-14,railWidth+18,28);
            Label(strip ? "Max width" : sliderLabels[i],474,y,120,secondary);
            Box(railStart,y-2,railWidth,4,2,edge);
            Box(railStart,y-2,knob-railStart,4,2,secondary);
            int radius=hover==id || slider==i ? 7 : 5;
            Box(knob-radius,y-radius,2*radius,2*radius,radius,ink);
            Label(strip && layout.stripWidth==0 ? "Auto" : value+(i>=3 ? "%" : " px"),951,y,85,ink,mono,12,right);
        }
        Label("Position",474,616,110,secondary);
        for (int i=0;i<4;i++) Button(70+i,corners[i],598+i*111,600,106,layout.corner==i);
        Line(474,648,1036,edge);
        Label("Ping target",474,679,119,secondary);
        Label(notice,26,747,742,ink);
        Button(11,"Save settings",885,730,171,true);
    }
    void GamingPanel(Sample s)
    {
        int y = height-184;
        Box(24,y,649,108,8,panel,true);
        Label("Frames",44,y+25,88,ink,strong,15);
        Label(paused ? s.frames.app : frames.app,134,y+25,326,secondary,mono,12);
        Button(12,captureRunning ? "Stop capture" : startingFrames ? "Starting…" : "Enable FPS",495,y+10,156);
        Box(689,y,367,108,8,panel,true);
        Label("Connection",707,y+25,118,ink,strong,15);
        Label(pingTarget,827,y+25,210,secondary,mono,12,right);
        for (int i=0;i<6;i++)
        {
            int x=i<3 ? 44+i*204 : 708+(i-3)*113;
            Label(fields[i],x,y+54,106,secondary,sans,12);
            Label(Value(s,i),x,y+81,110,ink,mono,16);
        }
    }

    class Sample
    {
        public double time, cpu = -1, gpu = -1, ram = -1, down, up;
        public double total, used;
        public FrameStats frames = new FrameStats();
        public double latency = -1, jitter = -1, loss = -1;
        public string pingState = "—";
        public string graphics = "Waiting for NVIDIA", temperature = "—", cpuTemperature = "—", vram = "—";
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

    static readonly string coreTempPath = new[]{
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
    }.Select(folder=>Path.Combine(folder,"Core Temp","Core Temp.exe")).FirstOrDefault(File.Exists);

    static string ReadCpuTemperature()
    {
        // CoreTempSharedDataEx starts with load[256], TjMax[128], two counts and temp[256].
        const int tjMax=256*4, counts=tjMax+128*4, temps=counts+8;
        const int fahrenheit=temps+256*4+4*4+100;
        try
        {
            using (var map=MemoryMappedFile.OpenExisting("CoreTempMappingObjectEx",MemoryMappedFileRights.Read))
            using (var data=map.CreateViewAccessor(0,fahrenheit+2,MemoryMappedFileAccess.Read))
            {
                int cores=data.ReadInt32(counts), sockets=data.ReadInt32(counts+4);
                if (cores<1 || cores>256 || sockets<1 || sockets>128 || cores*sockets>256) return "—";
                bool useF=data.ReadByte(fahrenheit)!=0, delta=data.ReadByte(fahrenheit+1)!=0;
                double hottest=double.NegativeInfinity;
                for (int i=0;i<cores*sockets;i++)
                {
                    double value=data.ReadSingle(temps+i*4);
                    if (useF) value=(value-(delta ? 0 : 32))*5/9;
                    if (delta) value=data.ReadUInt32(tjMax+4*(i/cores))-value;
                    if (value>0 && value<150) hottest=Math.Max(hottest,value);
                }
                return double.IsNegativeInfinity(hottest) ? "—" : hottest.ToString("0")+" °C";
            }
        }
        catch (IOException) { return "—"; }
        catch (UnauthorizedAccessException) { return "—"; }
        catch (ArgumentException) { return "—"; }
    }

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
        s.cpuTemperature=ReadCpuTemperature();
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
            string target = pingTarget;
            var ping = System.Threading.Tasks.Task.Run(()=>Probe(target));
            var sample = await System.Threading.Tasks.Task.Run(() => Measure());
            int reply = await ping;
            if (!paused && !IsDisposed)
            {
                if (target == pingTarget) RecordPing(sample,reply);
                sample.frames=frames;
                history.RemoveAll(p => p.time < sample.time - 301);
                if (breakChart)
                {
                    history.Add(new Sample { time = sample.time, down = -1, up = -1 });
                    breakChart = false;
                }
                history.Add(sample);
                overlay.RefreshSurface();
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
    int height = 784;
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
        Button(10,editing ? "Cancel" : "Overlay settings",432,16,150,editing);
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
        Box(24,252,649,height-450,8,panel,true);
        Label(frameHistory ? "Frame history" : "Performance",44,280,153,ink,strong,15);
        Button(13,frameHistory ? "Show system" : "Show frames",209,264,126);
        Func<Sample,double>[] series = frameHistory ?
            new Func<Sample,double>[] { p=>p.frames.fps, p=>p.frames.low } : metrics;
        string[] names = frameHistory ? new[]{"FPS","1% low"} : labels;
        double max = frameHistory ? Math.Max(60,Math.Ceiling(history.Where(p=>p.time>=latest.time-span)
            .Max(p=>Math.Max(p.frames.fps,p.frames.low))/20)*20) : 100;
        Box(504,266,151,29,6,background,true);
        for (int i=0;i<3;i++)
        {
            int x = 506+i*49;
            targets[i] = new RectangleF(x,267,49,27);
            bool selected = seconds == periods[i];
            if (selected || hover == i) Box(x,268,49,25,6,raised);
            Label(new[]{"30s","1m","5m"}[i],x,280,49,selected ? ink : secondary,mono,12,center);
        }
        int bottom = height-241;
        int graphHeight = bottom-354;
        for (int i=0;i<=4;i++)
        {
            float y = (float)Math.Round(354+graphHeight*i/4f);
            Label((max*(4-i)/4).ToString("0")+(frameHistory ? "" : "%"),35,y,43,muted,mono,11,right);
            Line(92,y,644,edge);
        }
        for (int i=0;i<series.Length;i++)
        {
            int x = 44+i*(frameHistory ? 150 : 116);
            if (frameHistory)
            {
                using (var pen = SeriesPen(tones[i],i)) canvas.DrawLine(pen,x,318,x+20,318);
                Label(names[i],x+27,318,60,ink,mono,12);
                Label(Value(latest,i*2),x+88,318,48,secondary,mono,12);
                Plot(92,354,552,graphHeight,series[i],max,tones[i],i);
                continue;
            }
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
        for (int i=0;i<series.Length;i++)
        {
            Label(names[i],left+12,408+i*22,56,secondary,mono,12);
            Label(frameHistory ? Value(sample,i*2) : Usage(metrics[i](sample)),left+55,408+i*22,69,ink,mono,12,right);
        }
    }
    void DrawDashboard()
    {
        var s = history.Last();
        targets.Clear();
        Header();
        if (editing) { SettingsPanel(); return; }
        GamingPanel(s);
        var recent = history.Where(p => p.time >= s.time-seconds).ToArray();
        span = Math.Min(seconds,Math.Max(8,Math.Ceiling((s.time-history[0].time)/4)*4));
        Box(24,84,1032,152,8,panel,true);
        Card(0,processor,Environment.ProcessorCount+" threads","Peak "+Usage(recent.Max(p=>p.cpu)));
        if (s.cpuTemperature=="—" && coreTempPath!=null)
            Button(14,"Start Core Temp",209,175,136);
        else
            Label("CPU temp   "+s.cpuTemperature,44,187,300,secondary,mono,12);
        Card(1,s.graphics,"GPU temp   "+s.temperature,s.vram);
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
        Box(689,406,367,height-604,8,panel,true);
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
        height = 784 + (history.Count == 0 ? 0 : Math.Max(0,history.Last().disks.Count-3)*42);
        scale = Math.Min(ClientSize.Width/1080f,ClientSize.Height/(float)height);
        if (scale <= 0) return;
        offsetX = (ClientSize.Width-1080*scale)/2;
        offsetY = (ClientSize.Height-height*scale)/2;
        if (editing) address.SetBounds((int)(offsetX+601*scale),(int)(offsetY+668*scale),(int)(428*scale),26);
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
        float nextX = y >= 354 && y <= height-241 ? (point.X-offsetX)/scale : -1;
        if (editing || nextX < 92 || nextX > 644) nextX = -1;
        if (next == hover && nextX == cursorX) return;
        hover = next;
        cursorX = nextX;
        if (hover>=40 && hover<40+fields.Length) { Cursor=Cursors.SizeNS; return; }
        if ((hover>=60 && hover<64) || hover==68) { Cursor=Cursors.SizeWE; return; }
        Cursor = hover >= 0 ? Cursors.Hand : cursorX >= 0 ? Cursors.Cross : Cursors.Default;
        Invalidate();
    }

    void Toggle()
    {
        paused = !paused;
        overlay.RefreshSurface();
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
            BackColor = background;
            ResizeRows();
            ShowInTaskbar = false;
            TopMost = true;
            DoubleBuffered = true;
        }

        static readonly string[] stripLabels = {"FPS","Frame","1% low","Ping","Jitter","Loss",
            "CPU","GPU","GPU temp","VRAM","RAM","Used","Down","Up","CPU temp"};
        // Reserve stable value slots so updates never shuffle the other readings.
        static readonly int[] valueCharacters = {4,9,4,7,8,5,4,4,6,16,4,9,12,12,6};
        readonly Rectangle[] cells = new Rectangle[fields.Length];

        Size ArrangeStrip(LayoutOptions options)
        {
            int font=options.sizes[1], row=options.RowHeight;
            int x=options.header ? 44 : 0, y=4, widest=0;
            foreach (int i in options.order)
            {
                if (!dashboard.shown[i]) continue;
                int width=28+(int)Math.Ceiling((stripLabels[i].Length+valueCharacters[i])*font*.61);
                if (widest>0 && x+width>options.StripLimit)
                {
                    x=0;
                    y+=row;
                }
                width=Math.Min(width,options.StripLimit-x);
                cells[i]=new Rectangle(x,y,width,row);
                x+=width;
                widest=Math.Max(widest,x);
            }
            return new Size(widest,y+row+4);
        }

        void DrawStrip(Graphics g, LayoutOptions options)
        {
            var sample=dashboard.history.LastOrDefault();
            if (sample==null) return;
            int size=options.sizes[1];
            if (options.header)
            {
                int middle=4+options.RowHeight/2;
                if (dashboard.paused) Write(g,"Ⅱ",12,middle,20,14,Foreground(ink),strong,center);
                else Wave(g,13,middle-9,18,Foreground(ink));
            }
            using (var divider=new Pen(Foreground(raised)))
            {
                foreach (int i in options.order)
                {
                    if (!dashboard.shown[i]) continue;
                    Rectangle cell=cells[i];
                    int middle=cell.Y+cell.Height/2;
                    if (cell.X>0) g.DrawLine(divider,cell.X,middle-size/2,cell.X,middle+size/2);
                    int labelWidth=(int)Math.Ceiling(stripLabels[i].Length*size*.61)+2;
                    Write(g,stripLabels[i],cell.X+10,middle,labelWidth,size,Foreground(secondary),mono);
                    string value=Value(sample,i);
                    if (i==3 && value=="Unavailable") value="—";
                    Write(g,value,cell.X+labelWidth+14,middle,cell.Width-labelWidth-20,size,Foreground(ink),mono,center);
                }
            }
        }

        public void ResizeRows()
        {
            var options=dashboard.layout;
            int rows=dashboard.shown.Count(v=>v);
            ClientSize = options.horizontal ? ArrangeStrip(options) : new Size(options.Width,16+options.HeaderHeight+rows*options.RowHeight);
            var screen=Screen.PrimaryScreen.WorkingArea;
            Location=new Point((options.corner & 1)==0 ? screen.Left+10 : screen.Right-Width-10,
                options.corner<2 ? screen.Top+10 : screen.Bottom-Height-10);
            RefreshSurface();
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

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            RefreshSurface();
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DibInfo
        {
            public uint headerSize;
            public int width, height;
            public ushort planes, bits;
            public uint compression, imageSize;
            public int xResolution, yResolution;
            public uint colors, importantColors;
        }

        [StructLayout(LayoutKind.Sequential, Pack=1)]
        struct Blend
        {
            public byte operation, flags, opacity, alphaFormat;
        }

        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref DibInfo info,
            uint usage, out IntPtr pixels, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("user32.dll",SetLastError=true)] static extern bool UpdateLayeredWindow(IntPtr window,
            IntPtr targetDC,ref Point position,ref Size size,IntPtr sourceDC,ref Point origin,
            uint key,ref Blend blend,uint flags);

        public void RefreshSurface()
        {
            if (!Visible || !IsHandleCreated || IsDisposed) return;
            var size=ClientSize;
            var info=new DibInfo {headerSize=(uint)Marshal.SizeOf(typeof(DibInfo)),width=size.Width,
                height=-size.Height,planes=1,bits=32};
            IntPtr dc=CreateCompatibleDC(IntPtr.Zero), pixels;
            if (dc==IntPtr.Zero) return;
            IntPtr dib=CreateDIBSection(dc,ref info,0,out pixels,IntPtr.Zero,0);
            try
            {
                if (dib==IntPtr.Zero) return;
                using (var buffer=new Bitmap(size.Width,size.Height,size.Width*4,
                    System.Drawing.Imaging.PixelFormat.Format32bppPArgb,pixels))
                using (var graphics=Graphics.FromImage(buffer)) Render(graphics);
                IntPtr old=SelectObject(dc,dib);
                try
                {
                    var position=Location;
                    var origin=Point.Empty;
                    var blend=new Blend {opacity=255,alphaFormat=1};
                    UpdateLayeredWindow(Handle,IntPtr.Zero,ref position,ref size,dc,ref origin,0,ref blend,2);
                }
                finally { SelectObject(dc,old); }
            }
            finally
            {
                if (dib!=IntPtr.Zero) DeleteObject(dib);
                DeleteDC(dc);
            }
        }

        Color Foreground(Color color)
        {
            return Color.FromArgb(dashboard.layout.textOpacity*255/100,color);
        }

        public void Render(Graphics g)
        {
            var options=dashboard.layout;
            int size=options.sizes[1];
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int alpha=options.showBackground ? options.sizes[3]*255/100 : 0;
            g.Clear(Color.FromArgb(alpha,background));
            if (alpha>0)
                using (var pen=new Pen(Color.FromArgb(alpha,edge))) g.DrawRectangle(pen,0,0,Width-1,Height-1);
            if (options.horizontal)
            {
                DrawStrip(g,options);
                return;
            }
            if (options.header)
            {
                int middle=8+options.HeaderHeight/2;
                Wave(g,12,middle-8,17,Foreground(ink));
                Write(g,"Pulse",36,middle,54,14,Foreground(ink),strong);
                Write(g,dashboard.paused ? "Paused" : dashboard.ShortcutName,85,middle,Width-97,12,Foreground(secondary),mono,right);
            }
            var s=dashboard.history.LastOrDefault();
            if (s==null) return;
            int y=8+options.HeaderHeight+options.RowHeight/2;
            int split=Width*41/100;
            foreach (int i in options.order)
            {
                if (!dashboard.shown[i]) continue;
                Write(g,fields[i],12,y,split-14,size,Foreground(secondary),sans);
                Write(g,Value(s,i),split,y,Width-split-12,size,Foreground(ink),mono,right);
                y+=options.RowHeight;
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
        overlay.RefreshSurface();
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
            overlay.ResizeRows();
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

    public Pulse()
    {
        LoadDisplay();
        Controls.Add(address);
        overlay = new Overlay(this);
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        FormClosed += (sender,e) => { timer.Stop(); updateTimer.Stop(); if (connection!=null) connection.Dispose(); overlay.Dispose(); InstallOnExit(); };
        Deactivate += (sender,e) => { recording = false; Invalidate(); };
        Text = "Pulse";
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = background;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(880,550);
        var area = Screen.PrimaryScreen.WorkingArea;
        ClientSize = new Size(Math.Min(1080,area.Width-40),Math.Min(784,area.Height-70));
        timer.Tick += (sender,e) => RefreshData();
        updateTimer.Tick += (sender,e) => CheckUpdates();
        Shown += (sender,e) => { RefreshData(); timer.Start(); CheckUpdates(); updateTimer.Start(); };
        MouseDown += (sender,e) => BeginLayoutDrag(e);
        MouseMove += (sender,e) => {
            if (dragRow>=0 || slider>=0) DragLayout(e.Location);
            else TrackPointer(e.Location);
        };
        MouseUp += (sender,e) => EndLayoutDrag();
        MouseCaptureChanged += (sender,e) => { if (!Capture) EndLayoutDrag(); };
        MouseLeave += (sender,e) => TrackPointer(new Point(-1,-1));
        MouseClick += (sender,e) => {
            if (dragRow>=0 || slider>=0 || history.Count == 0 || e.Button != MouseButtons.Left) return;
            int action = ControlAt(e.Location);
            recording = action == 5 && !recording;
            notice = "";
            Invalidate();
            if (action == 5) return;
            if (action == 10 && editing)
            {
                layout=previousLayout;
                previousRows.CopyTo(shown,0);
                editing = false;
                address.Visible = false;
                overlay.ResizeRows();
                return;
            }
            if (action == 14)
            {
                try { Process.Start(new ProcessStartInfo(coreTempPath) { UseShellExecute=true }); }
                catch (System.ComponentModel.Win32Exception) { notice="Core Temp did not start."; }
                return;
            }
            if (action == 13) { frameHistory = !frameHistory; return; }
            if (action == 10 || action == 11) { DisplaySettings(); return; }
            if (action == 12)
            {
                if (captureRunning) connection.Dispose();
                else StartFrames();
                return;
            }
            if (action>=40)
            {
                if (action==64) layout.header=!layout.header;
                else if (action==69) layout.showBackground=!layout.showBackground;
                else if (action==65) layout=new LayoutOptions();
                else if (action==66 || action==67) layout.horizontal=action==67;
                else if (action>=70 && action<74) layout.corner=action-70;
                else return;
                overlay.ResizeRows();
                return;
            }
            if (action >= 20)
            {
                int row=action-20;
                if (shown[row] && shown.Count(v=>v)==1) notice="Keep at least one reading selected.";
                else
                {
                    shown[row]=!shown[row];
                    overlay.ResizeRows();
                }
                return;
            }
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
        if (args.Length == 3 && args[0]=="--frames" && int.TryParse(args[2],out pulsePid))
        {
            try { CaptureFrames(args[1]); }
            catch (Exception) { Environment.ExitCode=1; }
            return;
        }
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
