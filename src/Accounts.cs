using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace Arcalto
{
    public class Account
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Current { get; set; }
    }

    // Steam ya recuerda varias cuentas: basta con decirle cuál abrir.
    static class SteamAccounts
    {
        const string Key = @"HKEY_CURRENT_USER\Software\Valve\Steam";
        const string Block = "\\{(?:\\s*\"(?:[^\"\\\\]|\\\\.)*\")*\\s*\\}";

        static string Users { get { return Path.Combine((string)Registry.GetValue(Key, "SteamPath", ""), "config", "loginusers.vdf"); } }

        public static List<Account> List()
        {
            return File.Exists(Users) ? Parse(File.ReadAllText(Users), Registry.GetValue(Key, "AutoLoginUser", "") as string) : new List<Account>();
        }

        public static List<Account> Parse(string text, string current)
        {
            return Regex.Matches(text, Block).Cast<Match>().Select(m => new Account
            {
                Id = Vdf.Value(m.Value, "AccountName"), Name = Vdf.Value(m.Value, "PersonaName"),
                Current = Vdf.Value(m.Value, "AccountName").Equals(current, StringComparison.OrdinalIgnoreCase)
            }).ToList();
        }

        public static string Mark(string text, string id)
        {
            return Regex.Replace(text, Block, m => Regex.Replace(m.Value, "(\"(?:AutoLogin|MostRecent)\"\\s+\")\\d(\")",
                "${1}" + (Vdf.Value(m.Value, "AccountName") == id ? "1" : "0") + "${2}", RegexOptions.IgnoreCase));
        }

        // Con id vacío, Steam se abre pidiendo iniciar sesión.
        public static void Switch(string id)
        {
            if (!0.Equals(Registry.GetValue(Key, "RunningAppID", 0))) throw new InvalidOperationException("Cierra antes el juego de Steam que está abierto.");
            var exe = (string)Registry.GetValue(Key, "SteamExe", "");
            if (Running())
            {
                using (Process.Start(exe, "-shutdown")) { }
                for (int i = 0; i < 60 && Running(); i++) Thread.Sleep(500);
                if (Running()) throw new InvalidOperationException("Steam no se cerró. Ciérralo y prueba otra vez.");
            }
            // Steam reescribe este archivo al salir, por eso se cambia después.
            if (File.Exists(Users))
            {
                File.WriteAllText(Users + ".tmp", Mark(File.ReadAllText(Users), id));
                File.Replace(Users + ".tmp", Users, Users + ".arcalto.bak");
            }
            Registry.SetValue(Key, "AutoLoginUser", id);
            using (Process.Start(exe, id == "" ? "" : "-silent")) { }
        }

        static bool Running()
        {
            var found = Process.GetProcessesByName("steam");
            foreach (var p in found) p.Dispose();
            return found.Length > 0;
        }
    }

    // Riot solo recuerda una sesión. Se guarda la de cada cuenta, cifrada para este usuario de Windows.
    static class RiotAccounts
    {
        public static readonly string Live = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Riot Games\Riot Client\Data\RiotGamesPrivateSettings.yaml");
        public static readonly string Vault = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cuentas");

        public static Account Current(string live)
        {
            return File.Exists(live) ? Read(File.ReadAllText(live)) : null;
        }

        // El nombre va dentro del id_token, en su parte pública.
        static Account Read(string yaml)
        {
            var m = Regex.Match(yaml, @"id_token:\s*[""']?[\w-]+\.([\w-]+)\.");
            if (!m.Success) return null;
            try
            {
                var part = m.Groups[1].Value.Replace('-', '+').Replace('_', '/');
                var claims = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                    Encoding.UTF8.GetString(Convert.FromBase64String(part.PadRight((part.Length + 3) / 4 * 4, '='))));
                object acct, name = null;
                if (claims.TryGetValue("acct", out acct) && acct is Dictionary<string, object>) ((Dictionary<string, object>)acct).TryGetValue("game_name", out name);
                return new Account { Id = Regex.Replace((string)claims["sub"], @"[^\w-]", ""), Name = name as string ?? "Cuenta de Riot", Current = true };
            }
            catch (Exception e) { Log.Write("Sesión de Riot ilegible: " + e.GetType().Name); return null; }
        }

        public static List<Account> List(string live, string vault)
        {
            var list = new List<Account>();
            var now = Current(live);
            if (now != null) list.Add(now);
            if (Directory.Exists(vault))
                foreach (var file in Directory.GetFiles(vault, "*.riot"))
                {
                    if (now != null && Path.GetFileNameWithoutExtension(file) == now.Id) continue;
                    try
                    {
                        var a = Read(Encoding.UTF8.GetString(Open(file)));
                        if (a != null) { a.Current = false; list.Add(a); }
                    }
                    catch (CryptographicException) { Log.Write("Una cuenta guardada es de otro usuario de Windows: " + Path.GetFileName(file)); }
                }
            return list.OrderBy(a => a.Name).ToList();
        }

        static byte[] Open(string file) { return ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser); }

        // Primero guarda la sesión actual; con id vacío deja a Riot sin sesión para entrar con otra cuenta.
        public static void Swap(string live, string vault, string id)
        {
            var next = id == "" ? null : Open(Path.Combine(vault, id + ".riot"));
            var now = Current(live);
            if (now == null && File.Exists(live) && File.ReadAllText(live).Contains("id_token"))
                throw new InvalidOperationException("No reconozco la sesión actual de Riot, así que no la toqué.");
            if (now != null)
            {
                Directory.CreateDirectory(vault);
                File.WriteAllBytes(Path.Combine(vault, now.Id + ".riot"), ProtectedData.Protect(File.ReadAllBytes(live), null, DataProtectionScope.CurrentUser));
            }
            if (next != null) File.WriteAllBytes(live, next);
            else File.Delete(live);
        }

        public static void Switch(string id, string client)
        {
            foreach (var p in Native.UserProcesses())
                using (p.Key)
                    if (p.Value.IndexOf(@"\Riot Client\", StringComparison.OrdinalIgnoreCase) >= 0)
                        try { p.Key.Kill(); p.Key.WaitForExit(5000); }
                        catch (InvalidOperationException) { }
            Swap(Live, Vault, id);
            if (id == "") using (Process.Start(client)) { }
        }
    }
}
