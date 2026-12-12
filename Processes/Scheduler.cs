// Preemptive round-robin scheduler over a fixed table of task slots.
//
// Slot 0 is the console/shell (PID 1, kernel address space); the others are
// processes/jobs, each with its own kernel stack. A ring-3 process also owns
// a private address space (CR3) and a 2 MiB user block. The switch itself is
// done in assembly (osb_switch) and is only ever driven from the timer IRQ.

using System.Runtime;
using System.Runtime.CompilerServices;
using Osb.Kernel.Cpu;
using Osb.Kernel.Hardware;
using Osb.Kernel.Memory;
using Osb.Kernel.Sync;
#if TEST_HOST
using Osb.Kernel.Shell;
#endif

namespace Osb.Kernel.Processes;

// Outcome of Scheduler.SpawnUser, so the caller can explain the refusal.
internal enum SpawnResult
{
    Ok,
    NoSlot,          // every process slot is in use
    OutOfMemory,     // no room for a private 2 MiB block
    NotFound,        // no such file on A:
    BadImage         // not a valid OSBEXE image
}

    // Read-only snapshot of one task slot, for the "ps" listing and job control.
    internal unsafe struct TaskInfo
    {
        public ulong Pid;            // authoritative 64-bit process identity
        public int State;
    public ulong UserBlock;      // 2 MiB user block (phys), 0 for kernel tasks
    public byte* Name;           // ASCII, NUL-terminated
    public int NameLen;
}

internal static unsafe partial class Scheduler
{
    public const int Console = Layout.SlotConsole;   // the shell / console (PID 1)
    public const int Count = Layout.TaskCount;       // console + process slots

    // Argument string capacity for external programs (per slot). Holds up to
    // 128 bytes + NUL, matching the 6Ah argsLen cap and the 23h GETARGS cap
    // (cap 129 returns 128 chars).
    public const int ArgsCap = 130;

    // MEMGROW grants memory in 2 MiB steps up to a 16 MiB per-process limit, so
    // a slot needs at most 16 MiB / 2 MiB = 8 distinct blocks. Each block's
    // physical base is retained so it can be reclaimed on rollback and on
    // process exit (O8.12 M1); the old code kept only a frame count and could
    // never actually free the memory.
    public const int MaxUserBlocks = 8;

    // VMM metadata capacities (MM.2 final contract).
    // Per-address-space bounded arrays stored in per-slot fixed arrays.
    public const int MaxReservations = 32;   // VA reservations per address space
    public const int MaxMappings = 4096;     // page mappings per address space (exclusive arena owner)
    public const int MaxPdFrames = 2;        // dynamic PD frames per address space
    public const int MaxPtFrames = 8;        // dynamic PT frames per address space
    public const int MaxRegions = 16;        // per-slot memory region descriptors
    // MM.3 dedicated arena capacity (enforced per-slot, reserved when the arena is created):
    // 8 segments x 512 pages = 4096 mapping records; 1 PT frame per 2 MiB segment = 8 PT frames;
    // 8 PD entries fit in 1 PD frame, 2 reserved for headroom.
    public const int ArenaReservedMappings = 4096; // mapping records reserved for the MEMGROW arena
    public const int ArenaReservedPtFrames = 8;    // PT frames reserved for the MEMGROW arena
    public const int ArenaReservedPdFrames = 2;    // PD frames reserved for the MEMGROW arena

    internal unsafe struct TaskTable
    {
        public fixed ulong sp[Count];             // saved kernel SP (osb_switch)
        public fixed ulong pid[Count];            // authoritative 64-bit PID
        public fixed ulong ppid[Count];           // parent PID (0 = none)
        public fixed int state[Count];
        public fixed int kind[Count];
        public fixed int fg[Count];               // 1 = foreground job
        public fixed int exitCode[Count];
        public fixed ulong arg[Count];            // kind-specific (user entry RIP)
        public fixed ulong cr3[Count];            // address space (page table root)
        public fixed ulong fsbase[Count];         // user FS base (thread pointer), 0 = kernel task
        public fixed ulong ublock[Count];         // 2 MiB user block (phys), 0 if none
        public fixed ulong ptphys[Count];         // 3 page-table frames (phys), 0 if none
        public fixed ulong round[Count];          // demo: rounds printed
        public fixed ulong deadline[Count];       // demo: next print tick
        public fixed byte name[Count * Layout.MaxName];
        public fixed byte args[Count * ArgsCap];  // external programs: argument string
        public fixed int sessionId[Count];        // 0 = kernel task; else user session id
        public fixed int uid[Count];              // effective uid (0 = root, -1 = none)
        public fixed int realUid[Count];          // session user's real uid (fixed on sudo)
        public fixed int gid[Count];              // group id
        public fixed int fhInode[Count * 8];          // file handle: inode
        public fixed int fhOff[Count * 8];            // file handle: offset
        public fixed int fhSize[Count * 8];           // file handle: size
        public fixed int fhUsed[Count * 8];           // file handle: in use
        public fixed int fhWrite[Count * 8];          // file handle: 1 = write mode
        public fixed int stdoutH[Count];              // per-task stdout handle (-1 = VGA)
        public fixed int stdinH[Count];               // per-task stdin handle (-1 = console)
        public fixed int userFrames[Count];           // additional user frames (4 KiB each) beyond base 2 MiB
        // MEMGROW block ownership (O8.12 M1): per slot, up to MaxUserBlocks
        // (base phys, frame count) pairs plus the active block count. userFrames
        // stays the running total (for the query/limit); these arrays are the
        // ownership handles Free needs to reclaim the frames.
        public fixed ulong userBlocks[Count * MaxUserBlocks];
        public fixed int userBlockFrames[Count * MaxUserBlocks];
        public fixed int userBlockCount[Count];
        // VMM metadata (MM.2): per-slot bounded tracking arrays. Each slot
        // owns its own VMM metadata; there is no global registry.
        // VA reservations: base + size, sorted by base.
        public fixed ulong vmmReserveBase[Count * MaxReservations];
        public fixed ulong vmmReserveSize[Count * MaxReservations];
        public fixed int vmmReserveCount[Count];
        // Page mappings: VA + phys + prot, one record per 4 KiB page.
        public fixed ulong vmmMapVa[Count * MaxMappings];
        public fixed ulong vmmMapPhys[Count * MaxMappings];
        public fixed byte vmmMapProt[Count * MaxMappings];
        public fixed int vmmMapCount[Count];
        // Dynamic page-table frames owned by this address space.
        public fixed ulong vmmPdFrames[Count * MaxPdFrames];
        public fixed int vmmPdFrameCount[Count];
        public fixed ulong vmmPtFrames[Count * MaxPtFrames];
        public fixed int vmmPtFrameCount[Count];
        // Index tracking: which PDPT slot each tracked PD frame serves (64..127),
        // and which PD entry each tracked PT frame serves (0..511).
        public fixed byte vmmPdPtIndex[Count * MaxPdFrames];
        public fixed ushort vmmPtPdIndex[Count * MaxPtFrames];
        // For each tracked PT frame, the physical address of the PD frame that
        // owns the PD[pdIndex] entry linking into it. Needed to unlink page
        // tables transactionally and to validate ownership on release.
        public fixed ulong vmmPtParentPd[Count * MaxPtFrames];
#if TEST_HOST
        // TEST_HOST-only page-table content model for hierarchy verification.
        // Models whether PDPT[pdptIndex] and PD[pdIndex] entries are present
        // (linked to a child frame) without performing raw physical memory
        // writes. Indexing:
        //   vmmPdptPresent[slot * 512 + pdptIndex]     -> PDPT entry present
        //   vmmPdPresent[slot * MaxPdFrames * 512 + pdFrameIdx * 512 + pdIndex] -> PD entry present
        public fixed byte vmmPdptPresent[Count * 512];
        public fixed byte vmmPdPresent[Count * MaxPdFrames * 512];
#endif
        // Memory regions (MM.3): per-slot bounded region descriptors.
        // Each slot owns its own region metadata; descriptors are non-owning
        // references to frames owned by ublock or userBlocks[].
        public fixed ulong regionBaseVa[Count * MaxRegions];
        public fixed ulong regionLimitVa[Count * MaxRegions];
        public fixed ulong regionBasePhys[Count * MaxRegions];
        public fixed int   regionFrameCount[Count * MaxRegions];
        public fixed byte  regionProt[Count * MaxRegions];
        public fixed int   regionKind[Count * MaxRegions];   // enum: code/data, stack, heap, tls, reserved
        public fixed int   regionCount[Count];
        // MM.3 dedicated arena tracking (per-slot, consumed by MEMGROW segments):
        public fixed int   vmmArenaMapCount[Count];    // mapping records consumed by arena segments
        public fixed int   vmmArenaPtFrameCount[Count]; // PT frames consumed by arena segments
        public fixed int   vmmArenaPdFrameCount[Count]; // PD frames consumed by arena segments
        public fixed int   vmmArenaReserved[Count];     // 1 = dedicated arena pool reserved for this slot
        public fixed ulong vmmArenaBaseVa[Count];       // base VA of the dedicated arena reservation (0 if none)
    }

    private unsafe struct StackPool { public fixed byte bytes[Count * Layout.StackSize]; }

    internal static TaskTable _tasks;
    private static StackPool _stacks;
    private static int _current;                  // slot currently on the CPU
    private static PidAllocator _pids;            // authoritative PID source
    private static int _foreground;               // foreground job slot, or -1

    // TEST_HOST stubs for test-only access.
#if TEST_HOST
    public static ulong CurrentPid { get; set; } = 1;
    public static bool TryFindPid(ulong pid, out int slot)
    {
        slot = -1;
        for (int i = 0; i < Count; i++)
            if (_tasks.pid[i] == pid && _tasks.state[i] != Layout.TaskFree) { slot = i; return true; }
        return false;
    }
    public static void SetName(int slot, string name) { }
#endif

    // Slot currently on the CPU.
    public static int Current
    {
        get => _current;
        set => _current = value;
    }

    // Foreground job slot, or -1 when the shell owns the console.
    public static int Foreground
    {
        get => _foreground;
        set => _foreground = value;
    }

    public static void Init()
    {
        for (int i = 0; i < Count; i++)
        {
            _tasks.state[i] = Layout.TaskFree;
            _tasks.kind[i] = Layout.KindNone;
            _tasks.fg[i] = 0;
            _tasks.pid[i] = 0;
            _tasks.ppid[i] = 0;
            _tasks.exitCode[i] = 0;
            _tasks.sp[i] = 0;
            _tasks.cr3[i] = AddressSpace.Master;
            _tasks.fsbase[i] = 0;
            _tasks.ublock[i] = 0;
            _tasks.ptphys[i] = 0;
            _tasks.sessionId[i] = 0;
            _tasks.uid[i] = 0;
            _tasks.realUid[i] = 0;
            _tasks.gid[i] = 0;
            _tasks.stdoutH[i] = -1;
            _tasks.stdinH[i] = -1;
            _tasks.userFrames[i] = 0;
            _tasks.userBlockCount[i] = 0;
            _tasks.vmmReserveCount[i] = 0;
            _tasks.vmmMapCount[i] = 0;
            _tasks.vmmPdFrameCount[i] = 0;
            _tasks.vmmPtFrameCount[i] = 0;
            _tasks.regionCount[i] = 0;
            _tasks.vmmArenaMapCount[i] = 0;
            _tasks.vmmArenaPtFrameCount[i] = 0;
            _tasks.vmmArenaPdFrameCount[i] = 0;
            _tasks.vmmArenaReserved[i] = 0;
            _tasks.vmmArenaBaseVa[i] = 0;
#if TEST_HOST
            for (int p = 0; p < 512; p++) _tasks.vmmPdptPresent[i * 512 + p] = 0;
            for (int p = 0; p < MaxPdFrames * 512; p++) _tasks.vmmPdPresent[i * MaxPdFrames * 512 + p] = 0;
#endif
        }
        // Slot 0 is the shell/console, running on the boot stack in the kernel
        // address space. Its saved SP is captured by the first osb_switch out.
        _tasks.state[Console] = Layout.TaskReady;
        _tasks.kind[Console] = Layout.KindShell;
        _tasks.pid[Console] = 1;
        _tasks.sessionId[Console] = 0;   // kernel task (session 0)
        _tasks.uid[Console] = 0;         // root
        _tasks.realUid[Console] = 0;
        _tasks.gid[Console] = 0;
        SetName(Console, "CONSOLE");
        _current = Console;
        // PID sequence resets on every boot (decision 4): a fresh allocator
        // starts at 1. Slot 0 (console) is PID 1, so consume 1 from the
        // allocator here; it then hands out 2,3,... to spawned processes.
        _pids.Reset();
        _pids.TryAllocate(out _);                       // reserve PID 1 for console
        _tasks.pid[Console] = PidAllocator.FirstPid;   // 1
        _tasks.ppid[Console] = 0;                       // no parent
        _foreground = -1;
    }

    // Snapshot of a slot (name points into the table: copy it out before the
    // scheduler reuses the slot).
    public static TaskInfo Get(int slot)
    {
        TaskInfo t;
        t.Pid = _tasks.pid[slot];
        t.State = _tasks.state[slot];
        t.UserBlock = _tasks.ublock[slot];
        fixed (byte* p = _tasks.name)
        {
            t.Name = p + slot * Layout.MaxName;
        }
        int n = 0;
        while (n < Layout.MaxName && t.Name[n] != 0) n++;
t.NameLen = n;
        return t;
    }

    // Seed a task's kernel stack so the first switch into it lands at `entry`.
    // Layout mirrors what osb_switch pushes: [r15][r14][r13][r12][rbp][rbx][ret].
    private static ulong SeedTask(byte* stackBase, int size, ulong entry)
    {
        ulong top = (ulong)stackBase + (ulong)size;
        ulong sp = (top - 64) & ~(ulong)15;           // 16-byte aligned
        for (int i = 0; i < 6; i++) *(ulong*)(sp + (ulong)i * 8) = 0;
        *(ulong*)(sp + 48) = entry;
        return sp;
    }

    private static int AllocSlot()
    {
        for (int i = Console + 1; i < Count; i++)
            if (_tasks.state[i] == Layout.TaskFree) return i;   // skip zombies (not yet reaped)
        return -1;
    }

    private static void SeedSlot(int slot, ulong entry, string name, int kind,
        int sessionId, int realUid, int uid, int gid)
    {
        ulong sp;
        fixed (byte* p = _stacks.bytes)
            sp = SeedTask(p + slot * Layout.StackSize, Layout.StackSize, entry);
        _tasks.sp[slot] = sp;
        // PID is Kernel-owned and never chosen by ring 3 (decisions 6/7). The
        // allocator is monotonic and non-reusing; on the (theoretical) exhausted
        // path it yields 0, which the spawn paths detect and refuse.
        _tasks.pid[slot] = _pids.TryAllocate(out ulong newPid) ? newPid : 0UL;
        _tasks.ppid[slot] = _tasks.pid[_current];
        // Q4: the session/uid fields are set by the caller BEFORE state=READY
        // (the last line), so a task can never be scheduled with stale
        // credentials. Normal spawns pass the parent's; the boot program passes
        // session 1 / uid -1 (it must LOGIN before it can do anything).
        _tasks.sessionId[slot] = sessionId;
        _tasks.realUid[slot] = realUid;
        _tasks.uid[slot] = uid;
        _tasks.gid[slot] = gid;
        _tasks.kind[slot] = kind;
        _tasks.fg[slot] = 0;
        _tasks.exitCode[slot] = 0;
        _tasks.arg[slot] = 0;
        _tasks.cr3[slot] = AddressSpace.Master;
        _tasks.ublock[slot] = 0;
        _tasks.ptphys[slot] = 0;
        _tasks.round[slot] = 0;
        _tasks.deadline[slot] = 0;
        SetName(slot, name);
    }

    // Explicitly commit a prepared task: makes it runnable by setting state=TaskReady.
    // This is the final publication store. All task fields must be initialized before calling.
    private static void CommitTask(int slot)
    {
        _tasks.state[slot] = Layout.TaskReady;
    }

    // Start a kernel job (the demo task). Returns its slot, or -1.
    public static int StartDemo()
    {
        int slot = AllocSlot();
        if (slot < 0) return -1;
        SeedSlot(slot, NativeMethods.osb_sched_get_demo_entry(), "DEMO", Layout.KindDemo,
            0, 0, 0, 0);   // kernel task: session 0, root
        CommitTask(slot);
        return slot;
    }

    // Initialize the per-task TLS object at the top of the user block (M3.4.2).
    // The linker-relaxed NativeAOT sequence is `mov %fs:0,%rax; lea -0xD0(%rax),%rax`,
    // so FS base = TlsTop, the 8 bytes at TlsTop hold TlsTop (self-pointer), and
    // the 208-byte tls_CurrentThread object lives at TlsTop-0xD0 with
    // combined_limit at +0 and alloc_ptr at +8. `block` is the task's private
    // 2 MiB physical block (the kernel is identity-mapped, so it doubles as VA).
    private static void InitTaskTls(int slot, ulong block)
    {
        ulong top = Layout.UserTlsTop(slot);
        byte* b = (byte*)block + (top - Layout.UserBase);
        *(ulong*)b = top;                                   // [FS:0] = TP
        byte* obj = b - Layout.TlsObjectSize;               // tls_CurrentThread
        *(ulong*)obj = Layout.UserTlsHeapEnd;               // combined_limit
        *(ulong*)(obj + 8) = Layout.UserTlsReservationEnd;  // alloc_ptr (default heap, start of heap arena at end of TLS reservation)
        _tasks.fsbase[slot] = top;
    }

    // Force-terminate a slot: release its address space and free the slot. Used
    // by KILL and by Ctrl+C on a foreground job.
    //
    // MM.2 lifecycle: performs bounded preflight validation (slot bounds,
    // occupied state, active-CR3 guard) before any mutation, then an
    // infallible release phase (IPC cleanup, frame frees via PMM, VMM
    // metadata cleanup). No metadata is cleared and the slot is not marked
    // free until all resource cleanup is complete.
    //
    // Returns true on success; false if the slot is invalid, protected
    // (console/kernel), not occupied, or its address space is currently
    // active (CR3 loaded on this CPU). On false, no resource is freed and
    // no metadata is modified.
    public static bool Release(int slot)
    {
        // ---- Phase 1: Cheap early rejection (no lock, no PMM touch) ----
        // These guards read only scheduler state and reject obviously-invalid
        // slots before acquiring the PMM lock. They are NOT authoritative: the
        // same checks are repeated under the lock (below) because a
        // context switch could occur between Phase 1 and the critical section.
        if (slot < 0 || slot >= Count) return false;      // slot bounds
        if (slot <= Console) return false;                // console/kernel slot
        if (_tasks.state[slot] != Layout.TaskReady &&
            _tasks.state[slot] != Layout.TaskZombie)      // not occupied
            return false;
        // Active-CR3 guard: cannot release an address space still loaded.
        if (_tasks.cr3[slot] == _tasks.cr3[Scheduler.Current]) return false;

        // ---- Phase 2: validation + infallible release under one PMM SpinLock ----
        // The PMM lock is held for the entire transaction, so no context can
        // mutate the frame bitmap between validation and the final free. Each
        // *Locked helper below assumes the caller already holds the lock,
        // avoiding recursive acquisition of the non-reentrant PMM lock. The
        // previous interrupt state is saved in the cookie by Acquire and
        // restored (conditionally) by Release — it is never blindly enabled.
        SpinLock.Acquire(out ulong cookie);

        // Repeat all mutable preconditions under the lock. These are the
        // authoritative checks: nothing past this point can observe a
        // concurrently-changed task-table field because IF=0 for the whole
        // lock-held section on this single-core kernel.
        if (slot < 0 || slot >= Count) goto Fail;
        if (slot <= Console) goto Fail;
        if (_tasks.state[slot] != Layout.TaskReady &&
            _tasks.state[slot] != Layout.TaskZombie) goto Fail;
        if (_tasks.cr3[slot] == _tasks.cr3[Scheduler.Current]) goto Fail;

        // Validate every frame range before any frame is freed. A failed
        // validation leaves all resources and metadata unchanged.
        if (!ReleaseValidateFrames(slot)) goto Fail;

        // IPC cleanup first: runs before address space freed, while PID recorded.
        // Ipc.OnProcessExit takes no lock and never calls PMM Alloc/Free, so
        // calling it while holding the PMM lock cannot recurse or deadlock.
        Ipc.OnProcessExit(_tasks.pid[slot]);
        // Clear all dynamic PTEs and mapping metadata (MM.3 teardown).
        Vmm.ClearAllMappings(_tasks.cr3[slot]);
        // Release the AddressSpace block and initial page-table frames (locked helper).
        if (_tasks.ublock[slot] != 0) PhysicalMemory.FreeLocked(_tasks.ublock[slot], Layout.BlockFrames);
        if (_tasks.ptphys[slot] != 0) PhysicalMemory.FreeLocked(_tasks.ptphys[slot], 3);
        // Release dynamic MM.2 PD/PT frames tracked for this slot (locked helper).
        VmmReleaseAddressSpaceFramesLocked(slot);
        // Clear MM.3 region metadata (non-owning; no frame frees).
        Scheduler.ClearRegions(slot);
        // Clear per-slot VMM metadata (mappings, reservations, PD/PT tracking).
        VmmClearSlotMetadata(slot);
        // Reclaim MEMGROW blocks by their recorded physical bases (locked helper).
        ReleaseUserFramesLocked(slot);
        // Only now mark the slot free and reset task fields.
        _tasks.ublock[slot] = 0;
        _tasks.ptphys[slot] = 0;
        _tasks.cr3[slot] = AddressSpace.Master;
        _tasks.fsbase[slot] = 0;
        _tasks.state[slot] = Layout.TaskFree;
        _tasks.kind[slot] = Layout.KindNone;
        _tasks.fg[slot] = 0;
        SetName(slot, "free");
        if (_foreground == slot) _foreground = -1;
        SpinLock.Release(cookie);
        return true;

    Fail:
        // Under-lock check failed: release the lock with the saved cookie and
        // return failure without touching any resource or metadata.
        SpinLock.Release(cookie);
        return false;
    }

    // Reap a zombie: collect its exit code, then release everything.
    // Returns 0 on success with the exit code in `code`; -1 on failure.
    // Failure means the slot could not be released (invalid, protected,
    // active CR3, or not occupied). Exit code 0-255 is a legitimate process
    // exit code and is never confused with failure.
    public static int Reap(int slot, out int code)
    {
        code = -1; // deterministic failure value when slot is invalid
        // Validate bounds and eligibility before reading any TaskTable field
        // indexed by the caller's slot.
        if (slot < 0 || slot >= Count) return -1;
        if (slot <= Console) return -1;
        // Reap accepts only a Zombie task. Reject TaskReady and all other
        // states before reading exitCode or attempting resource release.
        if (_tasks.state[slot] != Layout.TaskZombie) return -1;
        code = _tasks.exitCode[slot];
        if (!Release(slot)) return -1;   // release failure
        return 0;                        // success
    }

    // The running task leaves: it becomes a zombie (wait/reap collects it) and
    // the scheduler switches away for good. Never returns.
    public static void ExitCurrent(int code)
    {
        int slot = _current;
        _tasks.exitCode[slot] = code;
        _tasks.state[slot] = Layout.TaskZombie;
        _tasks.fg[slot] = 0;
        if (_foreground == slot) _foreground = -1;
        Preempt();
        for (;;) NativeMethods.halt();
    }

    // Mark a job as the foreground one (the shell waits for it).
    public static void MakeForeground(int slot)
    {
        _foreground = slot;
        _tasks.fg[slot] = 1;
    }

    // wait(pid): block until the process exits, then reap it. Returns the exit
    // code, or -1 if the pid is unknown / already gone.
    public static int WaitFor(ulong pid)
    {
        int slot;
        if (!TryFindPid(pid, out slot)) return -1;
        while (_tasks.state[slot] == Layout.TaskReady)
        {
            NativeMethods.halt();
            if (ConsoleInput.CtrlCPending)
            {
                ConsoleInput.ConsumeCtrlCPending();
                return -7; // EINTR
            }
        }
        if (_tasks.state[slot] == Layout.TaskZombie)
        {
            // Reap failure from this path is provably unreachable: ExitCurrent
            // switched CR3 away via Preempt before marking the slot Zombie, so
            // the active-CR3 guard in Release cannot trigger. If it ever
            // returns -1, treat it as a kernel invariant violation and halt
            // (existing fatal kernel path), never mapping failure to an exit
            // code.
            if (Reap(slot, out int code) != 0)
            {
                NativeMethods.cli();
                for (;;) NativeMethods.hlt_cpu();
            }
            return code & 0xFF;
        }
        return -1;   // vanished (e.g. killed)
    }

    // Called from the IRQ0 handler on every tick. Round-robins to the next ready
    // task by swapping kernel stacks; the switch is atomic (interrupt gate) and
    // the interrupted ISR frame stays parked on the stopped task's stack.
    public static void Preempt()
    {
        int cur = _current;
        int next = cur;
        for (int i = 0; i < Count; i++)
        {
            next++;
            if (next >= Count) next = 0;
            if (_tasks.state[next] == Layout.TaskReady) break;
        }
        if (next == cur) return;                      // only one runnable task

        if (_tasks.kind[next] == Layout.KindUser)
            Gdt.SetKernelStack(KernelStackTop(next)); // TSS RSP0 for the next ring-3 task
        NativeMethods.osb_load_cr3(_tasks.cr3[next]);               // per-process address space
        // M3.4.2: FS base is per-CPU and survives iretq/osb_switch unchanged, so
        // every switch-in must establish the target task's thread pointer. Kernel
        // tasks have fsbase 0 (the kernel itself never uses FS).
        NativeMethods.osb_set_fs(_tasks.fsbase[next]);
        _current = next;
        fixed (ulong* sp = _tasks.sp)
            NativeMethods.osb_switch(sp + cur, sp + next);
    }

    // Job body: demo. Runs on its slot's kernel stack, prints once per second and
    // sleeps in between. It never yields: the PIT preempts it. Persists until
    // killed or terminated.
#if !TEST_HOST
    [RuntimeExport("osb_demo_task_main")]
    private static void DemoTaskMain()
    {
        int slot = _current;
        ulong pid = (ulong)_tasks.pid[slot];
        for (;;)
        {
            if (Pit.Ticks >= _tasks.deadline[slot])
            {
                _tasks.round[slot]++;
                Vga.Write("DEMO [");
                Vga.WriteDec(pid);
                Vga.Write("]: round ");
                Vga.WriteDec(_tasks.round[slot]);
                Vga.Write("  (tick ");
                Vga.WriteDec(Pit.Ticks);
                Vga.WriteLine(")");
                _tasks.deadline[slot] = Pit.Ticks + (ulong)Pit.Hz;   // next round in 1 s
            }
            NativeMethods.halt(); // sleep until the next interrupt; the PIT schedules the rest
        }
    }
#endif

    // Job body: ring-3 program. The scheduler has already loaded this process's
    // CR3, so Layout.UserBase (0x02000000) is its private block. Drops to CPL3
    // and never comes back (it exits via INT 21h or faults).
#if !TEST_HOST
    [RuntimeExport("osb_user_task_main")]
    private static void UserTaskMain()
    {
        int slot = _current;
        // M3.4.2: establish this task's thread pointer before the first iretq to
        // ring 3. Preempt also sets it on every later switch-in.
        NativeMethods.osb_set_fs(_tasks.fsbase[slot]);
        NativeMethods.osb_enter_user(_tasks.arg[slot], Layout.UserStackTop);
        for (;;) NativeMethods.halt();                              // not reached
    }
#endif

    // KernelStackTop — top of a slot's kernel stack (from Scheduler.Tasks.cs).
    public static ulong KernelStackTop(int slot)
    {
        fixed (byte* p = _stacks.bytes)
            return ((ulong)p + (ulong)slot * Layout.StackSize + Layout.StackSize) & ~(ulong)15;
    }

    // Standalone entry: acquires the PMM lock, then releases the tracked
    // PD/PT frames. Safe to call from any context (e.g. test teardown) because
    // it acquires the lock itself; each frame free goes through FreeLocked so
    // the lock is held once for the whole loop, not re-acquired per frame.
    internal static void VmmReleaseAddressSpaceFrames(int slot)
    {
        SpinLock.Acquire(out ulong cookie);
        VmmReleaseAddressSpaceFramesLocked(slot);
        SpinLock.Release(cookie);
    }

    // Release the dynamic PD/PT frames tracked for a slot via PMM.
    // Assumes the caller already holds the PMM SpinLock; uses FreeLocked so
    // the non-reentrant lock is not acquired recursively. Called only from
    // Release after the active-CR3 guard has passed.
    internal static void VmmReleaseAddressSpaceFramesLocked(int slot)
    {
        for (int b = 0; b < _tasks.vmmPdFrameCount[slot]; b++)
        {
            int idx = slot * MaxPdFrames + b;
            PhysicalMemory.FreeLocked(_tasks.vmmPdFrames[idx], 1);
        }
        _tasks.vmmPdFrameCount[slot] = 0;
        for (int b = 0; b < _tasks.vmmPtFrameCount[slot]; b++)
        {
            int idx = slot * MaxPtFrames + b;
            PhysicalMemory.FreeLocked(_tasks.vmmPtFrames[idx], 1);
        }
        _tasks.vmmPtFrameCount[slot] = 0;
    }

    // Clear all per-slot VMM metadata arrays (mappings, reservations).
    // Called after all frame frees complete; pure stores, cannot fail.
    private static void VmmClearSlotMetadata(int slot)
    {
        _tasks.vmmReserveCount[slot] = 0;
        _tasks.vmmMapCount[slot] = 0;
        _tasks.vmmPdFrameCount[slot] = 0;
        _tasks.vmmPtFrameCount[slot] = 0;
        // MM.3: clear dedicated arena tracking so the slot can be reused.
        _tasks.vmmArenaMapCount[slot] = 0;
        _tasks.vmmArenaPtFrameCount[slot] = 0;
        _tasks.vmmArenaPdFrameCount[slot] = 0;
        _tasks.vmmArenaReserved[slot] = 0;
        _tasks.vmmArenaBaseVa[slot] = 0;
#if TEST_HOST
        for (int p = 0; p < 512; p++) _tasks.vmmPdptPresent[slot * 512 + p] = 0;
        for (int p = 0; p < MaxPdFrames * 512; p++) _tasks.vmmPdPresent[slot * MaxPdFrames * 512 + p] = 0;
#endif
    }

    // Reclaim every MEMGROW block owned by a slot via PMM.
    // Assumes the caller already holds the PMM SpinLock; uses FreeLocked so
    // the non-reentrant lock is not acquired recursively. Called only from
    // Release after the active-CR3 guard has passed. The public standalone
    // ReleaseUserFrames (Scheduler.Memory.cs) acquires the lock itself.
    internal static void ReleaseUserFramesLocked(int slot)
    {
        if (slot < 0 || slot >= Count) return;
        int bc = _tasks.userBlockCount[slot];
        for (int b = 0; b < bc; b++)
        {
            int idx = slot * MaxUserBlocks + b;
            PhysicalMemory.FreeLocked(_tasks.userBlocks[idx], _tasks.userBlockFrames[idx]);
        }
        _tasks.userBlockCount[slot] = 0;
        _tasks.userFrames[slot] = 0;
    }

    // MM.2 ownership preflight for Release: validate every physical frame
    // range that Release is about to free, and reject any overlap between the
    // ranges in the same release transaction. No mutation — purely read-only
    // validation via PhysicalMemory.ValidateFrames plus a pairwise overlap
    // check. If anything is invalid, Release returns false before touching any
    // resource, so the release is atomic.
    //
    // Maximum range count: 1 user block + 1 initial page-table range +
    // MaxPdFrames (2) + MaxPtFrames (2) + MaxUserBlocks (8) = 14.
    // Uses stackalloc so no GC/BCL allocation occurs while the PMM lock is held.
    //
    // Ranges validated:
    //   1. AddressSpace user block [ublock, ublock + BlockFrames*FrameSize)
    //   2. Initial page-table frames [ptphys, ptphys + 3*FrameSize)
    //   3. Dynamic PD frames tracked for the slot
    //   4. Dynamic PT frames tracked for the slot
    //   5. MEMGROW blocks recorded per slot
    private static bool ReleaseValidateFrames(int slot)
    {
        // Reject corrupted metadata counts before writing to fixed-size
        // stackalloc buffers, preventing a corrupted count from overrunning
        // the 14-entry range arrays.
        if (_tasks.vmmPdFrameCount[slot] > MaxPdFrames) return false;
        if (_tasks.vmmPtFrameCount[slot] > MaxPtFrames) return false;
        if (_tasks.userBlockCount[slot] > MaxUserBlocks) return false;

        const int MaxRanges = 1 + 1 + MaxPdFrames + MaxPtFrames + MaxUserBlocks; // 14
        // Gather (phys, frames) ranges to validate.
        ulong* phys = stackalloc ulong[MaxRanges];
        int* n = stackalloc int[MaxRanges];
        int count = 0;

        // 1. AddressSpace user block.
        ulong block = _tasks.ublock[slot];
        if (block != 0) { phys[count] = block; n[count] = Layout.BlockFrames; count++; }

        // 2. Initial page-table frames (PML4 + PDPT + PD0).
        ulong pt = _tasks.ptphys[slot];
        if (pt != 0) { phys[count] = pt; n[count] = 3; count++; }

        // 3. Dynamic PD frames.
        for (int b = 0; b < _tasks.vmmPdFrameCount[slot]; b++)
        {
            int idx = slot * MaxPdFrames + b;
            phys[count] = _tasks.vmmPdFrames[idx]; n[count] = 1; count++;
        }

        // 4. Dynamic PT frames.
        for (int b = 0; b < _tasks.vmmPtFrameCount[slot]; b++)
        {
            int idx = slot * MaxPtFrames + b;
            phys[count] = _tasks.vmmPtFrames[idx]; n[count] = 1; count++;
        }

        // 5. MEMGROW blocks.
        for (int b = 0; b < _tasks.userBlockCount[slot]; b++)
        {
            int idx = slot * MaxUserBlocks + b;
            phys[count] = _tasks.userBlocks[idx]; n[count] = _tasks.userBlockFrames[idx]; count++;
        }

        // Validate each range individually.
        for (int i = 0; i < count; i++)
        {
            if (!PhysicalMemory.ValidateFrames(phys[i], n[i])) return false;
        }

        // Pairwise overlap check: no two ranges may overlap.
        for (int i = 0; i < count; i++)
        {
            ulong aLo = phys[i];
            ulong aHi = aLo + (ulong)n[i] * Layout.FrameSize;
            for (int j = i + 1; j < count; j++)
            {
                ulong bLo = phys[j];
                ulong bHi = bLo + (ulong)n[j] * Layout.FrameSize;
                if (aLo < bHi && bLo < aHi) return false; // overlap
            }
        }

        return true;
    }
}