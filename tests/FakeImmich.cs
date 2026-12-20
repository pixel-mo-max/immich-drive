// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace ImmichDrive.Tests
{
    class FakeAsset { public string Id, Name, Sha; public byte[] Data; public bool Trashed, HiddenFromSearch; public long? ReportedSize; }
    class FakeAlbum { public string Id, Name; public List<string> Assets = new List<string>(); public int Version; }

    /// <summary>Serveur Immich minimal en mémoire, d'après la spécification OpenAPI (comportements v2 et v4).</summary>
    class FakeImmich : IDisposable
    {
        public const string Key = "cle-de-test";
        public readonly ConcurrentDictionary<string, FakeAsset> Assets = new ConcurrentDictionary<string, FakeAsset>();
        public readonly ConcurrentDictionary<string, FakeAlbum> Albums = new ConcurrentDictionary<string, FakeAlbum>();
        public readonly ConcurrentQueue<string> Requests = new ConcurrentQueue<string>();
        public int Major = 4;
        public volatile bool ThumbnailGarbage;
        public volatile bool CutDownloads;     // coupe chaque premier téléchargement à mi-chemin
        readonly ConcurrentDictionary<string, bool> cut = new ConcurrentDictionary<string, bool>();
        readonly HttpListener listener = new HttpListener();
        public readonly string Url;

        public FakeImmich(int port)
        {
            Url = "http://localhost:" + port;
            listener.Prefixes.Add(Url + "/");
            listener.Start();
            Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await listener.GetContextAsync(); } catch (Exception) { return; }
                    var ignored = Task.Run(() => Handle(c));
                }
            });
        }

        public void Dispose() { listener.Close(); }

        public FakeAsset AddAsset(string name, byte[] data, string album = null)
        {
            string sha;
            using (var h = SHA1.Create()) sha = Convert.ToBase64String(h.ComputeHash(data));
            var a = new FakeAsset { Id = Guid.NewGuid().ToString(), Name = name, Data = data, Sha = sha };
            Assets[a.Id] = a;
            if (album != null) { Albums[album].Assets.Add(a.Id); Albums[album].Version++; }
            return a;
        }

        public FakeAlbum AddAlbum(string name)
        {
            var a = new FakeAlbum { Id = Guid.NewGuid().ToString(), Name = name };
            Albums[a.Id] = a;
            return a;
        }

        Dictionary<string, object> Album(FakeAlbum a)
        {
            return new Dictionary<string, object> { { "id", a.Id }, { "albumName", a.Name }, { "assetCount", Live(a).Count }, { "updatedAt", "v" + a.Version }, { "shared", false } };
        }
        List<FakeAsset> Live(FakeAlbum a) { lock (a) return a.Assets.Select(i => Assets[i]).Where(x => !x.Trashed).ToList(); }
        static Dictionary<string, object> Asset(FakeAsset a)
        {
            return new Dictionary<string, object> { { "id", a.Id }, { "originalFileName", a.Name }, { "checksum", a.Sha }, { "isTrashed", a.Trashed },
                { "fileCreatedAt", "2023-07-14T10:20:30.000Z" }, { "fileModifiedAt", "2023-07-15T10:20:30.000Z" },
                { "exifInfo", new Dictionary<string, object> { { "fileSizeInByte", a.ReportedSize ?? a.Data.Length } } } };
        }

        void Handle(HttpListenerContext c)
        {
            try
            {
                string path = c.Request.Url.AbsolutePath, m = c.Request.HttpMethod;
                Requests.Enqueue(m + " " + c.Request.RawUrl);
                if (path == "/api/server/ping") { Reply(c, 200, new Dictionary<string, object> { { "res", "pong" } }); return; }
                if (c.Request.Headers["x-api-key"] != Key) { Reply(c, 401, new Dictionary<string, object> { { "message", "Invalid API key" } }); return; }
                byte[] raw;
                using (var ms = new MemoryStream()) { c.Request.InputStream.CopyTo(ms); raw = ms.ToArray(); }
                object body = raw.Length > 0 && (c.Request.ContentType ?? "").StartsWith("application/json") ? Json.Parse(Encoding.UTF8.GetString(raw)) : null;
                string[] p = path.Substring(5).Split('/');
                var q = c.Request.QueryString;

                if (path == "/api/server/version") Reply(c, 200, new Dictionary<string, object> { { "major", Major }, { "minor", 0 }, { "patch", 0 } });
                else if (path == "/api/server/media-types") Reply(c, 200, new Dictionary<string, object> { { "image", new[] { ".jpg", ".png" } }, { "video", new[] { ".mp4" } }, { "sidecar", new[] { ".xmp" } } });
                else if (path == "/api/api-keys/me") Reply(c, 200, new Dictionary<string, object> { { "permissions", new[] { "album.read", "asset.read", "asset.download" } } });
                else if (path == "/api/albums" && q["shared"] != null && Major >= 3) Reply(c, 400, null);
                else if (path == "/api/albums") Reply(c, 200, Albums.Values.Where(a => q["assetId"] == null || a.Assets.Contains(q["assetId"])).Select(Album).ToArray());
                else if (p[0] == "albums" && p.Length == 2)
                {
                    FakeAlbum a;
                    if (!Albums.TryGetValue(p[1], out a)) { Reply(c, 400, new Dictionary<string, object> { { "message", "Not found or no album.read access" } }); return; }
                    var d = Album(a);
                    if (Major < 3) d["assets"] = Live(a).Select(Asset).ToArray();
                    Reply(c, 200, d);
                }
                else if (p[0] == "albums" && p[2] == "assets")
                {
                    FakeAlbum a = Albums[p[1]];
                    var res = new List<object>();
                    lock (a)
                        foreach (string id in Json.List(Json.Get(body, "ids")).Select(x => x.ToString()))
                        {
                            bool has = a.Assets.Contains(id);
                            if (m == "PUT" && !has) a.Assets.Add(id);
                            if (m == "DELETE") a.Assets.Remove(id);
                            res.Add(m == "PUT" == has ? new Dictionary<string, object> { { "id", id }, { "success", false }, { "error", has ? "duplicate" : "not_found" } }
                                                      : new Dictionary<string, object> { { "id", id }, { "success", true } });
                        }
                    a.Version++;
                    Reply(c, 200, res);
                }
                else if (path == "/api/search/metadata")
                {
                    int page = (int)Json.Num(body, "page"), size = 3;       // petites pages pour éprouver la pagination
                    var all = Live(Albums[Json.List(Json.Get(body, "albumIds")).First().ToString()]).Where(a => !a.HiddenFromSearch).ToList();
                    Reply(c, 200, new Dictionary<string, object> { { "assets", new Dictionary<string, object> {
                        { "items", all.Skip((page - 1) * size).Take(size).Select(Asset).ToArray() },
                        { "nextPage", all.Count > page * size ? (page + 1).ToString() : null } } } });
                }
                else if (path == "/api/timeline/buckets") Reply(c, 200, new[] { new Dictionary<string, object> { { "timeBucket", "2023-07-01" }, { "count", 1 } } });
                else if (path == "/api/timeline/bucket") Reply(c, 200, new Dictionary<string, object> { { "id", Live(Albums[q["albumId"]]).Select(a => a.Id).ToArray() } });
                else if (path == "/api/assets/bulk-upload-check")
                {
                    string sha = Json.Str(Json.List(Json.Get(body, "assets")).First(), "checksum");
                    FakeAsset a = Assets.Values.FirstOrDefault(x => x.Sha == sha);
                    var r = new Dictionary<string, object> { { "id", "1" }, { "action", a == null ? "accept" : "reject" } };
                    if (a != null) { r["reason"] = "duplicate"; r["assetId"] = a.Id; r["isTrashed"] = a.Trashed; }
                    Reply(c, 200, new Dictionary<string, object> { { "results", new[] { r } } });
                }
                else if (path == "/api/trash/restore/assets")
                {
                    foreach (object id in Json.List(Json.Get(body, "ids"))) Assets[id.ToString()].Trashed = false;
                    Reply(c, 200, new Dictionary<string, object> { { "count", 1 } });
                }
                else if (path == "/api/assets" && m == "POST") Upload(c, raw);
                else if (p[0] == "assets" && p.Length == 2) Reply(c, 200, Asset(Assets[p[1]]));
                else if (p[0] == "assets" && p[2] == "thumbnail") Thumbnail(c, q["size"] == "preview");
                else if (p[0] == "assets" && p[2] == "original") Download(c, Assets[p[1]]);
                else Reply(c, 404, null);
            }
            catch (Exception e)
            {
                Requests.Enqueue("EXCEPTION " + e);
                try { c.Response.StatusCode = 500; c.Response.Close(); } catch (Exception) { }
            }
        }

        void Upload(HttpListenerContext c, byte[] raw)
        {
            Encoding latin = Encoding.GetEncoding(28591);
            string text = latin.GetString(raw), boundary = "--" + c.Request.ContentType.Split(new[] { "boundary=" }, StringSplitOptions.None)[1].Trim('"');
            var fields = new Dictionary<string, string>();
            string fileName = null;
            byte[] data = null;
            foreach (string part in text.Split(new[] { boundary }, StringSplitOptions.None).Skip(1))
            {
                int split = part.IndexOf("\r\n\r\n");
                if (split < 0) continue;
                string head = part.Substring(0, split), content = part.Substring(split + 4, part.Length - split - 6);
                string name = head.Split(new[] { " name=\"" }, StringSplitOptions.None)[1].Split('"')[0];
                if (name == "assetData")
                {
                    fileName = Encoding.UTF8.GetString(latin.GetBytes(head.Split(new[] { "filename=\"" }, StringSplitOptions.None)[1].Split('"')[0]));
                    data = latin.GetBytes(content);
                }
                else fields[name] = content;
            }
            if (Major < 3 != fields.ContainsKey("deviceAssetId")) { Reply(c, 400, new Dictionary<string, object> { { "message", "bad fields" } }); return; }
            FakeAsset a = AddAsset(fileName, data);
            if (c.Request.Headers["x-immich-checksum"] != a.Sha) { Reply(c, 400, new Dictionary<string, object> { { "message", "checksum" } }); return; }
            Reply(c, 201, new Dictionary<string, object> { { "id", a.Id }, { "status", "created" } });
        }

        void Download(HttpListenerContext c, FakeAsset a)
        {
            long from = 0, to = a.Data.Length - 1;
            string range = c.Request.Headers["Range"];
            if (range != null)
            {
                string[] r = range.Substring(6).Split('-');
                from = long.Parse(r[0]);
                if (r[1] != "") to = Math.Min(to, long.Parse(r[1]));
                c.Response.StatusCode = 206;
                c.Response.Headers["Content-Range"] = "bytes " + from + "-" + to + "/" + a.Data.Length;
            }
            c.Response.ContentLength64 = to - from + 1;
            if (CutDownloads && cut.TryAdd(a.Id, true))
            {
                c.Response.OutputStream.Write(a.Data, (int)from, (int)(to - from) / 2);
                c.Response.OutputStream.Flush();
                c.Response.Abort();
                return;
            }
            c.Response.OutputStream.Write(a.Data, (int)from, (int)(to - from + 1));
            c.Response.Close();
        }

        /// <summary>Image orange au format 3:2 ; ThumbnailGarbage imite un WebP que Windows ne saurait pas lire.</summary>
        void Thumbnail(HttpListenerContext c, bool preview)
        {
            byte[] b;
            if (ThumbnailGarbage && !preview) b = Encoding.ASCII.GetBytes("RIFF....WEBPillisible");
            else
                using (var bmp = new System.Drawing.Bitmap(preview ? 1440 : 375, preview ? 960 : 250))
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                using (var ms = new MemoryStream())
                {
                    g.Clear(System.Drawing.Color.FromArgb(240, 120, 20));
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    b = ms.ToArray();
                }
            c.Response.ContentLength64 = b.Length;
            c.Response.OutputStream.Write(b, 0, b.Length);
            c.Response.Close();
        }

        static void Reply(HttpListenerContext c, int code, object body)
        {
            byte[] b = body == null ? new byte[0] : Encoding.UTF8.GetBytes(Json.Write(body));
            c.Response.StatusCode = code;
            c.Response.ContentType = "application/json";
            c.Response.ContentLength64 = b.Length;
            c.Response.OutputStream.Write(b, 0, b.Length);
            c.Response.Close();
        }
    }
}
