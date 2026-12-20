// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System.Globalization;
using System.Text.RegularExpressions;

namespace ImmichDrive
{
    /// <summary>Textes en français ou en anglais, côte à côte dans le code : L.T("français", "English").</summary>
    static class L
    {
        public static bool French = WindowsIsFrench();

        static bool WindowsIsFrench() { return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr"; }

        /// <summary>"fr", "en", ou autre chose pour suivre la langue de Windows.</summary>
        public static void Set(string language) { French = language == "fr" || (language != "en" && WindowsIsFrench()); }

        public static string T(string french, string english) { return French ? french : english; }

        /// <summary>Remplace les textes [[français|English]] d'un fichier XAML.</summary>
        public static string Xaml(string source) { return Regex.Replace(source, @"\[\[(.*?)\|(.*?)\]\]", m => m.Groups[French ? 1 : 2].Value); }
    }
}
