using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace FrameTwins
{
    // IFileOperation can change a recycle request into a permanent delete.
    // Reject unsupported targets before queueing, then veto any downgrade
    // inside PreDeleteItem. Never retry with permanent deletion.
    public static class RecycleBin
    {
        private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket";
        private const string Policy = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        private const string Disabled = "The Recycle Bin is disabled on this drive. The item was left in place.";
        private const string Unsupported = "Windows could not verify a local Recycle Bin for this path.";
        private const string Unconfirmed = "Windows did not confirm a move to the Recycle Bin. Check the original location and rescan.";

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetVolumePathName(string path, StringBuilder root, int length);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder name, int length);
        [StructLayout(LayoutKind.Sequential)]
        private struct BinInfo { internal int Size; internal long Bytes, Count; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHQueryRecycleBin(string root, ref BinInfo info);

        private static int? Setting(RegistryKey hive, string path, string name)
        {
            using (var key = hive.OpenSubKey(path))
            {
                object value = key == null ? null : key.GetValue(name);
                if (value == null) return null;
                if (!(value is int)) throw new IOException(Unsupported);
                return (int)value;
            }
        }

        internal static void Check(string path, Dictionary<string, long> plannedBytes = null)
        {
            string root = Path.GetPathRoot(path);
            if (root == null || root.Length != 3 || root[1] != ':' || path.Length <= 3 ||
                path.IndexOf(':', 2) >= 0 || !String.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal) ||
                path.StartsWith(root + "$Recycle.Bin\\", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(root).DriveType != DriveType.Fixed) throw new IOException(Unsupported);
            var volume = new StringBuilder(64);
            if (!GetVolumePathName(path, volume, volume.Capacity) ||
                !String.Equals(volume.ToString(), root, StringComparison.OrdinalIgnoreCase) ||
                !GetVolumeNameForVolumeMountPoint(root, volume, volume.Capacity)) throw new IOException(Unsupported);
            string name = volume.ToString();
            int brace = name.IndexOf('{');
            Guid id;
            if (brace < 0 || !Guid.TryParseExact(name.Substring(brace).TrimEnd('\\'), "B", out id))
                throw new IOException(Unsupported);
            string settings = Explorer + @"\Volume\" + id.ToString("B");
            if (Setting(Registry.LocalMachine, Policy, "NoRecycleFiles").GetValueOrDefault() != 0 ||
                Setting(Registry.CurrentUser, Policy, "NoRecycleFiles").GetValueOrDefault() != 0 ||
                Setting(Registry.CurrentUser, Explorer, "NukeOnDelete").GetValueOrDefault() != 0 ||
                Setting(Registry.CurrentUser, settings, "NukeOnDelete").GetValueOrDefault() != 0)
                throw new IOException(Disabled);

            var item = new FileInfo(path);
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
                throw new IOException("A linked or read-only item cannot be recycled.");
            long bytes = (attributes & FileAttributes.Directory) != 0 ? 0 : item.Length;
            int? limit = Setting(Registry.CurrentUser, settings, "MaxCapacity");
            if (!limit.HasValue || limit.Value < 0)
                throw new IOException("Windows did not report the Recycle Bin limit. Check Recycle Bin properties for this drive.");
            var info = new BinInfo { Size = Marshal.SizeOf(typeof(BinInfo)) };
            if (SHQueryRecycleBin(root, ref info) != 0 || info.Bytes < 0) throw new IOException(Unsupported);
            long planned = 0;
            if (plannedBytes != null) plannedBytes.TryGetValue(settings, out planned);
            long available = limit.Value * 1024L * 1024L - info.Bytes;
            if (available <= planned || bytes > available - planned)
                throw new IOException("The Recycle Bin does not have enough space on this drive.");
            if (plannedBytes != null) plannedBytes[settings] = planned + bytes;
        }

        internal static void Move(string path, Action validate)
        {
            if (validate == null) throw new ArgumentNullException("validate");
            Check(path);
            // File review runs on the thread pool. Windows Shell file operations
            // require an STA, and the caller must retain its locks until completion.
            Exception failure = null;
            var thread = new Thread(delegate()
            {
                try { Run(path, validate); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null)
                throw new IOException("Could not move to the Recycle Bin. " + failure.Message, failure);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
        private static extern void SHCreateItemFromParsingName(string path, IntPtr context, ref Guid iid, out IShellItem item);

        private static void Run(string path, Action validate)
        {
            const uint silent = 0x4, noConfirmation = 0x10, noErrorUI = 0x400,
                noRecursion = 0x1000, noConnectedElements = 0x2000,
                recycleOnDelete = 0x80000, earlyFailure = 0x100000;
            IShellItem item = null;
            IFileOperation operation = null;
            try
            {
                Guid iid = typeof(IShellItem).GUID;
                SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out item);
                operation = (IFileOperation)new FileOperation();
                operation.SetOperationFlags(recycleOnDelete | silent | noConfirmation | noErrorUI |
                    earlyFailure | noRecursion | noConnectedElements);
                var sink = new RecycleOnly(path, validate);
                operation.DeleteItem(item, sink);
                int result = operation.PerformOperations();
                if (sink.Failure != null) throw sink.Failure;
                if (result < 0) Marshal.ThrowExceptionForHR(result);
                int aborted;
                operation.GetAnyOperationsAborted(out aborted);
                if (aborted != 0 || !sink.Recycled) throw new IOException(Unconfirmed);
            }
            finally
            {
                if (operation != null) Marshal.ReleaseComObject(operation);
                if (item != null) Marshal.ReleaseComObject(item);
            }
        }

        [ComImport, Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
        private class FileOperation { }

        [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOperation
        {
            void Advise(IntPtr sink, out uint cookie);
            void Unadvise(uint cookie);
            void SetOperationFlags(uint flags);
            void SetProgressMessage(IntPtr message);
            void SetProgressDialog(IntPtr dialog);
            void SetProperties(IntPtr properties);
            void SetOwnerWindow(IntPtr window);
            void ApplyPropertiesToItem(IntPtr item);
            void ApplyPropertiesToItems(IntPtr items);
            void RenameItem(IntPtr item, IntPtr name, IntPtr sink);
            void RenameItems(IntPtr items, IntPtr name);
            void MoveItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
            void MoveItems(IntPtr items, IntPtr destination);
            void CopyItem(IntPtr item, IntPtr destination, IntPtr name, IntPtr sink);
            void CopyItems(IntPtr items, IntPtr destination);
            void DeleteItem(IShellItem item, IProgressSink sink);
            void DeleteItems(IntPtr items);
            void NewItem(IntPtr destination, uint attributes, IntPtr name, IntPtr templateName, IntPtr sink);
            [PreserveSig] int PerformOperations();
            void GetAnyOperationsAborted(out int aborted);
        }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IShellItem
        {
            void BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint type, [MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IProgressSink
        {
            [PreserveSig] int StartOperations();
            [PreserveSig] int FinishOperations(int result);
            [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
            [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
            [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name);
            [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created);
            [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name);
            [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created);
            [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
            [PreserveSig] int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created);
            [PreserveSig] int PreNewItem(uint flags, IntPtr destination, IntPtr name);
            [PreserveSig] int PostNewItem(uint flags, IntPtr destination, IntPtr name, IntPtr templateName, uint attributes, int result, IntPtr created);
            [PreserveSig] int UpdateProgress(uint total, uint completed);
            [PreserveSig] int ResetTimer();
            [PreserveSig] int PauseTimer();
            [PreserveSig] int ResumeTimer();
        }

        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class RecycleOnly : IProgressSink
        {
            private const int Abort = unchecked((int)0x80004004);
            private readonly string path;
            private readonly Action validate;
            private bool approved;
            internal Exception Failure;
            internal bool Recycled;

            internal RecycleOnly(string path, Action validate) { this.path = path; this.validate = validate; }

            public int PreDeleteItem(uint flags, IShellItem item)
            {
                const uint recycleIfPossible = 0x80, fileSystemPath = 0x80058000;
                try
                {
                    if (Failure != null || (flags & recycleIfPossible) == 0 || approved || item == null)
                        throw new IOException("Windows could not recycle this item. Permanent deletion was blocked.");
                    string actual;
                    item.GetDisplayName(fileSystemPath, out actual);
                    if (!String.Equals(path, actual, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Windows selected an unexpected path. Scan again.");
                    Check(path);
                    validate();
                    approved = true;
                    return 0;
                }
                catch (Exception ex) { Failure = ex; return Abort; }
            }

            public int PostDeleteItem(uint flags, IntPtr item, int result, IntPtr created)
            {
                // A successful HRESULT alone does not prove that the item was recycled.
                Recycled = approved && result >= 0 && created != IntPtr.Zero;
                if (result < 0 && Failure == null) Failure = Marshal.GetExceptionForHR(result);
                return Recycled ? 0 : Abort;
            }

            public int StartOperations() { return 0; }
            public int FinishOperations(int result) { return 0; }
            public int PreRenameItem(uint flags, IntPtr item, IntPtr name) { return Abort; }
            public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) { return 0; }
            public int PreMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name) { return Abort; }
            public int PostMoveItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created) { return 0; }
            public int PreCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name) { return Abort; }
            public int PostCopyItem(uint flags, IntPtr item, IntPtr destination, IntPtr name, int result, IntPtr created) { return 0; }
            public int PreNewItem(uint flags, IntPtr destination, IntPtr name) { return Abort; }
            public int PostNewItem(uint flags, IntPtr destination, IntPtr name, IntPtr templateName, uint attributes, int result, IntPtr created) { return 0; }
            public int UpdateProgress(uint total, uint completed) { return 0; }
            public int ResetTimer() { return 0; }
            public int PauseTimer() { return 0; }
            public int ResumeTimer() { return 0; }
        }
    }
}
