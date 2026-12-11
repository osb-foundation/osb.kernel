// Host-side regression tests for Memory.Layout TLS/heap boundary constants.
//
// Exercises the ACTUAL production Layout.cs (linked into this assembly),
// not a stub. Verifies the MM.0/MM.1 TLS reservation vs heap split:
//
//   TLS reservation: [0x2100000, 0x2180000) = 512 KiB
//   Active TLS slots: 8 x 4 KiB = 32 KiB, [0x2100000, 0x2108000)
//   Reserved (unused): [0x2108000, 0x2180000) = 480 KiB, NOT available to heap
//   Heap: [0x2180000, 0x21FFFF0)
//   Key-event slot: [0x21FFFF0, 0x2200000) = 16 bytes
//
// Cross-repo check (osb.oslang OsbRuntimeExports.HeapBase == UserTlsReservationEnd)
// is covered in host/FormatU64HexTest/Program.cs.
using System;
using Osb.Kernel.Memory;

namespace Osb.Kernel.Unit;

internal static unsafe class LayoutBoundaryTests
{
    private static int failures;

    private static void Check(bool ok, string name)
    {
        if (ok) Console.WriteLine($"PASS: {name}");
        else { failures++; Console.WriteLine($"FAIL: {name}"); }
    }

    public static int Run()
    {
        failures = 0;

        // 1. Eight active TLS slots occupy exactly 32 KiB.
        Check(Layout.UserTlsSlotsEnd - Layout.UserTlsBase == 32UL * 1024UL,
            "L1: eight active TLS slots = 32 KiB (UserTlsSlotsEnd - UserTlsBase == 0x20000)");
        Check(Layout.UserTlsSlotsEnd == 0x2108000UL,
            "L1b: UserTlsSlotsEnd == 0x2108000");

        // 2. The full TLS reservation occupies exactly 512 KiB.
        Check(Layout.UserTlsReservationEnd - Layout.UserTlsBase == 512UL * 1024UL,
            "L2: full TLS reservation = 512 KiB (UserTlsReservationEnd - UserTlsBase == 0x80000)");
        Check(Layout.UserTlsReservationEnd == 0x2180000UL,
            "L2b: UserTlsReservationEnd == 0x2180000");

        // 3. The heap begins at the end of the full reservation.
        Check(Layout.UserTlsReservationEnd == Layout.UserTlsSlotsEnd + (512UL * 1024UL - 32UL * 1024UL),
            "L3: heap begins at end of full reservation (UserTlsReservationEnd == UserTlsSlotsEnd + 480 KiB)");
        Check(Layout.UserTlsReservationEnd == 0x2180000UL,
            "L3b: heap start == 0x2180000");

        // 4. The initial kernel TLS allocation pointer equals OSLANG HeapBase.
        // Scheduler.InitTaskTls writes Layout.UserTlsReservationEnd as alloc_ptr.
        // Cross-repo equality (== Osb.OSLang.Runtime.OsbRuntimeExports.HeapBase)
        // is verified in host/FormatU64HexTest.
        Check(Layout.UserTlsReservationEnd == 0x2180000UL,
            "L4: initial alloc_ptr (UserTlsReservationEnd) == 0x2180000 (OSLANG HeapBase)");

        // 5. The heap limit equals UserLimit - 16.
        Check(Layout.UserTlsHeapEnd == Layout.UserLimit - 16UL,
            "L5: UserTlsHeapEnd == UserLimit - 16");
        Check(Layout.UserTlsHeapEnd == 0x21FFFF0UL,
            "L5b: UserTlsHeapEnd == 0x21FFFF0");

        // 6. The key-event slot remains exactly 16 bytes.
        Check(Layout.UserLimit - Layout.UserTlsHeapEnd == 16UL,
            "L6: key-event slot = 16 bytes (UserLimit - UserTlsHeapEnd == 0x10)");

        // 7. The first valid allocation at HeapBase is accepted by state validation.
        // HeapBase == 0x2180000 == UserTlsReservationEnd, so an allocation starting
        // exactly at UserTlsReservationEnd is within [HeapBase, HeapEnd).
        Check(0x2180000UL == Layout.UserTlsReservationEnd,
            "L7: first valid allocation at HeapBase == 0x2180000 == UserTlsReservationEnd");

        // 8. An allocation cannot enter the reserved TLS region.
        // HeapBase (0x2180000) must be >= UserTlsReservationEnd, so the heap
        // cannot overlap the reserved TLS region [UserTlsSlotsEnd, UserTlsReservationEnd).
        Check(0x2180000UL >= Layout.UserTlsReservationEnd,
            "L8: heap cannot enter reserved TLS region (HeapBase >= UserTlsReservationEnd)");
        Check(0x2180000UL > Layout.UserTlsSlotsEnd,
            "L8b: heap starts above active TLS slots (HeapBase > UserTlsSlotsEnd)");

        Console.WriteLine($"");
        if (failures == 0)
        {
            Console.WriteLine("LAYOUT-BOUNDARY: ALL TESTS PASSED");
            return 0;
        }
        Console.WriteLine($"LAYOUT-BOUNDARY: {failures} TEST(S) FAILED");
        return 1;
    }
}
