// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace ImmichDrive
{
    public class AlbumLink
    {
        public string AlbumId { get; set; }
        public string Name { get; set; }
        public string LocalPath { get; set; }
        public bool OwnRoot { get; set; }        // dossier choisi hors du dossier principal
        public bool Initialized { get; set; }    // le dossier local a déjà été créé
    }

    public class Settings
    {
        public string ServerUrl { get; set; }
        public string ApiKeyProtected { get; set; }
        public string MainFolder { get; set; }
        public int PollSeconds { get; set; }
        public bool PropagateDeletes { get; set; }
        public bool FreeAfterUpload { get; set; }
        public bool Paused { get; set; }
        public DateTime FirstUse { get; set; }
        public bool CoffeeOffered { get; set; }
        public string Language { get; set; }     // "fr", "en" ; vide : langue de Windows
        public List<AlbumLink> Albums { get; set; }

        public Settings()
        {
            PollSeconds = 60;
            PropagateDeletes = true;
            Albums = new List<AlbumLink>();
            MainFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Immich");
        }

        static readonly string DefaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImmichDrive");
        public static string Dir = DefaultDir;

        /// <summary>Vide en usage normal. Avec un autre dossier de réglages (essais), évite de prendre la place de l'application installée.</summary>
        public static string InstanceKey
        {
            get
            {
                if (string.Equals(Dir, DefaultDir, StringComparison.OrdinalIgnoreCase)) return "";
                using (var md5 = MD5.Create())
                    return BitConverter.ToString(md5.ComputeHash(Encoding.UTF8.GetBytes(Dir.ToLowerInvariant())), 0, 4).Replace("-", "");
            }
        }
        static string FilePath { get { return Path.Combine(Dir, "settings.json"); } }

        /// <summary>La clé est chiffrée par Windows (DPAPI) : seul ce compte utilisateur peut la relire.</summary>
        public string GetApiKey()
        {
            if (string.IsNullOrEmpty(ApiKeyProtected)) return null;
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ApiKeyProtected), null, DataProtectionScope.CurrentUser)); }
            catch (CryptographicException) { return null; }
        }

        public void SetApiKey(string key)
        {
            ApiKeyProtected = key == null ? null : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser));
        }

        public static Settings Load() { return Store.Read<Settings>(FilePath) ?? new Settings(); }
        public void Save() { Store.Write(FilePath, this); }
    }

    public class SyncedItem
    {
        public string Path { get; set; }       // relatif au dossier de l'album
        public string Checksum { get; set; }
        public long Size { get; set; }
    }

    /// <summary>Ce qui était présent des deux côtés à la dernière synchronisation : permet de savoir qui a supprimé quoi.</summary>
    public class AlbumState
    {
        public Dictionary<string, SyncedItem> Items { get; set; }
        public AlbumState() { Items = new Dictionary<string, SyncedItem>(); }

        static string FileFor(string albumId) { return System.IO.Path.Combine(Settings.Dir, "state", albumId + ".json"); }
        public static AlbumState Load(string albumId) { return Store.Read<AlbumState>(FileFor(albumId)) ?? new AlbumState(); }
        public void Save(string albumId) { Store.Write(FileFor(albumId), this); }
        public static void Delete(string albumId) { if (File.Exists(FileFor(albumId))) File.Delete(FileFor(albumId)); }
    }

    static class Store
    {
        public static T Read<T>(string path) where T : class
        {
            if (!File.Exists(path)) return null;
            try { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<T>(File.ReadAllText(path)); }
            catch (Exception e)
            {
                if (!(e is ArgumentException || e is InvalidOperationException)) throw;
                Log.Write(L.T("Fichier illisible, mis de côté : ", "Unreadable file, set aside: ") + path + " (" + e.Message + ")");
                File.Copy(path, path + ".bad", true);
                return null;
            }
        }

        public static void Write(string path, object value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, Json.Write(value));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
    }

    public static class Log
    {
        static readonly object gate = new object();
        public static string FilePath { get { return Path.Combine(Settings.Dir, "ImmichDrive.log"); } }
        public static void Write(string text)
        {
            lock (gate)
            {
                try
                {
                    Directory.CreateDirectory(Settings.Dir);
                    var f = new FileInfo(FilePath);
                    if (f.Exists && f.Length > 2000000) { File.Copy(FilePath, FilePath + ".old", true); File.Delete(FilePath); }
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + text + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
