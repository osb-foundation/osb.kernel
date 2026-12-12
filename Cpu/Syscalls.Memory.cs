using Osb.Kernel.Hardware;
using Osb.Kernel.Memory;
using Osb.Kernel.Processes;

namespace Osb.Kernel.Cpu
{
    internal static unsafe partial class Syscalls
    {
        // 10h MEMINFO(out in RDI): [u64 totalKB, usedKB, freeKB]
        private static void HandleMemInfo(ulong* frame)
        {
            ulong rdi = frame[9];
            if (!UserPtr(rdi, 24))
            {
                frame[14] = unchecked((ulong)-1);
                return;
            }
            ulong* o = (ulong*)rdi;
            ulong total = PhysicalMemory.Total * Layout.FrameSize / 1024UL;
            ulong used = PhysicalMemory.Used * Layout.FrameSize / 1024UL;
            o[0] = total;
            o[1] = used;
            o[2] = total > used ? total - used : 0;
            frame[14] = 1;
        }

        // 11h MEMGROW: grant memory in 2 MiB steps
        // RDI = requested additional frames (must be exactly 512 for one 2 MiB segment),
        //       or 0 to query current limit
        // RAX = mapped virtual base address on success (base VA of the new segment);
        //       current total frames on query (RDI=0). Negative on error.
        // Error codes: -1 EFAULT, -5 EINVAL (requested frames != 512, or would exceed per-process limit),
        //              -6 ENOMEM (physical frames, VA space, mapping/PT/region capacity exhausted), -3 EACCES
        private static void HandleMemGrow(ulong* frame)
        {
            ulong rdi = frame[9];

            const int FramesPer2MiB = 512; // 2 MiB / 4 KiB
            const int MaxFramesPerProcess = 4096; // 16 MiB default limit
            const int RegionKindMemGrow = 6;
            const byte RegionProt = (byte)(Vmm.ProtReadWrite | Vmm.ProtUser);

            int slot = Scheduler.Current;
            int currentFrames = Scheduler.GetUserFrames(slot);
            ulong requestedFrames = rdi;

            // Query current limit
            if (requestedFrames == 0)
            {
                frame[14] = (ulong)currentFrames;
                return;
            }

            // Only exactly 512 frames (one 2 MiB segment) is accepted.
            if (requestedFrames != FramesPer2MiB)
            {
                frame[14] = unchecked((ulong)-5); // EINVAL
                return;
            }

            int newTotalFrames = currentFrames + FramesPer2MiB;

            if (newTotalFrames > MaxFramesPerProcess)
            {
                frame[14] = unchecked((ulong)-5); // EINVAL (would exceed per-process limit)
                return;
            }

            // ---- Preflight: validate all metadata capacity before allocating frames ----

            // User block capacity.
            if (Scheduler._tasks.userBlockCount[slot] >= Scheduler.MaxUserBlocks)
            {
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Region descriptor capacity.
            if (Scheduler._tasks.regionCount[slot] >= Scheduler.MaxRegions)
            {
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Dedicated arena mapping capacity: arena segments consume 512 mapping
            // records each from the 4096-record dedicated pool; unrelated mappings
            // cannot touch this pool (enforced in Vmm.Map).
            int freeArenaMaps = Scheduler.ArenaReservedMappings - Scheduler._tasks.vmmArenaMapCount[slot];
            if (freeArenaMaps < FramesPer2MiB)
            {
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Dedicated arena PT frame capacity: each segment needs 1 PT frame.
            int freeArenaPt = Scheduler.ArenaReservedPtFrames - Scheduler._tasks.vmmArenaPtFrameCount[slot];
            if (freeArenaPt < 1)
            {
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Dedicated arena PD frame capacity: up to 2 PD frames reserved for the arena.
            int freeArenaPd = Scheduler.ArenaReservedPdFrames - Scheduler._tasks.vmmArenaPdFrameCount[slot];
            if (freeArenaPd < 1)
            {
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Reservation capacity for the arena (needed on first call only).
            bool arenaExists = Scheduler._tasks.vmmArenaReserved[slot] != 0;
            if (!arenaExists)
            {
                // Ensure enough unreserved capacity exists for the full dedicated
                // arena pool. Unrelated mappings created before the arena must not
                // consume the pool; if there is not enough room, MEMGROW fails.
                if (Scheduler._tasks.vmmMapCount[slot] + Scheduler.ArenaReservedMappings > Scheduler.MaxMappings)
                {
                    frame[14] = unchecked((ulong)-6); // ENOMEM
                    return;
                }
                if (Scheduler._tasks.vmmReserveCount[slot] >= Scheduler.MaxReservations)
                {
                    frame[14] = unchecked((ulong)-6); // ENOMEM
                    return;
                }
            }

            // ---- Allocate physical frames ----

            ulong phys;
            if (!PhysicalMemory.TryAllocFrames(FramesPer2MiB, out phys))
            {
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Record ownership. If that fails, roll back exactly the block just acquired.
            if (!Scheduler.AddUserFrames(slot, FramesPer2MiB, phys))
            {
                PhysicalMemory.Free(phys, FramesPer2MiB);
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            ulong baseArenaVa = 0UL;
            if (!arenaExists)
            {
                // Reserve a 16 MiB arena aligned to 2 MiB within one PDPT region.
                baseArenaVa = Vmm.ReserveVaAligned(Scheduler._tasks.cr3[slot], Layout.ArenaSize, Layout.ArenaAlign);
                if (baseArenaVa == 0UL)
                {
                    // Rollback: remove ownership, free frames.
                    Scheduler.RemoveLastUserFrames(slot);
                    PhysicalMemory.Free(phys, FramesPer2MiB);
                    frame[14] = unchecked((ulong)-6); // ENOMEM
                    return;
                }
            }
            else
            {
                // Find the existing arena base VA for subsequent segments.
                baseArenaVa = GetArenaBaseVa(slot);
                if (baseArenaVa == 0UL)
                {
                    // Arena reservation missing - cannot proceed.
                    Scheduler.RemoveLastUserFrames(slot);
                    PhysicalMemory.Free(phys, FramesPer2MiB);
                    frame[14] = unchecked((ulong)-6); // ENOMEM
                    return;
                }
            }

            // Compute segment VA: arenaBase + segmentIndex * 2 MiB
            int segmentIndex = Scheduler.GetUserFrames(slot) / FramesPer2MiB - 1;
            ulong segVa = baseArenaVa + (ulong)segmentIndex * Layout.ArenaAlign;

            // Capture VMM metadata state before Map so a RegisterRegion failure can
            // restore exact accounting. Map only mutates arena counters on success
            // (commit phase), so a Map failure leaves them untouched.
            int ptFramesBefore = Scheduler._tasks.vmmPtFrameCount[slot];
            int pdFramesBefore = Scheduler._tasks.vmmPdFrameCount[slot];
            int mappingsBefore = Scheduler._tasks.vmmMapCount[slot];
            int arenaMapCountBefore = Scheduler._tasks.vmmArenaMapCount[slot];
            int arenaPtFrameCountBefore = Scheduler._tasks.vmmArenaPtFrameCount[slot];
            int arenaPdFrameCountBefore = Scheduler._tasks.vmmArenaPdFrameCount[slot];

            // Map the 2 MiB segment into VA (arena mapping, consumes dedicated pool).
            int mapResult = Vmm.Map(Scheduler._tasks.cr3[slot], segVa, phys, FramesPer2MiB, RegionProt, isArena: true);
            if (mapResult < 0)
            {
                // Map failed: its internal rollback already freed PT/PD frames and
                // did not increment arena counters (they are set only on commit).
                // Remove arena reservation if first call, then remove ownership and
                // free the physical frames.
                if (!arenaExists) Vmm.ReleaseVa(Scheduler._tasks.cr3[slot], baseArenaVa, Layout.ArenaSize);
                Scheduler.RemoveLastUserFrames(slot);
                PhysicalMemory.Free(phys, FramesPer2MiB);
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            // Register non-owning region descriptor for the mapped segment.
            if (!Scheduler.RegisterRegion(slot, segVa, segVa + Layout.ArenaAlign, phys, FramesPer2MiB, RegionProt, RegionKindMemGrow))
            {
                // Map succeeded but region registration failed. Undo Map completely:
                // clear PTEs and mapping records, free PT/PD frames allocated by
                // Map, and restore all arena accounting counters to their
                // pre-Map state. No counter is decremented blindly: PT/PD frames
                // are freed only for the entries Map registered in this call.
                int unmapResult = Vmm.Unmap(Scheduler._tasks.cr3[slot], segVa, FramesPer2MiB);
                if (unmapResult < 0)
                {
                    // Unmap should never fail here (we just mapped these pages).
                    // Treat as a kernel invariant violation: halt rather than leak
                    // or leave inconsistent accounting.
                    Osb.Kernel.Hardware.NativeMethods.cli();
                    for (;;) Osb.Kernel.Hardware.NativeMethods.hlt_cpu();
                }

                // Free PT frames allocated by Map in this call (registered entries
                // only; Phase A allocations that were never registered were already
                // freed by Map's internal rollback on failure, which did not occur).
                for (int b = ptFramesBefore; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                {
                    int idx = slot * Scheduler.MaxPtFrames + b;
                    PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[idx], 1);
                }
                Scheduler._tasks.vmmPtFrameCount[slot] = ptFramesBefore;

                // Free PD frames allocated by Map in this call.
                for (int b = pdFramesBefore; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                {
                    int idx = slot * Scheduler.MaxPdFrames + b;
                    PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[idx], 1);
                }
                Scheduler._tasks.vmmPdFrameCount[slot] = pdFramesBefore;

                // Restore mapping count (Unmap already decremented it; restore for
                // explicitness and symmetry with the pre-Map state).
                Scheduler._tasks.vmmMapCount[slot] = mappingsBefore;

                // Restore dedicated arena accounting counters.
                Scheduler._tasks.vmmArenaMapCount[slot] = arenaMapCountBefore;
                Scheduler._tasks.vmmArenaPtFrameCount[slot] = arenaPtFrameCountBefore;
                Scheduler._tasks.vmmArenaPdFrameCount[slot] = arenaPdFrameCountBefore;

                // Release arena reservation only on first call; previous segments
                // (subsequent call) are never touched by this rollback.
                if (!arenaExists)
                {
                    Vmm.ReleaseVa(Scheduler._tasks.cr3[slot], baseArenaVa, Layout.ArenaSize);
                    Scheduler._tasks.vmmArenaReserved[slot] = 0;
                }

                Scheduler.RemoveLastUserFrames(slot);
                PhysicalMemory.Free(phys, FramesPer2MiB);
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            frame[14] = segVa; // Return mapped virtual base address
        }

        // Find the MM.3 arena reservation base VA for a slot, if present.
        private static ulong GetArenaBaseVa(int slot)
        {
            int count = Scheduler._tasks.vmmReserveCount[slot];
            for (int i = 0; i < count; i++)
            {
                ulong rb = Vmm.ReserveBase(slot, i);
                ulong rs = Vmm.ReserveSize(slot, i);
                if (rs == Layout.ArenaSize) return rb;
            }
            return 0UL;
        }
#if TEST_HOST
        // TEST_HOST seam: invoke the production HandleMemGrow transaction through
        // a synthetic register frame, exactly as the INT 21h dispatch would. Returns
        // the RAX value: base VA on success (>0), negative error code on failure.
        // The seam is TEST_HOST-only and excluded from production/freestanding
        // builds; it does not duplicate the production transaction.
        internal static int TestMemGrow(ulong requestedFrames)
        {
            ulong* frame = stackalloc ulong[16];
            frame[9] = requestedFrames;
            HandleMemGrow(frame);
            long rax = (long)frame[14];
            return rax < 0 ? (int)rax : 1; // 1 on success, negative error code on failure
        }
#endif
    }
}
