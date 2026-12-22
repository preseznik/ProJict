using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ProJict.Core.Agents;

namespace ProJict.App.Services;

/// <summary>
/// The program behind a connection on ProJict's agent pipe (#4d3a209a): Windows says which process opened the pipe, and
/// that process's parents lead to the Claude Code or Codex that started it (<see cref="AskingAgent.ClientOf"/>).
/// </summary>
internal static class ClientProcesses
{
    /// <summary>The Claude Code or Codex that started the bridge at the pipe's other end; null when it can't be told.</summary>
    public static ProcessEntry? Of(NamedPipeServerStream pipe) =>
        GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id) ? AskingAgent.ClientOf((int)id, Find) : null;

    /// <summary>A running process, its parent and when it started, all read from the one handle; null when it's gone or out of reach.</summary>
    public static ProcessEntry? Find(int id)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, id);
        if (process.IsInvalid) return null;
        var path = new StringBuilder(1024);
        var length = path.Capacity;
        // A process that ended stays readable while someone has it open: it's gone all the same.
        if (!GetProcessTimes(process, out var started, out var ended, out _, out _) || ended != 0 ||
            NtQueryInformationProcess(process, 0, out var basic, Marshal.SizeOf<BasicInformation>(), out _) != 0 ||
            !QueryFullProcessImageName(process, 0, path, ref length)) return null;
        return new ProcessEntry(id, (int)basic.ParentId, Path.GetFileName(path.ToString()), DateTime.FromFileTimeUtc(started));
    }

    private const int QueryLimitedInformation = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInformation
    {
        public nint ExitStatus;
        public nint Peb;
        public nint Affinity;
        public nint Priority;
        public nint Id;
        public nint ParentId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(int access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long started, out long ended, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int length);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int kind, out BasicInformation information, int size, out int needed);
}