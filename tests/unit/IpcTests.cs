// Host-side unit tests for the Kernel IPC core (Card 3.1, Phase 1 + Phase 3B ACL).
//
// Exercises the ACTUAL implementation (Processes/Ipc*.cs, linked into this
// assembly) through its internal contract. Allocation goes through the test
// stub allocator (Stubs/Kernel.cs) so allocation-failure paths can be injected.
// The grant-target liveness predicate is stubbed (Stubs/IpcTargetState.cs) just
// like the allocator; the ACL representation/authorization/Grant/Revoke/cleanup
// are the real linked code. No QEMU, no NativeAOT: runs in <1 s.
using System;
using Osb.Kernel.Processes;

namespace Osb.Kernel.Unit;

internal static unsafe class IpcTests
{
    private static int failures;

    private static void Check(bool ok, string name)
    {
        if (ok) Console.WriteLine($"PASS: {name}");
        else { failures++; Console.WriteLine($"FAIL: {name}"); }
    }

    private static IpcHandle MakeTopic(ulong pid, string name, bool system = false)
    {
        byte* buf = stackalloc byte[32];
        for (int i = 0; i < 32; i++) buf[i] = 0;
        for (int i = 0; i < name.Length && i < 31; i++) buf[i] = (byte)name[i];
        IpcHandle h;
        var st = Ipc.CreateTopic(pid, buf, name.Length, system, out h);
        Check(st == IpcStatus.Ok, $"CreateTopic({name},pid={pid},sys={system}) == Ok");
        return h;
    }

    private static IpcStatus PublishBytes(ulong pid, IpcHandle topic, int len, out ulong mid)
    {
        byte[] payload = new byte[len];
        for (int i = 0; i < len; i++) payload[i] = (byte)(i & 0xFF);
        fixed (byte* pp = payload)
            return Ipc.Publish(pid, topic, pp, len, out mid);
    }

    private static IpcStatus ReceiveInto(ulong pid, IpcHandle topic, byte[] dest, out IpcDeliveryView view)
    {
        fixed (byte* dp = dest)
            return Ipc.Receive(pid, topic, dp, dest.Length, out view);
    }

    // Grant Subscribe (as owner) to a subPid and subscribe it. ownerPid must be
    // the topic owner (or 0 for the Kernel).
    private static void SubscribeAs(ulong ownerPid, ulong subPid, IpcHandle topic, string label)
    {
        Ipc.TestOnly_SetActive(subPid, true);
        var g = Ipc.Grant(ownerPid, topic, subPid, Ipc.AclSubscribe);
        Check(g == IpcStatus.Ok, $"{label}: grant Subscribe to pid {subPid}");
        Check(Ipc.Subscribe(subPid, topic) == IpcStatus.Ok, $"{label}: pid {subPid} subscribes");
    }

    public static int Run()
    {
        failures = 0;

        // ==== A. Topic creation, ownership, system-topic protection ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle sys = MakeTopic(0, "SYS", system: true);
        IpcHandle dyn = MakeTopic(7, "DYN");
        Check(Ipc.TestOnly_Topic(0, out ulong sOwner, out uint sFlags, out _, out uint sGen) && sOwner == 0 && (sFlags & 1) != 0 && sGen != 0,
            "A1: system topic owned by Kernel (pid 0), system flag set");
        Check(Ipc.TestOnly_Topic(1, out ulong dOwner, out _, out _, out _) && dOwner == 7,
            "A2: dynamic topic owned by creator's actual pid (7)");
        byte* nm = stackalloc byte[8]; nm[0] = (byte)'X'; nm[1] = 0;
        IpcHandle bad;
        Check(Ipc.CreateTopic(7, nm, 1, true, out bad) == IpcStatus.Eacces, "A3: Ring 3 cannot create system topic");
        Check(Ipc.CreateTopic(7, nm, 1, false, out _) == IpcStatus.Ok, "A4: create dynamic topic X");
        Check(Ipc.Subscribe(7, new IpcHandle(0, 999)) == IpcStatus.Enoent, "A5: stale generation handle rejected");

        // ==== B. Subscription uniqueness (idempotent) ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle t = MakeTopic(1, "T");
        SubscribeAs(1, 2, t, "B");
        Check(Ipc.Subscribe(2, t) == IpcStatus.Ok, "B2: repeated Subscribe Ok (idempotent, D26)");
        Check(Ipc.TestOnly_FindSub(2, 0) >= 0, "B3: exactly one subscription exists for (pid2,topic)");
        int subCount = 0;
        for (int i = 0; i < 64; i++) if (Ipc.TestOnly_Sub(i, out _, out _, out _, out _, out _, out _, out _)) subCount++;
        Check(subCount == 1, "B4: no duplicate delivery stream created");

        // ==== C. Multiple independent subscribers; Message ID vs Delivery ID ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tc = MakeTopic(1, "C");
        SubscribeAs(1, 2, tc, "C");
        SubscribeAs(1, 3, tc, "C");
        Check(PublishBytes(1, tc, 16, out ulong mid) == IpcStatus.Ok, "C2: publish Ok (owner)");
        Check(Ipc.TestOnly_Message(0, out ulong mid2, out int msize, out int mref, out _) && mid2 == mid && msize == 16 && mref == 2,
            "C3: one message, refcount 2 (two deliveries)");
        int d2 = Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.Queued);
        int d3 = Ipc.TestOnly_FindDelivery(3, 0, (int)IpcDeliveryState.Queued);
        Check(d2 >= 0 && d3 >= 0, "C4: one queued delivery per subscriber");
        Check(Ipc.TestOnly_Delivery(d2, out _, out _, out uint m2, out _, out _, out uint g2) && g2 != 0, "C5: delivery has a handle");
        Check(Ipc.TestOnly_Delivery(d3, out _, out _, out uint m3, out _, out _, out uint g3) && g3 != 0, "C6: delivery has a handle");
        Check(m2 == 0 && m3 == 0 && g2 != g3, "C7: distinct Delivery IDs, same Message (index 0)");

        // ==== D. Successful atomic fan-out + Receive + explicit ACK ====
        byte[] buf = new byte[32];
        Check(ReceiveInto(2, tc, buf, out IpcDeliveryView v2) == IpcStatus.Ok && v2.MessageId == mid && v2.Size == 16,
            "D1: subscriber 2 receives the message (copy)");
        Check(Ipc.TestOnly_Delivery(d2, out _, out _, out _, out int st2, out int at2, out _) && st2 == (int)IpcDeliveryState.InFlight && at2 == 1,
            "D2: delivery is InFlight after receive (attempt 1)");
        Check(Ipc.TestOnly_Sub(Ipc.TestOnly_FindSub(2, 0), out _, out _, out int q2, out int if2, out _, out _, out _) && q2 == 0 && if2 == 1,
            "D3: receive does not ack (InFlight=1, Queued=0)");
        Check(Ipc.Ack(2, v2.Delivery) == IpcStatus.Ok, "D4: explicit ACK Ok");
        Check(Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.InFlight) < 0, "D5: ACK frees the delivery (no InFlight left)");
        Check(Ipc.TestOnly_Message(0, out _, out _, out int refAfterAck, out uint genAfterAck) && refAfterAck == 1 && genAfterAck != 0,
            "D6: message retained while another delivery references it");

        // ==== E. Non-blocking Receive with nothing available ====
        Check(ReceiveInto(2, tc, buf, out _) == IpcStatus.Eagain, "E1: non-blocking receive empty -> Eagain");

        // ==== F. Invalid and foreign ACK ====
        Check(Ipc.Ack(2, new IpcHandle(0, 999)) == IpcStatus.Enoent, "F1: invalid handle ACK -> Enoent");
        Check(ReceiveInto(3, tc, buf, out IpcDeliveryView v3) == IpcStatus.Ok, "F2: subscriber 3 receives");
        Check(Ipc.Ack(2, v3.Delivery) == IpcStatus.Eacces, "F3: foreign ACK (pid2 on pid3 delivery) -> Eacces");
        Check(Ipc.Ack(3, v3.Delivery) == IpcStatus.Ok, "F4: owner ACK Ok");

        // ==== G. QueueFull with NO partial publication ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tf = MakeTopic(1, "F");
        SubscribeAs(1, 2, tf, "G");
        for (int i = 0; i < IpcLimits.QueueDepth; i++)
            Check(PublishBytes(1, tf, 4, out _) == IpcStatus.Ok, $"G2.{i}: fill A queue ({i + 1})");
        SubscribeAs(1, 3, tf, "G");
        int msgsBefore = 0; Ipc.TestOnly_Counts(out _, out _, out msgsBefore, out _, out _, out _, out _);
        Check(PublishBytes(1, tf, 4, out _) == IpcStatus.QueueFull, "G4: publish rejected QueueFull when A is full");
        int msgsAfter; Ipc.TestOnly_Counts(out _, out _, out msgsAfter, out _, out _, out _, out _);
        Check(msgsAfter == msgsBefore, "G5: QueueFull created no message (no partial fan-out)");
        Check(Ipc.TestOnly_FindDelivery(3, 0, (int)IpcDeliveryState.Queued) < 0, "G6: B received nothing from the rejected publish");

        // ==== H. Allocation failure and complete rollback ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle th = MakeTopic(1, "H");
        SubscribeAs(1, 2, th, "H");
        Kernel.ResetAlloc(); Kernel.FailNext();
        Check(PublishBytes(1, th, 8, out _) == IpcStatus.Enomem, "H2: publish fails Enomem on payload alloc");
        Ipc.TestOnly_Counts(out _, out _, out int mH, out int dH, out long pbH, out _, out _);
        Check(mH == 0 && dH == 0 && pbH == 0, "H3: no message/delivery/payload after failed payload alloc");
        Kernel.ResetAlloc(); Kernel.FailOnAllocCall = 2;
        Check(PublishBytes(1, th, 8, out _) == IpcStatus.Enomem, "H4: publish fails Enomem on descriptor growth");
        Ipc.TestOnly_Counts(out _, out _, out int mH2, out int dH2, out long pbH2, out _, out _);
        Check(mH2 == 0 && dH2 == 0 && pbH2 == 0, "H5: rollback freed payload, no message/delivery, no payload bytes");
        Kernel.ResetAlloc();
        Check(PublishBytes(1, th, 8, out _) == IpcStatus.Ok, "H6: publish works after recovery");

        // ==== I. Retry: max 3 attempts, same Delivery ID, no extra queue slot ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle ti = MakeTopic(1, "I");
        SubscribeAs(1, 2, ti, "I");
        Check(PublishBytes(1, ti, 4, out _) == IpcStatus.Ok, "I2: publish");
        int dCount0; Ipc.TestOnly_Counts(out _, out _, out _, out dCount0, out _, out _, out _);
        Check(ReceiveInto(2, ti, buf, out IpcDeliveryView vi) == IpcStatus.Ok, "I3: receive (attempt 1)");
        Check(Ipc.FailDelivery(2, vi.Delivery, true, 0) == IpcStatus.Ok, "I4: transient failure -> retry");
        Check(Ipc.TestOnly_Sub(Ipc.TestOnly_FindSub(2, 0), out _, out _, out int qI, out int ifI, out int rpI, out _, out _) && qI + ifI + rpI == 1,
            "I5: retry consumes no extra capacity (total still 1)");
        int dCount1; Ipc.TestOnly_Counts(out _, out _, out _, out dCount1, out _, out _, out _);
        Check(dCount1 == dCount0, "I6: retry did not allocate a new delivery slot");
        Check(Ipc.AdvanceRetries(100) == 1, "I7: backoff elapsed -> requeue");
        Check(ReceiveInto(2, ti, buf, out vi) == IpcStatus.Ok, "I8: receive (attempt 2)");
        Check(Ipc.FailDelivery(2, vi.Delivery, true, 200) == IpcStatus.Ok && Ipc.AdvanceRetries(300) == 1, "I9: second retry");
        Check(ReceiveInto(2, ti, buf, out vi) == IpcStatus.Ok, "I10: receive (attempt 3)");
        Check(Ipc.TestOnly_Delivery((int)vi.Delivery.Index, out _, out _, out _, out _, out int att3, out _) && att3 == 3, "I11: third attempt recorded");
        Check(Ipc.FailDelivery(2, vi.Delivery, true, 400) == IpcStatus.Ok, "I12: third failure -> terminal (no more retries)");
        int dTerm = Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.TerminalFail);
        Check(dTerm >= 0, "I13: delivery is TerminalFail (tombstone)");
        Check(ReceiveInto(2, ti, buf, out _) == IpcStatus.Eagain, "I14: no redelivery after terminal");
        Ipc.TestOnly_Counts(out _, out _, out _, out _, out long pbI, out int lmI, out int ldI);
        Check(pbI == 0 && lmI == 0 && ldI == 0, "I15: terminal released payload + message + active delivery accounting");
        Check(Ipc.AdvanceRetries(1000) == 0, "I16: no retry pending after terminal (timer fast-path returns 0)");

        // ==== J. Process termination cleanup (default-deny aware) ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle sysJ = MakeTopic(0, "SYSJ", system: true);
        IpcHandle dynJ = MakeTopic(5, "DYNJ");
        Check(Ipc.Subscribe(5, dynJ) == IpcStatus.Ok, "J1: owner subscribes to own dynamic topic");
        SubscribeAs(5, 6, dynJ, "J");
        Check(Ipc.Subscribe(6, sysJ) == IpcStatus.Eacces, "J2: Ring 3 cannot subscribe to a system topic (Kernel-only)");
        Check(PublishBytes(5, dynJ, 4, out _) == IpcStatus.Ok, "J3: owner publishes to dynamic");
        Check(PublishBytes(0, sysJ, 4, out _) == IpcStatus.Ok, "J4: kernel publishes to system");
        Ipc.OnProcessExit(5);
        Check(Ipc.TestOnly_Topic(1, out _, out _, out _, out uint dynGen) && dynGen == 0, "J5: dynamic topic destroyed on owner exit");
        Check(Ipc.TestOnly_Topic(0, out _, out _, out _, out uint sysGen) && sysGen != 0, "J6: system topic survives");
        Check(Ipc.TestOnly_FindSub(5, 1) < 0, "J7: exiting owner's subscription removed");
        Check(Ipc.TestOnly_FindSub(6, 1) < 0, "J8: subscriber on destroyed topic removed");
        Check(Ipc.TestOnly_FindSub(6, 0) < 0, "J9: no Ring 3 subscription on system topic exists");
        Check(Ipc.TestOnly_FindDelivery(5, 1, (int)IpcDeliveryState.Queued) < 0 && Ipc.TestOnly_FindDelivery(6, 1, (int)IpcDeliveryState.Queued) < 0,
            "J11: deliveries on destroyed topic cancelled");

        // ==== K. Stale handle rejection after destroy/reuse ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tk = MakeTopic(1, "K");
        SubscribeAs(1, 2, tk, "K");
        Check(Ipc.DestroyTopic(1, tk) == IpcStatus.Ok, "K2: owner destroys topic");
        Check(Ipc.Subscribe(2, tk) == IpcStatus.Enoent, "K3: stale topic handle after destroy -> Enoent");
        Check(PublishBytes(1, tk, 4, out _) == IpcStatus.Enoent, "K4: publish to stale handle -> Enoent");
        IpcHandle tk2 = MakeTopic(1, "K2");
        Check(tk2.Index == tk.Index && tk2.Generation != tk.Generation, "K5: slot reused with a new generation");
        Check(Ipc.Subscribe(2, tk) == IpcStatus.Enoent, "K6: old handle still rejected after slot reuse");

        // ==== L. Resource accounting returns to zero after full cleanup ====
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tl = MakeTopic(1, "L");
        SubscribeAs(1, 2, tl, "L");
        SubscribeAs(1, 3, tl, "L");
        Check(PublishBytes(1, tl, 32, out _) == IpcStatus.Ok, "L2: publish");
        Ipc.TestOnly_Counts(out _, out _, out _, out _, out long pbL, out int lmL, out int ldL);
        Check(pbL == 32 && lmL == 1 && ldL == 2, "L3: accounting reflects payload + 1 message + 2 active deliveries");
        Ipc.OnProcessExit(2);
        Ipc.OnProcessExit(3);
        Ipc.DestroyTopic(1, tl);
        Ipc.TestOnly_Counts(out _, out _, out _, out _, out long pbL2, out int lmL2, out int ldL2);
        Check(pbL2 == 0 && lmL2 == 0 && ldL2 == 0, "L4: all resources reclaimed after cleanup");

        // ==== M. Handle codec + ABI error-value mapping (v10 contract) ====
        Check(new IpcHandle(0, 0).IsNone, "M1: generation 0 is the none handle");
        Check(!new IpcHandle(0, 1).IsNone, "M2: generation 1 is a live handle");
        ulong[] idxs = { 0u, 1u, 7u, 255u, 65535u, 4294967295u };
        ulong[] gens = { 1u, 2u, 255u, 65535u, 4294967295u };
        bool codecOk = true;
        for (int a = 0; a < idxs.Length; a++)
            for (int b = 0; b < gens.Length; b++)
            {
                var h = new IpcHandle((uint)idxs[a], (uint)gens[b]);
                var back = IpcHandle.FromU64(h.ToU64());
                if (back.Index != h.Index || back.Generation != h.Generation) codecOk = false;
            }
        Check(codecOk, "M3: ToU64/FromU64 round-trips index+generation");
        Check(new IpcHandle(3, 9).ToU64() == ((ulong)9 << 32 | 3), "M4: handle packs generation high, index low");
        Check((int)IpcStatus.Ok == 0 && (int)IpcStatus.Efault == -1 && (int)IpcStatus.Enosys == -2
            && (int)IpcStatus.Eacces == -3 && (int)IpcStatus.Enoent == -4 && (int)IpcStatus.Einval == -5
            && (int)IpcStatus.Enomem == -6 && (int)IpcStatus.Eintr == -7 && (int)IpcStatus.Ebadf == -8
            && (int)IpcStatus.QueueFull == -9 && (int)IpcStatus.Eagain == -10, "M5: IpcStatus values match the v10 ABI error space");

        RunAcl();

        Console.WriteLine();
        if (failures == 0) { Console.WriteLine("IPC: ALL TESTS PASSED"); return 0; }
        Console.WriteLine($"IPC: {failures} TEST(S) FAILED");
        return failures;
    }

    // ==== N. ACL (Phase 3B) ====
    private static void RunAcl()
    {
        byte[] buf = new byte[32];

        // ---- N1. Representation, capacity, memory ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        int tsize = Ipc.TestOnly_TopicSize();
        Console.WriteLine($"INFO: sizeof(IpcTopic) = {tsize} bytes; max registry = {64 * tsize} bytes ({((64 * tsize + 4095) / 4096)} frames)");
        Check(tsize > 56, $"N1.1: IpcTopic grew to hold the embedded ACL ({tsize} > 56)");
        Check(64 * tsize <= 16 * 1024, "N1.2: max topic registry (64 descriptors) stays within 16 KiB");
        IpcHandle ta = MakeTopic(1, "A");
        Check(Ipc.TestOnly_AclCount(0) == 0, "N1.3: empty ACL on a fresh topic");
        // Owner and Kernel consume no entries.
        Ipc.TestOnly_SetActive(2, true);
        Check(Ipc.Grant(1, ta, 2, Ipc.AclPublish) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 1, "N1.4: one explicit grantee = one entry");
        Check(Ipc.Grant(1, ta, 1, Ipc.AclPublish) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 1, "N1.5: grant to owner is a no-op (no entry)");
        Check(Ipc.Grant(1, ta, 0, Ipc.AclPublish) == IpcStatus.Einval && Ipc.TestOnly_AclCount(0) == 1, "N1.6: grant to Kernel pid 0 rejected (no entry)");
        // Fill to capacity with distinct PIDs (pid 2 already present -> 7 more).
        for (ulong p = 3; p <= 10; p++) Ipc.TestOnly_SetActive(p, true);
        Check(Ipc.Grant(1, ta, 3, Ipc.AclPublish) == IpcStatus.Ok, "N1.7: grantee 3");
        Check(Ipc.Grant(1, ta, 4, Ipc.AclPublish) == IpcStatus.Ok, "N1.8: grantee 4");
        Check(Ipc.Grant(1, ta, 5, Ipc.AclPublish) == IpcStatus.Ok, "N1.9: grantee 5");
        Check(Ipc.Grant(1, ta, 6, Ipc.AclPublish) == IpcStatus.Ok, "N1.10: grantee 6");
        Check(Ipc.Grant(1, ta, 7, Ipc.AclPublish) == IpcStatus.Ok, "N1.11: grantee 7");
        Check(Ipc.Grant(1, ta, 8, Ipc.AclPublish) == IpcStatus.Ok, "N1.11b: grantee 8");
        Check(Ipc.Grant(1, ta, 9, Ipc.AclPublish) == IpcStatus.Ok, "N1.11c: grantee 9 (8th entry)");
        Check(Ipc.TestOnly_AclCount(0) == IpcLimits.MaxAclEntries, "N1.12: ACL at capacity (8)");
        Check(Ipc.Grant(1, ta, 10, Ipc.AclPublish) == IpcStatus.Enomem, "N1.13: 9th distinct grantee -> Enomem");
        // Duplicate grant does not consume another slot.
        Check(Ipc.Grant(1, ta, 2, Ipc.AclSubscribe) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 8, "N1.14: repeat grant ORs, no new entry");
        // Final revoke frees the entry for reuse.
        Check(Ipc.Revoke(1, ta, 2, Ipc.AclPublish | Ipc.AclSubscribe) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 7, "N1.15: final revoke frees entry");
        Check(Ipc.Grant(1, ta, 10, Ipc.AclPublish) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 8, "N1.16: freed entry reused");

        // ---- N2. Authorization matrix ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tx = MakeTopic(1, "X");           // owner pid 1
        Ipc.TestOnly_SetActive(2, true);
        Ipc.TestOnly_SetActive(3, true);
        // Owner: publish + subscribe.
        Check(PublishBytes(1, tx, 4, out _) == IpcStatus.Ok, "N2.1: owner can publish");
        Check(Ipc.Subscribe(1, tx) == IpcStatus.Ok, "N2.2: owner can subscribe");
        // Kernel: authority.
        Check(Ipc.Subscribe(0, tx) == IpcStatus.Ok, "N2.3: Kernel can subscribe");
        // Unauthorized process: denied both.
        Check(PublishBytes(2, tx, 4, out _) == IpcStatus.Eacces, "N2.4: unlisted process publish denied");
        Check(Ipc.Subscribe(2, tx) == IpcStatus.Eacces, "N2.5: unlisted process subscribe denied");
        // Explicit Publish only.
        Check(Ipc.Grant(1, tx, 2, Ipc.AclPublish) == IpcStatus.Ok, "N2.6: grant Publish to pid 2");
        Check(PublishBytes(2, tx, 4, out _) == IpcStatus.Ok, "N2.7: grantee can publish");
        Check(Ipc.Subscribe(2, tx) == IpcStatus.Eacces, "N2.8: Publish grant does not imply Subscribe");
        // Explicit Subscribe only.
        Check(Ipc.Grant(1, tx, 3, Ipc.AclSubscribe) == IpcStatus.Ok, "N2.9: grant Subscribe to pid 3");
        Check(Ipc.Subscribe(3, tx) == IpcStatus.Ok, "N2.10: grantee can subscribe");
        Check(PublishBytes(3, tx, 4, out _) == IpcStatus.Eacces, "N2.11: Subscribe grant does not imply Publish");
        // Handle possession is not authorization: a fresh topic handle held by pid 4.
        Ipc.TestOnly_SetActive(4, true);
        Check(Ipc.Subscribe(4, tx) == IpcStatus.Eacces, "N2.12: possessing the handle grants nothing");
        // System topic: Kernel-only.
        IpcHandle tsys = MakeTopic(0, "SYS", system: true);
        Check(PublishBytes(2, tsys, 4, out _) == IpcStatus.Eacces, "N2.13: Ring 3 cannot publish to system topic");
        Check(Ipc.Subscribe(2, tsys) == IpcStatus.Eacces, "N2.14: Ring 3 cannot subscribe to system topic");
        Check(PublishBytes(0, tsys, 4, out _) == IpcStatus.Ok, "N2.15: Kernel can publish to system topic");

        // ---- N3. Grant edge cases ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tg = MakeTopic(1, "G");
        Check(Ipc.Grant(2, tg, 2, Ipc.AclPublish) == IpcStatus.Eacces, "N3.1: non-owner cannot grant");
        Check(Ipc.Grant(1, tg, 0, Ipc.AclPublish) == IpcStatus.Einval, "N3.2: target pid 0 -> Einval");
        Check(Ipc.Grant(1, tg, 2, 0xFF) == IpcStatus.Einval, "N3.3: unsupported bits -> Einval");
        Check(Ipc.Grant(1, tg, 2, 0) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 0, "N3.4: zero-mask grant is an Ok no-op");
        Ipc.TestOnly_SetActive(2, true);
        Check(Ipc.Grant(1, tg, 2, Ipc.AclPublish) == IpcStatus.Ok, "N3.5: active Ready target accepted");
        Check(Ipc.Grant(1, tg, 3, Ipc.AclPublish) == IpcStatus.Enoent, "N3.6: Free/unknown target -> Enoent");
        // Zombie: PID resolves for lifecycle but is not Ready -> Enoent.
        Check(Ipc.Grant(1, tg, 9, Ipc.AclPublish) == IpcStatus.Enoent, "N3.7: Zombie (not Ready) target -> Enoent");
        Check(Ipc.Grant(1, tg, 1, Ipc.AclPublish) == IpcStatus.Ok && Ipc.TestOnly_AclCount(0) == 1, "N3.8: owner target no-op (still 1 entry)");
        Check(Ipc.Grant(1, tg, 2, Ipc.AclSubscribe) == IpcStatus.Ok, "N3.9: duplicate grant ORs Subscribe");
        Check(Ipc.TestOnly_FindAcl(0, 2) >= 0 && Ipc.TestOnly_AclCount(0) == 1, "N3.10: one entry per PID after OR");
        // Full capacity (pid 2 present -> fill 4..10 = 7 more -> 8; 11 overflows).
        for (ulong p = 4; p <= 11; p++) Ipc.TestOnly_SetActive(p, true);
        Check(Ipc.Grant(1, tg, 4, Ipc.AclPublish) == IpcStatus.Ok, "N3.11: fill 2");
        Check(Ipc.Grant(1, tg, 5, Ipc.AclPublish) == IpcStatus.Ok, "N3.12: fill 3");
        Check(Ipc.Grant(1, tg, 6, Ipc.AclPublish) == IpcStatus.Ok, "N3.13: fill 4");
        Check(Ipc.Grant(1, tg, 7, Ipc.AclPublish) == IpcStatus.Ok, "N3.14: fill 5");
        Check(Ipc.Grant(1, tg, 8, Ipc.AclPublish) == IpcStatus.Ok, "N3.15: fill 6");
        Check(Ipc.Grant(1, tg, 9, Ipc.AclPublish) == IpcStatus.Ok, "N3.16: fill 7");
        Check(Ipc.Grant(1, tg, 10, Ipc.AclPublish) == IpcStatus.Ok, "N3.17: fill 8 (capacity)");
        Check(Ipc.Grant(1, tg, 11, Ipc.AclPublish) == IpcStatus.Enomem, "N3.18: overflow -> Enomem");

        // ---- N4. Revoke semantics + teardown ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tr = MakeTopic(1, "R");
        Ipc.TestOnly_SetActive(2, true);
        Check(Ipc.Grant(1, tr, 2, Ipc.AclPublish | Ipc.AclSubscribe) == IpcStatus.Ok, "N4.1: grant both to pid 2");
        Check(Ipc.Revoke(2, tr, 2, Ipc.AclPublish) == IpcStatus.Eacces, "N4.2: non-owner cannot revoke");
        Check(Ipc.Revoke(1, tr, 2, Ipc.AclPublish) == IpcStatus.Ok, "N4.3: clear Publish");
        Check(Ipc.TestOnly_FindAcl(0, 2) >= 0, "N4.4: Subscribe retained (entry alive)");
        Check(PublishBytes(2, tr, 4, out _) == IpcStatus.Eacces, "N4.5: Publish now denied");
        Check(Ipc.Subscribe(2, tr) == IpcStatus.Ok, "N4.6: Subscribe still allowed");
        Check(Ipc.Revoke(1, tr, 99, Ipc.AclSubscribe) == IpcStatus.Ok, "N4.7: revoke absent grant is idempotent Ok");
        // Queue a delivery, then clear Subscribe -> teardown.
        Check(PublishBytes(1, tr, 4, out _) == IpcStatus.Ok, "N4.8: owner publishes (pid2 queued)");
        Check(Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.Queued) >= 0, "N4.9: queued delivery exists");
        Check(Ipc.Revoke(1, tr, 2, Ipc.AclSubscribe) == IpcStatus.Ok, "N4.10: clear Subscribe");
        Check(Ipc.TestOnly_FindSub(2, 0) < 0, "N4.11: subscription torn down");
        Check(Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.Queued) < 0, "N4.12: queued delivery canceled");
        Check(Ipc.TestOnly_AclCount(0) == 0, "N4.13: final permission freed the entry");
        Check(Ipc.Revoke(1, tr, 2, Ipc.AclPublish | Ipc.AclSubscribe) == IpcStatus.Ok, "N4.14: repeated revoke is safe");

        // InFlight + RetryPending cancellation.
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tr2 = MakeTopic(1, "R2");
        Ipc.TestOnly_SetActive(2, true);
        Ipc.Grant(1, tr2, 2, Ipc.AclSubscribe);
        Ipc.Subscribe(2, tr2);
        PublishBytes(1, tr2, 4, out _);
        Check(ReceiveInto(2, tr2, buf, out IpcDeliveryView vInf) == IpcStatus.Ok, "N4.15: receive -> InFlight");
        Ipc.Revoke(1, tr2, 2, Ipc.AclSubscribe);
        Check(Ipc.Ack(2, vInf.Delivery) == IpcStatus.Enoent, "N4.16: ACK after cancel -> Enoent");
        Check(Ipc.FailDelivery(2, vInf.Delivery, true, 0) == IpcStatus.Enoent, "N4.17: FAIL after cancel -> Enoent");

        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle tr3 = MakeTopic(1, "R3");
        Ipc.TestOnly_SetActive(2, true);
        Ipc.Grant(1, tr3, 2, Ipc.AclSubscribe);
        Ipc.Subscribe(2, tr3);
        PublishBytes(1, tr3, 4, out _);
        ReceiveInto(2, tr3, buf, out IpcDeliveryView vR);
        Ipc.FailDelivery(2, vR.Delivery, true, 0);   // -> RetryPending
        Check(Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.RetryPending) >= 0, "N4.18: delivery is RetryPending");
        Ipc.Revoke(1, tr3, 2, Ipc.AclSubscribe);
        Check(Ipc.TestOnly_FindDelivery(2, 0, (int)IpcDeliveryState.RetryPending) < 0, "N4.19: RetryPending delivery canceled");

        // ---- N5. Lifecycle cleanup ----
        Ipc.TestOnly_Reset(); Kernel.ResetAlloc();
        IpcHandle t5 = MakeTopic(1, "L5");
        Ipc.TestOnly_SetActive(2, true);
        Ipc.TestOnly_SetActive(3, true);
        Ipc.Grant(1, t5, 2, Ipc.AclPublish);
        Ipc.Grant(1, t5, 3, Ipc.AclSubscribe);
        Ipc.Subscribe(3, t5);
        Check(Ipc.TestOnly_AclCount(0) == 2, "N5.1: two grants recorded");
        Ipc.OnProcessExit(2);   // non-owner exit removes its grant + subscriptions
        Check(Ipc.TestOnly_FindAcl(0, 2) < 0, "N5.2: exiting process's grant removed");
        Check(Ipc.TestOnly_AclCount(0) == 1, "N5.3: other grant preserved");
        Ipc.OnProcessExit(1);   // owner exit destroys the topic
        Check(Ipc.TestOnly_Topic(0, out _, out _, out _, out uint g5) && g5 == 0, "N5.4: owner exit destroys dynamic topic");
        // System topic survives service termination.
        IpcHandle tsys5 = MakeTopic(0, "SYS5", system: true);
        Ipc.OnProcessExit(2);
        Check(Ipc.TestOnly_Topic((int)tsys5.Index, out _, out _, out _, out uint gsys) && gsys != 0, "N5.5: system topic survives Ring 3 exit");
        // Repeated cleanup is safe.
        Ipc.OnProcessExit(2);
        Ipc.OnProcessExit(3);
        Check(true, "N5.6: repeated cleanup is safe (no throw)");
        // Accounting returns to zero.
        Ipc.DestroyTopic(0, tsys5);
        Ipc.TestOnly_Counts(out _, out _, out _, out _, out long pb5, out int lm5, out int ld5);
        Check(pb5 == 0 && lm5 == 0 && ld5 == 0, "N5.7: accounting zero after full cleanup");
    }
}