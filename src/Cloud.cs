// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ImmichDrive
{
    /// <summary>Déclarations de l'API Windows Cloud Files (cldapi.dll). Les tailles et décalages valent pour x64.</summary>
    static class Native
    {
        [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
        public static extern int CfConnectSyncRoot(string path, [In] CallbackRegistration[] table, IntPtr context, uint flags, out long key);
        [DllImport("cldapi.dll")]
        public static extern int CfDisconnectSyncRoot(long key);
        [DllImport("cldapi.dll")]
        public static extern int CfExecute(ref OperationInfo info, ref TransferDataParams p);
        [DllImport("cldapi.dll")]
        public static extern int CfReportProviderProgress(long connectionKey, long transferKey, long total, long completed);
        [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
        public static extern int CfCreatePlaceholders(string baseDir, [In, Out] PlaceholderCreateInfo[] infos, uint count, uint flags, out uint processed);
        [DllImport("cldapi.dll")]
        public static extern int CfConvertToPlaceholder(SafeFileHandle h, byte[] id, uint idLength, uint flags, IntPtr usn, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfRevertPlaceholder(SafeFileHandle h, uint flags, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfUpdatePlaceholder(SafeFileHandle h, ref FsMetadata meta, byte[] id, uint idLength, IntPtr ranges, uint rangeCount, uint flags, IntPtr usn, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfUpdatePlaceholder(SafeFileHandle h, IntPtr meta, byte[] id, uint idLength, IntPtr ranges, uint rangeCount, uint flags, IntPtr usn, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfSetInSyncState(SafeFileHandle h, int state, uint flags, IntPtr usn);
        [DllImport("cldapi.dll")]
        public static extern int CfSetPinState(SafeFileHandle h, int state, uint flags, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfHydratePlaceholder(SafeFileHandle h, long offset, long length, uint flags, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfDehydratePlaceholder(IntPtr h, long offset, long length, uint flags, IntPtr overlapped);
        [DllImport("cldapi.dll")]
        public static extern int CfGetPlaceholderInfo(SafeFileHandle h, int infoClass, byte[] buffer, int length, out int returned);
        [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
        public static extern int CfOpenFileWithOplock(string path, uint flags, out IntPtr handle);
        [DllImport("cldapi.dll")]
        public static extern void CfCloseHandle(IntPtr handle);
        [DllImport("cldapi.dll", CharSet = CharSet.Unicode)]
        public static extern int CfGetSyncRootInfoByPath(string path, int infoClass, byte[] buffer, int length, out int returned);
        [DllImport("ntdll.dll")]
        public static extern sbyte RtlSetProcessPlaceholderCompatibilityMode(sbyte mode);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHFileOperation(ref ShFileOp op);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void Callback(IntPtr info, IntPtr parameters);

        [StructLayout(LayoutKind.Sequential)]
        public struct CallbackRegistration { public uint Type; public Callback Callback; }

        [StructLayout(LayoutKind.Sequential)]
        public struct CallbackInfo
        {
            public uint StructSize;
            public long ConnectionKey;
            public IntPtr Context, VolumeGuidName, VolumeDosName;
            public uint VolumeSerial;
            public long SyncRootFileId;
            public IntPtr SyncRootIdentity;
            public uint SyncRootIdentityLength;
            public long FileId, FileSize;
            public IntPtr FileIdentity;
            public uint FileIdentityLength;
            public IntPtr NormalizedPath;
            public long TransferKey;
            public byte PriorityHint;
            public IntPtr CorrelationVector, ProcessInfo;
            public long RequestKey;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OperationInfo
        {
            public uint StructSize, Type;
            public long ConnectionKey, TransferKey;
            public IntPtr CorrelationVector, SyncStatus;
            public long RequestKey;
        }

        [StructLayout(LayoutKind.Explicit, Size = 40)]
        public struct TransferDataParams
        {
            [FieldOffset(0)] public uint ParamSize;
            [FieldOffset(8)] public uint Flags;
            [FieldOffset(12)] public int CompletionStatus;
            [FieldOffset(16)] public IntPtr Buffer;
            [FieldOffset(24)] public long Offset;
            [FieldOffset(32)] public long Length;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FsMetadata
        {
            public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
            public uint Attributes;
            public long FileSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PlaceholderCreateInfo
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string RelativeFileName;
            public FsMetadata Metadata;
            public IntPtr FileIdentity;
            public uint FileIdentityLength, Flags;
            public int Result;
            public long CreateUsn;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct ShFileOp
        {
            public IntPtr Hwnd;
            public uint Func;
            public string From, To;
            public ushort Flags;
            public int Aborted;
            public IntPtr NameMappings;
            public string Title;
        }
    }

    public class PlaceholderInfo
    {
        public string Identity;
        public bool InSync;
        public long ModifiedBytes;
    }

    /// <summary>Opérations sur les fichiers virtuels.</summary>
    public static class Cloud
    {
        public const int Pinned = 0x80000, Unpinned = 0x100000, RecallOnDataAccess = 0x400000, Offline = 0x1000;
        const int NotACloudFile = unchecked((int)0x80070178);
        const int NotUnderSyncRoot = unchecked((int)0x80070186);

        const uint FileReadAttributes = 0x80, FileWriteAttributes = 0x100, WriteDac = 0x40000, Synchronize = 0x100000;
        const uint ShareAll = 7, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;

        /// <summary>Par défaut Windows masque aux programmes la vraie nature des fichiers virtuels ; nous devons la voir.</summary>
        public static void Init() { Native.RtlSetProcessPlaceholderCompatibilityMode(2); }

        static void Check(int hr, string path)
        {
            if (hr < 0) throw new IOException(Path.GetFileName(path) + L.T(" : ", ": ") + new Win32Exception(hr & 0xFFFF).Message, hr);
        }

        static string Long(string path)
        {
            return path.Length < 248 || path.StartsWith(@"\\") ? path : @"\\?\" + path;
        }

        static SafeFileHandle Open(string path, bool write)
        {
            // WRITE_DAC plutôt qu'un accès en écriture : fonctionne aussi sur les fichiers en lecture seule.
            uint access = FileReadAttributes | Synchronize | (write ? FileWriteAttributes | WriteDac : 0);
            SafeFileHandle h = Native.CreateFile(Long(path), access, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (h.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                string msg = Path.GetFileName(path) + L.T(" : ", ": ") + new Win32Exception(err).Message;
                if (err == 2 || err == 3) throw new FileNotFoundException(msg, path);
                throw new IOException(msg, unchecked((int)0x80070000) | err);
            }
            return h;
        }

        static void With(string path, Func<SafeFileHandle, int> action)
        {
            using (SafeFileHandle h = Open(path, true)) Check(action(h), path);
        }

        /// <summary>null si le fichier n'est pas un fichier virtuel.</summary>
        public static PlaceholderInfo GetInfo(string path)
        {
            using (SafeFileHandle h = Open(path, false))
            {
                var buffer = new byte[60 + 4096];
                int got;
                int hr = Native.CfGetPlaceholderInfo(h, 1, buffer, buffer.Length, out got);
                if (hr == NotACloudFile || hr == NotUnderSyncRoot) return null;
                Check(hr, path);
                return new PlaceholderInfo
                {
                    ModifiedBytes = BitConverter.ToInt64(buffer, 16),
                    InSync = BitConverter.ToInt32(buffer, 36) == 1,
                    Identity = Encoding.UTF8.GetString(buffer, 60, BitConverter.ToInt32(buffer, 56))
                };
            }
        }

        static Native.FsMetadata Metadata(long size, DateTime created, DateTime modified)
        {
            return new Native.FsMetadata
            {
                CreationTime = created.ToFileTimeUtc(),
                LastWriteTime = modified.ToFileTimeUtc(),
                ChangeTime = modified.ToFileTimeUtc(),
                LastAccessTime = modified.ToFileTimeUtc(),
                Attributes = 0x80,
                FileSize = size
            };
        }

        public static void Create(string dir, string name, string identity, long size, DateTime created, DateTime modified)
        {
            byte[] id = Encoding.UTF8.GetBytes(identity);
            IntPtr p = Marshal.AllocHGlobal(id.Length);
            try
            {
                Marshal.Copy(id, 0, p, id.Length);
                var infos = new[] { new Native.PlaceholderCreateInfo {
                    RelativeFileName = name, Metadata = Metadata(size, created, modified),
                    FileIdentity = p, FileIdentityLength = (uint)id.Length, Flags = 2 /* MARK_IN_SYNC */ } };
                uint done;
                int hr = Native.CfCreatePlaceholders(dir, infos, 1, 0, out done);
                Check(hr, name);
                Check(infos[0].Result, name);
            }
            finally { Marshal.FreeHGlobal(p); }
        }

        /// <summary>Transforme un fichier ou dossier ordinaire en élément synchronisé (le contenu reste sur le disque).</summary>
        public static void Convert(string path, string identity)
        {
            byte[] id = Encoding.UTF8.GetBytes(identity);
            With(path, h => Native.CfConvertToPlaceholder(h, id, (uint)id.Length, 1 /* MARK_IN_SYNC */, IntPtr.Zero, IntPtr.Zero));
        }

        /// <summary>Redevient un fichier ordinaire. Le contenu doit être présent sur le disque.</summary>
        public static void Revert(string path) { With(path, h => Native.CfRevertPlaceholder(h, 0, IntPtr.Zero)); }

        public static void SetIdentity(string path, string identity)
        {
            byte[] id = Encoding.UTF8.GetBytes(identity);
            With(path, h => Native.CfUpdatePlaceholder(h, IntPtr.Zero, id, (uint)id.Length, IntPtr.Zero, 0, 2 /* MARK_IN_SYNC */, IntPtr.Zero, IntPtr.Zero));
        }

        /// <summary>Le contenu distant a changé : nouvelles métadonnées, contenu local vidé.</summary>
        public static void UpdateRemote(string path, string identity, long size, DateTime created, DateTime modified)
        {
            byte[] id = Encoding.UTF8.GetBytes(identity);
            Native.FsMetadata m = Metadata(size, created, modified);
            With(path, h => Native.CfUpdatePlaceholder(h, ref m, id, (uint)id.Length, IntPtr.Zero, 0, 2 | 4 /* MARK_IN_SYNC | DEHYDRATE */, IntPtr.Zero, IntPtr.Zero));
        }

        public static void MarkInSync(string path) { With(path, h => Native.CfSetInSyncState(h, 1, 0, IntPtr.Zero)); }

        /// <summary>true : toujours conserver sur l'appareil ; false : libérer l'espace ; null : au gré de l'utilisation.</summary>
        public static void SetPin(string path, bool? pinned)
        {
            int state = pinned == null ? 0 : pinned.Value ? 1 : 2;
            With(path, h => Native.CfSetPinState(h, state, 0, IntPtr.Zero));
        }

        /// <summary>Télécharge le contenu ; bloque jusqu'à la fin.</summary>
        public static void Hydrate(string path) { With(path, h => Native.CfHydratePlaceholder(h, 0, -1, 0, IntPtr.Zero)); }

        /// <summary>Libère l'espace disque. Échoue si un programme utilise le fichier ou s'il a été modifié.</summary>
        public static void Dehydrate(string path)
        {
            IntPtr h;
            Check(Native.CfOpenFileWithOplock(path, 1 /* EXCLUSIVE */, out h), path);
            try { Check(Native.CfDehydratePlaceholder(h, 0, -1, 0, IntPtr.Zero), path); }
            finally { Native.CfCloseHandle(h); }
        }

        public static bool IsHydrated(FileAttributes a) { return ((int)a & (RecallOnDataAccess | Offline)) == 0; }

        /// <summary>Le dossier appartient-il déjà à un client cloud (OneDrive, Nextcloud, nous...) ?</summary>
        public static bool IsInSyncRoot(string path)
        {
            while (path != null && !Directory.Exists(path)) path = Path.GetDirectoryName(path);
            if (path == null) return false;
            var buffer = new byte[8192];
            int got;
            return Native.CfGetSyncRootInfoByPath(path, 0, buffer, buffer.Length, out got) >= 0;
        }

        public static bool Recycle(string path)
        {
            var op = new Native.ShFileOp { Func = 3 /* FO_DELETE */, From = path + "\0\0", Flags = 0x0040 | 0x0010 | 0x0400 | 0x0004 };
            return Native.SHFileOperation(ref op) == 0 && op.Aborted == 0;
        }
    }
}
