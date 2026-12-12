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
                // Guarantee the complete dedicated arena pool before making any
                // persistent change. Unrelated mappings created before the arena
                // may have consumed tracked PT/PD frames (Vmm.Unmap retains
                // empty tables), so vmmMapCount == 0 does not imply table-frame
                // capacity is free. Empty retained tables can be reclassified;
                // only frames actively referenced by mappings count against the
                // dedicated pool. Reject before any allocation if the full
                // pool cannot be guaranteed.
                if (!Vmm.CanGuaranteeArenaPool(slot))
                {
                    frame[14] = unchecked((ulong)-6); // ENOMEM
                    return;
                }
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
                // Existing arena: base VA from the dedicated per-slot field.
                baseArenaVa = Scheduler._tasks.vmmArenaBaseVa[slot];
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
                // UnmapAndReleaseTables clears PTEs and mapping records, then
                // unlinks and frees PT/PD frames child-before-parent (PD[pdIndex]
                // cleared before PT freed, PDPT[pdptIndex] cleared before PD freed),
                // so no stale present parent entry references a freed frame. Only
                // frames allocated by this transaction (index >= ptFramesBefore /
                // pdFramesBefore) are released; pre-existing empty tables are
                // preserved. It restores all VMM tracking arrays and counts to
                // pre-Map state.
                int unmapResult = Vmm.UnmapAndReleaseTables(Scheduler._tasks.cr3[slot], segVa, FramesPer2MiB,
                    ptFramesBefore, pdFramesBefore);
                if (unmapResult < 0)
                {
                    // UnmapAndReleaseTables should never fail here (we just mapped
                    // these pages). Treat as a kernel invariant violation: halt
                    // rather than leak or leave inconsistent accounting.
                    Osb.Kernel.Hardware.NativeMethods.cli();
                    for (;;) Osb.Kernel.Hardware.NativeMethods.hlt_cpu();
                }

                // Restore mapping count (UnmapAndReleaseTables already decremented
                // it; restore for explicitness and symmetry with the pre-Map state).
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
                    Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
                }

                Scheduler.RemoveLastUserFrames(slot);
                PhysicalMemory.Free(phys, FramesPer2MiB);
                frame[14] = unchecked((ulong)-6); // ENOMEM
                return;
            }

            frame[14] = segVa; // Return mapped virtual base address
        }

#if TEST_HOST
        // TEST_HOST seam: invoke the production HandleMemGrow transaction through
        // a synthetic register frame, exactly as the INT 21h dispatch would.
        // Returns the exact signed 64-bit RAX value: base VA on success (>0),
        // negative error code on failure. The seam is TEST_HOST-only and excluded
        // from production/freestanding builds; it does not duplicate the
        // production transaction.
        internal static long TestMemGrow(ulong requestedFrames)
        {
            ulong* frame = stackalloc ulong[16];
            frame[9] = requestedFrames;
            HandleMemGrow(frame);
            return (long)frame[14]; // exact signed 64-bit RAX
        }
#endif
    }
}
