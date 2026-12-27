using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Win32;

namespace Arcalto
{
    // Un valor del registro. Default es lo que trae Windows; null significa que no existe.
    class RegValue
    {
        public readonly string Key, Name;
        public readonly object On, Default;
        public RegValue(string key, string name, object on, object @default) { Key = key; Name = name; On = on; Default = @default; }

        public object Read() { return Registry.GetValue(Key, Name, null); }

        public void Write(object value)
        {
            if (value != null) { Registry.SetValue(Key, Name, value, value is int ? RegistryValueKind.DWord : RegistryValueKind.String); return; }
            int cut = Key.IndexOf('\\');
            var hive = Key.Substring(0, cut) == "HKEY_CURRENT_USER" ? Registry.CurrentUser : Registry.LocalMachine;
            using (var k = hive.OpenSubKey(Key.Substring(cut + 1), true)) if (k != null) k.DeleteValue(Name, false);
        }

        public static string Encode(object v)
        {
            if (v == null) return null;
            if (v is int) return "d:" + v;
            if (v is string) return "s:" + v;
            throw new InvalidDataException("Tipo de registro inesperado: " + v.GetType().Name);
        }

        public static object Decode(string s)
        {
            if (s == null) return null;
            return s.StartsWith("d:") ? (object)int.Parse(s.Substring(2)) : s.Substring(2);
        }
    }

    class Tweak
    {
        const string CU = @"HKEY_CURRENT_USER\", LM = @"HKEY_LOCAL_MACHINE\", Win = @"Software\Microsoft\Windows\CurrentVersion\", Policy = @"SOFTWARE\Policies\Microsoft\Windows\";

        public string Id, Title, Detail, Cost;
        public string Group;
        // 0 bajo, 1 medio, 2 alto.
        public int Risk;
        public bool Restart;
        public RegValue[] Values;
        // Lo aplica el analizador; no sale en la lista, pero se puede revertir.
        public bool Repair;

        public bool Admin { get { return Values.Any(v => v.Key.StartsWith(LM)); } }
        public bool IsOn { get { return Values.All(v => v.On.Equals(v.Read())); } }

        public const string Free = "Liberar recursos", Private = "Privacidad", Feel = "Cómo se comporta Windows";

        // Nada de aquí toca Defender, Windows Update ni el aislamiento del núcleo: bajan la seguridad
        // y los anti-cheat como Vanguard pueden exigirlos.
        // Tampoco están SystemResponsiveness = 0 (Windows lo trata como 20) ni otros trucos sin documentar.
        public static readonly Tweak[] All =
        {
            new Tweak { Id = "edge", Group = Free, Title = "Edge no se queda abierto de fondo", Detail = "Edge deja de arrancar con Windows y se cierra de verdad cuando lo cierras.",
                Cost = "tardará un poco más en abrir y dirá que lo administra tu organización.", Values = new[] {
                new RegValue(LM + @"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, null),
                new RegValue(LM + @"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, null) } },
            new Tweak { Id = "dvr", Group = Free, Title = "Sin grabación en segundo plano", Detail = "Apaga las capturas de Xbox Game Bar.",
                Cost = "no podrás grabar clips con ella.", Values = new[] {
                new RegValue(CU + @"System\GameConfigStore", "GameDVR_Enabled", 0, 1),
                new RegValue(CU + Win + "GameDVR", "AppCaptureEnabled", 0, null) } },
            new Tweak { Id = "transparency", Group = Free, Title = "Sin transparencias", Detail = "Quita el efecto translúcido de la barra de tareas y el menú Inicio.",
                Cost = "solo cambia el aspecto de Windows.", Values = new[] {
                new RegValue(CU + Win + @"Themes\Personalize", "EnableTransparency", 0, 1) } },
            new Tweak { Id = "hags", Group = Free, Risk = 1, Restart = true, Title = "Programación de GPU por hardware", Detail = "La gráfica organiza su propio trabajo. Puede bajar la latencia.",
                Cost = "en algunos juegos provoca tirones. Pruébalo y compara.", Values = new[] {
                new RegValue(LM + @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, null) } },
            new Tweak { Id = "background", Group = Free, Risk = 1, Restart = true, Title = "Sin apps de la Tienda en segundo plano", Detail = "Las apps de la Tienda dejan de trabajar cuando no las usas.",
                Cost = "WhatsApp y otras pueden no avisarte. La búsqueda de Windows y el sonido de juegos de Xbox pueden fallar al cambiar de ventana.", Values = new[] {
                new RegValue(LM + Policy + "AppPrivacy", "LetAppsRunInBackground", 2, null) } },
            new Tweak { Id = "onedrive", Group = Free, Risk = 2, Restart = true, Title = "Desactivar OneDrive", Detail = "OneDrive deja de abrirse y de sincronizar. No se desinstala ni se borra nada.",
                Cost = "tus archivos dejan de copiarse a la nube, y los que solo están en la nube no se abrirán desde este PC.", Values = new[] {
                new RegValue(LM + Policy + "OneDrive", "DisableFileSyncNGSC", 1, null) } },

            new Tweak { Id = "telemetry", Group = Private, Risk = 1, Restart = true, Title = "Telemetría al mínimo", Detail = "Detiene el servicio de diagnóstico y el historial de actividad.",
                Cost = "Windows dirá que tu organización administra esas opciones y no podrás recibir versiones Insider. En Home y Pro, Windows puede seguir enviando datos obligatorios.", Values = new[] {
                new RegValue(LM + Policy + "DataCollection", "AllowTelemetry", 0, null),
                new RegValue(LM + Policy + "System", "PublishUserActivities", 0, null),
                new RegValue(LM + @"SYSTEM\CurrentControlSet\Services\DiagTrack", "Start", 4, 2) } },
            new Tweak { Id = "ads", Group = Private, Title = "Sin sugerencias ni publicidad", Detail = "Quita apps sugeridas, instalaciones promocionadas y el ID de publicidad.",
                Cost = "nada que vayas a echar en falta.", Values = new[] {
                new RegValue(CU + Win + "AdvertisingInfo", "Enabled", 0, 1),
                new RegValue(CU + Win + "ContentDeliveryManager", "SilentInstalledAppsEnabled", 0, 1),
                new RegValue(CU + Win + "ContentDeliveryManager", "SystemPaneSuggestionsEnabled", 0, 1) } },
            new Tweak { Id = "bing", Group = Private, Title = "Sin Bing en el menú Inicio", Detail = "La búsqueda se centra en lo que hay en tu PC.",
                Cost = "no verás resultados de internet. Algunas versiones de Windows 11 lo ignoran.", Values = new[] {
                new RegValue(CU + Win + "Search", "BingSearchEnabled", 0, null) } },
            new Tweak { Id = "delivery", Group = Private, Title = "No compartir actualizaciones", Detail = "Tu PC deja de enviar actualizaciones de Windows a otros equipos.",
                Cost = "si tienes varios PC, cada uno descargará las suyas.", Values = new[] {
                new RegValue(LM + Policy + "DeliveryOptimization", "DODownloadMode", 0, null) } },

            new Tweak { Id = "mouse", Group = Feel, Title = "Sin aceleración del ratón", Detail = "El puntero recorre siempre la misma distancia.",
                Cost = "cambia cómo se siente al apuntar; cuesta unos días acostumbrarse.", Values = new[] {
                new RegValue(CU + @"Control Panel\Mouse", "MouseSpeed", "0", "1"),
                new RegValue(CU + @"Control Panel\Mouse", "MouseThreshold1", "0", "6"),
                new RegValue(CU + @"Control Panel\Mouse", "MouseThreshold2", "0", "10") } },
            new Tweak { Id = "hibernate", Group = Feel, Risk = 1, Title = "Sin hibernación", Detail = "Libera varios GB en el disco de Windows.",
                Cost = "pierdes la hibernación y el inicio rápido: el PC tardará más en encender.", Values = new[] {
                new RegValue(LM + @"SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled", 0, 1) } },

            new Tweak { Id = "gamemode", Repair = true, Title = "Modo de juego de Windows", Values = new[] {
                new RegValue(CU + @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, null) } },
            new Tweak { Id = "recording", Repair = true, Title = "Sin grabar lo que acaba de pasar", Values = new[] {
                new RegValue(CU + Win + "GameDVR", "HistoricalCaptureEnabled", 0, null) } }
        };

        public List<string> Capture() { return Values.Select(v => RegValue.Encode(v.Read())).ToList(); }

        bool Matches(List<string> backup) { return backup != null && Values.Select(v => v.Read()).SequenceEqual(backup.Select(RegValue.Decode)); }

        public void Set(bool on, List<string> backup)
        {
            if (Id == "hibernate") { PowerCfg(on ? "/h off" : "/h on"); return; }
            var before = Capture();
            try { Write(on, backup); }
            catch
            {
                // Mejor sin aplicar que a medias.
                try { Write(false, before); } catch (Exception e) { Log.Write("Deshacer " + Id + ": " + e.Message); }
                throw;
            }
            if (Id == "mouse") Native.ApplyMouse(Values.Select(v => int.Parse((string)v.Read())).ToArray());
        }

        void Write(bool on, List<string> backup)
        {
            bool saved = backup != null && backup.Count == Values.Length;
            for (int i = 0; i < Values.Length; i++)
                Values[i].Write(on ? Values[i].On : saved ? RegValue.Decode(backup[i]) : Values[i].Default);
        }

        static void PowerCfg(string args)
        {
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"), args) { UseShellExecute = false, CreateNoWindow = true }))
            {
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException("powercfg " + args + " devolvió " + p.ExitCode);
            }
        }

        // Aplica una lista; lo que toca todo el equipo va en un solo proceso elevado (un solo aviso de Windows).
        public static void Change(UserData data, List<Tweak> list, bool on)
        {
            if (on)
            {
                // Una copia que ya existe es la original: si Windows deshizo parte del ajuste, no se pisa.
                foreach (var t in list) if (!t.IsOn && !data.Tweaks.ContainsKey(t.Id))
                {
                    data.Tweaks[t.Id] = t.Capture();
                    data.TweakDates[t.Id] = DateTime.Now.ToString("s");
                }
                if (!data.Save()) throw new IOException("no se pudo guardar tu valor anterior.");
            }
            var undone = new List<Tweak>();
            try
            {
                foreach (var t in list.Where(t => !t.Admin)) { t.Set(on, Backup(data, t)); if (!on) undone.Add(t); }
                var admin = list.Where(t => t.Admin).Select(t => t.Id).ToArray();
                if (admin.Length > 0) Elevate(Assembly.GetExecutingAssembly().Location, "--tweak " + (on ? "on " : "off ") + string.Join(",", admin));
                if (!on) undone = list;
            }
            finally
            {
                // La copia se borra solo si se revirtió o si todo está ya como antes. Que el ajuste no esté
                // completo no basta: Windows pudo deshacer una parte, y el resto aún necesita su valor anterior.
                foreach (var t in list) if (undone.Contains(t) || t.Matches(Backup(data, t))) { data.Tweaks.Remove(t.Id); data.TweakDates.Remove(t.Id); }
                data.Save();
            }
        }

        static List<string> Backup(UserData data, Tweak t)
        {
            List<string> b;
            return data.Tweaks.TryGetValue(t.Id, out b) ? b : null;
        }

        // Cambiable para poder probar sin pedir permiso de administrador.
        internal static Action<string, string> Elevate = RunElevatedProcess;

        static void RunElevatedProcess(string file, string args)
        {
            using (var p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
            {
                p.WaitForExit();
                if (p.ExitCode != 0) throw new InvalidOperationException("Windows no aceptó el cambio (código " + p.ExitCode + ").");
            }
        }

        // Proceso elevado: solo acepta los identificadores de la tabla.
        public static int RunElevated(string mode, string ids)
        {
            try
            {
                var data = UserData.Load();
                foreach (var id in ids.Split(',')) { var t = All.First(x => x.Id == id && x.Admin); t.Set(mode == "on", Backup(data, t)); }
                return 0;
            }
            catch (Exception e) { Log.Write("Ajuste " + ids + ": " + e); return 1; }
        }

        // Windows crea como mucho un punto cada 24 h y solo avisa; por eso se comprueba que haya uno nuevo.
        public static void RestorePoint()
        {
            const string script = "$ErrorActionPreference='Stop'; $a=@(Get-ComputerRestorePoint).Count; Checkpoint-Computer -Description 'Arcalto' -RestorePointType MODIFY_SETTINGS; if (@(Get-ComputerRestorePoint | Where-Object { $_.Description -eq 'Arcalto' }).Count -eq 0 -or @(Get-ComputerRestorePoint).Count -le $a) { exit 2 }";
            Elevate(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"), "-NoProfile -Command \"" + script + "\"");
        }
    }
}
