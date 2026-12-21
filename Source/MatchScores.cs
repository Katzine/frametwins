using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FrameTwins
{
    // The managed matcher remains authoritative for grouping, timing, thresholds
    // and deletion eligibility. The optional Rust library scores pinned pixels.
    internal static class MatchScores
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct MotionTotals { internal int A, B, Mismatch; }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int VersionProbe();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Distance(ref byte a, ref byte b, int cutoff);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ComparePixels(ref byte a, ref byte b);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void MeasureMotion(ref byte a, ref byte b, out MotionTotals totals);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int CheckGrade(ref byte a, ref byte b, ref int correction, ref sbyte prior,
            ref long before, ref long after);

        internal static readonly bool Enabled;
        internal static readonly Distance Difference;
        internal static readonly ComparePixels Layout, SamePicture;
        internal static readonly MeasureMotion Motion;
        internal static readonly CheckGrade Grade;

        private static T Bind<T>(IntPtr module, string name) where T : class
        {
            IntPtr p = GetProcAddress(module, name);
            return p == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer(p, typeof(T)) as T;
        }

        static MatchScores()
        {
            if (IntPtr.Size != 8 || Environment.OSVersion.Platform != PlatformID.Win32NT) return;
            IntPtr module = IntPtr.Zero;
            try
            {
                var assembly = typeof(MatchScores).Assembly;
                string path = Path.Combine(Path.GetDirectoryName(assembly.Location), "FrameTwins.Match.dll");
                // Bind only the matching binary produced by this build. Keep the
                // file open for reading through the load to prevent replacement.
                using (var expected = assembly.GetManifestResourceStream("FrameTwins.Match.sha256"))
                {
                    if (expected == null || expected.Length != 32) return;
                    byte[] digest = new BinaryReader(expected).ReadBytes(32);
                    using (var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var sha = SHA256.Create())
                    {
                        if (!sha.ComputeHash(file).SequenceEqual(digest)) return;
                        const uint searchSystem32 = 0x800;
                        module = LoadLibraryExW(path, IntPtr.Zero, searchSystem32);
                    }
                }
                if (module == IntPtr.Zero) return;
                // This is the sole entry point compiled for baseline x64 that
                // checks AVX2 and OS support before any AVX2 work is dispatched.
                var probe = Bind<VersionProbe>(module, "matcher_version");
                if (probe == null || probe() != 13301) return;
                Difference = Bind<Distance>(module, "difference");
                Layout = Bind<ComparePixels>(module, "layout");
                Motion = Bind<MeasureMotion>(module, "motion");
                SamePicture = Bind<ComparePixels>(module, "same_picture");
                Grade = Bind<CheckGrade>(module, "grade_picture");
                Enabled = Difference != null && Layout != null && Motion != null &&
                    SamePicture != null && Grade != null;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is BadImageFormatException ||
                      ex is System.Security.SecurityException || ex is CryptographicException ||
                      ex is DllNotFoundException || ex is EntryPointNotFoundException ||
                      ex is NotSupportedException || ex is ArgumentException || ex is MarshalDirectiveException)) throw;
            }
            finally
            {
                // Successful bindings live for the process lifetime, across all workers.
                if (!Enabled && module != IntPtr.Zero) FreeLibrary(module);
            }
        }

        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FreeLibrary(IntPtr module);
    }
}
