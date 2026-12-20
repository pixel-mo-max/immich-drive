// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ImmichDrive.Tests
{
    /// <summary>Essais de bout en bout : faux serveur Immich, vrais fichiers virtuels Windows.
    /// Crée puis supprime un dossier temporaire dans le profil utilisateur.</summary>
    static class Program
    {
        static int failed;
        static readonly Random Rng = new Random(1);

        static byte[] Bytes(int n) { var b = new byte[n]; Rng.NextBytes(b); return b; }

        static void Check(string label, bool ok)
        {
            Console.WriteLine((ok ? "  ok     " : "  ECHEC  ") + label);
            if (!ok) failed++;
        }

        static void Until(string label, Func<bool> condition, int seconds = 25)
        {
            var w = Stopwatch.StartNew();
            while (w.Elapsed.TotalSeconds < seconds)
            {
                try { if (condition()) { Check(label + " (" + w.Elapsed.TotalSeconds.ToString("0.0") + " s)", true); return; } }
                catch (IOException) { }
                Thread.Sleep(100);
            }
            Check(label, false);
        }

        static bool Virtual(string p) { return File.Exists(p) && !Cloud.IsHydrated(File.GetAttributes(p)); }
        static string Sha(byte[] b) { using (var h = SHA1.Create()) return Convert.ToBase64String(h.ComputeHash(b)); }

        /// <summary>Lecture par un autre programme, comme le ferait une visionneuse.</summary>
        static string ExternalSha(string path)
        {
            var p = Process.Start(new ProcessStartInfo("certutil.exe", "-hashfile \"" + path + "\" SHA1") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            string hex = o.Split('\n').Select(l => l.Trim().Replace(" ", "")).FirstOrDefault(l => l.Length == 40);
            return hex == null ? o : Convert.ToBase64String(Enumerable.Range(0, 20).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray());
        }

        static string ExternalThumb(string path, int size)
        {
            var p = Process.Start(new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location, "--thumb \"" + path + "\" " + size)
                { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true });
            string o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if (!o.EndsWith("orange")) Console.WriteLine("         " + o);
            return o;
        }

        /// <summary>Tests.exe --serve : faux serveur seul, pour essayer l'interface (clé : cle-de-test).</summary>
        static int Serve()
        {
            using (var server = new FakeImmich(47100))
            {
                foreach (string name in new[] { "Vacances en Bretagne", "Anniversaire de Léa", "Randonnées", "Travaux maison" })
                {
                    FakeAlbum a = server.AddAlbum(name);
                    for (int i = 1; i <= 4; i++) server.AddAsset("IMG_" + i + ".jpg", Bytes(200000 * i), a.Id);
                }
                Console.WriteLine(server.Url);
                Thread.Sleep(240000);
            }
            return 0;
        }

        static int Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            if (args.Contains("--serve")) return Serve();
            if (args.Length == 3 && args[0] == "--thumb") return ShellThumbnail.Describe(args[1], int.Parse(args[2]));
            Cloud.Init();
            string work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "ImmichDriveTest-" + Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(work);
            try
            {
                foreach (int major in new[] { 4, 2 }) Run(Path.Combine(work, "v" + major), major).GetAwaiter().GetResult();
            }
            catch (Exception e) { Console.WriteLine(e); failed++; }
            finally
            {
                try { Directory.Delete(work, true); } catch (Exception e) { Console.WriteLine("Nettoyage : " + e.Message); failed++; }
            }
            Console.WriteLine(failed == 0 ? "TOUT EST BON" : failed + " ECHEC(S)");
            return failed;
        }

        static async Task Run(string work, int major)
        {
            Console.WriteLine("== Immich v" + major);
            Settings.Dir = Path.Combine(work, "data");
            using (var server = new FakeImmich(47000 + major) { Major = major })
            {
                string url = await ImmichClient.ResolveUrl("localhost:" + (47000 + major) + "/");
                Check("adresse trouvée sans http ni /api", url == server.Url + "/api");
                try { using (var bad = new ImmichClient(url, "mauvaise")) await bad.CheckKey(CancellationToken.None); Check("mauvaise clé refusée", false); }
                catch (ApiException e) { Check("mauvaise clé refusée", e.Status == 401); }

                FakeAlbum ete = server.AddAlbum("Été 2023: plage"), autre = server.AddAlbum("Autre");
                FakeAsset a1 = server.AddAsset("IMG_1.jpg", Bytes(3000000), ete.Id);
                FakeAsset a1b = server.AddAsset("IMG_1.jpg", Bytes(5000), ete.Id);
                FakeAsset vid = server.AddAsset("vidéo.mp4", Bytes(9000001), ete.Id);
                FakeAsset small = server.AddAsset("petit.png", Bytes(10), ete.Id);
                FakeAsset member = server.AddAsset("ami.jpg", Bytes(7000), ete.Id);
                member.HiddenFromSearch = true;

                var settings = new Settings { ServerUrl = url, MainFolder = Path.Combine(work, "Immich"), PollSeconds = 15 };
                settings.SetApiKey(FakeImmich.Key);
                Check("clé chiffrée dans les réglages", settings.GetApiKey() == FakeImmich.Key && !settings.ApiKeyProtected.Contains(FakeImmich.Key));
                var client = new ImmichClient(url, settings.GetApiKey());
                Check("permissions manquantes signalées", (await client.CheckKey(CancellationToken.None)).Contains("asset.upload"));
                var engine = new SyncEngine(settings, client);
                bool? answer = null;
                int asked = 0;
                engine.ConfirmRemovals = (n, c) => { asked++; return Task.FromResult(answer == true); };
                engine.Start();
                Until("liste des albums", () => engine.RemoteAlbums.Count == 2);
                await engine.Link(engine.RemoteAlbums.First(a => a.Id == ete.Id), null);
                string dir = Path.Combine(settings.MainFolder, "Été 2023_ plage");
                Func<string, string> f = n => Path.Combine(dir, n);

                // --- descente
                Until("5 fichiers virtuels, dont celui d'un autre membre", () => Directory.GetFiles(dir).Length == 5);
                Check("noms en double distingués", File.Exists(f("IMG_1.jpg")) && File.Exists(f("IMG_1 (2).jpg")));
                string big = new FileInfo(f("IMG_1.jpg")).Length == 3000000 ? f("IMG_1.jpg") : f("IMG_1 (2).jpg");
                Check("tailles réelles affichées, rien sur le disque", new FileInfo(f("vidéo.mp4")).Length == 9000001 && Directory.GetFiles(dir).All(Virtual));
                Check("date de prise de vue", File.GetCreationTimeUtc(big) == new DateTime(2023, 7, 14, 10, 20, 30));
                Until("dossier marqué à jour", () => Cloud.GetInfo(dir) != null && Cloud.GetInfo(dir).InSync);
                Check("aucun original téléchargé", !server.Requests.Any(r => r.Contains("/original")));

                // --- miniatures, demandées au Shell par un autre programme
                Check("miniature d'un fichier virtuel", ExternalThumb(big, 96) == "96x64 orange");
                Check("grande miniature", ExternalThumb(f("vidéo.mp4"), 512) == "512x341 orange");
                server.ThumbnailGarbage = true;
                Check("miniature illisible : repli sur l'aperçu", ExternalThumb(f("ami.jpg"), 96) == "96x64 orange");
                server.ThumbnailGarbage = false;
                Check("les miniatures ne téléchargent pas les originaux", Directory.GetFiles(dir).All(Virtual) && !server.Requests.Any(r => r.Contains("/original")));

                // --- ouverture
                Check("ouverture par un autre programme", ExternalSha(big) == a1.Sha);
                Check("le fichier est maintenant sur le disque", !Virtual(big));
                Check("petit fichier (10 octets)", ExternalSha(f("petit.png")) == small.Sha);
                server.CutDownloads = true;
                Check("téléchargement repris après coupure", ExternalSha(f("vidéo.mp4")) == vid.Sha);
                server.CutDownloads = false;

                // --- libérer / conserver
                Cloud.SetPin(big, false);
                Until("« Libérer de l'espace »", () => Virtual(big));
                Check("rouvrir après libération", ExternalSha(big) == a1.Sha);
                Thread.Sleep(4000);
                Check("le fichier rouvert reste sur le disque", !Virtual(big));
                await engine.SetAlbumPinned(ete.Id, false);
                Until("album entièrement virtuel", () => Directory.GetFiles(dir).All(Virtual));
                await engine.SetAlbumPinned(ete.Id, true);
                Until("album entièrement conservé", () => !Directory.GetFiles(dir).Any(Virtual));
                FakeAsset late = server.AddAsset("tardif.jpg", Bytes(6000), ete.Id);
                Until("nouveauté distante, conservée comme son dossier", () => File.Exists(f("tardif.jpg")) && !Virtual(f("tardif.jpg")), 40);

                // --- envoi
                byte[] neuf = Bytes(2500000);
                File.WriteAllBytes(f("nouvelle é€.jpg"), neuf);
                Until("nouveau fichier envoyé avec son nom", () => server.Assets.Values.Any(a => a.Sha == Sha(neuf) && a.Name == "nouvelle é€.jpg" && ete.Assets.Contains(a.Id)));
                Until("et associé", () => { var i = Cloud.GetInfo(f("nouvelle é€.jpg")); return i != null && i.InSync; });
                Directory.CreateDirectory(f("sous-dossier"));
                byte[] sub = Bytes(3000);
                File.WriteAllBytes(f(@"sous-dossier\lecture seule.jpg"), sub);
                File.SetAttributes(f(@"sous-dossier\lecture seule.jpg"), FileAttributes.ReadOnly);
                Until("fichier en lecture seule dans un sous-dossier", () => { var i = Cloud.GetInfo(f(@"sous-dossier\lecture seule.jpg")); return i != null && server.Assets.Values.Any(a => a.Sha == Sha(sub) && ete.Assets.Contains(a.Id)); });
                File.WriteAllText(f("notes.txt"), "texte");
                int count = server.Assets.Count;
                FakeAsset trashed = server.AddAsset("corbeille.jpg", Bytes(4000));
                trashed.Trashed = true;
                File.WriteAllBytes(f("depuis corbeille.jpg"), trashed.Data);
                Until("doublon en corbeille restauré", () => !trashed.Trashed && ete.Assets.Contains(trashed.Id) && Cloud.GetInfo(f("depuis corbeille.jpg")) != null);
                Check("aucun doublon créé, fichier .txt ignoré", server.Assets.Count == count + 1 && Cloud.GetInfo(f("notes.txt")) == null);

                // --- modification
                byte[] modif = Bytes(4321);
                File.WriteAllBytes(f("tardif.jpg"), modif);
                Until("fichier modifié envoyé, ancienne version hors de l'album", () => ete.Assets.Any(i => server.Assets[i].Sha == Sha(modif)) && !ete.Assets.Contains(late.Id));
                Check("l'ancienne version reste dans la photothèque", server.Assets.ContainsKey(late.Id) && !late.Trashed);
                Until("version modifiée à jour", () => Cloud.GetInfo(f("tardif.jpg")).InSync);

                // --- renommage, suppression
                File.Move(f("petit.png"), f("renommé.png"));
                File.Delete(f("ami.jpg"));
                Until("suppression locale : retiré de l'album seulement", () => !ete.Assets.Contains(member.Id) && server.Assets.ContainsKey(member.Id));
                engine.SyncNow();
                Thread.Sleep(5000);
                Check("le renommage local ne retire rien", ete.Assets.Contains(small.Id) && File.Exists(f("renommé.png")) && !File.Exists(f("petit.png")));
                Check("le fichier supprimé ne revient pas", !File.Exists(f("ami.jpg")));
                lock (ete) { ete.Assets.Remove(small.Id); ete.Version++; }
                Until("retiré sur Immich : supprimé ici", () => !File.Exists(f("renommé.png")), 40);

                // --- suppressions en masse
                int before = ete.Assets.Count;
                foreach (string p in Directory.GetFiles(dir, "*.*", SearchOption.AllDirectories).Where(p => !p.EndsWith(".txt"))) { File.SetAttributes(p, FileAttributes.Normal); File.Delete(p); }
                Until("suppression totale : confirmation demandée", () => asked > 0);
                Until("réponse Non : tout est restauré", () => Directory.GetFiles(dir).Length == before + 1);
                Check("album distant intact", ete.Assets.Count == before);

                // --- déplacement entre albums, dossier personnel
                string perso = Path.Combine(work, "Perso");
                Check("dossier imbriqué refusé", engine.CheckCustomFolder(Path.Combine(settings.MainFolder, "x")) != null);
                Check("dossier personnel accepté", engine.CheckCustomFolder(perso) == null);
                await engine.Link(engine.RemoteAlbums.First(a => a.Id == autre.Id), perso);
                Until("dossier personnel prêt", () => engine.GetStatus(autre.Id) != null);
                string moved = Directory.GetFiles(dir, "*.mp4")[0];
                await engine.Unlink(autre.Id);
                await engine.Link(engine.RemoteAlbums.First(a => a.Id == autre.Id), null);
                string dir2 = Path.Combine(settings.MainFolder, "Autre");
                Until("second album dans le dossier principal", () => Directory.Exists(dir2) && engine.GetStatus(autre.Id) != null);
                File.Move(moved, Path.Combine(dir2, "vidéo.mp4"));
                Until("fichier virtuel déplacé d'un album à l'autre", () => autre.Assets.Contains(vid.Id) && !ete.Assets.Contains(vid.Id));
                Check("sans le télécharger ni le perdre", File.Exists(Path.Combine(dir2, "vidéo.mp4")));

                // --- taille annoncée fausse
                FakeAsset wrong = server.AddAsset("taille.jpg", Bytes(50000), autre.Id);
                wrong.ReportedSize = 49000;
                Until("fichier à la taille erronée présent", () => File.Exists(Path.Combine(dir2, "taille.jpg")), 40);
                ExternalSha(Path.Combine(dir2, "taille.jpg"));
                Until("taille corrigée, contenu exact", () => new FileInfo(Path.Combine(dir2, "taille.jpg")).Length == 50000 && ExternalSha(Path.Combine(dir2, "taille.jpg")) == wrong.Sha, 40);

                // --- renommages de dossiers, suppression de dossier
                Directory.Move(dir2, dir2 + " bis");
                engine.SyncNow();
                Until("dossier renommé ici : suivi", () => settings.Albums.Any(l => l.LocalPath == dir2 + " bis"));
                Check("sans rien retirer", autre.Assets.Count == 2);
                ete.Name = "Hiver"; ete.Version++;
                dir = Path.Combine(settings.MainFolder, "Hiver");
                Until("album renommé sur Immich : dossier renommé", () => Directory.Exists(dir), 40);

                // --- redémarrage
                engine.Dispose();
                var settings2 = Settings.Load();
                int files = Directory.GetFiles(dir).Length, remote = ete.Assets.Count;
                File.Delete(Directory.GetFiles(dir, "IMG_1*.jpg")[0]);       // supprimé pendant que l'application était fermée
                engine = new SyncEngine(settings2, client);
                engine.Start();
                Until("suppression faite hors connexion prise en compte", () => ete.Assets.Count == remote - 1);
                Check("rien d'autre n'a bougé", Directory.GetFiles(dir).Length == files - 1);

                string kept = Directory.GetFiles(dir, "IMG_1*.jpg")[0];
                ExternalSha(kept);
                await engine.Unlink(ete.Id);
                Check("détachement : virtuels partis, téléchargés conservés", File.Exists(kept) && !Directory.GetFiles(dir).Any(Virtual) && Cloud.GetInfo(kept) == null);
                Check("album distant intact", ete.Assets.Count == remote - 1);
                foreach (string p in Directory.GetFiles(dir2 + " bis")) File.Delete(p);
                Directory.Delete(dir2 + " bis");
                Until("dossier supprimé : album détaché", () => settings2.Albums.Count == 0);
                Check("et intact sur Immich", autre.Assets.Count == 2);
                engine.Dispose();
                client.Dispose();
                foreach (string e in server.Requests.Where(r => r.StartsWith("EXCEPTION"))) Check(e, false);
            }
        }
    }
}
