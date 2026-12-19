#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LilithMono.Pipes;

// Mono's managed file handles are not used for these native kernel objects.
public sealed class SafePipeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal SafePipeHandle(IntPtr raw) : base(true) => SetHandle(raw);
    protected override bool ReleaseHandle() => LocalPipeWindows.CloseHandle(handle);
}

internal static class LocalPipeWindows
{
    internal const int PipeConnected = 535, IoPending = 997;
    internal const int BrokenPipe = 109, NoData = 232, PipeNotConnected = 233;
    private const int FileNotFound = 2, PipeBusy = 231;
    private const uint Overlapped = 0x40000000, RejectRemoteClients = 8;
    private const uint Duplex = 3, FirstInstance = 0x80000;
    private const uint ReadWrite = 0xc0000000, OpenExisting = 3;
    private const uint SecurityQosPresent = 0x100000, IdentificationOnly = 0x10000;

    // Unity Mono's DateTime.UtcNow can trail the .NET desktop client's
    // high-resolution clock by a Windows timer tick. Use the same precise
    // UTC source for request admission, without widening the validity window.
    internal static DateTimeOffset StatusUtcNow()
    {
        GetSystemTimePreciseAsFileTime(out long ticks);
        return new DateTimeOffset(DateTime.FromFileTimeUtc(ticks));
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern void GetSystemTimePreciseAsFileTime(out long ticks);

    internal static string PathFor(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 200)
            throw new ArgumentException("A local pipe name is required.", nameof(name));
        foreach (char c in name)
            if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') &&
                !(c >= '0' && c <= '9') && c != '-' && c != '_')
                throw new ArgumentException("Invalid local pipe name.", nameof(name));
        return @"\\.\pipe\" + name;
    }

    internal static IOException Failure(int error) =>
        new IOException("Local pipe I/O failed. Windows error " + error + ".");

    // WindowsIdentity.User is not implemented consistently across Unity Mono
    // builds. Resolve the process SID from the access token. No account names,
    // locale-specific lookups or permissive fallback ACLs.
    private static string CurrentSid()
    {
        const uint tokenQuery = 8;
        const int tokenUser = 1;
        if (!OpenProcessToken(GetCurrentProcess(), tokenQuery, out var token))
            throw Failure(Marshal.GetLastWin32Error());
        try
        {
            GetTokenInformation(token, tokenUser, IntPtr.Zero, 0, out var size);
            if (size <= 0 || size > 65536) throw Failure(Marshal.GetLastWin32Error());
            var data = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, tokenUser, data, size, out _))
                    throw Failure(Marshal.GetLastWin32Error());
                return SidString(Marshal.ReadIntPtr(data));
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        finally { CloseHandle(token); }
    }

    private static string SidString(IntPtr sid)
    {
        if (sid == IntPtr.Zero || !ConvertSidToStringSidW(sid, out var text))
            throw new IOException("Local pipe identity unavailable.");
        try { return Marshal.PtrToStringUni(text) ?? throw new IOException("Missing local pipe identity."); }
        finally { LocalFree(text); }
    }

    internal static SafePipeHandle CreateServer(string path, int instances, int inputSize, int outputSize)
    {
        var sid = CurrentSid();
        // Protected DACL, one allow ACE for the current user only. The owner
        // must also match a .NET CurrentUserOnly client's owner check.
        var sddl = "O:" + sid + "D:P(A;;GA;;;" + sid + ")";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out var descriptor, IntPtr.Zero))
            throw Failure(Marshal.GetLastWin32Error());
        try
        {
            var attributes = new SecurityAttributes
            {
                Size = Marshal.SizeOf(typeof(SecurityAttributes)),
                Descriptor = descriptor
            };
            var flags = Duplex | Overlapped | (instances == 1 ? FirstInstance : 0u);
            var raw = CreateNamedPipeW(path, flags, RejectRemoteClients,
                instances == -1 ? 255 : instances, outputSize, inputSize, 0, ref attributes);
            if (raw == new IntPtr(-1)) throw Failure(Marshal.GetLastWin32Error());
            return new SafePipeHandle(raw);
        }
        finally { LocalFree(descriptor); }
    }

    // A busy/absent server may be starting. Fail closed on all other errors.
    internal static SafePipeHandle? TryConnect(string path, bool currentUserOnly)
    {
        var raw = CreateFileW(path, ReadWrite, 0, IntPtr.Zero, OpenExisting,
            Overlapped | SecurityQosPresent | IdentificationOnly, IntPtr.Zero);
        if (raw == new IntPtr(-1))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == FileNotFound || error == PipeBusy) return null;
            throw Failure(error);
        }
        var pipe = new SafePipeHandle(raw);
        try
        {
            if (currentUserOnly)
            {
                const int kernelObject = 6, ownerInformation = 1;
                int error = GetSecurityInfo(raw, kernelObject, ownerInformation, out var owner,
                    IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
                if (error != 0) throw Failure(error);
                try
                {
                    if (!string.Equals(SidString(owner), CurrentSid(), StringComparison.Ordinal))
                        throw new UnauthorizedAccessException("Local pipe server owner mismatch.");
                }
                finally { LocalFree(descriptor); }
            }
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal int Size;
        internal IntPtr Descriptor;
        internal int Inherit;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct OverlappedBlock
    {
        internal IntPtr Internal, InternalHigh;
        internal uint Offset, OffsetHigh;
        internal IntPtr Event;
    }

    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr value);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int info, IntPtr data, int size, out int actual);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, int revision, out IntPtr descriptor, IntPtr size);
    [DllImport("advapi32.dll")]
    private static extern int GetSecurityInfo(IntPtr handle, int type, int information,
        out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateNamedPipeW(string name, uint access, uint mode,
        int instances, int outputSize, int inputSize, int timeout, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, int sharing, IntPtr attributes,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    internal static extern IntPtr CreateEventW(IntPtr attributes, bool manualReset, bool signaled, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ConnectNamedPipe(IntPtr pipe, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ReadFile(IntPtr pipe, IntPtr buffer, int size, out int read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool WriteFile(IntPtr pipe, IntPtr buffer, int size, out int wrote, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetOverlappedResult(IntPtr pipe, IntPtr overlapped, out int transferred, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CancelIoEx(IntPtr pipe, IntPtr overlapped);
}
