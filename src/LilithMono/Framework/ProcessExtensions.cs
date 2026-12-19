#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace System.Diagnostics;

// Mono lacks the .NET 6 overloads used by the bounded tool and voice-host
// launchers. The existing callers retain their dispatch and timeout policy.
internal static class ProcessExtensions
{
    internal static async Task WaitForExitAsync(this Process process, CancellationToken cancellationToken = default)
    {
        // Never capture the Unity context. The capability harness may wait
        // synchronously for this task while draining the two output streams.
        while (!process.WaitForExit(0))
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
    }

    internal static void Kill(this Process process, bool entireProcessTree)
    {
        var root = new Target(process);
        if (!entireProcessTree) { root.Stop(); return; }

        // Bind every candidate to a retained process handle, not a later PID
        // lookup. Recheck parentage after opening all handles, before any effect.
        var tree = new List<Target> { root };
        try
        {
            var parents = SnapshotParents();
            var seen = new HashSet<int> { root.Id };
            for (int i = 0; i < tree.Count; i++)
            {
                var parent = tree[i];
                foreach (var pair in parents)
                {
                    if (pair.Value != parent.Id || !seen.Add(pair.Key)) continue;
                    Process? child = null;
                    try
                    {
                        try { child = Process.GetProcessById(pair.Key); }
                        catch (ArgumentException) { continue; } // already exited
                        var target = new Target(child, parent.Id);
                        // The snapshot's parent PID can belong to a previous
                        // process. Never touch a child older than this parent.
                        if (target.Created < parent.Created || child.HasExited) continue;
                        tree.Add(target);
                        child = null; // ownership moves to tree
                    }
                    finally { child?.Dispose(); }
                }
            }
            if (tree.Count > 1)
            {
                var current = SnapshotParents();
                for (int i = 1; i < tree.Count; i++)
                {
                    var target = tree[i];
                    if (!target.Process.HasExited &&
                        (!current.TryGetValue(target.Id, out int parent) || parent != target.Parent))
                        throw new InvalidOperationException("Process relationship changed.");
                }
            }
            foreach (var target in tree) target.Stop();
        }
        finally
        {
            // The caller owns the root Process and observes its exit.
            for (int i = 1; i < tree.Count; i++) tree[i].Process.Dispose();
        }
    }

    private sealed class Target
    {
        internal readonly Process Process;
        internal readonly int Id, Parent;
        internal readonly long Created;
        private readonly IntPtr _handle;

        internal Target(Process process, int parent = 0)
        {
            Process = process;
            Id = process.Id;
            Parent = parent;
            if (Id <= 0 || Id == GetCurrentProcessId())
                throw new InvalidOperationException("Refusing to stop the host.");
            // Process.Handle opens and retains the kernel handle on Windows
            // Mono. Subsequent Kill() operates on the same retained handle.
            _handle = process.Handle;
            Created = CreationTime();
        }

        private long CreationTime()
        {
            if (Process.Handle != _handle || GetProcessId(_handle) != Id)
                throw new InvalidOperationException("Process identity changed.");
            if (!GetProcessTimes(_handle, out var created, out _, out _, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return created;
        }

        internal void Stop()
        {
            if (Process.HasExited) return;
            if (CreationTime() != Created)
                throw new InvalidOperationException("Process start time changed.");
            try { Process.Kill(); }
            catch (InvalidOperationException) when (Process.HasExited) { }
            catch (Win32Exception) when (Process.HasExited) { }
        }
    }

    private static Dictionary<int, int> SnapshotParents()
    {
        const uint processes = 2;
        const int noMoreFiles = 18;
        var snapshot = CreateToolhelp32Snapshot(processes, 0);
        if (snapshot == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var parents = new Dictionary<int, int>();
            var entry = new ProcessEntry { Size = Marshal.SizeOf(typeof(ProcessEntry)) };
            if (!Process32FirstW(snapshot, ref entry)) throw new Win32Exception(Marshal.GetLastWin32Error());
            do { parents[entry.Id] = entry.Parent; }
            while (Process32NextW(snapshot, ref entry));
            int error = Marshal.GetLastWin32Error();
            if (error != noMoreFiles) throw new Win32Exception(error);
            return parents;
        }
        finally { CloseHandle(snapshot); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal int Size, Usage, Id;
        internal IntPtr Heap;
        internal int Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string? Image;
    }

    [DllImport("kernel32.dll")] private static extern int GetCurrentProcessId();
    [DllImport("kernel32.dll")] private static extern int GetProcessId(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr handle, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
