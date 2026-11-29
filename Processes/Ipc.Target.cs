// Production target-liveness predicate for IPC ACL grants (Card 3.1, Phase 3B).
//
// Grant must reject Zombie/Free/unknown PIDs and accept only active Ready
// processes. This file isolates that single dependency on the Scheduler so the
// host unit-test build (which does not link the Scheduler) can substitute a
// stub with the same signature — exactly the Kernel.OsAlloc stub boundary.
// It allocates nothing and is called from syscall context (IF=0).

namespace Osb.Kernel.Processes;

internal static class IpcTargetState
{
    // True iff `pid` identifies an active (Ready) process. Zombies, free slots,
    // and unknown PIDs are not active.
    public static bool IsActive(ulong pid)
    {
        return Scheduler.IsReadyPid(pid);
    }
}