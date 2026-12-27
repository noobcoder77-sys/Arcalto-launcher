using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Media;
using System.Text;
using System.Threading.Tasks;

namespace Arcalto
{
    // Los sonidos se calculan al abrir la app: no hay archivos ni licencias de nadie.
    // Motivo propio, como los escalones del logo: avanzar sube y volver baja, siempre en re pentatónica.
    static class Sounds
    {
        const int Rate = 44100;
        const double D2 = 73.42, D3 = 146.83, A3 = 220, D4 = 293.66, E4 = 329.63, Fs4 = 369.99, A4 = 440;

        public static bool On = true;
        static Dictionary<string, SoundPlayer> ready;

        // Cada nota: segundo en que empieza, tono, cuánto tarda en apagarse, volumen, lado (-1 a 1), golpe inicial y cuánto tarda en aparecer.
        // Graves, cortas y sin brillo: nada pasa de La4.
        static readonly Dictionary<string, double[][]> Score = new Dictionary<string, double[][]>
        {
            { "left", new[] { new[] { 0, D4, .022, .17, -.2, .10, .004 } } },
            { "right", new[] { new[] { 0, E4, .022, .16, .2, .10, .004 } } },
            { "edge", new[] { new[] { 0, D3, .030, .20, 0, .12, .004 } } },
            { "tab", new[] { new[] { 0, A3, .040, .17, 0, .10, .005 }, new[] { .012, E4, .040, .08, 0, 0, .010 } } },
            { "select", new[] { new[] { 0, A3, .035, .17, 0, .12, .004 }, new[] { .055, D4, .075, .16, 0, 0, .008 } } },
            { "back", new[] { new[] { 0, D4, .030, .14, 0, .10, .004 }, new[] { .055, A3, .065, .17, 0, 0, .008 } } },
            { "on", new[] { new[] { 0, D4, .025, .14, 0, .10, .004 }, new[] { .045, Fs4, .050, .14, 0, 0, .008 } } },
            { "off", new[] { new[] { 0, Fs4, .025, .12, 0, .10, .004 }, new[] { .045, D4, .050, .15, 0, 0, .008 } } },
            { "launch", new[] { new[] { 0, D3, .16, .20, 0, .14, .006 }, new[] { .04, A3, .18, .11, -.3, 0, .05 }, new[] { .08, D4, .19, .10, .3, 0, .06 }, new[] { .13, Fs4, .20, .07, 0, 0, .08 } } },
            { "enter", new[] { new[] { 0, D2, .24, .16, 0, .10, .02 }, new[] { 0, D3, .28, .15, 0, 0, .10 }, new[] { .08, A3, .26, .10, -.4, 0, .12 }, new[] { .17, D4, .26, .09, .4, 0, .13 }, new[] { .26, A4, .24, .05, 0, 0, .14 } } },
            { "leave", new[] { new[] { 0, D4, .10, .11, .2, .08, .010 }, new[] { .07, A3, .14, .12, -.2, 0, .02 }, new[] { .15, D3, .20, .18, 0, 0, .03 } } }
        };

        public static IEnumerable<string> Names { get { return Score.Keys; } }

        public static void Load()
        {
            Task.Run(() =>
            {
                var all = new Dictionary<string, SoundPlayer>();
                foreach (var name in Names) { var p = new SoundPlayer(new MemoryStream(Wave(name))); p.Load(); all[name] = p; }
                ready = all;
            });
        }

        // shortcut: suena uno a la vez y el nuevo corta al anterior; hará falta un mezclador si algún día hay música de fondo.
        public static void Play(string name) { if (On && ready != null) ready[name].Play(); }

        public static byte[] Wave(string name)
        {
            var notes = Score[name];
            bool airy = notes.Length > 2;
            int count = (int)(notes.Max(n => n[0] + n[6] + n[2] * 6 + .04 + (airy ? .4 : 0)) * Rate);
            var mix = new[] { new double[count], new double[count] };
            var random = new Random(7);
            foreach (var n in notes)
            {
                double soft = 0;
                for (int i = (int)(n[0] * Rate); i < count; i++)
                {
                    double t = (double)i / Rate - n[0];
                    if (t < 0) continue;
                    // El tono cae un instante al empezar, como un toque sobre madera.
                    double turn = 2 * Math.PI * n[1] * (t + (n[5] > 0 ? .002 * (1 - Math.Exp(-t / .006)) : 0));
                    double rise = Math.Min(1, t / n[6]), fall = Math.Exp(-Math.Max(0, t - n[6]) / n[2]);
                    rise *= rise * (3 - 2 * rise);
                    soft += (random.NextDouble() * 2 - 1 - soft) * .06;
                    double v = rise * (fall * (Math.Sin(turn) + .16 * fall * Math.Sin(2 * turn)) * n[3] + soft * Math.Exp(-t / .006) * n[5]);
                    mix[0][i] += v * (1 - Math.Max(0, n[4]) * .6);
                    mix[1][i] += v * (1 + Math.Min(0, n[4]) * .6);
                }
            }
            // Eco que cruza de un lado al otro: da el espacio de una sala sin alargar los sonidos cortos.
            int gap = (int)(.09 * Rate);
            if (airy) for (int i = gap; i < count; i++) { double l = mix[0][i - gap], r = mix[1][i - gap]; mix[0][i] += r * .22; mix[1][i] += l * .22; }

            // Dos filtros seguidos se llevan el brillo que quede por encima de 1 kHz.
            for (int pass = 0; pass < 2; pass++)
                foreach (var side in mix) { double low = 0; for (int i = 0; i < count; i++) side[i] = low += (side[i] - low) * .13; }

            var file = new MemoryStream();
            var w = new BinaryWriter(file);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + count * 4); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)2); w.Write(Rate); w.Write(Rate * 4); w.Write((short)4); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(count * 4);
            for (int i = 0; i < count; i++)
                foreach (var side in mix) w.Write((short)(Math.Max(-1, Math.Min(1, side[i] * Math.Min(1, (count - 1 - i) / (.02 * Rate)))) * 32767));
            return file.ToArray();
        }
    }
}