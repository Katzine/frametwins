using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace FrameTwins
{
    public sealed class EmptyFolderItem
    {
        public string Path { get; private set; }
        public bool IsEmpty { get; private set; }
        public bool IsRoot { get; private set; }
        public bool CanRemove { get; private set; }
        internal readonly EmptyFolderScan Scan;
        internal readonly FolderAnchor Anchor;

        internal EmptyFolderItem(EmptyFolderScan scan, FolderAnchor anchor, bool empty, bool root, bool removable)
        {
            Scan = scan; Anchor = anchor; Path = anchor.Path;
            IsEmpty = empty; IsRoot = root; CanRemove = removable && anchor.Verified;
        }
    }

    public sealed class EmptyFolderScan
    {
        public List<EmptyFolderItem> Folders { get; private set; }
        public List<string> Warnings { get; private set; }
        public int FoldersChecked { get; internal set; }
        internal EmptyFolderScan() { Folders = new List<EmptyFolderItem>(); Warnings = new List<string>(); }
    }

    public sealed class EmptyFolderRemoval
    {
        public List<string> Removed { get; private set; }
        public List<string> Warnings { get; private set; }
        public bool Cancelled { get; internal set; }
        internal EmptyFolderRemoval() { Removed = new List<string>(); Warnings = new List<string>(); }
    }

    internal sealed class FolderAnchor
    {
        internal readonly string Path, Key;
        internal readonly FolderAnchor Parent;
        internal readonly bool Verified;
        internal string VisitKey { get { return Key ?? Path; } }
        internal FolderAnchor(string path, SafeFileHandle handle, FolderAnchor parent)
        {
            uint links;
            Path = path; Key = FileStamp.ReadKey(handle, out links); Parent = parent;
            Verified = Key != null && (parent == null || parent.Verified);
        }
    }

    public static class EmptyFolders
    {
        private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;

        public static EmptyFolderScan Scan(IEnumerable<string> roots, bool recursive, CancellationToken cancel)
        {
            if (roots == null) throw new ArgumentNullException("roots");
            cancel.ThrowIfCancellationRequested();
            var result = new EmptyFolderScan();
            var configured = NormalizedRoots(roots, result.Warnings);
            var rootKeys = new HashSet<string>(configured, Paths);
            var protectedPaths = new HashSet<string>(Paths);
            var anchors = new List<FolderAnchor>();
            foreach (string root in configured)
            {
                cancel.ThrowIfCancellationRequested();
                for (string path = root; path != null && protectedPaths.Add(path); path = System.IO.Path.GetDirectoryName(path)) { }
                try
                {
                    using (var chain = new FolderChain(root, null, false))
                    {
                        anchors.Add(chain.Anchor);
                        // An overlapping root can have another spelling, for example an 8.3 name.
                        rootKeys.Add(chain.Anchor.VisitKey);
                        for (var p = chain.Anchor; p != null; p = p.Parent) protectedPaths.Add(p.VisitKey);
                    }
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    result.Warnings.Add(root + ": " + ex.Message);
                }
            }
            var inspected = new Dictionary<string, bool>(Paths);
            foreach (var anchor in anchors.OrderBy(a => a.Path.Length).ThenBy(a => a.Path, Paths))
            {
                cancel.ThrowIfCancellationRequested();
                if (inspected.ContainsKey(anchor.VisitKey)) continue;
                try
                {
                    using (var chain = new FolderChain(anchor.Path, anchor.Verified ? anchor : null, false))
                        ScanTree(chain, recursive, rootKeys, protectedPaths, inspected, result, cancel);
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    result.Warnings.Add(anchor.Path + ": " + ex.Message);
                }
            }
            result.Folders.Sort((a, b) => Paths.Compare(a.Path, b.Path));
            result.Warnings.Sort(Paths);
            return result;
        }

        private sealed class PendingFolder : IDisposable
        {
            internal readonly FolderAnchor Anchor;
            internal readonly SafeFileHandle Handle;
            internal readonly IEnumerator<FolderEntry> Entries;
            internal bool HasEntries, HasContent;
            private readonly bool ownsHandle;
            internal PendingFolder(FolderAnchor anchor, SafeFileHandle handle, bool owns)
            {
                Anchor = anchor; Handle = handle; ownsHandle = owns;
                Entries = FolderHandles.Entries(handle).GetEnumerator();
            }
            public void Dispose() { Entries.Dispose(); if (ownsHandle) Handle.Dispose(); }
        }

        private static void ScanTree(FolderChain chain, bool recursive, HashSet<string> roots, HashSet<string> protectedPaths,
            Dictionary<string, bool> inspected, EmptyFolderScan result, CancellationToken cancel)
        {
            var stack = new Stack<PendingFolder>();
            var active = new HashSet<string>(Paths) { chain.Anchor.VisitKey };
            stack.Push(new PendingFolder(chain.Anchor, chain.Handle, false));
            try
            {
                while (stack.Count > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    var folder = stack.Peek();
                    bool root = roots.Contains(folder.Anchor.Path) || roots.Contains(folder.Anchor.VisitKey);
                    bool descend = recursive || root;
                    // A shallow child only needs one entry to establish that it isn't empty.
                    bool next = false;
                    try { next = (descend || !folder.HasEntries) && folder.Entries.MoveNext(); }
                    catch (Exception ex)
                    {
                        if (!FileError(ex)) throw;
                        folder.HasContent = true;
                        result.Warnings.Add(folder.Anchor.Path + ": " + ex.Message);
                    }
                    if (!next)
                    {
                        if (!folder.HasContent)
                            result.Folders.Add(new EmptyFolderItem(result, folder.Anchor, !folder.HasEntries,
                                root, !protectedPaths.Contains(folder.Anchor.Path) && !protectedPaths.Contains(folder.Anchor.VisitKey)));
                        inspected[folder.Anchor.VisitKey] = folder.HasContent;
                        active.Remove(folder.Anchor.VisitKey);
                        result.FoldersChecked++;
                        stack.Pop().Dispose();
                        if (stack.Count > 0 && folder.HasContent) stack.Peek().HasContent = true;
                        continue;
                    }
                    var child = folder.Entries.Current;
                    folder.HasEntries = true;
                    if (!descend || !child.IsPlainDirectory) { folder.HasContent = true; continue; }
                    string path = System.IO.Path.Combine(folder.Anchor.Path, child.Name);
                    try
                    {
                        var handle = FolderHandles.OpenChild(folder.Handle, child.Name, true, false);
                        try
                        {
                            var anchor = new FolderAnchor(path, handle, folder.Anchor);
                            bool hasContent;
                            if (inspected.TryGetValue(anchor.VisitKey, out hasContent)) folder.HasContent |= hasContent;
                            else if (active.Add(anchor.VisitKey)) { stack.Push(new PendingFolder(anchor, handle, true)); continue; }
                            else folder.HasContent = true;
                            handle.Dispose();
                        }
                        catch { handle.Dispose(); throw; }
                    }
                    catch (Exception ex)
                    {
                        if (!FileError(ex)) throw;
                        folder.HasContent = true;
                        result.Warnings.Add(path + ": " + ex.Message);
                    }
                }
            }
            finally { while (stack.Count > 0) stack.Pop().Dispose(); }
        }

        public static EmptyFolderRemoval Remove(EmptyFolderScan scan, IEnumerable<EmptyFolderItem> selected, CancellationToken cancel, bool recycle = false)
        {
            if (scan == null || selected == null) throw new ArgumentNullException(scan == null ? "scan" : "selected");
            cancel.ThrowIfCancellationRequested();
            var result = new EmptyFolderRemoval();
            var items = selected.Distinct().ToList();
            if (items.Any(f => f == null || f.Scan != scan))
                throw new ArgumentException("Choose folders from this scan.", "selected");
            foreach (var item in items.OrderByDescending(f => f.Path.Length).ThenBy(f => f.Path, Paths))
            {
                if (cancel.IsCancellationRequested) { result.Cancelled = true; break; }
                if (!item.CanRemove)
                {
                    result.Warnings.Add(item.Path + ": This folder is protected.");
                    continue;
                }
                try
                {
                    using (var chain = new FolderChain(item.Path, item.Anchor, true))
                    {
                        if (FolderHandles.Entries(chain.Handle).Any())
                            throw new IOException("The folder still contains files or folders.");
                        if (recycle)
                        {
                            // Pin ancestors while the shell works. Recheck the directory at the
                            // last possible moment, before releasing the lock for the move.
                            RecycleBin.Move(item.Path, delegate {
                                if (FolderHandles.Entries(chain.Handle).Any())
                                    throw new IOException("The folder now contains files or folders.");
                                chain.Handle.Dispose();
                            });
                        }
                        else FolderHandles.RemoveEmpty(chain.Handle);
                    }
                    result.Removed.Add(item.Path);
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    result.Warnings.Add(item.Path + ": " + ex.Message);
                }
            }
            return result;
        }

        public static List<string> EmptiedParents(IEnumerable<string> removedFilePaths, IEnumerable<string> roots, bool recursive)
        {
            var configured = NormalizedRoots(roots, null);
            var parents = new HashSet<string>(Paths);
            foreach (string file in removedFilePaths)
            {
                try
                {
                    string parent = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(file));
                    if (parent == null) continue;
                    if (configured.Contains(parent) || configured.Contains(System.IO.Path.GetDirectoryName(parent)) ||
                        (recursive && configured.Any(r => parent.StartsWith(r.TrimEnd('\\') + "\\",
                            StringComparison.OrdinalIgnoreCase)))) parents.Add(parent);
                }
                catch (Exception ex) { if (!FileError(ex)) throw; }
            }
            var found = new List<string>();
            foreach (string parent in parents.OrderBy(p => p, Paths))
            {
                try
                {
                    using (var chain = new FolderChain(parent, null, false))
                        if (!FolderHandles.Entries(chain.Handle).Any()) found.Add(parent);
                }
                catch (Exception ex) { if (!FileError(ex)) throw; }
            }
            return found;
        }

        private static HashSet<string> NormalizedRoots(IEnumerable<string> roots, List<string> warnings)
        {
            var paths = new HashSet<string>(Paths);
            foreach (string root in roots)
            {
                if (String.IsNullOrWhiteSpace(root)) continue;
                try
                {
                    string path = System.IO.Path.GetFullPath(root);
                    paths.Add(path.Length == System.IO.Path.GetPathRoot(path).Length ? path : path.TrimEnd('\\', '/'));
                }
                catch (Exception ex)
                {
                    if (!FileError(ex)) throw;
                    if (warnings != null) warnings.Add(root + ": " + ex.Message);
                }
            }
            return paths;
        }

        private static bool FileError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
                ex is NotSupportedException || ex is System.Security.SecurityException || ex is Win32Exception;
        }

        // Open each path component relative to its pinned parent without following reparse
        // points. Holding the chain without delete sharing keeps it in place during removal.
        private sealed class FolderChain : IDisposable
        {
            private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
            internal SafeFileHandle Handle { get { return handles[handles.Count - 1]; } }
            internal FolderAnchor Anchor;
            internal FolderChain(string path, FolderAnchor expected, bool remove)
            {
                var parts = new Stack<string>();
                for (string p = path; p != null; p = System.IO.Path.GetDirectoryName(p)) parts.Push(p);
                var previous = new Stack<FolderAnchor>();
                for (var node = expected; node != null; node = node.Parent) previous.Push(node);
                try
                {
                    while (parts.Count != 0)
                    {
                        string part = parts.Pop();
                        bool leaf = parts.Count == 0;
                        var current = handles.Count == 0 ? FolderHandles.OpenRoot(part, leaf) :
                            FolderHandles.OpenChild(Handle, System.IO.Path.GetFileName(part), leaf, leaf && remove);
                        handles.Add(current);
                        Anchor = new FolderAnchor(part, current, Anchor);
                        if (expected != null && (previous.Count == 0 || previous.Pop().Key != Anchor.Key || Anchor.Key == null))
                            throw new IOException("The folder or an ancestor changed after the scan.");
                    }
                }
                catch { Dispose(); throw; }
            }
            public void Dispose() { for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose(); }
        }

        private struct FolderEntry
        {
            internal string Name;
            internal bool IsPlainDirectory;
        }

        private static class FolderHandles
        {
            private const uint ReadAttributes = 0x80, ListDirectory = 1, Delete = 0x10000, Synchronize = 0x100000;
            private const uint ShareReadWrite = 3, OpenReparsePoint = 0x200000;

            [StructLayout(LayoutKind.Sequential)]
            private struct ObjectAttributes { public int Length; public IntPtr Root, Name; public uint Attributes; public IntPtr Security, Quality; }
            [StructLayout(LayoutKind.Sequential)]
            private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Text; }
            [StructLayout(LayoutKind.Sequential)]
            private struct IoStatus { public IntPtr Status, Information; }
            [StructLayout(LayoutKind.Sequential)]
            private struct AttributeTag { public FileAttributes Attributes; public uint Tag; }

            [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern SafeFileHandle OpenVolumeRoot(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
            [DllImport("ntdll.dll")]
            private static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
                out IoStatus status, uint share, uint options);
            [DllImport("ntdll.dll")]
            private static extern uint RtlNtStatusToDosError(int status);
            [DllImport("ntdll.dll")]
            private static extern int NtQueryDirectoryFile(SafeFileHandle directory, IntPtr waitEvent, IntPtr apc, IntPtr context,
                out IoStatus io, IntPtr buffer, int size, int type, byte oneEntry, IntPtr name, byte restart);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, out AttributeTag tag, int size);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, ref byte value, int size);

            internal static SafeFileHandle OpenRoot(string path, bool list)
            {
                var h = OpenVolumeRoot(path, ReadAttributes | (list ? ListDirectory : 0), ShareReadWrite, IntPtr.Zero,
                    3, 0x02000000 | OpenReparsePoint, IntPtr.Zero);
                if (h.IsInvalid) { int error = Marshal.GetLastWin32Error(); h.Dispose(); throw new Win32Exception(error); }
                return PlainDirectory(h);
            }

            internal static SafeFileHandle OpenChild(SafeFileHandle parent, string name, bool list, bool remove)
            {
                var chars = GCHandle.Alloc(name, GCHandleType.Pinned);
                try
                {
                    ushort bytes = checked((ushort)(name.Length * 2));
                    var text = new UnicodeString { Length = bytes, MaximumLength = bytes, Text = chars.AddrOfPinnedObject() };
                    var pinned = GCHandle.Alloc(text, GCHandleType.Pinned);
                    try
                    {
                        var obj = new ObjectAttributes { Length = Marshal.SizeOf(typeof(ObjectAttributes)), Root = parent.DangerousGetHandle(),
                            Name = pinned.AddrOfPinnedObject(), Attributes = 0x40 };
                        SafeFileHandle h;
                        IoStatus io;
                        int status = NtOpenFile(out h, Synchronize | ReadAttributes | (list ? ListDirectory : 0) | (remove ? Delete : 0),
                            ref obj, out io, ShareReadWrite, OpenReparsePoint | 0x20 | 1);
                        GC.KeepAlive(parent);
                        if (status < 0) { if (h != null) h.Dispose(); throw new Win32Exception((int)RtlNtStatusToDosError(status)); }
                        return PlainDirectory(h);
                    }
                    finally { pinned.Free(); }
                }
                finally { chars.Free(); }
            }

            private static SafeFileHandle PlainDirectory(SafeFileHandle h)
            {
                try
                {
                    AttributeTag info;
                    if (!GetFileInformationByHandleEx(h, 9, out info, Marshal.SizeOf(typeof(AttributeTag))))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        throw new IOException("Skipped a linked folder or non-directory entry.");
                    return h;
                }
                catch { h.Dispose(); throw; }
            }

            internal static IEnumerable<FolderEntry> Entries(SafeFileHandle h)
            {
                // FILE_DIRECTORY_INFORMATION includes names and attributes without
                // requiring a filesystem to supply file IDs for an entire listing.
                const int bufferSize = 16384, nameOffset = 64;
                IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    byte restart = 1;
                    while (true)
                    {
                        IoStatus io;
                        int status = NtQueryDirectoryFile(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out io,
                            buffer, bufferSize, 1, 0, IntPtr.Zero, restart);
                        if (status == unchecked((int)0x80000006) || (restart != 0 && status == unchecked((int)0xc000000f))) yield break;
                        if (status != 0) throw new Win32Exception((int)RtlNtStatusToDosError(status));
                        restart = 0;
                        long size = io.Information.ToInt64();
                        if (size < nameOffset || size > bufferSize) throw new IOException("Invalid folder listing.");
                        int pos = 0;
                        while (true)
                        {
                            if (pos > size - nameOffset) throw new IOException("Invalid folder listing.");
                            int length = Marshal.ReadInt32(buffer, pos + 60);
                            int next = Marshal.ReadInt32(buffer, pos);
                            if (length <= 0 || (length & 1) != 0 || length > size - pos - nameOffset)
                                throw new IOException("Invalid folder name in listing.");
                            string name = Marshal.PtrToStringUni(IntPtr.Add(buffer, pos + nameOffset), length / 2);
                            if (name != "." && name != "..")
                            {
                                var attrs = (FileAttributes)Marshal.ReadInt32(buffer, pos + 56);
                                yield return new FolderEntry { Name = name, IsPlainDirectory =
                                    (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory };
                            }
                            if (next == 0) break;
                            if (next < nameOffset + length || next > size - pos) throw new IOException("Invalid folder listing.");
                            pos += next;
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }

            internal static void RemoveEmpty(SafeFileHandle h)
            {
                byte delete = 1;
                if (!SetFileInformationByHandle(h, 4, ref delete, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
    }
}
