using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace FrameTwins
{
    // A private reader for each metadata worker. Cache-only scans never start a child process.
    internal sealed class MetadataReader : IDisposable
    {
        private static readonly string AppFolder = Path.GetDirectoryName(typeof(MetadataReader).Assembly.Location);
        private static readonly string Helper = Path.Combine(AppFolder, "FrameTwins.Metadata.exe");
        private static readonly HashSet<string> Containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".mp4", ".m4v", ".mov", ".qt", ".f4v", ".3gp", ".3g2", ".3gpp", ".3gpp2", ".mkv", ".webm" };
        private readonly string libraryFolder;
        private readonly Lazy<string> handshake;
        private Process child;
        private bool unavailable;

        internal MetadataReader(string probe, Lazy<string> handshake)
        {
            libraryFolder = Path.GetDirectoryName(probe);
            this.handshake = handshake;
        }

        internal static bool CanUseHelper(string app, string probe)
        {
            if (String.IsNullOrEmpty(probe)) return false;
            string dir = Path.GetFullPath(Path.GetDirectoryName(probe));
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var known = new[] { app, Path.Combine(app, "tools"), Path.Combine(app, "bin"),
                                Path.Combine(programFiles, "FFmpeg", "bin") };
            return known.Contains(dir, StringComparer.OrdinalIgnoreCase);
        }

        internal static string Identify(string probe, Func<string, byte[]> execute)
        {
            if (!File.Exists(Helper) || !CanUseHelper(AppFolder, probe)) return null;
            try
            {
                string result = Encoding.UTF8.GetString(execute("-v error -show_library_versions -show_entries library_version=name,version -of csv=p=0"));
                var versions = new string[3];
                string[] names = { "libavutil", "libavcodec", "libavformat" };
                foreach (string line in result.Split('\n'))
                {
                    string[] pair = line.Trim().Split(',');
                    uint version;
                    if (pair.Length != 2 || !UInt32.TryParse(pair[1], out version)) continue;
                    int i = Array.IndexOf(names, pair[0]);
                    if (i >= 0) versions[i] = pair[1];
                }
                return versions.Any(String.IsNullOrEmpty) ? null : "DVF1 " + String.Join(" ", versions);
            }
            catch (IOException) { return null; }
            catch (Win32Exception) { return null; }
        }

        internal string Read(string path, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (unavailable || !Containers.Contains(Path.GetExtension(path)) || handshake.Value == null) return null;
            bool starting = child == null;
            try
            {
                if (starting)
                {
                    child = Process.Start(new ProcessStartInfo(Helper, "\"" + libraryFolder + "\"") {
                        WorkingDirectory = AppFolder, UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardInput = true, RedirectStandardOutput = true
                    });
                }
                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                using (timeout.Token.Register(() => { unavailable = true; Stop(child); }))
                {
                    // A stalled optimization yields to the regular CLI, which keeps its full diagnostic time budget.
                    timeout.CancelAfter(3000);
                    if (starting && child.StandardOutput.ReadLine() != handshake.Value)
                    {
                        unavailable = true;
                        return null;
                    }
                    byte[] utf8 = Encoding.UTF8.GetBytes(path);
                    var input = child.StandardInput.BaseStream;
                    byte[] length = BitConverter.GetBytes(utf8.Length);
                    input.Write(length, 0, length.Length);
                    input.Write(utf8, 0, utf8.Length);
                    input.Flush();
                    string row = child.StandardOutput.ReadLine();
                    cancel.ThrowIfCancellationRequested();
                    if (row == null || timeout.IsCancellationRequested) throw new IOException("Metadata reader stopped.");
                    if (row == "-") return null;
                    string[] v = row.Split('\t');
                    if (!Valid(v)) throw new IOException("Incomplete metadata record.");
                    // The scanner uses its existing parser for both providers.
                    return "[STREAM]\ncodec_name=" + v[0] + "\nwidth=" + v[1] + "\nheight=" + v[2] +
                        "\navg_frame_rate=" + v[3] + "\nduration=" + v[4] + "\nbit_rate=" + v[6] +
                        "\n[FORMAT]\nduration=" + v[5] + "\nbit_rate=" + v[7];
                }
            }
            catch (IOException) { Dispose(); }
            catch (Win32Exception) { unavailable = starting; Dispose(); }
            catch (InvalidOperationException) { Dispose(); }
            finally
            {
                if (unavailable) Dispose();
                cancel.ThrowIfCancellationRequested();
            }
            return null;
        }

        private static bool Valid(string[] fields)
        {
            if (fields.Length != 8 || fields[0].Length == 0 || fields[0].Length > 32 ||
                !fields[0].All(c => c >= 'a' && c <= 'z' || c >= '0' && c <= '9')) return false;
            int width, height, numerator, denominator;
            long videoRate, formatRate;
            double streamDuration, formatDuration;
            var inv = CultureInfo.InvariantCulture;
            string[] frameRate = fields[3].Split('/');
            return Int32.TryParse(fields[1], NumberStyles.None, inv, out width) && width > 0 &&
                Int32.TryParse(fields[2], NumberStyles.None, inv, out height) && height > 0 &&
                frameRate.Length == 2 && Int32.TryParse(frameRate[0], NumberStyles.None, inv, out numerator) && numerator > 0 &&
                Int32.TryParse(frameRate[1], NumberStyles.None, inv, out denominator) && denominator > 0 &&
                Double.TryParse(fields[4], NumberStyles.AllowDecimalPoint, inv, out streamDuration) &&
                streamDuration >= 0 && !Double.IsInfinity(streamDuration) &&
                Double.TryParse(fields[5], NumberStyles.AllowDecimalPoint, inv, out formatDuration) &&
                formatDuration > 0 && !Double.IsInfinity(formatDuration) &&
                Int64.TryParse(fields[6], NumberStyles.None, inv, out videoRate) &&
                Int64.TryParse(fields[7], NumberStyles.None, inv, out formatRate) && formatRate > 0;
        }

        private static void Stop(Process process)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

        public void Dispose()
        {
            if (child == null) return;
            try
            {
                Stop(child);
                child.WaitForExit();
            }
            finally { child.Dispose(); child = null; }
        }
    }
}
