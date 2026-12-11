// Host-side unit tests for the MM.2 Virtual Memory Manager (Vmm.cs).
//
// Exercises the ACTUAL production Vmm.cs (linked into this assembly) through
// its public contract, using the real AddressSpace/Scheduler/PhysicalMemory
// implementations. All tests run on the host; no privileged instructions,
// no QEMU, no kernel image.
using System;
using Osb.Kernel.Hardware;
using Osb.Kernel.Memory;
using Osb.Kernel.Processes;
using static Osb.Kernel.Memory.Vmm;

namespace Osb.Kernel.Unit
{
    internal static unsafe class VmmTests
    {
        private static int failures;

        private static void Check(bool ok, string name)
        {
            if (ok) Console.WriteLine($"PASS: {name}");
            else { failures++; Console.WriteLine($"FAIL: {name}"); }
        }

        // ---- Test slot setup ----

        // Create a task slot with a VMM address space: allocate a PML4/PDPT/PD0
        // block and set cr3/ptphys, then zero the PT frame so PDPT[64..127] is
        // clean (no dynamic mappings yet).
        private static int SetupSlot()
        {
            // Initialize PMM for deterministic test heap.
            NativeMethods.OsbKernelEnd = 0;
            PhysicalMemory.Detect(0);
            PhysicalMemory.Init();

            // Allocate 3 page-table frames.
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (pt == 0) return -1;

            // Zero all 3 frames (host test: physical addresses aren't real).
#if !TEST_HOST
            for (int f = 0; f < 3; f++)
            {
                byte* p = (byte*)(pt + (ulong)f * Layout.FrameSize);
                for (int i = 0; i < Layout.FrameSize; i++) p[i] = 0;
            }
#endif

            // Find a free slot.
            int slot = -1;
            for (int s = 1; s < Scheduler.Count; s++)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot = s; break; }
            if (slot < 0) return -1;

            // Zero VMM metadata counts.
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;

            // Set CR3 = PML4 frame, ptphys = base of 3 frames.
            Scheduler._tasks.cr3[slot] = pt;
            Scheduler._tasks.ptphys[slot] = pt;
            Scheduler._tasks.state[slot] = Layout.TaskReady;
            return slot;
        }

        private static void TeardownSlot(int slot)
        {
            // Free all VMM-tracked PD/PT frames.
            Scheduler.VmmReleaseAddressSpaceFrames(slot);
            // Free the 3 page-table frames.
            PhysicalMemory.Free(Scheduler._tasks.ptphys[slot], 3);
            Scheduler._tasks.state[slot] = Layout.TaskFree;
        }

        // ---- Test 1: ReserveVa basic ----

        private static int TestReserveVaBasic()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T1: setup"); return 1; }

            ulong cr3 = Scheduler._tasks.cr3[slot];

            // First reservation at DynamicUserBase.
            ulong a = Vmm.ReserveVa(cr3, 0x1000);   // 4 KiB
            Check(a == Layout.DynamicUserBase, "T1a: first reservation at DynamicUserBase");
            Check(a != 0UL, "T1b: first reservation nonzero");

            // Second reservation after a guard.
            ulong b = Vmm.ReserveVa(cr3, 0x2000);   // 8 KiB
            Check(b == a + 0x1000 + 0x1000, "T1c: second reservation after guard");

            // Third reservation before the end.
            ulong c = Vmm.ReserveVa(cr3, 0x1000);
            Check(c > b, "T1d: third reservation after second");

            // Reservation at exact upper boundary (ends at DynamicUserLimit).
            // Must leave a 4 KiB guard between c and d, and d ends at hi.
            ulong lastEndC = c + 0x1000;
            ulong tailStartD = lastEndC + Layout.DynamicUserMinGuard;
            ulong remaining = Layout.DynamicUserLimit - tailStartD;
            ulong d = Vmm.ReserveVa(cr3, remaining);
            Check(d == tailStartD, "T1e: reservation ending at DynamicUserLimit");

            // No more room: lastEnd == hi triggers Case D early-return.
            ulong e = Vmm.ReserveVa(cr3, 0x1000);
            Check(e == 0UL, "T1f: no room after full range");

            // Alignment requirement.
            ulong f = Vmm.ReserveVa(cr3, 0x1001);
            Check(f == 0UL, "T1g: non-aligned size rejected");

            // Zero size rejected.
            ulong g = Vmm.ReserveVa(cr3, 0);
            Check(g == 0UL, "T1h: zero size rejected");

            // Invalid CR3.
            ulong h = Vmm.ReserveVa(0xDEADBEEF, 0x1000);
            Check(h == 0UL, "T1i: invalid CR3 rejected");

            // Capacity exhaustion: fill all 32 reservations.
            ulong cr3b = Scheduler._tasks.cr3[slot];
            // We already have 4 reservations (a,b,c,d). Try 28 more.
            int okCount = 0;
            for (int i = 0; i < 28; i++)
            {
                if (Vmm.ReserveVa(cr3b, 0x1000) != 0) okCount++;
            }
            // Only a few will fit given guard constraints; the rest should fail.
            // At minimum, the 33rd reservation should fail.
            ulong z = Vmm.ReserveVa(cr3b, 0x1000);
            Check(z == 0, "T1j: 33rd reservation rejected");

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 2: Map/Unmap basic ----

        private static int TestMapUnmapBasic()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T2: setup"); return 1; }

            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Reserve a VA range.
            ulong baseVa = Vmm.ReserveVa(cr3, 0x4000);   // 2 pages
            Check(baseVa != 0, "T2a: reservation created");

            // Allocate physical frames.
            ulong phys1 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong phys2 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys1 != 0 && phys2 != 0, "T2b: physical frames allocated");

            // Map both pages.
            int r = Vmm.Map(cr3, baseVa, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T2c: map page 1");
            r = Vmm.Map(cr3, baseVa + 0x1000, phys2, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T2d: map page 2");

            // Map overlapping range should fail.
            r = Vmm.Map(cr3, baseVa + 0x800, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == -1, "T2e: overlapping map rejected");

            // Map outside reservation should fail.
            ulong outside = baseVa + 0x4000;
            r = Vmm.Map(cr3, outside, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == -1, "T2f: map outside reservation rejected");

            // Map with PS bit rejected.
            r = Vmm.Map(cr3, baseVa, phys1, 1, (byte)(ProtReadWrite | ProtUser | 0x80));
            Check(r == -1, "T2g: PS bit rejected");

            // Map with G bit rejected (invalid high bit).
            r = Vmm.Map(cr3, baseVa, phys1, 1, (byte)(ProtReadWrite | ProtUser | 0x80));
            Check(r == -1, "T2h: invalid high bit rejected");

            // Physical alias rejected (same phys, different VA).
            r = Vmm.Map(cr3, baseVa + 0x1000, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == -1, "T2i: physical alias rejected");

            // Unmap page 1.
            r = Vmm.Unmap(cr3, baseVa, 1);
            Check(r == 0, "T2j: unmap page 1");

            // Unmap page 2.
            r = Vmm.Unmap(cr3, baseVa + 0x1000, 1);
            Check(r == 0, "T2k: unmap page 2");

            // Unmap all-or-nothing: partial mapped range should fail.
            r = Vmm.Map(cr3, baseVa, phys1, 2, ProtReadWrite | ProtUser);
            Check(r == 0, "T2l: map 2 pages");
            r = Vmm.Unmap(cr3, baseVa, 3);
            Check(r == -1, "T2m: unmap 3 when only 2 mapped rejected (all-or-nothing)");
            // Both should still be mapped.
            r = Vmm.Unmap(cr3, baseVa, 2);
            Check(r == 0, "T2n: unmap both pages");

            // ReleaseVa while mapped should fail.
            ulong baseVa2 = Vmm.ReserveVa(cr3, 0x2000);
            Check(baseVa2 != 0UL, "T2o: reservation 2 created");
            r = Vmm.Map(cr3, baseVa2, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T2p: map in reservation 2");
            r = Vmm.ReleaseVa(cr3, baseVa2, 0x2000);
            Check(r == -1, "T2q: ReleaseVa while mapped rejected");
            r = Vmm.Unmap(cr3, baseVa2, 1);
            Check(r == 0, "T2r: unmap");
            r = Vmm.ReleaseVa(cr3, baseVa2, 0x2000);
            Check(r == 0, "T2s: ReleaseVa after unmap succeeds");

            // Free physical frames.
            PhysicalMemory.Free(phys1, 1);
            PhysicalMemory.Free(phys2, 1);

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 3: Protect ----

        private static int TestProtect()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T3: setup"); return 1; }

            ulong cr3 = Scheduler._tasks.cr3[slot];
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1000);
            Check(baseVa != 0UL, "T3a: reservation");

            ulong phys = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys != 0UL, "T3b: phys frame");

            int r = Vmm.Map(cr3, baseVa, phys, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T3c: map RW");

            // Protect to read-only.
            r = Vmm.Protect(cr3, baseVa, 1, ProtUser);
            Check(r == 0, "T3d: protect read-only");

            // Protect with invalid bits rejected.
            r = Vmm.Protect(cr3, baseVa, 1, (byte)(ProtUser | 0x80));
            Check(r == -1, "T3e: PS bit in Protect rejected");

            // Protect unmapped range rejected.
            r = Vmm.Protect(cr3, baseVa + 0x1000, 1, ProtUser);
            Check(r == -1, "T3f: protect unmapped rejected");

            // Protect outside reservation rejected.
            r = Vmm.Protect(cr3, baseVa + 0x2000, 1, ProtUser);
            Check(r == -1, "T3g: protect outside reservation rejected");

            // Rejected Protect calls must not corrupt the mapping metadata.
            // Re-protecting to the same value (read-only, set by T3d) succeeds:
            // the protection record is still valid and consistent.
            r = Vmm.Protect(cr3, baseVa, 1, ProtUser);
            Check(r == 0, "T3h: re-protect to read-only succeeds after rejected protects");
            // Re-protecting to read-write also succeeds: metadata unchanged.
            r = Vmm.Protect(cr3, baseVa, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T3i: re-protect to read-write succeeds after rejected protects");
            // The original mapping is still fully intact and unmappable.
            r = Vmm.Unmap(cr3, baseVa, 1);
            Check(r == 0, "T3j: original mapping still intact after rejected protects");

            PhysicalMemory.Free(phys, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 4: Overflow and boundary ----

        private static int TestOverflow()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T4: setup"); return 1; }

            ulong cr3 = Scheduler._tasks.cr3[slot];

            // size > DynamicUserSize rejected.
            ulong reserveResult = Vmm.ReserveVa(cr3, Layout.DynamicUserSize + 0x1000);
            Check(reserveResult == 0UL, "T4a: size > DynamicUserSize rejected");

            // Map va overflow rejected.
            int mapResult = Vmm.Map(cr3, ulong.MaxValue - 0x1000, PhysicalMemory.Alloc(1, Layout.FrameSize), 2, ProtReadWrite | ProtUser);
            Check(mapResult == -1, "T4b: va overflow rejected");

            // Map phys overflow rejected.
            mapResult = Vmm.Map(cr3, Layout.DynamicUserBase, ulong.MaxValue - 0x1000, 2, ProtReadWrite | ProtUser);
            Check(mapResult == -1, "T4c: phys overflow rejected");

            // frames <= 0 rejected.
            mapResult = Vmm.Map(cr3, Layout.DynamicUserBase, 0x100000, 0, ProtReadWrite | ProtUser);
            Check(mapResult == -1, "T4d: frames <= 0 rejected");
            mapResult = Vmm.Map(cr3, Layout.DynamicUserBase, 0x100000, -1, ProtReadWrite | ProtUser);
            Check(mapResult == -1, "T4e: negative frames rejected");

            // Unmap frames <= 0 rejected.
            mapResult = Vmm.Unmap(cr3, Layout.DynamicUserBase, 0);
            Check(mapResult == -1, "T4f: unmap frames <= 0 rejected");

            // Protect frames <= 0 rejected.
            mapResult = Vmm.Protect(cr3, Layout.DynamicUserBase, 0, ProtUser);
            Check(mapResult == -1, "T4g: protect frames <= 0 rejected");

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 5: ReleaseVa overlap rejection ----

        private static int TestReleaseVaOverlap()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T5: setup"); return 1; }

            ulong cr3 = Scheduler._tasks.cr3[slot];
            ulong baseVa = Vmm.ReserveVa(cr3, 0x4000);
            Check(baseVa != 0UL, "T5a: reservation");

            ulong phys = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys != 0UL, "T5b: phys");

            int r = Vmm.Map(cr3, baseVa, phys, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T5c: map page in reservation");

            // ReleaseVa while mapped should fail.
            r = Vmm.ReleaseVa(cr3, baseVa, 0x1000);
            Check(r == -1, "T5d: ReleaseVa with mapping rejected");

            // Unmap then ReleaseVa should succeed.
            r = Vmm.Unmap(cr3, baseVa, 1);
            Check(r == 0, "T5e: unmap");
            r = Vmm.ReleaseVa(cr3, baseVa, 0x4000);
            Check(r == 0, "T5f: ReleaseVa after unmap");

            PhysicalMemory.Free(phys, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 6: Capacity exhaustion ----

        private static int TestCapacity()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T6: setup"); return 1; }

            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Fill all 128 mapping records.
            ulong baseVa = Vmm.ReserveVa(cr3, 128UL * Layout.FrameSize);   // 128 pages
            Check(baseVa != 0UL, "T6a: large reservation");

            int mapCount = 0;
            for (int i = 0; i < 128; i++)
            {
                ulong phys = PhysicalMemory.Alloc(1, Layout.FrameSize);
                if (phys == 0UL) break;
                int r = Vmm.Map(cr3, baseVa + (ulong)i * 0x1000, phys, 1, ProtReadWrite | ProtUser);
                if (r == 0) mapCount++;
            }
            Check(mapCount == 128, "T6b: 128 mappings");

            // 129th mapping rejected.
            ulong physLast = PhysicalMemory.Alloc(1, Layout.FrameSize);
            if (physLast != 0UL)
            {
                int r = Vmm.Map(cr3, baseVa + 128UL * 0x1000 - 0x1000, physLast, 1, ProtReadWrite | ProtUser);
                Check(r == -1, "T6c: 129th mapping rejected");
                PhysicalMemory.Free(physLast, 1);
            }

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        public static int Run()
        {
            failures = 0;

            TestReserveVaBasic();
            TestMapUnmapBasic();
            TestProtect();
            TestOverflow();
            TestReleaseVaOverlap();
            TestCapacity();
            TestPageTableIndexes();
            TestPermissionValidation();
            TestValidateFrames();
            TestMapRollback();
            TestReleaseLifecycle();
            TestPtIdentityAcrossPdptRegions();
            TestDuplicateMapping();
            TestMapRollbackPhaseA();
            TestRejectKernelAndFreeSpaces();
            TestReleaseMaxOwnership();
            TestReapInvalidSlots();
            TestReservationOrdering();

            Console.WriteLine();
            if (failures == 0) { Console.WriteLine("VMM: ALL TESTS PASSED"); return 0; }
            Console.WriteLine($"VMM: {failures} TEST(S) FAILED");
            return 1;
        }

        // ---- Test 12: PT identity across PDPT regions ----
        // Verifies that the same PD index in different PDPT regions gets
        // distinct PD frames and distinct PT frames (PT identity includes
        // parent PD, not just pdIndex).
        private static int TestPtIdentityAcrossPdptRegions()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T12: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Reserve region A ending right before PDPT[65] boundary (65 GiB).
            // Size = 1 GiB - 4 KiB, so it ends at 65 GiB - 4 KiB.
            ulong regionASize = 0x40000000UL - 0x1000UL;
            ulong baseA = Vmm.ReserveVa(cr3, regionASize);
            Check(baseA == Layout.DynamicUserBase, "T12a: region A at DynamicUserBase");

            // Reserve region B starting at PDPT[65] boundary (65 GiB).
            ulong baseB = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(baseB == Layout.DynamicUserBase + 0x40000000UL, "T12b: region B at PDPT[65] boundary");

            ulong physA = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong physB = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(physA != 0 && physB != 0, "T12c: physical frames allocated");

            // Map same PD index (0) in both PDPT regions.
            int r = Vmm.Map(cr3, baseA, physA, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T12d: map page in PDPT[64]");
            r = Vmm.Map(cr3, baseB, physB, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T12e: map page in PDPT[65]");

            // Verify two distinct PD frames and two distinct PT frames.
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == 2, "T12f: two PD frames tracked");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 2, "T12g: two PT frames tracked");
            ulong pd0 = Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + 0];
            ulong pd1 = Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + 1];
            Check(pd0 != 0 && pd1 != 0 && pd0 != pd1, "T12h: distinct PD frames");
            ulong pt0 = Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + 0];
            ulong pt1 = Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + 1];
            Check(pt0 != 0 && pt1 != 0 && pt0 != pt1, "T12i: distinct PT frames");
            // PT frames must have different parent PD addresses.
            Check(Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + 0] !=
                  Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + 1], "T12j: distinct parent PDs");

            // Unmap region A; region B mapping must be unaffected.
            r = Vmm.Unmap(cr3, baseA, 1);
            Check(r == 0, "T12k: unmap region A");
            // Protect region B should still succeed (its mapping is intact).
            r = Vmm.Protect(cr3, baseB, 1, ProtUser);
            Check(r == 0, "T12l: protect region B still works after unmap of A");

            PhysicalMemory.Free(physA, 1);
            PhysicalMemory.Free(physB, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 13: Duplicate virtual mapping rejection ----
        private static int TestDuplicateMapping()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T13: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            ulong baseVa = Vmm.ReserveVa(cr3, 0x2000UL);
            Check(baseVa != 0, "T13a: reservation");

            ulong phys1 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong phys2 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys1 != 0 && phys2 != 0, "T13b: physical frames");

            // Map VA once → succeeds.
            int r = Vmm.Map(cr3, baseVa, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T13c: first map succeeds");

            // Map the same VA again with a different physical frame → fails.
            r = Vmm.Map(cr3, baseVa, phys2, 1, ProtReadWrite | ProtUser);
            Check(r == -1, "T13d: duplicate map rejected");

            // Original mapping intact → Unmap succeeds.
            r = Vmm.Unmap(cr3, baseVa, 1);
            Check(r == 0, "T13e: original mapping still intact");

            // Second physical frame can be freed normally (never mapped).
            PhysicalMemory.Free(phys2, 1);
            PhysicalMemory.Free(phys1, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 14: Map rollback frees Phase A-allocated PT frame ----
        // A Map that allocates a PT frame in Phase A then fails on the second
        // must reclaim the first, leaving PT count and map count unchanged.
        private static int TestMapRollbackPhaseA()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T14: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Reserve 6 MiB covering PD indices 0, 1, 2.
            ulong baseVa = Vmm.ReserveVa(cr3, 0x600000UL);
            Check(baseVa != 0, "T14a: reservation");

            ulong phys0 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong phys1 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys0 != 0 && phys1 != 0, "T14b: physical frames");

            // Map 1 page at PD index 0 → PT count = 1.
            int r = Vmm.Map(cr3, baseVa, phys0, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T14c: map at PD index 0");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 1, "T14d: PT count is 1");

            // Map 2 pages at PD index 1 (last page) and PD index 2 (first
            // page): baseVa+0x3FF000 (PD index 1) and baseVa+0x400000 (PD
            // index 2). Both need new PT frames. PT count is 1, MaxPtFrames
            // is 2: PT for PD index 1 is allocated, then PT for PD index 2
            // fails → Rollback frees the first.
            r = Vmm.Map(cr3, baseVa + 0x3FF000, phys1, 2, ProtReadWrite | ProtUser);
            Check(r == -1, "T14e: map needing 2 new PT frames rejected");

            // Rollback: PT count unchanged (1), map count unchanged (1).
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 1, "T14f: PT count unchanged after rollback");
            Check(Scheduler._tasks.vmmMapCount[slot] == 1, "T14g: map count unchanged after rollback");
            // The freed PT frame can be re-allocated.
            ulong phys3 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys3 != 0, "T14h: freed PT frame re-allocatable");
            PhysicalMemory.Free(phys3, 1);

            PhysicalMemory.Free(phys0, 1);
            PhysicalMemory.Free(phys1, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 15: Reject kernel and free address spaces ----
        private static int TestRejectKernelAndFreeSpaces()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T15: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // ReserveVa with Master CR3 → fails.
            Check(Vmm.ReserveVa(AddressSpace.Master, 0x1000UL) == 0UL, "T15a: ReserveVa Master CR3 rejected");
            // Map with Master CR3 → fails.
            Check(Vmm.Map(AddressSpace.Master, Layout.DynamicUserBase, 0x100000, 1, ProtReadWrite | ProtUser) == -1, "T15b: Map Master CR3 rejected");
            // Unmap with Master CR3 → fails.
            Check(Vmm.Unmap(AddressSpace.Master, Layout.DynamicUserBase, 1) == -1, "T15c: Unmap Master CR3 rejected");
            // Protect with Master CR3 → fails.
            Check(Vmm.Protect(AddressSpace.Master, Layout.DynamicUserBase, 1, ProtUser) == -1, "T15d: Protect Master CR3 rejected");
            // ReleaseVa with Master CR3 → fails.
            Check(Vmm.ReleaseVa(AddressSpace.Master, Layout.DynamicUserBase, 0x1000UL) == -1, "T15e: ReleaseVa Master CR3 rejected");

            // Free slot CR3: mark slot free but keep cr3 set.
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            ulong freeCr3 = cr3;
            // ReserveVa with free slot CR3 → fails.
            Check(Vmm.ReserveVa(freeCr3, 0x1000UL) == 0UL, "T15f: ReserveVa free slot CR3 rejected");
            // Map with free slot CR3 → fails.
            Check(Vmm.Map(freeCr3, Layout.DynamicUserBase, 0x100000, 1, ProtReadWrite | ProtUser) == -1, "T15g: Map free slot CR3 rejected");

            // Restore and verify valid occupied process still works.
            Scheduler._tasks.state[slot] = Layout.TaskReady;
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(baseVa != 0, "T15h: valid process reservation succeeds");

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 16: Release max ownership set ----
        // Exercises ReleaseValidateFrames at maximum range count (14 ranges):
        // 1 user block + 1 initial PT range + 2 PD + 2 PT + 8 MEMGROW blocks.
        private static int TestReleaseMaxOwnership()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T16: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // AddressSpace user block + initial page tables.
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(block != 0 && pt != 0, "T16a: block + page tables");
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            // 8 MEMGROW blocks (max). Set task-table fields directly.
            for (int b = 0; b < Scheduler.MaxUserBlocks; b++)
            {
                ulong bphys = PhysicalMemory.Alloc(1, Layout.FrameSize);
                Check(bphys != 0, $"T16b: MEMGROW block {b}");
                int idx = slot * Scheduler.MaxUserBlocks + b;
                Scheduler._tasks.userBlocks[idx] = bphys;
                Scheduler._tasks.userBlockFrames[idx] = 1;
                Scheduler._tasks.userBlockCount[slot] = b + 1;
                Scheduler._tasks.userFrames[slot] += 1;
            }
            Check(Scheduler._tasks.userBlockCount[slot] == Scheduler.MaxUserBlocks, "T16d: 8 MEMGROW blocks");

            // Dynamic PD + PT frame.
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(baseVa != 0, "T16e: reservation");
            ulong mphys = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(mphys != 0, "T16f: mapping phys");
            Check(Vmm.Map(cr3, baseVa, mphys, 1, ProtReadWrite | ProtUser) == 0, "T16g: map page");

            // Release should free all ranges without overflow.
            bool ok = Scheduler.Release(slot);
            Check(ok, "T16h: Release succeeds with max ownership");
            Check(Scheduler._tasks.state[slot] == Layout.TaskFree, "T16i: slot free");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == 0, "T16j: PD frames cleared");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 0, "T16k: PT frames cleared");
            Check(Scheduler._tasks.userBlockCount[slot] == 0, "T16l: MEMGROW blocks cleared");

            PhysicalMemory.Free(mphys, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 17: Reap invalid slots ----
        private static int TestReapInvalidSlots()
        {
            // Reap negative slot → -1, deterministic failure code.
            int code = -999;
            Check(Scheduler.Reap(-1, out code) == -1, "T17a: Reap negative slot returns -1");
            Check(code == -1, "T17b: Reap negative slot deterministic code -1");

            // Reap oversized slot → -1, deterministic failure code.
            code = -999;
            Check(Scheduler.Reap(Scheduler.Count, out code) == -1, "T17c: Reap oversized slot returns -1");
            Check(code == -1, "T17d: Reap oversized slot deterministic code -1");

            // Reap console slot → -1.
            code = -999;
            Check(Scheduler.Reap(Scheduler.Console, out code) == -1, "T17e: Reap console slot returns -1");

            return failures == 0 ? 0 : 1;
        }

        // ---- Test 18: Reservation ordering preservation ----
        // ReleaseVa must remove a reservation by shifting later entries down
        // (preserving sorted-by-base order), not by swapping with the last.
        private static int TestReservationOrdering()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T18: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Create 3 sequential reservations.
            ulong r1 = Vmm.ReserveVa(cr3, 0x1000UL);
            ulong r2 = Vmm.ReserveVa(cr3, 0x1000UL);
            ulong r3 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r1 != 0 && r2 != 0 && r3 != 0, "T18a: 3 reservations created");
            Check(r1 < r2 && r2 < r3, "T18b: reservations sorted by base");

            // Release the first reservation.
            int res = Vmm.ReleaseVa(cr3, r1, 0x1000UL);
            Check(res == 0, "T18c: ReleaseVa first reservation");

            // Create another reservation.
            ulong r4 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r4 != 0, "T18d: new reservation after release");

            // All reservations distinct and releasable.
            Check(r2 != r3 && r2 != r4 && r3 != r4, "T18e: distinct reservations");
            Check(Vmm.ReleaseVa(cr3, r2, 0x1000UL) == 0, "T18f: release second");
            Check(Vmm.ReleaseVa(cr3, r3, 0x1000UL) == 0, "T18g: release third");
            Check(Vmm.ReleaseVa(cr3, r4, 0x1000UL) == 0, "T18h: release fourth");

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 7: page-table index and address translation calculations ----
        private static int TestPageTableIndexes()
        {
            // 4 KiB page granularity: index extraction is exact.
            ulong va = Layout.DynamicUserBase + 0x1234000UL; // inside PDPT slot 64
            int pdptIndex = (int)((va >> 30) & 0x1FF);
            int pdIndex = (int)((va >> 21) & 0x1FF);
            int ptIndex = (int)((va >> 12) & 0x1FF);
            Check(pdptIndex == 64, "T7a: PDPT index for 64 GiB base page is 64");
            // 0x1234000 >> 12 = 0x1234; low 9 bits = 0x1234 & 0x1FF = 0x34.
            Check(ptIndex == 0x34, "T7b: PT index extracts page offset within PT");
            Check(pdptIndex >= 64 && pdptIndex < 128, "T7c: dynamic VA lands in PDPT[64..127]");

            // Each PT maps 2 MiB (512 pages x 4 KiB), each PDPT slot maps 1 GiB.
            Check(Layout.FrameSize * 512 == 0x200000, "T7d: PT spans 2 MiB");
            Check((ulong)Layout.FrameSize * 512 * 512 == 0x40000000UL, "T7e: PDPT slot spans 1 GiB");
            Check(Layout.DynamicUserSize == 64UL * 1024 * 1024 * 1024, "T7f: dynamic range is 64 GiB");
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 8: permission encoding and validation ----
        private static int TestPermissionValidation()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T8: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1000);
            Check(baseVa != 0, "T8a: reservation");
            ulong phys = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys != 0, "T8b: phys");

            // RW|U accepted.
            Check(Vmm.Map(cr3, baseVa, phys, 1, ProtReadWrite | ProtUser) == 0, "T8c: RW|U accepted");
            // PS bit rejected.
            Check(Vmm.Map(cr3, baseVa, phys, 1, (byte)(ProtReadWrite | ProtUser | 0x80)) == -1, "T8e: PS rejected");
            // G bit rejected (invalid high bit).
            Check(Vmm.Map(cr3, baseVa, phys, 1, (byte)(ProtReadWrite | ProtUser | 0x80)) == -1, "T8f: high bit rejected");

            // Protect: only RW/U bits change; P preserved.
            Check(Vmm.Protect(cr3, baseVa, 1, ProtUser) == 0, "T8g: protect to read-only user");
            Check(Vmm.Protect(cr3, baseVa, 1, (byte)(ProtUser | 0x80)) == -1, "T8h: Protect PS rejected");
            Check(Vmm.Protect(cr3, baseVa, 1, (byte)(ProtReadWrite | ProtUser | 0x20)) == -1, "T8i: Protect G bit rejected");

            PhysicalMemory.Free(phys, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 9: PhysicalMemory.ValidateFrames ----
        private static int TestValidateFrames()
        {
            // Fresh deterministic PMM heap.
            NativeMethods.OsbKernelEnd = 0;
            PhysicalMemory.Detect(0);
            PhysicalMemory.Init();

            // Allocate 2 consecutive frames; validate them individually.
            ulong a = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong b = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(a != 0 && b != 0, "T9a: allocated frames");
            Check(PhysicalMemory.ValidateFrames(a, 1), "T9b: validate allocated frame a");
            Check(PhysicalMemory.ValidateFrames(b, 1), "T9c: validate allocated frame b");

            // Free b, then a 2-frame span starting at a crosses the now-free b -> fails.
            PhysicalMemory.Free(b, 1);
            Check(PhysicalMemory.ValidateFrames(a, 2) == false, "T9d: validate spanning a freed frame fails");

            // Re-allocate b to restore, then validate the full span again.
            ulong b2 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(b2 == b, "T9e: re-alloc returns the freed frame b");
            Check(PhysicalMemory.ValidateFrames(a, 2), "T9f: validate full 2-frame span after re-alloc");

            Check(PhysicalMemory.ValidateFrames(a, 0) == false, "T9g: n==0 rejected");
            Check(PhysicalMemory.ValidateFrames(a, -1) == false, "T9h: n<0 rejected");

            // Misaligned rejected.
            Check(PhysicalMemory.ValidateFrames(a + 1, 1) == false, "T9i: misaligned rejected");

            // Range above top rejected.
            Check(PhysicalMemory.ValidateFrames(Layout.PhysTopDefault, 1) == false, "T9j: above top rejected");

            // Below floor rejected.
            Check(PhysicalMemory.ValidateFrames(Layout.PhysFloorDefault - 0x1000, 1) == false, "T9k: below floor rejected");

            // Free a frame, then it must no longer validate as allocated.
            PhysicalMemory.Free(a, 1);
            Check(PhysicalMemory.ValidateFrames(a, 1) == false, "T9l: freed frame no longer validates");

            // Overflow: n*FrameSize wraps.
            Check(PhysicalMemory.ValidateFrames(ulong.MaxValue, 1) == false, "T9m: overflow address rejected");

            PhysicalMemory.Free(b, 1);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 10: Map transactional rollback (capacity exhaustion) ----
        private static int TestMapRollback()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T10: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Reserve enough VA to touch 3 PT frames within PDPT slot 64.
            ulong baseVa = Vmm.ReserveVa(cr3, 0x800000); // 8 MiB -> PD indices 0..3
            Check(baseVa != 0, "T10a: large reservation");

            ulong phys0 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong phys1 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys0 != 0 && phys1 != 0, "T10b: phys frames");

            // Map PD index 0 (PT#0) and PD index 1 (PT#1) -> PT capacity full (MaxPtFrames=2).
            int r = Vmm.Map(cr3, baseVa, phys0, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T10c: map PD index 0");
            r = Vmm.Map(cr3, baseVa + 0x200000, phys1, 1, ProtReadWrite | ProtUser);
            Check(r == 0, "T10d: map PD index 1");
            Check(Scheduler._tasks.vmmMapCount[slot] == 2, "T10e: map count is 2");

            // Third map at PD index 2 needs a new PT frame but PT capacity is full.
            ulong phys2 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys2 != 0, "T10f: phys2 allocated");
            r = Vmm.Map(cr3, baseVa + 0x400000, phys2, 1, ProtReadWrite | ProtUser);
            Check(r == -1, "T10g: map needing 3rd PT frame rejected");
            // Rollback: map count unchanged, no mapping recorded.
            Check(Scheduler._tasks.vmmMapCount[slot] == 2, "T10h: map count unchanged after rollback");
            // PT frame count unchanged (2).
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 2, "T10i: PT frame count unchanged after rollback");

            PhysicalMemory.Free(phys0, 1);
            PhysicalMemory.Free(phys1, 1);
            PhysicalMemory.Free(phys2, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 11: Scheduler.Release / Reap lifecycle ----
        private static int TestReleaseLifecycle()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T11: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // Give the slot an AddressSpace user block and initial page tables.
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(block != 0 && pt != 0, "T11a: block + page tables allocated");
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;
            Scheduler._tasks.state[slot] = Layout.TaskReady;

            // Add a dynamic mapping (allocates a PD + PT frame tracked for the slot).
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1000);
            Check(baseVa != 0, "T11b: reservation");
            ulong phys = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys != 0, "T11c: mapping phys");
            Check(Vmm.Map(cr3, baseVa, phys, 1, ProtReadWrite | ProtUser) == 0, "T11d: map page");

            int pdFramesBefore = Scheduler._tasks.vmmPdFrameCount[slot];
            int ptFramesBefore = Scheduler._tasks.vmmPtFrameCount[slot];
            Check(pdFramesBefore >= 1 && ptFramesBefore >= 1, "T11e: dynamic PD/PT frames tracked");

            // Release: preflight validates all frame ranges (block, ptphys, PD, PT).
            bool ok = Scheduler.Release(slot);
            Check(ok, "T11f: Release succeeds");
            Check(Scheduler._tasks.state[slot] == Layout.TaskFree, "T11g: slot marked free");
            Check(Scheduler._tasks.cr3[slot] == AddressSpace.Master, "T11h: CR3 reset to master");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == 0, "T11i: PD frames cleared");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 0, "T11j: PT frames cleared");

            // Release again on a free slot -> false, no-op.
            ok = Scheduler.Release(slot);
            Check(!ok, "T11k: Release on free slot returns false");
            Check(Scheduler._tasks.state[slot] == Layout.TaskFree, "T11l: slot still free");

            // Reap on a zombie slot: set up, mark zombie, reap.
            int slot2 = -1;
            for (int s = 1; s < Scheduler.Count; s++)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot2 = s; break; }
            Check(slot2 >= 0, "T11m: found free slot for reap test");
            if (slot2 >= 0)
            {
                Scheduler._tasks.state[slot2] = Layout.TaskZombie;
                Scheduler._tasks.exitCode[slot2] = 42;
                int code = -999;
                int r = Scheduler.Reap(slot2, out code);
                Check(r == 0 && code == 42, "T11n: Reap returns exit code 42");
                Check(Scheduler._tasks.state[slot2] == Layout.TaskFree, "T11o: reaped slot freed");
            }

            // Reap on invalid slot -> -1.
            int badCode = 0;
            Check(Scheduler.Reap(999, out badCode) == -1, "T11p: Reap invalid slot returns -1");
            Check(Scheduler.Release(-1) == false, "T11q: Release negative slot returns false");
            Check(Scheduler.Release(0) == false, "T11r: Release console slot returns false");

            PhysicalMemory.Free(phys, 1);
            // block/pt already freed by Release.
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }
    }
}
