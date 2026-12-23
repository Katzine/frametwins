using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace FrameTwins
{
    // Owned by one isolated worker. The queue is in order and all host transfers
    // are blocking, so no OpenCL call retains a managed buffer after returning.
    internal sealed class OpenClScenes : IDisposable
    {
        private const int PixelBytes = 288, FrameBytes = 38;
        private const ulong Gpu = 4, ReadOnly = 4, WriteOnly = 2;
        private const uint VendorId = 0x1001, ComputeUnits = 0x1002, LittleEndian = 0x1026,
            Available = 0x1027, CompilerAvailable = 0x1028, UnifiedMemory = 0x1035;
        private readonly int capacity;
        private IntPtr context, queue, program, kernel, input, history, output;
        internal int Vendor { get; private set; }

        private sealed class Device
        {
            internal IntPtr Platform, Id;
            internal int Vendor;
            internal bool Discrete;
            internal uint Units;
        }

        private static uint Info(IntPtr device, uint field)
        {
            uint value;
            return clGetDeviceInfo(device, field, 4, out value, IntPtr.Zero) == 0 ? value : 0;
        }

        private static IEnumerable<Device> Candidates(int requestedVendor)
        {
            var platforms = new IntPtr[64];
            var devices = new IntPtr[64];
            uint platformCount;
            Check(clGetPlatformIDs((uint)platforms.Length, platforms, out platformCount));
            for (int p = 0; p < platformCount && p < platforms.Length; p++)
            {
                uint count;
                if (clGetDeviceIDs(platforms[p], Gpu, (uint)devices.Length, devices, out count) != 0) continue;
                for (int d = 0; d < count && d < devices.Length; d++)
                {
                    IntPtr id = devices[d];
                    int vendor = (int)Info(id, VendorId);
                    if (vendor != 0x10de && vendor != 0x1002 && vendor != 0x8086) continue;
                    if (requestedVendor != 0 && vendor != requestedVendor) continue;
                    if (Info(id, LittleEndian) != 1 || Info(id, Available) != 1 || Info(id, CompilerAvailable) != 1) continue;
                    yield return new Device { Id = id, Platform = platforms[p], Vendor = vendor,
                        Discrete = Info(id, UnifiedMemory) == 0, Units = Info(id, ComputeUnits) };
                }
            }
        }

        internal static OpenClScenes Create(int requestedVendor, int capacity)
        {
            if (IntPtr.Size != 8 || !BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
            if (capacity <= 0 || capacity > int.MaxValue / PixelBytes) throw new ArgumentOutOfRangeException("capacity");
            Exception last = null;
            foreach (var device in Candidates(requestedVendor).OrderByDescending(x => x.Discrete).ThenByDescending(x => x.Units))
            {
                var session = new OpenClScenes(capacity, device.Vendor);
                bool ready = false;
                try
                {
                    session.Initialize(device.Platform, device.Id);
                    ready = true;
                    return session;
                }
                catch (InvalidOperationException ex) { last = ex; }
                finally { if (!ready) session.Dispose(); }
            }
            throw new InvalidOperationException("No compatible OpenCL GPU available.", last);
        }

        private OpenClScenes(int capacity, int vendor)
        {
            this.capacity = capacity;
            Vendor = vendor;
        }

        private static void Check(int error)
        {
            if (error != 0) throw new InvalidOperationException("OpenCL error " + error);
        }

        private static IntPtr Handle(IntPtr handle, int error)
        {
            Check(error);
            if (handle == IntPtr.Zero) throw new InvalidOperationException("Missing OpenCL object.");
            return handle;
        }

        private void Initialize(IntPtr platform, IntPtr device)
        {
            int error;
            var properties = new[] { new IntPtr(0x1084), platform, IntPtr.Zero }; // CL_CONTEXT_PLATFORM
            context = Handle(clCreateContext(properties, 1, ref device, IntPtr.Zero, IntPtr.Zero, out error), error);
            queue = Handle(clCreateCommandQueue(context, device, 0, out error), error);
            IntPtr code = Marshal.StringToHGlobalAnsi(SceneKernel.Source);
            try { program = Handle(clCreateProgramWithSource(context, 1, ref code, IntPtr.Zero, out error), error); }
            finally { Marshal.FreeHGlobal(code); }
            Check(clBuildProgram(program, 1, ref device, "-cl-std=CL1.2", IntPtr.Zero, IntPtr.Zero));
            kernel = Handle(clCreateKernel(program, "describe", out error), error);
            input = Handle(clCreateBuffer(context, ReadOnly, (ulong)capacity * PixelBytes, IntPtr.Zero, out error), error);
            history = Handle(clCreateBuffer(context, ReadOnly, (ulong)capacity, IntPtr.Zero, out error), error);
            output = Handle(clCreateBuffer(context, WriteOnly, (ulong)capacity * FrameBytes, IntPtr.Zero, out error), error);
            Check(clSetKernelArg(kernel, 0, 8, ref input));
            Check(clSetKernelArg(kernel, 1, 8, ref history));
            Check(clSetKernelArg(kernel, 2, 8, ref output));
        }

        internal void Compute(byte[] pixels, byte[] age, byte[] result, int count)
        {
            if (context == IntPtr.Zero) throw new ObjectDisposedException("OpenClScenes");
            if (count <= 0 || count > capacity || pixels.Length < count * PixelBytes ||
                age.Length < count || result.Length < count * FrameBytes) throw new ArgumentOutOfRangeException("count");
            for (int i = 0; i < count; i++)
                if (age[i] > 4 || age[i] > i) throw new ArgumentException("Invalid scene history.");

            Check(clEnqueueWriteBuffer(queue, input, 1, 0, (ulong)count * PixelBytes, pixels, 0, IntPtr.Zero, IntPtr.Zero));
            Check(clEnqueueWriteBuffer(queue, history, 1, 0, (ulong)count, age, 0, IntPtr.Zero, IntPtr.Zero));
            ulong local = 64, global = local * (ulong)count;
            Check(clEnqueueNDRangeKernel(queue, kernel, 1, IntPtr.Zero, ref global, ref local, 0, IntPtr.Zero, IntPtr.Zero));
            Check(clEnqueueReadBuffer(queue, output, 1, 0, (ulong)count * FrameBytes, result, 0, IntPtr.Zero, IntPtr.Zero));
        }

        public void Dispose()
        {
            if (context == IntPtr.Zero) return;
            if (kernel != IntPtr.Zero) clReleaseKernel(kernel);
            if (output != IntPtr.Zero) clReleaseMemObject(output);
            if (history != IntPtr.Zero) clReleaseMemObject(history);
            if (input != IntPtr.Zero) clReleaseMemObject(input);
            if (program != IntPtr.Zero) clReleaseProgram(program);
            if (queue != IntPtr.Zero) clReleaseCommandQueue(queue);
            clReleaseContext(context);
            context = IntPtr.Zero;
        }

        // Windows x64 OpenCL ABI: size_t and bitfields are 64-bit, cl_bool is 32-bit.
        // Only use the installed system loader. No vendor SDK or bundled runtime.
        private const string Library = "OpenCL.dll";
        private const DllImportSearchPath SystemOnly = DllImportSearchPath.System32;

        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clGetPlatformIDs(uint limit, [Out] IntPtr[] platforms, out uint count);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clGetDeviceIDs(IntPtr platform, ulong type, uint limit, [Out] IntPtr[] devices, out uint count);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clGetDeviceInfo(IntPtr device, uint field, ulong size, out uint value, IntPtr sizeOut);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern IntPtr clCreateContext(IntPtr[] properties, uint count, ref IntPtr device, IntPtr callback, IntPtr data, out int error);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern IntPtr clCreateCommandQueue(IntPtr context, IntPtr device, ulong flags, out int error);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern IntPtr clCreateProgramWithSource(IntPtr context, uint count, ref IntPtr strings, IntPtr lengths, out int error);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern int clBuildProgram(IntPtr program, uint count, ref IntPtr device, string options, IntPtr callback, IntPtr data);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr clCreateKernel(IntPtr program, string name, out int error);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern IntPtr clCreateBuffer(IntPtr context, ulong flags, ulong bytes, IntPtr data, out int error);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clSetKernelArg(IntPtr kernel, uint index, ulong size, ref IntPtr value);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clEnqueueWriteBuffer(IntPtr queue, IntPtr buffer, uint blocking, ulong offset, ulong size,
            [In] byte[] data, uint waitCount, IntPtr waitList, IntPtr completed);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clEnqueueNDRangeKernel(IntPtr queue, IntPtr kernel, uint dimensions, IntPtr offset,
            ref ulong globalSize, ref ulong localSize, uint waitCount, IntPtr waitList, IntPtr completed);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clEnqueueReadBuffer(IntPtr queue, IntPtr buffer, uint blocking, ulong offset, ulong size,
            [Out] byte[] data, uint waitCount, IntPtr waitList, IntPtr completed);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clReleaseMemObject(IntPtr buffer);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clReleaseKernel(IntPtr kernel);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clReleaseProgram(IntPtr program);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clReleaseCommandQueue(IntPtr queue);
        [DefaultDllImportSearchPaths(SystemOnly), DllImport(Library, ExactSpelling = true)]
        private static extern int clReleaseContext(IntPtr context);
    }
}
