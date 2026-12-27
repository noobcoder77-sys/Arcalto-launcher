using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Arcalto
{
    static class Native
    {
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder path, ref int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint PrivateExtractIcons(string file, int index, int cx, int cy, IntPtr[] icons, int[] ids, uint count, uint flags);
        [DllImport("user32.dll")] internal static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        public static void Place(IntPtr h, System.Drawing.Rectangle r) { SetWindowPos(h, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, 0x14); }
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);
        [DllImport("powrprof.dll")] static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr group, IntPtr setting, IntPtr buffer, ref uint size);
        // Muchos portátiles no traen «Alto rendimiento».
        public static bool HasPlan(Guid plan) { uint size = 0; return PowerReadFriendlyName(IntPtr.Zero, ref plan, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size) == 0; }
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, int[] value, uint flags);
        // Sin esto la aceleración no cambiaría hasta volver a iniciar sesión. Orden de Windows: umbral 1, umbral 2, velocidad.
        public static void ApplyMouse(int[] v) { SystemParametersInfo(4, 0, new[] { v[1], v[2], v[0] }, 2); }
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        // Vale para el hilo que llama: siempre el de la ventana.
        public static void KeepAwake(bool on) { SetThreadExecutionState(on ? 0x80000003 : 0x80000000); }

        [StructLayout(LayoutKind.Sequential)] struct StickyKeys { public uint Size, Flags; }
        [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, ref StickyKeys value, uint flags);

        // Apaga solo el atajo de pulsar Mayús cinco veces. Devuelve lo que había, o null si no hay nada que apagar
        // o si la persona usa las teclas especiales.
        public static uint? MuteStickyKeys()
        {
            var s = new StickyKeys { Size = 8 };
            if (!SystemParametersInfo(0x3A, 8, ref s, 0) || (s.Flags & 1) != 0 || (s.Flags & 4) == 0) return null;
            SetStickyKeys(s.Flags & ~4u);
            return s.Flags;
        }

        public static void SetStickyKeys(uint flags)
        {
            var s = new StickyKeys { Size = 8, Flags = flags };
            SystemParametersInfo(0x3B, 8, ref s, 0);
        }

        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
        [DllImport("xinput1_4.dll")] static extern int XInputGetState(int user, out PadState state);

        [StructLayout(LayoutKind.Sequential)]
        struct PadState
        {
            public uint Packet; public ushort Buttons; public byte LT, RT; public short LX, LY, RX, RY;
        }

        // Acceso limitado: basta para leer la ruta y no molesta a los anti-cheat.
        public static string ProcessPath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
            }
            finally { CloseHandle(h); }
        }

        public static List<KeyValuePair<Process, string>> UserProcesses()
        {
            int session = Process.GetCurrentProcess().SessionId;
            var list = new List<KeyValuePair<Process, string>>();
            foreach (var p in Process.GetProcesses())
            {
                string path = p.SessionId == session ? ProcessPath(p.Id) : null;
                if (path != null) list.Add(new KeyValuePair<Process, string>(p, path));
                else p.Dispose();
            }
            return list;
        }

        public static BitmapSource Icon(string file, int size)
        {
            var icons = new IntPtr[1];
            if (file == null || PrivateExtractIcons(file, 0, size, size, icons, new int[1], 1, 0) == 0 || icons[0] == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(icons[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DestroyIcon(icons[0]); }
        }

        public static Guid ActivePlan()
        {
            IntPtr p;
            if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return Guid.Empty;
            try { return (Guid)Marshal.PtrToStructure(p, typeof(Guid)); }
            finally { LocalFree(p); }
        }

        public static bool SetPlan(Guid plan) { return PowerSetActiveScheme(IntPtr.Zero, ref plan) == 0; }

        // La isla no roba el foco ni los clics del juego.
        public static void ClickThrough(IntPtr h) { SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x20 | 0x80 | 0x08000000); }

        // Devuelve null si no hay mando. El stick izquierdo se traduce a la cruceta.
        public static int? PadButtons()
        {
            PadState s;
            try { if (XInputGetState(0, out s) != 0) return null; }
            catch (DllNotFoundException) { return null; }
            return s.Buttons | Stick(s.LX, s.LY);
        }

        // Solo cuenta el eje dominante: recorrer una fila con el stick algo torcido no debe cambiar de fila.
        internal static int Stick(int x, int y)
        {
            if (Math.Abs(y) > Math.Abs(x)) return y > 18000 ? 1 : y < -18000 ? 2 : 0;
            return x < -18000 ? 4 : x > 18000 ? 8 : 0;
        }
    }
}
