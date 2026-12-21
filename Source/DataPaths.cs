using System;
using System.IO;
using System.Xml;

namespace FrameTwins
{
    internal static class DataPaths
    {
        // Use a single location across settings, saved choices and all scan workers.
        private static readonly Lazy<string> Location = new Lazy<string>(() =>
            Resolve(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));

        internal static string Folder { get { return Location.Value; } }
        internal static string Settings { get { return Folder == null ? null : Path.Combine(Folder, "settings.xml"); } }

        internal static string Resolve(string local)
        {
            if (String.IsNullOrEmpty(local) || !Path.IsPathRooted(local)) return null;
            string current = Path.Combine(local, "FrameTwins");
            string previous = Path.Combine(local, "Duplicate Video Finder");
            // Never merge or replace a destination created by a different installation.
            if (Directory.Exists(current) || !Directory.Exists(previous)) return current;
            try
            {
                if ((File.GetAttributes(previous) & FileAttributes.ReparsePoint) != 0 || !IsPreviousInstall(previous))
                    return current;
                // Both names have the same parent. Rename the directory as a unit,
                // including the user's complete cache, without copying or deleting files.
                Directory.Move(previous, current);
                return current;
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException))
                    throw;
                // Another process may have won the rename. A locked directory can
                // stay in use under the old name until the next launch.
                return Directory.Exists(current) || !Directory.Exists(previous) ? current : previous;
            }
        }

        private static bool IsPreviousInstall(string folder)
        {
            // A similarly named app may have its own settings.xml.
            if (File.Exists(Path.Combine(folder, "settings.ignored-pairs.xml")) ||
                File.Exists(Path.Combine(folder, "settings.window.xml")) ||
                File.Exists(Path.Combine(folder, "ExactHashes-v1.bin")) ||
                Directory.Exists(Path.Combine(folder, "ClipChecks-v1")) ||
                Directory.Exists(Path.Combine(folder, "Reports-v1")) ||
                Directory.Exists(Path.Combine(folder, "Fingerprints-v1")) ||
                Directory.Exists(Path.Combine(folder, "Timelines-v2"))) return true;
            string settings = Path.Combine(folder, "settings.xml");
            if (!File.Exists(settings) || (File.GetAttributes(settings) & FileAttributes.ReparsePoint) != 0) return false;
            try
            {
                var options = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = 32000000 };
                using (var reader = XmlReader.Create(settings, options))
                {
                    reader.MoveToContent();
                    return reader.Name == "settings" && reader.GetAttribute("theme") != null &&
                        reader.GetAttribute("recursive") != null;
                }
            }
            catch (XmlException) { return false; }
        }
    }
}
