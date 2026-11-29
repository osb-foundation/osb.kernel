// Test-only substitute for the production IpcTargetState (Card 3.1, Phase 3B).
//
// The host unit-test assembly links the real Ipc ACL implementation but NOT the
// Scheduler (which has hardware dependencies). This stub models the set of
// active (Ready) PIDs so Grant's target-liveness rule can be exercised without a
// running scheduler. Only the process-liveness predicate is stubbed — the ACL
// representation, authorization, Grant/Revoke, capacity, and cleanup are the
// real linked implementation. Mirrors the Stubs/Kernel.cs allocator boundary.

namespace Osb.Kernel.Processes;

internal static class IpcTargetState
{
    private const int Max = 32;
    private static readonly ulong[] _active = new ulong[Max];
    private static int _count;

    public static void TestOnly_Reset() { _count = 0; }

    public static void TestOnly_SetActive(ulong pid, bool active)
    {
        if (active)
        {
            for (int i = 0; i < _count; i++) if (_active[i] == pid) return;
            if (_count < Max) _active[_count++] = pid;
        }
        else
        {
            for (int i = 0; i < _count; i++)
                if (_active[i] == pid) { _active[i] = _active[--_count]; return; }
        }
    }

    public static bool IsActive(ulong pid)
    {
        for (int i = 0; i < _count; i++) if (_active[i] == pid) return true;
        return false;
    }
}