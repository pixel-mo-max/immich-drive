// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Windows.Foundation;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;

namespace ImmichDrive
{
    /// <summary>Un dossier déclaré à Windows comme dossier cloud. Répond aux demandes de contenu de l'Explorateur et des programmes.</summary>
    public class SyncRoot : IDisposable
    {
        const string Provider = "ImmichDrive";
        const int StatusUnsuccessful = unchecked((int)0xC000CF12);
        const int StatusNetworkUnavailable = unchecked((int)0xC000CF11);
        const int ChunkSize = 1024 * 1024;      // multiple de 4 Ko, imposé par Windows

        public readonly string FolderPath, RootKey;
        readonly ImmichClient client;
        readonly Native.CallbackRegistration[] table;   // doit rester référencé tant que la connexion est ouverte
        readonly ConcurrentDictionary<long, CancellationTokenSource> transfers = new ConcurrentDictionary<long, CancellationTokenSource>();
        readonly CancellationTokenSource stopping = new CancellationTokenSource();
        long connection;
        bool connected;

        /// <summary>(chemin, identifiant, erreur ou null)</summary>
        public event Action<string, string, Exception> Downloaded;
        /// <summary>La taille réelle du fichier diffère de celle annoncée par Immich.</summary>
        public event Action<string, long> SizeMismatch;

        public SyncRoot(string path, string key, ImmichClient client)
        {
            FolderPath = path;
            RootKey = key;
            this.client = client;
            table = new[] {
                new Native.CallbackRegistration { Type = 0, Callback = OnFetchData },
                new Native.CallbackRegistration { Type = 2, Callback = OnCancelFetch },
                new Native.CallbackRegistration { Type = 0xFFFFFFFF }
            };
        }

        static string FullId(string key) { return Provider + "!" + WindowsIdentity.GetCurrent().User.Value + "!" + Settings.InstanceKey + key; }

        public async Task Start(string displayName)
        {
            Directory.CreateDirectory(FolderPath);
            string exe = System.Reflection.Assembly.GetEntryAssembly().Location;
            var info = new StorageProviderSyncRootInfo
            {
                Id = FullId(RootKey),
                Path = await Wait(StorageFolder.GetFolderFromPathAsync(FolderPath)),
                DisplayNameResource = displayName,
                IconResource = exe + ",0",
                HydrationPolicy = StorageProviderHydrationPolicy.Full,
                HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
                PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
                InSyncPolicy = StorageProviderInSyncPolicy.Default,
                HardlinkPolicy = StorageProviderHardlinkPolicy.None,
                ShowSiblingsAsGroup = false,
                AllowPinning = true,
                Version = "1.0",
                Context = CryptographicBuffer.ConvertStringToBinary(RootKey, BinaryStringEncoding.Utf8)
            };
            await Task.Run(() => StorageProviderSyncRootManager.Register(info));
            DeclareThumbnails();
            int hr = Native.CfConnectSyncRoot(FolderPath, table, IntPtr.Zero, 4 /* REQUIRE_FULL_FILE_PATH */, out connection);
            if (hr < 0) throw new IOException(L.T("Connexion du dossier à Windows impossible (0x", "Could not connect the folder to Windows (0x") + hr.ToString("X8") + ").", hr);
            connected = true;
        }

        /// <summary>Indique à l'Explorateur quelle classe COM fournit les miniatures de ce dossier.</summary>
        void DeclareThumbnails()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\" + FullId(RootKey),
                    RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryRights.SetValue | RegistryRights.QueryValues))
                    k.SetValue("ThumbnailProvider", ThumbnailServer.Clsid.ToString("B"));
            }
            catch (Exception e)
            {
                if (!(e is UnauthorizedAccessException || e is System.Security.SecurityException || e is NullReferenceException)) throw;
                Log.Write(L.T("Miniatures non déclarées à Windows : ", "Thumbnails not registered with Windows: ") + e.Message);
            }
        }

        /// <summary>Le pont await/WinRT habituel exige le SDK Windows ; une simple attente suffit ici.</summary>
        static async Task<T> Wait<T>(IAsyncOperation<T> op)
        {
            while (op.Status == AsyncStatus.Started) await Task.Delay(10);
            return op.GetResults();
        }

        public static void Unregister(string key)
        {
            try { StorageProviderSyncRootManager.Unregister(FullId(key)); }
            catch (Exception e) { Log.Write(L.T("Désinscription de " + key + " : ", "Unregistering " + key + ": ") + e.Message); }
        }

        public void Dispose()
        {
            stopping.Cancel();
            if (connected) { connected = false; Native.CfDisconnectSyncRoot(connection); }
        }

        // Une exception qui sortirait d'un rappel natif ferait tomber le processus.
        void OnFetchData(IntPtr infoPtr, IntPtr paramPtr)
        {
            try
            {
                var info = (Native.CallbackInfo)Marshal.PtrToStructure(infoPtr, typeof(Native.CallbackInfo));
                long offset = Marshal.ReadInt64(paramPtr, 16), length = Marshal.ReadInt64(paramPtr, 24);
                var idBytes = new byte[info.FileIdentityLength];
                if (idBytes.Length > 0) Marshal.Copy(info.FileIdentity, idBytes, 0, idBytes.Length);
                string identity = Encoding.UTF8.GetString(idBytes);
                string path = Marshal.PtrToStringUni(info.VolumeDosName) + Marshal.PtrToStringUni(info.NormalizedPath);
                var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                transfers[info.TransferKey] = cts;
                Task.Run(() => Fetch(info, identity, path, offset, length, cts));
            }
            catch (Exception e) { Log.Write(L.T("Demande de contenu illisible : ", "Unreadable content request: ") + e); }
        }

        void OnCancelFetch(IntPtr infoPtr, IntPtr paramPtr)
        {
            try
            {
                var info = (Native.CallbackInfo)Marshal.PtrToStructure(infoPtr, typeof(Native.CallbackInfo));
                CancellationTokenSource cts;
                if (transfers.TryRemove(info.TransferKey, out cts)) cts.Cancel();
            }
            catch (Exception e) { Log.Write(L.T("Annulation : ", "Cancellation: ") + e); }
        }

        async Task Fetch(Native.CallbackInfo info, string identity, string path, long offset, long length, CancellationTokenSource cts)
        {
            long position = offset, end = offset + length;
            Exception failure = null;
            IntPtr native = Marshal.AllocHGlobal(ChunkSize);
            try
            {
                if (!identity.StartsWith("a:")) throw new IOException(L.T("Fichier virtuel sans identifiant Immich.", "Virtual file without an Immich ID."));
                string assetId = identity.Substring(2);
                var buffer = new byte[ChunkSize];
                int failures = 0;
                while (position < end)
                {
                    long before = position;
                    try
                    {
                        // Windows abandonne après 60 s sans nouvelles : chaque étape doit répondre avant.
                        using (HttpResponseMessage r = await Timed(client.OpenOriginal(assetId, position, end - 1, cts.Token), cts.Token))
                        {
                            long total = ImmichClient.TotalLength(r);
                            if (total > 0 && total != info.FileSize)
                            {
                                var mismatch = SizeMismatch;
                                if (mismatch != null) mismatch(assetId, total);
                                throw new InvalidDataException(L.T("La taille du fichier a changé sur le serveur ; réessayez dans un instant.", "The file size changed on the server; try again in a moment."));
                            }
                            using (Stream body = await r.Content.ReadAsStreamAsync())
                            {
                                long skip = r.StatusCode == HttpStatusCode.PartialContent ? 0 : position;   // serveur ou proxy sans reprise
                                while (skip > 0)
                                {
                                    int n = await Timed(body.ReadAsync(buffer, 0, (int)Math.Min(skip, ChunkSize), cts.Token), cts.Token);
                                    if (n == 0) throw new IOException(L.T("Téléchargement interrompu.", "Download interrupted."));
                                    skip -= n;
                                    Native.CfReportProviderProgress(info.ConnectionKey, info.TransferKey, info.FileSize, position);
                                }
                                while (position < end)
                                {
                                    int want = (int)Math.Min(ChunkSize, end - position), have = 0;
                                    while (have < want)
                                    {
                                        int n = await Timed(body.ReadAsync(buffer, have, want - have, cts.Token), cts.Token);
                                        if (n == 0) throw new IOException(L.T("Téléchargement interrompu.", "Download interrupted."));
                                        have += n;
                                        if (have < want) Native.CfReportProviderProgress(info.ConnectionKey, info.TransferKey, info.FileSize, position + have);
                                    }
                                    Marshal.Copy(buffer, 0, native, have);
                                    int hr = Transfer(info, native, position, have, 0);
                                    if (hr < 0) throw new InvalidDataException(L.T("Windows a refusé les données (0x", "Windows refused the data (0x") + hr.ToString("X8") + ").");
                                    position += have;
                                    Native.CfReportProviderProgress(info.ConnectionKey, info.TransferKey, info.FileSize, position);
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        bool network = e is HttpRequestException || e is TimeoutException || (e is IOException && !(e is InvalidDataException)) || e is WebException;
                        if (cts.IsCancellationRequested || !network) throw;
                        failures = position > before ? 1 : failures + 1;
                        if (failures >= 3) throw;
                    }
                    if (position < end) await Task.Delay(1000, cts.Token);
                }
            }
            catch (Exception e) { failure = e; }
            finally { Marshal.FreeHGlobal(native); }

            CancellationTokenSource removed;
            transfers.TryRemove(info.TransferKey, out removed);
            if (failure != null && position < end)
                Transfer(info, IntPtr.Zero, position, end - position, failure is HttpRequestException || failure is TimeoutException ? StatusNetworkUnavailable : StatusUnsuccessful);
            if (failure is OperationCanceledException) return;
            var done = Downloaded;
            if (done != null) done(path, identity, failure);
        }

        static async Task<T> Timed<T>(Task<T> task, CancellationToken ct)
        {
            if (!task.IsCompleted && await Task.WhenAny(task, Task.Delay(45000, ct)) != task)
            {
                // La réponse tardive éventuelle est libérée sans être utilisée.
                var ignored = task.ContinueWith(t =>
                {
                    if (t.IsFaulted) { var seen = t.Exception; }
                    else if (t.Status == TaskStatus.RanToCompletion && t.Result is IDisposable) ((IDisposable)t.Result).Dispose();
                });
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException(L.T("Le serveur ne répond pas.", "The server is not responding."));
            }
            return await task;
        }

        static int Transfer(Native.CallbackInfo info, IntPtr data, long offset, long length, int status)
        {
            var op = new Native.OperationInfo
            {
                StructSize = (uint)Marshal.SizeOf(typeof(Native.OperationInfo)),
                Type = 0,
                ConnectionKey = info.ConnectionKey,
                TransferKey = info.TransferKey,
                RequestKey = info.RequestKey
            };
            var p = new Native.TransferDataParams { ParamSize = 40, CompletionStatus = status, Buffer = data, Offset = offset, Length = length };
            return Native.CfExecute(ref op, ref p);
        }
    }
}
