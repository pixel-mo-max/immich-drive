// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace ImmichDrive
{
    /// <summary>Fenêtre unique : connexion, puis albums, activité et réglages.</summary>
    class MainWindow
    {
        readonly App app;
        public readonly Window Window;
        readonly FrameworkElement connectView, mainView;
        readonly TextBox urlBox, mainFolderBox, filterBox;
        readonly PasswordBox keyBox;
        readonly TextBlock connectError, statusLabel, serverLabel, emptyLabel, folderLabel;
        readonly Button connectButton, pauseButton;
        readonly StackPanel albumList;
        readonly ListBox activityList;
        readonly CheckBox startupCheck, deleteCheck, freeCheck;
        readonly ComboBox languageBox;
        readonly System.Windows.Shapes.Ellipse statusDot;
        string shown;        // évite de reconstruire la liste quand rien n'a changé
        bool loading, replaced;
        static readonly string[] Languages = { null, "fr", "en" };

        T Find<T>(string name) where T : class { return (T)Window.FindName(name); }

        public MainWindow(App app)
        {
            this.app = app;
            using (Stream s = typeof(MainWindow).Assembly.GetManifestResourceStream("MainWindow.xaml")) using (var reader = new StreamReader(s)) Window = (Window)XamlReader.Parse(L.Xaml(reader.ReadToEnd()));
            using (Stream s = typeof(MainWindow).Assembly.GetManifestResourceStream("app.ico"))
                Window.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);

            connectView = Find<FrameworkElement>("ConnectView");
            mainView = Find<FrameworkElement>("MainView");
            urlBox = Find<TextBox>("UrlBox");
            keyBox = Find<PasswordBox>("KeyBox");
            mainFolderBox = Find<TextBox>("MainFolderBox");
            filterBox = Find<TextBox>("FilterBox");
            connectError = Find<TextBlock>("ConnectError");
            statusLabel = Find<TextBlock>("StatusLabel");
            serverLabel = Find<TextBlock>("ServerLabel");
            emptyLabel = Find<TextBlock>("EmptyLabel");
            folderLabel = Find<TextBlock>("FolderLabel");
            connectButton = Find<Button>("ConnectButton");
            pauseButton = Find<Button>("PauseButton");
            albumList = Find<StackPanel>("AlbumList");
            activityList = Find<ListBox>("ActivityList");
            startupCheck = Find<CheckBox>("StartupCheck");
            deleteCheck = Find<CheckBox>("DeleteCheck");
            freeCheck = Find<CheckBox>("FreeCheck");
            languageBox = Find<ComboBox>("LanguageBox");
            statusDot = Find<System.Windows.Shapes.Ellipse>("StatusDot");

            // Fermer la fenêtre laisse la synchronisation tourner, comme les autres clients cloud.
            Window.Closing += (s, e) => { if (!app.Quitting && !replaced) { e.Cancel = true; Window.Hide(); app.NotifyStillRunning(); } };
            connectButton.Click += Connect;
            Find<Button>("MainFolderButton").Click += (s, e) =>
            {
                string p = PickFolder(L.T("Dossier qui contiendra vos albums", "Folder that will contain your albums"), mainFolderBox.Text);
                if (p != null) mainFolderBox.Text = p;
            };
            Find<Button>("SyncButton").Click += (s, e) => app.SyncNow();
            pauseButton.Click += (s, e) => app.TogglePause();
            filterBox.TextChanged += (s, e) => Refresh();
            languageBox.SelectedIndex = Math.Max(0, Array.IndexOf(Languages, app.Settings.Language));
            // Après la fin de l'événement : la fenêtre qui contient la liste va être remplacée.
            languageBox.SelectionChanged += (s, e) => Window.Dispatcher.BeginInvoke(new Action(() => app.SetLanguage(Languages[languageBox.SelectedIndex])));
            OnToggle(startupCheck, () => app.SetStartup(startupCheck.IsChecked == true));
            OnToggle(deleteCheck, SaveOptions);
            OnToggle(freeCheck, SaveOptions);
            Find<Button>("LogButton").Click += (s, e) => { if (File.Exists(Log.FilePath)) Process.Start("notepad.exe", "\"" + Log.FilePath + "\""); };
            Find<Button>("AboutButton").Click += (s, e) => About.Show(Window);
            Find<Button>("DisconnectButton").Click += Disconnect;
        }

        /// <summary>Checked/Unchecked plutôt que Click : les lecteurs d'écran basculent les cases sans « cliquer ».</summary>
        void OnToggle(CheckBox box, Action action)
        {
            RoutedEventHandler h = (s, e) => { if (!loading) action(); };
            box.Checked += h;
            box.Unchecked += h;
        }

        void SetQuietly(CheckBox box, bool value)
        {
            bool before = loading;
            loading = true;
            box.IsChecked = value;
            loading = before;
        }

        /// <summary>Prend la place d'une fenêtre dans une autre langue : même position, même onglet, même activité.</summary>
        public void TakeOver(MainWindow old)
        {
            ShowView();
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Rect r = old.Window.RestoreBounds;
            Window.Left = r.Left; Window.Top = r.Top; Window.Width = r.Width; Window.Height = r.Height;
            Window.WindowState = old.Window.WindowState;
            Find<TabControl>("Tabs").SelectedIndex = old.Find<TabControl>("Tabs").SelectedIndex;
            List<object> lines = old.activityList.Items.Cast<object>().ToList();
            old.activityList.Items.Clear();
            foreach (object line in lines) activityList.Items.Add(line);
            Window.Show();
            old.replaced = true;
            old.Window.Close();
            languageBox.Focus();
        }

        public void ShowView()
        {
            bool connected = app.Engine != null;
            connectView.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
            mainView.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            shown = null;
            if (!connected)
            {
                urlBox.Text = app.Settings.ServerUrl == null ? "" : app.Settings.ServerUrl.Substring(0, app.Settings.ServerUrl.Length - "/api".Length);
                mainFolderBox.Text = app.Settings.MainFolder;
                return;
            }
            SetQuietly(startupCheck, app.GetStartup());
            SetQuietly(deleteCheck, app.Settings.PropagateDeletes);
            SetQuietly(freeCheck, app.Settings.FreeAfterUpload);
            serverLabel.Text = app.Settings.ServerUrl.Substring(0, app.Settings.ServerUrl.Length - "/api".Length);
            folderLabel.Text = L.T("Dossier principal : ", "Main folder: ") + app.Settings.MainFolder;
            Refresh();
        }

        void SaveOptions()
        {
            app.Settings.PropagateDeletes = deleteCheck.IsChecked == true;
            app.Settings.FreeAfterUpload = freeCheck.IsChecked == true;
            app.Settings.Save();
        }

        async void Connect(object sender, RoutedEventArgs e)
        {
            connectError.Visibility = Visibility.Collapsed;
            connectButton.IsEnabled = false;
            connectButton.Content = L.T("Connexion...", "Connecting...");
            string error = null;
            try
            {
                string key = keyBox.Password.Trim();
                if (key.Length == 0) throw new ApiException(0, L.T("Indiquez la clé API.", "Enter the API key."));
                string folder = mainFolderBox.Text;
                string drive = Path.GetPathRoot(folder);
                if (drive.StartsWith(@"\\") || new DriveInfo(drive).DriveFormat != "NTFS") throw new ApiException(0, L.T("Le dossier principal doit être sur un disque local au format NTFS.", "The main folder must be on a local NTFS drive."));
                if (folder.TrimEnd('\\').Length <= 2) throw new ApiException(0, L.T("Choisissez un dossier, pas la racine d'un disque.", "Choose a folder, not the root of a drive."));
                if (Cloud.IsInSyncRoot(folder) && folder != app.Settings.MainFolder) throw new ApiException(0, L.T("Ce dossier est déjà géré par un autre client cloud (OneDrive, Nextcloud...).", "This folder is already managed by another cloud client (OneDrive, Nextcloud...)."));

                string url = await ImmichClient.ResolveUrl(urlBox.Text);
                if (url.StartsWith("http://") && !IsLocal(new Uri(url)) && MessageBox.Show(Window,
                    L.T("Cette connexion n'est pas chiffrée (http) : la clé API et les photos circuleront en clair. Continuer ?", "This connection is not encrypted (http): the API key and your photos will travel in plain text. Continue?"),
                    "Immich Drive", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
                List<string> missing;
                using (var client = new ImmichClient(url, key)) missing = await client.CheckKey(CancellationToken.None);
                if (missing.Count > 0) MessageBox.Show(Window,
                    L.T("Connexion réussie, mais il manque des permissions à cette clé API :\n\n", "Connected, but this API key lacks some permissions:\n\n") + string.Join("\n", missing) +
                    L.T("\n\nLes actions correspondantes échoueront. Vous pouvez modifier la clé dans Immich.", "\n\nThe matching actions will fail. You can edit the key in Immich."), "Immich Drive", MessageBoxButton.OK, MessageBoxImage.Warning);
                app.Settings.ServerUrl = url;
                app.Settings.MainFolder = folder;
                app.Settings.SetApiKey(key);
                app.Settings.Save();
                keyBox.Clear();
                app.StartEngine();
                ShowView();
            }
            catch (Exception ex) { error = ImmichClient.Deepest(ex); Log.Write(L.T("Connexion : ", "Connection: ") + ex); }
            finally
            {
                connectButton.IsEnabled = true;
                connectButton.Content = L.T("Se connecter", "Connect");
            }
            if (error != null) { connectError.Text = error; connectError.Visibility = Visibility.Visible; }
        }

        /// <summary>Réseau local ou adresse privée : http y est l'usage courant.</summary>
        static bool IsLocal(Uri u)
        {
            System.Net.IPAddress ip;
            if (!System.Net.IPAddress.TryParse(u.Host.Trim('[', ']'), out ip)) return u.Host.IndexOf('.') < 0 || u.Host.EndsWith(".local") || u.Host.EndsWith(".lan");
            if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal) return true;
            byte[] b = ip.GetAddressBytes();
            return b.Length == 4 ? b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] < 32) || (b[0] == 192 && b[1] == 168) || (b[0] == 100 && b[1] >= 64 && b[1] < 128)
                                 : (b[0] & 0xFE) == 0xFC;
        }

        async void Disconnect(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show(Window, L.T("Se déconnecter arrête la synchronisation de tous les albums.\n\nLes fichiers virtuels disparaîtront de ce PC, les fichiers déjà téléchargés resteront. Rien n'est supprimé sur Immich.", "Disconnecting stops syncing all albums.\n\nVirtual files will disappear from this PC; files already downloaded will stay. Nothing is deleted in Immich."),
                L.T("Se déconnecter", "Disconnect"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            mainView.IsEnabled = false;
            try { await app.Disconnect(); }
            catch (Exception ex) { Error(ex); }
            mainView.IsEnabled = true;
            ShowView();
        }

        void Error(Exception ex)
        {
            Log.Write(ex.ToString());
            MessageBox.Show(Window, ImmichClient.Deepest(ex), "Immich Drive", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        static string PickFolder(string title, string start)
        {
            using (var d = new Forms.FolderBrowserDialog { Description = title, SelectedPath = start ?? "", ShowNewFolderButton = true })
                return d.ShowDialog() == Forms.DialogResult.OK ? d.SelectedPath : null;
        }

        public void AddActivity(string text, bool error)
        {
            activityList.Items.Insert(0, new TextBlock
            {
                Text = DateTime.Now.ToString("HH:mm") + "   " + text,
                TextWrapping = TextWrapping.Wrap,
                Foreground = error ? new SolidColorBrush(Color.FromRgb(0xB3, 0x26, 0x1E)) : Brushes.Black,
                Margin = new Thickness(4, 3, 4, 3)
            });
            while (activityList.Items.Count > 200) activityList.Items.RemoveAt(200);
        }

        // ---------- liste des albums ----------

        public void Refresh()
        {
            SyncEngine engine = app.Engine;
            if (engine == null) return;
            statusLabel.Text = engine.StatusText;
            statusLabel.ToolTip = engine.StatusText;
            statusDot.Fill = new SolidColorBrush(App.StatusColor(engine.Status));
            pauseButton.Content = app.Settings.Paused ? L.T("Reprendre", "Resume") : "Pause";

            string filter = filterBox.Text.Trim();
            List<RemoteAlbum> albums = engine.RemoteAlbums
                .Where(a => filter.Length == 0 || a.Name.IndexOf(filter, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            List<AlbumLink> links = app.Settings.Albums.ToList();
            emptyLabel.Text = albums.Count > 0 ? "" : filter.Length > 0 ? L.T("Aucun album ne correspond à ce filtre.", "No album matches this filter.")
                : engine.Status == EngineStatus.Syncing || engine.RemoteAlbums.Count == 0 && engine.Status != EngineStatus.Idle ? L.T("Chargement des albums...", "Loading albums...") : L.T("Aucun album sur ce serveur. Créez-en un dans Immich, il apparaîtra ici.", "No albums on this server. Create one in Immich and it will appear here.");

            string signature = string.Join("\n", albums.Select(a =>
            {
                AlbumLink l = links.FirstOrDefault(x => x.AlbumId == a.Id);
                return a.Id + a.Name + a.Count + (l == null ? "" : l.LocalPath + Describe(a, l));
            }));
            if (signature == shown) return;
            shown = signature;
            loading = true;
            albumList.Children.Clear();
            foreach (RemoteAlbum a in albums) albumList.Children.Add(Row(a, links.FirstOrDefault(l => l.AlbumId == a.Id)));
            loading = false;
        }

        string Describe(RemoteAlbum a, AlbumLink link)
        {
            AlbumStatus s = app.Engine.GetStatus(a.Id);
            if (link == null) return L.T(a.Count + (a.Count > 1 ? " éléments" : " élément"), a.Count + (a.Count == 1 ? " item" : " items"));
            if (s == null) return app.Settings.Paused ? L.T("En pause", "Paused") : L.T("Préparation...", "Preparing...");
            if (s.Message != null) return s.Message;
            return L.T(s.Total + (s.Total > 1 ? " fichiers" : " fichier") + ", dont " + s.OnDevice + " sur cet appareil", s.Total + (s.Total == 1 ? " file, " : " files, ") + s.OnDevice + " on this device");
        }

        UIElement Row(RemoteAlbum album, AlbumLink link)
        {
            var row = new DockPanel { Margin = new Thickness(14, 10, 10, 10) };
            var check = new CheckBox { IsChecked = link != null, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            AutomationProperties.SetName(check, L.T("Synchroniser " + album.Name, "Sync " + album.Name));
            OnToggle(check, () => Toggle(album, check));
            DockPanel.SetDock(check, Dock.Left);
            row.Children.Add(check);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            if (link == null)
            {
                var custom = new Button { Content = L.T("Choisir un dossier...", "Choose a folder..."), FontSize = 12, Padding = new Thickness(10, 5, 10, 5) };
                custom.Click += (s, e) => LinkTo(album);
                buttons.Children.Add(custom);
            }
            else
            {
                var open = new Button { Content = L.T("Ouvrir", "Open"), FontSize = 12, Padding = new Thickness(10, 5, 10, 5) };
                open.Click += (s, e) => { if (Directory.Exists(link.LocalPath)) Process.Start("explorer.exe", "\"" + link.LocalPath + "\""); };
                buttons.Children.Add(open);
                var menu = new ContextMenu();
                Action<string, bool> item = (text, pin) =>
                {
                    var m = new MenuItem { Header = text };
                    m.Click += async (s, e) => { try { await app.Engine.SetAlbumPinned(album.Id, pin); } catch (Exception ex) { Error(ex); } };
                    menu.Items.Add(m);
                };
                item(L.T("Libérer l'espace (tout rendre virtuel)", "Free up space (make everything virtual)"), false);
                item(L.T("Toujours conserver sur cet appareil", "Always keep on this device"), true);
                var more = new Button { Content = L.T("Espace disque", "Disk space"), FontSize = 12, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 0, 0, 0), ContextMenu = menu };
                more.Click += (s, e) => { menu.PlacementTarget = more; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true; };
                buttons.Children.Add(more);
            }

            AlbumStatus st = app.Engine.GetStatus(album.Id);
            bool bad = link != null && st != null && st.Errors > 0;
            var muted = new SolidColorBrush(Color.FromRgb(0x5C, 0x64, 0x70));
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            texts.Children.Add(new TextBlock { Text = album.Name, FontWeight = link != null ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis });
            string detail = Describe(album, link);
            texts.Children.Add(new TextBlock { Text = detail, ToolTip = detail, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = bad ? new SolidColorBrush(Color.FromRgb(0xB3, 0x26, 0x1E)) : muted });
            if (link != null) texts.Children.Add(new TextBlock { Text = link.LocalPath, ToolTip = link.LocalPath, FontSize = 12, Foreground = muted, TextTrimming = TextTrimming.CharacterEllipsis });
            row.Children.Add(texts);
            return new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0xE8, 0xEB, 0xEF)), BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        }

        async void Toggle(RemoteAlbum album, CheckBox check)
        {
            try
            {
                if (check.IsChecked == true)
                {
                    string folder = app.Engine.DefaultFolder(album);
                    if (!ConfirmExisting(folder, album)) { SetQuietly(check, false); return; }
                    check.IsEnabled = false;
                    await app.Engine.Link(album, null);
                }
                else
                {
                    if (MessageBox.Show(Window, L.T("Ne plus synchroniser « " + album.Name + " » sur ce PC ?\n\nLes fichiers virtuels disparaîtront, les fichiers déjà téléchargés resteront dans le dossier. L'album reste intact sur Immich.", "Stop syncing “" + album.Name + "” on this PC?\n\nVirtual files will disappear; files already downloaded will stay in the folder. The album is untouched in Immich."),
                        "Immich Drive", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) { SetQuietly(check, true); return; }
                    check.IsEnabled = false;
                    await app.Engine.Unlink(album.Id);
                }
            }
            catch (Exception ex) { Error(ex); }
            shown = null;
            Refresh();
        }

        async void LinkTo(RemoteAlbum album)
        {
            try
            {
                string folder = PickFolder(L.T("Dossier local pour l'album « " + album.Name + " »", "Local folder for the album “" + album.Name + "”"), null);
                if (folder == null) return;
                string problem = app.Engine.CheckCustomFolder(folder);
                if (problem != null) { MessageBox.Show(Window, problem, "Immich Drive", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                if (!ConfirmExisting(folder, album)) return;
                await app.Engine.Link(album, folder);
            }
            catch (Exception ex) { Error(ex); }
            shown = null;
            Refresh();
        }

        bool ConfirmExisting(string folder, RemoteAlbum album)
        {
            if (!Directory.Exists(folder)) return true;
            int n = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Count();
            return n == 0 || MessageBox.Show(Window, L.T("Le dossier contient déjà " + n + " fichier(s) :\n" + folder +
                "\n\nLes photos et vidéos qu'il contient seront envoyées sur Immich et ajoutées à « " + album.Name + " ». Celles qui y sont déjà ne seront pas dupliquées.",
                "The folder already contains " + n + (n == 1 ? " file" : " files") + ":\n" + folder +
                "\n\nThe photos and videos in it will be uploaded to Immich and added to “" + album.Name + "”. Those already there will not be duplicated."),
                "Immich Drive", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
        }

        public bool AskRemovals(string album, int count)
        {
            app.ShowWindow();
            return MessageBox.Show(Window, L.T(count + " photos ont été supprimées du dossier « " + album + " ».\n\nOui : les retirer aussi de l'album Immich (elles restent dans la photothèque).\nNon : les restaurer dans le dossier.", count + " photos were deleted from the folder “" + album + "”.\n\nYes: also remove them from the Immich album (they stay in your library).\nNo: restore them in the folder."),
                L.T("Suppressions nombreuses", "Many deletions"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
        }
    }
}
