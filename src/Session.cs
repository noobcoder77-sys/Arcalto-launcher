using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Threading;

namespace Arcalto
{
    public class PlayRecord { public double Seconds { get; set; } public long Last { get; set; } }

    public class UserData
    {
        public bool GameMode { get; set; }
        public bool HighPerformance { get; set; }
        public bool SimpleBoost { get; set; }
        public bool Sounds { get; set; }
        // Cerrar apps es opcional: apagado, CloseApps se conserva pero no se usa.
        public bool CloseOthers { get; set; }
        public int ReminderHours { get; set; }
        public List<string> CloseApps { get; set; }
        public List<string> Favorites { get; set; }
        public List<string> Hidden { get; set; }
        public Dictionary<string, string> Manual { get; set; }
        public Dictionary<string, string> Covers { get; set; }
        public Dictionary<string, PlayRecord> Play { get; set; }
        // Pendiente de deshacer si la app se cierra de golpe a mitad de partida.
        public string RestorePlan { get; set; }
        public List<string> Reopen { get; set; }
        // Valores de Windows anteriores a cada ajuste avanzado.
        public Dictionary<string, List<string>> Tweaks { get; set; }
        public Dictionary<string, string> TweakDates { get; set; }

        public UserData()
        {
            GameMode = true; HighPerformance = true; SimpleBoost = true; Sounds = true;
            CloseApps = new List<string>(); Favorites = new List<string>(); Hidden = new List<string>(); Reopen = new List<string>();
            Manual = new Dictionary<string, string>(); Covers = new Dictionary<string, string>();
            Play = new Dictionary<string, PlayRecord>();
            Tweaks = new Dictionary<string, List<string>>(); TweakDates = new Dictionary<string, string>();
        }

        internal static string PathName = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "datos.json");

        public static UserData Load()
        {
            if (!File.Exists(PathName)) return new UserData();
            // Si el archivo se daña, el guardado anterior conserva las copias que permiten deshacer los ajustes.
            foreach (var file in new[] { PathName, PathName + ".previo" }.Where(File.Exists))
            {
                try
                {
                    var data = new JavaScriptSerializer().Deserialize<UserData>(File.ReadAllText(file));
                    if (data != null) return data;
                }
                catch (Exception e) { Log.Write(Path.GetFileName(file) + " ilegible: " + e.Message); }
                try { File.Copy(file, PathName + ".bak", true); }
                catch (IOException) { }
            }
            return new UserData();
        }

        public bool Save()
        {
            try
            {
                var tmp = PathName + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(PathName)) File.Replace(tmp, PathName, PathName + ".previo"); else File.Move(tmp, PathName);
                return true;
            }
            catch (Exception e) { Log.Write("No se pudo guardar: " + e.Message); return false; }
        }
    }

    static class Log
    {
        public static void Write(string line)
        {
            try { File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "arcalto.log"), DateTime.Now.ToString("s") + " " + line + "\r\n"); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public class BackgroundApp
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public string Memory { get; set; }
        public bool Selected { get; set; }
        public System.Windows.Media.ImageSource Icon { get; set; }
    }

    // Detecta qué juego está abierto, cuenta el tiempo y enciende o apaga el modo juego.
    public class Session
    {
        public static readonly Guid HighPerformancePlan = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
        static readonly Regex Untouchable = new Regex(
            @"^(arcalto|recreo|steam.*|epicgameslauncher|epicwebhelper|battle\.net.*|agent|riotclient.*|vgtray|eadesktop|eabackground.*|xboxpcapp.*|gamingservices.*|gamebar.*|msedgewebview2)$",
            RegexOptions.IgnoreCase);

        // Cambiables para poder probar sin tocar el plan de verdad.
        internal static Func<Guid> ReadPlan = Native.ActivePlan;
        internal static Func<Guid, bool> WritePlan = Native.SetPlan;

        readonly UserData data;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        bool active, busy, fromHere, boosted;
        uint? stickyBefore;
        int missing, reminders;
        double playedSeconds, unsaved;
        DateTime lastTick, pendingUntil;

        public List<Game> Games = new List<Game>();
        public Game Current { get; private set; }
        public TimeSpan Elapsed { get { return TimeSpan.FromSeconds(playedSeconds); } }
        public event Action Changed;
        public event Action<string, string, Game> Notify;
        public event Action ReturnHome;

        public Session(UserData d)
        {
            data = d;
            active = d.RestorePlan != null || d.Reopen.Count > 0;
            timer.Tick += async delegate { await Tick(); };
        }

        public void Start() { timer.Start(); }

        public bool Launch(Game g)
        {
            if (Current != null)
            {
                Notify("Ya estás jugando", "Cierra " + Current.Name + " para abrir otro juego", Current);
                return false;
            }
            try
            {
                var info = new ProcessStartInfo(g.File, g.Args ?? "") { UseShellExecute = true };
                if (File.Exists(g.File)) info.WorkingDirectory = Path.GetDirectoryName(g.File);
                using (Process.Start(info)) { }
            }
            catch (Exception e)
            {
                Log.Write("Abrir " + g.Name + ": " + e);
                Notify("No se pudo abrir " + g.Name, "Comprueba que " + g.Source + " sigue instalado", g);
                return false;
            }
            fromHere = true;
            // Los launchers pueden actualizarse antes de abrir el juego.
            pendingUntil = DateTime.Now.AddMinutes(5);
            Enter();
            Notify("Abriendo " + g.Name, active ? "Modo juego activado" : g.Source, g);
            return true;
        }

        async Task Tick()
        {
            if (busy) return;
            busy = true;
            try
            {
                var games = Games;
                var found = await Task.Run(() => FindRunning(games));
                var now = DateTime.Now;
                double delta = (now - lastTick).TotalSeconds;
                lastTick = now;

                if (Current == null)
                {
                    if (found != null) Begin(found);
                    else if ((active || fromHere) && now > pendingUntil)
                    {
                        bool expired = fromHere;
                        fromHere = false;
                        if (active) Exit();
                        if (expired) Changed();
                    }
                    return;
                }
                // Dos lecturas vacías seguidas: algunos juegos se reinician a sí mismos al abrir.
                if (found == null && ++missing >= 2) { End(); return; }
                if (found != null) missing = 0;
                // Un salto grande significa que el PC estuvo suspendido.
                if (delta < 60) Count(delta);
            }
            catch (Exception e) { Log.Write("Sesión: " + e); }
            finally { busy = false; }
        }

        static Game FindRunning(List<Game> games)
        {
            Game hit = null;
            foreach (var p in Native.UserProcesses())
            {
                if (hit == null) hit = games.FirstOrDefault(g => g.Owns(p.Value));
                p.Key.Dispose();
            }
            return hit;
        }

        void Begin(Game g)
        {
            Current = g; playedSeconds = 0; unsaved = 0; reminders = 0; missing = 0;
            bool already = active;
            Enter();
            if (active && !already) Notify(g.Name, "Modo juego activado", g);
            Changed();
        }

        void Count(double seconds)
        {
            playedSeconds += seconds; unsaved += seconds;
            PlayRecord r;
            if (!data.Play.TryGetValue(Current.Id, out r)) data.Play[Current.Id] = r = new PlayRecord();
            r.Seconds += seconds;
            r.Last = Vdf.ToUnix(DateTime.Now);
            if (unsaved >= 60) { unsaved = 0; data.Save(); Changed(); }
            if (data.ReminderHours > 0 && playedSeconds >= (reminders + 1) * data.ReminderHours * 3600)
            {
                reminders++;
                Notify("Llevas " + Text.Duration((int)(playedSeconds / 60)), "Buen momento para estirar las piernas", Current);
            }
        }

        void End()
        {
            var g = Current;
            Current = null;
            g.LastPlayed = DateTime.Now;
            g.Minutes += (int)(playedSeconds / 60);
            Exit();
            data.Save();
            Notify("Jugaste " + Text.Duration((int)(playedSeconds / 60)), g.Name, g);
            Changed();
            if (fromHere) ReturnHome();
            fromHere = false;
        }

        void Enter()
        {
            if (active || !data.GameMode) return;
            active = true;
            if (data.HighPerformance) RaisePlan(data);
            if (data.SimpleBoost) Boost(true);
            if (data.CloseOthers && data.CloseApps.Count > 0) CloseApps();
        }

        // Primero se anota el plan y luego se cambia: si Arcalto muere en medio, sabe a cuál volver.
        internal static void RaisePlan(UserData data)
        {
            var plan = ReadPlan();
            if (plan == Guid.Empty || plan == HighPerformancePlan) return;
            data.RestorePlan = plan.ToString();
            if (data.Save() && WritePlan(HighPerformancePlan)) return;
            data.RestorePlan = null;
            data.Save();
        }

        internal static void LowerPlan(UserData data)
        {
            Guid plan;
            // Si ya no está el que puso Arcalto, lo cambió la persona y se respeta.
            if (Guid.TryParse(data.RestorePlan, out plan) && ReadPlan() == HighPerformancePlan && !WritePlan(plan))
            {
                Log.Write("No se pudo volver al plan de energía " + plan + "; se intentará al abrir Arcalto otra vez.");
                return;
            }
            data.RestorePlan = null;
        }

        // Nada de esto se guarda en Windows: si Arcalto muere, la pantalla vuelve sola a lo normal y las teclas, al iniciar sesión.
        void Boost(bool on)
        {
            if (on == boosted) return;
            boosted = on;
            Native.KeepAwake(on);
            if (on) stickyBefore = Native.MuteStickyKeys();
            else if (stickyBefore != null) Native.SetStickyKeys(stickyBefore.Value);
            using (var me = Process.GetCurrentProcess()) me.PriorityClass = on ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal;
        }

        async void CloseApps()
        {
            var names = data.CloseApps.ToList();
            try
            {
                var closed = await Task.Run(() => CloseGracefully(names));
                data.Reopen.AddRange(closed);
                data.Save();
                // La partida terminó mientras se cerraban.
                if (!active) Exit();
            }
            catch (Exception e) { Log.Write("Cerrar apps: " + e); }
        }

        // Solo pide cerrar, nunca fuerza: una app sin ventana puede estar guardando todavía.
        // Devuelve las que se cerraron del todo; las demás siguen abiertas.
        public static List<string> CloseGracefully(List<string> names)
        {
            var main = new Dictionary<string, string>();
            foreach (var g in Native.UserProcesses().Where(p => names.Contains(p.Key.ProcessName, StringComparer.OrdinalIgnoreCase)).GroupBy(p => p.Key.ProcessName))
            {
                main[g.Key] = g.FirstOrDefault(p => p.Key.MainWindowHandle != IntPtr.Zero).Value ?? g.First().Value;
                foreach (var p in g) if (p.Key.MainWindowHandle != IntPtr.Zero) p.Key.CloseMainWindow();
            }
            var open = main.Keys.ToList();
            for (int i = 0; i < 10 && open.Count > 0; i++)
            {
                System.Threading.Thread.Sleep(1000);
                var alive = Native.UserProcesses().Select(p => p.Key.ProcessName).ToList();
                open = open.Where(alive.Contains).ToList();
            }
            return main.Where(m => !open.Contains(m.Key)).Select(m => m.Value).ToList();
        }

        // Al apagar Windows no se reabre nada.
        public void Exit(bool reopen = true)
        {
            active = false;
            Boost(false);
            LowerPlan(data);
            if (reopen) foreach (var path in data.Reopen)
            {
                try { using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized })) { } }
                catch (Exception e)
                {
                    Log.Write("Reabrir " + path + ": " + e.Message);
                    Notify("No se pudo reabrir " + Path.GetFileNameWithoutExtension(path), "Ábrela desde el menú Inicio", null);
                }
            }
            data.Reopen.Clear();
            data.Save();
        }

        public List<BackgroundApp> BackgroundApps()
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
            var games = Games;
            var result = new List<BackgroundApp>();
            var groups = Native.UserProcesses()
                .Where(p => !p.Value.StartsWith(windows, StringComparison.OrdinalIgnoreCase) && !Untouchable.IsMatch(p.Key.ProcessName) && !games.Any(g => g.Owns(p.Value)))
                .GroupBy(p => p.Key.ProcessName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new { g.Key, Path = g.First().Value, Bytes = g.Sum(p => p.Key.WorkingSet64) })
                .Where(g => g.Bytes > 60L << 20 || data.CloseApps.Contains(g.Key))
                .OrderByDescending(g => g.Bytes).Take(14).ToList();
            foreach (var g in groups)
            {
                var description = FileVersionInfo.GetVersionInfo(g.Path).FileDescription;
                result.Add(new BackgroundApp
                {
                    Key = g.Key, Name = string.IsNullOrWhiteSpace(description) ? g.Key : description,
                    Memory = Text.Size(g.Bytes), Selected = data.CloseApps.Contains(g.Key), Icon = Native.Icon(g.Path, 48)
                });
            }
            // Las elegidas que ahora no están abiertas siguen visibles para poder quitarlas.
            foreach (var key in data.CloseApps.Where(k => result.All(r => !r.Key.Equals(k, StringComparison.OrdinalIgnoreCase))))
                result.Add(new BackgroundApp { Key = key, Name = key, Memory = "Cerrada ahora", Selected = true });
            return result;
        }
    }

    static class Text
    {
        static readonly System.Globalization.CultureInfo Es = new System.Globalization.CultureInfo("es-MX");

        public static string Duration(int minutes)
        {
            if (minutes < 1) return "menos de 1 min";
            if (minutes < 60) return minutes + " min";
            if (minutes >= 600 || minutes % 60 == 0) return (minutes / 60).ToString("N0", Es) + " h";
            return minutes / 60 + " h " + minutes % 60 + " min";
        }

        public static string Size(long bytes)
        {
            double gb = bytes / 1073741824.0;
            return gb >= 100 ? gb.ToString("N0", Es) + " GB" : gb >= 1 ? gb.ToString("N1", Es) + " GB" : (bytes >> 20) + " MB";
        }

        public static string When(DateTime d, DateTime now)
        {
            if (d == DateTime.MinValue) return "Sin partidas registradas";
            int days = (int)(now.Date - d.Date).TotalDays;
            if (days <= 0) return "Jugado hoy";
            if (days == 1) return "Jugado ayer";
            if (days < 30) return "Hace " + days + " días";
            return "Última vez en " + d.ToString(d.Year == now.Year ? "MMMM" : "MMMM 'de' yyyy", Es);
        }
    }
}
