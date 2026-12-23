using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FrameTwins
{
    // Keep the driver and its compiler outside the UI process. One short-lived
    // child per cold scene pass, with no access to file names via the protocol.
    internal sealed class SceneWorker : IDisposable
    {
        internal const string Command = "--scene-worker";
        internal const int Capacity = 64000;
        private const int Magic = 0x31534746;
        private readonly CancellationToken cancel;
        private readonly Process process;
        private BinaryWriter send;
        private BinaryReader receive;
        internal int Vendor { get; private set; }

        private static void ReadExactly(Stream input, byte[] data, int size)
        {
            for (int n = 0; n < size; )
            {
                int next = input.Read(data, n, size - n);
                if (next <= 0) throw new EndOfStreamException();
                n += next;
            }
        }

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);

        internal static int Run()
        {
            try
            {
                if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
                // Suppress system fault dialogs in this child only. A driver
                // crash closes the pipes so the parent can resume on the CPU.
                SetErrorMode(0x0001 | 0x0002);
                using (var reader = new BinaryReader(Console.OpenStandardInput()))
                using (var writer = new BinaryWriter(Console.OpenStandardOutput()))
                {
                    if (reader.ReadInt32() != Magic) return 1;
                    using (var gpu = OpenClScenes.Create(reader.ReadInt32(), Capacity))
                    {
                        writer.Write(Magic);
                        writer.Write(gpu.Vendor);
                        writer.Flush();
                        var pixels = new byte[Capacity * 288];
                        var age = new byte[Capacity];
                        var result = new byte[Capacity * 38];
                        while (true)
                        {
                            int count = reader.ReadInt32();
                            if (count == 0) return 0;
                            if (count < 0 || count > Capacity) return 1;
                            ReadExactly(reader.BaseStream, pixels, count * 288);
                            ReadExactly(reader.BaseStream, age, count);
                            gpu.Compute(pixels, age, result, count);
                            writer.Write(count);
                            writer.Write(result, 0, count * 38);
                            writer.Flush();
                        }
                    }
                }
            }
            catch (Exception) { return 1; } // The parent recomputes unverified work.
        }

        internal SceneWorker(int vendor, CancellationToken token)
        {
            cancel = token;
            cancel.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(typeof(SceneWorker).Assembly.Location, Command) {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            process = Process.Start(start);
            try
            {
                send = new BinaryWriter(process.StandardInput.BaseStream);
                receive = new BinaryReader(process.StandardOutput.BaseStream);
                Exchange(delegate {
                    send.Write(Magic);
                    send.Write(vendor);
                    send.Flush();
                    if (receive.ReadInt32() != Magic) throw new InvalidDataException();
                    Vendor = receive.ReadInt32();
                    if ((Vendor != 0x10de && Vendor != 0x1002 && Vendor != 0x8086) ||
                        (vendor != 0 && Vendor != vendor)) throw new InvalidDataException();
                }, 15000);
            }
            catch { Dispose(); throw; }
        }

        // Bound both reads and writes, including startup and a hung driver.
        // Only the private process object created above can be terminated.
        private void Stop()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void Exchange(Action action, int milliseconds)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (deadline.Token.Register(Stop))
            {
                deadline.CancelAfter(milliseconds);
                try { action(); }
                finally { cancel.ThrowIfCancellationRequested(); }
                if (deadline.IsCancellationRequested) throw new TimeoutException();
            }
        }

        internal void Compute(byte[] pixels, byte[] age, byte[] result, int count)
        {
            if (count < 1 || count > Capacity || pixels.Length < count * 288 ||
                age.Length < count || result.Length < count * 38) throw new ArgumentOutOfRangeException("count");
            cancel.ThrowIfCancellationRequested();
            Exchange(delegate {
                send.Write(count);
                send.Write(pixels, 0, count * 288);
                send.Write(age, 0, count);
                send.Flush();
                if (receive.ReadInt32() != count) throw new InvalidDataException();
                ReadExactly(receive.BaseStream, result, count * 38);
            }, 5000);
        }

        public void Dispose()
        {
            try
            {
                // Closing the input also signals EOF if normal shutdown fails.
                if (send != null) { send.Write(0); send.Flush(); }
                if (!process.WaitForExit(500)) Stop();
            }
            catch (IOException) { Stop(); }
            finally
            {
                if (receive != null) receive.Dispose();
                if (send != null) send.Dispose();
                process.Dispose();
            }
        }
    }
}
