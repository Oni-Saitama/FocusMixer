using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;

namespace FocusMixer.Ui
{
    /// <summary>
    /// The WinUI application. It runs for as long as the mixer runs (mostly with no window, in the tray);
    /// the window is created when it is first opened and hidden when it is closed.
    /// </summary>
    public partial class XamlApp : Application
    {
        readonly bool trayOnly, updated;
        internal Host Host;
        MainWindow window;

        public XamlApp(bool trayOnly, bool updated)
        {
            this.trayOnly = trayOnly;
            this.updated = updated;
            InitializeComponent();
            // closing the window must not end the program: it keeps running in the tray
            DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
            UnhandledException += (s, e) => { Program.Log(e.Message + " | " + e.Exception); e.Handled = true; };
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            try
            {
                // not in the constructor: Resources is not ready there yet
                Theme.Register(Resources);
                Host = new Host(trayOnly, updated, ShowWindow, Exit);
                Host.WindowOpen = () => window != null && window.AppWindow.IsVisible;
                if (!trayOnly && Host.Cfg.OpenOnStart) ShowWindow();
                else TrimMemory(10000); // after the update check
            }
            catch (Exception ex) { Program.Log("Start: " + ex); throw; }
        }

        public void ShowWindow()
        {
            if (window == null) Track(new MainWindow(Host));
            window.Present();
        }

        /// <summary>Without a window most of the memory is not needed: give it back to Windows.</summary>
        internal async void TrimMemory(int delayMs)
        {
            await Task.Delay(delayMs);
            if (Host.WindowOpen()) return;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            Native.EmptyWorkingSet(Native.GetCurrentProcess());
        }

        void Track(MainWindow w)
        {
            window = w;
            w.Closed += (s, e) => { if (window == w) window = null; };
        }

        /// <summary>After a language change the window is built again; the new one takes the old one's place.</summary>
        internal void Replace(MainWindow old, MainWindow next)
        {
            Track(next);
            next.Present();
            old.Close();
        }
    }
}
