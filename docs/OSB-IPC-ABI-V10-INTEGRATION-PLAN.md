# OSB IPC — ABI v10 and OSBKT Integration Plan

**Card:** 3.1 (integration plan)
**Status:** **ABI v10 IMPLEMENTED** (kernel dispatch + OSBKT + `ABI.md`, Phase 3);
**ABI v11 IMPLEMENTED** (IPC ACL Grant/Revoke `8Bh`, Phase 3C — public surface of
the phase-3B internal ACL).
**ACL enforcement is IMPLEMENTED** (internal default-deny broker in phase 3B;
public Grant/Revoke syscall in phase 3C). Ring 3 end-to-end validation (Phase 3D)
is **NOT STARTED** — see §7.
**Depends on:** Kernel IPC core (Phase 1, `Processes/Ipc*.cs`) — complete and validated.

This plan describes how to expose the internal IPC core to Ring 3 **without leaving
the Kernel and OSBKT inconsistent**. It must be executed as one atomic change set
(kernel dispatch + ABI bump + OSBKT + `ABI.md`) — never piecemeal.

---

## 1. Why an ABI bump is required

- The Ring 3 ABI is `INT 21h`, function in `AH`, args in `RDI/RSI/RDX/RCX`, result
  in `RAX` (`osbkt/docs/ABI.md`, v9). IPC needs new function numbers.
- The frozen error space is `-1..-8`. Phase 1 introduces `QueueFull` and `Eagain`,
  which have **no** v9 code. Exposing them requires extending the error space.
- Therefore IPC requires **ABI v10**: new `AH` values, two new error codes, and a
  documented handle/encoding contract. `AbiVersion` and `ABI.md` must change together.

**Migration impact:** existing programs never call the new `AH` values and are
unaffected. Programs that gate on `GETABI` and want IPC must require `>= 10`. No v9
behavior changes.

## 2. Proposed syscall surface (v10)

Free `AH` range today includes `0x83-0xFF`. **Ratified and implemented** allocation
(kernel `Cpu/Syscalls.Ipc.cs`, OSBKT `Syscall.Ipc.cs`, `osbkt/docs/ABI.md`):

| AH | Operation | Args | Result |
|---|---|---|---|
| `0x83` | `IPC_CREATE` | RDI=name ptr, RSI=len (1..31), AL=flags (bit0 system) | RAX=TopicHandle (u64) / neg error |
| `0x84` | `IPC_DESTROY` | RDI=TopicHandle | 0 / neg error |
| `0x85` | `IPC_SUBSCRIBE` | RDI=TopicHandle | 0 / neg error |
| `0x86` | `IPC_UNSUBSCRIBE` | RDI=TopicHandle | 0 / neg error |
| `0x87` | `IPC_PUBLISH` | RDI=TopicHandle, RSI=payload ptr, RDX=len | RAX=MessageId (u64) / neg error |
| `0x88` | `IPC_RECEIVE` | RDI=TopicHandle, RSI=dest, RDX=cap, RCX=out 24-byte view | 0 / -10 EAGAIN / neg error |
| `0x89` | `IPC_ACK` | RDI=DeliveryHandle | 0 / neg error |
| `0x8A` | `IPC_FAIL` | RDI=DeliveryHandle, AL=transient | 0 / neg error |
| `0x8B` | `IPC_ACL` (v11) | RDI=TopicHandle, RSI=target PID, RDX=mask (u32), AL=subop | 0 / neg error |

`ACL` management is **implemented**: the internal default-deny broker (phase 3B)
plus the public `0x8B IPC_ACL` Grant/Revoke syscall (phase 3C, ABI v11). `AL=0`
Grant, `AL=1` Revoke (other → `-5`). Only Publish (bit 0) and Subscribe (bit 1)
permissions exist; the owner and Kernel are implicit. See §9 for the enforced
semantics. No Query/list, Manage, delegation, or discovery is exposed.

## 3. Kernel dispatch changes (future)

- Add a `Syscalls.Ipc.cs` partial with `IpcCreateTopic`, `IpcPublish`, … mirroring
  `Syscalls.Process.cs` style.
- Every pointer arg validated with `UserPtr` (A7) **before** any copy; bad range →
  `-1 EFAULT`, never a Ring 0 fault.
- The caller PID is `Scheduler.Get(Scheduler.Current).Pid` (never from the request).
- Map `IpcStatus` → ABI: `Ok→0`, `Efault→-1`, `Eacces→-3`, `Enoent→-4`,
  `Einval→-5`, `Enomem→-6`, `QueueFull→-9 (new)`, `Eagain→-10 (new)`.
- Register the new `AH` cases in the `Syscalls.Handle` switch.

## 4. OSBKT changes (future)

- Add `osbkt/Syscall.Ipc.cs` with `Osb.Ipc` wrappers over the new `AH` values
  (transport stays `osb_syscall`, RAX = `AH<<8|AL`).
- Public API (illustrative): `CreateTopic/DestroyTopic/Subscribe/Unsubscribe/
  Publish/Receive/Ack/Polld`. Handles exposed as `ulong` (index+generation).
- No direct `INT 21h` outside OSBKT.

## 5. ABI documentation (future)

Update `osbkt/docs/ABI.md`: header version → 10, new function table rows, new error
codes `-9 QueueFull`, `-10 Eagain`, handle encoding (index+generation), and the
byte-string/pointer rules IPC reuses. Update any `GETABI` consumers.

## 6. Consistency rule (mandatory)

The ABI bump, kernel dispatch, OSBKT wrappers, and `ABI.md` land in **one** change.
Do not add a syscall the OSBKT does not wrap, or document a code the kernel does not
return. Until then, the IPC core stays internal (Phase 1).

## 7. Sequencing and current status

1. ~~Ratify open questions (ACL, blocking Receive, ID exhaustion, error-code values).~~
   **Partially done:** error codes, blocking Receive (deferred), and the ABI surface
   are ratified. **ACL model (Q-A1/A2/A3) ratified and implemented** (phase 3B
   internal broker + phase 3C `8Bh` public syscall).
2. **DONE (Phase 3):** kernel dispatch + ABI v10 + OSBKT + `ABI.md` landed together.
3. **DONE (Phase 2, commit `fba0e9e`):** `Ipc.OnProcessExit` wired into
   `Scheduler.Release` (`Processes/Scheduler.cs:271`); `AdvanceRetries` wired into
   IRQ0 (`Cpu/Interrupts.cs:148`). (An earlier Phase 3 report wrongly called these
   "deferred"; source and history confirm they are present.)
4. **DONE (Phase 3B, commit `2016427`):** internal default-deny ACL broker —
   fixed-capacity per-topic explicit grantees, owner/Kernel implicit authority,
   Grant/Revoke, process-exit grant cleanup.
5. **DONE (Phase 3C):** public `8Bh IPC_ACL` Grant/Revoke syscall + ABI v11 +
   OSBKT `GrantTopicPermission`/`RevokeTopicPermission` + `ABI.md`.
6. **NOT STARTED (Phase 3D):** Ring 3 end-to-end test (QEMU) exercising
   publish/receive/ack **and** ACL Grant/Revoke across processes. No such test
   exists; QEMU boot to `login:` is **not** IPC/ACL validation.

## 9. Authorization / ACL status (implemented)

- **Ratified policy:** default-deny; separate `Create`/`Publish`/`Subscribe`/`Manage`
  capabilities; explicit grants; Kernel-derived PID; dynamic ownership = creator;
  system topics Kernel-managed.
- **Implementation status:** **IMPLEMENTED.** Phase 3B added a fixed-capacity
  per-topic ACL (8 explicit grantees; owner + Kernel implicit; Publish/Subscribe
  bits only) with internal `Grant`/`Revoke` and default-deny enforcement in
  `Subscribe`/`Publish`; process-exit grant cleanup runs in `Ipc.OnProcessExit`.
  Phase 3C exposes Grant/Revoke to Ring 3 via `8Bh IPC_ACL` (ABI v11). The syscall
  only decodes and delegates — policy stays in the broker.
- **Effective behavior (verified in source):**
  - `CREATE` (`Ipc.Registry.cs`): system topic ⇒ Kernel only (`EACCES` for Ring 3);
    dynamic topic owner = caller; ACL cleared on slot reuse.
  - `PUBLISH` (`Ipc.Publish.cs`): system ⇒ Kernel only; dynamic ⇒ owner/Kernel or a
    grantee holding **Publish** (default-deny).
  - `DESTROY` (`Ipc.Registry.cs`): system ⇒ Kernel only; dynamic ⇒ owner or Kernel.
  - `SUBSCRIBE` (`Ipc.Registry.cs`): **default-deny** — owner/Kernel or a grantee
    holding **Subscribe**; idempotent per (PID, Topic).
  - `UNSUBSCRIBE`/`RECEIVE`/`ACK`/`FAIL`: own subscription/delivery only.
  - `IPC_ACL` (`Syscalls.Ipc.cs` `HandleIpcAcl` → `Ipc.Grant`/`Ipc.Revoke`):
    owner/Kernel only; target must be Ready (`-4` otherwise); pid 0 → `-5`;
    unsupported mask bits → `-5`; zero mask → idempotent `0` (no entry); repeat
    grant ORs; full → `-6`; revoke idempotent; clearing Subscribe cancels deliveries.
- **Not implemented (out of scope):** ACL Query/list, Manage/delegation, topic
  discovery, user/group authorization. Ring 3 end-to-end validation is Phase 3D.

## 8. Non-goals

This plan does not implement anything. No syscall number, ABI version, or OSBKT API is
changed by the Phase 1 milestone.