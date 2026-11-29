// Test-only stub for the Scheduler boundary used by the linked real IPC syscall
// dispatch (Cpu/Syscalls.Ipc.cs). The production Scheduler has hardware/timer
// dependencies and is NOT linked into the host unit-test assembly, so this stub
// supplies just the surface the dispatch touches: the trusted caller PID.
//
// The dispatch derives the caller PID from Scheduler.Get(Scheduler.Current).Pid
// and NEVER from the user frame; these tests set CurrentPid to model different
// callers and prove the frame cannot forge identity. Only this boundary is
// stubbed — the ACL policy, Grant/Revoke, and topic state are the real linked
// implementation. Mirrors Stubs/IpcTargetState.cs.

namespace Osb.Kernel.Processes;

internal struct TaskInfo
{
    public ulong Pid;
}

internal static class Scheduler
{
    // Trusted caller identity for the current dispatch (set by each test).
    public static ulong CurrentPid = 1;

    // Slot index is irrelevant to the stub; Get returns the current caller.
    public static int Current = 0;

    public static TaskInfo Get(int slot)
    {
        TaskInfo t;
        t.Pid = CurrentPid;
        return t;
    }
}