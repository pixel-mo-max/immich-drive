// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ImmichDrive
{
    /// <summary>Fenêtre « À propos » : un petit mot et, si un lien est renseigné, la proposition d'offrir un café.</summary>
    static class About
    {
        // ----- À personnaliser -----
        const string SourceLink = "https://github.com/pixel-mo-max/immich-drive";
        /// <summary>Page de don (Ko-fi, Buy Me a Coffee, Liberapay, PayPal.me...). Vide : ni bouton, ni phrase sur le café.</summary>
        public const string CoffeeLink = "https://ko-fi.com/maelo4279";
        static string Title { get { return L.T("Merci d'utiliser Immich Drive", "Thank you for using Immich Drive"); } }
        static string Message { get { return L.T("J'ai créé ce petit outil pour retrouver mes albums Immich directement dans l'Explorateur, sans remplir mon disque. Je le partage en espérant qu'il vous rende le même service.", "I made this little tool to have my Immich albums right in Explorer, without filling up my disk. I'm sharing it in the hope that it is just as useful to you."); } }
        static string CoffeeMessage { get { return L.T("Il est gratuit et le restera. S'il vous est utile et que l'envie vous en dit, vous pouvez m'offrir un café : ça fait toujours plaisir !", "It is free and always will be. If you find it useful and feel like it, you can buy me a coffee: it's always appreciated!"); } }
        const string Signature = "Maël";
        static string Notice { get { return L.T("Projet indépendant, sans lien avec l'équipe d'Immich. Logiciel libre sous licence AGPL v3, fourni sans garantie.", "Independent project, not affiliated with the Immich team. Free software under the AGPL v3 license, provided without warranty."); } }
        // ---------------------------

        /// <summary>Une seule fois, après une semaine d'utilisation ; jamais sans lien de don.</summary>
        public static bool ShouldOffer(Settings s)
        {
            return CoffeeLink.Length > 0 && !s.CoffeeOffered && s.FirstUse != default(DateTime) && DateTime.UtcNow - s.FirstUse > TimeSpan.FromDays(7);
        }

        static void Open(Window window, string link)
        {
            try { Process.Start(link); window.Close(); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Log.Write(L.T("Ouverture de " + link + " : ", "Opening " + link + ": ") + ex.Message);
                MessageBox.Show(window, L.T("Impossible d'ouvrir le navigateur. L'adresse est :\n" + link, "Could not open the browser. The address is:\n" + link), "Immich Drive");
            }
        }

        public static void Show(Window owner)
        {
            bool coffee = CoffeeLink.Length > 0;
            Version v = typeof(About).Assembly.GetName().Version;
            var muted = new SolidColorBrush(Color.FromRgb(0x5C, 0x64, 0x70));
            var window = new Window
            {
                Title = L.T("À propos d'Immich Drive", "About Immich Drive"),
                Width = 460,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = !owner.IsVisible,
                WindowStartupLocation = owner.IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
                Icon = owner.Icon,
                Background = Brushes.White,
                FontFamily = owner.FontFamily,
                FontSize = 14,
                UseLayoutRounding = true,
                Resources = owner.Resources       // mêmes boutons que la fenêtre principale
            };
            if (owner.IsVisible) window.Owner = owner;

            var panel = new StackPanel { Margin = new Thickness(28, 24, 28, 24) };
            Action<string, double, Brush, FontWeight, double> text = (t, size, brush, weight, top) => panel.Children.Add(new TextBlock
            { Text = t, FontSize = size, Foreground = brush, FontWeight = weight, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.45, Margin = new Thickness(0, top, 0, 0) });
            text(Title, 20, Brushes.Black, FontWeights.SemiBold, 0);
            text(Message, 14, Brushes.Black, FontWeights.Normal, 12);
            if (coffee) text(CoffeeMessage, 14, Brushes.Black, FontWeights.Normal, 10);
            text(Signature, 14, Brushes.Black, FontWeights.SemiBold, 10);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 20, 0, 0) };
            if (coffee)
            {
                var give = new Button { Content = L.T("Offrir un café", "Buy me a coffee"), Style = (Style)owner.FindResource("Primary"), Margin = new Thickness(0, 0, 8, 0) };
                give.Click += (s, e) => Open(window, CoffeeLink);
                buttons.Children.Add(give);
            }
            var source = new Button { Content = L.T("Code source", "Source code"), Margin = new Thickness(0, 0, 8, 0) };
            source.Click += (s, e) => Open(window, SourceLink);
            buttons.Children.Add(source);
            var close = new Button { Content = L.T("Fermer", "Close"), IsCancel = true };
            close.Click += (s, e) => window.Close();
            buttons.Children.Add(close);
            panel.Children.Add(buttons);
            text("Version " + v.Major + "." + v.Minor + ". " + Notice, 12, muted, FontWeights.Normal, 18);

            window.Content = panel;
            window.Show();
            window.Activate();
        }
    }
}
