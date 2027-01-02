using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace McpHost.Core.Modules;

// Scope the no-fault-dialog rule to one FFmpeg/ffprobe process. Do not change
// the error mode of Tray, the host or the user's Windows session.
internal static class MediaProcessJob
{
    private const uint DieOnUnhandledException = 0x400;
    private const int ExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public BasicLimits Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", ExactSpelling=true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes,nint name);
    [DllImport("kernel32.dll", ExactSpelling=true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job,int infoClass,ref Limits info,uint size);
    [DllImport("kernel32.dll", ExactSpelling=true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle process);

    // Some outer jobs restrict nested assignment. Keep the existing timeout and
    // exit-code handling available even in that case.
    internal static SafeFileHandle? Attach(Process process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job=CreateJobObjectW(0,0);
        var limits=new Limits { Basic=new BasicLimits { Flags=DieOnUnhandledException } };
        if (!job.IsInvalid && SetInformationJobObject(job,ExtendedLimitInformation,ref limits,(uint)Marshal.SizeOf<Limits>()) &&
            AssignProcessToJobObject(job,process.SafeHandle)) return job;
        job.Dispose();
        return null;
    }
}
