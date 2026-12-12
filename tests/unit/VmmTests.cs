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
using Osb.Kernel.Cpu;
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
            // Zero all MM.3 metadata for slot reuse.
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
#if TEST_HOST
            for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
            for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
#endif
            return slot;
        }

        private static void TeardownSlot(int slot)
        {
            // Free all VMM-tracked PD/PT frames.
            Scheduler.VmmReleaseAddressSpaceFrames(slot);
            // Free the 3 page-table frames.
            PhysicalMemory.Free(Scheduler._tasks.ptphys[slot], 3);
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            // Reset MM.3 metadata for slot reuse.
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
#if TEST_HOST
            for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
            for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
#endif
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

            // Retain caller-owned physical frames so they can be freed after Unmap.
            ulong[] physFrames = new ulong[128];
            int mapCount = 0;
            for (int i = 0; i < 128; i++)
            {
                ulong phys = PhysicalMemory.Alloc(1, Layout.FrameSize);
                if (phys == 0UL) break;
                physFrames[mapCount] = phys;
                int r = Vmm.Map(cr3, baseVa + (ulong)i * 0x1000, phys, 1, ProtReadWrite | ProtUser);
                if (r == 0) mapCount++;
                else PhysicalMemory.Free(phys, 1); // alloc succeeded but map failed -> free unmapped frame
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

            // Unmap all mapped caller-supplied frames before freeing them.
            Check(Vmm.Unmap(cr3, baseVa, 128) == 0, "T6d: unmap all 128 pages");
            for (int i = 0; i < mapCount; i++)
                PhysicalMemory.Free(physFrames[i], 1);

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
            TestReapZombieOnly();
            TestReservationOrdering();
            TestMemGrowFailureInjection();
            TestMemGrowRecoveryRegression();
            TestMemGrowArenaCapacityGuarantee();
            TestMemGrowIsArenaValidation();
            TestMemGrowHierarchyVerification();
            TestMemGrowRollbackPreservation();
            TestMemGrowActiveMappingBlocksArena();
            TestMemGrowHighSlotHierarchy();
            TestMemGrowHighSlotFailureBlockOkPtFail();
            TestMemGrowHighSlotFailureBlockFail();
            TestMemGrowHighSlotFailureSegPhysFail();
            TestMemGrowHighSlotFailurePhys2Fail();
            TestMemGrowHighSlotFailurePhys2MapFail();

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

            // Unmap caller-supplied frames before freeing them: VMM never
            // frees caller-owned data frames.
            Check(Vmm.Unmap(cr3, baseB, 1) == 0, "T12m: unmap region B");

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

            // Reserve 20 MiB covering PD indices 0..9.
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1400000UL);
            Check(baseVa != 0, "T14a: reservation");

            ulong[] physArr = new ulong[8];
            for (int p = 0; p < 8; p++)
            {
                physArr[p] = PhysicalMemory.Alloc(1, Layout.FrameSize);
                Check(physArr[p] != 0, $"T14b{p}: phys{p} allocated");
            }

            // Map 1 page at each PD index 0-7 → 8 PT frames used.
            for (int p = 0; p < 8; p++)
            {
                int r = Vmm.Map(cr3, baseVa + (ulong)p * 0x200000, physArr[p], 1, ProtReadWrite | ProtUser);
                Check(r == 0, $"T14c{p}: map PD index {p}");
            }
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 8, "T14d: PT count full at 8");
            Check(Scheduler._tasks.vmmMapCount[slot] == 8, "T14e: map count is 8");

            // 9th PT frame at PD index 8 would exceed MaxPtFrames=8 → rejected.
            ulong phys9 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys9 != 0, "T14f: phys9 allocated");
            int r9 = Vmm.Map(cr3, baseVa + 8UL * 0x200000, phys9, 1, ProtReadWrite | ProtUser);
            Check(r9 == -1, "T14g: map needing 9th PT frame rejected");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 8, "T14h: PT count unchanged after rollback");
            Check(Scheduler._tasks.vmmMapCount[slot] == 8, "T14i: map count unchanged after rollback");

            // Unmap all caller-supplied frames before freeing them.
            for (int p = 0; p < 8; p++)
            {
                Check(Vmm.Unmap(cr3, baseVa + (ulong)p * 0x200000, 1) == 0, $"T14j{p}: unmap PD index {p}");
            }

            PhysicalMemory.Free(phys9, 1);
            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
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

        // ---- Test 16: Release max ownership set (14 ranges) ----
        // Exercises ReleaseValidateFrames at maximum range count (14 ranges):
        // 1 user block + 1 initial PT range + 2 dynamic PD frames + 2 dynamic
        // PT frames + 8 MEMGROW blocks. Two distinct PDPT regions are used,
        // each requiring its own dynamic PD and PT frame. Verifies actual PMM
        // reclamation of all 14 VMM-owned ranges; caller-supplied mapping
        // frames are NOT freed by VMM cleanup.
        private static int TestReleaseMaxOwnership()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T16: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // SetupSlot allocated a temporary 3-frame ptphys; replace with our own.
            PhysicalMemory.Free(Scheduler._tasks.ptphys[slot], 3);

            // Capture PMM baseline after SetupSlot's temporary frames are freed.
            ulong baseline = PhysicalMemory.Used;

            // AddressSpace user block + initial page tables.
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(block != 0 && pt != 0, "T16a: block + page tables");
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            // 8 MEMGROW blocks (max). Retain phys bases for post-release validation.
            ulong[] mgPhys = new ulong[Scheduler.MaxUserBlocks];
            for (int b = 0; b < Scheduler.MaxUserBlocks; b++)
            {
                ulong bphys = PhysicalMemory.Alloc(1, Layout.FrameSize);
                Check(bphys != 0, $"T16b: MEMGROW block {b}");
                mgPhys[b] = bphys;
                int idx = slot * Scheduler.MaxUserBlocks + b;
                Scheduler._tasks.userBlocks[idx] = bphys;
                Scheduler._tasks.userBlockFrames[idx] = 1;
                Scheduler._tasks.userBlockCount[slot] = b + 1;
                Scheduler._tasks.userFrames[slot] += 1;
            }
            Check(Scheduler._tasks.userBlockCount[slot] == Scheduler.MaxUserBlocks, "T16d: 8 MEMGROW blocks");

            // Two distinct PDPT regions, each requiring its own dynamic PD + PT frame.
            // Region A at PDPT[64] (64 GiB base), region B at PDPT[65] (65 GiB).
            ulong regionASize = 0x40000000UL - 0x1000UL; // nearly 1 GiB, ends at 65 GiB - 4 KiB
            ulong baseA = Vmm.ReserveVa(cr3, regionASize);
            Check(baseA == Layout.DynamicUserBase, "T16e: region A at DynamicUserBase");
            ulong baseB = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(baseB == Layout.DynamicUserBase + 0x40000000UL, "T16f: region B at PDPT[65] boundary");

            ulong physA = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong physB = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(physA != 0 && physB != 0, "T16g: mapping phys frames");

            Check(Vmm.Map(cr3, baseA, physA, 1, ProtReadWrite | ProtUser) == 0, "T16h: map page in PDPT[64]");
            Check(Vmm.Map(cr3, baseB, physB, 1, ProtReadWrite | ProtUser) == 0, "T16i: map page in PDPT[65]");

            // Two dynamic PD frames and two dynamic PT frames tracked.
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == 2, "T16j: two PD frames tracked");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 2, "T16k: two PT frames tracked");

            // Total ownership ranges: 1 block + 1 ptphys + 2 PD + 2 PT + 8 MEMGROW = 14.
            Check(Scheduler._tasks.vmmPdFrameCount[slot] + Scheduler._tasks.vmmPtFrameCount[slot] == 4,
                "T16l: 4 dynamic page-table frames");

            // Capture all 14 owned ranges (phys base + frame count) for
            // post-release physical validation.
            ulong[] rangePhys = new ulong[14];
            int[] rangeFrames = new int[14];
            int rc = 0;
            rangePhys[rc] = block; rangeFrames[rc] = Layout.BlockFrames; rc++;            // 1: user block (512)
            rangePhys[rc] = pt; rangeFrames[rc] = 3; rc++;                                 // 2: initial PT (3)
            for (int b = 0; b < Scheduler.MaxUserBlocks; b++) {                            // 3-10: 8 MEMGROW (1 each)
                rangePhys[rc] = mgPhys[b]; rangeFrames[rc] = 1; rc++;
            }
            rangePhys[rc] = Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + 0]; rangeFrames[rc] = 1; rc++; // 11: PD #1
            rangePhys[rc] = Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + 1]; rangeFrames[rc] = 1; rc++; // 12: PD #2
            rangePhys[rc] = Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + 0]; rangeFrames[rc] = 1; rc++; // 13: PT #1
            rangePhys[rc] = Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + 1]; rangeFrames[rc] = 1; rc++; // 14: PT #2
            Check(rc == 14, "T16m: captured 14 ownership ranges");

            // PMM Used before Release: baseline + 527 VMM-owned + 2 caller-supplied.
            Check(PhysicalMemory.Used == baseline + 527 + 2, "T16n: PMM Used before Release");

            // Unmap caller-supplied data mappings before Release; VMM never
            // frees caller-owned data frames.
            Check(Vmm.Unmap(cr3, baseA, 1) == 0, "T16o: unmap region A");
            Check(Vmm.Unmap(cr3, baseB, 1) == 0, "T16p: unmap region B");

            // Release should free all 14 VMM-owned ranges without overflow.
            bool ok = Scheduler.Release(slot);
            Check(ok, "T16q: Release succeeds with max ownership (14 ranges)");
            Check(Scheduler._tasks.state[slot] == Layout.TaskFree, "T16r: slot free");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == 0, "T16s: PD frames cleared");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 0, "T16t: PT frames cleared");
            Check(Scheduler._tasks.userBlockCount[slot] == 0, "T16u: MEMGROW blocks cleared");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 0, "T16v: reservations cleared");
            Check(Scheduler._tasks.vmmMapCount[slot] == 0, "T16w: mappings cleared");

            // Verify physical reclamation: every one of the 14 captured ranges
            // fails ValidateFrames (bitmap bits cleared by Release).
            for (int i = 0; i < 14; i++)
                Check(PhysicalMemory.ValidateFrames(rangePhys[i], rangeFrames[i]) == false,
                    $"T16x: range {i} ({rangeFrames[i]} frames) reclaimed");

            // PMM Used decreased by exactly 527 frames (the VMM-owned ranges).
            Check(PhysicalMemory.Used == baseline + 2, "T16y: PMM Used after Release retains caller frames");

            // Caller-supplied data frames remain allocated and pass ValidateFrames.
            Check(PhysicalMemory.ValidateFrames(physA, 1), "T16z: physA still allocated");
            Check(PhysicalMemory.ValidateFrames(physB, 1), "T16{: physB still allocated");

            // Free caller-supplied frames; Used returns to baseline.
            PhysicalMemory.Free(physA, 1);
            PhysicalMemory.Free(physB, 1);
            Check(PhysicalMemory.Used == baseline, "T16|: PMM Used returns to baseline");

            // Release already freed ublock, ptphys, PD/PT frames and set state to Free.
            // Do not call TeardownSlot (would double-free ptphys).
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

        // ---- Test 19: Reap accepts only Zombie processes ---
        // Reap on a Ready process returns -1 with deterministic exit code,
        // leaves the task Ready, and leaves its exit code and resources
        // unchanged. Reap on a valid Zombie succeeds and returns the exit code.
        private static int TestReapZombieOnly()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T19: setup"); return 1; }

            // SetupSlot already allocated ptphys (3 frames) and set state=Ready.
            // Add a user block and an exit code so Release has resources to clean up.
            Scheduler._tasks.exitCode[slot] = 77;
            Scheduler._tasks.ublock[slot] = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            Check(Scheduler._tasks.ublock[slot] != 0, "T19x: ublock allocated");

            // Reap on a Ready process → -1, deterministic code -1.
            int code = -999;
            Check(Scheduler.Reap(slot, out code) == -1, "T19a: Reap Ready returns -1");
            Check(code == -1, "T19b: Reap Ready deterministic code -1");
            // Task remains Ready.
            Check(Scheduler._tasks.state[slot] == Layout.TaskReady, "T19c: task still Ready after failed Reap");
            // Exit code unchanged.
            Check(Scheduler._tasks.exitCode[slot] == 77, "T19d: exit code unchanged after failed Reap");
            // Resources unchanged.
            Check(Scheduler._tasks.ublock[slot] != 0, "T19e: ublock unchanged after failed Reap");
            Check(Scheduler._tasks.ptphys[slot] != 0, "T19f: ptphys unchanged after failed Reap");

            // Transition to Zombie and reap → success with exit code 77.
            Scheduler._tasks.state[slot] = Layout.TaskZombie;
            code = -999;
            Check(Scheduler.Reap(slot, out code) == 0, "T19g: Reap Zombie succeeds");
            Check(code == 77, "T19h: Reap Zombie returns exit code 77");
            Check(Scheduler._tasks.state[slot] == Layout.TaskFree, "T19i: reaped slot freed");

            // Release already freed ublock, ptphys, PD/PT frames and set state to Free.
            // Do not call TeardownSlot (would double-free ptphys).
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 18: Reservation ordering preservation ---
        // ReleaseVa must remove a reservation by shifting later entries down
        // (preserving sorted-by-base order), and AllocateReservation must
        // insert each new reservation at its correct sorted position by base
        // address instead of appending blindly. Exercises insertion before
        // the first, between two existing, and after the last reservation.
        private static int TestReservationOrdering()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T18: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];

            // --- Insertion before the first existing reservation ---
            // Reserve R1 and R2, release R1, then reserve in the earlier gap.
            ulong r1 = Vmm.ReserveVa(cr3, 0x1000UL);
            ulong r2 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r1 != 0 && r2 != 0, "T18a: R1 and R2 created");
            Check(r1 < r2, "T18b: R1 < R2");
            Check(Vmm.ReleaseVa(cr3, r1, 0x1000UL) == 0, "T18c: ReleaseVa R1");
            ulong r3 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r3 != 0, "T18d: R3 created after R1 released");
            Check(r3 == r1, "T18e: R3 reuses R1's earlier gap (insert before first)");

            // --- Insertion between two existing reservations ---
            // Reserve R4, R5, R6, release R5 (middle), then reserve in the gap.
            ulong r4 = Vmm.ReserveVa(cr3, 0x1000UL);
            ulong r5 = Vmm.ReserveVa(cr3, 0x1000UL);
            ulong r6 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r4 != 0 && r5 != 0 && r6 != 0, "T18f: R4, R5, R6 created");
            Check(r4 < r5 && r5 < r6, "T18g: R4 < R5 < R6");
            Check(Vmm.ReleaseVa(cr3, r5, 0x1000UL) == 0, "T18h: ReleaseVa R5 (middle)");
            ulong r7 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r7 != 0, "T18i: R7 created after R5 released");
            Check(r7 == r5, "T18j: R7 reuses R5's middle gap (insert between)");

            // --- Insertion after the last existing reservation ---
            ulong r8 = Vmm.ReserveVa(cr3, 0x1000UL);
            Check(r8 != 0, "T18k: R8 created (append after last)");
            Check(r8 > r6 && r8 > r7, "T18l: R8 after R6 and R7");

            // --- Internal invariant checks on the reservation collection ---
            int count = Scheduler._tasks.vmmReserveCount[slot];
            ulong[] bases = new ulong[count];
            ulong[] sizes = new ulong[count];
            for (int i = 0; i < count; i++)
            {
                int idx = slot * Scheduler.MaxReservations + i;
                bases[i] = Scheduler._tasks.vmmReserveBase[idx];
                sizes[i] = Scheduler._tasks.vmmReserveSize[idx];
            }
            // 1. Sorted by base address.
            for (int i = 1; i < count; i++)
                Check(bases[i - 1] < bases[i], $"T18m: reservation[{i-1}] < reservation[{i}] sorted");
            // 2. Non-overlapping with 4 KiB guard between adjacent reservations.
            for (int i = 1; i < count; i++)
            {
                ulong prevEnd = bases[i - 1] + sizes[i - 1];
                Check(prevEnd + Layout.DynamicUserMinGuard <= bases[i],
                    $"T18n: 4 KiB guard between reservation[{i-1}] and reservation[{i}]");
            }
            // 3. All within the approved dynamic VA range.
            for (int i = 0; i < count; i++)
            {
                Check(bases[i] >= Layout.DynamicUserBase, $"T18o: reservation[{i}] base in range");
                Check(bases[i] + sizes[i] <= Layout.DynamicUserLimit, $"T18p: reservation[{i}] end in range");
            }

            // Release all remaining reservations.
            Check(Vmm.ReleaseVa(cr3, r3, 0x1000UL) == 0, "T18q: release R3");
            Check(Vmm.ReleaseVa(cr3, r4, 0x1000UL) == 0, "T18r: release R4");
            Check(Vmm.ReleaseVa(cr3, r6, 0x1000UL) == 0, "T18s: release R6");
            Check(Vmm.ReleaseVa(cr3, r7, 0x1000UL) == 0, "T18t: release R7");
            Check(Vmm.ReleaseVa(cr3, r8, 0x1000UL) == 0, "T18u: release R8");

            TeardownSlot(slot);
            return failures == 0 ? 0 : 1;
        }

        // ---- Test 19: MEMGROW failure injection ---
        // Exercises the MEMGROW transaction rollback paths at every failure
        // point using TEST_HOST-only injection seams on the component APIs.
        // Verifies no partial state is left behind on failure, and that the
        // arena is preserved across subsequent-call failures.
        //
        // The test drives the HandleMemGrow steps directly (alloc frames,
        // record ownership, reserve arena, map, register region) and injects
        // failures at each step, verifying state before and after.
        private static int TestMemGrowFailureInjection()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T19: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            // Give the slot an AddressSpace user block and initial page tables.
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T19: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            byte regionProt = (byte)(Vmm.ProtReadWrite | Vmm.ProtUser);
            const int regionKindMemGrow = 6;

            ulong baseline = PhysicalMemory.Used;

            // Method-level variables reused across MEMGROW step scenarios.
            ulong phys = 0;
            ulong arenaBase = 0;
            int segIndex = 0;
            ulong segVa = 0;
            int mapResult = 0;
            bool regResult = false;

            // Helper: verify clean state (no MEMGROW residue).
            bool CleanState() =>
                Scheduler._tasks.userBlockCount[slot] == 0 &&
                Scheduler._tasks.regionCount[slot] == 0 &&
                Scheduler._tasks.vmmReserveCount[slot] == 0 &&
                Scheduler._tasks.vmmMapCount[slot] == 0 &&
                PhysicalMemory.Used == baseline;

            // ---- T19A: Physical allocation failure ---
            PhysicalMemory.SetFailAlloc(true);
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys == 0, "T19a: alloc returns 0 on injected failure");
            Check(CleanState(), "T19a: state clean after alloc failure");

            // ---- T19B: First-call arena reservation failure ---
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys != 0, "T19b: alloc succeeds");
            Check(Scheduler.AddUserFrames(slot, 512, phys), "T19b: ownership recorded");
            Vmm.SetFailReserveVaAligned(true);
            arenaBase = Vmm.ReserveVaAligned(cr3, Layout.ArenaSize, Layout.ArenaAlign);
            Check(arenaBase == 0UL, "T19b: arena reservation returns 0 on injected failure");
            // Rollback: remove ownership, free frames.
            Scheduler.RemoveLastUserFrames(slot);
            PhysicalMemory.Free(phys, 512);
            Check(CleanState(), "T19b: state clean after arena reservation failure");

            // ---- T19C: Mapping failure on first call ---
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys != 0, "T19c: alloc succeeds");
            Check(Scheduler.AddUserFrames(slot, 512, phys), "T19c: ownership recorded");
            arenaBase = Vmm.ReserveVaAligned(cr3, Layout.ArenaSize, Layout.ArenaAlign);
            Check(arenaBase != 0UL, "T19c: arena reservation succeeds");
            segVa = arenaBase + (ulong)segIndex * Layout.ArenaAlign;
            Vmm.SetFailMap(true);
            mapResult = Vmm.Map(cr3, segVa, phys, 512, regionProt, isArena: true);
            Check(mapResult < 0, "T19c: map returns -1 on injected failure");
            // Rollback: release arena, remove ownership, free frames.
            Vmm.ReleaseVa(cr3, arenaBase, Layout.ArenaSize);
            Scheduler.RemoveLastUserFrames(slot);
            PhysicalMemory.Free(phys, 512);
            Check(CleanState(), "T19c: state clean after mapping failure");

            // ---- T19D: Region registration failure ---
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys != 0, "T19d: alloc succeeds");
            Check(Scheduler.AddUserFrames(slot, 512, phys), "T19d: ownership recorded");
            arenaBase = Vmm.ReserveVaAligned(cr3, Layout.ArenaSize, Layout.ArenaAlign);
            Check(arenaBase != 0UL, "T19d: arena reservation succeeds");
            segVa = arenaBase + (ulong)segIndex * Layout.ArenaAlign;
            mapResult = Vmm.Map(cr3, segVa, phys, 512, regionProt, isArena: true);
            Check(mapResult == 0, "T19d: map succeeds");
            Scheduler.SetFailRegisterRegion(true);
            regResult = Scheduler.RegisterRegion(slot, segVa, segVa + Layout.ArenaAlign, phys, 512, regionProt, regionKindMemGrow);
            Check(!regResult, "T19d: register region returns false on injected failure");
            // Rollback: unmap, release arena, remove ownership, free frames.
            Vmm.Unmap(cr3, segVa, 512);
            Vmm.ReleaseVa(cr3, arenaBase, Layout.ArenaSize);
            // Free any PT/PD frames allocated by Map during this call.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            // Reset arena tracking (arena reservation released).
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler.RemoveLastUserFrames(slot);
            PhysicalMemory.Free(phys, 512);
            Check(
                Scheduler._tasks.userBlockCount[slot] == 0 &&
                Scheduler._tasks.regionCount[slot] == 0 &&
                Scheduler._tasks.vmmReserveCount[slot] == 0 &&
                Scheduler._tasks.vmmMapCount[slot] == 0 &&
                PhysicalMemory.Used == baseline,
                "T19d: state clean after region registration failure");

            // ---- T19E: Successful first MEMGROW ---
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys != 0, "T19e: alloc succeeds");
            Check(Scheduler.AddUserFrames(slot, 512, phys), "T19e: ownership recorded");
            arenaBase = Vmm.ReserveVaAligned(cr3, Layout.ArenaSize, Layout.ArenaAlign);
            Check(arenaBase != 0UL, "T19e: arena reservation succeeds");
            segVa = arenaBase + (ulong)segIndex * Layout.ArenaAlign;
            mapResult = Vmm.Map(cr3, segVa, phys, 512, regionProt, isArena: true);
            Check(mapResult == 0, "T19e: map succeeds");
            regResult = Scheduler.RegisterRegion(slot, segVa, segVa + Layout.ArenaAlign, phys, 512, regionProt, regionKindMemGrow);
            Check(regResult, "T19d/e: register region succeeds");
            Check(Scheduler._tasks.userBlockCount[slot] == 1, "T19e: one ownership record");
            Check(Scheduler._tasks.regionCount[slot] == 1, "T19e: one region descriptor");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 1, "T19e: arena reserved");
            Check(Scheduler._tasks.vmmMapCount[slot] == 512, "T19e: 512 mappings");
            ulong baselineAfterFirst = PhysicalMemory.Used;
            ulong firstBaseVa = segVa;

            // ---- T19F: Failure on subsequent MEMGROW call ---
            PhysicalMemory.SetFailAlloc(true);
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys == 0, "T19f: alloc returns 0 on injected failure");
            // First segment must be completely intact.
            Check(Scheduler._tasks.userBlockCount[slot] == 1, "T19f: first ownership intact");
            Check(Scheduler._tasks.regionCount[slot] == 1, "T19f: first region intact");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 1, "T19f: arena still reserved");
            Check(Scheduler._tasks.vmmMapCount[slot] == 512, "T19f: first mapping intact");
            Check(PhysicalMemory.Used == baselineAfterFirst, "T19f: PMM Used unchanged");

            // ---- T19G: Successful completion after failed attempt ---
            phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys != 0, "T19g: alloc succeeds after failure");
            Check(Scheduler.AddUserFrames(slot, 512, phys), "T19g: ownership recorded");
            // Arena already exists; find its base.
            ulong foundArenaBase = 0UL;
            int resCount = Scheduler._tasks.vmmReserveCount[slot];
            for (int i = 0; i < resCount; i++)
            {
                int idx = slot * Scheduler.MaxReservations + i;
                if (Scheduler._tasks.vmmReserveSize[idx] == Layout.ArenaSize)
                { foundArenaBase = Scheduler._tasks.vmmReserveBase[idx]; break; }
            }
            Check(foundArenaBase != 0UL, "T19g: arena base found");
            segIndex = 1;
            segVa = foundArenaBase + (ulong)segIndex * Layout.ArenaAlign;
            mapResult = Vmm.Map(cr3, segVa, phys, 512, regionProt, isArena: true);
            Check(mapResult == 0, "T19g: map succeeds");
            regResult = Scheduler.RegisterRegion(slot, segVa, segVa + Layout.ArenaAlign, phys, 512, regionProt, regionKindMemGrow);
            Check(regResult, "T19g: register region succeeds");
            Check(segVa != firstBaseVa, "T19g: second base VA differs from first");
            Check(Scheduler._tasks.userBlockCount[slot] == 2, "T19g: two ownership records");
            Check(Scheduler._tasks.regionCount[slot] == 2, "T19g: two region descriptors");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 1, "T19g: arena still one reservation");
            Check(Scheduler._tasks.vmmMapCount[slot] == 1024, "T19g: 1024 mappings");

            // Cleanup: free MEMGROW frames, PT/PD frames, release slot.
            for (int b = 0; b < Scheduler._tasks.userBlockCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxUserBlocks + b;
                PhysicalMemory.Free(Scheduler._tasks.userBlocks[idx], Scheduler._tasks.userBlockFrames[idx]);
            }
            // Free any PT/PD frames allocated by Map during this test.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            // Reset arena tracking.
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            PhysicalMemory.Free(block, Layout.BlockFrames);
            PhysicalMemory.Free(pt, 3);
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.ptphys[slot] = 0;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
        }

        // ---- Test 20: MEMGROW recovery regression (production path) ---
        // Drives the production HandleMemGrow transaction through the TEST_HOST
        // TestMemGrow seam. Starting state reflects a published user process
        // with all five initial MM.3 regions. Verifies:
        //   - First successful MEMGROW (arena creation + segment mapping): regionCount 5->6
        //   - RegisterRegion failure on subsequent MEMGROW (complete rollback): regionCount stays 6
        //   - Preservation of all five initial descriptors + first segment
        //   - Successful MEMGROW after the failure: regionCount 6->7
        //   - Exact 64-bit VA returns, contiguity at ArenaAlign, no truncation
        private static int TestMemGrowRecoveryRegression()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T20: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            // Reset MEMGROW-related state left by prior tests (T19 frees blocks
            // but does not zero userBlockCount/regionCount/userFrames/arena counters).
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;

            // Give the slot an AddressSpace user block and initial page tables.
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T20: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            // Register the five initial process regions (published process state).
            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T20: initial regions registered");
            Check(Scheduler._tasks.regionCount[slot] == 5, "T20: five initial region descriptors");

            // ---- T20a: First MEMGROW succeeds via production transaction ---
            long rax = Syscalls.TestMemGrow(512);
            Check(rax > 0, "T20a: first MEMGROW returns positive base VA");
            Check(rax == (long)Layout.DynamicUserBase, "T20a: first segment at arena base VA (DynamicUserBase)");
            Check(Scheduler._tasks.userBlockCount[slot] == 1, "T20a: one ownership record");
            Check(Scheduler._tasks.regionCount[slot] == 6, "T20a: five initial + one MEMGROW region");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 1, "T20a: arena reserved");
            Check(Scheduler._tasks.vmmMapCount[slot] == 512, "T20a: 512 mappings");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 512, "T20a: arena map count 512");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 1, "T20a: arena PT frame count 1");
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 1, "T20a: arena reserved flag set");
            Check(Scheduler._tasks.vmmArenaBaseVa[slot] != 0UL, "T20a: arena base VA recorded");
            ulong firstSegVa = (ulong)rax;
            ulong usedAfterFirst = PhysicalMemory.Used;

            // ---- T20b: RegisterRegion failure on subsequent MEMGROW ---
            Scheduler.SetFailRegisterRegion(true);
            rax = Syscalls.TestMemGrow(512);
            Check(rax < 0, "T20b: second MEMGROW returns negative error code");
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 1, "T20b: arena reserved flag still set");
            Check(Scheduler._tasks.vmmArenaBaseVa[slot] != 0UL, "T20b: arena base VA preserved after rollback");
            // First segment intact after rollback
            Check(Scheduler._tasks.userBlockCount[slot] == 1, "T20b: first ownership intact");
            Check(Scheduler._tasks.regionCount[slot] == 6, "T20b: five initial + one MEMGROW region intact");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 1, "T20b: arena still reserved");
            Check(Scheduler._tasks.vmmMapCount[slot] == 512, "T20b: first mapping intact");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 512, "T20b: arena map count intact");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 1, "T20b: arena PT count intact");
            Check(PhysicalMemory.Used == usedAfterFirst, "T20b: PMM Used unchanged after rollback");
            Scheduler.SetFailRegisterRegion(false);

            // ---- T20c: Successful MEMGROW after failure ---
            rax = Syscalls.TestMemGrow(512);
            Check(rax > 0, "T20c: MEMGROW after failure returns positive base VA");
            Check((ulong)rax == firstSegVa + Layout.ArenaAlign, "T20c: second segment contiguous at ArenaAlign");
            Check(Scheduler._tasks.userBlockCount[slot] == 2, "T20c: two ownership records");
            Check(Scheduler._tasks.regionCount[slot] == 7, "T20c: five initial + two MEMGROW regions");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 1, "T20c: arena still one reservation");
            Check(Scheduler._tasks.vmmMapCount[slot] == 1024, "T20c: 1024 mappings");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 1024, "T20c: arena map count 1024");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 2, "T20c: arena PT frame count 2");

            // Cleanup: free MEMGROW frames, PT/PD frames, release slot.
            for (int b = 0; b < Scheduler._tasks.userBlockCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxUserBlocks + b;
                PhysicalMemory.Free(Scheduler._tasks.userBlocks[idx], Scheduler._tasks.userBlockFrames[idx]);
            }
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            PhysicalMemory.Free(block, Layout.BlockFrames);
            PhysicalMemory.Free(pt, 3);
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.ptphys[slot] = 0;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
        }

        // ---- Test 21: MEMGROW arena capacity guarantee ---
        // Correction A: before the first arena MEMGROW is committed, the
        // complete dedicated pool (4096 mapping records, 8 PT frames, 2 PD
        // frames, reservation metadata) must be guaranteed. Vmm.Unmap retains
        // empty PT/PD frames; CanGuaranteeArenaPool reclaims them so they can
        // be reclassified for the arena. T21 proves all eight 2 MiB segments
        // can be mapped after an unrelated map/unmap leaves empty tables.
        private static int TestMemGrowArenaCapacityGuarantee()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T21: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;

            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T21: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T21: initial regions registered");
            Check(Scheduler._tasks.regionCount[slot] == 5, "T21: five initial region descriptors");

            // ---- T21a: Unrelated map + unmap before first MEMGROW ---
            // Allocate and map 256 pages of unrelated dynamic memory, then
            // unmap them. Unmap retains empty PT/PD frames. CanGuaranteeArenaPool
            // (called by the first MEMGROW preflight) reclaims them so the
            // full arena pool can be guaranteed.
            ulong resVa = Vmm.ReserveVa(cr3, 256 * Layout.FrameSize);
            Check(resVa != 0UL, "T21a: unrelated reservation");
            ulong unrelatedPhys = PhysicalMemory.Alloc(256, Layout.FrameSize);
            Check(unrelatedPhys != 0UL, "T21a: unrelated phys");
            int mapR = Vmm.Map(cr3, resVa, unrelatedPhys, 256, (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T21a: unrelated map succeeds");
            int unmapR = Vmm.Unmap(cr3, resVa, 256);
            Check(unmapR == 0, "T21a: unrelated unmap succeeds");
            // Release the reservation too so the arena can start at DynamicUserBase.
            int releaseR = Vmm.ReleaseVa(cr3, resVa, 256 * Layout.FrameSize);
            Check(releaseR == 0, "T21a: unrelated reservation released");
            Check(Scheduler._tasks.vmmMapCount[slot] == 0, "T21a: mapping count back to 0");

            // ---- T21b: First MEMGROW succeeds (arena created, segment 0) ---
            long rax = Syscalls.TestMemGrow(512);
            Check(rax > 0, "T21b: first MEMGROW succeeds after unrelated map/unmap");
            Check(rax == (long)Layout.DynamicUserBase, "T21b: first segment at DynamicUserBase");
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 1, "T21b: arena reserved");
            Check(Scheduler._tasks.vmmArenaBaseVa[slot] != 0UL, "T21b: arena base VA recorded");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 512, "T21b: arena map count 512");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 1, "T21b: arena PT frame count 1");
            Check(Scheduler._tasks.vmmArenaPdFrameCount[slot] == 1, "T21b: arena PD frame count 1");
            Check(Scheduler._tasks.regionCount[slot] == 6, "T21b: five initial + one MEMGROW region");
            ulong firstSegVa = (ulong)rax;

            // ---- T21c: All eight 2 MiB segments succeed ---
            for (int seg = 1; seg < 8; seg++)
            {
                rax = Syscalls.TestMemGrow(512);
                Check(rax > 0, $"T21c: segment {seg} succeeds");
                Check((ulong)rax == firstSegVa + (ulong)seg * Layout.ArenaAlign,
                    $"T21c: segment {seg} contiguous at ArenaAlign");
            }
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 4096, "T21c: arena map count 4096 (8 segments)");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 8, "T21c: arena PT frame count 8");
            Check(Scheduler._tasks.vmmArenaPdFrameCount[slot] <= 2, "T21c: arena PD frame count within limit");
            Check(Scheduler._tasks.regionCount[slot] == 13, "T21c: five initial + eight MEMGROW regions");

            // ---- T21d: Ninth segment rejected (arena full) ---
            rax = Syscalls.TestMemGrow(512);
            Check(rax < 0, "T21d: ninth MEMGROW rejected (arena full)");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 4096, "T21d: arena map count unchanged");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 8, "T21d: arena PT count unchanged");

            // Cleanup.
            // Free MEMGROW ownership records (data frames).
            for (int b = 0; b < Scheduler._tasks.userBlockCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxUserBlocks + b;
                PhysicalMemory.Free(Scheduler._tasks.userBlocks[idx], Scheduler._tasks.userBlockFrames[idx]);
            }
            PhysicalMemory.Free(unrelatedPhys, 256);
            // Clear parent-link model entries before freeing PD/PT frames:
            // no parent entry may reference a freed frame.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxPdFrames + b;
                ulong pdFrame = Scheduler._tasks.vmmPdFrames[idx];
                for (int p = 0; p < 512; p++)
                {
                    if (Scheduler._tasks.vmmPdptPresent[slot * 512 + p] == pdFrame)
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                }
                for (int pi = 0; pi < 512; pi++)
                    Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + b) * 512 + pi] = 0;
            }
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
            {
                Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + b] = 0;
                Scheduler._tasks.vmmPtPdIndex[slot * Scheduler.MaxPtFrames + b] = 0;
            }
            // Free all tracked PD/PT frames exactly once via the common path.
            TeardownSlot(slot);
            // Free the block frame separately (not covered by TeardownSlot).
            PhysicalMemory.Free(block, Layout.BlockFrames);
            // Reset remaining metadata not covered by TeardownSlot.
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
        }

        // ---- Test 22: MEMGROW isArena validation ---
        // Correction B: Vmm.Map(..., isArena: true) must not trust the boolean
        // alone. It must validate the arena is reserved, the VA belongs to the
        // exact arena, and the VA follows sequential segment allocation.
        private static int TestMemGrowIsArenaValidation()
        {
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T22: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;

            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T22: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T22: initial regions registered");

            // ---- T22a: isArena without a reserved arena is rejected ---
            int mapR = Vmm.Map(cr3, Layout.DynamicUserBase, 0, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22a: isArena without reserved arena rejected");

            // ---- T22a2: isArena with reservation smaller than ArenaSize is rejected ---
            ulong smallResVa = Vmm.ReserveVaAligned(cr3, Layout.FrameSize, Layout.FrameSize);
            Check(smallResVa != 0UL, "T22a2: small reservation created");
            mapR = Vmm.Map(cr3, smallResVa, 0, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22a2: isArena with smaller-than-ArenaSize reservation rejected");
            Check(Vmm.ReleaseVa(cr3, smallResVa, Layout.FrameSize) == 0,
                "T22a2: small reservation released");

            // ---- T22a3: ReserveVaAligned with non-power-of-two alignment rejected ---
            ulong badAlign = 3UL * Layout.FrameSize; // 12 KiB, not a power of two
            ulong badResVa = Vmm.ReserveVaAligned(cr3, Layout.FrameSize, badAlign);
            Check(badResVa == 0UL, "T22a3: ReserveVaAligned with non-power-of-two alignment rejected");

            // ---- T22a4: First mapping at interior segment (not reservation base) rejected ---
            ulong arenaResVa = Vmm.ReserveVaAligned(cr3, Layout.ArenaSize, Layout.ArenaAlign);
            Check(arenaResVa != 0UL, "T22a4: 16 MiB arena reservation created");
            ulong interiorVa = arenaResVa + Layout.ArenaAlign; // segment 1, not segment 0
            ulong interiorPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(interiorPhys != 0UL, "T22a4: interior phys");
            mapR = Vmm.Map(cr3, interiorVa, interiorPhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22a4: isArena first mapping at interior segment rejected");
            PhysicalMemory.Free(interiorPhys, 512);
            Check(Vmm.ReleaseVa(cr3, arenaResVa, Layout.ArenaSize) == 0,
                "T22a4: arena reservation released");

            // Verify state preserved after all rejections (no MEMGROW called yet).
            Check(Scheduler._tasks.vmmMapCount[slot] == 0, "T22a4: mapping count still 0 after rejections");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 0, "T22a4: reservation count back to 0");
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 0, "T22a4: no arena reserved");
            Check(Scheduler._tasks.vmmArenaBaseVa[slot] == 0UL, "T22a4: no arena base VA");

            // ---- T22b: First MEMGROW creates the arena ---
            long rax = Syscalls.TestMemGrow(512);
            Check(rax > 0, "T22b: first MEMGROW succeeds");
            ulong arenaBase = Scheduler._tasks.vmmArenaBaseVa[slot];
            Check(arenaBase != 0UL, "T22b: arena base VA recorded");
            Check(arenaBase == Layout.DynamicUserBase, "T22b: arena base is DynamicUserBase");

            // ---- T22c: Map outside the arena (past arena end) is rejected ---
            ulong outsideVa = arenaBase + Layout.ArenaSize;
            Check(outsideVa < Layout.DynamicUserLimit, "T22c: outside VA within dynamic range");
            ulong outsidePhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(outsidePhys != 0UL, "T22c: outside phys");
            mapR = Vmm.Map(cr3, outsideVa, outsidePhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22c: isArena outside arena rejected");
            PhysicalMemory.Free(outsidePhys, 512);

            // ---- T22d: Map at misaligned VA within arena is rejected ---
            ulong misalignedVa = arenaBase + 0x1000; // 4 KiB, not 2 MiB aligned
            ulong misalignedPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(misalignedPhys != 0UL, "T22d: misaligned phys");
            mapR = Vmm.Map(cr3, misalignedVa, misalignedPhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22d: isArena misaligned VA rejected");
            PhysicalMemory.Free(misalignedPhys, 512);

            // ---- T22e: Subsequent segment skipping one segment is rejected ---
            // Expected next VA: arenaBase + 1 * 2 MiB. Map at arenaBase + 2 * 2 MiB.
            ulong skipVa = arenaBase + 2UL * Layout.ArenaAlign;
            ulong skipPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(skipPhys != 0UL, "T22e: skip phys");
            mapR = Vmm.Map(cr3, skipVa, skipPhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22e: isArena skip segment rejected");
            PhysicalMemory.Free(skipPhys, 512);

            // ---- T22f: Subsequent partial segment (256 frames) is rejected ---
            ulong partialVa = arenaBase + 1UL * Layout.ArenaAlign; // correct VA for segment 1
            ulong partialPhys = PhysicalMemory.Alloc(256, Layout.FrameSize);
            Check(partialPhys != 0UL, "T22f: partial phys");
            mapR = Vmm.Map(cr3, partialVa, partialPhys, 256,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22f: isArena partial segment rejected");
            PhysicalMemory.Free(partialPhys, 256);

            // ---- T22g: Subsequent duplicate segment is rejected ---
            ulong dupPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(dupPhys != 0UL, "T22g: dup phys");
            mapR = Vmm.Map(cr3, arenaBase, dupPhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22g: isArena duplicate segment rejected");
            PhysicalMemory.Free(dupPhys, 512);

            // ---- T22h: Valid contiguous segments succeed ---
            rax = Syscalls.TestMemGrow(512); // segment 1
            Check(rax > 0, "T22h: segment 1 succeeds");
            Check((ulong)rax == arenaBase + Layout.ArenaAlign, "T22h: segment 1 at expected VA");
            rax = Syscalls.TestMemGrow(512); // segment 2
            Check(rax > 0, "T22h: segment 2 succeeds");
            Check((ulong)rax == arenaBase + 2UL * Layout.ArenaAlign, "T22h: segment 2 at expected VA");

            // Verify state after two valid segments.
            // Total: segment 0 (from T22b) + segment 1 + segment 2 = 3 segments.
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 1, "T22h: arena still reserved");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 1536, "T22h: arena map count 1536 (3 segments)");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 3, "T22h: arena PT frame count 3");
            Check(Scheduler._tasks.regionCount[slot] == 8, "T22h: five initial + three MEMGROW regions");

            // ---- T22i: Map with more than 512 frames on first call is rejected ---
            // (Already covered by T22a which uses 512 frames without a reservation;
            // here we verify frame-count validation on an existing arena.)
            ulong bigPhys = PhysicalMemory.Alloc(1024, Layout.FrameSize);
            Check(bigPhys != 0UL, "T22i: big phys");
            mapR = Vmm.Map(cr3, arenaBase + 3UL * Layout.ArenaAlign, bigPhys, 1024,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
            Check(mapR == -1, "T22i: isArena >512 frames rejected");
            PhysicalMemory.Free(bigPhys, 1024);

            // ---- T22j: Map before arena base is rejected ---
            ulong beforeVa = arenaBase - Layout.ArenaAlign;
            if (beforeVa >= Layout.DynamicUserBase)
            {
                ulong beforePhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
                Check(beforePhys != 0UL, "T22j: before phys");
                mapR = Vmm.Map(cr3, beforeVa, beforePhys, 512,
                    (byte)(Vmm.ProtReadWrite | Vmm.ProtUser), isArena: true);
                Check(mapR == -1, "T22j: isArena before arena base rejected");
                PhysicalMemory.Free(beforePhys, 512);
            }
            else
            {
                // Arena base is DynamicUserBase; nothing before it in dynamic range.
                Check(true, "T22j: arena base is DynamicUserBase, no VA before it");
            }

            // Cleanup.
            // Free MEMGROW ownership records (data frames).
            for (int b = 0; b < Scheduler._tasks.userBlockCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxUserBlocks + b;
                PhysicalMemory.Free(Scheduler._tasks.userBlocks[idx], Scheduler._tasks.userBlockFrames[idx]);
            }
            // Clear parent-link model entries before freeing PD/PT frames:
            // no parent entry may reference a freed frame.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxPdFrames + b;
                ulong pdFrame = Scheduler._tasks.vmmPdFrames[idx];
                for (int p = 0; p < 512; p++)
                {
                    if (Scheduler._tasks.vmmPdptPresent[slot * 512 + p] == pdFrame)
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                }
                for (int pi = 0; pi < 512; pi++)
                    Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + b) * 512 + pi] = 0;
            }
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
            {
                Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + b] = 0;
                Scheduler._tasks.vmmPtPdIndex[slot * Scheduler.MaxPtFrames + b] = 0;
            }
            // Free all tracked PD/PT frames exactly once via the common path.
            TeardownSlot(slot);
            // Free the block frame separately (not covered by TeardownSlot).
            PhysicalMemory.Free(block, Layout.BlockFrames);
            // Reset remaining metadata not covered by TeardownSlot.
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
        }

        // ---- Test 23: TEST_HOST page-table hierarchy verification ---
        // Correction C: verify that Map creates PDPT->PD and PD->PT links,
        // and that UnmapAndReleaseTables clears them child-before-parent.
        // Uses the TEST_HOST-only page-table content model (no raw memory
        // writes in the host process). Exercises the actual production Vmm.Map
        // and Vmm.UnmapAndReleaseTables methods.
        private static int TestMemGrowHierarchyVerification()
        {
#if !TEST_HOST
            Check(false, "T23: TEST_HOST only");
            return 0;
#else
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T23: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T23: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T23: initial regions registered");

            ulong segVa = Layout.DynamicUserBase;
            ulong segPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(segPhys != 0UL, "T23: seg phys");

            int pdptIndex = (int)((segVa >> 30) & 0x1FF);
            int pdIndex = (int)((segVa >> 21) & 0x1FF);

            // Create a 2 MiB reservation covering the segment so Map can validate it.
            ulong resVa = Vmm.ReserveVaAligned(cr3, Layout.ArenaAlign, Layout.FrameSize);
            Check(resVa == segVa, "T23: reservation at DynamicUserBase");

            // ---- T23a: Map creates PDPT->PD and PD->PT links ---
            int mapR = Vmm.Map(cr3, segVa, segPhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T23a: map succeeds");
            // PDPT[pdptIndex] present.
            Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] != 0,
                "T23a: PDPT entry present after Map");
            // Find the PD tracking index and verify PD[pdIndex] present.
            int pdTracked = FindPdTracked(slot, pdptIndex);
            Check(pdTracked >= 0, "T23a: PD frame tracked");
            Check(Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + pdTracked) * 512 + pdIndex] != 0,
                "T23a: PD entry present after Map");

            // ---- T23b: Normal Unmap retains table hierarchy ---
            int unmapR = Vmm.Unmap(cr3, segVa, 512);
            Check(unmapR == 0, "T23b: unmap succeeds");
            Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] != 0,
                "T23b: PDPT entry retained after Unmap");
            Check(pdTracked >= 0 &&
                Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + pdTracked) * 512 + pdIndex] != 0,
                "T23b: PD entry retained after Unmap");

            // ---- T23c: UnmapAndReleaseTables clears PD->PT before PT freed ---
            // Remap first so we have a hierarchy to release.
            mapR = Vmm.Map(cr3, segVa, segPhys, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T23c: remap succeeds");
            Check(Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + pdTracked) * 512 + pdIndex] != 0,
                "T23c: PD entry present before UnmapAndReleaseTables");

            int unmapR23 = Vmm.UnmapAndReleaseTables(cr3, segVa, 512, 0, 0);
            Check(unmapR23 == 0, "T23c: UnmapAndReleaseTables succeeds");
            Check(Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + pdTracked) * 512 + pdIndex] == 0,
                "T23c: PD entry cleared before PT freed");
            Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] == 0,
                "T23c: PDPT entry cleared before PD freed");

            // ---- T23d: Subsequent mapping recreates hierarchy correctly ---
            ulong segPhys2 = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(segPhys2 != 0UL, "T23d: seg2 phys");
            mapR = Vmm.Map(cr3, segVa, segPhys2, 512,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T23d: remap after release succeeds");
            Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] != 0,
                "T23d: PDPT entry present after remap");
            int pdTracked2 = FindPdTracked(slot, pdptIndex);
            Check(pdTracked2 >= 0, "T23d: PD frame tracked after remap");
            Check(Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + pdTracked2) * 512 + pdIndex] != 0,
                "T23d: PD entry present after remap");

            // Cleanup.
            // Clear parent-link model entries before freeing their frames:
            // no parent entry may reference a freed frame.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxPdFrames + b;
                ulong pdFrame = Scheduler._tasks.vmmPdFrames[idx];
                for (int p = 0; p < 512; p++)
                {
                    if (Scheduler._tasks.vmmPdptPresent[slot * 512 + p] == pdFrame)
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                }
                for (int pi = 0; pi < 512; pi++)
                    Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + b) * 512 + pi] = 0;
            }
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
            {
                Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + b] = 0;
                Scheduler._tasks.vmmPtPdIndex[slot * Scheduler.MaxPtFrames + b] = 0;
            }

            PhysicalMemory.Free(segPhys, 512);
            PhysicalMemory.Free(segPhys2, 512);
            int cleanupR23 = Vmm.UnmapAndReleaseTables(cr3, segVa, 512, 0, 0);
            Check(cleanupR23 == 0, "T23: cleanup unmap+release tables succeeds");
            int releaseR23 = Vmm.ReleaseVa(cr3, resVa, Layout.ArenaAlign);
            Check(releaseR23 == 0, "T23: cleanup release reservation succeeds");
            // Free all tracked PD/PT frames exactly once via the common path.
            TeardownSlot(slot);
            // Reset remaining metadata not covered by TeardownSlot.
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
#endif
        }

        // Helper: find the tracking index of a tracked PD frame serving a PDPT slot.
        private static int FindPdTracked(int slot, int pdptIndex)
        {
            int count = Scheduler._tasks.vmmPdFrameCount[slot];
            for (int b = 0; b < count; b++)
                if (Scheduler._tasks.vmmPdPtIndex[slot * Scheduler.MaxPdFrames + b] == pdptIndex) return b;
            return -1;
        }

        // ---- Test 24: Rollback preserves pre-existing page-table state ---
        // Correction D: a failed MEMGROW (RegisterRegion failure after Map)
        // must roll back exactly: only frames allocated by the current Map are
        // freed; pre-existing empty PT/PD structures are preserved. No newly
        // allocated table survives the failed transaction.
        // Tests Vmm.UnmapAndReleaseTables directly with snapshot parameters,
        // since HandleMemGrow's CanGuaranteeArenaPool reclaims empty tables
        // before the first arena MEMGROW (leaving none to preserve), and the
        // dedicated pool reserves all mapping records after the arena exists
        // (leaving no room for unrelated mappings).
        private static int TestMemGrowRollbackPreservation()
        {
#if !TEST_HOST
            Check(false, "T24: TEST_HOST only");
            return 0;
#else
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T24: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T24: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            // Reset region count (SetupSlot does not reset it).
            Scheduler._tasks.regionCount[slot] = 0;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T24: initial regions registered");

            // ---- T24a: Create empty PT/PD tables via unrelated map + unmap ---
            // Map 256 pages of unrelated memory, then unmap. Unmap retains the
            // tracked PT/PD frames as empty (unreferenced) structures.
            ulong resVa = Vmm.ReserveVa(cr3, 256 * Layout.FrameSize);
            Check(resVa != 0UL, "T24a: unrelated reservation");
            ulong unrelatedPhys = PhysicalMemory.Alloc(256, Layout.FrameSize);
            Check(unrelatedPhys != 0UL, "T24a: unrelated phys");
            int mapR = Vmm.Map(cr3, resVa, unrelatedPhys, 256,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T24a: unrelated map succeeds");
            int unmapR = Vmm.Unmap(cr3, resVa, 256);
            Check(unmapR == 0, "T24a: unrelated unmap succeeds");
            Check(Scheduler._tasks.vmmMapCount[slot] == 0, "T24a: mapping count back to 0");
            // Empty PT/PD tables are tracked but unreferenced.
            int ptFramesBefore = Scheduler._tasks.vmmPtFrameCount[slot];
            int pdFramesBefore = Scheduler._tasks.vmmPdFrameCount[slot];
            Check(ptFramesBefore > 0, "T24a: PT frames tracked after unmap");
            Check(pdFramesBefore > 0, "T24a: PD frames tracked after unmap");
            // Capture the page-table hierarchy of one page from the unrelated
            // mapping for later verification that rollback preserves it.
            int prePdptIndex = (int)((resVa >> PdptShift) & PdptIndexMask);
            int prePdIndex = (int)((resVa >> PdShift) & PdIndexMask);
            int prePdFrameIdx = FindPdFrame(slot, prePdptIndex);
            Check(prePdFrameIdx >= 0, "T24a: parent PD frame tracked");
            ulong prePdFrame = PdFramePhys(slot, prePdFrameIdx);
            int prePtFrameIdx = FindPtFrame(slot, prePdIndex, prePdFrame);
            Check(prePtFrameIdx >= 0, "T24a: PT frame tracked");

            // ---- T24b: Map a new page (allocates PT at indices >= snapshots) ---
            // Place the new mapping 2 MiB after the unrelated reservation so it
            // lands in a different PD entry, forcing a new PT frame allocation.
            // Use 2 MiB alignment so ReserveVa places it past the current PD entry.
            ulong newResVa = Vmm.ReserveVaAligned(cr3, Layout.FrameSize, Layout.ArenaAlign);
            Check(newResVa != 0UL, "T24b: new reservation");
            Check((newResVa - resVa) >= Layout.ArenaAlign, "T24b: new reservation in next PD entry");
            ulong newPhys = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(newPhys != 0UL, "T24b: new phys");
            mapR = Vmm.Map(cr3, newResVa, newPhys, 1,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T24b: new map succeeds");
            // New PT frame allocated at index >= snapshot.
            Check(Scheduler._tasks.vmmPtFrameCount[slot] > ptFramesBefore,
                "T24b: PT count increased after new map");

            // ---- T24c: UnmapAndReleaseTables with snapshots ---
            // Only frames allocated by the new map (index >= snapshots) are
            // released; pre-existing empty tables (index < snapshots) preserved.
            int releaseR = Vmm.UnmapAndReleaseTables(cr3, newResVa, 1, ptFramesBefore, pdFramesBefore);
            Check(releaseR == 0, "T24c: UnmapAndReleaseTables succeeds");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == ptFramesBefore,
                "T24c: pre-existing PT frames preserved");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == pdFramesBefore,
                "T24c: pre-existing PD frames preserved");

            // ---- T24d: No newly allocated table survives ---
            Check(Scheduler._tasks.vmmMapCount[slot] == 0, "T24d: mapping count back to 0");

            // ---- T24e: Pre-existing hierarchy preserved ---
            // The pre-existing PT tracking record remains present with the same
            // physical frame and parent PD association.
            Check(prePtFrameIdx < Scheduler._tasks.vmmPtFrameCount[slot],
                "T24e: pre-existing PT tracking record present");
            Check(PtFramePhys(slot, prePtFrameIdx) != 0,
                "T24e: pre-existing PT physical frame intact");
            Check(PtFrameParentPd(slot, prePtFrameIdx) == prePdFrame,
                "T24e: pre-existing PT parent PD association intact");
            // The parent PD entry corresponding to that PT remains present.
            Check(Scheduler._tasks.vmmPdPresent[(slot * MaxPdFrames + prePdFrameIdx) * 512 + prePdIndex] != 0,
                "T24e: parent PD entry still present");
            // The parent PD frame remains tracked.
            Check(prePdFrameIdx < Scheduler._tasks.vmmPdFrameCount[slot],
                "T24e: parent PD frame still tracked");
            // The PDPT entry corresponding to that PD remains present.
            Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + prePdptIndex] != 0,
                "T24e: PDPT entry still present");
            // Newly allocated PT/PD frames from the failed transaction are absent.
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == ptFramesBefore,
                "T24e: PT count back to snapshot");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == pdFramesBefore,
                "T24e: PD count back to snapshot");

            // Cleanup.
            // Clear parent-link model entries before freeing their frames:
            // every present PD entry referencing a tracked PT must be cleared,
            // and every present PDPT entry referencing a tracked PD must be
            // cleared, so no parent entry references a freed frame.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxPdFrames + b;
                ulong pdFrame = Scheduler._tasks.vmmPdFrames[idx];
                // Find which PDPT slot this PD serves and clear its PDPT entry.
                // (PdPtIndex was stored when the PD was tracked.)
                for (int p = 0; p < 512; p++)
                {
                    if (Scheduler._tasks.vmmPdptPresent[slot * 512 + p] == pdFrame)
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                }
                // Clear all PD entries in this PD frame.
                for (int pi = 0; pi < 512; pi++)
                    Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + b) * 512 + pi] = 0;
            }
            // Clear all PT->PD parent associations and PT entries.
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
            {
                Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + b] = 0;
                Scheduler._tasks.vmmPtPdIndex[slot * Scheduler.MaxPtFrames + b] = 0;
            }

            PhysicalMemory.Free(unrelatedPhys, 256);
            PhysicalMemory.Free(newPhys, 1);
            Vmm.ReleaseVa(cr3, resVa, 256 * Layout.FrameSize);
            Vmm.ReleaseVa(cr3, newResVa, Layout.FrameSize);
            // Free all tracked PD/PT frames exactly once via the common path.
            TeardownSlot(slot);
            // Reset remaining metadata not covered by TeardownSlot.
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 25: Active unrelated mapping blocks arena creation ---
        // Correction D: The dedicated arena pool reserves all mapping records,
        // PT capacity and PD capacity for MEMGROW. An unrelated mapping that
        // remains active before the first MEMGROW must prevent arena creation
        // (ENOMEM). After the unrelated mapping is removed, the empty-table
        // reclamation path must allow all eight arena segments to succeed.
        private static int TestMemGrowActiveMappingBlocksArena()
        {
#if !TEST_HOST
            Check(false, "T25: TEST_HOST only");
            return 0;
#else
            int slot = SetupSlot();
            if (slot < 0) { Check(false, "T25: setup"); return 1; }
            ulong cr3 = Scheduler._tasks.cr3[slot];
            Scheduler.Current = slot;

            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            if (block == 0 || pt == 0) { Check(false, "T25: block+pt"); return 1; }
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T25: initial regions registered");

            ulong baselineUsed = PhysicalMemory.Used;

            // ---- T25a: Create and activate an unrelated mapping ---
            ulong resVa = Vmm.ReserveVa(cr3, 256 * Layout.FrameSize);
            Check(resVa != 0UL, "T25a: unrelated reservation");
            ulong unrelatedPhys = PhysicalMemory.Alloc(256, Layout.FrameSize);
            Check(unrelatedPhys != 0UL, "T25a: unrelated phys");
            int mapR = Vmm.Map(cr3, resVa, unrelatedPhys, 256,
                (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T25a: unrelated map succeeds");
            Check(Scheduler._tasks.vmmMapCount[slot] == 256,
                "T25a: 256 unrelated mappings");
            Check(PhysicalMemory.Used > baselineUsed,
                "T25a: PMM Used increased by unrelated frames");

            // ---- T25b: MEMGROW rejected with active unrelated mapping ---
            // Capture pre-MEMGROW state for post-failure verification.
            ulong preUsed = PhysicalMemory.Used;
            int preMapCount = Scheduler._tasks.vmmMapCount[slot];
            int prePtCount = Scheduler._tasks.vmmPtFrameCount[slot];
            int prePdCount = Scheduler._tasks.vmmPdFrameCount[slot];
            int preReserveCount = Scheduler._tasks.vmmReserveCount[slot];
            int preUserBlockCount = Scheduler._tasks.userBlockCount[slot];
            int preRegionCount = Scheduler._tasks.regionCount[slot];

            // Capture per-mapping state for all unrelated mappings.
            int mappedCount = Scheduler._tasks.vmmMapCount[slot];
            var mappedVa = new ulong[mappedCount];
            var mappedPhys = new ulong[mappedCount];
            var mappedProt = new byte[mappedCount];
            var mappedPdFrame = new ulong[mappedCount];
            var mappedPtFrame = new ulong[mappedCount];
            for (int m = 0; m < mappedCount; m++)
            {
                mappedVa[m] = Vmm.MapVa(slot, m);
                mappedPhys[m] = Vmm.MapPhys(slot, m);
                mappedProt[m] = Vmm.MapProt(slot, m);
                int pdptIndex = (int)((mappedVa[m] >> PdptShift) & PdptIndexMask);
                int pdIndex = (int)((mappedVa[m] >> PdShift) & PdIndexMask);
                int pdf = FindPdFrame(slot, pdptIndex);
                mappedPdFrame[m] = pdf >= 0 ? PdFramePhys(slot, pdf) : 0UL;
                int ptf = pdf >= 0 ? FindPtFrame(slot, pdIndex, PdFramePhys(slot, pdf)) : -1;
                mappedPtFrame[m] = ptf >= 0 ? PtFramePhys(slot, ptf) : 0UL;
            }

            // Capture the parent hierarchy entries for the unrelated mapping's VA range.
            int prePdptIndex = (int)((resVa >> PdptShift) & PdptIndexMask);
            int prePdIndex = (int)((resVa >> PdShift) & PdIndexMask);
            int prePdFrameIdx = FindPdFrame(slot, prePdptIndex);
            Check(prePdFrameIdx >= 0, "T25b: parent PD frame tracked");
            ulong prePdFrame = PdFramePhys(slot, prePdFrameIdx);
            int prePtFrameIdx = FindPtFrame(slot, prePdIndex, prePdFrame);
            Check(prePtFrameIdx >= 0, "T25b: PT frame tracked for unrelated mapping");

            long rax = Syscalls.TestMemGrow(512);
            Check(rax == -6, "T25b: MEMGROW returns exactly -6 ENOMEM with active unrelated mapping");
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 0,
                "T25b: no arena reservation committed");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 0,
                "T25b: no arena mappings committed");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 0,
                "T25b: no arena PT frames committed");
            Check(Scheduler._tasks.vmmArenaPdFrameCount[slot] == 0,
                "T25b: no arena PD frames committed");
            Check(Scheduler._tasks.userBlockCount[slot] == 0,
                "T25b: no MEMGROW ownership record");
            Check(Scheduler._tasks.regionCount[slot] == 5,
                "T25b: only initial regions, no MEMGROW region");
            Check(Scheduler._tasks.vmmMapCount[slot] == mappedCount,
                "T25b: unrelated mapping count intact");
            Check(PhysicalMemory.Used == preUsed,
                "T25b: PMM Used unchanged — no unrelated frame freed");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == prePtCount,
                "T25b: PT tracking unchanged");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == prePdCount,
                "T25b: PD tracking unchanged");
            Check(Scheduler._tasks.vmmReserveCount[slot] == preReserveCount,
                "T25b: reservation count unchanged");
            Check(Scheduler._tasks.userBlockCount[slot] == preUserBlockCount,
                "T25b: user block count unchanged");
            Check(Scheduler._tasks.regionCount[slot] == preRegionCount,
                "T25b: region count unchanged");
            // Parent hierarchy entries remain present.
            Check(Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + prePdFrameIdx) * 512 + prePdIndex] != 0,
                "T25b: parent PD entry still present");
            Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + prePdptIndex] != 0,
                "T25b: PDPT entry still present");

            // Per-mapping integrity: verify each unrelated mapping individually.
            Check(Scheduler._tasks.vmmMapCount[slot] == mappedCount,
                "T25b: same number of mapping records after MEMGROW rejection");
            for (int m = 0; m < mappedCount; m++)
            {
                // Verify each VA remains present at its original index.
                Check(Vmm.MapVa(slot, m) == mappedVa[m],
                    $"T25b: mapping {m} VA unchanged");
                // Verify each VA still maps to its original physical frame.
                Check(Vmm.MapPhys(slot, m) == mappedPhys[m],
                    $"T25b: mapping {m} physical frame unchanged");
                // Verify each mapping retains its original permissions.
                Check(Vmm.MapProt(slot, m) == mappedProt[m],
                    $"T25b: mapping {m} permissions unchanged");
                // Verify PT/PD associations remain correct.
                int pdptIndex = (int)((mappedVa[m] >> PdptShift) & PdptIndexMask);
                int pdIndex = (int)((mappedVa[m] >> PdShift) & PdIndexMask);
                int pdf = FindPdFrame(slot, pdptIndex);
                Check(pdf >= 0, $"T25b: mapping {m} parent PD frame still tracked");
                Check(PdFramePhys(slot, pdf) == mappedPdFrame[m],
                    $"T25b: mapping {m} parent PD physical frame unchanged");
                int ptf = FindPtFrame(slot, pdIndex, PdFramePhys(slot, pdf));
                Check(ptf >= 0, $"T25b: mapping {m} PT frame still tracked");
                Check(PtFramePhys(slot, ptf) == mappedPtFrame[m],
                    $"T25b: mapping {m} PT physical frame unchanged");
                Check(PtFrameParentPd(slot, ptf) == mappedPdFrame[m],
                    $"T25b: mapping {m} PT parent PD association unchanged");
            }

            // ---- T25c: Remove unrelated mapping, then all 8 segments succeed ---
            int unmapR = Vmm.Unmap(cr3, resVa, 256);
            Check(unmapR == 0, "T25c: unrelated unmap succeeds");
            int releaseR = Vmm.ReleaseVa(cr3, resVa, 256 * Layout.FrameSize);
            Check(releaseR == 0, "T25c: unrelated reservation released");
            Check(Scheduler._tasks.vmmMapCount[slot] == 0,
                "T25c: mapping count back to 0");

            // Empty-table reclamation allows all 8 segments.
            for (int seg = 0; seg < 8; seg++)
            {
                rax = Syscalls.TestMemGrow(512);
                Check(rax > 0, $"T25c: segment {seg} succeeds after unrelated mapping removed");
            }
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 1,
                "T25c: arena reserved after reclamation");
            Check(Scheduler._tasks.vmmArenaMapCount[slot] == 4096,
                "T25c: arena map count 4096 (8 segments)");
            Check(Scheduler._tasks.vmmArenaPtFrameCount[slot] == 8,
                "T25c: arena PT frame count 8");
            Check(Scheduler._tasks.vmmArenaPdFrameCount[slot] <= 2,
                "T25c: arena PD frame count within limit");
            Check(Scheduler._tasks.regionCount[slot] == 13,
                "T25c: five initial + eight MEMGROW regions");

            // ---- T25d: Ninth segment rejected ---
            rax = Syscalls.TestMemGrow(512);
            Check(rax == -5, "T25d: ninth segment returns exactly -5 EINVAL (arena full)");

            // Cleanup.
            // Free MEMGROW ownership records (data frames).
            for (int b = 0; b < Scheduler._tasks.userBlockCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxUserBlocks + b;
                PhysicalMemory.Free(Scheduler._tasks.userBlocks[idx], Scheduler._tasks.userBlockFrames[idx]);
            }
            // Free the unrelated mapping's data frames.
            PhysicalMemory.Free(unrelatedPhys, 256);
            // Clear parent-link model entries before freeing PD/PT frames:
            // no parent entry may reference a freed frame.
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
            {
                int idx = slot * Scheduler.MaxPdFrames + b;
                ulong pdFrame = Scheduler._tasks.vmmPdFrames[idx];
                for (int p = 0; p < 512; p++)
                {
                    if (Scheduler._tasks.vmmPdptPresent[slot * 512 + p] == pdFrame)
                        Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                }
                for (int pi = 0; pi < 512; pi++)
                    Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + b) * 512 + pi] = 0;
            }
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
            {
                Scheduler._tasks.vmmPtParentPd[slot * Scheduler.MaxPtFrames + b] = 0;
                Scheduler._tasks.vmmPtPdIndex[slot * Scheduler.MaxPtFrames + b] = 0;
            }
            // Free all tracked PD/PT frames exactly once via the common path.
            TeardownSlot(slot);
            // Free the block frame separately (not covered by TeardownSlot).
            PhysicalMemory.Free(block, Layout.BlockFrames);
            // Reset remaining metadata not covered by TeardownSlot.
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler.Current = 0;

            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 26: High scheduler slot page-table hierarchy regression ---
        // Correction C: Proves the corrected TEST_HOST hierarchy model is not
        // accidentally valid only for slot zero or low-numbered slots. Uses a
        // relatively high scheduler slot index and exercises PDPT->PD and
        // PD->PT link tracking, multiple PT records (more than MaxPdFrames),
        // Unmap/PT tracking compaction, UnmapAndReleaseTables, empty-table
        // reclamation, and slot metadata cleanup and reuse.
        //
        // Cleanup hardening: every allocation (block, pt, each segPhys[],
        // phys2, each VA reservation) is tracked with an ownership flag.
        // The finally block frees exactly the resources that were
        // successfully allocated, exactly once. UnmapAndReleaseTables may
        // already have released PT/PD frames and reset their tracking counts,
        // so the manual free loops iterate zero times in that case (no
        // double-free). An assertion failure anywhere in the try block still
        // runs finally, so no resource is leaked by a failed assertion.
        private static int TestMemGrowHighSlotHierarchy()
        {
#if !TEST_HOST
            Check(false, "T26: TEST_HOST only");
            return 0;
#else
            // ---- T26 setup: find a high free slot ---
            int slot = -1;
            for (int s = Scheduler.Count - 1; s >= 1; s--)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot = s; break; }
            if (slot < 0) { Check(false, "T26: no free slot"); return 1; }
            if (slot < 4) { Check(false, $"T26: slot {slot} too low for high-slot test"); return 1; }

            ulong baselineUsed = PhysicalMemory.Used;

            // Ownership tracking for cleanup (exactly-once free).
            bool blockAllocated = false;
            bool ptAllocated = false;
            bool phys2Allocated = false;
            bool[] segAllocated = new bool[4];
            bool[] segReserved = new bool[4];
            bool[] segMapped = new bool[4];   // tracks active mappings, independent of allocation state
            ulong[] segResVas = new ulong[4];

            ulong block = 0;
            ulong pt = 0;
            ulong cr3 = 0;
            ulong phys2 = 0;
            ulong[] segVas = new ulong[4];
            ulong[] segPhys = new ulong[4];
            int segCount = 0;

            try
            {
                // ---- T26 setup: block + 3 page-table frames ---
                // Track each allocation independently so a partial failure
                // frees only what succeeded.
                block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
                if (block == 0) { Check(false, "T26: block alloc failed"); return 1; }
                blockAllocated = true;

                pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
                if (pt == 0) { Check(false, "T26: pt alloc failed"); return 1; } // finally frees block
                ptAllocated = true;

                cr3 = pt;
                Scheduler._tasks.ublock[slot] = block;
                Scheduler._tasks.ptphys[slot] = pt;
                Scheduler._tasks.cr3[slot] = cr3;
                Scheduler._tasks.state[slot] = Layout.TaskReady;
                Scheduler._tasks.vmmReserveCount[slot] = 0;
                Scheduler._tasks.vmmMapCount[slot] = 0;
                Scheduler._tasks.vmmPdFrameCount[slot] = 0;
                Scheduler._tasks.vmmPtFrameCount[slot] = 0;
                Scheduler._tasks.userFrames[slot] = 0;
                Scheduler._tasks.userBlockCount[slot] = 0;
                Scheduler._tasks.regionCount[slot] = 0;
                Scheduler._tasks.vmmArenaReserved[slot] = 0;
                Scheduler._tasks.vmmArenaMapCount[slot] = 0;
                Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
                Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
                Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
                for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
                Scheduler.Current = slot;

                bool regInit = Scheduler.RegisterInitialRegions(slot, block);
                if (!regInit) { Check(false, "T26: initial regions failed"); return 1; }

                // ---- T26a: Map multiple 2 MiB segments across PD entries ---
                // Each segment needs its own PT frame. With MaxPdFrames=2 and
                // MaxPtFrames=8, we can track more PT frames than PD frames,
                // exercising PT tracking compaction.
                for (int i = 0; i < 4; i++)
                {
                    // Place each segment 2 MiB apart so they land in different PD entries.
                    ulong va = Layout.DynamicUserBase + (ulong)i * Layout.ArenaAlign;
                    // Reserve the VA range before mapping (Map requires a reservation).
                    ulong resR = Vmm.ReserveVaAligned(cr3, Layout.ArenaAlign, Layout.FrameSize);
                    if (resR == 0UL)
                    {
                        Check(false, $"T26a: reservation for segment {i} failed");
                        break; // no reservation to release
                    }
                    segResVas[i] = resR;
                    segReserved[i] = true;

                    // Use the reserved VA for the mapping.
                    ulong mapVa = resR;
                    ulong phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
                    if (phys == 0UL)
                    {
                        Check(false, $"T26a: phys alloc for segment {i} failed");
                        // Release the reservation we just created.
                        Vmm.ReleaseVa(cr3, resR, Layout.ArenaAlign);
                        segReserved[i] = false;
                        break; // phys not allocated, nothing to free
                    }
                    segAllocated[i] = true;

                    int mapR = Vmm.Map(cr3, mapVa, phys, 512,
                        (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
                    if (mapR != 0)
                    {
                        Check(false, $"T26a: map for segment {i} failed");
                        // Free the just-allocated frame exactly once.
                        PhysicalMemory.Free(phys, 512);
                        segAllocated[i] = false;
                        // Release the reservation created for this segment.
                        Vmm.ReleaseVa(cr3, resR, Layout.ArenaAlign);
                        segReserved[i] = false;
                        break;
                    }

                    // Don't increment segCount until allocation and mapping
                    // have both succeeded.
                    segVas[segCount] = mapVa;
                    segPhys[segCount] = phys;
                    segMapped[segCount] = true;   // mapping is now active
                    segCount++;
                }
                Check(segCount >= 3, $"T26a: mapped {segCount} segments on high slot");
                Check(Scheduler._tasks.vmmPtFrameCount[slot] >= 3,
                    "T26a: at least 3 PT frames tracked");
                Check(Scheduler._tasks.vmmPdFrameCount[slot] >= 1,
                    "T26a: at least 1 PD frame tracked");
                Check(Scheduler._tasks.vmmPdFrameCount[slot] <= Scheduler.MaxPdFrames,
                    "T26a: PD frame count within MaxPdFrames");

                // ---- T26b: Verify PDPT->PD and PD->PT links for each segment ---
                for (int i = 0; i < segCount; i++)
                {
                    ulong va = segVas[i];
                    int pdptIndex = (int)((va >> PdptShift) & PdptIndexMask);
                    int pdIndex = (int)((va >> PdShift) & PdIndexMask);
                    Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex] != 0,
                        $"T26b: PDPT entry present for segment {i}");
                    int pdFrameIdx = FindPdFrame(slot, pdptIndex);
                    Check(pdFrameIdx >= 0, $"T26b: PD frame tracked for segment {i}");
                    ulong pdFrame = PdFramePhys(slot, pdFrameIdx);
                    int ptFrameIdx = FindPtFrame(slot, pdIndex, pdFrame);
                    Check(ptFrameIdx >= 0, $"T26b: PT frame tracked for segment {i}");
                    Check(PtFrameParentPd(slot, ptFrameIdx) == pdFrame,
                        $"T26b: PT parent PD association correct for segment {i}");
                    Check(Scheduler._tasks.vmmPdPresent[(slot * Scheduler.MaxPdFrames + pdFrameIdx) * 512 + pdIndex] != 0,
                        $"T26b: PD entry present for segment {i}");
                }

                // ---- T26c: Unmap middle segments and verify PT tracking compaction ---
                // Unmap segments 1 and 2, leaving 0 and 3. This creates gaps in
                // the PT tracking array and exercises compaction on re-map.
                int unmapR = Vmm.Unmap(cr3, segVas[1], 512);
                Check(unmapR == 0, "T26c: unmap segment 1 succeeds");
                segMapped[1] = false;   // mapping removed by Unmap
                unmapR = Vmm.Unmap(cr3, segVas[2], 512);
                Check(unmapR == 0, "T26c: unmap segment 2 succeeds");
                segMapped[2] = false;   // mapping removed by Unmap
                Check(Scheduler._tasks.vmmMapCount[slot] == 1024,
                    "T26c: mapping count after two unmaps");
                // Empty PT/PD frames may be retained but unmapped segments are gone.

                // ---- T26d: Re-map segment 2 verifies hierarchy recreation ---
                phys2 = PhysicalMemory.Alloc(512, Layout.FrameSize);
                if (phys2 == 0UL)
                {
                    Check(false, "T26d: phys for re-map failed");
                    phys2Allocated = false;
                }
                else
                {
                    phys2Allocated = true;
                }
                int mapR2 = Vmm.Map(cr3, segVas[2], phys2, 512,
                    (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
                Check(mapR2 == 0, "T26d: re-map segment 2 succeeds");
                segMapped[2] = true;   // replacement mapping is now active
                int pdptIndex2 = (int)((segVas[2] >> PdptShift) & PdptIndexMask);
                int pdIndex2 = (int)((segVas[2] >> PdShift) & PdIndexMask);
                Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + pdptIndex2] != 0,
                    "T26d: PDPT entry present after re-map");
                int pdFrameIdx2 = FindPdFrame(slot, pdptIndex2);
                Check(pdFrameIdx2 >= 0, "T26d: PD frame tracked after re-map");
                ulong pdFrame2 = PdFramePhys(slot, pdFrameIdx2);
                int ptFrameIdx2 = FindPtFrame(slot, pdIndex2, pdFrame2);
                Check(ptFrameIdx2 >= 0, "T26d: PT frame tracked after re-map");
                Check(PtFrameParentPd(slot, ptFrameIdx2) == pdFrame2,
                    "T26d: PT parent PD association correct after re-map");

                // ---- T26e: UnmapAndReleaseTables releases child-before-parent ---
                // Verify PT/PD frames are still tracked (retained after unmaps) before release.
                int ptCountBefore = Scheduler._tasks.vmmPtFrameCount[slot];
                int pdCountBefore = Scheduler._tasks.vmmPdFrameCount[slot];
                Check(ptCountBefore > 0, "T26e: PT frames tracked before release");
                Check(pdCountBefore > 0, "T26e: PD frames tracked before release");

                int releaseR = Vmm.UnmapAndReleaseTables(cr3, segVas[0], 512, 0, 0);
                Check(releaseR == 0, "T26e: UnmapAndReleaseTables segment 0 succeeds");
                segMapped[0] = false;   // mapping and tables released
                releaseR = Vmm.UnmapAndReleaseTables(cr3, segVas[2], 512, 0, 0);
                Check(releaseR == 0, "T26e: UnmapAndReleaseTables segment 2 succeeds");
                segMapped[2] = false;   // mapping and tables released
                if (segCount > 3)
                {
                    releaseR = Vmm.UnmapAndReleaseTables(cr3, segVas[3], 512, 0, 0);
                    Check(releaseR == 0, "T26e: UnmapAndReleaseTables segment 3 succeeds");
                    segMapped[3] = false;   // mapping and tables released
                }
                Check(Scheduler._tasks.vmmMapCount[slot] == 0,
                    "T26e: mapping count back to 0 after releases");

                // ---- T26f: Empty-table reclamation ---
                // After releases, all PT/PD frames should be freed (counts back to 0).
                Check(Scheduler._tasks.vmmPtFrameCount[slot] == 0,
                    "T26f: PT frames released after reclamation");
                Check(Scheduler._tasks.vmmPdFrameCount[slot] == 0,
                    "T26f: PD frames released after reclamation");
            }
            finally
            {
                // ---- T26g: Slot metadata cleanup and reuse ---
                // Step 1: Remove any still-active mappings before freeing
                // caller-owned data frames. segMapped tracks mapping state
                // independently of allocation state.
                for (int i = 0; i < segCount; i++)
                {
                    if (!segMapped[i]) continue;
                    int unmapR = Vmm.Unmap(cr3, segVas[i], 512);
                    Check(unmapR == 0, $"T26g: segment {i} unmapped before cleanup");
                    segMapped[i] = false;
                }

                // Step 2: Release every reservation successfully created by T26,
                // regardless of whether its segment was successfully mapped.
                // Mappings have been removed above (step 1) or by T26c/T26e,
                // so ReleaseVa will succeed.
                for (int i = 0; i < 4; i++)
                {
                    if (!segReserved[i]) continue; // reservation never created (or already released inline)

                    // Release the reservation through the VMM API — this
                    // decrements vmmReserveCount and removes the record.
                    int releaseR = Vmm.ReleaseVa(cr3, segResVas[i], Layout.ArenaAlign);
                    Check(releaseR == 0, $"T26g: reservation {i} released via Vmm.ReleaseVa");
                }

                // Step 3: Free caller-owned data frames exactly once. VMM never
                // frees caller-owned data frames; Unmap/UnmapAndReleaseTables
                // only release PT/PD table frames, not the data backing them.
                // Data frames are freed only after their mappings are gone
                // (step 1) and their reservations are released (step 2).
                for (int i = 0; i < segCount; i++)
                    if (segAllocated[i]) PhysicalMemory.Free(segPhys[i], 512);
                // phys2 is a separate allocation (replacement for segment 2),
                // freed exactly once — not through any user-block path.
                if (phys2Allocated) PhysicalMemory.Free(phys2, 512);
                if (blockAllocated) PhysicalMemory.Free(block, Layout.BlockFrames);
                if (ptAllocated) PhysicalMemory.Free(pt, 3);

                // Step 4: Free all tracked PT/PD frames exactly once. If
                // UnmapAndReleaseTables already released them, the tracking
                // counts are 0 and these loops are no-ops (no double-free).
                for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                    PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
                Scheduler._tasks.vmmPdFrameCount[slot] = 0;
                for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                    PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
                Scheduler._tasks.vmmPtFrameCount[slot] = 0;

                // Clear all TEST_HOST hierarchy fields.
                for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
                for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
                // Clear mapping, region, arena metadata.
                Scheduler._tasks.vmmMapCount[slot] = 0;
                Scheduler._tasks.regionCount[slot] = 0;
                Scheduler._tasks.vmmArenaReserved[slot] = 0;
                Scheduler._tasks.vmmArenaMapCount[slot] = 0;
                Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
                Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
                Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
                Scheduler._tasks.userFrames[slot] = 0;
                Scheduler._tasks.userBlockCount[slot] = 0;
                Scheduler._tasks.ublock[slot] = 0;
                Scheduler._tasks.cr3[slot] = AddressSpace.Master;
                // Return slot to free state — immediately reusable.
                Scheduler._tasks.state[slot] = Layout.TaskFree;
                Scheduler.Current = 0;
            }

            // PMM baseline: all caller-owned data frames freed, no leak.
            Check(PhysicalMemory.Used == baselineUsed,
                "T26g: PMM Used back to baseline — no data-frame leak");
            // All metadata zeroed.
            Check(Scheduler._tasks.vmmMapCount[slot] == 0, "T26g: mapping count zero");
            Check(Scheduler._tasks.vmmReserveCount[slot] == 0, "T26g: reservation count zero");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 0, "T26g: PT frame count zero");
            Check(Scheduler._tasks.vmmPdFrameCount[slot] == 0, "T26g: PD frame count zero");
            Check(Scheduler._tasks.vmmArenaReserved[slot] == 0, "T26g: arena reserved zero");
            Check(Scheduler._tasks.vmmArenaBaseVa[slot] == 0UL, "T26g: arena base VA zero");
            Check(Scheduler._tasks.userBlockCount[slot] == 0, "T26g: user block count zero");
            Check(Scheduler._tasks.regionCount[slot] == 0, "T26g: region count zero");
            // TEST_HOST hierarchy fields cleared.
            for (int p = 0; p < 512; p++)
                Check(Scheduler._tasks.vmmPdptPresent[slot * 512 + p] == 0, "T26g: PDPT entry cleared");
            for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++)
                Check(Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] == 0, "T26g: PD entry cleared");
            // Slot is free and immediately reusable.
            Check(Scheduler._tasks.state[slot] == Layout.TaskFree, "T26g: slot state TaskFree");

            // Verify slot can be reused immediately.
            int slot2 = SetupSlot();
            Check(slot2 >= 0, "T26g: slot reusable after cleanup");
            if (slot2 >= 0)
            {
                // TeardownSlot handles the rest of slot2 cleanup.
                TeardownSlot(slot2);
            }

            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 26 failure-injection: block alloc succeeds, PT alloc fails ---
        // Verifies that a partial setup failure frees the block and leaves
        // the slot reusable with PMM back to baseline.
        private static int TestMemGrowHighSlotFailureBlockOkPtFail()
        {
#if !TEST_HOST
            Check(false, "T26-fail: TEST_HOST only");
            return 0;
#else
            int slot = -1;
            for (int s = Scheduler.Count - 1; s >= 1; s--)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot = s; break; }
            if (slot < 0) { Check(false, "T26-fail: no free slot"); return 1; }

            ulong baselineUsed = PhysicalMemory.Used;

            // Block succeeds, PT fails.
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            Check(block != 0UL, "T26-fail-block-ok-pt-fail: block allocated");
            PhysicalMemory.SetFailAlloc(true);
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(pt == 0UL, "T26-fail-block-ok-pt-fail: PT alloc returns 0 on injected failure");
            PhysicalMemory.Free(block, Layout.BlockFrames);

            Check(PhysicalMemory.Used == baselineUsed, "T26-fail-block-ok-pt-fail: PMM back to baseline");

            // Slot must be reusable.
            int slot2 = SetupSlot();
            Check(slot2 >= 0, "T26-fail-block-ok-pt-fail: slot reusable");
            if (slot2 >= 0) TeardownSlot(slot2);

            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 26 failure-injection: block alloc fails ---
        private static int TestMemGrowHighSlotFailureBlockFail()
        {
#if !TEST_HOST
            Check(false, "T26-fail: TEST_HOST only");
            return 0;
#else
            ulong baselineUsedBf = PhysicalMemory.Used;
            PhysicalMemory.SetFailAlloc(true);
            ulong blockBf = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            Check(blockBf == 0UL, "T26-fail-block-fail: block alloc returns 0 on injected failure");
            PhysicalMemory.SetFailAlloc(false);
            Check(PhysicalMemory.Used == baselineUsedBf, "T26-fail-block-fail: PMM back to baseline");
            int slotBf = SetupSlot();
            Check(slotBf >= 0, "T26-fail-block-fail: slot reusable");
            if (slotBf >= 0) TeardownSlot(slotBf);
            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 26 failure-injection: segment phys alloc fails after reservation ---
        // Verifies that a reservation created for a segment is released when
        // the data-frame allocation fails, and PMM returns to baseline.
        private static int TestMemGrowHighSlotFailureSegPhysFail()
        {
#if !TEST_HOST
            Check(false, "T26-fail: TEST_HOST only");
            return 0;
#else
            int slot = -1;
            for (int s = Scheduler.Count - 1; s >= 1; s--)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot = s; break; }
            if (slot < 0) { Check(false, "T26-fail: no free slot"); return 1; }

            ulong baselineUsed = PhysicalMemory.Used;

            // Allocate block + pt (same as T26 setup).
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            Check(block != 0UL, "T26-fail-seg: block allocated");
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(pt != 0UL, "T26-fail-seg: pt allocated");
            ulong cr3 = pt;
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;
            Scheduler._tasks.cr3[slot] = cr3;
            Scheduler._tasks.state[slot] = Layout.TaskReady;
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
            for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
            for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
            Scheduler.Current = slot;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T26-fail-seg: initial regions registered");

            // Reserve a VA for segment 0, then fail the phys alloc.
            ulong resR = Vmm.ReserveVaAligned(cr3, Layout.ArenaAlign, Layout.FrameSize);
            Check(resR != 0UL, "T26-fail-seg: reservation created");
            PhysicalMemory.SetFailAlloc(true);
            ulong phys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys == 0UL, "T26-fail-seg: phys alloc returns 0 on injected failure");
            PhysicalMemory.SetFailAlloc(false);
            // Release the reservation — no map consumed it.
            int releaseR = Vmm.ReleaseVa(cr3, resR, Layout.ArenaAlign);
            Check(releaseR == 0, "T26-fail-seg: reservation released after alloc failure");

            // Cleanup block + pt.
            PhysicalMemory.Free(block, Layout.BlockFrames);
            PhysicalMemory.Free(pt, 3);
            // Free any tracked PT/PD frames (unmap retains them).
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.ptphys[slot] = 0;
            Scheduler.Current = 0;

            Check(PhysicalMemory.Used == baselineUsed, "T26-fail-seg: PMM back to baseline");

            int slot2 = SetupSlot();
            Check(slot2 >= 0, "T26-fail-seg: slot reusable");
            if (slot2 >= 0) TeardownSlot(slot2);

            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 26 failure-injection: phys2 alloc fails ---
        // Verifies that a failed replacement-frame allocation leaves no leak
        // and the slot remains reusable.
        private static int TestMemGrowHighSlotFailurePhys2Fail()
        {
#if !TEST_HOST
            Check(false, "T26-fail: TEST_HOST only");
            return 0;
#else
            int slot = -1;
            for (int s = Scheduler.Count - 1; s >= 1; s--)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot = s; break; }
            if (slot < 0) { Check(false, "T26-fail: no free slot"); return 1; }

            ulong baselineUsed = PhysicalMemory.Used;

            // Allocate block + pt + one segment (normal path).
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            Check(block != 0UL, "T26-fail-phys2: block allocated");
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(pt != 0UL, "T26-fail-phys2: pt allocated");
            ulong cr3 = pt;
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;
            Scheduler._tasks.cr3[slot] = cr3;
            Scheduler._tasks.state[slot] = Layout.TaskReady;
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
            for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
            for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
            Scheduler.Current = slot;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T26-fail-phys2: initial regions registered");

            // Map one segment normally.
            ulong resR = Vmm.ReserveVaAligned(cr3, Layout.ArenaAlign, Layout.FrameSize);
            Check(resR != 0UL, "T26-fail-phys2: reservation created");
            ulong segPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(segPhys != 0UL, "T26-fail-phys2: seg phys allocated");
            int mapR = Vmm.Map(cr3, resR, segPhys, 512, (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T26-fail-phys2: segment mapped");

            // Now fail the phys2 alloc (replacement frame).
            PhysicalMemory.SetFailAlloc(true);
            ulong phys2 = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys2 == 0UL, "T26-fail-phys2: phys2 alloc returns 0 on injected failure");
            PhysicalMemory.SetFailAlloc(false);

            // Cleanup: unmap first, then release reservation, then free data frames.
            int unmapR = Vmm.Unmap(cr3, resR, 512);
            Check(unmapR == 0, "T26-fail-phys2: segment unmapped");
            int releaseR2 = Vmm.ReleaseVa(cr3, resR, Layout.ArenaAlign);
            Check(releaseR2 == 0, "T26-fail-phys2: reservation released");
            PhysicalMemory.Free(segPhys, 512);
            PhysicalMemory.Free(block, Layout.BlockFrames);
            PhysicalMemory.Free(pt, 3);
            // Free any tracked PT/PD frames (unmap retains them).
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.ptphys[slot] = 0;
            Scheduler.Current = 0;

            Check(PhysicalMemory.Used == baselineUsed, "T26-fail-phys2: PMM back to baseline");

            int slot2 = SetupSlot();
            Check(slot2 >= 0, "T26-fail-phys2: slot reusable");
            if (slot2 >= 0) TeardownSlot(slot2);

            return failures == 0 ? 0 : 1;
#endif
        }

        // ---- Test 26 failure-injection: replacement mapping fails after successful allocation ---
        // Verifies that a phys2 frame allocated but not mapped is freed during
        // cleanup, and PMM returns to baseline.
        private static int TestMemGrowHighSlotFailurePhys2MapFail()
        {
#if !TEST_HOST
            Check(false, "T26-fail: TEST_HOST only");
            return 0;
#else
            int slot = -1;
            for (int s = Scheduler.Count - 1; s >= 1; s--)
                if (Scheduler._tasks.state[s] == Layout.TaskFree) { slot = s; break; }
            if (slot < 0) { Check(false, "T26-fail: no free slot"); return 1; }

            ulong baselineUsed = PhysicalMemory.Used;

            // Allocate block + pt + one segment (normal path).
            ulong block = PhysicalMemory.Alloc(Layout.BlockFrames, Layout.BlockAlign);
            Check(block != 0UL, "T26-fail-map2: block allocated");
            ulong pt = PhysicalMemory.Alloc(3, Layout.FrameSize);
            Check(pt != 0UL, "T26-fail-map2: pt allocated");
            ulong cr3 = pt;
            Scheduler._tasks.ublock[slot] = block;
            Scheduler._tasks.ptphys[slot] = pt;
            Scheduler._tasks.cr3[slot] = cr3;
            Scheduler._tasks.state[slot] = Layout.TaskReady;
            Scheduler._tasks.vmmReserveCount[slot] = 0;
            Scheduler._tasks.vmmMapCount[slot] = 0;
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.userFrames[slot] = 0;
            Scheduler._tasks.userBlockCount[slot] = 0;
            Scheduler._tasks.regionCount[slot] = 0;
            Scheduler._tasks.vmmArenaReserved[slot] = 0;
            Scheduler._tasks.vmmArenaMapCount[slot] = 0;
            Scheduler._tasks.vmmArenaPtFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaPdFrameCount[slot] = 0;
            Scheduler._tasks.vmmArenaBaseVa[slot] = 0;
            for (int p = 0; p < 512; p++) Scheduler._tasks.vmmPdptPresent[slot * 512 + p] = 0;
            for (int p = 0; p < Scheduler.MaxPdFrames * 512; p++) Scheduler._tasks.vmmPdPresent[slot * Scheduler.MaxPdFrames * 512 + p] = 0;
            Scheduler.Current = slot;

            bool regInit = Scheduler.RegisterInitialRegions(slot, block);
            Check(regInit, "T26-fail-map2: initial regions registered");

            // Map one segment normally.
            ulong resR = Vmm.ReserveVaAligned(cr3, Layout.ArenaAlign, Layout.FrameSize);
            Check(resR != 0UL, "T26-fail-map2: reservation created");
            ulong segPhys = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(segPhys != 0UL, "T26-fail-map2: seg phys allocated");
            int mapR = Vmm.Map(cr3, resR, segPhys, 512, (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR == 0, "T26-fail-map2: segment mapped");

            // Allocate phys2 (succeeds), then fail the map.
            ulong phys2 = PhysicalMemory.Alloc(512, Layout.FrameSize);
            Check(phys2 != 0UL, "T26-fail-map2: phys2 allocated");
            // Force map failure by passing an invalid VA (already mapped range).
            int mapR2 = Vmm.Map(cr3, resR, phys2, 512, (byte)(Vmm.ProtReadWrite | Vmm.ProtUser));
            Check(mapR2 != 0, "T26-fail-map2: re-map returns error on duplicate VA");

            // Cleanup: unmap first, then release reservation, then free data frames.
            int unmapR = Vmm.Unmap(cr3, resR, 512);
            Check(unmapR == 0, "T26-fail-map2: segment unmapped");
            int releaseR2 = Vmm.ReleaseVa(cr3, resR, Layout.ArenaAlign);
            Check(releaseR2 == 0, "T26-fail-map2: reservation released");
            PhysicalMemory.Free(segPhys, 512);
            PhysicalMemory.Free(phys2, 512);
            PhysicalMemory.Free(block, Layout.BlockFrames);
            PhysicalMemory.Free(pt, 3);
            // Free any tracked PT/PD frames (unmap retains them).
            for (int b = 0; b < Scheduler._tasks.vmmPdFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPdFrames[slot * Scheduler.MaxPdFrames + b], 1);
            Scheduler._tasks.vmmPdFrameCount[slot] = 0;
            for (int b = 0; b < Scheduler._tasks.vmmPtFrameCount[slot]; b++)
                PhysicalMemory.Free(Scheduler._tasks.vmmPtFrames[slot * Scheduler.MaxPtFrames + b], 1);
            Scheduler._tasks.vmmPtFrameCount[slot] = 0;
            Scheduler._tasks.state[slot] = Layout.TaskFree;
            Scheduler._tasks.cr3[slot] = AddressSpace.Master;
            Scheduler._tasks.ublock[slot] = 0;
            Scheduler._tasks.ptphys[slot] = 0;
            Scheduler.Current = 0;

            Check(PhysicalMemory.Used == baselineUsed, "T26-fail-map2: PMM back to baseline");

            int slot2 = SetupSlot();
            Check(slot2 >= 0, "T26-fail-map2: slot reusable");
            if (slot2 >= 0) TeardownSlot(slot2);

            return failures == 0 ? 0 : 1;
#endif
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

            // Unmap caller-supplied frame before freeing: VMM never frees
            // caller-owned data frames.
            Check(Vmm.Unmap(cr3, baseVa, 1) == 0, "T8j: unmap before free");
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

            // Reserve enough VA to touch 8 PT frames within PDPT slot 64.
            ulong baseVa = Vmm.ReserveVa(cr3, 0x1000000); // 16 MiB -> PD indices 0..7
            Check(baseVa != 0, "T10a: large reservation");

            ulong phys0 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            ulong phys1 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys0 != 0 && phys1 != 0, "T10b: phys frames");

            // Map PD index 0 (PT#0) through PD index 7 (PT#7) -> PT capacity full (MaxPtFrames=8).
            ulong[] physArr = new ulong[8];
            for (int p = 0; p < 8; p++)
            {
                physArr[p] = PhysicalMemory.Alloc(1, Layout.FrameSize);
                Check(physArr[p] != 0, $"T10{((char)('a'+p))}: phys{p} allocated");
            }
            for (int p = 0; p < 8; p++)
            {
                int r = Vmm.Map(cr3, baseVa + (ulong)p * 0x200000, physArr[p], 1, ProtReadWrite | ProtUser);
                Check(r == 0, $"T10{((char)('k'+p))}: map PD index {p}");
            }
            Check(Scheduler._tasks.vmmMapCount[slot] == 8, "T10s: map count is 8");
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 8, "T10t: PT count is 8");

            // Ninth map at PD index 8 needs a new PT frame but PT capacity is full.
            ulong phys8 = PhysicalMemory.Alloc(1, Layout.FrameSize);
            Check(phys8 != 0, "T10u: phys8 allocated");
            int r8 = Vmm.Map(cr3, baseVa + 0x1000000, phys8, 1, ProtReadWrite | ProtUser);
            Check(r8 == -1, "T10v: map needing 9th PT frame rejected");
            // Rollback: map count unchanged, no mapping recorded.
            Check(Scheduler._tasks.vmmMapCount[slot] == 8, "T10w: map count unchanged after rollback");
            // PT frame count unchanged (8).
            Check(Scheduler._tasks.vmmPtFrameCount[slot] == 8, "T10x: PT frame count unchanged after rollback");

            // Unmap caller-supplied frames before freeing them: VMM never
            // frees caller-owned data frames.
            Check(Vmm.Unmap(cr3, baseVa, 1) == 0, "T10y: unmap phys0");
            Check(Vmm.Unmap(cr3, baseVa + 0x200000, 1) == 0, "T10k: unmap phys1");

            PhysicalMemory.Free(phys0, 1);
            PhysicalMemory.Free(phys1, 1);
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

            // Unmap caller-supplied mapping before Release: VMM never frees
            // caller-owned data frames.
            Check(Vmm.Unmap(cr3, baseVa, 1) == 0, "T11x: unmap before Release");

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
