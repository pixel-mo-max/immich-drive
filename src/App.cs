// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ImmichDrive
{
    class App : Application
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

        public Settings Settings { get; private set; }
        public SyncEngine Engine { get; private set; }
        public bool Quitting { get; private set; }
        ImmichClient client;
        MainWindow window;
        Forms.NotifyIcon tray;
        Forms.ToolStripMenuItem pauseItem, statusItem;
        bool hintShown;

        [STAThread]
        static void Main(string[] args)
        {
            int data = Array.IndexOf(args, "--data");           // réglages dans un autre dossier (essais)
            if (data >= 0 && data + 1 < args.Length) Settings.Dir = Path.GetFullPath(args[data + 1]);
            string suffix = data >= 0 ? "-" + (uint)Settings.Dir.ToLowerInvariant().GetHashCode() : "";

            bool first;
            using (var single = new Mutex(true, "ImmichDrive-instance" + suffix, out first))
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "ImmichDrive-show" + suffix))
            {
                if (!first) { show.Set(); return; }
                Cloud.Init();
                ServicePointManager.DefaultConnectionLimit = 24;
                var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Write(L.T("Arrêt imprévu : ", "Unexpected stop: ") + e.ExceptionObject);
                app.DispatcherUnhandledException += (s, e) => { Log.Write(L.T("Interface : ", "Interface: ") + e.Exception); e.Handled = true; };
                app.Startup += (s, e) => app.Begin(args.Contains("--background"));
                ThreadPool.RegisterWaitForSingleObject(show, (s, t) => app.Dispatcher.BeginInvoke(new Action(app.ShowWindow)), null, -1, false);
                app.Run();
                GC.KeepAlive(single);
            }
        }

        void Begin(bool background)
        {
            Settings = Settings.Load();
            L.Set(Settings.Language);
            window = new MainWindow(this);
            tray = new Forms.NotifyIcon { Text = "Immich Drive", ContextMenuStrip = BuildMenu(), Visible = true };
            SetTrayIcon(EngineStatus.Paused);
            tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };

            if (Settings.FirstUse == default(DateTime)) { Settings.FirstUse = DateTime.UtcNow; Settings.Save(); }
            if (Settings.ServerUrl != null && Settings.GetApiKey() != null) StartEngine();
            window.ShowView();
            if (!background || Engine == null) ShowWindow();
            // Jamais au démarrage de Windows : seulement quand l'utilisateur ouvre lui-même l'application.
            if (!background && Engine != null && About.ShouldOffer(Settings))
            {
                Settings.CoffeeOffered = true;
                Settings.Save();
                About.Show(window.Window);
            }
        }

        Forms.ContextMenuStrip BuildMenu()
        {
            var menu = new Forms.ContextMenuStrip();
            statusItem = new Forms.ToolStripMenuItem("Immich Drive") { Enabled = false };
            menu.Items.Add(statusItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(L.T("Ouvrir le dossier Immich", "Open the Immich folder"), null, (s, e) => OpenFolder());
            menu.Items.Add(L.T("Albums et réglages", "Albums and settings"), null, (s, e) => ShowWindow());
            menu.Items.Add(L.T("Synchroniser maintenant", "Sync now"), null, (s, e) => SyncNow());
            pauseItem = new Forms.ToolStripMenuItem("Pause", null, (s, e) => TogglePause());
            menu.Items.Add(pauseItem);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add(L.T("À propos", "About"), null, (s, e) => About.Show(window.Window));
            menu.Items.Add(L.T("Quitter", "Quit"), null, (s, e) => Quit());
            return menu;
        }

        /// <summary>Change la langue sans redémarrer : la fenêtre et le menu sont reconstruits, la synchronisation continue.</summary>
        public void SetLanguage(string language)
        {
            Settings.Language = language;
            Settings.Save();
            L.Set(language);
            MainWindow old = window;
            window = new MainWindow(this);
            window.TakeOver(old);
            Forms.ContextMenuStrip oldMenu = tray.ContextMenuStrip;
            tray.ContextMenuStrip = BuildMenu();
            oldMenu.Dispose();
            OnChanged();
            if (Engine != null) Engine.SyncNow();       // refait les textes d'état dans la nouvelle langue
        }

        public void StartEngine()
        {
            client = new ImmichClient(Settings.ServerUrl, Settings.GetApiKey());
            Engine = new SyncEngine(Settings, client);
            Engine.Changed += () => Dispatcher.BeginInvoke(new Action(OnChanged));
            Engine.Activity += (text, error) => Dispatcher.BeginInvoke(new Action(() => window.AddActivity(text, error)));
            Engine.ConfirmRemovals = (album, count) => Dispatcher.InvokeAsync(() => window.AskRemovals(album, count)).Task;
            Engine.Start();
        }

        void OnChanged()
        {
            if (Engine == null || Quitting) return;
            string text = Engine.StatusText;
            statusItem.Text = text.Length > 70 ? text.Substring(0, 70) + "..." : text;
            pauseItem.Text = Settings.Paused ? L.T("Reprendre", "Resume") : "Pause";
            tray.Text = text.Length > 45 ? "Immich Drive - " + text.Substring(0, 45) + "..." : "Immich Drive - " + text;
            SetTrayIcon(Engine.Status);
            window.Refresh();
        }

        public static Color StatusColor(EngineStatus s)
        {
            switch (s)
            {
                case EngineStatus.Idle: return Color.FromRgb(0x2E, 0x8B, 0x57);
                case EngineStatus.Syncing: return Color.FromRgb(0x2B, 0x5F, 0xC1);
                case EngineStatus.Error: return Color.FromRgb(0xB3, 0x26, 0x1E);
                default: return Color.FromRgb(0x8A, 0x93, 0xA0);
            }
        }

        EngineStatus? iconStatus;

        /// <summary>L'icône de l'application avec une pastille de couleur selon l'état.</summary>
        void SetTrayIcon(EngineStatus status)
        {
            if (iconStatus == status) return;
            iconStatus = status;
            using (Stream s = typeof(App).Assembly.GetManifestResourceStream("app.ico"))
            using (var icon = new System.Drawing.Icon(s, 32, 32))
            using (var bmp = icon.ToBitmap())
            {
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    Color c = StatusColor(status);
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillEllipse(System.Drawing.Brushes.White, 16, 16, 16, 16);
                    using (var b = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(c.R, c.G, c.B))) g.FillEllipse(b, 18, 18, 12, 12);
                }
                IntPtr handle = bmp.GetHicon();
                System.Drawing.Icon old = tray.Icon;
                tray.Icon = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone();
                DestroyIcon(handle);
                if (old != null) old.Dispose();
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr handle);

        public void ShowWindow()
        {
            window.Window.Show();
            if (window.Window.WindowState == WindowState.Minimized) window.Window.WindowState = WindowState.Normal;
            window.Window.Activate();
        }

        public void NotifyStillRunning()
        {
            if (hintShown || Engine == null) return;
            hintShown = true;
            tray.ShowBalloonTip(4000, "Immich Drive", L.T("La synchronisation continue en arrière-plan.", "Syncing continues in the background."), Forms.ToolTipIcon.Info);
        }

        void OpenFolder()
        {
            if (Directory.Exists(Settings.MainFolder)) System.Diagnostics.Process.Start("explorer.exe", "\"" + Settings.MainFolder + "\"");
            else ShowWindow();
        }

        public void SyncNow()
        {
            if (Engine == null) { ShowWindow(); return; }
            if (Settings.Paused) TogglePause(); else Engine.SyncNow();
        }

        public void TogglePause()
        {
            if (Engine == null) return;
            Settings.Paused = !Settings.Paused;
            Settings.Save();
            Engine.SyncNow();
        }

        public async Task Disconnect()
        {
            foreach (AlbumLink l in Settings.Albums.ToList()) await Engine.Unlink(l.AlbumId);
            StopEngine();
            Settings.SetApiKey(null);
            Settings.Save();
        }

        void StopEngine()
        {
            if (Engine != null) Engine.Dispose();
            if (client != null) client.Dispose();
            Engine = null;
            client = null;
        }

        void Quit()
        {
            Quitting = true;
            tray.Visible = false;
            StopEngine();
            tray.Dispose();
            Shutdown();
        }

        // ---------- démarrage avec Windows ----------

        public bool GetStartup()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("ImmichDrive") != null;
        }

        public void SetStartup(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                if (on) k.SetValue("ImmichDrive", "\"" + System.Reflection.Assembly.GetEntryAssembly().Location + "\" --background");
                else k.DeleteValue("ImmichDrive", false);
        }
    }
}
