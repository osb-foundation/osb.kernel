// MM.2 — Virtual Memory Manager Foundation (kernel-internal).
//
// Provides page-table map/unmap/protect over the dynamic user virtual range
// [DynamicUserBase, DynamicUserLimit) = [64 GiB, 128 GiB), backed by
// per-address-space PDPT[64..127]. All APIs are kernel-internal; no syscall,
// no ABI change.
//
// Ownership: PMM owns physical frames. VMM maps caller-supplied physical
// frames and never implicitly frees them. Caller must Unmap then
// PhysicalMemory.Free data frames. VMM allocates page-table (PD/PT) frames
// from PMM on demand and frees them on address-space destruction.
//
// Single-core: TLB invalidation via invlpg on the active address space only;
// inactive address spaces had their entries flushed by MOV CR3 on the last
// context switch away. No PCID, no ASID, no SMP.

using Osb.Kernel.Hardware;
using Osb.Kernel.Memory;
using Osb.Kernel.Processes;

namespace Osb.Kernel.Memory
{
    internal static unsafe class Vmm
    {
        // Permission bits a caller may supply. The VMM always sets Present (P).
        public const byte ProtReadWrite = 0x02;   // x86 PTE R/W bit
        public const byte ProtUser = 0x04;        // x86 PTE U/S bit

        // PTE flag bits (x86-64, 64-bit entry).
        private const ulong PtePresent = 0x01UL;
        private const ulong PteReadWrite = 0x02UL;
        private const ulong PteUser = 0x04UL;

        // Page-table index extraction for a virtual address.
        private const int PdptShift = 30;
        private const int PdShift = 21;
        private const int PtShift = 12;

        private const int Pml4IndexMask = 0x1FF;
        private const int PdptIndexMask = 0x1FF;
        private const int PdIndexMask = 0x1FF;
        private const int PtIndexMask = 0x1FF;

        // VMM capacity limits (match Scheduler.TaskTable fixed arrays).
        private const int MaxMappings = Scheduler.MaxMappings;   // 4096
        private const int MaxReservations = Scheduler.MaxReservations; // 32
        private const int MaxPdFrames = Scheduler.MaxPdFrames;   // 2
        private const int MaxPtFrames = Scheduler.MaxPtFrames;   // 8

        // ---- Slot lookup by CR3 ----
        //
        // Resolves a CR3 to a valid, occupied process slot. Rejects the
        // console/kernel slot (slot 0), the kernel address space
        // (AddressSpace.Master), free slots, and any slot that is not Ready or
        // Zombie. Only a live process with a private address space may be
        // resolved; this prevents VMM operations on the kernel address space.
        private static int FindSlotByCr3(ulong cr3)
        {
            if (cr3 == AddressSpace.Master) return -1; // kernel address space
            for (int s = 0; s < Scheduler.Count; s++)
            {
                if (Scheduler._tasks.cr3[s] != cr3) continue;
                if (s == Scheduler.Console) continue;    // console/kernel slot
                if (Scheduler._tasks.state[s] != Layout.TaskReady &&
                    Scheduler._tasks.state[s] != Layout.TaskZombie) continue; // not occupied
                return s;
            }
            return -1;
        }

        private static bool IsCr3Active(ulong cr3)
        {
            return cr3 == Scheduler._tasks.cr3[Scheduler.Current];
        }

        // ---- Reservation accessors ----

        internal static ulong ReserveBase(int slot, int index)
        {
            return Scheduler._tasks.vmmReserveBase[slot * MaxReservations + index];
        }

        internal static ulong ReserveSize(int slot, int index)
        {
            return Scheduler._tasks.vmmReserveSize[slot * MaxReservations + index];
        }

        private static void SetReservation(int slot, int index, ulong baseVa, ulong size)
        {
            int baseIdx = slot * MaxReservations + index;
            Scheduler._tasks.vmmReserveBase[baseIdx] = baseVa;
            Scheduler._tasks.vmmReserveSize[baseIdx] = size;
        }

        // ---- Mapping accessors ----

        private static ulong MapVa(int slot, int index)
        {
            return Scheduler._tasks.vmmMapVa[slot * MaxMappings + index];
        }

        private static ulong MapPhys(int slot, int index)
        {
            return Scheduler._tasks.vmmMapPhys[slot * MaxMappings + index];
        }

        private static byte MapProt(int slot, int index)
        {
            return Scheduler._tasks.vmmMapProt[slot * MaxMappings + index];
        }

        private static void SetMap(int slot, int index, ulong va, ulong phys, byte prot)
        {
            int baseIdx = slot * MaxMappings + index;
            Scheduler._tasks.vmmMapVa[baseIdx] = va;
            Scheduler._tasks.vmmMapPhys[baseIdx] = phys;
            Scheduler._tasks.vmmMapProt[baseIdx] = prot;
        }

        // ---- PD / PT frame accessors ----

        private static ulong PdFramePhys(int slot, int index)
        {
            return Scheduler._tasks.vmmPdFrames[slot * MaxPdFrames + index];
        }

        private static byte PdFramePdptIndex(int slot, int index)
        {
            return Scheduler._tasks.vmmPdPtIndex[slot * MaxPdFrames + index];
        }

        private static void SetPdFrame(int slot, int index, ulong phys, byte pdptIndex)
        {
            int baseIdx = slot * MaxPdFrames + index;
            Scheduler._tasks.vmmPdFrames[baseIdx] = phys;
            Scheduler._tasks.vmmPdPtIndex[baseIdx] = pdptIndex;
        }

        private static ulong PtFramePhys(int slot, int index)
        {
            return Scheduler._tasks.vmmPtFrames[slot * MaxPtFrames + index];
        }

        private static ushort PtFramePdIndex(int slot, int index)
        {
            return Scheduler._tasks.vmmPtPdIndex[slot * MaxPtFrames + index];
        }

        private static ulong PtFrameParentPd(int slot, int index)
        {
            return Scheduler._tasks.vmmPtParentPd[slot * MaxPtFrames + index];
        }

        private static void SetPtFrame(int slot, int index, ulong phys, ushort pdIndex, ulong parentPd)
        {
            int baseIdx = slot * MaxPtFrames + index;
            Scheduler._tasks.vmmPtFrames[baseIdx] = phys;
            Scheduler._tasks.vmmPtPdIndex[baseIdx] = pdIndex;
            Scheduler._tasks.vmmPtParentPd[baseIdx] = parentPd;
        }

        // ---- Reservation management ----

        public static ulong ReserveVa(ulong cr3, ulong size)
        {
            if (size == 0) return 0UL;
            if (size % Layout.FrameSize != 0) return 0UL;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return 0UL;
            if (Scheduler._tasks.vmmReserveCount[slot] >= MaxReservations) return 0UL;

            ulong lo = Layout.DynamicUserBase;
            ulong hi = Layout.DynamicUserLimit;

            if (size > hi - lo) return 0UL;

            // Case E: no reservations → allocate at DynamicUserBase.
            if (Scheduler._tasks.vmmReserveCount[slot] == 0)
                return AllocateReservation(slot, 0, lo, size);

            // Case B: before the first existing reservation.
            ulong firstBase = ReserveBase(slot, 0);
            if (size + Layout.DynamicUserMinGuard <= firstBase - lo)
                return AllocateReservation(slot, 0, lo, size);

            // Case C: between reservations.
            int count = Scheduler._tasks.vmmReserveCount[slot];
            for (int i = 0; i < count - 1; i++)
            {
                ulong curEnd = ReserveBase(slot, i) + ReserveSize(slot, i);
                ulong nextBase = ReserveBase(slot, i + 1);
                ulong candStart = curEnd + Layout.DynamicUserMinGuard;
                if (candStart > nextBase) continue;
                if (size <= nextBase - candStart)
                    return AllocateReservation(slot, i + 1, candStart, size);
            }

            // Case D: after the last reservation (no trailing guard at hi).
            ulong lastEnd = ReserveBase(slot, count - 1) + ReserveSize(slot, count - 1);
            if (lastEnd == hi) return 0UL;
            ulong tailStart = lastEnd + Layout.DynamicUserMinGuard;
            if (tailStart > hi) return 0UL;
            if (size <= hi - tailStart)
                return AllocateReservation(slot, count, tailStart, size);

            return 0UL;
        }

        private static ulong AllocateReservation(int slot, int insertIndex, ulong baseVa, ulong size)
        {
            int count = Scheduler._tasks.vmmReserveCount[slot];
            // Shift entries from insertIndex up to count-1 one position up, so
            // the new reservation lands at insertIndex and the array stays
            // sorted by base address.
            for (int i = count - 1; i >= insertIndex; i--)
            {
                SetReservation(slot, i + 1, ReserveBase(slot, i), ReserveSize(slot, i));
            }
            SetReservation(slot, insertIndex, baseVa, size);
            Scheduler._tasks.vmmReserveCount[slot]++;
            return baseVa;
        }

        public static ulong ReserveVaAligned(ulong cr3, ulong size, ulong align)
        {
#if TEST_HOST
            if (_failReserveVaAligned) { _failReserveVaAligned = false; return 0UL; }
#endif
            if (size == 0) return 0UL;
            if (size % Layout.FrameSize != 0) return 0UL;
            if (align == 0 || align % Layout.FrameSize != 0) return 0UL;
            if (size > Layout.DynamicUserLimit - Layout.DynamicUserBase) return 0UL;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return 0UL;
            if (Scheduler._tasks.vmmReserveCount[slot] >= MaxReservations) return 0UL;

            ulong lo = Layout.DynamicUserBase;
            ulong hi = Layout.DynamicUserLimit;
            ulong guard = Layout.DynamicUserMinGuard;

            // Case E: no reservations → allocate at lo, aligned up.
            if (Scheduler._tasks.vmmReserveCount[slot] == 0)
            {
                ulong baseVa = AlignUp(lo, align);
                ulong end = baseVa + size;
                if (end > hi) return 0UL;
                if ((baseVa >> 30) != ((end - 1) >> 30)) return 0UL; // PDPT boundary
                return AllocateReservation(slot, 0, baseVa, size);
            }

            // Case B: before first reservation.
            ulong firstBase = ReserveBase(slot, 0);
            if (firstBase > lo && firstBase - lo >= size + guard)
            {
                ulong baseVa = AlignUp(lo, align);
                ulong end = baseVa + size;
                if (end + guard <= firstBase)
                {
                    if ((baseVa >> 30) != ((end - 1) >> 30)) return 0UL;
                    return AllocateReservation(slot, 0, baseVa, size);
                }
            }

            // Case C: between reservations.
            int count = Scheduler._tasks.vmmReserveCount[slot];
            for (int i = 0; i < count - 1; i++)
            {
                ulong curEnd = ReserveBase(slot, i) + ReserveSize(slot, i);
                ulong nextBase = ReserveBase(slot, i + 1);
                ulong candStart = AlignUp(curEnd + guard, align);
                if (candStart > nextBase) continue;
                ulong candEnd = candStart + size;
                if (candEnd > nextBase - guard) continue;
                if ((candStart >> 30) != ((candEnd - 1) >> 30)) continue; // PDPT boundary
                return AllocateReservation(slot, i + 1, candStart, size);
            }

            // Case D: after last reservation.
            ulong lastEnd = ReserveBase(slot, count - 1) + ReserveSize(slot, count - 1);
            if (lastEnd == hi) return 0UL;
            ulong candStartD = AlignUp(lastEnd + guard, align);
            ulong candEndD = candStartD + size;
            if (candEndD <= hi)
            {
                if ((candStartD >> 30) != ((candEndD - 1) >> 30)) return 0UL;
                return AllocateReservation(slot, count, candStartD, size);
            }

            return 0UL;
        }

        private static ulong AlignUp(ulong value, ulong align)
        {
            return (value + align - 1) & ~(align - 1);
        }

        public static int ReleaseVa(ulong cr3, ulong va, ulong size)
        {
            if (size == 0) return -1;
            if (size % Layout.FrameSize != 0) return -1;
            if (va < Layout.DynamicUserBase || va >= Layout.DynamicUserLimit) return -1;
            if (size > Layout.DynamicUserLimit - va) return -1;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return -1;

            // Find the reservation matching exactly [va, va + size).
            int resIndex = -1;
            int count = Scheduler._tasks.vmmReserveCount[slot];
            for (int i = 0; i < count; i++)
            {
                ulong rb = ReserveBase(slot, i);
                ulong rs = ReserveSize(slot, i);
                if (rb == va && rs == size) { resIndex = i; break; }
            }
            if (resIndex < 0) return -1;

            // Reject if any mapping overlaps the reservation interval.
            ulong resEnd = va + size;
            int mapCount = Scheduler._tasks.vmmMapCount[slot];
            for (int i = 0; i < mapCount; i++)
            {
                ulong mv = MapVa(slot, i);
                ulong me = mv + Layout.FrameSize;
                if (mv < resEnd && va < me) return -1;
            }

            // Remove reservation preserving the sorted-by-base invariant.
            // Shift later entries down rather than swapping with the last, so
            // the reservation array remains sorted by base address.
            for (int i = resIndex; i < count - 1; i++)
            {
                SetReservation(slot, i, ReserveBase(slot, i + 1), ReserveSize(slot, i + 1));
            }
            Scheduler._tasks.vmmReserveCount[slot]--;
            return 0;
        }

        public static int Map(ulong cr3, ulong va, ulong phys, int frames, byte prot, bool isArena = false)
        {
            if (frames <= 0) return -1;
            if (va % Layout.FrameSize != 0) return -1;
            if (phys % Layout.FrameSize != 0) return -1;
            if ((prot & ~(ProtReadWrite | ProtUser)) != 0) return -1;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return -1;

#if TEST_HOST
            if (_failMap) { _failMap = false; return -1; }
#endif

            // MM.3 dedicated arena capacity enforcement.
            // When the arena pool is reserved for this slot, unrelated dynamic
            // mappings may only consume the unreserved remainder; arena mappings
            // consume from the dedicated pool. Before the arena exists, all
            // capacity is unreserved and behaves as MM.2.
            if (isArena)
            {
                const int FramesPerArenaSegment = (int)(Layout.ArenaAlign / Layout.FrameSize); // 512
                if (Scheduler._tasks.vmmArenaReserved[slot] != 0)
                {
                    // Subsequent segment: enforce the complete sequential
                    // arena mapping contract.
                    ulong arenaBase = Scheduler._tasks.vmmArenaBaseVa[slot];
                    if (arenaBase == 0UL) return -1;
                    // The mapping must start at the next contiguous segment:
                    // arenaBase + arenaMapCount * FrameSize.
                    ulong expectedVa = arenaBase + (ulong)Scheduler._tasks.vmmArenaMapCount[slot] * Layout.FrameSize;
                    if (va != expectedVa) return -1;
                    // Exactly one segment (512 frames) per call.
                    if (frames != FramesPerArenaSegment) return -1;
                    // The range must lie entirely within the 16 MiB arena.
                    if (va < arenaBase || va + (ulong)frames * Layout.FrameSize > arenaBase + Layout.ArenaSize) return -1;
                }
                else
                {
                    // First arena mapping: enforce the complete contract.
                    // Exactly one segment (512 frames).
                    if (frames != FramesPerArenaSegment) return -1;
                    // The mapping must begin exactly at the arena reservation base.
                    int resCount = Scheduler._tasks.vmmReserveCount[slot];
                    bool foundArenaReservation = false;
                    for (int i = 0; i < resCount; i++)
                    {
                        ulong rb = ReserveBase(slot, i);
                        ulong rs = ReserveSize(slot, i);
                        if (rs == Layout.ArenaSize && rb == va)
                        {
                            foundArenaReservation = true;
                            break;
                        }
                    }
                    if (!foundArenaReservation) return -1;
                    // Reservation base must be ArenaAlign-aligned.
                    if (va % Layout.ArenaAlign != 0) return -1;
                    // The complete 2 MiB segment lies inside the reservation.
                    if (va + (ulong)frames * Layout.FrameSize > va + Layout.ArenaSize) return -1;
                }
                // Arena mappings consume the dedicated pool: 4096 mappings,
                // up to 8 PT frames, up to 2 PD frames across the whole arena.
                if (Scheduler._tasks.vmmArenaMapCount[slot] + frames > Scheduler.ArenaReservedMappings) return -1;
            }
            else
            {
                // Unrelated dynamic mappings: capacity left after reserving the
                // dedicated arena pool (if present).
                int dedicatedMaps = Scheduler._tasks.vmmArenaReserved[slot] != 0 ? Scheduler.ArenaReservedMappings : 0;
                int dedicatedPt = Scheduler._tasks.vmmArenaReserved[slot] != 0 ? Scheduler.ArenaReservedPtFrames : 0;
                int dedicatedPd = Scheduler._tasks.vmmArenaReserved[slot] != 0 ? Scheduler.ArenaReservedPdFrames : 0;

                int unrelatedMaps = Scheduler._tasks.vmmMapCount[slot] - Scheduler._tasks.vmmArenaMapCount[slot];
                if (unrelatedMaps + frames > MaxMappings - dedicatedMaps) return -1;

                int unrelatedPt = Scheduler._tasks.vmmPtFrameCount[slot] - Scheduler._tasks.vmmArenaPtFrameCount[slot];
                // Conservative: an unrelated Map may need at least 1 PT frame.
                if (unrelatedPt + 1 > MaxPtFrames - dedicatedPt) return -1;

                int unrelatedPd = Scheduler._tasks.vmmPdFrameCount[slot] - Scheduler._tasks.vmmArenaPdFrameCount[slot];
                if (unrelatedPd + 1 > MaxPdFrames - dedicatedPd) return -1;
            }

            // Overflow-safe virtual range arithmetic.
            ulong vaEnd = va + (ulong)frames * Layout.FrameSize;
            if (vaEnd < va) return -1;
            if (va < Layout.DynamicUserBase || vaEnd > Layout.DynamicUserLimit) return -1;

            // Physical range overflow check.
            ulong physEnd = phys + (ulong)frames * Layout.FrameSize;
            if (physEnd < phys) return -1;

            // All frames must lie within an owned reservation.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                if (!IsVaInReservation(slot, pageVa)) return -1;
            }

            // No physical alias overlap with any existing mapping.
            for (int i = 0; i < frames; i++)
            {
                ulong pagePhys = phys + (ulong)i * Layout.FrameSize;
                if (PhysAliasExists(slot, pagePhys)) return -1;
            }

            // Reject duplicate virtual mappings: every page in the requested
            // range must be unmapped before any allocation or page-table
            // change. Validated up front so rollback never needs to undo a
            // partial overlay of an existing mapping.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                if (SlotMapIndexByVa(slot, pageVa) >= 0) return -1;
            }

            // Capacity: enough mapping records.
            if (Scheduler._tasks.vmmMapCount[slot] + frames > MaxMappings) return -1;

            // ---- Allocate-then-commit (MM.2 contract §4) ----
            // Phase A: allocate every PD/PT frame this call may need, without
            // linking them into page tables. Record newly allocated frames so
            // rollback can free them and unlink any entries already written.
            bool cr3Active = IsCr3Active(cr3);
            int pdFramesBefore = Scheduler._tasks.vmmPdFrameCount[slot];
            int ptFramesBefore = Scheduler._tasks.vmmPtFrameCount[slot];
            int mappingsBefore = Scheduler._tasks.vmmMapCount[slot];

            // At most MaxPdFrames new PD frames and MaxPtFrames new PT frames
            // can be tracked per address space; a single Map call is bounded
            // by the same capacities. stackalloc avoids GC/BCL allocation in
            // the kernel transaction path.
            ulong* newPdFrame = stackalloc ulong[MaxPdFrames];
            int* newPdPdptIndex = stackalloc int[MaxPdFrames];
            int newPdCount = 0;
            ulong* newPtFrame = stackalloc ulong[MaxPtFrames];
            int* newPtPdIndex = stackalloc int[MaxPtFrames];
            ulong* newPtParentPd = stackalloc ulong[MaxPtFrames];
            int newPtCount = 0;

            // Pre-allocate PD frames for every distinct PDPT slot touched.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                int pdptIndex = (int)((pageVa >> PdptShift) & PdptIndexMask);
                if (pdptIndex < 64) continue; // outside dynamic range (already rejected)
                if (FindPdFrame(slot, pdptIndex) >= 0) continue; // already present
                // Already allocated earlier in this call?
                bool have = false;
                for (int k = 0; k < newPdCount; k++)
                    if (newPdPdptIndex[k] == pdptIndex) { have = true; break; }
                if (have) continue;
                if (Scheduler._tasks.vmmPdFrameCount[slot] + newPdCount >= MaxPdFrames) goto Rollback;
                if (!PhysicalMemory.TryAllocFrames(1, out ulong pdFrame)) goto Rollback;
#if !TEST_HOST
                byte* pd = (byte*)pdFrame;
                for (int z = 0; z < Layout.FrameSize; z++) pd[z] = 0;
#endif
                newPdFrame[newPdCount] = pdFrame;
                newPdPdptIndex[newPdCount] = pdptIndex;
                newPdCount++;
            }

            // Pre-allocate PT frames for every distinct (PD entry, parent PD)
            // pair touched. PT identity includes the parent PD because the same
            // PD index exists in multiple PD frames across PDPT regions. The
            // owner PD for each page is resolved from the tracked PD frames or
            // the PD frames allocated earlier in this call.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                int pdptIndex = (int)((pageVa >> PdptShift) & PdptIndexMask);
                int pdIndex = (int)((pageVa >> PdShift) & PdIndexMask);
                // Resolve the owner PD frame for this page's PD entry.
                ulong ownerPd = 0;
                int pdTracked = FindPdFrame(slot, pdptIndex);
                if (pdTracked >= 0)
                    ownerPd = PdFramePhys(slot, pdTracked);
                else
                {
                    for (int k = 0; k < newPdCount; k++)
                        if (newPdPdptIndex[k] == pdptIndex) { ownerPd = newPdFrame[k]; break; }
                }
                if (ownerPd == 0) continue; // PD not present (should not happen after PD preallocation)
                if (FindPtFrame(slot, pdIndex, ownerPd) >= 0) continue; // already present
                // Already allocated earlier in this call?
                bool have = false;
                for (int k = 0; k < newPtCount; k++)
                    if (newPtPdIndex[k] == pdIndex && newPtParentPd[k] == ownerPd) { have = true; break; }
                if (have) continue;
                if (Scheduler._tasks.vmmPtFrameCount[slot] + newPtCount >= MaxPtFrames) goto Rollback;
                if (!PhysicalMemory.TryAllocFrames(1, out ulong ptFrame)) goto Rollback;
#if !TEST_HOST
                byte* pt = (byte*)ptFrame;
                for (int z = 0; z < Layout.FrameSize; z++) pt[z] = 0;
#endif
                newPtFrame[newPtCount] = ptFrame;
                newPtPdIndex[newPtCount] = pdIndex;
                newPtParentPd[newPtCount] = ownerPd;
                newPtCount++;
            }

            // Phase B: commit — link PDPT->PD, link PD->PT, install PTEs,
            // record mappings. All allocations succeeded above; this phase
            // only writes page-table entries and metadata.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                ulong pagePhys = phys + (ulong)i * Layout.FrameSize;

                int pdptIndex = (int)((pageVa >> PdptShift) & PdptIndexMask);
                int pdIndex = (int)((pageVa >> PdShift) & PdIndexMask);

                // Resolve (or register) the PD frame for this page.
                ulong pdFrame;
                int pdSlotIdx = FindPdFrame(slot, pdptIndex);
                if (pdSlotIdx >= 0)
                    pdFrame = PdFramePhys(slot, pdSlotIdx);
                else
                {
                    // Must be in newPdFrame (allocated in Phase A).
                    pdFrame = 0;
                    for (int k = 0; k < newPdCount; k++)
                        if (newPdPdptIndex[k] == pdptIndex) { pdFrame = newPdFrame[k]; break; }
                    if (pdFrame == 0) goto Rollback;
                    // Link PDPT[pdptIndex] -> pdFrame.
#if !TEST_HOST
                    ulong pdptFrame = GetPdptFrame(slot);
                    byte* pdpt = (byte*)pdptFrame;
                    ulong* D = (ulong*)pdpt;
                    D[pdptIndex] = pdFrame | 0x7UL;
#endif
                    // Track as a tracked PD frame for this address space.
                    int tIdx = slot * MaxPdFrames + Scheduler._tasks.vmmPdFrameCount[slot];
                    Scheduler._tasks.vmmPdFrames[tIdx] = pdFrame;
                    Scheduler._tasks.vmmPdPtIndex[tIdx] = (byte)pdptIndex;
                    Scheduler._tasks.vmmPdFrameCount[slot]++;
#if TEST_HOST
                    Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] = 1;
#endif
                }

                // Within-slot tracking index of the PD frame that owns this page's PD entry.
                int pdTrackedIdx = pdSlotIdx >= 0 ? pdSlotIdx : Scheduler._tasks.vmmPdFrameCount[slot] - 1;

                // Resolve (or register) the PT frame for this page. PT identity
                // includes the parent PD frame.
                ulong ptFrame;
                int ptSlotIdx = FindPtFrame(slot, pdIndex, pdFrame);
                if (ptSlotIdx >= 0)
                    ptFrame = PtFramePhys(slot, ptSlotIdx);
                else
                {
                    ptFrame = 0;
                    for (int k = 0; k < newPtCount; k++)
                        if (newPtPdIndex[k] == pdIndex && newPtParentPd[k] == pdFrame) { ptFrame = newPtFrame[k]; break; }
                    if (ptFrame == 0) goto Rollback;
                    // Link PD[pdIndex] -> ptFrame, using the PD frame that owns this PD entry.
                    ulong ownerPd = pdFrame;
#if !TEST_HOST
                    byte* pd = (byte*)ownerPd;
                    ulong* P = (ulong*)pd;
                    P[pdIndex] = ptFrame | 0x7UL;
#endif
#if TEST_HOST
                    Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + pdTrackedIdx) * 512 + pdIndex] = 1;
#endif
                    int tIdx = slot * MaxPtFrames + Scheduler._tasks.vmmPtFrameCount[slot];
                    Scheduler._tasks.vmmPtFrames[tIdx] = ptFrame;
                    Scheduler._tasks.vmmPtPdIndex[tIdx] = (ushort)pdIndex;
                    Scheduler._tasks.vmmPtParentPd[tIdx] = ownerPd;
                    Scheduler._tasks.vmmPtFrameCount[slot]++;
                }

                // Install PTE.
                if (!InstallPte(ptFrame, pageVa, pagePhys, prot)) goto Rollback;

                // Record mapping.
                int mi = Scheduler._tasks.vmmMapCount[slot];
                SetMap(slot, mi, pageVa, pagePhys, prot);
                Scheduler._tasks.vmmMapCount[slot]++;
            }

            // MM.3: record arena consumption of the dedicated pool.
            if (isArena)
            {
                Scheduler._tasks.vmmArenaMapCount[slot] += frames;
                Scheduler._tasks.vmmArenaPtFrameCount[slot] += Scheduler._tasks.vmmPtFrameCount[slot] - ptFramesBefore;
                Scheduler._tasks.vmmArenaPdFrameCount[slot] += Scheduler._tasks.vmmPdFrameCount[slot] - pdFramesBefore;
                // Record the arena base VA on first commit (first segment VA ==
                // arena base VA). Preserved across subsequent-segment rollbacks;
                // reset only on first-call rollback.
                if (Scheduler._tasks.vmmArenaReserved[slot] == 0)
                {
                    Scheduler._tasks.vmmArenaBaseVa[slot] = va;
                }
                Scheduler._tasks.vmmArenaReserved[slot] = 1;
            }

            return 0;

        Rollback:
            // Remove mappings installed during this call (reverse order).
            int mappingsInstalled = Scheduler._tasks.vmmMapCount[slot] - mappingsBefore;
            for (int i = mappingsInstalled - 1; i >= 0; i--)
            {
                int mapIdx = mappingsBefore + i;
                ulong rv = MapVa(slot, mapIdx);
                ClearPte(slot, rv);
                if (cr3Active) NativeMethods.osb_invlpg(rv);
                // Compact: swap with last.
                int last = Scheduler._tasks.vmmMapCount[slot] - 1;
                if (mapIdx != last)
                {
                    SetMap(slot, mapIdx, MapVa(slot, last), MapPhys(slot, last), MapProt(slot, last));
                }
                Scheduler._tasks.vmmMapCount[slot]--;
            }
            // Unlink PT frames allocated in this call (reverse order), clearing
            // the PD[pdIndex] entry that pointed to them. Only PT frames that
            // were registered in Phase B need unlinking; frames allocated but
            // never registered were never linked into page tables.
            int ptRegistered = Scheduler._tasks.vmmPtFrameCount[slot] - ptFramesBefore;
            for (int b = ptRegistered - 1; b >= 0; b--)
            {
                int pdIndex = newPtPdIndex[b];
                ulong ownerPd = PtFrameParentPd(slot, ptFramesBefore + b);
#if !TEST_HOST
                if (ownerPd != 0)
                {
                    byte* pd = (byte*)ownerPd;
                    ulong* P = (ulong*)pd;
                    P[pdIndex] = 0UL; // unlink PD->PT
                }
#endif
            }
            // Free every PT frame allocated in Phase A, exactly once, whether
            // or not it was registered in Phase B.
            for (int b = 0; b < newPtCount; b++)
                PhysicalMemory.Free(newPtFrame[b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = ptFramesBefore;
            // Unlink PD frames allocated in this call (reverse order), clearing
            // the PDPT[pdptIndex] entry that pointed to them, then free.
            int pdRegistered = Scheduler._tasks.vmmPdFrameCount[slot] - pdFramesBefore;
            for (int b = pdRegistered - 1; b >= 0; b--)
            {
                int pdptIndex = newPdPdptIndex[b];
#if !TEST_HOST
                ulong pdptFrame = GetPdptFrame(slot);
                byte* pdpt = (byte*)pdptFrame;
                ulong* D = (ulong*)pdpt;
                D[pdptIndex] = 0UL; // unlink PDPT->PD
#endif
            }
            // Free every PD frame allocated in Phase A, exactly once.
            for (int b = 0; b < newPdCount; b++)
                PhysicalMemory.Free(newPdFrame[b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = pdFramesBefore;
            return -1;
        }

        private static bool IsVaInReservation(int slot, ulong va)
        {
            int count = Scheduler._tasks.vmmReserveCount[slot];
            for (int i = 0; i < count; i++)
            {
                ulong rb = ReserveBase(slot, i);
                ulong rs = ReserveSize(slot, i);
                if (va >= rb && va < rb + rs) return true;
            }
            return false;
        }

        private static bool PhysAliasExists(int slot, ulong phys)
        {
            int count = Scheduler._tasks.vmmMapCount[slot];
            for (int i = 0; i < count; i++)
            {
                if (MapPhys(slot, i) == phys) return true;
            }
            return false;
        }

        private static int SlotMapIndexByVa(int slot, ulong va)
        {
            int count = Scheduler._tasks.vmmMapCount[slot];
            for (int i = 0; i < count; i++)
                if (MapVa(slot, i) == va) return i;
            return -1;
        }

        private static void ClearPte(int slot, ulong va)
        {
            int pdptIndex = (int)((va >> PdptShift) & PdptIndexMask);
            if (pdptIndex < 64) return;
            int pdFrameIdx = FindPdFrame(slot, pdptIndex);
            if (pdFrameIdx < 0) return;
            ulong pdFrame = PdFramePhys(slot, pdFrameIdx);
            int pdIndex = (int)((va >> PdShift) & PdIndexMask);
            int ptFrameIdx = FindPtFrame(slot, pdIndex, pdFrame);
            if (ptFrameIdx < 0) return;
            ulong ptFrame = PtFramePhys(slot, ptFrameIdx);
            int ptIndex = (int)((va >> PtShift) & PtIndexMask);
#if !TEST_HOST
            byte* pt = (byte*)ptFrame;
            ulong* P = (ulong*)pt;
            P[ptIndex] = 0UL;
#endif
        }

        // Find a tracked PD frame serving the given PDPT slot (64..127).
        private static int FindPdFrame(int slot, int pdptIndex)
        {
            int count = Scheduler._tasks.vmmPdFrameCount[slot];
            for (int b = 0; b < count; b++)
                if (PdFramePdptIndex(slot, b) == pdptIndex) return b;
            return -1;
        }

        // Find a tracked PT frame serving the given (PD entry, parent PD) pair.
        // PT identity includes the parent PD because the same PD index exists
        // in multiple PD frames across PDPT regions.
        private static int FindPtFrame(int slot, int pdIndex, ulong parentPd)
        {
            int count = Scheduler._tasks.vmmPtFrameCount[slot];
            for (int b = 0; b < count; b++)
                if (PtFramePdIndex(slot, b) == pdIndex &&
                    PtFrameParentPd(slot, b) == parentPd) return b;
            return -1;
        }

        // Ensure a PD frame exists for the 1 GiB region containing va.
        private static ulong EnsurePdFrame(int slot, ulong va)
        {
            int pdptIndex = (int)((va >> PdptShift) & PdptIndexMask);
            if (pdptIndex < 64) return 0;
            // Reuse existing PD frame for this PDPT slot.
            int existing = FindPdFrame(slot, pdptIndex);
            if (existing >= 0) return PdFramePhys(slot, existing);
            // Allocate new PD frame.
            if (Scheduler._tasks.vmmPdFrameCount[slot] >= MaxPdFrames) return 0;
            if (!PhysicalMemory.TryAllocFrames(1, out ulong pdFrame)) return 0;
#if !TEST_HOST
            byte* pd = (byte*)pdFrame;
            for (int i = 0; i < Layout.FrameSize; i++) pd[i] = 0;
            // Point PDPT[pdptIndex] at this PD.
            ulong pdptFrame = GetPdptFrame(slot);
            byte* pdpt = (byte*)pdptFrame;
            ulong* D = (ulong*)pdpt;
            D[pdptIndex] = pdFrame | 0x7UL;
#endif
            int tIdx = slot * MaxPdFrames + Scheduler._tasks.vmmPdFrameCount[slot];
            Scheduler._tasks.vmmPdFrames[tIdx] = pdFrame;
            Scheduler._tasks.vmmPdPtIndex[tIdx] = (byte)pdptIndex;
            Scheduler._tasks.vmmPdFrameCount[slot]++;
            return pdFrame;
        }

        // Ensure a PT frame exists for the 2 MiB region containing va.
        private static ulong EnsurePtFrame(int slot, ulong va, ulong pdFrame)
        {
            int pdIndex = (int)((va >> PdShift) & PdIndexMask);
            int existing = FindPtFrame(slot, pdIndex, pdFrame);
            if (existing >= 0) return PtFramePhys(slot, existing);
            if (Scheduler._tasks.vmmPtFrameCount[slot] >= MaxPtFrames) return 0;
            if (!PhysicalMemory.TryAllocFrames(1, out ulong ptFrame)) return 0;
#if !TEST_HOST
            byte* pt = (byte*)ptFrame;
            for (int i = 0; i < Layout.FrameSize; i++) pt[i] = 0;
            // Point PD[pdIndex] at this PT.
            byte* pd = (byte*)pdFrame;
            ulong* P = (ulong*)pd;
            P[pdIndex] = ptFrame | 0x7UL;
#endif
            int tIdx = slot * MaxPtFrames + Scheduler._tasks.vmmPtFrameCount[slot];
            Scheduler._tasks.vmmPtFrames[tIdx] = ptFrame;
            Scheduler._tasks.vmmPtPdIndex[tIdx] = (ushort)pdIndex;
            Scheduler._tasks.vmmPtFrameCount[slot]++;
            return ptFrame;
        }

        private static ulong GetPdptFrame(int slot)
        {
            return Scheduler._tasks.ptphys[slot] + Layout.FrameSize;
        }

        private static bool InstallPte(ulong ptFrame, ulong va, ulong phys, byte prot)
        {
            int ptIndex = (int)((va >> PtShift) & PtIndexMask);
#if !TEST_HOST
            byte* pt = (byte*)ptFrame;
            ulong* P = (ulong*)pt;
            ulong entry = phys | PtePresent;
            if ((prot & ProtReadWrite) != 0) entry |= PteReadWrite;
            if ((prot & ProtUser) != 0) entry |= PteUser;
            P[ptIndex] = entry;
#endif
            return true;
        }

        public static int Unmap(ulong cr3, ulong va, int frames)
        {
            if (frames <= 0) return -1;
            if (va % Layout.FrameSize != 0) return -1;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return -1;

            // All-or-nothing: every requested page must be mapped.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                if (SlotMapIndexByVa(slot, pageVa) < 0) return -1;
            }

            bool cr3Active = IsCr3Active(cr3);
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                int idx = SlotMapIndexByVa(slot, pageVa);
                if (idx < 0) return -1;
                ClearPte(slot, pageVa);
                if (cr3Active) NativeMethods.osb_invlpg(pageVa);
                // Compact mapping records.
                int last = Scheduler._tasks.vmmMapCount[slot] - 1;
                if (idx != last)
                {
                    SetMap(slot, idx, MapVa(slot, last), MapPhys(slot, last), MapProt(slot, last));
                }
                Scheduler._tasks.vmmMapCount[slot]--;
            }
            return 0;
        }

        // Unmap [va, va + frames) and release any page-table frames (PT then PD)
        // that are no longer referenced by any remaining mapping. Parent entries
        // are cleared before frames are freed (child-before-parent), so no stale
        // present entry survives a rollback. Does NOT free caller-owned data
        // frames. Returns 0 on success, -1 if any requested page is not mapped.
        //
        // `ptFramesBefore` / `pdFramesBefore` are snapshot values captured before
        // the current mapping transaction. Only PT/PD frames at index >= those
        // values (i.e. allocated by the current transaction) are candidates for
        // release. Pre-existing empty PT/PD structures (index < the snapshot)
        // are preserved, so a failed transaction rolls back exactly and never
        // reclaims unrelated page-table metadata. Pass 0, 0 to release all
        // unreferenced tables (non-transactional cache reclamation).
        public static int UnmapAndReleaseTables(ulong cr3, ulong va, int frames, int ptFramesBefore, int pdFramesBefore)
        {
            if (frames <= 0) return -1;
            if (va % Layout.FrameSize != 0) return -1;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return -1;

            // All-or-nothing: every requested page must be mapped.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                if (SlotMapIndexByVa(slot, pageVa) < 0) return -1;
            }

            bool cr3Active = IsCr3Active(cr3);
            // Phase 1: clear PTEs and remove mapping records (same as Unmap).
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                int idx = SlotMapIndexByVa(slot, pageVa);
                if (idx < 0) return -1;
                ClearPte(slot, pageVa);
                if (cr3Active) NativeMethods.osb_invlpg(pageVa);
                int last = Scheduler._tasks.vmmMapCount[slot] - 1;
                if (idx != last)
                {
                    SetMap(slot, idx, MapVa(slot, last), MapPhys(slot, last), MapProt(slot, last));
                }
                Scheduler._tasks.vmmMapCount[slot]--;
            }

            // Phase 2: release PT frames no longer referenced by any mapping.
            // Only frames allocated by the current transaction (index >=
            // ptFramesBefore) are candidates. Pre-existing empty PT structures
            // are preserved. Clear the parent PD[pdIndex] entry before freeing
            // the PT frame (child-before-parent).
            int ptCount = Scheduler._tasks.vmmPtFrameCount[slot];
            int ptWrite = ptFramesBefore < 0 ? 0 : ptFramesBefore;
            for (int b = (ptFramesBefore < 0 ? 0 : ptFramesBefore); b < ptCount; b++)
            {
                ulong ptFrame = PtFramePhys(slot, b);
                int pdIndex = PtFramePdIndex(slot, b);
                ulong parentPd = PtFrameParentPd(slot, b);
                bool stillNeeded = false;
                int mapCount = Scheduler._tasks.vmmMapCount[slot];
                for (int m = 0; m < mapCount; m++)
                {
                    ulong mv = MapVa(slot, m);
                    int mPdptIndex = (int)((mv >> PdptShift) & PdptIndexMask);
                    int mPdIndex = (int)((mv >> PdShift) & PdIndexMask);
                    int mPdFrameIdx = FindPdFrame(slot, mPdptIndex);
                    if (mPdFrameIdx < 0) continue;
                    if (PdFramePhys(slot, mPdFrameIdx) != parentPd) continue;
                    if (mPdIndex != pdIndex) continue;
                    stillNeeded = true;
                    break;
                }
                if (stillNeeded)
                {
                    Scheduler._tasks.vmmPtFrames[slot * MaxPtFrames + ptWrite] = ptFrame;
                    Scheduler._tasks.vmmPtPdIndex[slot * MaxPtFrames + ptWrite] = (ushort)pdIndex;
                    Scheduler._tasks.vmmPtParentPd[slot * MaxPtFrames + ptWrite] = parentPd;
#if TEST_HOST
                    Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + ptWrite) * 512 + pdIndex] =
                        Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + b) * 512 + pdIndex];
                    Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + b) * 512 + pdIndex] = 0;
#endif
                    ptWrite++;
                }
                else
                {
                    // Find the parent PD tracking index to clear its PD[pdIndex] entry.
                    int parentPdIdx = -1;
                    for (int d = 0; d < Scheduler._tasks.vmmPdFrameCount[slot]; d++)
                    {
                        if (PdFramePhys(slot, d) == parentPd) { parentPdIdx = d; break; }
                    }
#if !TEST_HOST
                    if (parentPd != 0)
                    {
                        byte* pd = (byte*)parentPd;
                        ulong* P = (ulong*)pd;
                        P[pdIndex] = 0UL; // unlink PD->PT
                    }
#endif
#if TEST_HOST
                    if (parentPdIdx >= 0)
                        Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + parentPdIdx) * 512 + pdIndex] = 0;
#endif
                    PhysicalMemory.Free(ptFrame, 1);
                }
            }
            Scheduler._tasks.vmmPtFrameCount[slot] = ptWrite;

            // Phase 3: release PD frames no longer referenced by any PT frame.
            // Only frames allocated by the current transaction (index >=
            // pdFramesBefore) are candidates. Clear the parent PDPT[pdptIndex]
            // entry before freeing the PD frame (child-before-parent).
            int pdCount = Scheduler._tasks.vmmPdFrameCount[slot];
            int pdWrite = (pdFramesBefore < 0 ? 0 : pdFramesBefore);
            for (int b = (pdFramesBefore < 0 ? 0 : pdFramesBefore); b < pdCount; b++)
            {
                ulong pdFrame = PdFramePhys(slot, b);
                int pdptIndex = PdFramePdptIndex(slot, b);
                bool stillNeeded = false;
                int ptCount2 = Scheduler._tasks.vmmPtFrameCount[slot];
                for (int p = 0; p < ptCount2; p++)
                {
                    if (PtFrameParentPd(slot, p) == pdFrame) { stillNeeded = true; break; }
                }
                if (stillNeeded)
                {
                    Scheduler._tasks.vmmPdFrames[slot * MaxPdFrames + pdWrite] = pdFrame;
                    Scheduler._tasks.vmmPdPtIndex[slot * MaxPdFrames + pdWrite] = (byte)pdptIndex;
#if TEST_HOST
                    Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] =
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex];
#endif
                    pdWrite++;
                }
                else
                {
#if !TEST_HOST
                    ulong pdptFrame = GetPdptFrame(slot);
                    byte* pdpt = (byte*)pdptFrame;
                    ulong* D = (ulong*)pdpt;
                    D[pdptIndex] = 0UL; // unlink PDPT->PD
#endif
#if TEST_HOST
                    Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] = 0;
#endif
                    PhysicalMemory.Free(pdFrame, 1);
                }
            }
            Scheduler._tasks.vmmPdFrameCount[slot] = pdWrite;

            return 0;
        }

        // MM.3: guarantee that the complete dedicated arena pool can be
        // reserved before the first arena mapping. Reclaims empty retained
        // PT/PD structures left by prior Unmap calls so they can be
        // reclassified for the dedicated arena pool, then counts PT/PD frames
        // actively referenced by mappings. Returns true iff the dedicated
        // pool (8 PT frames + 2 PD frames) fits alongside active frames.
        public static bool CanGuaranteeArenaPool(int slot)
        {
            if (slot < 0 || slot >= Scheduler.Count) return false;
            // Reclaim empty retained tables first so they can be reclassified
            // for the dedicated arena pool.
            ReclaimEmptyPageTables(slot);
            // Count PT/PD frames actively referenced by mappings.
            ulong* activePtList = stackalloc ulong[MaxPtFrames];
            int activePtCount = 0;
            ulong* activePdList = stackalloc ulong[MaxPdFrames];
            int activePdCount = 0;
            int mapCount = Scheduler._tasks.vmmMapCount[slot];
            for (int m = 0; m < mapCount; m++)
            {
                ulong mv = MapVa(slot, m);
                int mPdptIndex = (int)((mv >> PdptShift) & PdptIndexMask);
                int mPdIndex = (int)((mv >> PdShift) & PdIndexMask);
                int mPdFrameIdx = FindPdFrame(slot, mPdptIndex);
                if (mPdFrameIdx < 0) continue;
                ulong mPdFrame = PdFramePhys(slot, mPdFrameIdx);
                bool pdSeen = false;
                for (int d = 0; d < activePdCount; d++)
                    if (activePdList[d] == mPdFrame) { pdSeen = true; break; }
                if (!pdSeen) { activePdList[activePdCount] = mPdFrame; activePdCount++; }
                int ptFrameIdx = FindPtFrame(slot, mPdIndex, mPdFrame);
                if (ptFrameIdx < 0) continue;
                ulong ptFrame = PtFramePhys(slot, ptFrameIdx);
                bool ptSeen = false;
                for (int d = 0; d < activePtCount; d++)
                    if (activePtList[d] == ptFrame) { ptSeen = true; break; }
                if (!ptSeen) { activePtList[activePtCount] = ptFrame; activePtCount++; }
            }
            // Dedicated pool must fit alongside actively-used frames.
            if (activePtCount + Scheduler.ArenaReservedPtFrames > MaxPtFrames) return false;
            if (activePdCount + Scheduler.ArenaReservedPdFrames > MaxPdFrames) return false;
            return true;
        }

        // Reclaim empty retained PT/PD page-table structures left behind by
        // prior Unmap calls. These frames are tracked but no longer referenced
        // by any mapping; they still consume fixed MaxPtFrames/MaxPdFrames
        // capacity. Clearing parent entries before freeing (child-before-
        // parent) so no stale present entry survives. Does NOT free
        // caller-owned data frames.
        public static void ReclaimEmptyPageTables(int slot)
        {
            if (slot < 0 || slot >= Scheduler.Count) return;

            // Phase 1: reclaim PT frames not referenced by any mapping.
            int ptCount = Scheduler._tasks.vmmPtFrameCount[slot];
            int ptWrite = 0;
            for (int b = 0; b < ptCount; b++)
            {
                ulong ptFrame = PtFramePhys(slot, b);
                int pdIndex = PtFramePdIndex(slot, b);
                ulong parentPd = PtFrameParentPd(slot, b);
                bool stillNeeded = false;
                int mapCount = Scheduler._tasks.vmmMapCount[slot];
                for (int m = 0; m < mapCount; m++)
                {
                    ulong mv = MapVa(slot, m);
                    int mPdptIndex = (int)((mv >> PdptShift) & PdptIndexMask);
                    int mPdIndex = (int)((mv >> PdShift) & PdIndexMask);
                    int mPdFrameIdx = FindPdFrame(slot, mPdptIndex);
                    if (mPdFrameIdx < 0) continue;
                    if (PdFramePhys(slot, mPdFrameIdx) != parentPd) continue;
                    if (mPdIndex != pdIndex) continue;
                    stillNeeded = true;
                    break;
                }
                if (stillNeeded)
                {
                    Scheduler._tasks.vmmPtFrames[slot * MaxPtFrames + ptWrite] = ptFrame;
                    Scheduler._tasks.vmmPtPdIndex[slot * MaxPtFrames + ptWrite] = (ushort)pdIndex;
                    Scheduler._tasks.vmmPtParentPd[slot * MaxPtFrames + ptWrite] = parentPd;
#if TEST_HOST
                    Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + ptWrite) * 512 + pdIndex] =
                        Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + b) * 512 + pdIndex];
                    Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + b) * 512 + pdIndex] = 0;
#endif
                    ptWrite++;
                }
                else
                {
                    int parentPdIdx = -1;
                    for (int d = 0; d < Scheduler._tasks.vmmPdFrameCount[slot]; d++)
                    {
                        if (PdFramePhys(slot, d) == parentPd) { parentPdIdx = d; break; }
                    }
#if !TEST_HOST
                    if (parentPdIdx >= 0)
                    {
                        byte* pd = (byte*)PdFramePhys(slot, parentPdIdx);
                        ulong* P = (ulong*)pd;
                        P[pdIndex] = 0UL; // unlink PD->PT
                    }
#endif
#if TEST_HOST
                    if (parentPdIdx >= 0)
                        Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + parentPdIdx) * 512 + pdIndex] = 0;
#endif
                    PhysicalMemory.Free(ptFrame, 1);
                }
            }
            Scheduler._tasks.vmmPtFrameCount[slot] = ptWrite;

            // Phase 2: reclaim PD frames not referenced by any remaining PT frame.
            int pdCount = Scheduler._tasks.vmmPdFrameCount[slot];
            int pdWrite = 0;
            for (int b = 0; b < pdCount; b++)
            {
                ulong pdFrame = PdFramePhys(slot, b);
                int pdptIndex = PdFramePdptIndex(slot, b);
                bool stillNeeded = false;
                int ptCount2 = Scheduler._tasks.vmmPtFrameCount[slot];
                for (int p = 0; p < ptCount2; p++)
                {
                    if (PtFrameParentPd(slot, p) == pdFrame) { stillNeeded = true; break; }
                }
                if (stillNeeded)
                {
                    Scheduler._tasks.vmmPdFrames[slot * MaxPdFrames + pdWrite] = pdFrame;
                    Scheduler._tasks.vmmPdPtIndex[slot * MaxPdFrames + pdWrite] = (byte)pdptIndex;
#if TEST_HOST
                    Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] =
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex];
#endif
                    pdWrite++;
                }
                else
                {
#if !TEST_HOST
                    ulong pdptFrame = GetPdptFrame(slot);
                    byte* pdpt = (byte*)pdptFrame;
                    ulong* D = (ulong*)pdpt;
                    D[pdptIndex] = 0UL; // unlink PDPT->PD
#endif
#if TEST_HOST
                    Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] = 0;
#endif
                    PhysicalMemory.Free(pdFrame, 1);
                }
            }
            Scheduler._tasks.vmmPdFrameCount[slot] = pdWrite;
        }

        public static int Protect(ulong cr3, ulong va, int frames, byte prot)
        {
            if (frames <= 0) return -1;
            if (va % Layout.FrameSize != 0) return -1;
            if ((prot & ~(ProtReadWrite | ProtUser)) != 0) return -1;

            int slot = FindSlotByCr3(cr3);
            if (slot < 0) return -1;

            // ---- Validation phase (no mutation) ----
            // Every target page must already be mapped; reject before touching
            // any page table or metadata. Invalid permission bits are rejected
            // up front as well. Once this loop passes, every page below is
            // guaranteed mapped and every page-table frame below is tracked.
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                if (SlotMapIndexByVa(slot, pageVa) < 0) return -1;
            }

            // ---- Commit phase (cannot fail after this point) ----
            // All pages were validated above, so every lookup succeeds and
            // InstallPte is infallible (it only stores a PTE entry and always
            // returns true). Metadata stores and invlpg cannot fail. Protect is
            // therefore all-or-nothing: either every page gets the new
            // protection, or the call returned -1 before any mutation began.
            bool cr3Active = IsCr3Active(cr3);
            for (int i = 0; i < frames; i++)
            {
                ulong pageVa = va + (ulong)i * Layout.FrameSize;
                int idx = SlotMapIndexByVa(slot, pageVa);
                // idx >= 0 is guaranteed by the validation phase above.
                // Modify only RW/U bits; preserve P and structural bits.
                byte current = MapProt(slot, idx);
                byte next = (byte)((current & ~(ProtReadWrite | ProtUser)) |
                                   (prot & (ProtReadWrite | ProtUser)));
                int baseIdx = slot * MaxMappings + idx;
                Scheduler._tasks.vmmMapProt[baseIdx] = next;
                // Reinstall PTE with new permissions using the existing PT frame.
                ulong phys = MapPhys(slot, idx);
                int pdptIndex = (int)((pageVa >> PdptShift) & PdptIndexMask);
                int pdFrameIdx = FindPdFrame(slot, pdptIndex);
                ulong pdFrame = PdFramePhys(slot, pdFrameIdx);
                int pdIndex = (int)((pageVa >> PdShift) & PdIndexMask);
                int ptFrameIdx = FindPtFrame(slot, pdIndex, pdFrame);
                ulong ptFrame = PtFramePhys(slot, ptFrameIdx);
                // InstallPte always succeeds (stores a PTE entry); its bool
                // return is kept for symmetry with Map but is unconditional.
                InstallPte(ptFrame, pageVa, phys, next);
                if (cr3Active) NativeMethods.osb_invlpg(pageVa);
            }
            return 0;
        }


    // Clear all dynamic PTEs and mapping metadata for a slot, without the
    // per-call validation or compaction overhead of Unmap. Used during process
    // teardown commit phase where preflight already validated all state.
    // Caller must hold the PMM SpinLock and must not call on an active CR3.
    public static void ClearAllMappings(ulong cr3)
    {
        int slot = FindSlotByCr3(cr3);
        if (slot < 0) return;

        bool cr3Active = IsCr3Active(cr3);
        int count = Scheduler._tasks.vmmMapCount[slot];
        for (int i = count - 1; i >= 0; i--)
        {
            ulong pageVa = MapVa(slot, i);
            ClearPte(slot, pageVa);
            if (cr3Active) NativeMethods.osb_invlpg(pageVa);
        }
        Scheduler._tasks.vmmMapCount[slot] = 0;
    }
    #if TEST_HOST
    // TEST_HOST failure-injection seams for MEMGROW transaction testing.
    // Each flag is checked once and auto-cleared, so tests can force a
    // specific operation to fail without affecting subsequent operations.
    private static bool _failReserveVaAligned;
    private static bool _failMap;
    internal static void SetFailReserveVaAligned(bool v) { _failReserveVaAligned = v; }
    internal static void SetFailMap(bool v) { _failMap = v; }
    #endif
    }
}
