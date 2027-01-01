// LokaPad agent: runs hidden on the laptop and does what the iPad panel asks.
// Two ways in, same commands:
//   1. Firebase relay (the hosted page): the iPad writes to rooms/<room>/c, the agent streams it,
//      and publishes the laptop's state to rooms/<room>/s.
//   2. Direct on home Wi-Fi: a tiny web server on port 8765 (lower delay for game keys).
// C# 5 only: Windows PowerShell 5.1 compiles this with the .NET Framework compiler.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace LokaPad
{
    public static class Agent
    {
        public const int Port = 8765;
        const int KeyHoldTimeoutMs = 2500;   // a held key is let go if the iPad stops refreshing it
        const int StaleCommandMs = 8000;     // commands that waited this long in the relay are skipped
        const int StatePublishMs = 700;
        const int StateHeartbeatMs = 4000;
        const int IconCheckMs = 10 * 60 * 1000;
        const int WallpaperCheckMs = 20000;
        const int IpadWidth = 1024, IpadHeight = 768;  // iPad mini 1 screen, in CSS pixels
        const long WallpaperQuality = 80;

        static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        static readonly object LogLock = new object();

        static string home, db, room, monitorScript, iconScript, logFile;
        static string relayBase;   // https://<db>/rooms/<room>/  (null when no relay is set up)
        static long serverOffsetMs; // Firebase server clock minus ours
        static bool serverOffsetKnown;
        static int stateSeq;

        static volatile Dictionary<string, object> monitorReading = new Dictionary<string, object>();
        static byte[] wallpaperJpeg;
        static string wallpaperHash = "";
        static string wallpaperSource;
        static DateTime wallpaperStamp;
        static readonly string[] Looks = { "blue", "led" };
        static readonly Dictionary<string, byte[]> lookJpegs = new Dictionary<string, byte[]>();
        static readonly Dictionary<string, object> lookHashes = new Dictionary<string, object>();
        static Dictionary<string, string> iconUrls = new Dictionary<string, string>();
        static string iconsHash = "";

        // ------------------------------------------------------------------ start

        public static void Run(string homeDir, string database, string roomId)
        {
            home = homeDir;
            db = string.IsNullOrEmpty(database) ? null : database;
            room = roomId;
            monitorScript = Path.Combine(home, "monitor.ps1");
            iconScript = Path.Combine(home, "extract-icons.ps1");
            logFile = Path.Combine(home, "lokapad.log");
            relayBase = db == null ? null : (IsTestDouble(db) ? "http://" : "https://") + db + "/rooms/" + room + "/";

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            ServicePointManager.DefaultConnectionLimit = 16;
            ServicePointManager.Expect100Continue = false;

            Log("start; relay " + (db ?? "off") + "; direct port " + Port);
            Background(WallpaperLoop);
            Background(MonitorLoop);
            Background(IconLoop);
            Background(UpdateLoop);
            Background(KeyWatchdog);
            Background(LocalServer);
            if (relayBase != null)
            {
                Background(RelayStream);
                Background(RelayPublish);
                Background(RelayCleanup);
            }
            while (true) Thread.Sleep(60000);
        }

        // Firebase is always https; only the local test double runs on plain http.
        static bool IsTestDouble(string host) { return host.StartsWith("127.0.0.1:") || host.StartsWith("localhost:"); }

        static void Background(ThreadStart work)
        {
            Thread t = new Thread(delegate ()
            {
                while (true)
                {
                    try { work(); }
                    catch (Exception e) { Log(work.Method.Name + ": " + e.Message); }
                    Thread.Sleep(3000);
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public static void Log(string message)
        {
            lock (LogLock)
            {
                try
                {
                    if (File.Exists(logFile) && new FileInfo(logFile).Length > 1024 * 1024)
                        File.Delete(logFile);
                    File.AppendAllText(logFile, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + message + Environment.NewLine);
                }
                catch { }
            }
        }

        // ------------------------------------------------------------------ commands

        public static Dictionary<string, object> Execute(Dictionary<string, object> cmd)
        {
            string a = Str(cmd, "a");
            switch (a)
            {
                case "key":
                    Keys.Handle(Str(cmd, "k"), Int(cmd, "s", 0), Str(cmd, "r"), Int(cmd, "q", 0));
                    break;
                case "vol":
                    Native.TapVirtualKey(Str(cmd, "d") == "up" ? Native.VK_VOLUME_UP : Native.VK_VOLUME_DOWN);
                    break;
                case "media":
                    string d = Str(cmd, "d");
                    if (d == "next") Native.TapVirtualKey(Native.VK_MEDIA_NEXT);
                    else if (d == "previous") Native.TapVirtualKey(Native.VK_MEDIA_PREV);
                    else if (d == "play-pause") Native.TapVirtualKey(Native.VK_MEDIA_PLAY_PAUSE);
                    break;
                case "mute":
                    return Audio.ToggleMute(Str(cmd, "t") == "mic" ? Audio.Capture : Audio.Render);
                case "bright":
                    int value = Math.Max(0, Math.Min(100, Int(cmd, "v", -1)));
                    ThreadPool.QueueUserWorkItem(delegate { SetBrightness(value); });
                    break;
                case "power":
                    return Power(Str(cmd, "d"));
                case "ram":
                    return Memory.Free();
                case "appvol":
                    return Mixer.SetLevel(Str(cmd, "p"), Int(cmd, "v", -1));
                case "appmute":
                    return Mixer.ToggleMute(Str(cmd, "p"));
                case "look":
                    string look = Str(cmd, "v");
                    ThreadPool.QueueUserWorkItem(delegate { SetLook(look); });
                    break;
                case "app":
                    return Apps.Open(Str(cmd, "n"));
            }
            return null;
        }

        public static Dictionary<string, object> Result(bool ok, string error)
        {
            Dictionary<string, object> r = new Dictionary<string, object>();
            r["ok"] = ok;
            if (!ok) r["error"] = error;
            return r;
        }

        static Dictionary<string, object> Power(string what)
        {
            switch (what)
            {
                case "lock":
                    return Result(Native.LockWorkStation(), "Windows refused to lock");
                case "screenshot":
                    Native.Screenshot();
                    return Result(true, null);
                case "wake":
                    Native.WakeScreen();
                    return Result(true, null);
                case "screen-off":
                    Later(Native.ScreenOff);
                    return Result(true, null);
                case "sleep":
                    Later(Native.Sleep);
                    return Result(true, null);
                case "restart":
                    Later(delegate { Start("shutdown", "/r /t 0"); });
                    return Result(true, null);
                case "shutdown":
                    Later(delegate { Start("shutdown", "/s /t 0"); });
                    return Result(true, null);
            }
            return Result(false, "unknown");
        }

        static void Later(ThreadStart action)
        {
            // lets the answer reach the iPad before the laptop goes away
            ThreadPool.QueueUserWorkItem(delegate { Thread.Sleep(1500); action(); });
        }

        static void SetBrightness(int value)
        {
            try
            {
                using (ManagementClass methods = new ManagementClass("root\\WMI", "WmiMonitorBrightnessMethods", null))
                {
                    foreach (ManagementObject screen in methods.GetInstances())
                        screen.InvokeMethod("WmiSetBrightness", new object[] { (uint)0, (byte)value });
                }
            }
            catch (Exception e) { Log("brightness: " + e.Message); }
        }

        public static void Start(string file, string args)
        {
            ProcessStartInfo info = new ProcessStartInfo(file, args);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            Process.Start(info);
        }

        // ------------------------------------------------------------------ state

        public static Dictionary<string, object> State()
        {
            Dictionary<string, object> reading = monitorReading;
            Dictionary<string, object> stats = new Dictionary<string, object>();
            foreach (string k in new[] { "cpu", "ram", "gpu_temp", "gpu_load", "battery", "plugged" })
                stats[k] = reading.ContainsKey(k) ? reading[k] : null;

            Dictionary<string, object> state = new Dictionary<string, object>();
            state["vol"] = Audio.Read(Audio.Render);
            state["mic"] = Audio.Read(Audio.Capture);
            state["bright"] = reading.ContainsKey("brightness") ? reading["brightness"] : null;
            state["media"] = Media(reading.ContainsKey("media") ? reading["media"] as Dictionary<string, object> : null);
            state["stats"] = stats;
            state["ih"] = iconsHash;
            state["apps"] = Apps.Installed();
            state["mix"] = Mixer.Sessions();
            state["wh"] = wallpaperHash;
            lock (lookHashes) state["lh"] = new Dictionary<string, object>(lookHashes);
            string ip = LanIp();
            state["lan"] = ip == null ? null : "http://" + ip + ":" + Port + "/";
            return state;
        }

        static Dictionary<string, object> Media(Dictionary<string, object> media)
        {
            if (media == null) return null;
            Dictionary<string, object> m = new Dictionary<string, object>();
            m["title"] = (Str(media, "title") ?? "").Trim();
            m["artist"] = (Str(media, "artist") ?? "").Trim();
            m["app"] = PlayerName(Str(media, "app"));
            m["playing"] = media.ContainsKey("playing") && true.Equals(media["playing"]);
            return m;
        }

        static string PlayerName(string appId)
        {
            // "SpotifyAB.SpotifyMusic_xxx!Spotify" -> "Spotify", "chrome.exe" -> "Chrome"
            string name = (appId ?? "");
            int bang = name.LastIndexOf('!');
            if (bang >= 0) name = name.Substring(bang + 1);
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
            string lower = name.ToLowerInvariant();
            if (lower == "msedge") return "Edge";
            if (name.Length == 0) return "";
            return char.ToUpperInvariant(name[0]) + name.Substring(1);
        }

        static string LanIp()
        {
            try
            {
                using (Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect("10.255.255.255", 1); // nothing is sent; this only picks the Wi-Fi/LAN address
                    return ((IPEndPoint)s.LocalEndPoint).Address.ToString();
                }
            }
            catch { return null; }
        }

        static void MonitorLoop()
        {
            ProcessStartInfo info = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -File \"" + monitorScript + "\" -ParentPid " + Process.GetCurrentProcess().Id);
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.RedirectStandardOutput = true;
            info.StandardOutputEncoding = Encoding.UTF8;
            using (Process p = Process.Start(info))
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    line = line.Trim().TrimStart('\uFEFF');
                    if (!line.StartsWith("{")) continue;
                    try { monitorReading = Json.Deserialize<Dictionary<string, object>>(line); }
                    catch { }
                }
            }
        }

        // ------------------------------------------------------------------ wallpaper (the iPad shows the laptop's)

        static void WallpaperLoop()
        {
            while (true)
            {
                ImportLooks();
                MakeLooksFromWallpaper();
                RefreshLooks();
                RefreshWallpaper();
                Thread.Sleep(WallpaperCheckMs);
            }
        }

        static string CurrentWallpaperFile()
        {
            string chosen = null;
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Control Panel\\Desktop"))
                    chosen = k == null ? null : k.GetValue("WallPaper") as string;
            }
            catch { }
            if (!string.IsNullOrEmpty(chosen) && File.Exists(chosen)) return chosen;
            string cached = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft\\Windows\\Themes\\TranscodedWallpaper");
            return File.Exists(cached) ? cached : null;
        }

        static void RefreshWallpaper()
        {
            string source = CurrentWallpaperFile();
            if (source == null) return;
            DateTime stamp = File.GetLastWriteTimeUtc(source);
            if (source == wallpaperSource && stamp == wallpaperStamp) return;

            byte[] jpeg = IpadJpeg(source);
            string hash = ShortHash(jpeg);
            if (relayBase != null && hash != wallpaperHash)
                RelayWrite("PUT", "w.json", Json.Serialize("data:image/jpeg;base64," + Convert.ToBase64String(jpeg)));
            wallpaperJpeg = jpeg;
            wallpaperHash = hash;
            wallpaperSource = source;
            wallpaperStamp = stamp;
            Log("wallpaper " + hash + " (" + jpeg.Length / 1024 + " KB) from " + Path.GetFileName(source));
        }

        static byte[] IpadJpeg(string source)
        {
            byte[] jpeg;
            using (Image original = Image.FromStream(new MemoryStream(File.ReadAllBytes(source))))
            {
                // just big enough to cover the iPad screen
                double scale = Math.Min(1.0, Math.Max((double)IpadWidth / original.Width, (double)IpadHeight / original.Height));
                int w = (int)Math.Round(original.Width * scale), h = (int)Math.Round(original.Height * scale);
                using (Bitmap small = new Bitmap(w, h))
                {
                    using (Graphics g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(original, 0, 0, w, h);
                    }
                    ImageCodecInfo codec = null;
                    foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                        if (c.MimeType == "image/jpeg") codec = c;
                    EncoderParameters quality = new EncoderParameters(1);
                    quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, WallpaperQuality);
                    using (MemoryStream output = new MemoryStream())
                    {
                        small.Save(output, codec, quality);
                        jpeg = output.ToArray();
                    }
                }
            }
            return jpeg;
        }

        // Pictures for the two looks: looks\blue.jpg and looks\led.jpg. Downloaded copies named
        // lokapad-blue.jpg / lokapad-led.jpg in Downloads are picked up by themselves.
        static string LookFile(string look)
        {
            foreach (string ext in new[] { ".jpg", ".jpeg", ".png" })
            {
                string picture = Path.Combine(home, "looks\\" + look + ext);
                if (File.Exists(picture)) return picture;
            }
            return null;
        }

        static void ImportLooks()
        {
            string downloads = Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE") ?? "", "Downloads");
            foreach (string look in Looks)
            {
                string found = Path.Combine(downloads, "lokapad-" + look + ".jpg");
                string have = LookFile(look);
                if (!File.Exists(found) || (have != null && File.GetLastWriteTimeUtc(have) >= File.GetLastWriteTimeUtc(found))) continue;
                if (have != null) File.Delete(have);
                Directory.CreateDirectory(Path.Combine(home, "looks"));
                File.Copy(found, Path.Combine(home, "looks\\" + look + ".jpg"), true);
                File.SetLastWriteTimeUtc(Path.Combine(home, "looks\\" + look + ".jpg"), DateTime.UtcNow);
                Log("look picture " + look + " taken from Downloads");
            }
        }

        static readonly Dictionary<string, int[]> LookTints = new Dictionary<string, int[]>
        {
            { "blue", new[] { 79, 179, 255 } },   // Goku blue
            { "led", new[] { 255, 226, 189 } },   // the desk LED, #FFE2BD
        };

        // With no pictures for the looks yet, both are made from the current wallpaper:
        // dark parts stay dark, bright parts glow in the look's colour.
        static void MakeLooksFromWallpaper()
        {
            if (LookFile("blue") != null && LookFile("led") != null) return;
            string source = CurrentWallpaperFile();
            if (source == null) return;
            Directory.CreateDirectory(Path.Combine(home, "looks"));
            using (Image original = Image.FromStream(new MemoryStream(File.ReadAllBytes(source))))
            {
                int w = Math.Min(2560, original.Width);
                int h = (int)Math.Round(original.Height * (double)w / original.Width);
                foreach (string look in Looks)
                {
                    if (LookFile(look) != null) continue;
                    using (Bitmap picture = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(picture))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.DrawImage(original, 0, 0, w, h);
                        }
                        Tint(picture, LookTints[look]);
                        picture.Save(Path.Combine(home, "looks\\" + look + ".jpg"), ImageFormat.Jpeg);
                    }
                    Log("look " + look + " made from the wallpaper");
                }
            }
        }

        static void Tint(Bitmap picture, int[] rgb)
        {
            Rectangle area = new Rectangle(0, 0, picture.Width, picture.Height);
            BitmapData data = picture.LockBits(area, ImageLockMode.ReadWrite, PixelFormat.Format24bppRgb);
            byte[] px = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, px, 0, px.Length);
            for (int y = 0; y < data.Height; y++)
            {
                int row = y * data.Stride;
                for (int x = 0; x < data.Width; x++)
                {
                    int i = row + x * 3;
                    double l = (0.0722 * px[i] + 0.7152 * px[i + 1] + 0.2126 * px[i + 2]) / 255.0;
                    double glow = Math.Pow(l, 1.15);
                    // highlights lean towards white so the colour stays soft, like a lamp
                    double white = Math.Max(0, l - 0.75) * 2.4;
                    px[i] = Clamp(rgb[2] * glow + 255 * white * glow);
                    px[i + 1] = Clamp(rgb[1] * glow + 255 * white * glow);
                    px[i + 2] = Clamp(rgb[0] * glow + 255 * white * glow);
                }
            }
            Marshal.Copy(px, 0, data.Scan0, px.Length);
            picture.UnlockBits(data);
        }

        static byte Clamp(double v) { return (byte)Math.Max(0, Math.Min(255, Math.Round(v))); }

        static readonly Dictionary<string, DateTime> lookStamps = new Dictionary<string, DateTime>();

        static void RefreshLooks()
        {
            foreach (string look in Looks)
            {
                string file = LookFile(look);
                if (file == null) continue;
                DateTime stamp = File.GetLastWriteTimeUtc(file);
                DateTime seenStamp;
                if (lookStamps.TryGetValue(look, out seenStamp) && seenStamp == stamp) continue;
                byte[] jpeg = IpadJpeg(file);
                string hash = ShortHash(jpeg);
                if (relayBase != null)
                    RelayWrite("PUT", "lk/" + look + ".json", Json.Serialize("data:image/jpeg;base64," + Convert.ToBase64String(jpeg)));
                lock (lookHashes) { lookJpegs[look] = jpeg; lookHashes[look] = hash; }
                lookStamps[look] = stamp;
                Log("look " + look + " " + hash + " (" + jpeg.Length / 1024 + " KB)");
            }
        }

        // The colour button on the iPad switches the laptop wallpaper to the same look.
        static void SetLook(string look)
        {
            if (look != "blue" && look != "led") return;
            string picture = LookFile(look);
            if (picture == null) return;
            Native.SetWallpaper(picture);
            Thread.Sleep(500);
            RefreshWallpaper();
        }

        // ------------------------------------------------------------------ app icons

        static void IconLoop()
        {
            while (true)
            {
                Apps.Detect();
                string dir = Path.Combine(home, "icons2");
                Directory.CreateDirectory(dir);
                Dictionary<string, List<string>> missing = new Dictionary<string, List<string>>();
                foreach (KeyValuePair<string, string> app in Apps.Targets())
                    if (!File.Exists(Path.Combine(dir, app.Key + ".png")))
                        missing[app.Key] = new List<string> { app.Value };

                if (missing.Count > 0)
                {
                    string sources = Path.Combine(dir, "sources.json");
                    File.WriteAllText(sources, Json.Serialize(missing));
                    ProcessStartInfo info = new ProcessStartInfo("powershell.exe",
                        "-NoProfile -ExecutionPolicy Bypass -File \"" + iconScript + "\" -Sources \"" + sources + "\" -OutDir \"" + dir + "\" -Size 128");
                    info.UseShellExecute = false;
                    info.CreateNoWindow = true;
                    info.RedirectStandardOutput = true;
                    using (Process p = Process.Start(info))
                    {
                        string output = p.StandardOutput.ReadToEnd();
                        p.WaitForExit(90000);
                        File.WriteAllText(Path.Combine(dir, "extract-log.txt"), output);
                    }
                }

                Dictionary<string, string> urls = new Dictionary<string, string>();
                foreach (KeyValuePair<string, string> app in Apps.Targets())
                {
                    string png = Path.Combine(dir, app.Key + ".png");
                    if (File.Exists(png))
                        urls[app.Key] = "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(png));
                }
                string json = Json.Serialize(urls);
                string hash = ShortHash(Encoding.UTF8.GetBytes(json));
                if (hash != iconsHash)
                {
                    iconUrls = urls;
                    if (relayBase != null) RelayWrite("PUT", "i.json", json);
                    iconsHash = hash;
                }
                Thread.Sleep(IconCheckMs);
            }
        }

        // ------------------------------------------------------------------ self-update

        // Every 15 minutes: if the site has a newer LokaPad, start the launcher (which downloads it) and step aside.
        static void UpdateLoop()
        {
            while (true)
            {
                Thread.Sleep(15 * 60 * 1000);
                if (Environment.GetEnvironmentVariable("LOKAPAD_NO_UPDATE") == "1") continue;
                try
                {
                    WebClient web = new WebClient();
                    string manifest = web.DownloadString("https://malikelbialy.github.io/loka-remote/lokapad/manifest.json?t=" + DateTime.UtcNow.Ticks);
                    string latest = Str(Json.Deserialize<Dictionary<string, object>>(manifest), "version");
                    string mine = File.ReadAllText(Path.Combine(home, "version.txt")).Trim();
                    if (latest == null || latest == mine) continue;
                    Log("newer version " + latest + " found, restarting");
                    ProcessStartInfo info = new ProcessStartInfo("powershell.exe",
                        "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + Path.Combine(home, "LokaPad.ps1") + "\"");
                    info.UseShellExecute = false;
                    info.CreateNoWindow = true;
                    Process.Start(info);
                    Environment.Exit(0);
                }
                catch (Exception e) { Log("update check: " + e.Message); }
            }
        }

        static string ShortHash(byte[] data)
        {
            using (MD5 md5 = MD5.Create())
                return BitConverter.ToString(md5.ComputeHash(data)).Replace("-", "").Substring(0, 10).ToLowerInvariant();
        }

        // ------------------------------------------------------------------ held keys

        static void KeyWatchdog()
        {
            while (true)
            {
                Thread.Sleep(250);
                Keys.ReleaseExpired(KeyHoldTimeoutMs);
            }
        }

        // ------------------------------------------------------------------ Firebase relay

        static string RelayWrite(string method, string path, string body)
        {
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(relayBase + path);
            req.Method = method;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 15000;
            if (body != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                req.ContentType = "application/json";
                req.ContentLength = bytes.Length;
                using (Stream s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            }
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader r = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return r.ReadToEnd();
        }

        static void SyncServerClock()
        {
            long before = Now();
            string answer = RelayWrite("PUT", "t.json", "{\".sv\":\"timestamp\"}");
            long after = Now();
            long server;
            if (long.TryParse(answer.Trim(), out server))
            {
                serverOffsetMs = server - (before + after) / 2;
                serverOffsetKnown = true;
            }
        }

        static long Now() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalMilliseconds; }

        static readonly object DoneLock = new object();
        static readonly HashSet<string> seen = new HashSet<string>();
        static readonly Queue<string> seenOrder = new Queue<string>();
        static readonly List<string> toDelete = new List<string>();

        static void RelayStream()
        {
            SyncServerClock();
            RelayWrite("DELETE", "c.json", null); // old commands from while the laptop was off
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(relayBase + "c.json");
            req.Accept = "text/event-stream";
            req.Timeout = 15000;
            req.ReadWriteTimeout = 75000; // Firebase sends keep-alive every 30 s
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (StreamReader reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                Log("relay connected");
                string eventName = null, line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (line.StartsWith("event:")) eventName = line.Substring(6).Trim();
                    else if (line.StartsWith("data:") && (eventName == "put" || eventName == "patch")) OnRelayEvent(line.Substring(5).Trim());
                    else if (line.Length == 0) eventName = null;
                    if (eventName == "cancel" || eventName == "auth_revoked") throw new Exception("relay closed the stream: " + eventName);
                }
            }
            throw new Exception("relay stream ended");
        }

        static void OnRelayEvent(string data)
        {
            Dictionary<string, object> ev = Json.Deserialize<Dictionary<string, object>>(data);
            string path = Str(ev, "path") ?? "";
            object payload = ev.ContainsKey("data") ? ev["data"] : null;
            Dictionary<string, object> children = payload as Dictionary<string, object>;
            if (children == null) return;
            if (path == "/")
            {
                List<string> ids = new List<string>(children.Keys);
                ids.Sort(StringComparer.Ordinal); // push ids sort in the order they were written
                foreach (string id in ids) OnRelayCommand(id, children[id] as Dictionary<string, object>);
            }
            else if (path.LastIndexOf('/') == 0)
            {
                OnRelayCommand(path.Substring(1), children);
            }
        }

        static void OnRelayCommand(string id, Dictionary<string, object> cmd)
        {
            if (cmd == null) return;
            lock (DoneLock)
            {
                if (seen.Contains(id)) return;
                seen.Add(id);
                seenOrder.Enqueue(id);
                while (seenOrder.Count > 4000) seen.Remove(seenOrder.Dequeue());
                toDelete.Add(id);
            }
            long sent = Long(cmd, "t", 0);
            bool stale = serverOffsetKnown && sent > 0 && Now() + serverOffsetMs - sent > StaleCommandMs;
            bool keyUp = Str(cmd, "a") == "key" && Int(cmd, "s", 0) == 0;
            if (stale && !keyUp) return;
            try { Execute(cmd); }
            catch (Exception e) { Log("command: " + e.Message); }
        }

        static void RelayCleanup()
        {
            while (true)
            {
                Thread.Sleep(1000);
                List<string> batch;
                lock (DoneLock)
                {
                    if (toDelete.Count == 0) continue;
                    batch = new List<string>(toDelete);
                    toDelete.Clear();
                }
                Dictionary<string, object> nulls = new Dictionary<string, object>();
                foreach (string id in batch) nulls[id] = null;
                try { RelayWrite("PATCH", "c.json", Json.Serialize(nulls)); }
                catch (Exception e)
                {
                    lock (DoneLock) toDelete.AddRange(batch);
                    Log("cleanup: " + e.Message);
                }
            }
        }

        static void RelayPublish()
        {
            string last = null;
            long lastSent = 0;
            while (true)
            {
                Thread.Sleep(StatePublishMs);
                string json = Json.Serialize(State());
                if (json == last && Now() - lastSent < StateHeartbeatMs) continue;
                stateSeq++;
                // n changes on every write so the iPad can tell the laptop is alive without trusting clocks
                string body = json.Substring(0, json.Length - 1) + ",\"n\":" + stateSeq + "}";
                RelayWrite("PUT", "s.json", body);
                last = json;
                lastSent = Now();
            }
        }

        // ------------------------------------------------------------------ direct web server (home Wi-Fi)

        static void LocalServer()
        {
            TcpListener listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
            Log("direct server listening");
            while (true)
            {
                TcpClient client = listener.AcceptTcpClient();
                ThreadPool.QueueUserWorkItem(delegate { ServeClient(client); });
            }
        }

        static void ServeClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 10000;
                    NetworkStream stream = client.GetStream();
                    string method, target;
                    Dictionary<string, string> headers;
                    byte[] body;
                    if (!ReadRequest(stream, out method, out target, out headers, out body)) return;
                    Route(stream, method, target, body);
                }
                catch (Exception e) { Log("direct: " + e.Message); }
            }
        }

        static bool ReadRequest(NetworkStream stream, out string method, out string target,
                                out Dictionary<string, string> headers, out byte[] body)
        {
            method = target = null; headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); body = new byte[0];
            MemoryStream buffer = new MemoryStream();
            byte[] chunk = new byte[8192];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = stream.Read(chunk, 0, chunk.Length);
                if (n <= 0 || buffer.Length > 65536) return false;
                buffer.Write(chunk, 0, n);
                headerEnd = IndexOf(buffer.GetBuffer(), (int)buffer.Length, new byte[] { 13, 10, 13, 10 });
            }
            byte[] all = buffer.ToArray();
            string[] lines = Encoding.ASCII.GetString(all, 0, headerEnd).Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length < 2) return false;
            method = first[0];
            target = first[1];
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }
            int length = 0;
            if (headers.ContainsKey("Content-Length")) int.TryParse(headers["Content-Length"], out length);
            length = Math.Min(length, 65536);
            MemoryStream rest = new MemoryStream();
            rest.Write(all, headerEnd + 4, all.Length - headerEnd - 4);
            while (rest.Length < length)
            {
                int n = stream.Read(chunk, 0, chunk.Length);
                if (n <= 0) break;
                rest.Write(chunk, 0, n);
            }
            body = rest.ToArray();
            return true;
        }

        static int IndexOf(byte[] data, int length, byte[] pattern)
        {
            for (int i = 0; i <= length - pattern.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < pattern.Length && match; j++) match = data[i + j] == pattern[j];
                if (match) return i;
            }
            return -1;
        }

        static void Route(NetworkStream stream, string method, string target, byte[] body)
        {
            string path = target, query = "";
            int q = target.IndexOf('?');
            if (q >= 0) { path = target.Substring(0, q); query = target.Substring(q + 1); }
            string web = Path.Combine(home, "web");

            if (method == "GET" && (path == "/" || path == "/index.html"))
            { Send(stream, 200, "text/html; charset=utf-8", File.ReadAllBytes(Path.Combine(web, "index.html")), "no-cache"); return; }
            if (method == "GET" && path == "/icon.png" && File.Exists(Path.Combine(web, "icon.png")))
            { Send(stream, 200, "image/png", File.ReadAllBytes(Path.Combine(web, "icon.png")), "max-age=86400"); return; }
            if (method == "GET" && path == "/api/pair") { SendJson(stream, 200, Pair(query)); return; }
            if (!path.StartsWith("/api/")) { Send(stream, 404, "text/plain", Encoding.UTF8.GetBytes("not found"), "no-store"); return; }

            string key = null;
            foreach (string pair in query.Split('&'))
                if (pair.StartsWith("k=")) key = Uri.UnescapeDataString(pair.Substring(2));
            if (!SameSecret(key, room)) { SendJson(stream, 403, "{\"error\":\"wrong key\"}"); return; }

            if (method == "GET" && path == "/api/state") { SendJson(stream, 200, Json.Serialize(State())); return; }
            if (method == "GET" && path == "/api/wall")
            {
                if (wallpaperJpeg == null) Send(stream, 404, "text/plain", new byte[0], "no-store");
                else Send(stream, 200, "image/jpeg", wallpaperJpeg, "max-age=31536000");
                return;
            }
            if (method == "GET" && path == "/api/look")
            {
                byte[] picture = null;
                lock (lookHashes)
                    foreach (string look in Looks)
                        if (query.Contains("v=" + look) && lookJpegs.ContainsKey(look)) picture = lookJpegs[look];
                if (picture == null) Send(stream, 404, "text/plain", new byte[0], "no-store");
                else Send(stream, 200, "image/jpeg", picture, "max-age=31536000");
                return;
            }
            if (method == "GET" && path == "/api/icons") { SendJson(stream, 200, Json.Serialize(iconUrls)); return; }
            if (method == "POST" && path == "/api/cmd")
            {
                Dictionary<string, object> cmd = Json.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(body));
                Dictionary<string, object> result = Execute(cmd);
                SendJson(stream, 200, result == null ? "{\"ok\":true}" : Json.Serialize(result));
                return;
            }
            SendJson(stream, 404, "{\"error\":\"unknown\"}");
        }

        // The direct page pairs with the code pair.ps1 shows (kept in pair-code.txt as CODE|expiry).
        static string Pair(string query)
        {
            string code = null;
            foreach (string part in query.Split('&'))
                if (part.StartsWith("code=")) code = Uri.UnescapeDataString(part.Substring(5)).Replace(" ", "").ToUpperInvariant();
            string file = Path.Combine(home, "pair-code.txt");
            if (code == null || !File.Exists(file)) return "{\"error\":\"no code\"}";
            string[] saved = File.ReadAllText(file).Trim().Split('|');
            long expires;
            if (saved.Length != 2 || !long.TryParse(saved[1], out expires) || Now() > expires || !SameSecret(code, saved[0]))
                return "{\"error\":\"wrong code\"}";
            File.Delete(file);
            Dictionary<string, object> answer = new Dictionary<string, object>();
            answer["room"] = room;
            answer["db"] = db;
            return Json.Serialize(answer);
        }

        static bool SameSecret(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        static void SendJson(NetworkStream stream, int status, string json)
        {
            Send(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), "no-store");
        }

        static void Send(NetworkStream stream, int status, string type, byte[] body, string cache)
        {
            string reason = status == 200 ? "OK" : status == 403 ? "Forbidden" : "Not Found";
            string head = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: " + type +
                          "\r\nContent-Length: " + body.Length + "\r\nCache-Control: " + cache +
                          "\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.ASCII.GetBytes(head);
            stream.Write(h, 0, h.Length);
            stream.Write(body, 0, body.Length);
        }

        // ------------------------------------------------------------------ helpers

        public static string Str(Dictionary<string, object> d, string k)
        {
            object v;
            return d != null && d.TryGetValue(k, out v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        }

        public static int Int(Dictionary<string, object> d, string k, int fallback)
        {
            return (int)Long(d, k, fallback);
        }

        public static long Long(Dictionary<string, object> d, string k, long fallback)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return fallback;
            try { return Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture); }
            catch { return fallback; }
        }
    }

    // ---------------------------------------------------------------------- game keys

    public static class Keys
    {
        // Scan codes, so games that read raw keyboard input see real key presses. true = extended key.
        static readonly Dictionary<string, KeyValuePair<ushort, bool>> Codes = Build();

        static Dictionary<string, KeyValuePair<ushort, bool>> Build()
        {
            Dictionary<string, KeyValuePair<ushort, bool>> c = new Dictionary<string, KeyValuePair<ushort, bool>>();
            Action<string, int, bool> add = delegate (string n, int code, bool ext) { c[n] = new KeyValuePair<ushort, bool>((ushort)code, ext); };
            add("Esc", 0x01, false); add("1", 0x02, false); add("2", 0x03, false); add("3", 0x04, false);
            add("4", 0x05, false); add("5", 0x06, false); add("6", 0x07, false); add("Tab", 0x0F, false);
            add("Q", 0x10, false); add("W", 0x11, false); add("E", 0x12, false); add("R", 0x13, false);
            add("T", 0x14, false); add("Y", 0x15, false); add("I", 0x17, false); add("P", 0x19, false);
            add("Enter", 0x1C, false); add("Ctrl", 0x1D, false); add("A", 0x1E, false); add("S", 0x1F, false);
            add("D", 0x20, false); add("F", 0x21, false); add("G", 0x22, false); add("H", 0x23, false);
            add("Shift", 0x2A, false); add("Z", 0x2C, false); add("X", 0x2D, false); add("C", 0x2E, false);
            add("V", 0x2F, false); add("B", 0x30, false); add("M", 0x32, false); add("Alt", 0x38, false);
            add("Space", 0x39, false); add("Up", 0x48, true); add("Left", 0x4B, true); add("Right", 0x4D, true);
            add("Down", 0x50, true);
            return c;
        }

        static readonly object Lock = new object();
        static readonly Dictionary<string, DateTime> held = new Dictionary<string, DateTime>();
        static readonly Dictionary<string, int> lastSeq = new Dictionary<string, int>();
        static string session = "";

        public static bool Known(string name) { return name != null && Codes.ContainsKey(name); }

        // state: 1 = down (or still down), 0 = up. seq orders events from one page load, so a late
        // "down" that arrives after its "up" becomes a short tap instead of a stuck key.
        public static void Handle(string name, int state, string pageSession, int seq)
        {
            if (!Known(name)) return;
            lock (Lock)
            {
                if ((pageSession ?? "") != session) { session = pageSession ?? ""; lastSeq.Clear(); }
                int last;
                if (seq > 0 && lastSeq.TryGetValue(name, out last) && seq <= last)
                {
                    if (state == 1 && !held.ContainsKey(name)) Tap(name);
                    return;
                }
                if (seq > 0) lastSeq[name] = seq;
                if (state == 1)
                {
                    if (!held.ContainsKey(name)) Send(name, false);
                    held[name] = DateTime.UtcNow;
                }
                else if (held.ContainsKey(name))
                {
                    held.Remove(name);
                    Send(name, true);
                }
            }
        }

        static void Tap(string name)
        {
            Send(name, false);
            Thread.Sleep(40);
            Send(name, true);
        }

        public static void ReleaseExpired(int timeoutMs)
        {
            lock (Lock)
            {
                List<string> expired = new List<string>();
                foreach (KeyValuePair<string, DateTime> k in held)
                    if ((DateTime.UtcNow - k.Value).TotalMilliseconds > timeoutMs) expired.Add(k.Key);
                foreach (string name in expired)
                {
                    held.Remove(name);
                    Send(name, true);
                }
            }
        }

        static void Send(string name, bool up)
        {
            KeyValuePair<ushort, bool> code = Codes[name];
            uint flags = Native.KEYEVENTF_SCANCODE | (up ? Native.KEYEVENTF_KEYUP : 0u) | (code.Value ? Native.KEYEVENTF_EXTENDEDKEY : 0u);
            Native.SendKey(code.Key, flags);
            if (Environment.GetEnvironmentVariable("LOKAPAD_TEST") == "1") Agent.Log("key " + name + (up ? " up" : " down"));
        }
    }

    // ---------------------------------------------------------------------- apps

    public static class Apps
    {
        // name, label, Start menu shortcut names, Microsoft Store package + app id
        static readonly string[][] Known =
        {
            new[] { "steam", "Steam", "Steam.lnk", "" },
            new[] { "epic", "Epic Games", "Epic Games Launcher.lnk", "" },
            new[] { "whatsapp", "WhatsApp", "WhatsApp.lnk", "5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App" },
            new[] { "discord", "Discord", "Discord.lnk", "" },
            new[] { "chrome", "Chrome", "Google Chrome.lnk", "" },
            new[] { "spotify", "Spotify", "Spotify.lnk", "SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify" },
            new[] { "vscode", "VS Code", "Visual Studio Code.lnk", "" },
            new[] { "obs", "OBS", "OBS Studio.lnk|OBS Studio (64bit).lnk", "" },
            new[] { "telegram", "Telegram", "Telegram.lnk", "TelegramMessengerLLP.TelegramDesktop_t4vj0pshhgkwm!Telegram.TelegramDesktop.Store" },
        };

        static readonly object Lock = new object();
        static Dictionary<string, string> targets = new Dictionary<string, string>();  // name -> .lnk path or shell:AppsFolder id

        // Finds the apps that are really installed, the same way the Start menu does.
        public static void Detect()
        {
            Dictionary<string, string> shortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) })
            {
                try
                {
                    if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                    foreach (string lnk in Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories))
                        if (!shortcuts.ContainsKey(Path.GetFileName(lnk))) shortcuts[Path.GetFileName(lnk)] = lnk;
                }
                catch (Exception e) { Agent.Log("start menu: " + e.Message); }
            }
            string packages = Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "Packages");

            Dictionary<string, string> found = new Dictionary<string, string>();
            foreach (string[] app in Known)
            {
                string target = null;
                foreach (string lnk in app[2].Split('|'))
                    if (target == null && shortcuts.ContainsKey(lnk)) target = shortcuts[lnk];
                if (target == null && app[3].Length > 0 && Directory.Exists(Path.Combine(packages, app[3].Split('!')[0])))
                    target = "shell:AppsFolder\\" + app[3];
                if (target != null) found[app[0]] = target;
            }
            lock (Lock) targets = found;
        }

        public static Dictionary<string, string> Targets()
        {
            lock (Lock) return new Dictionary<string, string>(targets);
        }

        public static List<object> Installed()
        {
            Dictionary<string, string> t = Targets();
            List<object> list = new List<object>();
            foreach (string[] app in Known)
            {
                if (!t.ContainsKey(app[0])) continue;
                Dictionary<string, object> a = new Dictionary<string, object>();
                a["n"] = app[0];
                a["label"] = app[1];
                list.Add(a);
            }
            return list;
        }

        public static Dictionary<string, object> Open(string name)
        {
            string target;
            if (name == null || !Targets().TryGetValue(name, out target)) return Agent.Result(false, "not installed");
            // The Windows shell opens shortcuts only from an STA thread; a worker thread can hang on it.
            string error = null;
            Thread opener = new Thread(delegate ()
            {
                try
                {
                    ProcessStartInfo info = target.StartsWith("shell:")
                        ? new ProcessStartInfo("explorer.exe", target)
                        : new ProcessStartInfo(target);
                    info.UseShellExecute = true;
                    Process.Start(info);
                }
                catch (Exception e) { error = e.Message; }
            });
            opener.SetApartmentState(ApartmentState.STA);
            opener.IsBackground = true;
            opener.Start();
            if (!opener.Join(8000)) Agent.Log("open " + name + ": still starting");  // slow first start, not an error
            if (error != null) Agent.Log("open " + name + ": " + error);
            return Agent.Result(error == null, error);
        }
    }

    // ---------------------------------------------------------------------- memory

    public static class Memory
    {
        [StructLayout(LayoutKind.Sequential)]
        class MEMORYSTATUSEX
        {
            public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            public uint dwMemoryLoad;
            public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll")]
        static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX status);

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        [DllImport("psapi.dll")]
        static extern bool EmptyWorkingSet(IntPtr process);

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, PROCESS_SET_QUOTA = 0x0100;

        static ulong Available()
        {
            MEMORYSTATUSEX s = new MEMORYSTATUSEX();
            GlobalMemoryStatusEx(s);
            return s.ullAvailPhys;
        }

        // Asks every app it may touch to hand back memory it isn't using right now (like RAM cleaner apps do).
        public static Dictionary<string, object> Free()
        {
            ulong before = Available();
            int trimmed = 0;
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, false, p.Id);
                    if (h == IntPtr.Zero) continue;
                    if (EmptyWorkingSet(h)) trimmed++;
                    CloseHandle(h);
                }
                catch { }
                finally { p.Dispose(); }
            }
            Thread.Sleep(1500);
            long freed = (long)Available() - (long)before;
            Dictionary<string, object> r = Agent.Result(true, null);
            r["mb"] = Math.Max(0, freed / (1024 * 1024));
            r["apps"] = trimmed;
            Agent.Log("freed " + r["mb"] + " MB from " + trimmed + " apps");
            return r;
        }
    }

    // ---------------------------------------------------------------------- sound per app

    public static class Mixer
    {
        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr group, int flags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr group, int flags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
        }

        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int SetDisplayName(string name, IntPtr context);
            [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
            [PreserveSig] int SetIconPath(string path, IntPtr context);
            [PreserveSig] int GetGroupingParam(out Guid group);
            [PreserveSig] int SetGroupingParam(ref Guid group, IntPtr context);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
            [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetProcessId(out uint pid);
            [PreserveSig] int IsSystemSoundsSession();
        }

        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface ISimpleAudioVolume
        {
            [PreserveSig] int SetMasterVolume(float level, IntPtr context);
            [PreserveSig] int GetMasterVolume(out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        const int AudioSessionStateExpired = 2;

        class Session { public string Key; public string Name; public ISimpleAudioVolume Volume; }

        static List<Session> All()
        {
            List<Session> list = new List<Session>();
            object manager = Audio.Activate(Audio.Render, typeof(IAudioSessionManager2).GUID);
            IAudioSessionManager2 sessionManager = manager as IAudioSessionManager2;
            if (sessionManager == null) return list;
            IAudioSessionEnumerator sessions;
            if (sessionManager.GetSessionEnumerator(out sessions) != 0 || sessions == null) return list;
            int count;
            sessions.GetCount(out count);
            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl2 control;
                if (sessions.GetSession(i, out control) != 0 || control == null) continue;
                int state;
                control.GetState(out state);
                if (state == AudioSessionStateExpired) continue;
                Session s = new Session();
                s.Volume = control as ISimpleAudioVolume;
                if (s.Volume == null) continue;
                if (control.IsSystemSoundsSession() == 0) { s.Key = "system"; s.Name = "System sounds"; }
                else
                {
                    uint pid;
                    control.GetProcessId(out pid);
                    try
                    {
                        using (Process p = Process.GetProcessById((int)pid))
                        {
                            s.Key = p.ProcessName.ToLowerInvariant();
                            s.Name = FriendlyName(p);
                        }
                    }
                    catch { continue; }
                }
                list.Add(s);
            }
            return list;
        }

        static string FriendlyName(Process p)
        {
            try
            {
                string description = p.MainModule.FileVersionInfo.FileDescription;
                if (!string.IsNullOrEmpty(description) && description.Length <= 28) return description;
            }
            catch { }
            string n = p.ProcessName;
            return n.Length == 0 ? "App" : char.ToUpperInvariant(n[0]) + n.Substring(1);
        }

        // one row per app (Chrome's many tabs count as one), loudest setting first
        public static List<object> Sessions()
        {
            List<object> rows = new List<object>();
            try
            {
                Dictionary<string, Dictionary<string, object>> byApp = new Dictionary<string, Dictionary<string, object>>();
                foreach (Session s in All())
                {
                    if (byApp.ContainsKey(s.Key)) continue;
                    float level; bool muted;
                    s.Volume.GetMasterVolume(out level);
                    s.Volume.GetMute(out muted);
                    Dictionary<string, object> row = new Dictionary<string, object>();
                    row["p"] = s.Key;
                    row["name"] = s.Name;
                    row["level"] = (int)Math.Round(level * 100);
                    row["muted"] = muted;
                    byApp[s.Key] = row;
                }
                foreach (Dictionary<string, object> row in byApp.Values) if ((string)row["p"] != "system") rows.Add(row);
                if (byApp.ContainsKey("system")) rows.Add(byApp["system"]);
            }
            catch (Exception e) { Agent.Log("mixer: " + e.Message); }
            return rows;
        }

        public static Dictionary<string, object> SetLevel(string key, int level)
        {
            if (key == null || level < 0) return Agent.Result(false, "bad value");
            int changed = 0;
            foreach (Session s in All())
                if (s.Key == key) { s.Volume.SetMasterVolume(Math.Min(100, level) / 100f, IntPtr.Zero); changed++; }
            return Agent.Result(changed > 0, "that app isn't playing sound now");
        }

        public static Dictionary<string, object> ToggleMute(string key)
        {
            List<Session> matching = All().FindAll(delegate (Session s) { return s.Key == key; });
            if (matching.Count == 0) return Agent.Result(false, "that app isn't playing sound now");
            bool muted;
            matching[0].Volume.GetMute(out muted);
            foreach (Session s in matching) s.Volume.SetMute(!muted, IntPtr.Zero);
            Dictionary<string, object> r = Agent.Result(true, null);
            r["muted"] = !muted;
            return r;
        }
    }

    // ---------------------------------------------------------------------- speakers & mic

    public static class Audio
    {
        public const int Render = 0, Capture = 1;

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumerator { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
        }

        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float level, IntPtr context);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr context);
            [PreserveSig] int GetMasterVolumeLevel(out float level);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint channel, float level, IntPtr context);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, IntPtr context);
            [PreserveSig] int GetChannelVolumeLevel(uint channel, out float level);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }

        public static object Activate(int flow, Guid iid)
        {
            IMMDeviceEnumerator devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            IMMDevice device;
            if (devices.GetDefaultAudioEndpoint(flow, 0, out device) != 0 || device == null) return null;
            object endpoint;
            if (device.Activate(ref iid, 23, IntPtr.Zero, out endpoint) != 0) return null;
            return endpoint;
        }

        static IAudioEndpointVolume Endpoint(int flow)
        {
            return Activate(flow, typeof(IAudioEndpointVolume).GUID) as IAudioEndpointVolume;
        }

        public static Dictionary<string, object> Read(int flow)
        {
            try
            {
                IAudioEndpointVolume v = Endpoint(flow);
                if (v == null) return null;
                float level; bool muted;
                v.GetMasterVolumeLevelScalar(out level);
                v.GetMute(out muted);
                Dictionary<string, object> s = new Dictionary<string, object>();
                s["level"] = (int)Math.Round(level * 100);
                s["muted"] = muted;
                return s;
            }
            catch { return null; }
        }

        public static Dictionary<string, object> ToggleMute(int flow)
        {
            try
            {
                IAudioEndpointVolume v = Endpoint(flow);
                if (v == null) return null;
                bool muted;
                v.GetMute(out muted);
                v.SetMute(!muted, IntPtr.Zero);
            }
            catch (Exception e) { Agent.Log("mute: " + e.Message); }
            return Read(flow);
        }
    }

    // ---------------------------------------------------------------------- Windows calls

    public static class Native
    {
        public const byte VK_VOLUME_DOWN = 0xAE, VK_VOLUME_UP = 0xAF, VK_MEDIA_NEXT = 0xB0,
                          VK_MEDIA_PREV = 0xB1, VK_MEDIA_PLAY_PAUSE = 0xB3, VK_LWIN = 0x5B, VK_SNAPSHOT = 0x2C;
        public const uint KEYEVENTF_EXTENDEDKEY = 0x1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_SCANCODE = 0x8;

        [StructLayout(LayoutKind.Sequential)]
        struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Sequential)]
        struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

        [StructLayout(LayoutKind.Explicit)]
        struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

        [StructLayout(LayoutKind.Sequential)]
        struct INPUT { public uint type; public InputUnion u; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern uint SendInput(uint count, INPUT[] inputs, int size);

        [DllImport("user32.dll")]
        static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        [DllImport("user32.dll")]
        public static extern bool LockWorkStation();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern bool SystemParametersInfo(uint action, uint param, string value, uint flags);

        public static void SetWallpaper(string file)
        {
            const uint SPI_SETDESKWALLPAPER = 0x14, SPIF_UPDATEINIFILE = 0x1, SPIF_SENDCHANGE = 0x2;
            SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, file, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
        }

        [DllImport("powrprof.dll")]
        static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [StructLayout(LayoutKind.Sequential)]
        struct LUID_AND_ATTRIBUTES { public long Luid; public uint Attributes; }

        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES { public uint Count; public LUID_AND_ATTRIBUTES Privilege; }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool LookupPrivilegeValue(string system, string name, out long luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returned);

        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();

        [DllImport("user32.dll")]
        static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);

        static void EnableShutdownPrivilege()
        {
            IntPtr token;
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) return; // ADJUST_PRIVILEGES | QUERY
            TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
            tp.Count = 1;
            tp.Privilege.Attributes = 2; // enabled
            LookupPrivilegeValue(null, "SeShutdownPrivilege", out tp.Privilege.Luid);
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }

        public static void Sleep()
        {
            EnableShutdownPrivilege();
            // Laptops with Modern Standby refuse this call; turning the screen off puts them to sleep instead.
            if (!SetSuspendState(false, false, false)) ScreenOff();
        }

        public static void ScreenOff()
        {
            PostMessage(new IntPtr(0xFFFF), 0x0112, new IntPtr(0xF170), new IntPtr(2)); // SC_MONITORPOWER, off
        }

        // Turns the screen back on (from "Screen off", or dimmed): a tiny mouse nudge, like touching the mouse.
        public static void WakeScreen()
        {
            SetThreadExecutionState(0x2); // ES_DISPLAY_REQUIRED
            INPUT[] move = new INPUT[2];
            move[0].type = 0; move[0].u.mi.dx = 1; move[0].u.mi.dwFlags = 0x1;   // MOUSEEVENTF_MOVE
            move[1].type = 0; move[1].u.mi.dx = -1; move[1].u.mi.dwFlags = 0x1;
            SendInput(2, move, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void SendKey(ushort scanCode, uint flags)
        {
            INPUT[] input = new INPUT[1];
            input[0].type = 1; // keyboard
            input[0].u.ki.wScan = scanCode;
            input[0].u.ki.dwFlags = flags;
            SendInput(1, input, Marshal.SizeOf(typeof(INPUT)));
        }

        public static void TapVirtualKey(byte vk)
        {
            keybd_event(vk, 0, 0, UIntPtr.Zero);
            keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        public static void Screenshot()
        {
            // Win+PrintScreen: Windows saves it to Pictures\Screenshots and dims the screen for a moment
            keybd_event(VK_LWIN, 0, 0, UIntPtr.Zero);
            keybd_event(VK_SNAPSHOT, 0, 0, UIntPtr.Zero);
            keybd_event(VK_SNAPSHOT, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
    }
}
