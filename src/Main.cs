using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Arcalto")]
[assembly: AssemblyProduct("Arcalto")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace Arcalto
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--check") return Check.Run(args[1]);
            if (args.Length == 3 && args[0] == "--tweak") return Tweak.RunElevated(args[1], args[2]);

            bool first;
            // Conserva el nombre antiguo: si la versión llamada Recreo sigue abierta, no escriben las dos en datos.json.
            using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset, "Recreo.Mostrar", out first))
            {
                if (!first) { wake.Set(); return 0; }
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                app.DispatcherUnhandledException += (s, e) => { Log.Write("Error: " + e.Exception); e.Handled = true; };
                var shell = new Shell();
                ThreadPool.RegisterWaitForSingleObject(wake, delegate { app.Dispatcher.BeginInvoke(new Action(shell.Show)); }, null, -1, false);
                if (!args.Contains("--tray")) shell.Show();
                app.Run();
                return 0;
            }
        }
    }

    class Shell
    {
        const string RunKey = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";
        const double CardStep = 166;

        readonly UserData data = UserData.Load();
        readonly Session session;
        readonly Window win;
        readonly Forms.NotifyIcon tray;
        readonly TrayOrb orb;
        readonly ListBox shelf;
        readonly List<RadioButton> tabs;
        readonly Random random = new Random();
        List<Game> games = new List<Game>();
        Game selected;
        int tab;
        // Botones ya apretados. Todos (-1) mientras la ventana no está activa: volver a ella con A apretada no es pulsarla.
        int padBefore = -1;
        DateTime padRepeat;
        bool scanning, switching;

        T F<T>(string name) where T : class { return (T)win.FindName(name); }

        public Shell()
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("UI.xaml"))
            win = (Window)XamlReader.Load(s);
            shelf = F<ListBox>("Shelf");
            session = new Session(data);
            session.Notify += Island.Show;
            session.Changed += delegate { orb.SessionChanged(session.Current != null); ShowFacts(); if (session.Current == null) Arrange(); };
            session.ReturnHome += Show;
            Application.Current.SessionEnding += delegate { session.Exit(false); };

            var handle = new WindowInteropHelper(win).EnsureHandle();
            // Ctrl+Alt+G trae Arcalto al frente desde cualquier sitio.
            Native.RegisterHotKey(handle, 1, 3, 0x47);
            HwndSource.FromHwnd(handle).AddHook(Hook);

            var exe = Assembly.GetExecutingAssembly().Location;
            win.Icon = Native.Icon(exe, 256);
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Abrir Arcalto", null, delegate { Show(); });
            menu.Items.Add("Salir", null, delegate { Quit(); });
            tray = new Forms.NotifyIcon { ContextMenuStrip = menu };
            orb = new TrayOrb(tray);
            tray.Visible = true;
            Application.Current.Exit += delegate { orb.Dispose(); tray.Dispose(); };
            tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) Show(); };

            tabs = F<UniformGrid>("TabList").Children.Cast<RadioButton>().ToList();
            for (int i = 0; i < tabs.Count; i++) { int n = i; tabs[i].Checked += delegate { GoTo(n); }; }

            WireWindow();
            WirePlay();
            WireTrailer();
            WireMode();
            WireTweaks();
            WireSounds();
            WireConsole();
            WireSheet();
            WireKeys();
            F<Button>("Analyze").Click += delegate { Analyze(); };
            F<Button>("GetTrailers").Click += delegate { if (downloading == null) GetTrailers(); else downloading.Cancel(); };

            var pad = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
            win.Deactivated += delegate { padBefore = -1; };
            Application.Current.Deactivated += delegate { if (popup != null) popup.IsOpen = false; };
            pad.Tick += delegate
            {
                // Si algo falla se pierde esa pulsación, no el mando.
                try { if (win.IsActive && win.IsVisible) Pad(); else padBefore = -1; } catch (Exception e) { Log.Write("Mando: " + e); }
                if (console) F<TextBlock>("Clock").Text = DateTime.Now.ToShortTimeString();
            };
            // Cuando solo queda la bandeja no hace falta consultar el mando ni refrescar el reloj.
            Action syncPad = () => pad.IsEnabled = win.IsVisible && win.WindowState != WindowState.Minimized;
            win.IsVisibleChanged += delegate { syncPad(); };
            win.StateChanged += delegate { syncPad(); };
            syncPad();

            Rescan();
            // También mientras espera junto al reloj: un juego recién instalado debe contar sus horas.
            var news = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
            news.Tick += delegate { FindNews(); };
            news.Start();
            win.Activated += delegate { FindNews(); };
            session.Start();
        }

        public void Show()
        {
            // Al abrirse siempre ocupa la pantalla; si ya estaba a la vista se respeta su tamaño.
            if (!win.IsVisible || win.WindowState == WindowState.Minimized) win.WindowState = console ? WindowState.Normal : WindowState.Maximized;
            win.Show();
            win.Activate();
            FocusShelf();
        }

        void Quit()
        {
            session.Exit();
            Application.Current.Shutdown();
        }

        IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x0312) Show();
            if (msg == 0x0024)
            {
                // Sin marco, Windows maximizaría por debajo de la barra de tareas y taparía las portadas.
                var screen = Forms.Screen.FromHandle(h);
                var scale = HwndSource.FromHwnd(h).CompositionTarget.TransformToDevice;
                var values = new[]
                {
                    screen.WorkingArea.Width, screen.WorkingArea.Height,
                    screen.WorkingArea.X - screen.Bounds.X, screen.WorkingArea.Y - screen.Bounds.Y,
                    (int)(win.MinWidth * scale.M11), (int)(win.MinHeight * scale.M22)
                };
                System.Runtime.InteropServices.Marshal.Copy(values, 0, l + 8, values.Length);
                handled = true;
            }
            return IntPtr.Zero;
        }

        // ---------- Ventana ----------

        void WireWindow()
        {
            win.Closing += (s, e) => { e.Cancel = true; win.Hide(); };
            F<Button>("Close").Click += delegate { win.Hide(); };
            F<Button>("Min").Click += delegate { win.WindowState = WindowState.Minimized; };
            F<Button>("Max").Click += delegate { win.WindowState = win.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; };
            win.StateChanged += delegate
            {
                bool full = win.WindowState == WindowState.Maximized;
                F<Button>("Max").Content = full ? "\uE923" : "\uE922";
                F<Button>("Max").ToolTip = full ? "Restaurar" : "Maximizar";
                System.Windows.Automation.AutomationProperties.SetName(F<Button>("Max"), full ? "Restaurar" : "Maximizar");
            };
            // La zona de los controles también sirve para mover la ventana, como el resto de la barra.
            F<Grid>("WindowZone").MouseLeftButtonDown += (s, e) =>
            {
                if (console) return;
                if (e.ClickCount == 2) win.WindowState = win.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                else if (win.WindowState == WindowState.Normal) win.DragMove();
            };
            win.SizeChanged += delegate { Fit(); };
            win.PreviewKeyDown += (s, e) =>
            {
                if (SheetOpen && e.Key == Key.Escape) { CloseSheet(); e.Handled = true; }
                else if (SheetOpen && e.Key != Key.F11) return;
                else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { tabs[0].IsChecked = true; F<TextBox>("Search").Focus(); e.Handled = true; }
                else if (e.Key == Key.F5) Rescan();
                else if (e.Key == Key.F11) SetConsole(!console);
                else if (e.Key == Key.Escape)
                {
                    bool home = tab == 0 && F<TextBox>("Search").Text == "";
                    if (home && library) { SetLibrary(false); Sounds.Play("back"); return; }
                    if (home && console) { SetConsole(false); return; }
                    F<TextBox>("Search").Text = ""; tabs[0].IsChecked = true; FocusShelf();
                    if (!home) Sounds.Play("back");
                }
            };
        }

        void Fit()
        {
            var root = F<Grid>("Root");
            double radius = console || win.WindowState == WindowState.Maximized ? 0 : 14;
            root.Clip = new RectangleGeometry(new Rect(0, 0, root.ActualWidth, root.ActualHeight), radius, radius);
            F<Grid>("HeroArea").Height = Math.Max(440, win.ActualHeight * 0.68);
            // La consola se mira desde el sofá: todo crece con la pantalla.
            double zoom = console ? Math.Max(1, win.ActualHeight / 900) : 1;
            foreach (var name in new[] { "PagePlay", "PageLibrary", "PageMode", "PageSpace", "Bar", "WindowZone", "SheetCard" }) F<FrameworkElement>(name).LayoutTransform = new ScaleTransform(zoom, zoom);
            // En ventanas estrechas el buscador cede sitio para que los botones no pisen las pestañas.
            F<UserControl>("SearchBox").Width = Math.Max(90, Math.Min(190, (win.ActualWidth / zoom - 372) / 2 - 246));
            win.Dispatcher.BeginInvoke(new Action(() => { PlaceGlass(); CenterSelection(); }), DispatcherPriority.Loaded);
        }

        // ---------- Modo consola ----------

        bool console, wasMaximized, padSeen;
        Rect before;

        void WireConsole()
        {
            var button = F<Button>("Console");
            button.Click += delegate { SetConsole(!console); };
            button.MouseEnter += delegate { Morph(); };
            button.MouseLeave += delegate { Morph(); };
            win.PreviewMouseMove += delegate { Mouse.OverrideCursor = null; };
            win.Deactivated += delegate { Mouse.OverrideCursor = null; };
        }

        void SetConsole(bool on)
        {
            if (on == console) return;
            console = on;
            if (on)
            {
                before = win.RestoreBounds;
                wasMaximized = win.WindowState == WindowState.Maximized;
                // Windows recorta las ventanas maximizadas para dejar ver la barra de tareas; una normal del tamaño de la pantalla la tapa.
                var h = new WindowInteropHelper(win).Handle;
                var bounds = Forms.Screen.FromHandle(h).Bounds;
                var scale = HwndSource.FromHwnd(h).CompositionTarget.TransformFromDevice;
                win.ResizeMode = ResizeMode.NoResize;
                SetBounds(new Rect(bounds.X * scale.M11, bounds.Y * scale.M22, bounds.Width * scale.M11, bounds.Height * scale.M22));
                win.WindowState = WindowState.Normal;
                Native.Place(h, bounds);
            }
            else
            {
                win.ResizeMode = ResizeMode.CanResize;
                if (wasMaximized) win.WindowState = WindowState.Maximized;
                SetBounds(before);
            }
            // Sin esto, arrastrar la barra movería la pantalla completa.
            System.Windows.Shell.WindowChrome.GetWindowChrome(win).CaptionHeight = on ? 0 : 68;
            foreach (var name in new[] { "Clock", "Hints" }) F<FrameworkElement>(name).Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            F<Button>("Max").Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            var button = F<Button>("Console");
            button.ToolTip = on ? "Volver a la ventana (F11)" : "Modo consola (F11)";
            System.Windows.Automation.AutomationProperties.SetName(button, on ? "Volver a la ventana" : "Modo consola");
            Fit();
            Morph();
            ShowHints();
            Wake();
            foreach (var name in new[] { "PagePlay", "Bar" }) F<Grid>(name).BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Time(on ? 650 : 300)));
            Sounds.Play(on ? "enter" : "leave");
            if (tab == 0) FocusShelf();
        }

        void SetBounds(Rect r) { win.Left = r.X; win.Top = r.Y; win.Width = r.Width; win.Height = r.Height; }

        // El icono enseña dónde estás y, con el ratón encima, a dónde te lleva.
        void Morph()
        {
            bool device = F<Button>("Console").IsMouseOver != console;
            Action<DependencyObject, DependencyProperty, double, double> go = (what, property, window, handheld) =>
                ((IAnimatable)what).BeginAnimation(property, new DoubleAnimation(device ? handheld : window, Time(340)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut } });
            var body = F<System.Windows.Shapes.Rectangle>("IconBody"); var screen = F<System.Windows.Shapes.Rectangle>("IconScreen");
            go(body, FrameworkElement.WidthProperty, 19, 31);
            go(body, System.Windows.Shapes.Rectangle.RadiusXProperty, 3, 6);
            go(body, System.Windows.Shapes.Rectangle.RadiusYProperty, 3, 6);
            go(screen, FrameworkElement.WidthProperty, 19, 13);
            go(screen, FrameworkElement.HeightProperty, 1.6, 9);
            go(screen.RenderTransform, TranslateTransform.YProperty, -3.2, 0);
            foreach (var dot in new[] { "IconStick", "IconButtonA", "IconButtonB" })
                foreach (var size in new[] { FrameworkElement.WidthProperty, FrameworkElement.HeightProperty }) go(F<System.Windows.Shapes.Ellipse>(dot), size, 0, dot == "IconStick" ? 4 : 2.6);
        }

        void ShowHints()
        {
            var panel = F<StackPanel>("Hints");
            panel.Children.Clear();
            var list = padSeen ? new[] { "A", "Jugar", "Y", "Favorito", "X", "Biblioteca", "Start", "Opciones", "\u2191", "Botones", "LB  RB", "Secciones", "Vista", "Salir" }
                : new[] { "\u2190  \u2192", "Elegir", "Entrar", "Jugar", "F11", "Salir de consola" };
            for (int i = 0; i < list.Length; i += 2)
            {
                panel.Children.Add(new Border
                {
                    Background = (Brush)win.FindResource("Glass"), CornerRadius = new CornerRadius(13), Height = 26, MinWidth = 26, Padding = new Thickness(9, 0, 9, 0), Margin = new Thickness(22, 0, 8, 0),
                    Child = new TextBlock { Text = list[i], FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                });
                panel.Children.Add(new TextBlock { Text = list[i + 1], FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            }
        }

        // ---------- Sonidos ----------

        bool arranging;

        void WireSounds()
        {
            var box = F<CheckBox>("SetSounds");
            box.IsChecked = Sounds.On = data.Sounds;
            box.Click += delegate { data.Sounds = Sounds.On = box.IsChecked == true; data.Save(); };
            Sounds.Load();
            shelf.SelectionChanged += (s, e) =>
            {
                if (!arranging && e.AddedItems.Count > 0) Sounds.Play(e.RemovedItems.Count > 0 && shelf.Items.IndexOf(e.RemovedItems[0]) > shelf.SelectedIndex ? "left" : "right");
            };
            shelf.PreviewKeyDown += (s, e) =>
            {
                if (!e.IsRepeat && (e.Key == Key.Left && shelf.SelectedIndex == 0 || e.Key == Key.Right && shelf.SelectedIndex == shelf.Items.Count - 1)) Sounds.Play("edge");
            };
            win.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, e) =>
            {
                if (tab != 0 && InputManager.Current.MostRecentInputDevice is KeyboardDevice) Sounds.Play("right");
            }));
            // Con el mando fuera de los juegos, el anillo de la portada se atenúa: solo destaca lo enfocado.
            win.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, e) =>
            {
                var to = e.NewFocus as FrameworkElement;
                shelf.Tag = byPad && to != null && Actions.Concat(ToolRow).Contains(to.Name) ? "fuera" : null;
            }));
            // Llega después del propio botón; los que ya suenan por su cuenta se saltan.
            win.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var button = e.OriginalSource as ButtonBase;
                if (button == null || button.Name == "Play" || button.Name == "Console" || button.Name == "Shuffle" || tabs.Contains(button)) return;
                var toggle = button as ToggleButton;
                Sounds.Play(new[] { "Close", "Min", "SheetClose", "SheetDone", "GateLeave" }.Contains(button.Name) ? "back"
                    : button.Name == "Fav" ? (shelf.SelectedItem == null ? "edge" : selected.Favorite ? "on" : "off")
                    : toggle != null && !(toggle is RadioButton) ? (toggle.IsChecked == true ? "on" : "off") : "select");
            }));
        }

        // La barra refleja, desenfocado, el trozo de arte que tiene detrás.
        void PlaceGlass()
        {
            var glass = F<System.Windows.Shapes.Rectangle>("TabsGlass");
            var area = F<Grid>("HeroArea");
            if (glass.ActualWidth == 0 || area.ActualWidth == 0) return;
            glass.Fill = tab == 0 && !library ? new VisualBrush(area)
            {
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = glass.TransformToVisual(F<Grid>("Root")).TransformBounds(new Rect(glass.RenderSize))
            } : null;
        }

        void GoTo(int n)
        {
            tab = n;
            if (SheetOpen) CloseSheet();
            Slide(F<Border>("TabThumb"), n * 121.33);
            F<ScrollViewer>("PageMode").Visibility = n == 1 ? Visibility.Visible : Visibility.Collapsed;
            F<ScrollViewer>("PageSpace").Visibility = n == 2 ? Visibility.Visible : Visibility.Collapsed;
            F<StackPanel>("Tools").Visibility = n == 0 ? Visibility.Visible : Visibility.Hidden;
            ShowGames();
            if (n == 1) ShowMode();
            if (n == 2) ShowSpace();
            Sounds.Play("tab");
        }

        bool library;
        double VeilRest { get { return tab == 0 ? 0.45 : 0.75; } }

        // La pestaña Jugar tiene dos vistas: el carrusel y la biblioteca.
        void ShowGames()
        {
            bool stage = tab == 0 && !library;
            // Donde hay que leer, el fondo se oscurece: así el texto se distingue con cualquier portada.
            F<Border>("Veil").BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(VeilRest, Time(220)));
            F<Grid>("PagePlay").Visibility = stage ? Visibility.Visible : Visibility.Collapsed;
            F<Grid>("PageLibrary").Visibility = tab == 0 && library ? Visibility.Visible : Visibility.Collapsed;
            F<Grid>("HeroArea").Visibility = stage ? Visibility.Visible : Visibility.Hidden;
            PlaceGlass();
            if (stage) QueueTrailer(); else StopTrailer();
        }

        void SetLibrary(bool on)
        {
            library = on;
            var button = F<Button>("Library");
            if (on) { button.Background = Brushes.White; button.Foreground = Paint("#101114"); }
            else { button.ClearValue(Control.BackgroundProperty); button.ClearValue(Control.ForegroundProperty); }
            button.ToolTip = on ? "Volver al carrusel" : "Ver como biblioteca";
            System.Windows.Automation.AutomationProperties.SetName(button, (string)button.ToolTip);
            ShowGames();
            F<Grid>(on ? "PageLibrary" : "PagePlay").BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Time(220)));
            FocusShelf();
            CenterSelection();
        }

        static Duration Time(int ms) { return TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? ms : 0); }

        static void Slide(Border thumb, double x)
        {
            thumb.RenderTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(x, Time(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        // ---------- Jugar ----------

        void WirePlay()
        {
            shelf.SelectionChanged += delegate { if (shelf.SelectedItem != null) Select((Game)shelf.SelectedItem); };
            shelf.KeyDown += (s, e) => { if (e.Key == Key.Enter) Launch(); };
            shelf.MouseRightButtonUp += (s, e) => { if (GameAt(e.OriginalSource) != null) Menu(PlacementMode.MousePoint, null); };
            shelf.ApplyTemplate();
            var scroll = (ScrollViewer)shelf.Template.FindName("Scroll", shelf);
            scroll.PreviewMouseWheel += (s, e) => { ScrollTo(target - e.Delta * 1.4); e.Handled = true; };
            ((FrameworkElement)shelf.Template.FindName("Items", shelf)).RequestBringIntoView += (s, e) => e.Handled = true;

            var wall = F<ListBox>("Wall");
            F<Button>("Library").Click += delegate { SetLibrary(!library); };
            wall.MouseLeftButtonUp += (s, e) => { if (GameAt(e.OriginalSource) != null) { SetLibrary(false); Sounds.Play("select"); } };
            wall.KeyDown += (s, e) => { if (e.Key == Key.Enter) { SetLibrary(false); Sounds.Play("select"); e.Handled = true; } };
            wall.MouseRightButtonUp += (s, e) => { if (GameAt(e.OriginalSource) != null) Menu(PlacementMode.MousePoint, null); };

            // El segundo clic de un doble clic en la biblioteca caería aquí y abriría el juego.
            F<Button>("Play").PreviewMouseLeftButtonDown += (s, e) => { if (e.ClickCount > 1) e.Handled = true; };
            F<Button>("Play").Click += delegate { Launch(); };
            F<Button>("Fav").Click += delegate { ToggleFavorite(); };
            F<Button>("More").Click += delegate { Menu(PlacementMode.Top, F<Button>("More")); };
            F<Button>("Account").Click += delegate { AccountMenu(); };
            F<Button>("Add").Click += delegate { AddGame(); };
            F<Button>("Shuffle").Click += delegate
            {
                var options = shelf.Items.Cast<Game>().Where(g => g != selected).ToList();
                if (options.Count > 0) { shelf.SelectedItem = options[random.Next(options.Count)]; if (library) SetLibrary(false); else FocusShelf(); }
                // Con el mando el foco se queda aquí: otra A sortea de nuevo en vez de abrir un juego que nadie eligió.
                if (byPad) F<Button>("Shuffle").Focus();
            };
            var search = F<TextBox>("Search");
            search.TextChanged += delegate
            {
                F<TextBlock>("SearchHint").Visibility = search.Text == "" ? Visibility.Visible : Visibility.Hidden;
                Arrange();
            };
            search.PreviewKeyDown += (s, e) => { if (e.Key == Key.Enter || e.Key == Key.Down) { FocusShelf(); e.Handled = true; } };
        }

        static Game GameAt(object source)
        {
            var el = source as FrameworkElement;
            return el == null ? null : el.DataContext as Game;
        }

        bool looking;

        // Busca juegos instalados o quitados y solo rehace la lista si algo cambió.
        async void FindNews()
        {
            if (scanning || looking || session.Current != null) return;
            looking = true;
            try
            {
                bool whole = true;
                var found = await Task.Run(() => Finder.Detect(data, out whole));
                if (scanning || session.Current != null) return;
                // Si una tienda no se pudo leer, sus juegos no han desaparecido.
                if (!whole) found.AddRange(games.Where(g => found.All(f => f.Id != g.Id)).ToList());
                if (!Finder.Same(found, games)) Rescan(found);
            }
            catch (Exception e) { Log.Write("Buscar juegos nuevos: " + e); }
            finally { looking = false; }
        }

        async void Rescan(List<Game> detected = null)
        {
            if (scanning) return;
            scanning = true;
            if (games.Count == 0) F<TextBlock>("Empty").Text = "Buscando tus juegos…";
            try
            {
                var old = games;
                games = await Task.Run(() => detected == null ? Finder.Scan(data) : Finder.Dress(detected, data));
                // Medir carpetas es lento: lo que ya se midió se conserva hasta un F5 o el próximo arranque.
                if (detected != null) foreach (var g in games.Where(g => g.Size == 0)) g.Size = old.Where(o => o.Id == g.Id).Select(o => o.Size).FirstOrDefault();
                session.Games = games;
                Arrange();
                var found = games;
                await Task.Run(() => { foreach (var g in found.Where(g => g.Size == 0)) g.Size = Finder.DirSize(g.Dir); });
                if (found == games) { ShowFacts(); if (tab == 2) ShowSpace(); }
            }
            finally { scanning = false; }
        }

        void Arrange()
        {
            var query = F<TextBox>("Search").Text.Trim();
            var compare = System.Globalization.CultureInfo.CurrentCulture.CompareInfo;
            var visible = games.Where(g => !g.Hidden && compare.IndexOf(g.Name, query,
                    System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace) >= 0)
                .OrderByDescending(g => g.Favorite).ThenByDescending(g => g.LastPlayed).ThenBy(g => g.Name).ToList();
            var keep = selected == null ? null : selected.Id;
            // Al rehacer la lista se pierde el foco, y con él las flechas.
            bool focused = shelf.IsKeyboardFocusWithin || F<ListBox>("Wall").IsKeyboardFocusWithin;
            arranging = true;
            shelf.ItemsSource = visible;
            F<TextBlock>("Empty").Text = visible.Count > 0 ? ""
                : games.Count == 0 ? "No encontré juegos instalados. Pulsa + para añadir uno desde su .exe."
                : "Ningún juego coincide con “" + query + "”.";
            F<TextBlock>("LibraryCount").Text = visible.Count == 0 ? F<TextBlock>("Empty").Text : visible.Count == 1 ? "1 juego" : visible.Count + " juegos";
            shelf.SelectedItem = visible.FirstOrDefault(g => g.Id == keep) ?? visible.FirstOrDefault();
            arranging = false;
            if (focused) FocusShelf();
            // El juego elegido puede cambiar de puesto sin que cambie la selección.
            CenterSelection();
        }

        async void Select(Game g)
        {
            bool same = selected != null && selected.Id == g.Id;
            selected = g;
            if (!same) StopTrailer();
            CenterSelection();
            ShowFacts();
            if (g.Ambient == null) g.Ambient = Art.Blur(g.Cover ?? g.Icon, g.Tint);
            var art = await Task.Run(() => new[] { Art.Load(g.HeroPath, 1920), Art.Load(g.LogoPath, 640) });
            if (selected != g) return;
            var logo = F<Image>("Logo");
            logo.Source = art[1];
            logo.Visibility = art[1] != null ? Visibility.Visible : Visibility.Collapsed;
            F<TextBlock>("Title").Visibility = art[1] == null ? Visibility.Visible : Visibility.Collapsed;
            if (same) return;
            CrossFade("Ambient", g.Ambient);
            CrossFade("Hero", art[0]);
            QueueTrailer();
        }

        // ---------- Tráiler ----------

        readonly DispatcherTimer trailerDelay = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };

        void WireTrailer()
        {
            var video = F<MediaElement>("Trailer"); var sound = F<Button>("Sound");
            trailerDelay.Tick += delegate
            {
                trailerDelay.Stop();
                // Al volver a la ventana se intenta de nuevo; con un juego abierto nunca.
                if (selected == null || selected.TrailerPath == null || tab != 0 || library || !win.IsActive || session.Current != null) return;
                video.Source = new Uri(selected.TrailerPath);
                video.Play();
            };
            quiet.Tick += delegate { quiet.Stop(); if (video.Source != null && win.IsActive) Dim(0.07); };
            // WPF también avisa de «movimiento» cuando cambia lo que hay debajo del ratón quieto.
            var last = new Point();
            win.PreviewMouseMove += (s, e) => { var at = e.GetPosition(win); if (at != last) { last = at; Touch(); } };
            win.PreviewMouseDown += delegate { Touch(); };
            win.PreviewMouseWheel += delegate { Touch(); };
            win.PreviewKeyDown += delegate { Touch(); };
            video.MediaOpened += delegate
            {
                Wake();
                video.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, Time(700)));
                sound.Visibility = Visibility.Visible;
            };
            video.MediaEnded += delegate { StopTrailer(); };
            video.MediaFailed += (s, e) => { Log.Write("Tráiler " + video.Source + ": " + e.ErrorException.Message); StopTrailer(); };
            sound.Click += delegate
            {
                video.IsMuted = !video.IsMuted;
                sound.Content = video.IsMuted ? "\uE74F" : "\uE767";
                sound.ToolTip = video.IsMuted ? "Activar sonido" : "Silenciar";
                System.Windows.Automation.AutomationProperties.SetName(sound, (string)sound.ToolTip);
            };
            win.Deactivated += delegate { Wake(); if (video.Source != null) video.Pause(); };
            win.Activated += delegate { Wake(); if (video.Source != null) video.Play(); else QueueTrailer(); };
            win.IsVisibleChanged += delegate { if (!win.IsVisible) StopTrailer(); };
        }

        readonly DispatcherTimer quiet = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        bool dimmed;

        // Tras 5 s sin tocar nada la interfaz se aparta; cualquier gesto la trae de vuelta.
        void Wake()
        {
            quiet.Stop();
            if (dimmed) Dim(1);
            if (F<MediaElement>("Trailer").Source != null) quiet.Start();
        }

        // Ratón o teclado: se deja de usar el mando.
        void Touch() { UsePad(false); Wake(); }

        void Dim(double to)
        {
            dimmed = to < 1;
            var time = Time(dimmed ? 900 : 200);
            // El anillo del foco se dibuja en una capa aparte, por encima de todo.
            foreach (var part in new UIElement[] { F<Grid>("PagePlay"), F<Grid>("Bar"), F<Grid>("Shade"), System.Windows.Documents.AdornerLayer.GetAdornerLayer(F<Grid>("Root")) })
                part.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, time));
            // El color de la portada también cede el sitio al tráiler.
            F<Border>("Veil").BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(dimmed ? 0.88 : VeilRest, time));
        }

        void QueueTrailer() { trailerDelay.Stop(); trailerDelay.Start(); }

        // Vuelve a la foto y suelta el archivo.
        void StopTrailer()
        {
            trailerDelay.Stop();
            quiet.Stop();
            if (dimmed) Dim(1);
            // Al acabar el tráiler su botón desaparece: el foco pasa a uno cercano que no abre el juego.
            if (F<Button>("Sound").IsKeyboardFocused && !F<Button>("More").Focus()) FocusShelf();
            F<Button>("Sound").Visibility = Visibility.Collapsed;
            var video = F<MediaElement>("Trailer");
            if (video.Source == null) return;
            video.Pause();
            var fade = new DoubleAnimation(0, Time(250));
            fade.Completed += delegate { video.Close(); video.Source = null; };
            video.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        void CrossFade(string name, ImageSource next)
        {
            var front = F<Image>(name);
            F<Image>(name + "Back").Source = front.Source;
            front.Source = next;
            front.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Time(380)));
            if (next == null) F<Image>(name + "Back").Source = null;
        }

        void ShowFacts()
        {
            if (selected == null) return;
            bool playing = session.Current != null && session.Current.Id == selected.Id;
            F<TextBlock>("Title").Text = selected.Name;
            var facts = F<StackPanel>("Facts");
            facts.Children.Clear();
            AddFact(facts, "\uE7FC", selected.Source);
            if (selected.Minutes > 0) AddFact(facts, "\uE823", Text.Duration(selected.Minutes) + " jugadas");
            AddFact(facts, "\uE787", Text.When(selected.LastPlayed, DateTime.Now));
            if (selected.Size > 0) AddFact(facts, "\uEDA2", Text.Size(selected.Size) + " en " + selected.Dir.Substring(0, 2));
            if (selected.Pending) AddFact(facts, "\uE896", "Actualización pendiente");
            F<TextBlock>("PlayText").Text = playing ? "En juego, " + Text.Duration((int)session.Elapsed.TotalMinutes) : "Jugar";
            F<Button>("Play").IsEnabled = !playing && !switching;
            ShowAccount();
            F<Button>("Fav").Content = selected.Favorite ? "\uEB52" : "\uEB51";
        }

        void AddFact(Panel panel, string glyph, string text)
        {
            panel.Children.Add(new TextBlock { Text = glyph, FontFamily = (FontFamily)win.FindResource("Glyphs"), FontSize = 15, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            panel.Children.Add(new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) });
        }

        double target;
        static readonly DependencyProperty OffsetProperty = DependencyProperty.RegisterAttached("Offset", typeof(double), typeof(Shell),
            new PropertyMetadata(0.0, (d, e) => ((ScrollViewer)d).ScrollToHorizontalOffset((double)e.NewValue)));

        void ScrollTo(double x)
        {
            var scroll = (ScrollViewer)shelf.Template.FindName("Scroll", shelf);
            double max = Math.Max(0, shelf.Items.Count * CardStep + 94 - shelf.ActualWidth);
            target = Math.Max(0, Math.Min(max, x));
            scroll.BeginAnimation(OffsetProperty, new DoubleAnimation(target, Time(300)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }

        void CenterSelection() { ScrollTo(shelf.SelectedIndex * CardStep + 56 + 74 - shelf.ActualWidth / 2); }

        void FocusShelf()
        {
            if (SheetOpen) return;
            var list = library ? F<ListBox>("Wall") : shelf;
            list.UpdateLayout();
            var item = list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as ListBoxItem;
            if (item != null) item.Focus(); else list.Focus();
        }

        void Launch()
        {
            if (switching) return;
            // Una búsqueda sin resultados deja el último juego en pantalla, pero no hay ninguno elegido.
            if (shelf.SelectedItem == null) { Sounds.Play("edge"); return; }
            bool open = session.Launch(selected);
            Sounds.Play(open ? "launch" : "edge");
            if (open) { orb.Launch(); win.Hide(); }
        }

        void ToggleFavorite()
        {
            if (shelf.SelectedItem == null) return;
            selected.Favorite = !selected.Favorite;
            if (!data.Favorites.Remove(selected.Id)) data.Favorites.Add(selected.Id);
            data.Save();
            Arrange();
            ShowFacts();
        }

        void Menu(PlacementMode where, UIElement anchor)
        {
            if (selected == null) return;
            var g = selected;
            var menu = NewMenu(where, anchor);
            Item(menu, "Abrir carpeta", "\uE838", delegate { Process.Start("explorer.exe", "/select,\"" + (File.Exists(g.IconPath) ? g.IconPath : g.Dir) + "\""); });
            Item(menu, "Cambiar portada…", "\uE8B9", delegate
            {
                var pick = new OpenFileDialog { Filter = "Imágenes|*.jpg;*.jpeg;*.png;*.bmp", Title = "Portada de " + g.Name };
                if (pick.ShowDialog(win) != true) return;
                data.Covers[g.Id] = pick.FileName;
                data.Save();
                Rescan();
            });
            if (data.Covers.ContainsKey(g.Id)) Item(menu, "Volver a la portada original", "\uE7A7", delegate { data.Covers.Remove(g.Id); data.Save(); Rescan(); });
            if (g.Manual) Item(menu, "Quitar de Arcalto", "\uE738", delegate { data.Manual.Remove(g.Name); data.Save(); Rescan(); });
            else Item(menu, "Ocultar", "\uED1A", delegate { SetHidden(g, true); });
            menu.IsOpen = true;
        }

        ContextMenu popup;

        // Los estilos viven en la ventana; el menú flota fuera de ella.
        ContextMenu NewMenu(PlacementMode where, UIElement anchor)
        {
            var menu = new ContextMenu { Placement = where, PlacementTarget = anchor, Style = (Style)win.FindResource(typeof(ContextMenu)), FontFamily = win.FontFamily };
            menu.Resources.Add(typeof(MenuItem), win.FindResource(typeof(MenuItem)));
            return popup = menu;
        }

        static void Item(ContextMenu menu, string text, string glyph, RoutedEventHandler click)
        {
            var item = new MenuItem { Header = text, Tag = glyph };
            item.Click += delegate { Sounds.Play("select"); };
            item.Click += click;
            menu.Items.Add(item);
        }

        // ---------- Cuentas ----------

        void ShowAccount()
        {
            var button = F<Button>("Account");
            bool known = selected.Source == "Steam" || selected.Source == "Riot Games" || selected.Source == "Xbox";
            button.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
            button.IsEnabled = !switching;
            if (!known) return;
            string name = null;
            try
            {
                var now = selected.Source == "Steam" ? SteamAccounts.List().FirstOrDefault(a => a.Current)
                    : selected.Source == "Riot Games" ? RiotAccounts.Current(RiotAccounts.Live) : null;
                if (now != null) name = now.Name;
            }
            catch (IOException) { }
            F<TextBlock>("AccountName").Text = switching ? "Cambiando…" : name ?? "Cuenta";
            System.Windows.Automation.AutomationProperties.SetName(button, "Cambiar de cuenta" + (name == null ? "" : ". Ahora: " + name));
        }

        const string CurrentMark = "\uE73E";

        void AccountMenu()
        {
            if (selected == null) return;
            var g = selected;
            var menu = NewMenu(PlacementMode.Top, F<Button>("Account"));
            if (g.Source == "Xbox")
            {
                Item(menu, "Abrir Xbox para cambiar de cuenta", "\uE8A7", delegate
                {
                    SwitchAccount(g, () => { using (Process.Start(@"shell:AppsFolder\Microsoft.GamingApp_8wekyb3d8bbwe!Microsoft.Xbox.App")) { } },
                        "Cambia la cuenta en Xbox", "Pulsa tu foto, cierra sesión y entra con la otra");
                });
                menu.IsOpen = true;
                return;
            }
            bool steam = g.Source == "Steam";
            Action<string> change = id => { if (steam) SteamAccounts.Switch(id); else RiotAccounts.Switch(id, g.File); };
            List<Account> list;
            try { list = steam ? SteamAccounts.List() : RiotAccounts.List(RiotAccounts.Live, RiotAccounts.Vault); }
            catch (IOException e) { Log.Write("Cuentas: " + e.Message); list = new List<Account>(); }
            foreach (var account in list)
            {
                var a = account;
                Item(menu, a.Name, a.Current ? CurrentMark : "", delegate
                {
                    if (!a.Current) SwitchAccount(g, () => change(a.Id), "Cuenta: " + a.Name, steam ? "Steam se está abriendo con ella" : "Ya puedes pulsar Jugar");
                });
            }
            Item(menu, "Usar otra cuenta…", "\uE710", delegate
            {
                SwitchAccount(g, () => change(""), "Inicia sesión en " + g.Source, steam ? "Marca «Recordarme» para que aparezca aquí" : "Marca «Mantener sesión iniciada» para que aparezca aquí");
            });
            menu.IsOpen = true;
        }

        async void SwitchAccount(Game g, Action work, string title, string detail)
        {
            if (switching) return;
            if (session.Current != null) { Island.Show("Estás jugando", "Cierra " + session.Current.Name + " para cambiar de cuenta", session.Current); return; }
            switching = true;
            ShowFacts();
            try { await Task.Run(work); Island.Show(title, detail, g); }
            catch (Exception e)
            {
                Log.Write("Cambiar de cuenta: " + e);
                Island.Show("No se cambió la cuenta", e is InvalidOperationException ? e.Message : "Abre " + g.Source + " y cámbiala desde ahí", g);
            }
            switching = false;
            ShowFacts();
            // Al desactivarse, el botón perdió el foco.
            if (!byPad || Keyboard.FocusedElement != null && Keyboard.FocusedElement != win) return;
            if (win.IsActive) F<Button>("Account").Focus(); else FocusManager.SetFocusedElement(win, F<Button>("Account"));
        }

        void SetHidden(Game g, bool hidden)
        {
            g.Hidden = hidden;
            data.Hidden.Remove(g.Id);
            if (hidden) data.Hidden.Add(g.Id);
            data.Save();
            Arrange();
        }

        void AddGame()
        {
            var pick = new OpenFileDialog { Filter = "Juego (*.exe)|*.exe", Title = "Elige el .exe del juego" };
            if (pick.ShowDialog(win) != true) return;
            var name = Finder.FromExe(null, pick.FileName).Name;
            if (data.Manual.ContainsKey(name)) name = Path.GetFileNameWithoutExtension(pick.FileName);
            data.Manual[name] = pick.FileName;
            data.Save();
            Rescan();
        }

        // ---------- Modo juego ----------

        void WireMode()
        {
            var mode = F<CheckBox>("SetMode"); var power = F<CheckBox>("SetPower"); var startup = F<CheckBox>("SetStartup");
            mode.IsChecked = data.GameMode;
            power.IsChecked = data.HighPerformance;
            startup.IsChecked = Registry.GetValue(RunKey, "Arcalto", null) != null;
            mode.Click += delegate { data.GameMode = mode.IsChecked == true; data.Save(); ShowMode(); };
            power.Click += delegate { data.HighPerformance = power.IsChecked == true; data.Save(); };
            var boost = F<CheckBox>("SetBoost"); var close = F<CheckBox>("SetClose");
            boost.IsChecked = data.SimpleBoost;
            close.IsChecked = data.CloseOthers;
            boost.Click += delegate { data.SimpleBoost = boost.IsChecked == true; data.Save(); };
            close.Click += delegate { data.CloseOthers = close.IsChecked == true; data.Save(); ShowMode(); };
            startup.Click += delegate
            {
                using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
                    if (startup.IsChecked == true) run.SetValue("Arcalto", "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray");
                    else run.DeleteValue("Arcalto", false);
            };
            var remind = F<UniformGrid>("Remind").Children.Cast<RadioButton>().ToList();
            for (int i = 0; i < remind.Count; i++)
            {
                int n = i;
                remind[i].Checked += delegate { data.ReminderHours = n; Slide(F<Border>("RemindThumb"), n * 66); data.Save(); };
            }
            remind[Math.Max(0, Math.Min(3, data.ReminderHours))].IsChecked = true;
            F<ItemsControl>("Apps").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((s, e) =>
            {
                var box = e.OriginalSource as CheckBox;
                if (box == null) return;
                var key = (string)box.Tag;
                data.CloseApps.Remove(key);
                if (box.IsChecked == true) data.CloseApps.Add(key);
                data.Save();
            }));
        }

        void WireTweaks()
        {
            F<Button>("Advanced").Click += delegate { OpenAdvanced(); };
            F<Button>("GateLeave").Click += delegate { CloseSheet(); };
            F<Button>("GateEnter").Click += delegate { warned = true; OpenAdvanced(); };
            F<RadioButton>("TabTweaks").Checked += delegate { ShowTab(); };
            F<RadioButton>("TabChanges").Checked += delegate { ShowTab(); };
            F<Button>("RestorePoint").Click += delegate
            {
                RunTweak(Tweak.RestorePoint, "Punto de restauración creado.", null,
                    "No se creó el punto. Activa «Protección del sistema» en Windows; si ya hiciste uno hoy, ese te sirve.", "Creando el punto. Puede tardar un minuto…");
            };
        }

        bool warned;

        void OpenAdvanced()
        {
            OpenSheet(warned ? "AdvancedBody" : "AdvancedGate", "Configuración avanzada", warned ? "No tocar si no sabes lo que haces. Estos cambios se quedan puestos hasta que los reviertas." : "");
            if (!warned) { F<Button>("GateLeave").Focus(); return; }
            F<TextBlock>("SheetStatus").Text = "";
            ShowTweaks();
            F<RadioButton>("TabTweaks").IsChecked = true;
            ShowTab();
        }

        void ShowTab()
        {
            bool changes = F<RadioButton>("TabChanges").IsChecked == true;
            Slide(F<Border>("AdvancedThumb"), changes ? 329 : 0);
            F<StackPanel>("AdvancedBody").Visibility = changes ? Visibility.Collapsed : Visibility.Visible;
            F<StackPanel>("Changes").Visibility = changes ? Visibility.Visible : Visibility.Collapsed;
            F<ScrollViewer>("SheetScroll").ScrollToTop();
        }

        static readonly string[] Risks = { "Riesgo bajo", "Riesgo medio", "Riesgo alto" }, RiskColors = { "#30D158", "#FFD60A", "#FF6961" };

        void ShowTweaks()
        {
            var list = F<StackPanel>("Tweaks");
            list.Children.Clear();
            foreach (var group in Tweak.All.Where(t => !t.Repair).GroupBy(t => t.Group))
            {
                list.Children.Add(new TextBlock { Text = group.Key, Style = (Style)win.FindResource("GroupTitle") });
                if (group.Key == Tweak.Free) list.Children.Add(new TextBlock { Text = "Quitan trabajo de fondo y memoria ocupada. No garantizan más FPS.", Style = (Style)win.FindResource("Note"), Margin = new Thickness(18, -4, 18, 12) });
                list.Children.Add(Box(group.Select(t => (UIElement)TweakRow(t))));
            }

            var changes = F<StackPanel>("Changes");
            changes.Children.Clear();
            var made = Tweak.All.Where(t => data.Tweaks.ContainsKey(t.Id)).ToList();
            F<RadioButton>("TabChanges").Content = "Cambios hechos" + (made.Count > 0 ? " (" + made.Count + ")" : "");
            if (made.Count == 0)
            {
                changes.Children.Add(new TextBlock { Text = "Arcalto no ha cambiado nada en Windows. Cuando actives un ajuste, aparecerá aquí para que puedas revertirlo.", Style = (Style)win.FindResource("Note"), FontSize = 15, TextAlignment = TextAlignment.Center, Margin = new Thickness(60, 50, 60, 50) });
                return;
            }
            changes.Children.Add(new TextBlock { Text = "Al revertir, cada ajuste vuelve al valor que tenías antes de activarlo.", Style = (Style)win.FindResource("Note"), Margin = new Thickness(18, 14, 18, 12) });
            changes.Children.Add(Box(made.Select(t =>
            {
                string when;
                bool dated = data.TweakDates.TryGetValue(t.Id, out when);
                return Row(t.Title, dated ? "Activado el " + DateTime.Parse(when).ToString("d 'de' MMMM, H:mm", new System.Globalization.CultureInfo("es-MX")) : "Activado en una versión anterior de Arcalto",
                    "Revertir", () => Revert(new List<Tweak> { t }, "Revertido: " + t.Title + "."));
            })));
            var all = new Button { Name = "UndoTweaks", Style = (Style)win.FindResource("Pill"), Padding = new Thickness(22, 0, 22, 0), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 6), Content = "Revertir todo" };
            all.Click += delegate { Revert(made, "Todo volvió a estar como antes de Arcalto."); };
            changes.Children.Add(all);
        }

        void Revert(List<Tweak> list, string done)
        {
            RunTweak(() => Tweak.Change(data, list, false), done + (list.Any(t => t.Restart) ? " Reinicia el PC para terminar." : ""), "TabChanges");
        }

        UIElement TweakRow(Tweak t)
        {
            bool on = t.IsOn, saved = data.Tweaks.ContainsKey(t.Id);
            var box = new CheckBox { IsChecked = on, Tag = t.Id, Margin = new Thickness(24, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(box, t.Title + ". " + Risks[t.Risk]);
            box.Click += delegate
            {
                var list = new List<Tweak> { t };
                if (box.IsChecked != true && saved) { Revert(list, "Revertido: " + t.Title + "."); return; }
                RunTweak(() => Tweak.Change(data, list, !on), (on ? "Apagado: " + t.Title + ". Queda con el valor de fábrica de Windows." : "Activado: " + t.Title + ".") + (t.Restart ? " Reinicia el PC para terminar." : ""), t.Id);
            };
            var row = new DockPanel { Margin = new Thickness(0, 14, 0, 14) };
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            var head = new WrapPanel();
            head.Children.Add(new TextBlock { Text = t.Title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(new TextBlock { Text = Risks[t.Risk], FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Paint(RiskColors[t.Risk]), VerticalAlignment = VerticalAlignment.Center });
            if (t.Admin) head.Children.Add(new TextBlock { Text = "\uEA18", FontFamily = (FontFamily)win.FindResource("Glyphs"), FontSize = 13, Margin = new Thickness(10, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Pide permiso de administrador" });
            var text = new StackPanel();
            text.Children.Add(head);
            text.Children.Add(new TextBlock { Text = t.Detail, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            text.Children.Add(new TextBlock { Text = "A cambio: " + t.Cost, Style = (Style)win.FindResource("Note"), Margin = new Thickness(0, 2, 0, 0) });
            if (t.Id == "onedrive" && !on && new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures }.Any(f => Environment.GetFolderPath(f).IndexOf(@"\OneDrive", StringComparison.OrdinalIgnoreCase) >= 0))
                text.Children.Add(new TextBlock { Text = "Tu Escritorio, Documentos o Imágenes están dentro de OneDrive: dejarían de tener copia en la nube.", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Paint(RiskColors[2]), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            if (on && !saved) text.Children.Add(new TextBlock { Text = "Ya estaba puesto antes de Arcalto.", Style = (Style)win.FindResource("Note"), Margin = new Thickness(0, 2, 0, 0) });
            row.Children.Add(text);
            return row;
        }

        async void RunTweak(Action work, string done, string focus, string failed = null, string doing = "Aplicando…")
        {
            var body = F<ScrollViewer>("SheetScroll"); var status = F<TextBlock>("SheetStatus");
            body.IsEnabled = false;
            status.Text = doing;
            try { await Task.Run(work); status.Text = done; }
            catch (System.ComponentModel.Win32Exception e) { status.Text = e.NativeErrorCode == 1223 ? "Cancelado. No se cambió nada que pidiera permiso." : "No se pudo aplicar: " + e.Message; }
            catch (Exception e) { Log.Write("Avanzadas: " + e); status.Text = failed ?? "No se pudo aplicar: " + e.Message; }
            body.IsEnabled = true;
            ShowTweaks();
            if (!SheetOpen) return;
            // Las filas se rehacen; sin esto el teclado y el mando perderían su sitio.
            UIElement next = focus == null ? F<Button>("RestorePoint") : focus == "TabChanges" && F<RadioButton>("TabChanges").IsChecked == true ? F<RadioButton>("TabChanges")
                : (UIElement)Inside<CheckBox>(F<StackPanel>("Tweaks")).FirstOrDefault(b => (string)b.Tag == focus) ?? F<Button>("SheetDone");
            next.Focus();
        }

        static IEnumerable<T> Inside<T>(DependencyObject root) where T : DependencyObject
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is T) yield return (T)child;
                foreach (var deeper in Inside<T>(child)) yield return deeper;
            }
        }

        // ---------- Hoja ----------

        bool SheetOpen { get { return F<Grid>("Sheet").Visibility == Visibility.Visible; } }
        string sheet;
        IInputElement opener;
        static readonly string[] Behind = { "PagePlay", "PageLibrary", "PageMode", "Bar" };

        void WireSheet()
        {
            var area = F<Grid>("Sheet");
            area.MouseLeftButtonDown += (s, e) => { if (e.OriginalSource == area) { CloseSheet(); Sounds.Play("back"); } };
            F<Button>("SheetClose").Click += delegate { CloseSheet(); };
            F<Button>("SheetDone").Click += delegate { CloseSheet(); };
            F<Button>("SheetAgain").Click += delegate { Analyze(); };
        }

        void OpenSheet(string panel, string title, string note)
        {
            sheet = panel;
            foreach (var name in new[] { "Report", "AdvancedGate", "AdvancedBody", "Changes", "Keys" }) F<StackPanel>(name).Visibility = name == panel ? Visibility.Visible : Visibility.Collapsed;
            F<Border>("AdvancedTabs").Visibility = panel == "AdvancedBody" ? Visibility.Visible : Visibility.Collapsed;
            F<DockPanel>("SheetFoot").Visibility = panel == "AdvancedGate" ? Visibility.Collapsed : Visibility.Visible;
            F<Button>("SheetAgain").Visibility = panel == "Report" ? Visibility.Visible : Visibility.Collapsed;
            F<TextBlock>("SheetTitle").Text = title;
            F<TextBlock>("SheetNote").Text = note;
            F<TextBlock>("SheetNote").Visibility = note == "" ? Visibility.Collapsed : Visibility.Visible;
            F<ScrollViewer>("SheetScroll").ScrollToTop();
            if (SheetOpen) { F<Button>("SheetDone").Focus(); return; }
            opener = Keyboard.FocusedElement;
            foreach (var name in Behind) F<FrameworkElement>(name).Effect = new BlurEffect { Radius = 26 };
            var area = F<Grid>("Sheet");
            area.Visibility = Visibility.Visible;
            area.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Time(180)));
            area.UpdateLayout();
            F<Button>("SheetDone").Focus();
        }

        void CloseSheet()
        {
            F<Grid>("Sheet").Visibility = Visibility.Collapsed;
            foreach (var name in Behind) F<FrameworkElement>(name).Effect = null;
            if (sheet == "Keys")
            {
                // En silencio: el gesto de cerrar ya tiene su sonido.
                arranging = true;
                if (F<TextBox>("Search").Text != "" && shelf.Items.Count > 0) shelf.SelectedIndex = 0;
                arranging = false;
                FocusShelf();
                return;
            }
            var back = opener as UIElement;
            if (back != null && back.IsVisible) back.Focus();
        }

        Border Box(IEnumerable<UIElement> items)
        {
            var rows = new StackPanel();
            foreach (var item in items)
            {
                if (rows.Children.Count > 0) rows.Children.Add(new Border { Style = (Style)win.FindResource("Line") });
                rows.Children.Add(item);
            }
            return new Border { Style = (Style)win.FindResource("GroupBox"), Child = rows };
        }

        UIElement Row(string title, string detail, string button, Action click, string mark = null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 12, 0, 12) };
            if (button != null)
            {
                var action = new Button { Style = (Style)win.FindResource("Pill"), Height = 34, Padding = new Thickness(16, 0, 16, 0), Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Content = button };
                System.Windows.Automation.AutomationProperties.SetName(action, button + ": " + title);
                action.Click += delegate { click(); };
                DockPanel.SetDock(action, Dock.Right);
                row.Children.Add(action);
            }
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            if (mark != null) text.Children.Add(new TextBlock { Text = mark, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Paint("#FF9F0A"), Margin = new Thickness(0, 0, 0, 2) });
            text.Children.Add(new TextBlock { Text = title, FontSize = 15, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = detail, Style = (Style)win.FindResource("Note"), Margin = new Thickness(0, 2, 0, 0) });
            row.Children.Add(text);
            return row;
        }

        async void ShowMode()
        {
            F<TextBlock>("ModeState").Text = !data.GameMode ? "Apagado. Tus juegos se abren sin cambiar nada más."
                : session.Current != null ? "Encendido ahora mismo con " + session.Current.Name + "."
                : "Listo. Se encenderá con tu próximo juego.";
            if (downloading == null) ShowTrailers("");
            if (data.CloseOthers) F<ItemsControl>("Apps").ItemsSource = await Task.Run(() => session.BackgroundApps());
            F<StackPanel>("CloseList").Visibility = data.CloseOthers ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---------- Descarga de tráileres ----------

        CancellationTokenSource downloading;

        List<Game> WithoutTrailer() { return games.Where(g => !g.Hidden && g.TrailerPath == null).ToList(); }

        void ShowTrailers(string result)
        {
            int missing = WithoutTrailer().Count;
            var button = F<Button>("GetTrailers");
            button.Content = "Descargar";
            button.IsEnabled = missing > 0;
            F<TextBlock>("TrailerState").Text = result != "" ? result : games.Count == 0 ? "Todavía no hay juegos en tu biblioteca."
                : missing == 0 ? "Todos tus juegos tienen el suyo."
                : (missing == 1 ? "Falta el de " + WithoutTrailer()[0].Name : "Faltan " + missing) + ". Se bajan de Steam y Epic; cada uno ocupa entre 20 y 150 MB.";
        }

        async void GetTrailers()
        {
            var list = WithoutTrailer();
            var none = new List<string>(); var failed = new List<string>();
            int done = 0;
            var stop = downloading = new CancellationTokenSource();
            F<Button>("GetTrailers").Content = "Cancelar";
            var state = F<TextBlock>("TrailerState");
            for (int i = 0; i < list.Count && !stop.IsCancellationRequested; i++)
            {
                var g = list[i];
                var title = (i + 1) + " de " + list.Count + ": " + g.Name;
                state.Text = title;
                var progress = new Progress<int>(p => { if (downloading == stop && g == list[Math.Min(i, list.Count - 1)]) state.Text = title + ", " + p + " %"; });
                try
                {
                    bool found = await Task.Run(() => Trailers.Download(g, ((IProgress<int>)progress).Report, stop.Token));
                    if (!found) { none.Add(g.Name); continue; }
                    done++;
                    // Una búsqueda de juegos pudo cambiar los objetos mientras tanto.
                    foreach (var same in games.Where(x => x.Id == g.Id)) same.TrailerPath = Art.Media(same, ".mp4");
                }
                catch (OperationCanceledException) { }
                catch (Exception e) { Log.Write("Tráiler de " + g.Name + ": " + e); failed.Add(g.Name); }
            }
            downloading = null;
            ShowTrailers((stop.IsCancellationRequested ? "Cancelado. " : "") + "Descargados: " + done + "."
                + (none.Count > 0 ? " Sin tráiler oficial: " + string.Join(", ", none) + "." : "")
                + (failed.Count > 0 ? " No se pudo con " + string.Join(", ", failed) + "; prueba más tarde." : ""));
        }

        // ---------- Análisis del PC ----------

        async void Analyze()
        {
            var state = F<TextBlock>("AnalyzeState"); var report = F<StackPanel>("Report"); var status = F<TextBlock>("SheetStatus");
            var buttons = new[] { F<Button>("Analyze"), F<Button>("SheetAgain") };
            if (!buttons[0].IsEnabled) return;
            foreach (var b in buttons) b.IsEnabled = false;
            if (!SheetOpen) { report.Children.Clear(); OpenSheet("Report", "Analizando tu PC…", "Reviso la pantalla, la memoria, los discos, la gráfica y Windows. Solo leo: no cambio nada."); status.Text = ""; }
            else status.Text = "Analizando otra vez…";
            try
            {
                orb.Analyze(true);
                var library = games;
                var pc = await Task.Run(() => Analyzer.Read(library, data));
                var found = Analyzer.Judge(pc, DateTime.Now);
                int fix = found.Count(f => f.Kind == Advice.Fix), other = found.Count(f => f.Kind == Advice.Consider || f.Kind == Advice.Hardware);
                state.Text = (fix + other == 0 ? "No encontré nada que mejorar." : (fix == 0 ? "Nada urgente. " : "Importante: " + fix + ". ") + "Consejos: " + other + ".")
                    + (pc.Unread.Count > 0 ? " No pude leer: " + string.Join(", ", pc.Unread) + "." : "");
                if (sheet == "Report")
                {
                    F<TextBlock>("SheetTitle").Text = fix > 0 ? (fix == 1 ? "Hay una cosa por arreglar" : "Hay " + fix + " cosas por arreglar") : found.Any(f => f.Kind == Advice.Hardware) ? "Todo en orden, pero tus piezas tienen un límite" : "Tu PC está bien para jugar";
                    F<TextBlock>("SheetNote").Text = state.Text;
                }
                ShowReport(report, found);
                status.Text = "";
                F<Button>("Analyze").Content = "Analizar otra vez";
            }
            catch (Exception e) { Log.Write("Análisis: " + e); state.Text = status.Text = "No se pudo analizar: " + e.Message; }
            finally
            {
                orb.Analyze(false);
                foreach (var b in buttons) b.IsEnabled = true;
            }
        }

        void ShowReport(StackPanel report, List<Finding> found)
        {
            report.Children.Clear();
            Action<string> title = text => report.Children.Add(new TextBlock { Text = text, Style = (Style)win.FindResource("GroupTitle"), Margin = new Thickness(18, report.Children.Count == 0 ? 4 : 26, 18, 10) });
            Func<Finding, UIElement> row = f => Row(f.Title, f.Detail, f.Button, () => Repair(f.Do), f.Kind == Advice.Fix ? "Importante" : null);
            var todo = found.Where(f => f.Kind != Advice.Good).ToList();
            var mine = todo.Where(f => f.ByArcalto).ToList(); var yours = todo.Where(f => !f.ByArcalto).ToList();

            title("Arcalto te puede ayudar");
            report.Children.Add(Box(mine.Count > 0 ? mine.Select(row) : new[] { Row("Nada pendiente", "Lo que Arcalto puede hacer por tu PC ya está puesto.", null, null) }));
            if (yours.Count > 0) { title("Lo que puedes mejorar tú"); report.Children.Add(Box(yours.Select(row))); }

            var good = Box(found.Where(f => f.Kind == Advice.Good).Select(row));
            good.Visibility = Visibility.Collapsed;
            good.Margin = new Thickness(0, 10, 0, 0);
            var more = new ToggleButton { Style = (Style)win.FindResource("Disclosure"), FontSize = 15, Margin = new Thickness(0, 26, 0, 0), Content = "Ya está bien (" + found.Count(f => f.Kind == Advice.Good) + ")" };
            more.Click += delegate
            {
                good.Visibility = more.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
                if (more.IsChecked == true) win.Dispatcher.BeginInvoke(new Action(() => more.BringIntoView(new Rect(0, 0, 10, 300))), DispatcherPriority.Loaded);
            };
            report.Children.Add(more);
            report.Children.Add(good);
        }

        void Repair(string what)
        {
            try
            {
                if (what == "space") { tabs[2].IsChecked = true; return; }
                if (what == "advanced") { OpenAdvanced(); return; }
                if (what == "close")
                {
                    CloseSheet();
                    F<CheckBox>("SetClose").BringIntoView();
                    F<CheckBox>("SetClose").Focus();
                    return;
                }
                if (what == "power")
                {
                    data.GameMode = data.HighPerformance = true;
                    data.Save();
                    F<CheckBox>("SetMode").IsChecked = F<CheckBox>("SetPower").IsChecked = true;
                    ShowMode();
                }
                else if (what == "gamemode" || what == "recording")
                {
                    Tweak.Change(data, Tweak.All.Where(t => t.Id == what).ToList(), true);
                }
                else { using (Process.Start(what)) { } return; }
                Analyze();
            }
            catch (Exception e) { Log.Write("Arreglo " + what + ": " + e); F<TextBlock>("SheetStatus").Text = "No se pudo hacer: " + e.Message; }
        }

        // ---------- Espacio ----------

        void ShowSpace()
        {
            var disks = F<StackPanel>("Disks");
            disks.Children.Clear();
            foreach (var group in games.GroupBy(g => Path.GetPathRoot(g.Dir).ToUpperInvariant()).OrderBy(g => g.Key))
            {
                disks.Children.Add(new TextBlock { Text = group.Key[0] == '\\' ? group.Key : "Disco " + group.Key.Substring(0, 1), Style = (Style)win.FindResource("GroupTitle") });
                var rows = new StackPanel();
                double total = 0, free = 0; bool ready = true;
                // Un disco externo puede desconectarse en cualquier momento; una carpeta de red no tiene letra.
                try { var drive = new DriveInfo(group.Key); total = drive.TotalSize; free = drive.TotalFreeSpace; }
                catch (IOException) { ready = false; }
                catch (UnauthorizedAccessException) { ready = false; }
                catch (ArgumentException) { ready = false; }
                if (ready) DiskBar(rows, total, group.Sum(g => (double)g.Size), total - free);
                else rows.Children.Add(new TextBlock { Text = "No se puede leer este disco. Comprueba que esté conectado.", Style = (Style)win.FindResource("Note"), Margin = new Thickness(0, 14, 0, 14) });

                foreach (var g in group.OrderByDescending(g => g.Size))
                {
                    rows.Children.Add(new Border { Style = (Style)win.FindResource("Line") });
                    rows.Children.Add(SpaceRow(g, ready));
                }
                disks.Children.Add(new Border { Style = (Style)win.FindResource("GroupBox"), Child = rows });
            }
        }

        void DiskBar(Panel rows, double total, double mine, double used)
        {
            var bar = new Grid { Height = 12, Margin = new Thickness(0, 14, 0, 10) };
            foreach (var part in new[] { mine, Math.Max(0, used - mine), total - used })
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(part, GridUnitType.Star) });
            bar.Children.Add(Segment(0, "#FFD60A"));
            bar.Children.Add(Segment(1, "#8CFFFFFF"));
            bar.Children.Add(Segment(2, "#2EFFFFFF"));
            rows.Children.Add(bar);
            var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            Legend(legend, "#FFD60A", "Juegos", mine);
            Legend(legend, "#8CFFFFFF", "Lo demás", Math.Max(0, used - mine));
            Legend(legend, "#2EFFFFFF", "Libre", total - used);
            rows.Children.Add(legend);
        }

        static Brush Paint(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }

        static Border Segment(int column, string color)
        {
            var b = new Border { Background = Paint(color), CornerRadius = new CornerRadius(column == 0 ? 6 : 2, column == 2 ? 6 : 2, column == 2 ? 6 : 2, column == 0 ? 6 : 2), Margin = new Thickness(column == 0 ? 0 : 2, 0, 0, 0) };
            Grid.SetColumn(b, column);
            return b;
        }

        void Legend(Panel panel, string color, string name, double bytes)
        {
            panel.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = Paint(color), Margin = new Thickness(0, 1, 7, 0) });
            panel.Children.Add(new TextBlock { Text = name + " " + Text.Size((long)bytes), Style = (Style)win.FindResource("Note"), Margin = new Thickness(0, 0, 20, 0) });
        }

        UIElement SpaceRow(Game g, bool ready)
        {
            var row = new DockPanel { Height = 64 };
            var action = new Button { Style = (Style)win.FindResource("Pill"), Height = 32, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(16, 0, 0, 0), Content = g.Hidden ? "Mostrar" : "Carpeta" };
            action.Click += delegate
            {
                if (g.Hidden) { SetHidden(g, false); ShowSpace(); }
                else Process.Start("explorer.exe", "\"" + (Directory.Exists(g.Dir) ? g.Dir : Path.GetDirectoryName(g.Dir)) + "\"");
            };
            DockPanel.SetDock(action, Dock.Right);
            var size = new TextBlock { Text = g.Size > 0 ? Text.Size(g.Size) : ready ? "Calculando…" : "", FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(size, Dock.Right);
            var art = new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 14, 0), Opacity = g.Hidden ? 0.6 : 1, Background = new ImageBrush(g.Thumb) { Stretch = Stretch.UniformToFill } };
            RenderOptions.SetBitmapScalingMode(art.Background, BitmapScalingMode.HighQuality);
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = g.Name, FontSize = 15, TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = g.Hidden ? "Oculto en la biblioteca" : Text.When(g.LastPlayed, DateTime.Now), Style = (Style)win.FindResource("Note") });
            foreach (UIElement e in new UIElement[] { action, size, art, text }) row.Children.Add(e);
            return row;
        }

        // ---------- Mando ----------

        // Una fila abajo o arriba en la biblioteca; si la última fila es corta, cae en el último juego.
        internal static int Below(int at, int count, int columns, bool down)
        {
            if (!down) return at >= columns ? at - columns : at;
            return at / columns < (count - 1) / columns ? Math.Min(at + columns, count - 1) : at;
        }

        internal static Func<int?> ReadPad = Native.PadButtons;

        // Filas de botones a las que el mando sube desde los juegos, de izquierda a derecha.
        static readonly string[] Actions = { "Play", "Fav", "More", "Account", "Sound" }, ToolRow = { "SearchBox", "Add", "Shuffle", "Library", "Console" };

        // WPF solo pinta el anillo de foco si lo último que se tocó fue el teclado, y no hay forma pública de pedirlo.
        static readonly PropertyInfo ShowRing = typeof(KeyboardNavigation).GetProperty("AlwaysShowFocusVisual", BindingFlags.NonPublic | BindingFlags.Static);

        // Lo último que se usó fue el mando.
        bool byPad;
        DateTime padHold;

        void UsePad(bool on)
        {
            byPad = on;
            if (ShowRing != null) ShowRing.SetValue(null, on || SystemParameters.KeyboardCues, null);
        }

        bool PopupOpen { get { return popup != null && popup.IsOpen; } }
        bool OnShelf { get { return tab == 0 && !library && !SheetOpen && !PopupOpen && shelf.IsKeyboardFocusWithin; } }

        void Pad()
        {
            int? state = ReadPad();
            if (padSeen != (state != null)) { padSeen = state != null; ShowHints(); }
            if (state == null) { padBefore = -1; return; }
            // tap: recién pulsado. pressed: también lo que se repite al mantener la cruceta.
            int now = state.Value, tap = now & ~padBefore, pressed = tap, held = now & 15;
            if (pressed != 0) padRepeat = DateTime.Now.AddMilliseconds(380);
            else if (held != 0 && DateTime.Now > padRepeat) { pressed |= held; padRepeat = DateTime.Now.AddMilliseconds(130); }
            padBefore = now;
            if (pressed == 0) return;
            Wake();
            if (console) Mouse.OverrideCursor = Cursors.None;

            // Una segunda A sin querer no debe lanzar el juego ni elegir en el menú al que acaba de llevar la primera.
            if (DateTime.Now < padHold) { tap &= ~0x1000; pressed &= ~0x1000; }
            UsePad(true);
            bool there = OnShelf, menu = PopupOpen;
            Press(tap, pressed);
            if ((tap & 0x1000) != 0 && !there && OnShelf || !menu && PopupOpen) padHold = DateTime.Now.AddMilliseconds(400);
            if (!PopupOpen) return;
            var items = popup.Items.Cast<MenuItem>().ToList();
            if (items.Any(i => i.IsHighlighted)) return;
            popup.UpdateLayout();
            // En Cuenta se empieza por la que ya está puesta.
            Mark(Math.Max(0, items.FindIndex(i => (string)i.Tag == CurrentMark)));
        }
        // WPF solo marca la opción enfocada si el menú capturó el ratón; así se ve siempre.
        void Mark(int at)
        {
            ((MenuItem)popup.Items[at]).Focus();
            foreach (MenuItem item in popup.Items) typeof(MenuItem).GetProperty("IsHighlighted").SetValue(item, popup.Items.IndexOf(item) == at, null);
        }

        void Press(int tap, int pressed)
        {
            if (PopupOpen) { PressMenu(tap, pressed); return; }
            if ((pressed & 0x20) != 0) SetConsole(!console);
            if (SheetOpen)
            {
                if ((pressed & 0x2000) != 0) { CloseSheet(); Sounds.Play("back"); return; }
                if (sheet == "Keys") { PressKeys(tap, pressed); return; }
                pressed &= ~0x300;
            }
            int from = tab;
            if ((pressed & 0x100) != 0 && tab > 0) tabs[tab - 1].IsChecked = true;
            if ((pressed & 0x200) != 0 && tab < 2) tabs[tab + 1].IsChecked = true;
            if (tab == 0 && from != 0) FocusShelf();
            var row = tab != 0 ? null : new[] { Actions, ToolRow }.Select(Usable).FirstOrDefault(r => r.Any(b => b.IsKeyboardFocusWithin));
            if ((pressed & 0x2000) != 0)
            {
                var search = F<TextBox>("Search");
                if (tab != 0) { tabs[0].IsChecked = true; FocusShelf(); }
                else if (row != null) FocusShelf();
                else if (search.Text != "") search.Text = "";
                else if (library) SetLibrary(false);
                else { if (console) Sounds.Play("edge"); else win.Hide(); return; }
                Sounds.Play("back");
                return;
            }
            if (tab == 0) { PressPlay(row, tap, pressed); return; }
            var focus = Keyboard.FocusedElement as UIElement ?? win;
            if ((pressed & 3) != 0) Sounds.Play((pressed & 1) != 0 ? "left" : "right");
            if ((pressed & 1) != 0) focus.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            if ((pressed & 2) != 0) focus.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            if ((pressed & 0x1000) != 0 && focus is ToggleButton)
            {
                var box = (ToggleButton)focus;
                box.IsChecked = focus is RadioButton || box.IsChecked != true;
                box.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, box));
            }
            else if ((pressed & 0x1000) != 0 && focus is Button) focus.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, focus));
        }

        List<FrameworkElement> Usable(string[] names) { return names.Select(n => F<FrameworkElement>(n)).Where(b => b.IsVisible && b.IsEnabled).ToList(); }

        // row es la fila donde está el foco; null si está en los juegos. Solo se cambia de fila al pulsar, no al mantener.
        void PressPlay(List<FrameworkElement> row, int tap, int pressed)
        {
            if ((pressed & 0x4000) != 0) { SetLibrary(!library); Sounds.Play("select"); return; }
            if ((pressed & 0x8000) != 0) { F<Button>("Fav").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, F<Button>("Fav"))); return; }
            if ((pressed & 0x10) != 0)
            {
                var card = library ? F<ListBox>("Wall").ItemContainerGenerator.ContainerFromItem(shelf.SelectedItem) as UIElement : null;
                if (shelf.SelectedItem == null) { Sounds.Play("edge"); return; }
                Menu(card == null ? PlacementMode.Top : PlacementMode.Right, card ?? F<Button>("More"));
                Sounds.Play("select");
                return;
            }
            bool up = (pressed & 1) != 0, left = (pressed & 4) != 0;
            if (row != null)
            {
                bool top = row[0].Name == ToolRow[0];
                int next = row.FindIndex(b => b.IsKeyboardFocusWithin) + (left ? -1 : 1);
                if ((tap & 3) != 0)
                {
                    if (up && top) { Sounds.Play("edge"); return; }
                    if (up) Usable(ToolRow)[0].Focus(); else if (top && !library) Usable(Actions)[0].Focus(); else FocusShelf();
                    Sounds.Play(up ? "left" : "right");
                }
                else if ((pressed & 12) != 0)
                {
                    if (next >= 0 && next < row.Count) { row[next].Focus(); Sounds.Play(left ? "left" : "right"); }
                    else if ((tap & 12) != 0) Sounds.Play("edge");
                }
                else if ((pressed & 0x1000) != 0)
                {
                    if (next - 1 == 0 && top) { OpenKeys(); Sounds.Play("select"); }
                    else row[next - 1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, row[next - 1]));
                }
                return;
            }
            // Lo que tenía el foco pudo desaparecer: esta pulsación lo recoloca, pero no abre nada.
            if (!(library ? F<ListBox>("Wall") : shelf).IsKeyboardFocusWithin) { FocusShelf(); pressed &= ~0x1000; }
            if ((pressed & 0x1000) != 0) { if (library) { SetLibrary(false); Sounds.Play("select"); } else Launch(); return; }
            int at = shelf.SelectedIndex, to = at;
            if ((pressed & 3) != 0 && (library || (tap & 3) != 0))
            {
                if (library) to = Below(at, shelf.Items.Count, Math.Max(1, (int)((F<ListBox>("Wall").ActualWidth - 86) / CardStep)), !up);
                if (to == at && up && (tap & 1) != 0) { Usable(library ? ToolRow : Actions)[0].Focus(); Sounds.Play("left"); return; }
            }
            else if ((pressed & 12) != 0) to = Math.Max(Math.Min(at, 0), Math.Min(shelf.Items.Count - 1, at + (left ? -1 : 1)));
            if (to != at) { shelf.SelectedIndex = to; FocusShelf(); }
            else if ((tap & 15) != 0) Sounds.Play("edge");
        }

        void PressMenu(int tap, int pressed)
        {
            var items = popup.Items.Cast<MenuItem>().ToList();
            int at = items.FindIndex(i => i.IsHighlighted), next = at + ((pressed & 1) != 0 ? -1 : 1);
            if ((pressed & 3) != 0)
            {
                if (next >= 0 && next < items.Count) { Mark(next); Sounds.Play(next < at ? "left" : "right"); }
                else if ((tap & 3) != 0) Sounds.Play("edge");
                return;
            }
            if ((pressed & 0x3000) == 0) return;
            popup.IsOpen = false;
            // La ventana recuerda qué tenía el foco antes de abrir el menú.
            var back = FocusManager.GetFocusedElement(win) as UIElement;
            if (back == null || !back.Focus()) FocusShelf();
            if ((pressed & 0x2000) != 0 || at < 0) Sounds.Play("back");
            else items[at].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, items[at]));
        }

        // ---------- Teclado para el mando ----------

        const int KeyColumns = 10;

        void WireKeys()
        {
            var search = F<TextBox>("Search"); var panel = F<WrapPanel>("KeyList");
            foreach (var letter in "1234567890ABCDEFGHIJKLMNÑOPQRSTUVWXYZ \b")
            {
                char c = letter;
                var key = new Button { Style = (Style)win.FindResource(c == '\b' ? "Round" : "Pill"), Content = c == '\b' ? "\uE750" : c == ' ' ? "Espacio" : c.ToString(), Width = c == ' ' ? 122 : 56, Margin = new Thickness(5) };
                if (c == '\b') System.Windows.Automation.AutomationProperties.SetName(key, "Borrar");
                key.Click += delegate
                {
                    search.Text = c != '\b' ? search.Text + c : search.Text.Substring(0, Math.Max(0, search.Text.Length - 1));
                    F<TextBlock>("SheetNote").Text = F<TextBlock>("LibraryCount").Text;
                };
                panel.Children.Add(key);
            }
        }

        void OpenKeys()
        {
            OpenSheet("Keys", "Buscar un juego", F<TextBlock>("LibraryCount").Text);
            F<TextBlock>("SheetStatus").Text = "X borra. B cierra.";
            F<WrapPanel>("KeyList").Children[0].Focus();
        }

        void PressKeys(int tap, int pressed)
        {
            // «Listo» va detrás de la última tecla.
            var keys = F<WrapPanel>("KeyList").Children.Cast<Button>().Concat(new[] { F<Button>("SheetDone") }).ToList();
            int done = keys.Count - 1, at = keys.FindIndex(k => k.IsKeyboardFocused), to = at;
            if ((pressed & 0x4000) != 0)
            {
                if (F<TextBox>("Search").Text == "") Sounds.Play("edge"); else keys[done - 1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, keys[done - 1]));
                return;
            }
            if ((pressed & 0x1000) != 0 && at >= 0) { keys[at].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, keys[at])); return; }
            if ((pressed & 15) == 0) return;
            if (at < 0) to = 0;
            else if ((pressed & 1) != 0) to = at == done ? done - 1 : Below(at, done, KeyColumns, false);
            else if ((pressed & 2) != 0) { if (at != done) to = Below(at, done, KeyColumns, true); if (to == at) to = done; }
            else to = Math.Max(0, Math.Min(done, at + ((pressed & 4) != 0 ? -1 : 1)));
            if (to != at) { keys[to].Focus(); Sounds.Play(to < at ? "left" : "right"); }
            else if ((tap & 15) != 0) Sounds.Play("edge");
        }
    }

    // Aviso en forma de "Dynamic Island" arriba de la pantalla principal.
    static class Island
    {
        static Window open;

        public static void Show(string title, string detail, Game g)
        {
            if (open != null) open.Close();
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 26, 0) };
            text.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = detail, Foreground = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)), FontSize = 13 });
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
            if (g != null && g.Thumb != null)
                row.Children.Add(new Border { Width = 42, Height = 42, CornerRadius = new CornerRadius(12), Background = new ImageBrush(g.Thumb) { Stretch = Stretch.UniformToFill } });
            row.Children.Add(text);
            row.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = row.DesiredSize.Width + 4;

            var pill = new Border
            {
                Background = Brushes.Black, CornerRadius = new CornerRadius(33), Height = 66, Width = 66, Child = row, ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 12, 0, 0),
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Direction = 270, Opacity = 0.4 }
            };
            var w = new Window
            {
                WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = null, Topmost = true, ShowInTaskbar = false, ShowActivated = false,
                Focusable = false, Width = width + 80, Height = 120, Top = 0, Left = (SystemParameters.PrimaryScreenWidth - width - 80) / 2,
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), Content = pill, Title = "Aviso de Arcalto"
            };
            w.SourceInitialized += delegate { Native.ClickThrough(new WindowInteropHelper(w).Handle); };
            w.Closed += delegate { if (open == w) open = null; };
            open = w;
            w.Show();

            bool motion = SystemParameters.ClientAreaAnimation;
            row.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(motion ? 220 : 0)) { BeginTime = TimeSpan.FromMilliseconds(motion ? 160 : 0) });
            pill.BeginAnimation(FrameworkElement.WidthProperty, new DoubleAnimation(66, width, TimeSpan.FromMilliseconds(motion ? 480 : 0)) { EasingFunction = new BackEase { Amplitude = 0.35, EasingMode = EasingMode.EaseOut } });
            var wait = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            wait.Tick += delegate
            {
                wait.Stop();
                var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(motion ? 260 : 0));
                fade.Completed += delegate { w.Close(); };
                pill.BeginAnimation(UIElement.OpacityProperty, fade);
            };
            wait.Start();
        }
    }

    // Arcalto.exe --check informe.txt: prueba los analizadores y lista lo detectado sin abrir la ventana.
    static class Check
    {
        public static int Run(string report)
        {
            var lines = new List<string>();
            int failed = 0;
            Action<string, bool> test = (name, ok) => { lines.Add((ok ? "OK    " : "FALLA ") + name); if (!ok) failed++; };

            using (var icon = new Forms.NotifyIcon())
            using (var orb = new TrayOrb(icon))
            {
                test("bandeja en reposo", orb.Animating && icon.Icon != null);
                orb.Launch();
                test("bandeja al abrir", icon.Text.Contains("Abriendo"));
                orb.SessionChanged(false);
                test("apertura caducada", icon.Text.Contains("reposo"));
                orb.Analyze(true);
                test("bandeja durante análisis", orb.Animating && icon.Text.Contains("Analizando"));
                orb.SessionChanged(true);
                var frozen = icon.Icon;
                orb.Analyze(false);
                orb.SessionChanged(true);
                test("bandeja detenida durante partida", !orb.Animating && frozen == icon.Icon && icon.Text.Contains("En partida"));
                orb.SessionChanged(false);
                test("bandeja al terminar", orb.Animating && icon.Text.Contains("Fin"));
            }

            const string acf = "\"AppState\"\n{\n\t\"appid\"\t\t\"550\"\n\t\"name\"\t\t\"Left 4 Dead 2\"\n}";
            test("manifiesto de Steam", Vdf.Value(acf, "name") == "Left 4 Dead 2" && Vdf.Value(acf, "nada") == "");
            var played = Vdf.Playtimes("\"550\"\n{\n\"LastPlayed\" \"1785290616\"\n\"Playtime2wks\" \"65\"\n\"Playtime\" \"12816\"\n}\n\"7\"\n{\n}");
            test("horas de Steam", played.Count == 1 && played["550"].Item1 == 12816 && Vdf.ToUnix(played["550"].Item2) == 1785290616);
            var g = new Game { Dir = @"D:\Juegos\Foo" };
            test("proceso dentro del juego", g.Owns(@"d:\juegos\foo\bin\foo.exe") && !g.Owns(@"D:\Juegos\Foo 2\foo.exe"));
            test("duraciones", Text.Duration(0) == "menos de 1 min" && Text.Duration(59) == "59 min" && Text.Duration(60) == "1 h" && Text.Duration(95) == "1 h 35 min");
            var now = new DateTime(2026, 1, 1, 0, 30, 0);
            test("fechas", Text.When(now.AddHours(-1), now) == "Jugado ayer" && Text.When(DateTime.MinValue, now) == "Sin partidas registradas");

            const string users = "\"users\"\n{\n\t\"1\"\n\t{\n\t\t\"AccountName\"\t\t\"uno\"\n\t\t\"PersonaName\"\t\t\"{Uno}\"\n\t\t\"AutoLogin\"\t\t\"1\"\n\t}\n\t\"2\"\n\t{\n\t\t\"AccountName\"\t\t\"dos\"\n\t\t\"PersonaName\"\t\t\"Dos\"\n\t\t\"AutoLogin\"\t\t\"0\"\n\t}\n}";
            var marked = SteamAccounts.Mark(users, "dos");
            var people = SteamAccounts.Parse(marked, "dos");
            test("cuentas de Steam", people.Count == 2 && people[0].Name == "{Uno}" && !people[0].Current && people[1].Current);
            test("elegir cuenta de Steam", marked == users.Replace("\"AutoLogin\"\t\t\"1\"", "x").Replace("\"AutoLogin\"\t\t\"0\"", "\"AutoLogin\"\t\t\"1\"").Replace("x", "\"AutoLogin\"\t\t\"0\""));
            var box = Path.Combine(Path.GetTempPath(), "Arcalto.Prueba." + Guid.NewGuid());
            try
            {
                Directory.CreateDirectory(box);
                var live = Path.Combine(box, "vivo.yaml"); var vault = Path.Combine(box, "cuentas");
                Func<string, string> riot = who => "psl:\n  id_token: \"aa." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"sub\":\"" + who + "\",\"acct\":{\"game_name\":\"Señor " + who + "\"}}")).TrimEnd((char)61).Replace((char)43, (char)45).Replace((char)47, (char)95) + ".bb\"\n";
                File.WriteAllText(live, riot("a"));
                RiotAccounts.Swap(live, vault, "");
                test("Riot queda sin sesión y la guarda", !File.Exists(live) && RiotAccounts.List(live, vault).Count == 1);
                File.WriteAllText(live, riot("b"));
                RiotAccounts.Swap(live, vault, "a");
                var both = RiotAccounts.List(live, vault);
                test("cambiar de cuenta de Riot", File.ReadAllText(live) == riot("a") && both.Count == 2 && both[0].Name == "Señor a" && both[0].Current && !both[1].Current);
                bool refused = false;
                try { RiotAccounts.Swap(live, vault, "nadie"); } catch (IOException) { refused = true; }
                test("una cuenta que falta no borra la actual", refused && File.ReadAllText(live) == riot("a"));
                File.WriteAllText(live, "id_token: formato nuevo");
                refused = false;
                try { RiotAccounts.Swap(live, vault, "b"); } catch (InvalidOperationException) { refused = true; }
                test("una sesión de Riot irreconocible no se toca", refused && File.ReadAllText(live) == "id_token: formato nuevo");
                test("sesiones cifradas", !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(vault, "a.riot"))).Contains("id_token"));
            }
            finally { Directory.Delete(box, true); }

            var realFile = UserData.PathName; var elevate = Tweak.Elevate;
            Guid mine0 = Guid.NewGuid(), other = Guid.NewGuid(), plan = mine0; bool works = true; string noted = null;
            Session.ReadPlan = () => plan;
            Session.WritePlan = p => { noted = UserData.Load().RestorePlan; if (works) plan = p; return works; };
            Directory.CreateDirectory(box);
            try
            {
                UserData.PathName = Path.Combine(box, "datos.json");
                var d = new UserData();
                Session.RaisePlan(d);
                test("el plan se anota antes de cambiarlo", plan == Session.HighPerformancePlan && noted == mine0.ToString());
                Session.LowerPlan(d);
                test("el plan vuelve al terminar", plan == mine0 && d.RestorePlan == null);
                Session.RaisePlan(d); plan = other; Session.LowerPlan(d);
                test("se respeta un plan cambiado a mitad de partida", plan == other && d.RestorePlan == null);
                plan = mine0; Session.RaisePlan(d); works = false; Session.LowerPlan(d);
                test("si no puede volver, no olvida el plan", d.RestorePlan == mine0.ToString());
                works = true; Session.LowerPlan(d); works = false; Session.RaisePlan(d);
                test("si Windows no tiene ese plan, no queda nada pendiente", plan == mine0 && d.RestorePlan == null);
                d.Tweaks["x"] = new List<string> { "d:7" }; d.Save(); d.Save();
                File.WriteAllText(UserData.PathName, "{roto");
                test("un datos.json dañado no pierde las copias", UserData.Load().Tweaks["x"][0] == "d:7");

                // Un ajuste de administrador que Windows ya deshizo en parte. La clave no existe y Elevate no hace nada.
                var half = new Tweak { Id = "x", Values = new[] { new RegValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Arcalto.Prueba", "a", 0, null) } };
                var one = new List<Tweak> { half };
                Action<bool> change = on => { try { Tweak.Change(d, one, on); } catch (OperationCanceledException) { } };
                Tweak.Elevate = (file, args) => { throw new OperationCanceledException(); };
                change(false);
                bool kept = d.Tweaks.ContainsKey("x");
                change(true);
                test("cancelar el permiso no pierde el valor anterior", kept && d.Tweaks["x"][0] == "d:7" && UserData.Load().Tweaks["x"][0] == "d:7");
                Tweak.Elevate = (file, args) => { };
                change(false);
                test("al revertir se olvida la copia", !d.Tweaks.ContainsKey("x"));
                Tweak.Elevate = (file, args) => { throw new OperationCanceledException(); };
                change(true);
                test("cancelar al activar no deja nada anotado", !d.Tweaks.ContainsKey("x"));
            }
            finally { UserData.PathName = realFile; Tweak.Elevate = elevate; Session.ReadPlan = Native.ActivePlan; Session.WritePlan = Native.SetPlan; Directory.Delete(box, true); }

            var today = new DateTime(2026, 6, 1);
            var weak = new PcInfo { Cpu = "Intel(R) Core(TM) i5-7400 CPU @ 3.00GHz", Threads = 4, Gpu = "NVIDIA GeForce GTX 1050", Vram = 2, DriverDate = today.AddYears(-3), TotalRam = 7.9, FreeRam = 2, WindowsGameMode = false, Recording = true };
            weak.Ram.Add(new RamModule { GB = 8, Rated = 2133, Speed = 2133, Type = 26, Form = 8, Part = "CMK8GX4M1B3200C16" });
            weak.Screens.Add(new ScreenInfo { Width = 1920, Height = 1080, Hz = 60, MaxHz = 144, Adapter = "Intel(R) HD Graphics 630" });
            weak.Disks.Add(new DiskInfo { Letter = "Z", Total = 1000, Free = 30, Slow = true, Games = { g } });
            var bad = Analyzer.Judge(weak, today);
            test("un PC flojo recibe avisos", bad.Count(f => f.Kind == Advice.Fix) == 8 && bad.Count(f => f.Kind == Advice.Consider) == 2 && bad.Count(f => f.Kind == Advice.Hardware) == 4);
            test("la RAM va primero", bad.First(f => f.Kind == Advice.Hardware).Title == "Tienes 8 GB de RAM" && bad.Any(f => f.Title == "Tu RAM va a 2133 MT/s y es de 3200"));
            var strong = new PcInfo { Cpu = "AMD Ryzen 7 7800X3D 8-Core Processor", Threads = 16, Gpu = "NVIDIA GeForce RTX 4070", Vram = 12, DriverDate = today.AddMonths(-2), TotalRam = 31.8, FreeRam = 20, PowerReady = true };
            foreach (var c in new[] { "A", "B" }) strong.Ram.Add(new RamModule { GB = 16, Rated = 6000, Speed = 6000, Type = 34, Form = 8, Slot = "DIMM 1 P0 CHANNEL " + c });
            strong.Screens.Add(new ScreenInfo { Width = 2560, Height = 1440, Hz = 165, MaxHz = 165, Adapter = strong.Gpu });
            strong.Disks.Add(new DiskInfo { Letter = "Z", Total = 1000, Free = 500, Slow = false, Games = { g } });
            test("un PC bueno no recibe avisos", Analyzer.Judge(strong, today).All(f => f.Kind == Advice.Good));
            test("generación del procesador", Analyzer.IsOldCpu("AMD Ryzen 5 2600 Six-Core Processor") && !Analyzer.IsOldCpu("AMD Ryzen 5 5600GT with Radeon Graphics") && !Analyzer.IsOldCpu("Intel(R) Core(TM) i7-1065G7 CPU") && !Analyzer.IsOldCpu("12th Gen Intel(R) Core(TM) i5-12400F"));
            const string master = "#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=1280x720,AUDIO=\"a\"\nhd.m3u8\n#EXT-X-STREAM-INF:RESOLUTION=3840x2160\nuhd.m3u8\n#EXT-X-STREAM-INF:RESOLUTION=1920x1080\nfhd.m3u8\n";
            test("tráiler en 1080p como mucho", Trailers.Best(master) == "fhd.m3u8" && Trailers.Best("#EXTM3U") == null);
            bool broken = false;
            try { Mp4.Join(new[] { new byte[] { 0, 0, 0, 99, 102, 116, 121, 112 } }, new byte[0][], Stream.Null); } catch (InvalidDataException) { broken = true; }
            test("un video dañado se rechaza", broken);
            test("los sonidos empiezan y acaban en silencio y sin saturar", Sounds.Names.All(n =>
            {
                var b = Sounds.Wave(n);
                var v = Enumerable.Range(0, (b.Length - 44) / 2).Select(i => Math.Abs((int)BitConverter.ToInt16(b, 44 + i * 2))).ToList();
                return v[0] < 50 && v[v.Count - 1] < 50 && v.Max() > 1500 && v.Max() < 28000;
            }));
            test("gráfica integrada", Analyzer.IsIntegrated("AMD Radeon(TM) Graphics") && Analyzer.IsIntegrated("Intel(R) UHD Graphics 770") && !Analyzer.IsIntegrated("AMD Radeon RX 6600") && !Analyzer.IsIntegrated("Intel(R) Arc(TM) A750 Graphics"));

            const string temp = @"Software\Arcalto.Prueba", key = @"HKEY_CURRENT_USER\" + temp;
            try
            {
                Registry.SetValue(key, "a", 7);
                Registry.SetValue(key, "c", "texto");
                var tweak = new Tweak { Id = "prueba", Values = new[] { new RegValue(key, "a", 0, 1), new RegValue(key, "b", 1, null), new RegValue(key, "c", "0", "1") } };
                var json = new System.Web.Script.Serialization.JavaScriptSerializer();
                var backup = json.Deserialize<List<string>>(json.Serialize(tweak.Capture()));
                bool before = tweak.IsOn;
                tweak.Set(true, null);
                test("ajuste aplicado", !before && tweak.IsOn);
                tweak.Set(false, backup);
                test("ajuste restaurado a lo anterior", 7.Equals(tweak.Values[0].Read()) && tweak.Values[1].Read() == null && "texto".Equals(tweak.Values[2].Read()));
                tweak.Set(true, null); tweak.Set(false, null);
                test("sin copia vuelve a lo de Windows", 1.Equals(tweak.Values[0].Read()) && tweak.Values[1].Read() == null && "1".Equals(tweak.Values[2].Read()));
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(temp, false); }
            var old = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<UserData>("{\"GameMode\":true,\"CloseApps\":[\"x\"]}");
            test("de serie no cierra apps", !old.CloseOthers && old.HighPerformance && old.SimpleBoost);
            test("cada ajuste dice qué cuesta y vuelve a existir", Tweak.All.All(t => t.Title != null && (t.Repair || t.Detail != null && t.Cost != null && t.Group != null)) && Tweak.All.All(t => t.Values.All(v => !v.On.Equals(v.Default))));
            test("el análisis separa lo que hace Arcalto", bad.Where(f => f.ByArcalto).Select(f => f.Do).OrderBy(d => d).SequenceEqual(new[] { "close", "gamemode", "power", "recording", "space", "space" }));
            test("moverse por filas en la biblioteca", Shell.Below(1, 8, 5, true) == 6 && Shell.Below(4, 8, 5, true) == 7 && Shell.Below(6, 8, 5, true) == 6 && Shell.Below(6, 8, 5, false) == 1 && Shell.Below(2, 8, 5, false) == 2 && Shell.Below(-1, 0, 5, true) == -1);
            test("el stick en diagonal usa solo el eje dominante", Native.Stick(0, 30000) == 1 && Native.Stick(0, -32768) == 2 && Native.Stick(-32768, 0) == 4 && Native.Stick(30000, 0) == 8
                && Native.Stick(20000, 25000) == 1 && Native.Stick(25000, 20000) == 8 && Native.Stick(-25000, -20000) == 4 && Native.Stick(22000, 22000) == 8 && Native.Stick(17000, -17000) == 0);
            test("ajustes sin id repetido", Tweak.All.Select(t => t.Id).Distinct().Count() == Tweak.All.Length);
            test("proceso elevado rechaza lo desconocido", Tweak.RunElevated("on", "inventado") == 1 && Tweak.RunElevated("on", "bing") == 1);
            foreach (var t in Tweak.All) lines.Add("ajuste " + t.Id + ": " + (t.IsOn ? "puesto" : "sin poner"));

            var library = Finder.Scan(UserData.Load());
            bool whole;
            var again = Finder.Detect(UserData.Load(), out whole);
            test("buscar otra vez no ve cambios donde no los hay", !whole || Finder.Same(again, library));
            test("se nota un juego nuevo", !Finder.Same(again.Concat(new[] { new Game { Id = "nuevo", Dir = "Z" } }).ToList(), library));
            var mine = Analyzer.Read(library, UserData.Load());
            test("se leen todas las piezas", mine.Unread.Count == 0);
            foreach (var f in Analyzer.Judge(mine, DateTime.Now)) lines.Add("análisis " + f.Kind + ": " + f.Title + " | " + f.Detail + " | " + f.Button);
            foreach (var x in library)
                lines.Add(string.Join(" | ", x.Name, x.Source, x.Dir, x.File + " " + x.Args, "portada " + (x.Cover != null), "fondo " + (x.HeroPath != null),
                    "icono " + (x.Icon != null), Text.Duration(x.Minutes), Text.When(x.LastPlayed, DateTime.Now), Text.Size(x.Size), x.Pending ? "pendiente" : "listo"));
            File.WriteAllLines(report, lines);
            return failed;
        }
    }
}
