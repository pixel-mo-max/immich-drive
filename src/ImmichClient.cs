// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ImmichDrive
{
    public class ApiException : Exception
    {
        public readonly int Status;
        public ApiException(int status, string message) : base(message) { Status = status; }
    }

    public class RemoteAlbum
    {
        public string Id, Name, Stamp;
        public int Count;
    }

    public class RemoteAsset
    {
        public string Id, Name, Checksum;
        public long Size;               // 0 = inconnue
        public DateTime Created, Modified;
        public bool Trashed;
    }

    /// <summary>Contenu d'un album. Complete = false : des éléments annoncés par le serveur manquent dans la liste.</summary>
    public class AlbumContent
    {
        public Dictionary<string, RemoteAsset> Assets = new Dictionary<string, RemoteAsset>();
        public bool Complete;
    }

    public class UploadCheck
    {
        public string ExistingId;
        public bool Trashed;
    }

    public static class Json
    {
        public static object Parse(string s)
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 }.DeserializeObject(s);
        }
        public static string Write(object o)
        {
            return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(o);
        }
        public static object Get(object o, string key)
        {
            var d = o as Dictionary<string, object>;
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }
        public static string Str(object o, string key)
        {
            object v = Get(o, key);
            return v == null ? null : Convert.ToString(v, CultureInfo.InvariantCulture);
        }
        public static long Num(object o, string key)
        {
            object v = Get(o, key);
            if (v == null) return 0;
            try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
            catch (FormatException) { return 0; }
        }
        public static bool Bool(object o, string key)
        {
            object v = Get(o, key);
            return v is bool && (bool)v;
        }
        public static IEnumerable<object> List(object o)
        {
            var e = o as IEnumerable;
            return e == null || o is string ? Enumerable.Empty<object>() : e.Cast<object>();
        }
        public static DateTime Date(object o, string key)
        {
            DateTime d;
            string s = Str(o, key);
            if (s != null && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out d) && d.Year > 1601) return d;
            return DateTime.UtcNow;
        }
    }

    public class ImmichClient : IDisposable
    {
        static readonly TimeSpan JsonTimeout = TimeSpan.FromSeconds(60);
        readonly HttpClient http;
        public string BaseUrl { get; private set; }   // se termine par /api
        int major = -1;
        HashSet<string> mediaExtensions;

        public ImmichClient(string baseUrl, string apiKey)
        {
            BaseUrl = baseUrl.TrimEnd('/');
            // Pas de redirection automatique : la clé API partirait vers l'hôte de destination.
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.DefaultRequestHeaders.Add("x-api-key", apiKey.Trim());
            http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ImmichDrive/1.0");
            http.DefaultRequestHeaders.ExpectContinue = false;
        }

        public void Dispose() { http.Dispose(); }

        // ---------- connexion ----------

        /// <summary>Trouve l'adresse de l'API à partir de ce que l'utilisateur a saisi (avec ou sans https://, /api...).</summary>
        public static async Task<string> ResolveUrl(string input)
        {
            input = (input ?? "").Trim().TrimEnd('/');
            if (input.Length == 0) throw new ApiException(0, L.T("Indiquez l'adresse du serveur Immich.", "Enter the address of your Immich server."));
            var candidates = new List<string>();
            if (input.IndexOf("://", StringComparison.Ordinal) >= 0) candidates.Add(input);
            else { candidates.Add("https://" + input); candidates.Add("http://" + input); }

            using (var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromSeconds(12) })
            {
                string error = null;
                foreach (string c in candidates)
                {
                    Uri uri;
                    if (!Uri.TryCreate(c, UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                        throw new ApiException(0, L.T("Adresse invalide : " + input, "Invalid address: " + input));
                    string api = c.EndsWith("/api", StringComparison.OrdinalIgnoreCase) ? c : c + "/api";
                    for (int hop = 0; hop < 4; hop++)
                    {
                        string location = null;
                        try
                        {
                            using (var r = await h.GetAsync(api + "/server/ping"))
                            {
                                if ((int)r.StatusCode >= 300 && (int)r.StatusCode < 400 && r.Headers.Location != null)
                                    location = new Uri(new Uri(api + "/server/ping"), r.Headers.Location).ToString();
                                else if (r.IsSuccessStatusCode && (await r.Content.ReadAsStringAsync()).Contains("pong"))
                                    return api;
                                else error = L.T("Aucun serveur Immich ne répond à cette adresse (code " + (int)r.StatusCode + ").", "No Immich server answers at this address (code " + (int)r.StatusCode + ").");
                            }
                        }
                        catch (HttpRequestException e) { error = L.T("Connexion impossible : " + Deepest(e), "Could not connect: " + Deepest(e)); }
                        catch (TaskCanceledException) { error = L.T("Le serveur ne répond pas.", "The server is not responding."); }
                        // Seules les redirections sur le même hôte (http vers https) sont suivies.
                        if (location == null || !location.EndsWith("/server/ping")) break;
                        if (new Uri(location).Host != uri.Host)
                        {
                            error = L.T("Ce serveur redirige vers " + new Uri(location).Host + " : saisissez directement cette adresse.", "This server redirects to " + new Uri(location).Host + ": enter that address instead.");
                            break;
                        }
                        api = location.Substring(0, location.Length - "/server/ping".Length);
                    }
                }
                throw new ApiException(0, error ?? L.T("Serveur introuvable.", "Server not found."));
            }
        }

        public static string Deepest(Exception e)
        {
            while (e.InnerException != null) e = e.InnerException;
            return e.Message;
        }

        /// <summary>Vérifie la clé. Renvoie les permissions manquantes (vide si tout va bien).</summary>
        public async Task<List<string>> CheckKey(CancellationToken ct)
        {
            await GetAlbums(ct);
            var missing = new List<string>();
            object me;
            try { me = await Send(HttpMethod.Get, "/api-keys/me", null, ct); }
            catch (ApiException) { return missing; }     // route absente des anciennes versions
            var perms = new HashSet<string>(Json.List(Json.Get(me, "permissions")).Select(p => p.ToString()));
            if (perms.Count == 0 || perms.Contains("all")) return missing;
            foreach (string p in new[] { "album.read", "asset.read", "asset.download", "asset.view", "asset.upload", "albumAsset.create", "albumAsset.delete" })
                if (!perms.Contains(p)) missing.Add(p);
            return missing;
        }

        async Task<int> Major(CancellationToken ct)
        {
            if (major < 0)
            {
                try { major = (int)Json.Num(await Send(HttpMethod.Get, "/server/version", null, ct), "major"); }
                catch (ApiException) { major = 1; }
            }
            return major;
        }

        // ---------- albums ----------

        static RemoteAlbum ToAlbum(object o)
        {
            return new RemoteAlbum
            {
                Id = Json.Str(o, "id"),
                Name = Json.Str(o, "albumName"),
                Count = (int)Json.Num(o, "assetCount"),
                Stamp = Json.Str(o, "updatedAt") + "|" + Json.Str(o, "lastModifiedAssetTimestamp") + "|" + Json.Str(o, "assetCount")
            };
        }

        public async Task<List<RemoteAlbum>> GetAlbums(CancellationToken ct)
        {
            var all = new Dictionary<string, RemoteAlbum>();
            foreach (object o in Json.List(await Send(HttpMethod.Get, "/albums", null, ct))) { var a = ToAlbum(o); all[a.Id] = a; }
            if (await Major(ct) < 3)    // avant la v3, les albums partagés avec moi se demandent à part
                foreach (object o in Json.List(await Send(HttpMethod.Get, "/albums?shared=true", null, ct))) { var a = ToAlbum(o); all[a.Id] = a; }
            return all.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>L'album existe-t-il encore et est-il accessible ?</summary>
        public async Task<bool> AlbumExists(string id, CancellationToken ct)
        {
            try { await Send(HttpMethod.Get, "/albums/" + id, null, ct); return true; }
            catch (ApiException e) { if (e.Status == 400 || e.Status == 404) return false; throw; }
        }

        public async Task<bool> AlbumContains(string albumId, string assetId, CancellationToken ct)
        {
            return Json.List(await Send(HttpMethod.Get, "/albums?assetId=" + assetId, null, ct)).Any(o => Json.Str(o, "id") == albumId);
        }

        static RemoteAsset ToAsset(object o)
        {
            return new RemoteAsset
            {
                Id = Json.Str(o, "id"),
                Name = Json.Str(o, "originalFileName"),
                Checksum = Json.Str(o, "checksum"),
                Size = Json.Num(Json.Get(o, "exifInfo"), "fileSizeInByte"),
                Created = Json.Date(o, "fileCreatedAt"),
                Modified = Json.Date(o, "fileModifiedAt"),
                Trashed = Json.Bool(o, "isTrashed")
            };
        }

        public async Task<AlbumContent> GetAlbumContent(RemoteAlbum album, IDictionary<string, RemoteAsset> known, CancellationToken ct)
        {
            var result = new AlbumContent();
            Action<object> add = o => { var a = ToAsset(o); if (a.Id != null && !a.Trashed) result.Assets[a.Id] = a; };

            if (await Major(ct) < 3)
                foreach (object o in Json.List(Json.Get(await Send(HttpMethod.Get, "/albums/" + album.Id, null, ct), "assets"))) add(o);

            if (result.Assets.Count < album.Count)
            {
                string page = "1";
                while (page != null)
                {
                    var body = new Dictionary<string, object> {
                        { "albumIds", new[] { album.Id } }, { "page", int.Parse(page) }, { "size", 1000 }, { "withExif", true } };
                    object r = Json.Get(await Send(HttpMethod.Post, "/search/metadata", body, ct), "assets");
                    foreach (object o in Json.List(Json.Get(r, "items"))) add(o);
                    string next = Json.Str(r, "nextPage");
                    page = string.IsNullOrEmpty(next) || next == page ? null : next;
                }
            }
            // La recherche peut omettre les photos des autres membres d'un album partagé : on complète par la frise.
            if (result.Assets.Count < album.Count)
            {
                try
                {
                    foreach (object b in Json.List(await Send(HttpMethod.Get, "/timeline/buckets?albumId=" + album.Id, null, ct)))
                    {
                        object bucket = await Send(HttpMethod.Get, "/timeline/bucket?albumId=" + album.Id + "&timeBucket=" +
                            Uri.EscapeDataString(Json.Str(b, "timeBucket")), null, ct);
                        foreach (object idObj in Json.List(Json.Get(bucket, "id")))
                        {
                            string id = idObj.ToString();
                            if (result.Assets.ContainsKey(id)) continue;
                            RemoteAsset k;
                            if (known != null && known.TryGetValue(id, out k) && k.Size > 0) result.Assets[id] = k;
                            else add(await Send(HttpMethod.Get, "/assets/" + id, null, ct));
                        }
                    }
                }
                catch (ApiException e) { Log.Write(L.T("Frise de l'album indisponible : ", "Album timeline unavailable: ") + e.Message); }
            }
            result.Complete = result.Assets.Count >= album.Count;
            return result;
        }

        public async Task AddToAlbum(string albumId, string assetId, CancellationToken ct)
        {
            object res = await Send(HttpMethod.Put, "/albums/" + albumId + "/assets", new Dictionary<string, object> { { "ids", new[] { assetId } } }, ct);
            foreach (object r in Json.List(res))
                if (!Json.Bool(r, "success") && Json.Str(r, "error") != "duplicate")
                    throw new ApiException(403, L.T("Ajout à l'album refusé par le serveur (", "The server refused to add to the album (") + Json.Str(r, "error") + ").");
        }

        /// <summary>Retire des éléments de l'album (jamais de la photothèque). Renvoie ceux que le serveur a refusé de retirer.</summary>
        public async Task<List<string>> RemoveFromAlbum(string albumId, ICollection<string> ids, CancellationToken ct)
        {
            var refused = new List<string>();
            foreach (var chunk in ids.Select((id, i) => new { id, i }).GroupBy(x => x.i / 500, x => x.id))
                foreach (object r in Json.List(await Send(HttpMethod.Delete, "/albums/" + albumId + "/assets",
                    new Dictionary<string, object> { { "ids", chunk.ToArray() } }, ct)))
                    if (!Json.Bool(r, "success") && Json.Str(r, "error") != "not_found") refused.Add(Json.Str(r, "id"));
            return refused;
        }

        // ---------- fichiers ----------

        public async Task<HashSet<string>> MediaExtensions(CancellationToken ct)
        {
            if (mediaExtensions == null)
            {
                object o = await Send(HttpMethod.Get, "/server/media-types", null, ct);
                var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string k in new[] { "image", "video" })
                    foreach (object e in Json.List(Json.Get(o, k))) set.Add(e.ToString());
                mediaExtensions = set;
            }
            return mediaExtensions;
        }

        /// <summary>Ouvre l'original sur une plage d'octets. L'appelant libère la réponse.</summary>
        public async Task<HttpResponseMessage> OpenOriginal(string assetId, long from, long toInclusive, CancellationToken ct)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/assets/" + assetId + "/original");
            req.Headers.Accept.ParseAdd("*/*");
            req.Headers.Range = new RangeHeaderValue(from, toInclusive);
            HttpResponseMessage r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (r.IsSuccessStatusCode) return r;
            int code = (int)r.StatusCode;
            r.Dispose();
            throw new ApiException(code, Explain(code, null));
        }

        /// <summary>Miniature (250 px environ) ou aperçu (1440 px environ) déjà préparé par Immich.</summary>
        public async Task<byte[]> GetThumbnail(string assetId, bool large, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/assets/" + assetId + "/thumbnail?size=" + (large ? "preview" : "thumbnail")))
            {
                req.Headers.Accept.ParseAdd("*/*");
                using (HttpResponseMessage r = await http.SendAsync(req, ct).ConfigureAwait(false))
                {
                    if (!r.IsSuccessStatusCode) throw new ApiException((int)r.StatusCode, Explain((int)r.StatusCode, null));
                    return await r.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                }
            }
        }

        /// <summary>Taille totale du fichier annoncée par la réponse, 0 si inconnue.</summary>
        public static long TotalLength(HttpResponseMessage r)
        {
            if (r.StatusCode == HttpStatusCode.PartialContent)
            {
                var range = r.Content.Headers.ContentRange;
                return range != null && range.Length.HasValue ? range.Length.Value : 0;
            }
            return r.Content.Headers.ContentLength ?? 0;
        }

        public async Task<long> ProbeSize(string assetId, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(JsonTimeout);
                using (var r = await OpenOriginal(assetId, 0, 0, cts.Token)) return TotalLength(r);
            }
        }

        public async Task<UploadCheck> CheckUpload(string sha1Base64, CancellationToken ct)
        {
            var body = new Dictionary<string, object> { { "assets", new[] {
                new Dictionary<string, object> { { "id", "1" }, { "checksum", sha1Base64 } } } } };
            object r = Json.List(Json.Get(await Send(HttpMethod.Post, "/assets/bulk-upload-check", body, ct), "results")).FirstOrDefault();
            var c = new UploadCheck();
            if (Json.Str(r, "action") == "reject")
            {
                if (Json.Str(r, "reason") != "duplicate") throw new ApiException(400, L.T("Format de fichier refusé par Immich.", "File format refused by Immich."));
                c.ExistingId = Json.Str(r, "assetId");
                c.Trashed = Json.Bool(r, "isTrashed");
            }
            return c;
        }

        public Task RestoreFromTrash(string id, CancellationToken ct)
        {
            return Send(HttpMethod.Post, "/trash/restore/assets", new Dictionary<string, object> { { "ids", new[] { id } } }, ct);
        }

        public async Task<string> Upload(Stream file, string name, DateTime createdUtc, DateTime modifiedUtc, string sha1Base64, CancellationToken ct)
        {
            bool legacy = await Major(ct) < 3;    // deviceAssetId et deviceId étaient obligatoires, puis ont disparu
            for (int attempt = 0; ; attempt++)
            {
                file.Position = 0;
                using (var form = new MultipartFormDataContent("----ImmichDrive" + Guid.NewGuid().ToString("N")))
                using (var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/assets"))
                {
                    if (legacy)
                    {
                        AddField(form, "deviceAssetId", name + "-" + modifiedUtc.Ticks);
                        AddField(form, "deviceId", "ImmichDrive");
                    }
                    AddField(form, "fileCreatedAt", createdUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                    AddField(form, "fileModifiedAt", modifiedUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                    AddField(form, "filename", name);
                    var part = new StreamContent(new KeepOpen(file), 256 * 1024);
                    // Les navigateurs envoient le nom en UTF-8 brut ; .NET écrit les en-têtes en Latin-1, d'où la double conversion.
                    string raw = Encoding.GetEncoding(28591).GetString(Encoding.UTF8.GetBytes(name));
                    part.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"assetData\"; filename=\"" + raw + "\"");
                    part.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");
                    form.Add(part);
                    req.Content = form;
                    req.Headers.Add("x-immich-checksum", sha1Base64);

                    using (var res = await http.SendAsync(req, ct))
                    {
                        string text = await res.Content.ReadAsStringAsync();
                        if (res.IsSuccessStatusCode)
                        {
                            string id = Json.Str(Json.Parse(text), "id");
                            if (id == null) throw new ApiException(500, L.T("Réponse inattendue du serveur après l'envoi.", "Unexpected server response after the upload."));
                            return id;
                        }
                        if (res.StatusCode != HttpStatusCode.BadRequest || attempt > 0)
                            throw new ApiException((int)res.StatusCode, Explain((int)res.StatusCode, text));
                        legacy = !legacy;
                    }
                }
            }
        }

        static void AddField(MultipartFormDataContent form, string name, string value)
        {
            var c = new ByteArrayContent(Encoding.UTF8.GetBytes(value));
            c.Headers.TryAddWithoutValidation("Content-Disposition", "form-data; name=\"" + name + "\"");
            form.Add(c);
        }

        /// <summary>Empêche HttpClient de fermer le fichier : il reste verrouillé jusqu'à la fin de l'opération.</summary>
        class KeepOpen : Stream
        {
            readonly Stream s;
            public KeepOpen(Stream s) { this.s = s; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return true; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return s.Length; } }
            public override long Position { get { return s.Position; } set { s.Position = value; } }
            public override void Flush() { }
            public override int Read(byte[] b, int o, int c) { return s.Read(b, o, c); }
            public override long Seek(long o, SeekOrigin w) { return s.Seek(o, w); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
            public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
        }

        // ---------- transport ----------

        async Task<object> Send(HttpMethod method, string path, object body, CancellationToken ct)
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            using (var req = new HttpRequestMessage(method, BaseUrl + path))
            {
                cts.CancelAfter(JsonTimeout);
                if (body != null) req.Content = new StringContent(Json.Write(body), Encoding.UTF8, "application/json");
                try
                {
                    using (var res = await http.SendAsync(req, cts.Token).ConfigureAwait(false))
                    {
                        string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!res.IsSuccessStatusCode) throw new ApiException((int)res.StatusCode, Explain((int)res.StatusCode, text));
                        if (text.Length == 0) return null;
                        try { return Json.Parse(text); }
                        catch (ArgumentException) { throw new ApiException(502, L.T("Le serveur a renvoyé une réponse illisible (proxy ?).", "The server sent an unreadable response (proxy?).")); }
                    }
                }
                catch (OperationCanceledException)
                {
                    if (ct.IsCancellationRequested) throw;
                    throw new HttpRequestException(L.T("Le serveur ne répond pas.", "The server is not responding."));
                }
            }
        }

        static string Explain(int code, string body)
        {
            string detail = null;
            try
            {
                object m = Json.Get(Json.Parse(body ?? ""), "message");
                detail = m is string ? (string)m : string.Join(", ", Json.List(m));
            }
            catch (ArgumentException) { }
            switch (code)
            {
                case 401: return L.T("Clé API refusée par le serveur.", "API key refused by the server.");
                case 403: return L.T("La clé API n'a pas la permission nécessaire.", "The API key lacks the required permission.") + (string.IsNullOrEmpty(detail) ? "" : " (" + detail + ")");
                default: return L.T("Erreur " + code + " du serveur" + (string.IsNullOrEmpty(detail) ? "." : " : " + detail), "Server error " + code + (string.IsNullOrEmpty(detail) ? "." : ": " + detail));
            }
        }
    }
}
