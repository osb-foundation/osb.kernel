// Host-side unit tests for the public IPC ACL syscall (Card 3.1, Phase 3C).
//
// These exercise the REAL kernel syscall dispatch (Cpu/Syscalls.Ipc.cs, linked)
// through its AH=8Bh IPC_ACL path — NOT direct calls to Ipc.Grant/Ipc.Revoke.
// The only stubs are the hardware/scheduler boundary (Stubs/Scheduler.cs sets
// the trusted caller PID; Stubs/Pit.cs; Stubs/Syscalls.Test.cs supplies UserPtr
// and the TestIpc frame entry). The ACL representation, authorization, Grant/
// Revoke, capacity and cleanup are the real linked implementation.
//
// Register contract under test (ABI v11): AH=8Bh, AL=0 Grant / 1 Revoke,
// RDI=topic handle, RSI=target PID, RDX=mask (u32), RAX=status.
using System;
using Osb.Kernel.Cpu;
using Osb.Kernel.Processes;

namespace Osb.Kernel.Unit;

internal static unsafe class IpcSyscallTests
{
    private const int IpcCreateNum    = 0x83;
    private const int IpcDestroyNum   = 0x84;
    private const int IpcSubscribeNum = 0x85;
    private const int IpcPublishNum   = 0x87;
    private const int IpcReceiveNum   = 0x88;
    private const int IpcAckNum       = 0x89;
    private const int IpcAclNum       = 0x8B;

    private const long Ok     = 0;
    private const long Eacces = -3;
    private const long Enoent = -4;
    private const long Einval = -5;
    private const long Enomem = -6;

    private static int failures;

    private static void Check(bool ok, string name)
    {
        if (ok) Console.WriteLine($"PASS: {name}");
        else { failures++; Console.WriteLine($"FAIL: {name}"); }
    }

    // Invoke the real dispatch with AL in RAX's low byte.
    private static long Call(int func, ulong rdi, ulong rsi, ulong rdx, int al)
        => (long)Syscalls.TestIpc(func, rdi, rsi, rdx, 0, (ulong)al);

    private static long Call4(int func, ulong rdi, ulong rsi, ulong rdx, ulong rcx, int al)
        => (long)Syscalls.TestIpc(func, rdi, rsi, rdx, rcx, (ulong)al);

    // Create a topic through the real 0x83 dispatch; caller = Scheduler.CurrentPid.
    private static ulong Create(string name, bool system = false)
    {
        byte[] buf = System.Text.Encoding.ASCII.GetBytes(name);
        long r;
        fixed (byte* p = buf)
            r = (long)Syscalls.TestIpc(IpcCreateNum, (ulong)p, (ulong)buf.Length, (ulong)(system ? 1 : 0), 0, 0);
        return (ulong)r;
    }

    private static long Publish(ulong topic, byte[] payload, ulong caller)
    {
        Scheduler.CurrentPid = caller;
        if (payload == null || payload.Length == 0)
            return (long)Syscalls.TestIpc(IpcPublishNum, topic, 0, 0, 0, 0);
        fixed (byte* p = payload)
            return (long)Syscalls.TestIpc(IpcPublishNum, topic, (ulong)p, (ulong)payload.Length, 0, 0);
    }

    public static int Run()
    {
        // ---- S1. Grant dispatch (AH=8Bh, AL=0) ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc(); Scheduler.CurrentPid = 1;
        ulong t = Create("A");
        Check(t != 0, "S1.0: create via 0x83 returns a nonzero handle");
        Ipc.TestOnly_SetActive(2, true);
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 0) == Ok && Ipc.TestOnly_AclCount(0) == 1,
            "S1.1: Grant dispatch (AL=0) creates one entry");

        // ---- S2. Revoke dispatch (AH=8Bh, AL=1) ----
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 1) == Ok && Ipc.TestOnly_AclCount(0) == 0,
            "S2.1: Revoke dispatch (AL=1) frees the entry");

        // ---- S3. Invalid AL -> Einval ----
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 2) == Einval && Ipc.TestOnly_AclCount(0) == 0,
            "S3.1: invalid AL (2) -> Einval, no entry");

        // ---- S4. Caller identity is trusted (from Scheduler, not the frame) ----
        Scheduler.CurrentPid = 1; // owner
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 0) == Ok, "S4.1: owner grant Ok");
        Scheduler.CurrentPid = 1;
        Call(IpcAclNum, t, 2, Ipc.AclPublish, 1); // revoke to reset
        Scheduler.CurrentPid = 3; // non-owner, same frame args
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 0) == Eacces && Ipc.TestOnly_AclCount(0) == 0,
            "S4.2: same args, non-owner caller -> Eacces (identity from Scheduler)");

        // ---- S5. Unauthorized caller cannot Grant or Revoke ----
        Scheduler.CurrentPid = 3;
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 0) == Eacces, "S5.1: non-owner Grant -> Eacces");
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 1) == Eacces, "S5.2: non-owner Revoke -> Eacces");

        // ---- S6. PID 0 target -> Einval ----
        Scheduler.CurrentPid = 1;
        Check(Call(IpcAclNum, t, 0, Ipc.AclPublish, 0) == Einval && Ipc.TestOnly_AclCount(0) == 0,
            "S6.1: target PID 0 -> Einval, no entry");

        // ---- S7. Inactive/unknown target -> Enoent ----
        Ipc.TestOnly_SetActive(2, false);
        Check(Call(IpcAclNum, t, 2, Ipc.AclPublish, 0) == Enoent && Ipc.TestOnly_AclCount(0) == 0,
            "S7.1: non-Ready target -> Enoent, no entry");
        Ipc.TestOnly_SetActive(2, true);

        // ---- S8. Zero-mask Grant -> Ok, no capacity consumed ----
        Check(Call(IpcAclNum, t, 2, 0, 0) == Ok && Ipc.TestOnly_AclCount(0) == 0,
            "S8.1: zero-mask Grant is Ok no-op (no entry)");

        // ---- S9. Unsupported mask bits -> Einval (low and high) ----
        Check(Call(IpcAclNum, t, 2, 0x4, 0) == Einval, "S9.1: bit 2 (unsupported) -> Einval");
        Check(Call(IpcAclNum, t, 2, 0x100, 0) == Einval, "S9.2: bit 8 (u32 high) -> Einval, not truncated");
        Check(Ipc.TestOnly_AclCount(0) == 0, "S9.3: rejected masks create no entry");

        // ---- S10. Stale topic handle -> Enoent ----
        ulong stale = t ^ (5UL << 32); // wrong generation, same index
        Check(Call(IpcAclNum, stale, 2, Ipc.AclPublish, 0) == Enoent,
            "S10.1: stale (generation-mismatched) handle -> Enoent");

        // ---- S11. Full ACL -> Enomem ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc(); Scheduler.CurrentPid = 1;
        ulong tf = Create("F");
        for (ulong p = 2; p <= 10; p++) Ipc.TestOnly_SetActive(p, true);
        bool filled = true;
        for (ulong p = 2; p <= 9; p++) filled &= Call(IpcAclNum, tf, p, Ipc.AclPublish, 0) == Ok;
        Check(filled && Ipc.TestOnly_AclCount(0) == IpcLimits.MaxAclEntries, "S11.1: filled to 8 entries");
        Check(Call(IpcAclNum, tf, 10, Ipc.AclPublish, 0) == Enomem, "S11.2: 9th distinct grantee -> Enomem");

        // ---- S12. Publish/Subscribe honor Grant/Revoke (default-deny) ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc(); Scheduler.CurrentPid = 1;
        ulong tp = Create("P");
        Ipc.TestOnly_SetActive(2, true);
        Scheduler.CurrentPid = 2;
        Check(Call(IpcSubscribeNum, tp, 0, 0, 0) == Eacces, "S12.1: Subscribe denied before grant");
        byte[] pl = new byte[] { 1, 2, 3, 4 };
        Check(Publish(tp, pl, 2) == Eacces, "S12.2: Publish denied before grant");
        Scheduler.CurrentPid = 1; // owner grants
        Check(Call(IpcAclNum, tp, 2, Ipc.AclSubscribe, 0) == Ok, "S12.3: grant Subscribe");
        Scheduler.CurrentPid = 2;
        Check(Call(IpcSubscribeNum, tp, 0, 0, 0) == Ok, "S12.4: Subscribe ok after grant");
        Check(Publish(tp, pl, 2) == Eacces, "S12.5: Publish still denied (Subscribe != Publish)");
        Scheduler.CurrentPid = 1;
        Check(Call(IpcAclNum, tp, 2, Ipc.AclPublish, 0) == Ok, "S12.6: grant Publish");
        Scheduler.CurrentPid = 2;
        Check(Publish(tp, pl, 2) >= 0, "S12.7: Publish ok after grant (MessageId >= 0)");
        Scheduler.CurrentPid = 1; // owner revokes Subscribe
        Check(Call(IpcAclNum, tp, 2, Ipc.AclSubscribe, 1) == Ok, "S12.8: revoke Subscribe");
        Scheduler.CurrentPid = 2;
        Check(Call(IpcSubscribeNum, tp, 0, 0, 0) == Eacces, "S12.9: Subscribe denied after revoke");
        Scheduler.CurrentPid = 1;
        Check(Call(IpcAclNum, tp, 2, Ipc.AclPublish, 1) == Ok, "S12.10: revoke Publish");
        Scheduler.CurrentPid = 2;
        Check(Publish(tp, pl, 2) == Eacces, "S12.11: Publish denied after revoke");

        // ---- S13. Existing IPC syscalls 0x83-0x8A unchanged ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc(); Scheduler.CurrentPid = 1;
        ulong te = Create("E");
        Check(te != 0, "S13.1: 0x83 CREATE still returns a handle");
        Check(Call(IpcSubscribeNum, te, 0, 0, 0) == Ok, "S13.2: 0x85 SUBSCRIBE (owner) ok");
        byte[] msg = new byte[] { 9, 8, 7 };
        long mid = Publish(te, msg, 1);
        Check(mid >= 0, "S13.3: 0x87 PUBLISH returns MessageId >= 0");
        byte[] dest = new byte[16];
        byte[] view = new byte[24];
        long rr;
        fixed (byte* d = dest) fixed (byte* o = view)
            rr = (long)Syscalls.TestIpc(IpcReceiveNum, te, (ulong)d, (ulong)dest.Length, (ulong)o, 0);
        Check(rr == Ok, "S13.4: 0x88 RECEIVE ok");
        ulong delivery = 0;
        for (int k = 0; k < 8; k++) delivery |= ((ulong)view[8 + k]) << (k * 8);
        Check(Call(IpcAckNum, delivery, 0, 0, 0) == Ok, "S13.5: 0x89 ACK ok");
        Check(Call(IpcDestroyNum, te, 0, 0, 0) == Ok, "S13.6: 0x84 DESTROY ok");

        Console.WriteLine();
        return failures;
    }
}