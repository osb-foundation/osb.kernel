// MEMGROW support: track additional user frames per process and reclaim them.
//
// O8.12 M1: MEMGROW allocates physical frames through the frame allocator but
// the process must remember WHERE they are to free them again. The old code
// kept only a frame count, so FreeFrames(int) could only adjust accounting and
// the frames leaked. Each MEMGROW block's physical base is now retained; the
// block is freed by address on rollback (Syscalls.Memory) and on process exit
// (ReleaseUserFrames).

using Osb.Kernel.Memory;

namespace Osb.Kernel.Processes;

internal static unsafe partial class Scheduler
{
    public static int GetUserFrames(int slot)
    {
        return _tasks.userFrames[slot];
    }

    // Record a successfully-allocated MEMGROW block (base phys, frame count) for
    // a slot: update the running total and append the ownership handle so the
    // frames can be reclaimed later. Returns false (recording nothing) if the
    // slot is invalid or the per-slot block table is full; the caller then rolls
    // back the physical allocation it just made.
    public static bool AddUserFrames(int slot, int frames, ulong phys)
    {
        if (slot < 0 || slot >= Count) return false;
        int bc = _tasks.userBlockCount[slot];
        if (bc < 0 || bc >= MaxUserBlocks) return false;
        int idx = slot * MaxUserBlocks + bc;
        _tasks.userBlocks[idx] = phys;
        _tasks.userBlockFrames[idx] = frames;
        _tasks.userBlockCount[slot] = bc + 1;
        _tasks.userFrames[slot] += frames;
        return true;
    }

    // Reclaim every MEMGROW block owned by a slot and reset its accounting.
    // Called from Scheduler.Release when a process terminates. Each block is
    // freed by its recorded physical base, so the frames genuinely return to the
    // allocator's reusable pool (O8.12 M1).
    public static void ReleaseUserFrames(int slot)
    {
        if (slot < 0 || slot >= Count) return;
        int bc = _tasks.userBlockCount[slot];
        for (int b = 0; b < bc; b++)
        {
            int idx = slot * MaxUserBlocks + b;
            PhysicalMemory.Free(_tasks.userBlocks[idx], _tasks.userBlockFrames[idx]);
        }
        _tasks.userBlockCount[slot] = 0;
        _tasks.userFrames[slot] = 0;
    }

    // Memory region kinds (MM.3 non-owning descriptor kind field).
    private const int RegionKindCodeData = 0;
    private const int RegionKindStack = 1;
    private const int RegionKindHeap = 2;
    private const int RegionKindTls = 3;
    private const int RegionKindReserved = 4;
    private const int RegionKindKeySlot = 5;
    private const int RegionKindMemGrow = 6;

    // Memory regions (MM.3): per-slot non-owning region descriptor registration.
    // Returns false if the region table is full; descriptors reference but do not
    // own physical memory.
    public static bool RegisterRegion(int slot, ulong baseVa, ulong limitVa, ulong basePhys, int frameCount, byte prot, int kind)
    {
#if TEST_HOST
        if (_failRegisterRegion) { _failRegisterRegion = false; return false; }
#endif
        if (slot < 0 || slot >= Count) return false;
        int rc = _tasks.regionCount[slot];
        if (rc < 0 || rc >= MaxRegions) return false;
        int idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = baseVa;
        _tasks.regionLimitVa[idx] = limitVa;
        _tasks.regionBasePhys[idx] = basePhys;
        _tasks.regionFrameCount[idx] = frameCount;
        _tasks.regionProt[idx] = prot;
        _tasks.regionKind[idx] = kind;
        _tasks.regionCount[slot] = rc + 1;
        return true;
    }

    // Remove the most recently registered region descriptor from a slot, for
    // MEMGROW rollback. Does not free physical memory (descriptors are
    // non-owning).
    public static void RemoveLastRegion(int slot)
    {
        if (slot < 0 || slot >= Count) return;
        int rc = _tasks.regionCount[slot];
        if (rc <= 0) return;
        rc--;
        int idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = 0;
        _tasks.regionLimitVa[idx] = 0;
        _tasks.regionBasePhys[idx] = 0;
        _tasks.regionFrameCount[idx] = 0;
        _tasks.regionProt[idx] = 0;
        _tasks.regionKind[idx] = 0;
        _tasks.regionCount[slot] = rc;
    }

    // Clear all region descriptors for a slot during process teardown.
    public static void ClearRegions(int slot)
    {
        if (slot < 0 || slot >= Count) return;
        int rc = _tasks.regionCount[slot];
        for (int i = 0; i < rc; i++)
        {
            int idx = slot * MaxRegions + i;
            _tasks.regionBaseVa[idx] = 0;
            _tasks.regionLimitVa[idx] = 0;
            _tasks.regionBasePhys[idx] = 0;
            _tasks.regionFrameCount[idx] = 0;
            _tasks.regionProt[idx] = 0;
            _tasks.regionKind[idx] = 0;
        }
        _tasks.regionCount[slot] = 0;
    }

    // Remove the most recently recorded MEMGROW block from a slot and adjust
    // the running frame count. Used for MEMGROW rollback when a later step in
    // the transaction (arena reservation, mapping, region registration) fails
    // after ownership has already been recorded. Does NOT free the physical
    // frames; the caller must free them separately.
    public static void RemoveLastUserFrames(int slot)
    {
        if (slot < 0 || slot >= Count) return;
        int bc = _tasks.userBlockCount[slot];
        if (bc <= 0) return;
        bc--;
        int idx = slot * MaxUserBlocks + bc;
        _tasks.userFrames[slot] -= _tasks.userBlockFrames[idx];
        _tasks.userBlockFrames[idx] = 0;
        _tasks.userBlocks[idx] = 0;
        _tasks.userBlockCount[slot] = bc;
    }

    // MM.3: register the five initial process regions as non-owning descriptors.
    // All are backed by the initial 2 MiB user block (ublock); descriptors are
    // descriptive only and never free physical memory. Called from PublishUserTask
    // before CommitTask so a failure leaves no stale descriptors behind.
    // Boundaries use canonical Layout.cs constants; no numeric addresses are
    // duplicated. The stack is NOT registered (deferred to MM.6).
    //
    // regionProt represents LOGICAL region policy, not effective hardware
    // permissions. The initial 2 MiB user block is mapped by AddressSpace.Finish
    // as a single 2 MiB page with P|RW|US, so every region—including the
    // Reserved Gap (regionProt = 0)—is still hardware-accessible through that
    // mapping. RegionKindReserved identifies the logical reserved area; it does
    // not impose a hardware protection boundary.
    //
    // regionBasePhys is the exact physical byte address corresponding to
    // regionBaseVa (block-relative offset added to the ublock base). It is NOT
    // necessarily 4 KiB aligned: the Key Event Slot begins at offset 0x1FFFF0
    // within the shared final page. Consumers must not treat regionBasePhys as
    // a page-aligned frame base.
    //
    // regionFrameCount represents logical 4 KiB page coverage, not physical
    // ownership. The Heap uses floor division and does not count the shared
    // final page; the Key Event Slot assigns exactly 1 frame for that shared
    // page, so Heap(127) + KeyEventSlot(1) = 128 = full block coverage.
    // Descriptors are non-owning: this never allocates or frees physical frames.
    public static bool RegisterInitialRegions(int slot, ulong block)
    {
        if (slot < 0 || slot >= Count) return false;
        int rc = _tasks.regionCount[slot];
        if (rc < 0) return false;
        byte protRwU = (byte)(Vmm.ProtReadWrite | Vmm.ProtUser);

        // Preflight: all five descriptors must fit before writing any.
        // If registration cannot succeed, no descriptor state is mutated.
        if (rc + 5 > MaxRegions) return false;

        // 1. Code/Data: [UserBase, UserStackTop) — backed by ublock at offset 0.
        int idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = Layout.UserBase;
        _tasks.regionLimitVa[idx] = Layout.UserStackTop;
        _tasks.regionBasePhys[idx] = block;
        _tasks.regionFrameCount[idx] = (int)((Layout.UserStackTop - Layout.UserBase) / Layout.FrameSize);
        _tasks.regionProt[idx] = protRwU;
        _tasks.regionKind[idx] = RegionKindCodeData;
        rc++;

        // 2. TLS: [UserTlsBase, UserTlsSlotsEnd) — backed by ublock at TLS offset.
        idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = Layout.UserTlsBase;
        _tasks.regionLimitVa[idx] = Layout.UserTlsSlotsEnd;
        _tasks.regionBasePhys[idx] = block + (Layout.UserTlsBase - Layout.UserBase);
        _tasks.regionFrameCount[idx] = (int)((Layout.UserTlsSlotsEnd - Layout.UserTlsBase) / Layout.FrameSize);
        _tasks.regionProt[idx] = protRwU;
        _tasks.regionKind[idx] = RegionKindTls;
        rc++;

        // 3. Reserved Gap: [UserTlsSlotsEnd, UserTlsReservationEnd) — logical
        //    reserved region, not a separately owned physical allocation.
        //    regionProt = 0 means "no logical access"; it does NOT change the
        //    hardware mapping (the 2 MiB user block is still P|RW|US).
        idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = Layout.UserTlsSlotsEnd;
        _tasks.regionLimitVa[idx] = Layout.UserTlsReservationEnd;
        _tasks.regionBasePhys[idx] = block + (Layout.UserTlsSlotsEnd - Layout.UserBase);
        _tasks.regionFrameCount[idx] = (int)((Layout.UserTlsReservationEnd - Layout.UserTlsSlotsEnd) / Layout.FrameSize);
        _tasks.regionProt[idx] = 0; // no logical access (logical policy only)
        _tasks.regionKind[idx] = RegionKindReserved;
        rc++;

        // 4. Heap: [UserTlsReservationEnd, UserTlsHeapEnd) — backed by ublock.
        // regionFrameCount = number of pages fully contained (floor division).
        // The heap ends at UserTlsHeapEnd (0x21FFFF0), which is not page-aligned;
        // the trailing partial page is shared with the Key Event Slot and is
        // counted there (region 5), not here, to avoid double-counting.
        idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = Layout.UserTlsReservationEnd;
        _tasks.regionLimitVa[idx] = Layout.UserTlsHeapEnd;
        _tasks.regionBasePhys[idx] = block + (Layout.UserTlsReservationEnd - Layout.UserBase);
        _tasks.regionFrameCount[idx] = (int)((Layout.UserTlsHeapEnd - Layout.UserTlsReservationEnd) / Layout.FrameSize);
        _tasks.regionProt[idx] = protRwU;
        _tasks.regionKind[idx] = RegionKindHeap;
        rc++;

        // 5. Key Event Slot: [UserTlsHeapEnd, UserLimit) — shares the final
        // page of the initial 2 MiB block with the Heap (region 4). The Heap
        // uses floor division and does not count this shared page; this
        // descriptor assigns it exactly 1 frame so that
        // Heap(127) + KeyEventSlot(1) == (UserLimit - UserTlsReservationEnd)/4096 = 128.
        // regionBasePhys = block + 0x1FFFF0 (not 4 KiB aligned): it is the exact
        // byte address, not the first backing frame. Descriptors are non-owning:
        // this never frees physical memory.
        idx = slot * MaxRegions + rc;
        _tasks.regionBaseVa[idx] = Layout.UserTlsHeapEnd;
        _tasks.regionLimitVa[idx] = Layout.UserLimit;
        _tasks.regionBasePhys[idx] = block + (Layout.UserTlsHeapEnd - Layout.UserBase);
        _tasks.regionFrameCount[idx] = 1; // shared final page, not an independent allocation
        _tasks.regionProt[idx] = protRwU;
        _tasks.regionKind[idx] = RegionKindKeySlot;
        rc++;

        _tasks.regionCount[slot] = rc;
        return true;
    }
#if TEST_HOST
    // TEST_HOST failure-injection seam for MEMGROW region-registration-failure testing.
    // Checked once and auto-cleared in RegisterRegion; forces registration to fail.
    private static bool _failRegisterRegion;
    internal static void SetFailRegisterRegion(bool v) { _failRegisterRegion = v; }
#endif
}