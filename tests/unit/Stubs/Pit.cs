// Test-only stub for Osb.Kernel.Cpu.Pit (used by the linked real IPC syscall
// dispatch for FAIL retry timing). The production Pit is hardware-backed and is
// not linked into the host unit-test assembly. Ticks is constant 0 here; the
// ACL dispatch path under test never reads it. Not production code.

namespace Osb.Kernel.Cpu;

internal static class Pit
{
    public static ulong Ticks => 0;
}