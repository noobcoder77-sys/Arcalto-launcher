using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Arcalto
{
    enum Advice { Fix, Consider, Hardware, Good }

    class Finding
    {
        public Advice Kind;
        public string Title, Detail, Button;
        // Dirección que se abre, o el nombre de un arreglo que Arcalto sabe hacer.
        public string Do;
        public bool ByArcalto { get { return Do != null && !Do.Contains(":"); } }
    }

    class RamModule { public double GB; public int Rated, Speed, Type, Form; public string Slot = "", Part = ""; }
    class ScreenInfo { public string Name, Adapter; public int Width, Height, Hz, MaxHz; }
    class DiskInfo { public string Letter; public double Total, Free; public bool? Slow; public List<Game> Games = new List<Game>(); }

    class PcInfo
    {
        public string Cpu = "", Gpu;
        public int Threads;
        public double Vram, FreeRam, TotalRam;
        public DateTime DriverDate;
        public bool Laptop, MemoryIntegrity, WindowsGameMode = true, Recording, PowerReady, PowerMissing, GpuSchedulingOff;
        public List<RamModule> Ram = new List<RamModule>();
        public List<ScreenInfo> Screens = new List<ScreenInfo>();
        public List<DiskInfo> Disks = new List<DiskInfo>();
        public List<string> Startup = new List<string>(), Unread = new List<string>();
    }

    // Read solo lee el equipo; Judge saca las conclusiones y no toca nada.
    static class Analyzer
    {
        const string Integrated = @"^(AMD )?Radeon(\(TM\))?( RX)?( Vega( \d+)?)? Graphics|^AMD Radeon(\(TM\))? \d+M$|Intel.*(HD|UHD|Iris)|Intel\(R\) Graphics|Basic Display";
        const string Run = @"\Microsoft\Windows\CurrentVersion\Run", Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

        public static PcInfo Read(List<Game> games, UserData data)
        {
            var pc = new PcInfo { PowerReady = data.GameMode && data.HighPerformance || Native.ActivePlan() == Session.HighPerformancePlan };
            Action<string, Action> part = (name, work) =>
            {
                // Que falle una lectura no debe tumbar el resto del análisis.
                try { work(); }
                catch (Exception e) { Log.Write("Análisis, " + name + ": " + e.Message); pc.Unread.Add(name); }
            };
            pc.PowerMissing = !Native.HasPlan(Session.HighPerformancePlan);
            pc.Laptop = (Forms.SystemInformation.PowerStatus.BatteryChargeStatus & Forms.BatteryChargeStatus.NoSystemBattery) == 0;
            part("procesador", () =>
            {
                foreach (var o in Query("SELECT Name, NumberOfLogicalProcessors FROM Win32_Processor"))
                { pc.Cpu = Regex.Replace(((string)o["Name"]).Trim(), @"\s+", " "); pc.Threads += Convert.ToInt32(o["NumberOfLogicalProcessors"]); }
            });
            part("memoria", () =>
            {
                foreach (var o in Query("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem"))
                { pc.TotalRam = Convert.ToDouble(o["TotalVisibleMemorySize"]) / 1048576; pc.FreeRam = Convert.ToDouble(o["FreePhysicalMemory"]) / 1048576; }
                foreach (var o in Query("SELECT * FROM Win32_PhysicalMemory"))
                    pc.Ram.Add(new RamModule
                    {
                        GB = Convert.ToDouble(o["Capacity"]) / 1073741824, Rated = Convert.ToInt32(o["Speed"]), Speed = Convert.ToInt32(o["ConfiguredClockSpeed"]),
                        Type = Convert.ToInt32(o["SMBIOSMemoryType"]), Form = Convert.ToInt32(o["FormFactor"]), Slot = o["DeviceLocator"] + " " + o["BankLabel"], Part = ("" + o["PartNumber"]).Trim()
                    });
            });
            part("gráfica", () => ReadGpu(pc));
            part("pantalla", () => pc.Screens = Display.Screens());
            part("discos", () =>
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
                    pc.Disks.Add(new DiskInfo
                    {
                        Letter = d.Name.Substring(0, 1), Total = d.TotalSize, Free = d.AvailableFreeSpace, Slow = Display.SeeksSlowly(d.Name.Substring(0, 2)),
                        Games = games.Where(g => g.Dir.StartsWith(d.Name, StringComparison.OrdinalIgnoreCase)).ToList()
                    });
            });
            part("ajustes de Windows", () =>
            {
                const string cu = @"HKEY_CURRENT_USER\Software\Microsoft\", control = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\";
                pc.WindowsGameMode = !0.Equals(Registry.GetValue(cu + "GameBar", "AutoGameModeEnabled", 1));
                pc.Recording = 1.Equals(Registry.GetValue(cu + @"Windows\CurrentVersion\GameDVR", "HistoricalCaptureEnabled", 0));
                pc.MemoryIntegrity = 1.Equals(Registry.GetValue(control + @"DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0));
                pc.GpuSchedulingOff = 1.Equals(Registry.GetValue(control + "GraphicsDrivers", "HwSchMode", 0));
            });
            part("programas de inicio", () => ReadStartup(pc));
            return pc;
        }

        static IEnumerable<ManagementObject> Query(string text)
        {
            using (var search = new ManagementObjectSearcher(text)) return search.Get().Cast<ManagementObject>().ToList();
        }

        static void ReadGpu(PcInfo pc)
        {
            var memory = new Dictionary<string, double>();
            using (var cards = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                foreach (var name in cards.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d{4}$")))
                    using (var k = cards.OpenSubKey(name))
                    {
                        // Win32_VideoController.AdapterRAM se queda en 4 GB; este valor no.
                        var size = k.GetValue("HardwareInformation.qwMemorySize");
                        var card = k.GetValue("DriverDesc") as string;
                        if (size is long && card != null) memory[card] = (long)size / 1073741824.0;
                    }
            var best = Query("SELECT Name, DriverDate FROM Win32_VideoController").Where(o => o["DriverDate"] != null)
                .Select(o => new { Name = (string)o["Name"], Date = ManagementDateTimeConverter.ToDateTime((string)o["DriverDate"]) })
                .OrderBy(g => IsIntegrated(g.Name)).ThenByDescending(g => memory.ContainsKey(g.Name) ? memory[g.Name] : 0).FirstOrDefault();
            if (best == null) return;
            pc.Gpu = best.Name; pc.DriverDate = best.Date;
            memory.TryGetValue(best.Name, out pc.Vram);
        }

        static void ReadStartup(PcInfo pc)
        {
            var lists = new[]
            {
                Tuple.Create(Registry.CurrentUser, "Software" + Run, "Run"), Tuple.Create(Registry.LocalMachine, "SOFTWARE" + Run, "Run"),
                Tuple.Create(Registry.LocalMachine, @"SOFTWARE\WOW6432Node" + Run, "Run32")
            };
            foreach (var l in lists)
                using (var k = l.Item1.OpenSubKey(l.Item2))
                    if (k != null) pc.Startup.AddRange(k.GetValueNames().Where(n => n != "" && Enabled(l.Item1, l.Item3, n)));
            foreach (var f in new[] { Tuple.Create(Registry.CurrentUser, Environment.SpecialFolder.Startup), Tuple.Create(Registry.LocalMachine, Environment.SpecialFolder.CommonStartup) })
            {
                var dir = Environment.GetFolderPath(f.Item2);
                if (Directory.Exists(dir)) pc.Startup.AddRange(Directory.GetFiles(dir, "*.lnk").Where(x => Enabled(f.Item1, "StartupFolder", Path.GetFileName(x))).Select(Path.GetFileNameWithoutExtension));
            }
            // Seguridad y antitrampas tienen que arrancar con Windows.
            pc.Startup.RemoveAll(n => Regex.IsMatch(n, "^(SecurityHealth|Riot Vanguard|Arcalto)$", RegexOptions.IgnoreCase));
        }

        static bool Enabled(RegistryKey hive, string list, string name)
        {
            using (var k = hive.OpenSubKey(Approved + list))
            {
                var state = k == null ? null : k.GetValue(name) as byte[];
                return state == null || state.Length == 0 || (state[0] & 1) == 0;
            }
        }

        public static bool IsIntegrated(string name) { return Regex.IsMatch(name, Integrated, RegexOptions.IgnoreCase); }

        // shortcut: se guía por el nombre del modelo, no por pruebas; cuando se mida el uso al jugar, usar esa medida.
        public static bool IsOldCpu(string name)
        {
            var intel = Regex.Match(name, @"\bi[3579]-(\d{4,5})");
            if (intel.Success)
            {
                var n = intel.Groups[1].Value;
                return int.Parse(n.Substring(0, n.Length == 5 || n[0] == '1' ? 2 : 1)) <= 7;
            }
            var ryzen = Regex.Match(name, @"Ryzen \d (?:PRO )?(\d)\d{3}");
            if (ryzen.Success) return int.Parse(ryzen.Groups[1].Value) <= 2;
            return Regex.IsMatch(name, @"\bFX\b|Core\(TM\)2|Pentium|Celeron|Athlon|\bA\d+-");
        }

        // La velocidad de fábrica suele ir en la referencia del módulo (F4-3600C16, CMK16GX4M2B3200C16).
        public static int PartSpeed(string part)
        {
            return Regex.Matches(part, @"(?<!\d)(2666|2933|3000|3200|3466|3600|3733|3800|4000|4133|4266|4400|4800|5200|5600|6000|6200|6400|6600|6800|7200|7600|8000)(?!\d{2})")
                .Cast<Match>().Select(m => int.Parse(m.Value)).DefaultIfEmpty(0).Max();
        }

        public static List<Finding> Judge(PcInfo pc, DateTime now)
        {
            var all = new List<Finding>();
            Action<Advice, string, string, string, string> add = (kind, title, detail, button, act) =>
                all.Add(new Finding { Kind = kind, Title = title, Detail = detail, Button = button, Do = act });
            Action<string, string> good = (title, detail) => add(Advice.Good, title, detail, null, null);

            // Pantalla
            foreach (var s in pc.Screens)
            {
                var name = pc.Screens.Count > 1 ? "Pantalla " + (pc.Screens.IndexOf(s) + 1) : "Tu pantalla";
                if (s.MaxHz > s.Hz + 5) add(Advice.Fix, name + " va a " + s.Hz + " Hz y admite " + s.MaxHz, "Elige " + s.MaxHz + " Hz en Windows. Verás el movimiento más fluido sin gastar nada.", "Abrir ajuste", "ms-settings:display-advanced");
                else good(name + " va a " + s.Hz + " Hz", "Es el máximo que Windows ofrece a " + s.Width + " × " + s.Height + ".");
                if (!pc.Laptop && pc.Gpu != null && !IsIntegrated(pc.Gpu) && s.Adapter != null && IsIntegrated(s.Adapter))
                    add(Advice.Fix, name + " está conectada a la gráfica integrada", "Pasa el cable a una salida de tu " + pc.Gpu + ", más abajo en la parte de atrás del PC.", null, null);
            }

            // Ajustes
            if (pc.PowerMissing) good("Tu PC administra la energía por su cuenta", "Windows no trae aquí el plan de alto rendimiento, algo normal en muchos portátiles.");
            else if (pc.PowerReady) good("Alto rendimiento al jugar", "Arcalto o Windows ya lo ponen cuando abres un juego.");
            else add(Advice.Fix, "Juegas con el plan de energía normal", "Arcalto puede poner alto rendimiento solo mientras juegas.", "Activar", "power");
            if (pc.WindowsGameMode) good("Modo de juego de Windows encendido", "Da prioridad al juego y evita instalaciones a media partida.");
            else add(Advice.Fix, "El modo de juego de Windows está apagado", "Da prioridad al juego y evita instalaciones a media partida.", "Encender", "gamemode");
            if (pc.Recording) add(Advice.Fix, "Windows graba tus partidas en segundo plano", "Gasta gráfica y disco todo el rato. Si lo apagas, Xbox Game Bar ya no podrá guardar lo que acaba de pasar; grabar a mano sigue funcionando.", "Apagar", "recording");
            if (pc.GpuSchedulingOff) add(Advice.Consider, "Programación de GPU por hardware apagada", "Puede reducir la latencia o causar tirones, según el juego. Pruébala y compara.", "Ver ajuste", "advanced");
            if (pc.MemoryIntegrity) good("Integridad de memoria encendida", "Puede costar algo de rendimiento, pero protege Windows y algunos antitrampas la piden. Déjala así.");

            // Memoria
            double ram = pc.Ram.Count > 0 ? pc.Ram.Sum(m => m.GB) : Math.Ceiling(pc.TotalRam);
            if (ram > 0)
            {
                if (ram < 15) add(Advice.Hardware, "Tienes " + ram.ToString("0") + " GB de RAM", "Muchos juegos actuales piden 16 GB. Con menos hay tirones y cargas lentas, y suele ser la mejora más barata.", null, null);
                else good(ram.ToString("0") + " GB de RAM", ram < 31 ? "Suficiente para la mayoría de los juegos actuales." : "De sobra para jugar.");
                if (pc.TotalRam > 0 && pc.FreeRam < 4) add(Advice.Consider, "Ahora mismo quedan " + pc.FreeRam.ToString("0.0") + " GB de RAM libres", "Cierra programas antes de jugar, sobre todo el navegador.", "Ver cuáles", "close");
            }
            // 8 es un módulo de sobremesa; la memoria de un portátil no suele poder ajustarse.
            if (pc.Ram.Count > 0 && pc.Ram.All(m => m.Form == 8))
            {
                int speed = pc.Ram.Min(m => m.Speed), rated = pc.Ram.Min(m => Math.Max(m.Rated, PartSpeed(m.Part)));
                bool basic = pc.Ram[0].Type == 26 && speed <= 2666 || pc.Ram[0].Type == 34 && speed <= 4800;
                if (speed > 0 && rated > speed * 1.05) add(Advice.Fix, "Tu RAM va a " + speed + " MT/s y es de " + rated, "Entra en la BIOS al encender (Supr o F2) y activa el perfil XMP, EXPO o DOCP.", null, null);
                else if (speed > 0 && basic) add(Advice.Consider, "Tu RAM va a la velocidad básica, " + speed + " MT/s", "Mira en su etiqueta si admite más. Si es así, activa XMP o EXPO en la BIOS.", null, null);
                else if (speed > 0) good("RAM a su velocidad", "Funciona a " + speed + " MT/s.");
                var channels = pc.Ram.Select(m => Regex.Match(m.Slot, @"CHANNEL\s*([A-H])", RegexOptions.IgnoreCase).Groups[1].Value.ToUpperInvariant()).ToList();
                if (pc.Ram.Count == 1) add(Advice.Hardware, "Tienes un solo módulo de RAM", "Dos iguales trabajan a la vez. Se nota sobre todo con gráfica integrada.", null, null);
                else if (channels.All(c => c != "") && channels.Distinct().Count() == 1) add(Advice.Fix, "Tus módulos de RAM comparten canal", "Con el PC apagado, ponlos en las ranuras que indique el manual de la placa, normalmente la 2 y la 4.", null, null);
                else if (channels.All(c => c != "")) good("RAM en varios canales", "Los módulos están bien repartidos.");
            }

            // Discos
            var fast = pc.Disks.Where(d => d.Slow == false).OrderByDescending(d => d.Free).FirstOrDefault();
            foreach (var d in pc.Disks)
            {
                if (d.Slow == true && d.Games.Count > 0)
                    add(Advice.Consider, d.Games.Count == 1 ? d.Games[0].Name + " está en un disco duro" : d.Games.Count + " juegos están en un disco duro",
                        Names(d.Games.Select(g => g.Name)) + ". " + (fast != null ? "Muévelos desde su launcher a " + fast.Letter + ":, que es SSD y tiene " + Text.Size((long)fast.Free) + " libres." : "Un SSD acortaría mucho las cargas."), "Ver espacio", "space");
                double free = d.Free / d.Total;
                if (free < 0.15) add(free < 0.05 ? Advice.Fix : Advice.Consider, "A " + d.Letter + ": le quedan " + Text.Size((long)d.Free) + " libres (" + (free * 100).ToString("0") + " %)",
                    "Un disco casi lleno puede ir más lento y frenar actualizaciones. Intenta dejar un 15 % libre.", "Ver espacio", "space");
            }
            var system = pc.Disks.FirstOrDefault(d => d.Letter == Environment.SystemDirectory.Substring(0, 1));
            if (system != null && system.Slow == true) add(Advice.Hardware, "Windows está en un disco duro", "Pasarlo a un SSD es el cambio que más se nota en todo el PC.", null, null);
            if (pc.Disks.Any(d => d.Games.Count > 0) && pc.Disks.All(d => d.Games.Count == 0 || d.Slow == false)) good("Juegos en SSD", "Todos tus juegos están en discos rápidos.");

            // Gráfica
            if (pc.Gpu != null)
            {
                int height = pc.Screens.Select(s => s.Height).DefaultIfEmpty(1080).Max(), need = height > 1200 ? 8 : 6;
                if (IsIntegrated(pc.Gpu)) add(Advice.Hardware, "No tienes gráfica dedicada", pc.Gpu + " sirve para juegos ligeros. Para los exigentes, una gráfica dedicada es lo que más cambia.", null, null);
                else if (pc.Vram > 0 && pc.Vram < need - 0.5) add(Advice.Hardware, "Tu gráfica tiene " + pc.Vram.ToString("0") + " GB de memoria", "Para tu pantalla conviene tener " + need + " GB o más. Mientras tanto, baja la calidad de las texturas.", null, null);
                else good(pc.Gpu, pc.Vram > 0 ? "Con " + pc.Vram.ToString("0") + " GB de memoria, adecuada para tu pantalla." : "Gráfica dedicada.");
                int months = (int)((now - pc.DriverDate).TotalDays / 30.4);
                if (months >= 12) add(months < 24 ? Advice.Consider : Advice.Fix, "El driver de la gráfica tiene " + (months < 24 ? "más de un año" : months / 12 + " años"), "Los nuevos corrigen fallos y mejoran juegos recientes.", "Descargar",
                    pc.Gpu.Contains("NVIDIA") ? "https://www.nvidia.com/drivers" : pc.Gpu.Contains("Intel") ? "https://www.intel.com/content/www/us/en/download-center/home.html" : "https://www.amd.com/support");
                else good("Driver de la gráfica reciente", "Es de " + pc.DriverDate.ToString("MMMM 'de' yyyy", new System.Globalization.CultureInfo("es-MX")) + ".");
            }

            // Procesador
            if (pc.Cpu != "")
            {
                if (IsOldCpu(pc.Cpu)) add(Advice.Hardware, "Tu procesador ya tiene unos años", pc.Cpu + ". Puede limitar los juegos nuevos. Cambiarlo suele implicar también placa y RAM.", null, null);
                else if (pc.Threads < 8) add(Advice.Hardware, "Tu procesador tiene " + pc.Threads + " hilos", pc.Cpu + ". Muchos juegos actuales aprovechan 8 o más.", null, null);
                else good(pc.Cpu, pc.Threads + " hilos, adecuado para jugar.");
            }

            if (pc.Startup.Count >= 5) add(Advice.Consider, pc.Startup.Count + " programas arrancan con Windows", Names(pc.Startup) + ". Quita los que no necesites siempre.", "Elegir", "ms-settings:startupapps");
            else if (!pc.Unread.Contains("programas de inicio")) good("Inicio de Windows ligero", "Arrancan pocos programas.");

            var pieces = all.Where(f => f.Kind == Advice.Hardware).ToList();
            if (pieces.Count > 1) pieces[0].Detail += " Es lo primero que yo cambiaría.";
            return all.OrderBy(f => f.Kind).ToList();
        }

        static string Names(IEnumerable<string> names)
        {
            var list = names.ToList();
            return string.Join(", ", list.Take(6)) + (list.Count > 6 ? " y " + (list.Count - 6) + " más" : "");
        }
    }

    static class Display
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DevMode
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public ushort SpecVersion, DriverVersion, Size, DriverExtra;
            public uint Fields; public int X, Y; public uint Orientation, FixedOutput;
            public short Color, Duplex, YResolution, TTOption, Collate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
            public ushort LogPixels; public uint BitsPerPel, Width, Height, Flags, Frequency;
            public uint R1, R2, R3, R4, R5, R6, R7, R8;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DisplayDevice
        {
            public int Size;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
            public uint State;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string device, int mode, ref DevMode data);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice data, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
        [DllImport("kernel32.dll")] static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, int[] input, int inSize, int[] output, int outSize, out int read, IntPtr overlapped);

        public static List<ScreenInfo> Screens()
        {
            var list = new List<ScreenInfo>();
            var device = new DisplayDevice { Size = Marshal.SizeOf(typeof(DisplayDevice)) };
            for (uint i = 0; EnumDisplayDevices(null, i, ref device, 0); i++)
            {
                if ((device.State & 1) == 0) continue;
                var mode = new DevMode { Size = (ushort)Marshal.SizeOf(typeof(DevMode)) };
                if (!EnumDisplaySettings(device.Name, -1, ref mode)) continue;
                var s = new ScreenInfo { Name = device.Name, Adapter = device.Text, Width = (int)mode.Width, Height = (int)mode.Height, Hz = (int)mode.Frequency, MaxHz = (int)mode.Frequency };
                for (int n = 0; EnumDisplaySettings(device.Name, n, ref mode); n++)
                    if (mode.Width == s.Width && mode.Height == s.Height) s.MaxHz = Math.Max(s.MaxHz, (int)mode.Frequency);
                list.Add(s);
            }
            return list;
        }

        // Un disco duro mueve un cabezal para buscar; un SSD no. null: el disco no lo dice (algunos USB).
        public static bool? SeeksSlowly(string drive)
        {
            using (var h = CreateFile(@"\\.\" + drive, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                int read; var output = new int[3];
                if (h.IsInvalid || !DeviceIoControl(h, 0x2D1400, new[] { 7, 0, 0 }, 12, output, 12, out read, IntPtr.Zero) || read < 9) return null;
                return (output[2] & 0xFF) != 0;
            }
        }
    }
}
