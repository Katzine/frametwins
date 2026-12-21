using System;
using System.IO;
using System.Runtime.InteropServices;

namespace FrameTwins
{
    internal static class VectorScores
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ColorScore(byte[] left, byte[] right, int frameBytes, int frames,
            int frameCap, int looseCap, int totalCap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int SquaredScore(sbyte[] left, sbyte[] right, int offset, int length);

        internal static readonly ColorScore Color;
        internal static readonly SquaredScore Squared;

        static VectorScores()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8) return;
            string path = Path.Combine(Path.GetDirectoryName(typeof(VectorScores).Assembly.Location), "FrameTwins.Simd.dll");
            // The optional x64 helper uses the static CRT. Resolve its OS dependencies in System32.
            const uint searchSystem32 = 0x800;
            IntPtr module = LoadLibraryExW(path, IntPtr.Zero, searchSystem32);
            if (module == IntPtr.Zero) return;
            IntPtr color = GetProcAddress(module, "FrameTwinsColorScore_v1");
            IntPtr squared = GetProcAddress(module, "FrameTwinsSquaredScore_v1");
            if (color == IntPtr.Zero || squared == IntPtr.Zero)
            {
                FreeLibrary(module);
                return;
            }
            // Hold the module for the lifetime of the process, including all scanner worker threads.
            Color = (ColorScore)Marshal.GetDelegateForFunctionPointer(color, typeof(ColorScore));
            Squared = (SquaredScore)Marshal.GetDelegateForFunctionPointer(squared, typeof(SquaredScore));
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FreeLibrary(IntPtr module);
    }
}
