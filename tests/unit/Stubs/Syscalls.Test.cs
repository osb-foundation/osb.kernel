// Test-only partial of the production Syscalls class (Card 3.1, Phase 3C).
//
// The host unit-test assembly links the REAL IPC syscall dispatch
// (Cpu/Syscalls.Ipc.cs) so the AH=8Bh ACL path is exercised through the actual
// HandleIpc switch, not a reimplementation. That file's other dependencies live
// in partials that are not linked here (the full Syscalls.cs, Syscalls.User.cs,
// the hardware Pit, the real Scheduler); this partial supplies the minimal
// boundary those references need:
//   - UserPtr: the dispatch validates user-window pointers; the ACL path passes
//     no pointers, so the stub accepts everything (create/publish tests pass
//     real pinned buffers).
//   - Wr32: copied verbatim from Cpu/Syscalls.cs (used by the RECEIVE path).
//   - TestIpc: a host entry that builds a register frame and calls the real
//     private HandleIpc, returning RAX. This is the syscall integration seam.
// Only the boundary is stubbed; the ACL decode + delegation is production code.

namespace Osb.Kernel.Cpu;

internal static unsafe partial class Syscalls
{
    // Test stub: no user-window range checks under the host test.
    private static bool UserPtr(ulong ptr, int len) => true;

    // Verbatim from Cpu/Syscalls.cs (little-endian 32-bit store).
    private static void Wr32(byte* p, int o, uint v)
    {
        p[o] = (byte)(v & 0xFF);
        p[o + 1] = (byte)((v >> 8) & 0xFF);
        p[o + 2] = (byte)((v >> 16) & 0xFF);
        p[o + 3] = (byte)((v >> 24) & 0xFF);
    }

    // Build a register frame and invoke the REAL IPC dispatch. Frame layout
    // matches the gate: [9]=RDI, [10]=RSI, [11]=RDX, [12]=RCX, [14]=RAX.
    // `rax` carries AL in its low byte (the IPC sub-op). Returns the resulting
    // RAX (status or handle).
    public static ulong TestIpc(int func, ulong rdi, ulong rsi, ulong rdx, ulong rcx, ulong rax)
    {
        ulong[] f = new ulong[16];
        f[9] = rdi;
        f[10] = rsi;
        f[11] = rdx;
        f[12] = rcx;
        f[14] = rax;
        fixed (ulong* p = f) HandleIpc(func, p);
        return f[14];
    }
}