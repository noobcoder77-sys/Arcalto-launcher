using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using System.Windows.Threading;

namespace Arcalto
{
    // Las filas de Nube.png siguen el orden de la demo.
    sealed class TrayOrb : IDisposable
    {
        enum Phase { Idle, Launch, Playing, Scan, Return }
        const int Count = 20;
        readonly Icon[] frames = new Icon[5 * Count];
        readonly NotifyIcon tray;
        readonly DispatcherTimer timer = new DispatcherTimer(DispatcherPriority.Background);
        Phase phase;
        bool playing, launching, scanning, returning, disposed;
        int frame, step;

        public TrayOrb(NotifyIcon tray)
        {
            this.tray = tray;
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Nube.png"))
            using (var sheet = new Bitmap(stream))
            {
                for (int i = 0; i < frames.Length; i++)
                {
                    if (i / Count == (int)Phase.Playing && i % Count != 0) continue;
                    int col = i / Count == (int)Phase.Playing ? Count / 2 : i % Count;
                    using (var tile = sheet.Clone(new Rectangle(col * 32, i / Count * 32, 32, 32), sheet.PixelFormat))
                    {
                        var handle = tile.GetHicon();
                        try { frames[i] = (Icon)Icon.FromHandle(handle).Clone(); }
                        finally { Native.DestroyIcon(handle); }
                    }
                }
            }
            timer.Tick += delegate { Advance(); };
            Refresh();
        }

        public void Launch()
        {
            launching = true;
            returning = false;
            Refresh();
        }

        public void SessionChanged(bool inGame)
        {
            if (playing == inGame && !launching) return;
            returning = playing && !inGame && !scanning;
            playing = inGame;
            launching = false;
            Refresh();
        }

        public void Analyze(bool busy)
        {
            scanning = busy;
            if (busy) returning = false;
            Refresh();
        }

        public bool Animating { get { return timer.IsEnabled; } }

        void Refresh()
        {
            if (disposed) return;
            var next = playing ? Phase.Playing : launching ? Phase.Launch :
                scanning ? Phase.Scan : returning ? Phase.Return : Phase.Idle;
            if (next == phase && tray.Icon != null) return;
            timer.Stop();
            phase = next;
            frame = 0;
            step = 1;
            tray.Text = "Arcalto · " + new[] { "En reposo", "Abriendo juego", "En partida", "Analizando el PC", "Fin de partida" }[(int)phase];
            tray.Icon = frames[(int)phase * Count];
            // En partida no hay trabajo periódico de la bandeja.
            if (playing) return;
            timer.Interval = TimeSpan.FromMilliseconds(phase == Phase.Idle ? 500 : phase == Phase.Scan ? 125 : 200);
            timer.Start();
        }

        void Advance()
        {
            if (frame == Count - 1)
            {
                if (phase == Phase.Launch) { timer.Stop(); return; }
                if (phase == Phase.Return) { returning = false; Refresh(); return; }
                step = -1;
            }
            if (frame == 0) step = 1;
            frame += step;
            tray.Icon = frames[(int)phase * Count + frame];
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            tray.Icon = null;
            foreach (var icon in frames) if (icon != null) icon.Dispose();
        }
    }
}
