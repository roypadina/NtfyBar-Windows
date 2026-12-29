using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NtfyBar.Core;

namespace NtfyBar.App;

/// <summary>Creates a capability-free AppContainer worker with all job limits in force before it runs.</summary>
internal sealed class WindowsPluginProcess : IPluginProcess
{
    internal const uint JobFlags = 0x2000 | 0x0200 | 0x0008; // Kill on close, job memory, active process count.
    internal const uint UiRestrictions = 0xFF;
    internal const int CommitLimit = 256 * 1024 * 1024;
    private const uint Inherit = 1;
    private const uint StartupUsesHandles = 0x100;
    private const uint CreationFlags = 0x00000004 | 0x00000400 | 0x00080000 | 0x08000000;
    private static readonly nuint HandleList = 0x00020002;
    private static readonly nuint SecurityCapabilitiesAttribute = 0x00020009;
    private static readonly nuint JobList = 0x0002000D;
    private const int InsufficientBuffer = 122;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;

    private readonly SafeFileHandle _job;
    private readonly SafeFileHandle _process;
    private readonly SafeFileHandle _send, _receive;
    private readonly string? _previewProfile;
    private int _closed;

    private WindowsPluginProcess(SafeFileHandle job, SafeFileHandle process, FileStream input, FileStream output,
        uint id, string? previewProfile)
    {
        (_job, _process, Input, Output, Id, _previewProfile) = (job, process, input, output, id, previewProfile);
        (_send, _receive) = (input.SafeFileHandle, output.SafeFileHandle);
    }

    public Stream Input { get; }
    public Stream Output { get; }
    internal uint Id { get; }

    internal uint? ExitCode
    {
        get
        {
            if (!WaitForExit(0)) return null;
            Check(GetExitCodeProcess(_process, out var code), "GetExitCodeProcess");
            return code;
        }
    }

    internal bool WaitForExit(uint milliseconds)
    {
        var result = WaitForSingleObject(_process, milliseconds);
        Check(result is WaitObject0 or WaitTimeout, "WaitForSingleObject");
        return result == WaitObject0;
    }

    internal static IPluginProcess StartForPlugin(string id, string source, bool preview = false, string? downloadDirectory = null,
        string? settingsDirectory = null) =>
        Start(Environment.ProcessPath ?? throw new InvalidOperationException("No executable path"), PluginHost.Argument,
            id, source, preview, downloadDirectory, settingsDirectory);

    internal static WindowsPluginProcess Start(string executable, string arguments, string id = "default", string source = "",
        bool preview = false, string? downloadDirectory = null, string? settingsDirectory = null)
    {
        try
        {
            PluginSandboxFiles.Prepare(executable, settingsDirectory ?? ConfigStore.DefaultDirectory,
                downloadDirectory ?? AppConfig.DefaultDownloadDir);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or SecurityException)
        {
            throw new IOException("Couldn't verify the plugin sandbox folders.", ex);
        }
        var packageName = PluginAppContainer.Name(id, source);
        var profile = preview ? PluginAppContainer.Name(id, source, preview: true) : packageName;
        var job = CreateJobObject(IntPtr.Zero, null);
        SafeFileHandle? process = null;
        FileStream? send = null, receive = null;
        try
        {
            Check(!job.IsInvalid, "CreateJobObjectW");
            using var sid = PluginAppContainer.Open(profile, packageName);
            var limits = new ExtendedLimits
            {
                BasicLimitInformation = new() { LimitFlags = JobFlags, ActiveProcessLimit = 1 },
                JobMemoryLimit = CommitLimit,
            };
            Set(job, 9, limits);
            Set(job, 4, UiRestrictions);

            var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = true };
            Check(CreatePipe(out var childIn, out var parentIn, ref security, 0), "CreatePipe (stdin)");
            using (childIn)
            using (parentIn)
            {
                Check(CreatePipe(out var parentOut, out var childOut, ref security, 0), "CreatePipe (stdout)");
                using (parentOut)
                using (childOut)
                using (var error = CreateFile("NUL", 0x40000000, 3, ref security, 3, 0, IntPtr.Zero))
                {
                    Check(!error.IsInvalid, "CreateFileW (NUL)");
                    Check(SetHandleInformation(parentIn, Inherit, 0), "SetHandleInformation (stdin)");
                    Check(SetHandleInformation(parentOut, Inherit, 0), "SetHandleInformation (stdout)");

                    using var attributes = new StartupAttributes(job, sid, childIn, childOut, error);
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
                    // Only what the host needs. Windows points the last three at the container's own folders,
                    // and refuses to start a container (error 203) when they are not there.
                    var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    var environment = Marshal.StringToHGlobalUni(string.Concat(new[]
                    {
                        "DOTNET_EnableDiagnostics=0", "DOTNET_GCHeapHardLimit=8000000", $"LOCALAPPDATA={local}",
                        $"SystemRoot={Environment.GetFolderPath(Environment.SpecialFolder.Windows)}",
                        $"TEMP={local}\\Temp", $"TMP={local}\\Temp",
                    }.Select(entry => entry + "\0")));
                    ProcessInfo info;
                    try
                    {
                        Check(CreateProcess(executable, new StringBuilder($"\"{executable}\" {arguments}"), IntPtr.Zero,
                            IntPtr.Zero, true, CreationFlags, environment, Environment.SystemDirectory, ref startup, out info),
                            "CreateProcessW (AppContainer and job)");
                    }
                    finally { Marshal.FreeHGlobal(environment); }
                    process = new SafeFileHandle(info.Process, true);
                    using var thread = new SafeFileHandle(info.Thread, true);
                    send = Take(parentIn, FileAccess.Write);
                    receive = Take(parentOut, FileAccess.Read);
                    Check(ResumeThread(thread) != uint.MaxValue, "ResumeThread");
                    return new(job, process, send, receive, info.Id, preview ? profile : null);
                }
            }
        }
        catch
        {
            job.Dispose();
            if (process is not null) TerminateProcess(process, 2);
            FinishProcess(process, preview ? profile : null);
            send?.Dispose();
            receive?.Dispose();
            throw;
        }
    }

    internal (bool Assigned, uint Flags, uint Active, nuint Memory, uint Ui) InspectJob()
    {
        Check(IsProcessInJob(_process, _job, out var assigned), "IsProcessInJob");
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
            Check(QueryInformationJobObject(_job, infoClass, buffer, (uint)size, IntPtr.Zero), "QueryInformationJobObject");
            return Marshal.PtrToStructure<T>(buffer);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _job.Dispose();
        // Job close terminates the worker. Close the pipes without flushing a partial write.
        FinishProcess(_process, _previewProfile);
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
            Check(SetInformationJobObject(job, infoClass, buffer, (uint)size), $"SetInformationJobObject ({infoClass})");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void FinishProcess(SafeFileHandle? process, string? previewProfile)
    {
        // Termination can complete after the job handle closes. Give it time to release profile files.
        var exited = process is null || WaitForSingleObject(process, 2_000) == WaitObject0;
        process?.Dispose();
        if (!exited || previewProfile is null) return;
        try { PluginAppContainer.Remove(previewProfile); }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or SecurityException)
        {
            // Keep the catalog entry for package uninstall or --cleanup to retry.
        }
    }

    private static void Check(bool ok, string operation)
    {
        if (ok) return;
        var error = Marshal.GetLastWin32Error();
        throw new Win32Exception(error, $"{operation} failed (Windows error {error}).");
    }

    private sealed class StartupAttributes : IDisposable
    {
        private const int AttributeCount = 3;
        private readonly IntPtr _handles, _job, _capabilities;
        private bool _initialized;
        internal IntPtr Pointer { get; }

        internal StartupAttributes(SafeFileHandle job, PluginAppContainer.ProfileSid sid, params SafeFileHandle[] handles)
        {
            nuint size = 0;
            Check(!InitializeProcThreadAttributeList(IntPtr.Zero, AttributeCount, 0, ref size)
                && Marshal.GetLastWin32Error() == InsufficientBuffer, "InitializeProcThreadAttributeList (size)");
            try
            {
                Pointer = Marshal.AllocHGlobal(checked((int)size));
                _handles = Marshal.AllocHGlobal(handles.Length * IntPtr.Size);
                _job = Marshal.AllocHGlobal(IntPtr.Size);
                var capabilitiesSize = Marshal.SizeOf<SecurityCapabilities>();
                _capabilities = Marshal.AllocHGlobal(capabilitiesSize);
                Check(InitializeProcThreadAttributeList(Pointer, AttributeCount, 0, ref size),
                    "InitializeProcThreadAttributeList");
                _initialized = true;
                for (var i = 0; i < handles.Length; i++) Marshal.WriteIntPtr(_handles, i * IntPtr.Size, handles[i].DangerousGetHandle());
                Check(UpdateProcThreadAttribute(Pointer, 0, HandleList, _handles,
                    (nuint)(handles.Length * IntPtr.Size), IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute (handles)");
                // Assignment is part of CreateProcess. Even a parent crash before ResumeThread
                // leaves the suspended child covered by the kill-on-close job.
                Marshal.WriteIntPtr(_job, job.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(Pointer, 0, JobList, _job, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero),
                    "UpdateProcThreadAttribute (job)");
                Marshal.StructureToPtr(new SecurityCapabilities { AppContainerSid = sid.DangerousGetHandle() }, _capabilities, false);
                Check(UpdateProcThreadAttribute(Pointer, 0, SecurityCapabilitiesAttribute, _capabilities,
                    (nuint)capabilitiesSize, IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute (AppContainer)");
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (_initialized) DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(_handles);
            Marshal.FreeHGlobal(_job);
            Marshal.FreeHGlobal(_capabilities);
            Marshal.FreeHGlobal(Pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid, Capabilities;
        public uint CapabilityCount, Reserved;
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
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeFileHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
}
