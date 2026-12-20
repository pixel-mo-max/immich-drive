// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ImmichDrive
{
    public enum EngineStatus { Idle, Syncing, Paused, Offline, Error }

    public class AlbumStatus
    {
        public int Total, OnDevice, Errors;
        public string Message;
    }

    /// <summary>Synchronisation dans les deux sens entre les albums choisis et leurs dossiers.</summary>
    public class SyncEngine : IDisposable
    {
        class LocalFile
        {
            public string Path, Rel, Id;     // Id = null : fichier ordinaire, pas encore envoyé
            public bool InSync, Modified, Hydrated, Pinned, Unpinned;
        }

        class Cached { public string Stamp; public DateTime At; public AlbumContent Content; }

        class Retry { public DateTime Stamp, NotBefore; public string Error; }

        readonly Settings settings;
        readonly ImmichClient client;
        readonly CancellationTokenSource stopping = new CancellationTokenSource();
        readonly SemaphoreSlim gate = new SemaphoreSlim(1), wake = new SemaphoreSlim(0);
        readonly Dictionary<string, SyncRoot> roots = new Dictionary<string, SyncRoot>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Cached> cache = new Dictionary<string, Cached>();
        readonly Dictionary<string, string> rootErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Retry> retries = new Dictionary<string, Retry>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string, long> realSizes = new ConcurrentDictionary<string, long>();
        readonly ConcurrentDictionary<string, byte> hydrating = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        readonly ConcurrentDictionary<string, DateTime> hydrateFailed = new ConcurrentDictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        readonly ThumbnailServer thumbnails;
        readonly SemaphoreSlim hydrateSlots = new SemaphoreSlim(3);
        readonly ConcurrentDictionary<string, AlbumStatus> statuses = new ConcurrentDictionary<string, AlbumStatus>();
        volatile bool pollRequested = true, forceRequested;
        Task loop;

        public List<RemoteAlbum> RemoteAlbums { get; private set; }
        public EngineStatus Status { get; private set; }
        public string StatusText { get; private set; }

        public event Action Changed;                                   // état ou albums
        public event Action<string, bool> Activity;                    // (texte, est une erreur)
        /// <summary>Beaucoup de suppressions locales : true = retirer de l'album, false = restaurer.</summary>
        public Func<string, int, Task<bool>> ConfirmRemovals;

        public SyncEngine(Settings settings, ImmichClient client)
        {
            this.settings = settings;
            this.client = client;
            thumbnails = new ThumbnailServer(client);
            thumbnails.Failed += text => Report(text, true);
            RemoteAlbums = new List<RemoteAlbum>();
            StatusText = L.T("Démarrage...", "Starting...");
        }

        public AlbumStatus GetStatus(string albumId)
        {
            AlbumStatus s;
            return statuses.TryGetValue(albumId, out s) ? s : null;
        }

        void Report(string text, bool error = false)
        {
            Log.Write((error ? L.T("ERREUR ", "ERROR ") : "") + text);
            var a = Activity;
            if (a != null) a(text, error);
        }

        void SetStatus(EngineStatus s, string text)
        {
            Status = s;
            StatusText = text;
            var c = Changed;
            if (c != null) c();
        }

        // ---------- cycle de vie ----------

        public void Start() { loop = Task.Run(() => { thumbnails.Start(); return Loop(); }); }

        public void Dispose()
        {
            stopping.Cancel();
            thumbnails.Dispose();
            try { if (loop != null) loop.Wait(5000); } catch (AggregateException) { }
            foreach (var w in watchers.Values) w.Dispose();
            foreach (var r in roots.Values) r.Dispose();
            watchers.Clear();
            roots.Clear();
        }

        public void SyncNow() { forceRequested = true; pollRequested = true; wake.Release(); }

        async Task Loop()
        {
            CancellationToken ct = stopping.Token;
            while (!ct.IsCancellationRequested)
            {
                int wait = Math.Max(15, settings.PollSeconds) * 1000;
                try
                {
                    // Les dossiers répondent à l'ouverture des fichiers même en pause ou hors ligne.
                    await gate.WaitAsync(ct);
                    try
                    {
                        foreach (AlbumLink l in settings.Albums.ToList())
                            try { await EnsureRoot(l); rootErrors.Remove(RootPath(l)); }
                            catch (Exception e)
                            {
                                rootErrors[RootPath(l)] = e.Message;
                                Log.Write(L.T("Dossier " + RootPath(l) + " : ", "Folder " + RootPath(l) + ": ") + e);
                            }
                        if (settings.Paused) SetStatus(EngineStatus.Paused, L.T("Synchronisation en pause", "Syncing paused"));
                        else await Pass(ct);
                    }
                    finally { gate.Release(); }
                }
                catch (OperationCanceledException) { if (ct.IsCancellationRequested) return; }
                catch (HttpRequestException e)
                {
                    pollRequested = true;
                    wait = 20000;
                    SetStatus(EngineStatus.Offline, L.T("Serveur injoignable : ", "Server unreachable: ") + ImmichClient.Deepest(e));
                }
                catch (Exception e)
                {
                    Log.Write(L.T("Passe interrompue : ", "Sync pass interrupted: ") + e);
                    pollRequested = true;
                    SetStatus(EngineStatus.Error, e.Message);
                }
                try
                {
                    if (!await wake.WaitAsync(wait, ct)) pollRequested = true;
                    else
                    {
                        await Task.Delay(1500, ct);              // regroupe les rafales d'événements
                        while (wake.Wait(0)) { }
                    }
                }
                catch (OperationCanceledException) { return; }
            }
        }

        async Task Pass(CancellationToken ct)
        {
            if (Status != EngineStatus.Idle) SetStatus(EngineStatus.Syncing, L.T("Synchronisation...", "Syncing..."));
            bool force = forceRequested, poll = pollRequested;
            forceRequested = pollRequested = false;
            if (force) { retries.Clear(); hydrateFailed.Clear(); }
            if (poll) RemoteAlbums = await client.GetAlbums(ct);

            int errors = 0;
            string lastError = null;
            foreach (AlbumLink link in settings.Albums.ToList())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    RemoteAlbum album = RemoteAlbums.FirstOrDefault(a => a.Id == link.AlbumId);
                    if (album == null)
                    {
                        if (await client.AlbumExists(link.AlbumId, ct)) continue;
                        Report(L.T("L'album « " + link.Name + " » n'existe plus sur Immich : synchronisation arrêtée, les fichiers déjà téléchargés sont conservés.", "The album “" + link.Name + "” no longer exists in Immich: syncing stopped, files already downloaded are kept."), true);
                        Detach(link);
                        continue;
                    }
                    AlbumStatus s = await SyncAlbum(link, album, force, ct);
                    if (s == null) continue;
                    statuses[link.AlbumId] = s;
                    errors += s.Errors;
                    if (s.Errors > 0) lastError = s.Message;
                }
                catch (OperationCanceledException) { throw; }
                catch (HttpRequestException) { throw; }
                catch (Exception e)
                {
                    errors++;
                    lastError = e.Message;
                    statuses[link.AlbumId] = new AlbumStatus { Errors = 1, Message = e.Message };
                    Log.Write(L.T("Album " + link.Name + " : ", "Album " + link.Name + ": ") + e);
                }
            }
            if (errors > 0) SetStatus(EngineStatus.Error, L.T(errors + " problème(s) : " + lastError, errors + (errors == 1 ? " problem: " : " problems: ") + lastError));
            else SetStatus(EngineStatus.Idle, settings.Albums.Count == 0 ? L.T("Choisissez les albums à synchroniser", "Choose the albums to sync") : L.T("Tout est à jour", "Everything is up to date"));
        }

        // ---------- dossiers racine ----------

        string RootPath(AlbumLink l) { return l.OwnRoot ? l.LocalPath : settings.MainFolder; }

        async Task EnsureRoot(AlbumLink link)
        {
            string path = RootPath(link);
            if (roots.ContainsKey(path)) return;
            // Un dossier personnel supprimé, ou sur un disque débranché, ne doit pas être recréé en silence.
            if (link.OwnRoot && link.Initialized && !Directory.Exists(path)) return;
            var root = new SyncRoot(path, link.OwnRoot ? link.AlbumId : "main", client);
            root.SizeMismatch += (id, size) => { realSizes[id] = size; pollRequested = true; cache.Clear(); wake.Release(); };
            root.Downloaded += (file, id, error) =>
            {
                if (error == null) Report(L.T("Téléchargé : ", "Downloaded: ") + Path.GetFileName(file));
                else Report(L.T("Téléchargement de " + Path.GetFileName(file) + " : ", "Downloading " + Path.GetFileName(file) + ": ") + ImmichClient.Deepest(error), true);
            };
            try { await root.Start(link.OwnRoot ? "Immich - " + link.Name : "Immich"); }
            catch { root.Dispose(); throw; }
            roots[path] = root;
            // Les fenêtres déjà ouvertes sur ces albums redemandent leurs miniatures.
            foreach (AlbumLink l in settings.Albums.Where(l => string.Equals(RootPath(l), path, StringComparison.OrdinalIgnoreCase)))
                Native.SHChangeNotify(0x1000 /* UPDATEDIR */, 5 /* PATHW */, l.LocalPath, IntPtr.Zero);

            var w = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Attributes | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            FileSystemEventHandler h = (s, e) => wake.Release();
            w.Created += h; w.Changed += h; w.Deleted += h;
            w.Renamed += (s, e) => wake.Release();
            w.Error += (s, e) => wake.Release();
            w.EnableRaisingEvents = true;
            watchers[path] = w;
        }

        void CloseRoot(string path, string key)
        {
            FileSystemWatcher w;
            if (watchers.TryGetValue(path, out w)) { w.Dispose(); watchers.Remove(path); }
            SyncRoot r;
            if (roots.TryGetValue(path, out r)) { r.Dispose(); roots.Remove(path); }
            SyncRoot.Unregister(key);
        }

        // ---------- choix des albums ----------

        /// <summary>Dossier proposé par défaut pour un album.</summary>
        public string DefaultFolder(RemoteAlbum album)
        {
            string name = SafeName(album.Name, "Album");
            for (int i = 1; ; i++)
            {
                string p = Path.Combine(settings.MainFolder, i == 1 ? name : name + " (" + i + ")");
                if (!settings.Albums.Any(l => l.AlbumId != album.Id && string.Equals(l.LocalPath, p, StringComparison.OrdinalIgnoreCase))) return p;
            }
        }

        /// <summary>null si le dossier convient, sinon la raison du refus.</summary>
        public string CheckCustomFolder(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
            if (full.Length <= 3) return L.T("Choisissez un dossier, pas la racine d'un disque.", "Choose a folder, not the root of a drive.");
            string drive = Path.GetPathRoot(full);
            if (drive.StartsWith(@"\\") || new DriveInfo(drive).DriveFormat != "NTFS") return L.T("Les fichiers virtuels exigent un disque local au format NTFS.", "Virtual files require a local NTFS drive.");
            foreach (string other in settings.Albums.Select(RootPath).Concat(new[] { settings.MainFolder }))
            {
                string o = other.TrimEnd('\\') + "\\";
                if (o.StartsWith(full, StringComparison.OrdinalIgnoreCase) || full.StartsWith(o, StringComparison.OrdinalIgnoreCase))
                    return L.T("Ce dossier en recoupe un autre déjà utilisé : " + other, "This folder overlaps another one already in use: " + other);
            }
            if (Cloud.IsInSyncRoot(path)) return L.T("Ce dossier est déjà géré par un autre client cloud (OneDrive, Nextcloud...).", "This folder is already managed by another cloud client (OneDrive, Nextcloud...).");
            return null;
        }

        public async Task Link(RemoteAlbum album, string customFolder)
        {
            await gate.WaitAsync();
            try
            {
                if (settings.Albums.Any(l => l.AlbumId == album.Id)) return;
                AlbumState.Delete(album.Id);
                settings.Albums.Add(new AlbumLink
                {
                    AlbumId = album.Id,
                    Name = album.Name,
                    LocalPath = customFolder ?? DefaultFolder(album),
                    OwnRoot = customFolder != null
                });
                settings.Save();
            }
            finally { gate.Release(); }
            SyncNow();
        }

        /// <summary>Arrête la synchronisation : les fichiers virtuels disparaissent, les fichiers téléchargés restent.</summary>
        public async Task Unlink(string albumId)
        {
            await gate.WaitAsync();
            try
            {
                AlbumLink link = settings.Albums.FirstOrDefault(l => l.AlbumId == albumId);
                if (link != null) await Task.Run(() => Detach(link));
            }
            finally { gate.Release(); }
            SetStatus(Status, StatusText);
        }

        void Detach(AlbumLink link)
        {
            if (Directory.Exists(link.LocalPath))
            {
                foreach (LocalFile f in Scan(link.LocalPath))
                {
                    if (f.Id == null) continue;
                    try { if (f.Hydrated) Cloud.Revert(f.Path); else DeleteFile(f.Path); }
                    catch (IOException e) { Report(L.T("Détachement de " + f.Rel + " : ", "Detaching " + f.Rel + ": ") + e.Message, true); }
                }
                foreach (string d in Directory.GetDirectories(link.LocalPath, "*", SearchOption.AllDirectories)
                    .OrderByDescending(d => d.Length).Concat(new[] { link.LocalPath }))
                {
                    if (Directory.EnumerateFileSystemEntries(d).Any())
                    {
                        if (d == link.LocalPath && link.OwnRoot) continue;
                        try { if (Cloud.GetInfo(d) != null) Cloud.Revert(d); } catch (IOException e) { Log.Write(e.Message); }
                    }
                    else if (d != link.LocalPath || !link.OwnRoot)
                        try { Directory.Delete(d); } catch (IOException e) { Log.Write(e.Message); }
                }
            }
            settings.Albums.Remove(link);
            settings.Save();
            AlbumState.Delete(link.AlbumId);
            AlbumStatus gone;
            statuses.TryRemove(link.AlbumId, out gone);
            cache.Remove(link.AlbumId);
            if (link.OwnRoot) CloseRoot(link.LocalPath, link.AlbumId);
            else if (!settings.Albums.Any(l => !l.OwnRoot)) CloseRoot(settings.MainFolder, "main");
        }

        /// <summary>« Toujours conserver » ou « libérer l'espace » pour tout un album.</summary>
        public async Task SetAlbumPinned(string albumId, bool pinned)
        {
            await gate.WaitAsync();
            try
            {
                AlbumLink link = settings.Albums.FirstOrDefault(l => l.AlbumId == albumId);
                if (link == null || !Directory.Exists(link.LocalPath)) return;
                await Task.Run(() =>
                {
                    Cloud.SetPin(link.LocalPath, pinned);
                    foreach (LocalFile f in Scan(link.LocalPath))
                        if (f.Id != null)
                            try { Cloud.SetPin(f.Path, pinned); } catch (IOException e) { Log.Write(e.Message); }
                });
            }
            finally { gate.Release(); }
            hydrateFailed.Clear();
            wake.Release();
        }

        // ---------- synchronisation d'un album ----------

        static readonly HashSet<string> Junk = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".tmp", ".part", ".crdownload", ".download", ".partial" };

        /// <summary>Lève une exception si le dossier n'est pas lisible en entier : un fichier illisible n'est pas un fichier supprimé.</summary>
        static List<LocalFile> Scan(string dir)
        {
            var result = new List<LocalFile>();
            var todo = new Stack<KeyValuePair<DirectoryInfo, bool>>();
            todo.Push(new KeyValuePair<DirectoryInfo, bool>(new DirectoryInfo(dir), false));
            while (todo.Count > 0)
            {
                var top = todo.Pop();
                bool dirPinned = ((int)top.Key.Attributes & Cloud.Pinned) != 0 || (top.Value && ((int)top.Key.Attributes & Cloud.Unpinned) == 0);
                foreach (FileSystemInfo e in top.Key.EnumerateFileSystemInfos())
                {
                    int attributes = (int)e.Attributes;
                    var sub = e as DirectoryInfo;
                    if (sub != null) { todo.Push(new KeyValuePair<DirectoryInfo, bool>(sub, dirPinned)); continue; }
                    if ((attributes & (int)(FileAttributes.System | FileAttributes.Temporary)) != 0 || e.Name.StartsWith("~$") || Junk.Contains(e.Extension)) continue;
                    var f = new LocalFile { Path = e.FullName, Rel = e.FullName.Substring(dir.TrimEnd('\\').Length + 1) };
                    PlaceholderInfo info;
                    try { info = Cloud.GetInfo(e.FullName); }
                    catch (FileNotFoundException) { continue; }      // supprimé pendant le parcours
                    if (info != null && info.Identity.StartsWith("a:"))
                    {
                        f.Id = info.Identity.Substring(2);
                        f.InSync = info.InSync;
                        f.Modified = info.ModifiedBytes > 0;
                    }
                    f.Hydrated = Cloud.IsHydrated(e.Attributes);
                    f.Unpinned = (attributes & Cloud.Unpinned) != 0;
                    f.Pinned = (attributes & Cloud.Pinned) != 0 || (dirPinned && !f.Unpinned);
                    result.Add(f);
                }
            }
            return result;
        }

        async Task<AlbumContent> Remote(AlbumLink link, RemoteAlbum album, bool force, CancellationToken ct)
        {
            Cached c;
            if (!force && cache.TryGetValue(link.AlbumId, out c) && c.Stamp == album.Stamp && DateTime.UtcNow - c.At < TimeSpan.FromMinutes(15)) return c.Content;
            Dictionary<string, RemoteAsset> known = cache.TryGetValue(link.AlbumId, out c) ? c.Content.Assets : null;
            AlbumContent content = await client.GetAlbumContent(album, known, ct);
            cache[link.AlbumId] = new Cached { Stamp = album.Stamp, At = DateTime.UtcNow, Content = content };
            return content;
        }

        async Task<AlbumStatus> SyncAlbum(AlbumLink link, RemoteAlbum album, bool force, CancellationToken ct)
        {
            string rootError;
            if (rootErrors.TryGetValue(RootPath(link), out rootError)) throw new IOException(rootError);
            if (!PrepareFolder(link, album)) return null;
            AlbumContent content = await Remote(link, album, force, ct);
            Dictionary<string, RemoteAsset> remote = content.Assets;
            AlbumState state = AlbumState.Load(link.AlbumId);
            var status = new AlbumStatus { Message = content.Complete ? null : L.T("Le serveur n'a pas fourni la liste complète de l'album.", "The server did not provide the full list of the album.") };
            List<LocalFile> files = Scan(link.LocalPath);
            ILookup<string, LocalFile> local = files.Where(f => f.Id != null).ToLookup(f => f.Id);
            bool remoteChanged = false;
            Action<string, string> fail = (file, message) =>
            {
                status.Errors++;
                status.Message = L.T(file + " : " + message, file + ": " + message);
            };

            try
            {
                // 1. Supprimés sur ce PC : présents des deux côtés la dernière fois, disparus ici.
                Func<ILookup<string, LocalFile>, List<string>> missing = l => state.Items.Keys.Where(id => remote.ContainsKey(id) && !l.Contains(id)).ToList();
                List<string> removed = missing(local);
                if (removed.Count > 0)
                {
                    // Second regard : un enregistrement « supprime puis renomme » ne doit pas passer pour une suppression.
                    await Task.Delay(2000, ct);
                    if (!Directory.Exists(link.LocalPath)) return null;
                    files = Scan(link.LocalPath);
                    local = files.Where(f => f.Id != null).ToLookup(f => f.Id);
                    removed = missing(local);
                }
                if (removed.Count > 0)
                {
                    bool apply = settings.PropagateDeletes;
                    if (apply && ConfirmRemovals != null && (removed.Count > 20 || (removed.Count >= 3 && removed.Count == state.Items.Count)))
                        apply = await ConfirmRemovals(link.Name, removed.Count);
                    if (apply)
                    {
                        try
                        {
                            var refused = new HashSet<string>(await client.RemoveFromAlbum(link.AlbumId, removed, ct));
                            remoteChanged = true;
                            foreach (string id in removed)
                            {
                                if (refused.Contains(id)) continue;
                                Report(L.T("Retiré de l'album « " + link.Name + " » : ", "Removed from the album “" + link.Name + "”: ") + state.Items[id].Path);
                                remote.Remove(id);
                            }
                            if (refused.Count > 0) Report(L.T(refused.Count + " suppression(s) refusée(s) par Immich dans « " + link.Name + " » : fichiers restaurés.", refused.Count + (refused.Count == 1 ? " removal" : " removals") + " refused by Immich in “" + link.Name + "”: files restored."), true);
                        }
                        catch (ApiException e) { Report(L.T("Suppression refusée par Immich dans « " + link.Name + " », fichiers restaurés : ", "Removal refused by Immich in “" + link.Name + "”, files restored: ") + e.Message, true); }
                    }
                    foreach (string id in removed) state.Items.Remove(id);    // ceux qui restent côté serveur seront recréés à l'étape 4
                    state.Save(link.AlbumId);
                }

                // 2. Absents de l'album distant : retirés sur Immich, ou déplacés ici depuis un autre album.
                List<IGrouping<string, LocalFile>> absent = local.Where(g => !remote.ContainsKey(g.Key)).ToList();
                bool verify = !content.Complete || absent.Count <= 20;      // au-delà, une liste complète fait foi
                foreach (IGrouping<string, LocalFile> g in absent)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!state.Items.ContainsKey(g.Key))
                    {
                        if (Waiting(g.First().Path)) { fail(g.First().Rel, retries[g.First().Path].Error); continue; }
                        try
                        {
                            await client.AddToAlbum(link.AlbumId, g.Key, ct);
                            remoteChanged = true;
                            state.Items[g.Key] = new SyncedItem { Path = g.First().Rel };
                            Report(L.T("Ajouté à l'album « " + link.Name + " » : ", "Added to the album “" + link.Name + "”: ") + g.First().Rel);
                        }
                        catch (ApiException e) { fail(g.First().Rel, e.Message); Postpone(g.First().Path, e.Message); }
                        continue;
                    }
                    if (verify && await client.AlbumContains(link.AlbumId, g.Key, ct)) continue;
                    foreach (LocalFile f in g)
                    {
                        try
                        {
                            if (f.Hydrated && !f.InSync && f.Modified)
                            {
                                Cloud.Revert(f.Path);      // modifié ici : redevient un nouveau fichier, envoyé à l'étape 3
                                f.Id = null;
                                continue;
                            }
                            if (f.Hydrated) { if (!Cloud.Recycle(f.Path)) throw new IOException(L.T("suppression impossible (fichier utilisé ?)", "could not delete (file in use?)")); }
                            else DeleteFile(f.Path);
                            Report(L.T("Retiré sur Immich, supprimé ici : ", "Removed in Immich, deleted here: ") + f.Rel);
                        }
                        catch (IOException e) { fail(f.Rel, e.Message); }
                    }
                    if (g.All(f => f.Id == null || !File.Exists(f.Path))) state.Items.Remove(g.Key);
                }

                // 3. Nouveaux fichiers et fichiers modifiés sur ce PC.
                foreach (LocalFile f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (f.Id == null || (!f.InSync && remote.ContainsKey(f.Id)))
                    {
                        try { if (await Push(link, state, remote, f, ct)) { remoteChanged = true; state.Save(link.AlbumId); } }
                        catch (ApiException e)
                        {
                            fail(f.Rel, e.Message);
                            Postpone(f.Path, e.Message);
                            Report(L.T("Envoi de " + f.Rel + " : ", "Uploading " + f.Rel + ": ") + e.Message, true);
                        }
                        catch (FileNotFoundException) { }
                        catch (IOException e) { fail(f.Rel, e.Message); RetrySoon(); }
                        catch (UnauthorizedAccessException e) { fail(f.Rel, e.Message); Postpone(f.Path, e.Message); }
                        Retry r;
                        if (f.Id == null && status.Errors == 0 && retries.TryGetValue(f.Path, out r)) fail(f.Rel, r.Error);
                    }
                }

                // 4. Nouveautés d'Immich : création des fichiers virtuels.
                var used = new HashSet<string>(Directory.EnumerateFileSystemEntries(link.LocalPath).Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
                var localIds = new HashSet<string>(files.Where(f => f.Id != null).Select(f => f.Id));
                int created = 0;
                foreach (RemoteAsset a in remote.Values.OrderBy(a => a.Created))
                {
                    ct.ThrowIfCancellationRequested();
                    long real;
                    if (realSizes.TryGetValue(a.Id, out real)) a.Size = real;
                    SyncedItem item;
                    state.Items.TryGetValue(a.Id, out item);
                    if (localIds.Contains(a.Id))
                    {
                        if (local.Contains(a.Id)) UpdateExisting(link, state, a, item, local[a.Id], fail);
                        continue;
                    }
                    try
                    {
                        if (a.Size == 0) a.Size = await client.ProbeSize(a.Id, ct);
                        if (a.Size == 0) { fail(a.Name, L.T("taille inconnue", "unknown size")); continue; }
                        string name = Unique(SafeName(a.Name, a.Id), used);
                        Cloud.Create(link.LocalPath, name, "a:" + a.Id, a.Size, a.Created, a.Modified);
                        used.Add(name);
                        state.Items[a.Id] = new SyncedItem { Path = name, Checksum = a.Checksum, Size = a.Size };
                        if (++created % 200 == 0)
                        {
                            state.Save(link.AlbumId);
                            SetStatus(EngineStatus.Syncing, L.T(link.Name + " : " + created + " fichiers virtuels créés", link.Name + ": " + created + " virtual files created"));
                        }
                    }
                    catch (ApiException e) { fail(a.Name, e.Message); }
                    catch (IOException e) { fail(a.Name, e.Message); }
                }
                if (created > 0) Report(L.T(created + " fichier(s) virtuel(s) créé(s) dans « " + link.Name + " »", created + (created == 1 ? " virtual file" : " virtual files") + " created in “" + link.Name + "”"));

                // Éléments disparus des deux côtés.
                foreach (string id in state.Items.Keys.Where(id => !remote.ContainsKey(id) && !localIds.Contains(id)).ToList()) state.Items.Remove(id);
            }
            finally
            {
                state.Save(link.AlbumId);
                if (remoteChanged) { cache.Remove(link.AlbumId); pollRequested = true; wake.Release(); }
            }

            // 5. « Toujours conserver » et « Libérer de l'espace » demandés dans l'Explorateur.
            files = Scan(link.LocalPath);
            foreach (LocalFile f in files.Where(f => f.Id != null))
            {
                if (f.Pinned && !f.Hydrated) QueueHydration(f.Path);
                else if (f.Unpinned && f.InSync)
                    try
                    {
                        if (f.Hydrated) { Cloud.Dehydrate(f.Path); f.Hydrated = false; Report(L.T("Espace libéré : ", "Space freed: ") + f.Rel); }
                        Cloud.SetPin(f.Path, null);      // sinon le fichier serait vidé à nouveau dès sa prochaine ouverture
                    }
                    catch (IOException e) { Log.Write(L.T("Libération de " + f.Rel + " : ", "Freeing " + f.Rel + ": ") + e.Message); }
            }
            MarkFolders(link);
            status.Total = files.Count(f => f.Id != null);
            status.OnDevice = files.Count(f => f.Id != null && f.Hydrated);
            return status;
        }

        /// <summary>false si l'album ne doit pas être synchronisé maintenant.</summary>
        bool PrepareFolder(AlbumLink link, RemoteAlbum album)
        {
            if (!Directory.Exists(link.LocalPath))
            {
                if (link.Initialized)
                {
                    string root = RootPath(link);
                    if (link.OwnRoot || !Directory.Exists(root))
                        throw new IOException(L.T("Le dossier " + root + " est introuvable (déplacé, supprimé ou disque débranché ?).", "The folder " + root + " cannot be found (moved, deleted, or drive unplugged?)."));
                    // Renommé par l'utilisateur ? L'identifiant de l'album est gravé dans le dossier.
                    string renamed = Directory.GetDirectories(root).FirstOrDefault(d =>
                    {
                        PlaceholderInfo i = Cloud.GetInfo(d);
                        return i != null && i.Identity == "d:" + link.AlbumId;
                    });
                    if (renamed == null)
                    {
                        // Supprimer le dossier d'un album arrête sa synchronisation ; l'album en ligne reste intact.
                        Report(L.T("Dossier de « " + link.Name + " » supprimé : l'album n'est plus synchronisé, il reste intact sur Immich.", "Folder of “" + link.Name + "” deleted: the album is no longer synced and is untouched in Immich."));
                        Detach(link);
                        return false;
                    }
                    link.LocalPath = renamed;
                    settings.Save();
                }
                else Directory.CreateDirectory(link.LocalPath);
            }
            if (!link.Initialized) { link.Initialized = true; settings.Save(); }

            if (link.Name != album.Name)
            {
                string old = SafeName(link.Name, "Album");
                link.Name = album.Name;
                if (!link.OwnRoot && Path.GetFileName(link.LocalPath) == old)
                {
                    string target = DefaultFolder(album);
                    if (!Directory.Exists(target))
                        try
                        {
                            Directory.Move(link.LocalPath, target);
                            link.LocalPath = target;
                            Report(L.T("Album renommé : « " + old + " » devient « " + album.Name + " »", "Album renamed: “" + old + "” is now “" + album.Name + "”"));
                        }
                        catch (IOException e) { Log.Write(L.T("Renommage du dossier : ", "Renaming the folder: ") + e.Message); }
                }
                settings.Save();
            }
            return true;
        }

        void MarkFolders(AlbumLink link)
        {
            foreach (string d in Directory.GetDirectories(link.LocalPath, "*", SearchOption.AllDirectories)
                .Concat(link.OwnRoot ? new string[0] : new[] { link.LocalPath }))
                try
                {
                    PlaceholderInfo i = Cloud.GetInfo(d);
                    if (i == null) Cloud.Convert(d, d == link.LocalPath ? "d:" + link.AlbumId : "d:");
                    else if (!i.InSync) Cloud.MarkInSync(d);
                    if (((int)File.GetAttributes(d) & Cloud.Unpinned) != 0) Cloud.SetPin(d, null);
                }
                catch (IOException e) { Log.Write(L.T("Dossier " + d + " : ", "Folder " + d + ": ") + e.Message); }
        }

        void UpdateExisting(AlbumLink link, AlbumState state, RemoteAsset a, SyncedItem item, IEnumerable<LocalFile> copies, Action<string, string> fail)
        {
            LocalFile first = copies.First();
            bool changed = item != null && item.Checksum != null && a.Size > 0 && (item.Checksum != a.Checksum || (item.Size > 0 && item.Size != a.Size));
            if (changed)
                foreach (LocalFile f in copies.Where(f => f.InSync))
                    try { Cloud.UpdateRemote(f.Path, "a:" + a.Id, a.Size, a.Created, a.Modified); }
                    catch (IOException e) { fail(f.Rel, e.Message); return; }      // on garde l'ancien état pour réessayer
            state.Items[a.Id] = new SyncedItem { Path = first.Rel, Checksum = a.Checksum, Size = a.Size > 0 ? a.Size : (item == null ? 0 : item.Size) };
        }

        bool Waiting(string path)
        {
            Retry r;
            return retries.TryGetValue(path, out r) && DateTime.UtcNow < r.NotBefore && File.GetLastWriteTimeUtc(path) == r.Stamp;
        }

        void Postpone(string path, string error)
        {
            retries[path] = new Retry { Stamp = File.GetLastWriteTimeUtc(path), NotBefore = DateTime.UtcNow.AddMinutes(10), Error = error };
        }

        void RetrySoon() { Task.Delay(5000, stopping.Token).ContinueWith(t => { if (!t.IsCanceled) wake.Release(); }); }

        /// <summary>Envoie un fichier nouveau ou modifié. Renvoie true si l'album distant a changé.</summary>
        async Task<bool> Push(AlbumLink link, AlbumState state, Dictionary<string, RemoteAsset> remote, LocalFile f, CancellationToken ct)
        {
            if (f.Id != null && !f.Hydrated) { Cloud.MarkInSync(f.Path); return false; }   // seuls des attributs ont changé
            if (!(await client.MediaExtensions(ct)).Contains(Path.GetExtension(f.Path))) return false;
            if (Waiting(f.Path)) return false;
            retries.Remove(f.Path);
            DateTime written = File.GetLastWriteTimeUtc(f.Path);
            if (Math.Abs((DateTime.UtcNow - File.GetCreationTimeUtc(f.Path)).TotalSeconds) < 2 || Math.Abs((DateTime.UtcNow - written).TotalSeconds) < 2)
            {
                RetrySoon();                         // copie ou enregistrement peut-être encore en cours
                return false;
            }

            string sha1, id;
            string old = f.Id;
            bool sent = false;
            using (var stream = new FileStream(f.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
            {
                if (stream.Length == 0) return false;
                sha1 = await Task.Run(() => { using (var h = SHA1.Create()) return Convert.ToBase64String(h.ComputeHash(stream)); });
                if (old != null && remote[old].Checksum == sha1) { Cloud.MarkInSync(f.Path); return false; }

                RemoteAsset same = remote.Values.FirstOrDefault(a => a.Checksum == sha1);
                if (same != null) id = same.Id;
                else
                {
                    UploadCheck check = await client.CheckUpload(sha1, ct);
                    if (check.Trashed) await client.RestoreFromTrash(check.ExistingId, ct);
                    id = check.ExistingId;
                    if (id == null)
                    {
                        SetStatus(EngineStatus.Syncing, L.T("Envoi de " + f.Rel, "Uploading " + f.Rel));
                        DateTime created = File.GetCreationTimeUtc(f.Path);
                        id = await client.Upload(stream, Path.GetFileName(f.Path), created < written ? created : written, written, sha1, ct);
                        sent = true;
                    }
                    await client.AddToAlbum(link.AlbumId, id, ct);
                }
                // Immich ne remplace pas un original : la version modifiée est un nouvel élément, l'ancien reste dans la photothèque.
                if (old != null && old != id)
                {
                    List<string> refused = await client.RemoveFromAlbum(link.AlbumId, new[] { old }, ct);
                    if (refused.Count > 0) Report(L.T("L'ancienne version de " + f.Rel + " n'a pas pu être retirée de l'album.", "The previous version of " + f.Rel + " could not be removed from the album."), true);
                    remote.Remove(old);
                    state.Items.Remove(old);
                }
            }
            if (old == null) Cloud.Convert(f.Path, "a:" + id); else Cloud.SetIdentity(f.Path, "a:" + id);
            f.Id = id;
            f.InSync = true;
            long size = new FileInfo(f.Path).Length;
            state.Items[id] = new SyncedItem { Path = f.Rel, Checksum = sha1, Size = size };
            if (!remote.ContainsKey(id))
                remote[id] = new RemoteAsset { Id = id, Name = Path.GetFileName(f.Path), Checksum = sha1, Size = size, Created = written, Modified = written };
            Report(L.T((sent ? "Envoyé vers « " : "Déjà sur Immich, associé à « ") + link.Name + " » : ", (sent ? "Uploaded to “" : "Already in Immich, linked to “") + link.Name + "”: ") + f.Rel);
            if (settings.FreeAfterUpload && !f.Pinned)
                try { Cloud.SetPin(f.Path, false); } catch (IOException e) { Log.Write(e.Message); }
            return true;
        }

        void QueueHydration(string path)
        {
            DateTime failed;
            if (hydrateFailed.TryGetValue(path, out failed) && DateTime.UtcNow - failed < TimeSpan.FromMinutes(5)) return;
            if (!hydrating.TryAdd(path, 0)) return;
            Task.Run(async () =>
            {
                try
                {
                    await hydrateSlots.WaitAsync(stopping.Token);
                    try { if (File.Exists(path)) Cloud.Hydrate(path); hydrateFailed.TryRemove(path, out failed); }
                    finally { hydrateSlots.Release(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    hydrateFailed[path] = DateTime.UtcNow;
                    Log.Write(L.T("Téléchargement de " + path + " : ", "Downloading " + path + ": ") + e.Message);
                }
                finally { byte b; hydrating.TryRemove(path, out b); }
            });
        }

        static void DeleteFile(string path)
        {
            try { File.Delete(path); }
            catch (UnauthorizedAccessException) { File.SetAttributes(path, FileAttributes.Normal); File.Delete(path); }
        }

        // ---------- noms ----------

        static readonly HashSet<string> Reserved = new HashSet<string>(
            new[] { "CON", "PRN", "AUX", "NUL" }.Concat(Enumerable.Range(1, 9).SelectMany(i => new[] { "COM" + i, "LPT" + i })), StringComparer.OrdinalIgnoreCase);

        public static string SafeName(string name, string fallback)
        {
            string s = new string((name ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.', ' ');
            if (s.Length == 0) s = fallback;
            if (Reserved.Contains(Path.GetFileNameWithoutExtension(s))) s = "_" + s;
            if (s.Length > 150)
            {
                string ext = Path.GetExtension(s);
                if (ext.Length > 10) ext = "";
                s = s.Substring(0, 150 - ext.Length).TrimEnd() + ext;
            }
            return s;
        }

        static string Unique(string name, HashSet<string> used)
        {
            if (!used.Contains(name)) return name;
            string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; ; i++)
            {
                string n = stem + " (" + i + ")" + ext;
                if (!used.Contains(n)) return n;
            }
        }
    }
}
