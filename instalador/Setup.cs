using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("Instalador de Arcalto")]
[assembly: AssemblyProduct("Arcalto")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace ArcaltoSetup
{
    // Instala solo para el usuario actual, así no pide permisos de administrador.
    static class Setup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Arcalto");
        static string Shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Arcalto.lnk");
        static string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Arcalto";
        static string App { get { return Path.Combine(Dir, "Arcalto.exe"); } }
        static string Remover { get { return Path.Combine(Dir, "Desinstalar Arcalto.exe"); } }

        [STAThread]
        static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args.Contains("--uninstall")) Uninstall(); else Application.Run(new InstallWindow());
        }

        public static bool Running()
        {
            return Process.GetProcessesByName("Arcalto").Any(p =>
            {
                using (p)
                    try { return p.MainModule.FileName.Equals(App, StringComparison.OrdinalIgnoreCase); }
                    catch (System.ComponentModel.Win32Exception) { return false; }
                    catch (InvalidOperationException) { return false; }
            });
        }

        public static bool WaitClosed()
        {
            while (Running())
                if (MessageBox.Show("Arcalto está abierto. Ciérralo desde su icono junto al reloj (clic derecho, «Salir») y pulsa Reintentar.", "Arcalto", MessageBoxButtons.RetryCancel, MessageBoxIcon.Information) == DialogResult.Cancel) return false;
            return true;
        }

        // Al actualizar se cambian los archivos de la app; los datos de la persona no se tocan.
        public static void Install()
        {
            Directory.CreateDirectory(Path.Combine(Dir, "medios"));
            var me = Assembly.GetExecutingAssembly();
            foreach (var name in me.GetManifestResourceNames().Where(n => n != "app.ico"))
            {
                var target = Path.Combine(Dir, name.Replace('/', '\\'));
                using (var from = me.GetManifestResourceStream(name))
                using (var to = File.Create(target)) from.CopyTo(to);
            }
            if (!me.Location.Equals(Remover, StringComparison.OrdinalIgnoreCase)) File.Copy(me.Location, Remover, true);

            var type = Type.GetTypeFromProgID("WScript.Shell");
            var shell = Activator.CreateInstance(type);
            var link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { Shortcut });
            foreach (var p in new[] { new[] { "TargetPath", App }, new[] { "WorkingDirectory", Dir }, new[] { "Description", "Tus juegos en un solo lugar" } })
                link.GetType().InvokeMember(p[0], BindingFlags.SetProperty, null, link, new object[] { p[1] });
            link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);

            using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "Arcalto");
                k.SetValue("DisplayIcon", App);
                k.SetValue("DisplayVersion", "1.0");
                k.SetValue("InstallLocation", Dir);
                k.SetValue("UninstallString", "\"" + Remover + "\" --uninstall");
                k.SetValue("EstimatedSize", (int)(new DirectoryInfo(Dir).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024));
                k.SetValue("NoModify", 1);
                k.SetValue("NoRepair", 1);
            }
        }

        // Los ajustes avanzados cambian Windows y solo Arcalto guarda los valores anteriores.
        public static bool HasTweaks()
        {
            var data = Path.Combine(Dir, "datos.json");
            return File.Exists(data) && Regex.IsMatch(File.ReadAllText(data), "\"Tweaks\":\\{\\s*\"");
        }

        static void Uninstall()
        {
            if (!WaitClosed()) return;
            if (HasTweaks())
            {
                if (MessageBox.Show("Tienes opciones avanzadas activadas. Para recuperar tu Windows de antes, abre Arcalto y pulsa «Revertir todo» en «Configuración avanzada».\n\n¿Desinstalar igualmente y dejar esos cambios puestos? También se borran tus horas de juego, los tráileres y las cuentas de Riot guardadas en Arcalto.",
                    "Arcalto", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            }
            else if (MessageBox.Show("¿Desinstalar Arcalto? También se borran tus horas de juego, los tráileres y las cuentas de Riot guardadas en Arcalto. Tus juegos no se tocan.",
                "Arcalto", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            try
            {
                Remove();
                MessageBox.Show("Arcalto se desinstaló.", "Arcalto", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception e) { MessageBox.Show("No se pudo desinstalar del todo: " + e.Message, "Arcalto", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
            // Un programa no puede borrarse a sí mismo mientras corre; cmd lo hace al salir.
            Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >nul & del \"" + Remover + "\" & rmdir \"" + Dir + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetTempPath() });
        }

        // Solo lo que crea Arcalto: si alguien guardó algo más en la carpeta, se queda.
        public static void Remove()
        {
            File.Delete(Shortcut);
            using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                var value = run == null ? null : run.GetValue("Arcalto") as string;
                if (value != null && value.IndexOf(App, StringComparison.OrdinalIgnoreCase) >= 0) run.DeleteValue("Arcalto", false);
            }
            foreach (var f in new[] { "Arcalto.exe", "datos.json", "datos.json.tmp", "datos.json.bak", "datos.json.previo", "arcalto.log" }) File.Delete(Path.Combine(Dir, f));
            foreach (var d in new[] { "medios", "cuentas" }) if (Directory.Exists(Path.Combine(Dir, d))) Directory.Delete(Path.Combine(Dir, d), true);
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
        }

        public static void Open() { using (Process.Start(new ProcessStartInfo(App) { WorkingDirectory = Dir })) { } }
    }

    class InstallWindow : Form
    {
        // Icon.ToBitmap falla con los marcos PNG; el de 256 se lee tal cual del .ico.
        static Image BigIcon()
        {
            var data = new MemoryStream();
            using (var from = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")) from.CopyTo(data);
            var b = data.ToArray();
            for (int at = 6; at < 6 + 16 * BitConverter.ToInt16(b, 4); at += 16)
                if (b[at] == 0) return Image.FromStream(new MemoryStream(b, BitConverter.ToInt32(b, at + 12), BitConverter.ToInt32(b, at + 8)));
            return null;
        }

        public InstallWindow()
        {
            Text = "Instalar Arcalto";
            Icon = new Icon(Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"));
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96, 96);
            ClientSize = new Size(440, 330);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(21, 23, 28);
            ForeColor = Color.White;
            Font = new Font("Segoe UI", 10);

            var art = new PictureBox { Image = BigIcon(), SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(172, 28, 96, 96) };
            var title = new Label { Text = "Arcalto", Font = new Font("Segoe UI", 22, FontStyle.Bold), TextAlign = ContentAlignment.MiddleCenter, Bounds = new Rectangle(20, 130, 400, 46) };
            var note = new Label { Text = "Todos tus juegos en un solo lugar.\nSe instala solo para ti y no pide permisos.", ForeColor = Color.FromArgb(196, 198, 204), TextAlign = ContentAlignment.TopCenter, Bounds = new Rectangle(20, 180, 400, 60) };
            var go = new Button { Text = "Instalar", Font = new Font("Segoe UI", 11, FontStyle.Bold), FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Color.FromArgb(16, 17, 20), Bounds = new Rectangle(130, 256, 180, 44) };
            go.FlatAppearance.BorderSize = 0;
            AcceptButton = go;
            Controls.AddRange(new Control[] { art, title, note, go });

            bool ready = false;
            go.Click += delegate
            {
                try
                {
                    if (ready) { Setup.Open(); Close(); return; }
                    if (!Setup.WaitClosed()) return;
                    Setup.Install();
                    ready = true;
                    note.Text = "Instalado. Lo tienes en el menú Inicio.\nPara quitarlo, ve a Aplicaciones en Windows.";
                    go.Text = "Abrir Arcalto";
                }
                catch (Exception e) { MessageBox.Show(this, "No se pudo instalar: " + e.Message, "Arcalto", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            };
        }
    }
}
