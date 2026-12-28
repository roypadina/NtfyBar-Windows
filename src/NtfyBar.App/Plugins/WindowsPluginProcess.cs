using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>Creates the worker suspended and resumes it only after all job limits are in force.</summary>
internal sealed class WindowsPluginProcess : IPluginProcess
{
    internal const uint JobFlags = 0x2000 | 0x0200 | 0x0008; // Kill on close, job memory, active process count.
    internal const uint UiRestrictions = 0xFF;
    internal const int CommitLimit = 256 * 1024 * 1024;
    private const uint Inherit = 1;
    private const uint StartupUsesHandles = 0x100;
    private const uint CreationFlags = 0x00000004 | 0x00000400 | 0x00080000 | 0x08000000;
    private static readonly nuint HandleList = 0x00020002;
    private static readonly nuint JobList = 0x0002000D;

    private readonly SafeFileHandle _job;
    private readonly SafeFileHandle _process;
    private readonly SafeFileHandle _send, _receive;
    private int _closed;

    private WindowsPluginProcess(SafeFileHandle job, SafeFileHandle process, FileStream input, FileStream output, uint id)
    {
        (_job, _process, Input, Output, Id) = (job, process, input, output, id);
        (_send, _receive) = (input.SafeFileHandle, output.SafeFileHandle);
    }

    public Stream Input { get; }
    public Stream Output { get; }
    internal uint Id { get; }

    internal static IPluginProcess Start() => Start(
        Environment.ProcessPath ?? throw new InvalidOperationException("No executable path"), PluginHost.Argument);

    internal static WindowsPluginProcess Start(string executable, string arguments)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        SafeFileHandle? process = null;
        FileStream? send = null, receive = null;
        try
        {
            Check(!job.IsInvalid);
            var limits = new ExtendedLimits
            {
                BasicLimitInformation = new() { LimitFlags = JobFlags, ActiveProcessLimit = 1 },
                JobMemoryLimit = CommitLimit,
            };
            Set(job, 9, limits);
            Set(job, 4, UiRestrictions);

            var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = true };
            Check(CreatePipe(out var childIn, out var parentIn, ref security, 0));
            using (childIn)
            using (parentIn)
            {
                Check(CreatePipe(out var parentOut, out var childOut, ref security, 0));
                using (parentOut)
                using (childOut)
                using (var error = CreateFile("NUL", 0x40000000, 3, ref security, 3, 0, IntPtr.Zero))
                {
                    Check(!error.IsInvalid);
                    Check(SetHandleInformation(parentIn, Inherit, 0));
                    Check(SetHandleInformation(parentOut, Inherit, 0));

                    using var attributes = new StartupAttributes(job, childIn, childOut, error);
                    var startup = new StartupInfoEx
                    {
                        Info = new()
                        {
                            Size = Marshal.SizeOf<StartupInfoEx>(), Flags = StartupUsesHandles,
                            Input = childIn.DangerousGetHandle(), Output = childOut.DangerousGetHandle(),
                            Error = error.DangerousGetHandle(),
                        },
                        Attributes = attributes.Pointer,
                    };
                    var environment = Marshal.StringToHGlobalUni($"DOTNET_EnableDiagnostics=0\0DOTNET_GCHeapHardLimit=8000000\0SystemRoot={Environment.GetFolderPath(Environment.SpecialFolder.Windows)}\0");
                    ProcessInfo info;
                    try
                    {
                        Check(CreateProcess(executable, new StringBuilder($"\"{executable}\" {arguments}"), IntPtr.Zero,
                            IntPtr.Zero, true, CreationFlags, environment, Environment.SystemDirectory, ref startup, out info));
                    }
                    finally { Marshal.FreeHGlobal(environment); }
                    process = new SafeFileHandle(info.Process, true);
                    using var thread = new SafeFileHandle(info.Thread, true);
                    send = Take(parentIn, FileAccess.Write);
                    receive = Take(parentOut, FileAccess.Read);
                    Check(ResumeThread(thread) != uint.MaxValue);
                    return new(job, process, send, receive, info.Id);
                }
            }
        }
        catch
        {
            if (process is not null)
            {
                TerminateProcess(process, 2);
                process.Dispose();
            }
            job.Dispose();
            send?.Dispose();
            receive?.Dispose();
            throw;
        }
    }

    internal (bool Assigned, uint Flags, uint Active, nuint Memory, uint Ui) InspectJob()
    {
        Check(IsProcessInJob(_process, _job, out var assigned));
        var limits = Query<ExtendedLimits>(9);
        return (assigned, limits.BasicLimitInformation.LimitFlags, limits.BasicLimitInformation.ActiveProcessLimit,
            limits.JobMemoryLimit, Query<uint>(4));
    }

    private T Query<T>(int infoClass) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Check(QueryInformationJobObject(_job, infoClass, buffer, (uint)size, IntPtr.Zero));
            return Marshal.PtrToStructure<T>(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _job.Dispose();
        // Job close terminates the worker. Close the pipes without flushing a partial write.
        _process.Dispose();
        _send.Dispose();
        _receive.Dispose();
    }

    private static FileStream Take(SafeFileHandle source, FileAccess access)
    {
        var handle = new SafeFileHandle(source.DangerousGetHandle(), ownsHandle: true);
        source.SetHandleAsInvalid();
        try { return new FileStream(handle, access, bufferSize: 1); }
        catch { handle.Dispose(); throw; }
    }

    private static void Set<T>(SafeFileHandle job, int infoClass, T value) where T : struct
    {
        var size = Marshal.SizeOf<T>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(value, buffer, false);
            Check(SetInformationJobObject(job, infoClass, buffer, (uint)size));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void Check(bool ok)
    {
        if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private sealed class StartupAttributes : IDisposable
    {
        private readonly IntPtr _handles, _job;
        private bool _initialized;
        internal IntPtr Pointer { get; }

        internal StartupAttributes(SafeFileHandle job, params SafeFileHandle[] handles)
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            Pointer = Marshal.AllocHGlobal(checked((int)size));
            _handles = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
            _job = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                Check(InitializeProcThreadAttributeList(Pointer, 2, 0, ref size));
                _initialized = true;
                for (var i = 0; i < handles.Length; i++) Marshal.WriteIntPtr(_handles, i * IntPtr.Size, handles[i].DangerousGetHandle());
                Check(UpdateProcThreadAttribute(Pointer, 0, HandleList, _handles,
                    (nuint)(handles.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero));
                // Assignment is part of CreateProcess. Even a parent crash before ResumeThread
                // leaves the suspended child covered by the kill-on-close job.
                Marshal.WriteIntPtr(_job, job.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(Pointer, 0, JobList, _job, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (_initialized) DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(_handles);
            Marshal.FreeHGlobal(_job);
            Marshal.FreeHGlobal(Pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public IntPtr Descriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool Inherit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public ushort ShowWindow, ReservedCount;
        public IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo Info;
        public IntPtr Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public uint Id, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits BasicLimitInformation;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool assigned);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, IntPtr info, uint size, IntPtr returnedSize);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SecurityAttributes attributes, uint size);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, ref SecurityAttributes attributes,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value, nuint size,
        IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcess(string executable, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
        ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint code);
}
