// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) 2026 Maël

using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace ImmichDrive.Tests
{
    /// <summary>Demande une miniature au Shell exactement comme l'Explorateur, depuis un processus séparé.</summary>
    static class ShellThumbnail
    {
        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemImageFactory { [PreserveSig] int GetImage(Size size, int flags, out IntPtr bitmap); }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern int SHCreateItemFromParsingName(string path, IntPtr bind, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

        public static int Describe(string path, int size)
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            IShellItemImageFactory item;
            int hr = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
            if (hr < 0) { Console.WriteLine("item 0x" + hr.ToString("X8")); return 1; }
            IntPtr h;
            hr = item.GetImage(new Size(size, size), 8 /* THUMBNAILONLY */, out h);
            if (hr < 0) { Console.WriteLine("image 0x" + hr.ToString("X8")); return 1; }
            using (Bitmap b = Image.FromHbitmap(h))
            {
                Color c = b.GetPixel(b.Width / 2, b.Height / 2);
                bool orange = Math.Abs(c.R - 240) < 6 && Math.Abs(c.G - 120) < 6 && Math.Abs(c.B - 20) < 6;
                Console.WriteLine(b.Width + "x" + b.Height + " " + (orange ? "orange" : c.ToString()));
            }
            return 0;
        }
    }
}
