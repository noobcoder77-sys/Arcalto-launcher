using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Arcalto
{
    public class Game
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Source { get; set; }
        public string Dir { get; set; }
        public string AltDir { get; set; }
        public string File { get; set; }
        public string Args { get; set; }
        public string CoverPath { get; set; }
        public string HeroPath { get; set; }
        public string LogoPath { get; set; }
        public string TrailerPath { get; set; }
        public string IconPath { get; set; }
        public long Size { get; set; }
        public int Minutes { get; set; }
        public DateTime LastPlayed { get; set; }
        public bool Pending { get; set; }
        public bool Manual { get; set; }
        public bool Favorite { get; set; }
        public bool Hidden { get; set; }

        public BitmapSource Cover { get; set; }
        public BitmapSource Icon { get; set; }
        public Brush Tint { get; set; }
        public BitmapSource Ambient { get; set; }
        public ImageSource Thumb { get { return Cover ?? Icon; } }
        public Visibility IconTile { get { return Cover == null ? Visibility.Visible : Visibility.Collapsed; } }
        public Visibility FavoriteMark { get { return Favorite ? Visibility.Visible : Visibility.Collapsed; } }

        // Una ruta manual en el Escritorio o en la raíz de un disco se compara entera, no por carpeta.
        public bool Owns(string path)
        {
            return Under(path, Dir) || (AltDir != null && Under(path, AltDir));
        }

        static bool Under(string path, string dir)
        {
            return path.Equals(dir, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(dir + "\\", StringComparison.OrdinalIgnoreCase);
        }
    }

    static class Finder
    {
        const RegexOptions IC = RegexOptions.IgnoreCase;

        static readonly Dictionary<string, string> BattleNetCodes = new Dictionary<string, string>
        {
            { "prometheus", "Pro" }, { "fenris", "Fen" }, { "wow", "WoW" }, { "diablo3", "D3" },
            { "hs_beta", "WTCG" }, { "s2", "S2" }, { "s1", "S1" }, { "heroes", "Hero" }, { "osi", "OSI" }
        };

        static string lastError;

        // Solo la lista, sin portadas: es barato y sirve para saber si algo cambió.
        // whole es falso si una tienda no se pudo leer, por ejemplo con Steam escribiendo sus archivos.
        public static List<Game> Detect(UserData data, out bool whole)
        {
            var games = new List<Game>();
            whole = true;
            foreach (Action<List<Game>> source in new Action<List<Game>>[] { Steam, Uninstall, Xbox, WindowsKnown })
            {
                // Un launcher roto no debe dejar la biblioteca vacía.
                try { source(games); }
                catch (Exception e)
                {
                    whole = false;
                    // Se repite cada pocos minutos: el mismo fallo se anota una vez.
                    if (lastError != e.ToString()) Log.Write("Detección: " + (lastError = e.ToString()));
                }
            }
            foreach (var m in data.Manual.ToList())
                if (File.Exists(m.Value)) games.Add(FromExe(m.Key, m.Value));
            return games;
        }

        public static bool Same(List<Game> a, List<Game> b)
        {
            Func<List<Game>, IEnumerable<string>> keys = l => l.Select(g => g.Id + "|" + g.Name + "|" + g.Dir + "|" + g.Pending).OrderBy(k => k, StringComparer.Ordinal);
            return keys(a).SequenceEqual(keys(b));
        }

        public static List<Game> Scan(UserData data) { bool whole; return Dress(Detect(data, out whole), data); }

        // Añade horas, favoritos y arte.
        public static List<Game> Dress(List<Game> games, UserData data)
        {
            foreach (var g in games)
            {
                PlayRecord r;
                if (data.Play.TryGetValue(g.Id, out r))
                {
                    if (g.Source != "Steam") g.Minutes = (int)(r.Seconds / 60);
                    var last = Vdf.FromUnix(r.Last);
                    if (last > g.LastPlayed) g.LastPlayed = last;
                }
                g.Favorite = data.Favorites.Contains(g.Id);
                g.Hidden = data.Hidden.Contains(g.Id);
                g.CoverPath = Art.Media(g, ".jpg") ?? g.CoverPath;
                g.HeroPath = Art.Media(g, ".hero.jpg") ?? g.HeroPath;
                g.LogoPath = Art.Media(g, ".logo.png") ?? g.LogoPath;
                g.TrailerPath = Art.Media(g, ".mp4");
                string custom;
                if (data.Covers.TryGetValue(g.Id, out custom) && File.Exists(custom)) g.CoverPath = custom;
                Art.Prepare(g);
            }
            return games;
        }

        static void Steam(List<Game> games)
        {
            var root = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (root == null) return;
            root = Clean(root);
            var played = SteamPlaytime(root);
            foreach (Match lib in Regex.Matches(Read(root + @"\steamapps\libraryfolders.vdf"), "\"path\"\\s+\"(.+?)\""))
            {
                var apps = lib.Groups[1].Value.Replace(@"\\", @"\") + @"\steamapps";
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    var t = Read(acf);
                    var id = Vdf.Value(t, "appid");
                    var name = Vdf.Value(t, "name");
                    var dir = apps + @"\common\" + Vdf.Value(t, "installdir");
                    if (id == "228980" || Regex.IsMatch(name, "^(Proton |Steam Linux Runtime|SteamVR$)") || !Directory.Exists(dir)) continue;
                    long size, flags;
                    long.TryParse(Vdf.Value(t, "SizeOnDisk"), out size);
                    long.TryParse(Vdf.Value(t, "StateFlags"), out flags);
                    var g = new Game
                    {
                        Id = "steam:" + id, Name = Tidy(name), Source = "Steam", Dir = dir, Size = size,
                        Pending = flags != 4, File = "steam://rungameid/" + id
                    };
                    Tuple<int, DateTime> p;
                    if (played.TryGetValue(id, out p)) { g.Minutes = p.Item1; g.LastPlayed = p.Item2; }
                    var cache = root + @"\appcache\librarycache\" + id;
                    if (Directory.Exists(cache))
                    {
                        var art = Directory.GetFiles(cache, "*", SearchOption.AllDirectories);
                        g.CoverPath = Pick(art, "^library_(600x900|capsule)");
                        g.HeroPath = Pick(art, "^library_hero(?!_blur)");
                        g.LogoPath = Pick(art, "^logo");
                    }
                    games.Add(g);
                }
            }
        }

        static string Pick(string[] files, string pattern)
        {
            return files.FirstOrDefault(f => Regex.IsMatch(Path.GetFileName(f), pattern, IC));
        }

        static Dictionary<string, Tuple<int, DateTime>> SteamPlaytime(string root)
        {
            var result = new Dictionary<string, Tuple<int, DateTime>>();
            if (!Directory.Exists(root + @"\userdata")) return result;
            // Con varias cuentas manda la última usada, igual que en Steam; las demás rellenan huecos.
            var files = Directory.GetDirectories(root + @"\userdata").Select(u => u + @"\config\localconfig.vdf")
                .Where(File.Exists).OrderByDescending(File.GetLastWriteTime);
            foreach (var file in files)
                foreach (var kv in Vdf.Playtimes(Read(file)))
                    if (!result.ContainsKey(kv.Key)) result[kv.Key] = kv.Value;
            return result;
        }

        // Epic, Riot y Battle.net dejan en "Desinstalar" todo lo necesario para abrir cada juego.
        static void Uninstall(List<Game> games)
        {
            var roots = new[] { Registry.CurrentUser, RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
                                RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32) };
            foreach (var root in roots)
                using (var all = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                {
                    if (all == null) continue;
                    foreach (var key in all.GetSubKeyNames())
                        using (var k = all.OpenSubKey(key))
                        {
                            var dir = k.GetValue("InstallLocation") as string;
                            var un = k.GetValue("UninstallString") as string;
                            if (string.IsNullOrEmpty(dir) || un == null || !Directory.Exists(dir)) continue;
                            dir = Clean(dir);
                            if (games.Any(x => x.Dir.Equals(dir, StringComparison.OrdinalIgnoreCase))) continue;
                            var icon = Clean(Regex.Replace(k.GetValue("DisplayIcon") as string ?? "", @",-?\d+$", ""));
                            var g = new Game { Id = key, Name = Tidy(k.GetValue("DisplayName") as string ?? key), Dir = dir, IconPath = icon };

                            var epic = Regex.Match(un, @"(com\.epicgames\.launcher://apps/[^?""]+)\?action=uninstall", IC);
                            var riot = Regex.Match(un, @"^""(.+?)"" --uninstall-product=(\S+) --uninstall-patchline=(\S+)", IC);
                            var blizz = Regex.Match(un, @"Blizzard Uninstaller\.exe.*--uid=(\S+)", IC);
                            if (epic.Success)
                            {
                                g.Source = "Epic Games";
                                g.File = epic.Groups[1].Value + "?action=launch&silent=true";
                            }
                            else if (riot.Success)
                            {
                                g.Source = "Riot Games";
                                g.File = riot.Groups[1].Value;
                                g.Args = "--launch-product=" + riot.Groups[2].Value + " --launch-patchline=" + riot.Groups[3].Value;
                            }
                            else if (blizz.Success && blizz.Groups[1].Value != "battle.net")
                            {
                                g.Source = "Battle.net";
                                g.File = icon;
                                string code;
                                var client = BattleNetClient();
                                if (client != null && BattleNetCodes.TryGetValue(blizz.Groups[1].Value, out code))
                                {
                                    g.File = client;
                                    g.Args = "--exec=\"launch " + code + "\"";
                                }
                            }
                            else continue;
                            games.Add(g);
                        }
                }
        }

        static string BattleNetClient()
        {
            var cmd = Registry.GetValue(@"HKEY_CLASSES_ROOT\battlenet\shell\open\command", null, null) as string ?? "";
            var m = Regex.Match(cmd, "^\"(.+?)\"");
            return m.Success && File.Exists(m.Groups[1].Value) ? m.Groups[1].Value : null;
        }

        static void Xbox(List<Game> games)
        {
            const string repo = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                var root = drive.Name + "XboxGames";
                if (!Directory.Exists(root)) continue;
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var content = dir + @"\Content";
                    if (!File.Exists(content + @"\MicrosoftGame.config")) continue;
                    var cfg = XDocument.Load(content + @"\MicrosoftGame.config").Root;
                    var identity = (string)cfg.Element("Identity").Attribute("Name");
                    var exe = cfg.Descendants("Executable").First();
                    var visuals = cfg.Element("ShellVisuals");
                    using (var packages = Registry.CurrentUser.OpenSubKey(repo))
                    {
                        var full = packages == null ? null : packages.GetSubKeyNames()
                            .FirstOrDefault(n => n.StartsWith(identity + "_", StringComparison.OrdinalIgnoreCase) && !n.Contains("_neutral_"));
                        if (full == null) continue;
                        var family = identity + "_" + full.Substring(full.LastIndexOf('_') + 1);
                        var g = new Game
                        {
                            Id = "xbox:" + identity, Source = "Xbox", Dir = content,
                            Name = Tidy((string)visuals.Attribute("DefaultDisplayName") ?? Path.GetFileName(dir)),
                            IconPath = content + "\\" + (string)exe.Attribute("Name"),
                            File = @"shell:AppsFolder\" + family + "!" + ((string)exe.Attribute("Id") ?? "Game")
                        };
                        using (var pkg = packages.OpenSubKey(full)) g.AltDir = pkg.GetValue("PackageRootFolder") as string;
                        var splash = content + "\\" + (string)visuals.Attribute("SplashScreenImage");
                        if (File.Exists(splash)) g.HeroPath = splash;
                        games.Add(g);
                    }
                }
            }
        }

        // Juegos sueltos: los exe que el propio Windows ya reconoció como juego.
        static void WindowsKnown(List<Game> games)
        {
            using (var store = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children"))
            {
                if (store == null) return;
                foreach (var key in store.GetSubKeyNames())
                    using (var k = store.OpenSubKey(key))
                    {
                        var exe = k.GetValue("MatchedExeFullPath") as string;
                        if (exe == null || !File.Exists(exe) || games.Any(g => g.Owns(exe))) continue;
                        if (Regex.IsMatch(exe, @"studio|editor|\\steamapps\\", IC)) continue;
                        games.Add(FromExe(null, exe));
                    }
            }
        }

        public static Game FromExe(string name, string exe)
        {
            var dir = Regex.Replace(Path.GetDirectoryName(exe), @"\\(binaries|bin)(\\(win64|win32|x64|x86))?$", "", IC);
            var info = FileVersionInfo.GetVersionInfo(exe);
            var shared = new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.MyDocuments }
                .Select(f => Environment.GetFolderPath(f));
            bool loose = Path.GetPathRoot(dir).TrimEnd('\\').Equals(dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                || dir.EndsWith(@"\Downloads", StringComparison.OrdinalIgnoreCase)
                || shared.Contains(dir, StringComparer.OrdinalIgnoreCase);
            return new Game
            {
                Id = "exe:" + exe.ToLowerInvariant(), Manual = name != null,
                Name = name ?? Tidy(string.IsNullOrWhiteSpace(info.ProductName) ? Path.GetFileNameWithoutExtension(exe) : info.ProductName),
                Source = Directory.Exists(dir + @"\.egstore") ? "Epic Games" : "En este PC",
                Dir = loose ? exe : dir, File = exe, IconPath = exe
            };
        }

        static string Read(string file) { return File.ReadAllText(file, Encoding.UTF8); }
        static string Clean(string path) { return path.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\'); }
        static string Tidy(string name) { return Regex.Replace(name, "[™®©]", "").Trim(); }

        public static long DirSize(string dir)
        {
            long total = 0;
            try
            {
                var info = new DirectoryInfo(dir);
                foreach (var f in info.GetFiles()) total += f.Length;
                foreach (var d in info.GetDirectories())
                    if ((d.Attributes & FileAttributes.ReparsePoint) == 0) total += DirSize(d.FullName);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            return total;
        }
    }

    static class Vdf
    {
        public static string Value(string text, string key)
        {
            return Regex.Match(text, "\"" + key + "\"\\s+\"(.*?)\"", RegexOptions.IgnoreCase).Groups[1].Value;
        }

        public static Dictionary<string, Tuple<int, DateTime>> Playtimes(string text)
        {
            var result = new Dictionary<string, Tuple<int, DateTime>>();
            foreach (Match m in Regex.Matches(text, "\"(\\d+)\"\\s*\\{([^{}]*)"))
            {
                int minutes; long last;
                int.TryParse(Value(m.Groups[2].Value, "Playtime"), out minutes);
                long.TryParse(Value(m.Groups[2].Value, "LastPlayed"), out last);
                if (minutes > 0 || last > 0) result[m.Groups[1].Value] = Tuple.Create(minutes, FromUnix(last));
            }
            return result;
        }

        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public static DateTime FromUnix(long s) { return s <= 0 ? DateTime.MinValue : Epoch.AddSeconds(s).ToLocalTime(); }
        public static long ToUnix(DateTime d) { return (long)(d.ToUniversalTime() - Epoch).TotalSeconds; }
    }

    static class Art
    {
        public static void Prepare(Game g)
        {
            // Los juegos Unreal y los que usan Easy Anti-Cheat traen su propia ilustración.
            if (g.HeroPath == null) g.HeroPath = Local(g.Dir, @"Binaries\Win64\EasyAntiCheat\SplashScreen.png");
            if (g.CoverPath == null) g.CoverPath = Local(g.Dir, @"Content\Splash\Splash.bmp") ?? Local(g.Dir, @"Splash\PCConsole\Splash.bmp") ?? g.HeroPath;
            g.Cover = Load(g.CoverPath, 340);
            g.Icon = Native.Icon(g.IconPath, 256);
            g.Tint = new LinearGradientBrush(Dominant(g.Cover ?? g.Icon, 1.0), Dominant(g.Cover ?? g.Icon, 0.45), 90);
            g.Tint.Freeze();
        }

        // Arte y tráileres oficiales guardados junto al exe: medios\<id del juego>.mp4, .jpg, .hero.jpg y .logo.png.
        public static string Media(Game g, string ending)
        {
            var path = MediaPath(g, ending);
            return File.Exists(path) ? path : null;
        }

        public static string MediaPath(Game g, string ending)
        {
            return Path.Combine(Path.GetDirectoryName(typeof(Art).Assembly.Location), "medios", Regex.Replace(g.Id, @"[^\w.-]", "_") + ending);
        }

        static string Local(string dir, string relative)
        {
            if (!Directory.Exists(dir)) return null;
            var direct = Path.Combine(dir, relative);
            if (File.Exists(direct)) return direct;
            try { return Directory.GetDirectories(dir).Select(d => Path.Combine(d, relative)).FirstOrDefault(File.Exists); }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static BitmapSource Load(string path, int width)
        {
            if (path == null) return null;
            try
            {
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.DecodePixelWidth = width;
                b.UriSource = new Uri(path);
                b.EndInit();
                b.Freeze();
                return b;
            }
            catch (Exception e) { Log.Write("Imagen " + path + ": " + e.Message); return null; }
        }

        // Media ponderada por saturación: el color que recuerdas del icono, no su gris promedio.
        static Color Dominant(BitmapSource src, double light)
        {
            if (src == null) return Color.FromRgb((byte)(90 * light), (byte)(96 * light), (byte)(110 * light));
            var small = new FormatConvertedBitmap(new TransformedBitmap(src,
                new ScaleTransform(24.0 / src.PixelWidth, 24.0 / src.PixelHeight)), PixelFormats.Bgra32, null, 0);
            var px = new byte[small.PixelWidth * small.PixelHeight * 4];
            small.CopyPixels(px, small.PixelWidth * 4, 0);
            double r = 0, g = 0, b = 0, sum = 0.001;
            for (int i = 0; i < px.Length; i += 4)
            {
                double max = Math.Max(px[i], Math.Max(px[i + 1], px[i + 2])), min = Math.Min(px[i], Math.Min(px[i + 1], px[i + 2]));
                double w = (0.02 + (max - min) / 255) * px[i + 3] / 255;
                b += px[i] * w; g += px[i + 1] * w; r += px[i + 2] * w; sum += w;
            }
            light *= 0.8;
            return Color.FromRgb((byte)(r / sum * light), (byte)(g / sum * light), (byte)(b / sum * light));
        }

        // Se desenfoca una vez a baja resolución; así el "cristal" no cuesta GPU mientras juegas.
        public static BitmapSource Blur(ImageSource src, Brush tint)
        {
            const int w = 320, h = 200, over = 60;
            var v = new DrawingVisual { Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 34 } };
            using (var dc = v.RenderOpen())
            {
                var area = new Rect(-over, -over, w + 2 * over, h + 2 * over);
                dc.DrawRectangle(tint, null, area);
                if (src != null) dc.DrawRectangle(new ImageBrush(src) { Stretch = Stretch.UniformToFill }, null, area);
            }
            var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            bmp.Render(v);
            bmp.Freeze();
            return bmp;
        }
    }
}
