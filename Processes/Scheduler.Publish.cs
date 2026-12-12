// Scheduler publication helper: common post-SeedSlot initialization for user
// processes. Extracted from SpawnUser and SpawnFileInode to eliminate
// duplicated task-context wiring. Pure refactor — preserves exact store order.

using System.Runtime;
using Osb.Kernel.Hardware;
using Osb.Kernel.Memory;

namespace Osb.Kernel.Processes;

internal static unsafe partial class Scheduler
{
    // Complete the publication of a user task after SeedSlot has prepared it.
    // Initializes TLS, wires the address-space fields, records the parent PID,
    // captures the child PID, registers the five MM.3 initial memory regions,
    // commits the task (state=TaskReady), and flushes console input.
    // The slot must already be seeded. Returns false if region registration
    // fails (no stale descriptors are left; the slot is not committed).
    private static bool PublishUserTask(int slot, ulong entryOffset, ulong block,
        ulong cr3, ulong ptphys, int parentSlot, out int pid)
    {
        InitTaskTls(slot, block);
        _tasks.arg[slot] = Layout.UserBase + entryOffset;
        _tasks.cr3[slot] = cr3;
        _tasks.ublock[slot] = block;
        _tasks.ptphys[slot] = ptphys;
        _tasks.ppid[slot] = _tasks.pid[parentSlot];
        // Lossless: SpawnPidFits() guaranteed the PID fits the int spawn ABI.
        pid = (int)_tasks.pid[slot];

        // MM.3: register the five initial process regions as non-owning
        // descriptors before committing the task. A failure leaves the slot
        // uncommitted with no stale region metadata.
        if (!Scheduler.RegisterInitialRegions(slot, block)) return false;

        CommitTask(slot);
        ConsoleInput.Flush();
        return true;
    }
}