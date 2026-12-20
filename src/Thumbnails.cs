// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ImmichDrive
{
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid riid, out IntPtr result);
        [PreserveSig] int GetParent(out IntPtr parent);
        [PreserveSig] int GetDisplayName(uint kind, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IntPtr other, uint hint, out int order);
    }

    [ComImport, Guid("7f73be3f-fb79-493c-a6c7-7ee14e245841"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IInitializeWithItem
    {
        [PreserveSig] int Initialize(IShellItem item, uint mode);
    }

    [ComImport, Guid("e357fccd-a995-4576-b01f-234630154e96"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IThumbnailProvider
    {
        [PreserveSig] int GetThumbnail(uint size, out IntPtr bitmap, out int alpha);
    }

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IClassFactory
    {
        [PreserveSig] int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr result);
        [PreserveSig] int LockServer(bool locked);
    }

    /// <summary>Répond à l'Explorateur avec les miniatures d'Immich, sans télécharger les originaux.
    /// L'Explorateur appelle ce processus par COM ; application fermée, il affiche une icône générique.</summary>
    public class ThumbnailServer : IDisposable
    {
        static readonly Guid BaseClsid = new Guid("6d0f2c0e-58b7-4c0a-9a53-1f6f0b7e2d91");

        readonly ImmichClient client;
        readonly Factory factory;            // doit rester référencé tant que la classe est publiée
        uint cookie;
        int reported;

        /// <summary>Premier échec seulement : un album entier échouerait de la même façon.</summary>
        public event Action<string> Failed;

        /// <summary>Distinct par dossier de réglages, pour que des essais ne répondent pas à la place de l'application installée.</summary>
        public static Guid Clsid
        {
            get
            {
                if (Settings.InstanceKey.Length == 0) return BaseClsid;
                using (var md5 = MD5.Create()) return new Guid(md5.ComputeHash(Encoding.UTF8.GetBytes(BaseClsid + Settings.InstanceKey)));
            }
        }

        public ThumbnailServer(ImmichClient client)
        {
            this.client = client;
            factory = new Factory(this);
        }

        /// <summary>À appeler hors du fil de l'interface, pour que les demandes ne passent pas par lui.</summary>
        public void Start()
        {
            Guid id = Clsid;
            int hr = CoRegisterClassObject(ref id, factory, 4 /* LOCAL_SERVER */, 1 /* MULTIPLEUSE */, out cookie);
            if (hr < 0) Log.Write(L.T("Miniatures indisponibles (0x", "Thumbnails unavailable (0x") + hr.ToString("X8") + ").");
        }

        public void Dispose()
        {
            if (cookie != 0) CoRevokeClassObject(cookie);
            cookie = 0;
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        class Factory : IClassFactory
        {
            readonly ThumbnailServer server;
            public Factory(ThumbnailServer server) { this.server = server; }

            public int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr result)
            {
                result = IntPtr.Zero;
                if (outer != IntPtr.Zero) return unchecked((int)0x80040110);     // CLASS_E_NOAGGREGATION
                IntPtr unknown = Marshal.GetIUnknownForObject(new Provider(server));
                try { return Marshal.QueryInterface(unknown, ref riid, out result); }
                finally { Marshal.Release(unknown); }
            }

            public int LockServer(bool locked) { return 0; }
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        class Provider : IInitializeWithItem, IThumbnailProvider
        {
            const int FailedExtraction = unchecked((int)0x8004B200), TimedOut = unchecked((int)0x8004B201);
            readonly ThumbnailServer server;
            string path;
            public Provider(ThumbnailServer server) { this.server = server; }

            public int Initialize(IShellItem item, uint mode)
            {
                IntPtr name;
                int hr = item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out name);
                if (hr < 0) return hr;
                path = Marshal.PtrToStringUni(name);
                Marshal.FreeCoTaskMem(name);
                return 0;
            }

            public int GetThumbnail(uint size, out IntPtr bitmap, out int alpha)
            {
                bitmap = IntPtr.Zero;
                alpha = 0;
                try
                {
                    PlaceholderInfo info = path == null ? null : Cloud.GetInfo(path);
                    if (info == null || !info.Identity.StartsWith("a:")) return FailedExtraction;
                    bitmap = server.Render(info.Identity.Substring(2), (int)Math.Max(16, Math.Min(size, 2560)));
                    alpha = 2;       // WTSAT_ARGB
                    return 0;
                }
                catch (Exception e)
                {
                    // Une exception ne doit pas traverser COM ; l'Explorateur affichera son icône générique.
                    if (Interlocked.Exchange(ref server.reported, 1) == 0)
                    {
                        Log.Write(L.T("Miniature de " + path + " : ", "Thumbnail of " + path + ": ") + e);
                        var api = e as ApiException;
                        var f = server.Failed;
                        if (f != null) f(api != null && api.Status == 403
                            ? L.T("Miniatures indisponibles : ajoutez la permission asset.view à la clé API.", "Thumbnails unavailable: add the asset.view permission to the API key.")
                            : L.T("Une miniature n'a pas pu être affichée : ", "A thumbnail could not be displayed: ") + ImmichClient.Deepest(e));
                    }
                    return e is HttpRequestException || e is OperationCanceledException ? TimedOut : FailedExtraction;
                }
            }
        }

        IntPtr Render(string assetId, int size)
        {
            using (var cts = new CancellationTokenSource(20000))
            {
                bool large = size > 256;
                BitmapSource image;
                try { image = Decode(client.GetThumbnail(assetId, large, cts.Token).GetAwaiter().GetResult()); }
                catch (Exception e)
                {
                    // Petite miniature en WebP, que Windows ne sait pas toujours lire : l'aperçu est en JPEG.
                    if (large || !(e is NotSupportedException || e is FileFormatException || e is COMException)) throw;
                    image = Decode(client.GetThumbnail(assetId, true, cts.Token).GetAwaiter().GetResult());
                }
                double scale = Math.Min(1.0, (double)size / Math.Max(image.PixelWidth, image.PixelHeight));
                if (scale < 1) image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
                return ToHBitmap(new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0));
            }
        }

        static BitmapSource Decode(byte[] data)
        {
            return BitmapDecoder.Create(new MemoryStream(data), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        }

        static IntPtr ToHBitmap(BitmapSource image)
        {
            int stride = image.PixelWidth * 4;
            var header = new BitmapInfoHeader { Size = 40, Width = image.PixelWidth, Height = -image.PixelHeight, Planes = 1, BitCount = 32 };
            IntPtr bits;
            IntPtr bitmap = CreateDIBSection(IntPtr.Zero, ref header, 0, out bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) throw new OutOfMemoryException(L.T("Création de la miniature impossible.", "Could not create the thumbnail."));
            try { image.CopyPixels(Int32Rect.Empty, bits, stride * image.PixelHeight, stride); }
            catch { DeleteObject(bitmap); throw; }
            return bitmap;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BitmapInfoHeader
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant, FirstColor;
        }

        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")]
        static extern bool DeleteObject(IntPtr handle);
        [DllImport("ole32.dll")]
        static extern int CoRegisterClassObject(ref Guid clsid, [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);
        [DllImport("ole32.dll")]
        static extern int CoRevokeClassObject(uint cookie);
    }
}
