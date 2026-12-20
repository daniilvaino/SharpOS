using System.Runtime;
using System.Runtime.InteropServices;
using OS.Hal.Timer;
using OS.Kernel.Diagnostics;
using OS.Kernel.Threading;

#pragma warning disable CS0162 // Probes/Trace switches are compile-time constants: the branch a switch turns off is meant to be dead (docs/build-warnings.md)

namespace OS.PAL.SharpOSHost
{
    // Phase E9.a -- minimum SharpOSHost_* threading surface to support
    // managed `new Thread(() => ...).Start(); Join();` from CoreCLR-hosted
    // code. Fork-side `dotnet-runtime-sharpos/src/coreclr/pal/sharpos/
    // crt_imp_stubs.cpp` will replace its current fake-handle stubs
    // (CreateThread returns fake handle but never starts the thread;
    // WaitForSingleObject returns WAIT_OBJECT_0 immediately) with calls
    // to these exports.
    //
    // Surface (E9.a):
    //   SharpOSHost_CreateThread          -> launches via Scheduler.SpawnHosted
    //   SharpOSHost_ExitThread            -> Scheduler.Exit + JoinEvent.Set
    //   SharpOSHost_GetCurrentThreadId    -> kernel.Thread.Id
    //   SharpOSHost_GetCurrentThread      -> opaque (per Win32 ABI, "current
    //                                        thread" pseudo-handle is -2)
    //   SharpOSHost_WaitForSingleObject   -> blocks on Thread.JoinEvent or
    //                                        Event/Semaphore.Wait
    //   SharpOSHost_CloseHandle           -> HandleTable.Free
    //   SharpOSHost_Sleep                 -> Scheduler.Sleep
    //   SharpOSHost_SwitchToThread        -> Scheduler.Yield + return 1
    //
    // Subsequent sub-phases extend with CreateEvent/SetEvent/CreateSemaphore/
    // CreateMutex/SRW locks/WaitOnAddress (E9.b), IOCP (E9.c), Suspend/Resume
    // (E9.d).
    //
    // Init: HandleTable.Init() must run before first CreateThread call.
    // Boot wires this in Phase 2 (before CoreCLR session brings any
    // SharpOSHost_* call online).
    internal static unsafe class ThreadStubs
    {
        // Win32 wait result codes.
        private const uint WAIT_OBJECT_0   = 0x00000000;
        private const uint INFINITE        = 0xFFFFFFFFu;
        private const uint WAIT_ABANDONED  = 0x00000080;
        private const uint WAIT_TIMEOUT    = 0x00000102;
        private const uint WAIT_FAILED     = 0xFFFFFFFF;

        // Win32 CreateThread dwCreationFlags bits we honor (E9.a/b).
        private const uint CREATE_SUSPENDED = 0x00000004;
        // STACK_SIZE_PARAM_IS_A_RESERVATION = 0x00010000 -- ignored; we
        // already give 1 MiB to every hosted thread.

        // Phase E9 -- Windows-style CoreCLR threads expect ~1 MiB stack
        // by convention. Our Scheduler.Spawn default is 64 KiB which is
        // plenty for our kernel test threads but well below what CoreCLR
        // and managed user code (recursive parsers, async state machine
        // capture, etc.) typically use. Hosted threads get 1 MiB.
        //
        // NB (step113): 1 MiB once looked too small -- a ThreadPool
        // hill-climbing run triple-faulted with the whole stack exhausted.
        // Bumping to 4/8 MiB did NOT help: the real root was an infinite
        // sqrt<->lm_sqrt recursion in the Debug fork build (see
        // crt_imp_stubs.cpp lm_sqrt), not legitimate depth. 1 MiB is fine.
        //
        // The original WinAPI CreateThread dwStackSize argument from
        // CoreCLR is ignored for now (fork currently doesn't forward it;
        // a future pass plumbs it through).
        private const uint HostedDefaultStackBytes = 1 * 1024 * 1024;

        // CoreCLR-side LPTHREAD_START_ROUTINE = DWORD(WINAPI*)(LPVOID).
        // WINAPI is no-op on x64 (Microsoft x64 ABI). We bind directly
        // as `delegate* unmanaged<void*, uint>`.
        //
        // dwCreationFlags: only CREATE_SUSPENDED (0x4) is interpreted.
        // CoreCLR always passes CREATE_SUSPENDED (vm/threads.cpp:2145),
        // then post-init dispatches ResumeThread. We honor it so the
        // managed thread's setup (TLS init, ICLRTask attach, etc.) can
        // race-free complete before the entry runs.
        [RuntimeExport("SharpOSHost_CreateThread")]
        public static ulong CreateThread(void* lpStartAddress, void* lpParam, uint dwCreationFlags, uint* lpThreadId)
        {
            if (OS.Kernel.Diagnostics.Probes.VerboseThreadLifecycle)
            {
                OS.Hal.Console.Write("[CT] entry=0x"); OS.Hal.Console.WriteHex((ulong)lpStartAddress);
                OS.Hal.Console.Write(" param=0x"); OS.Hal.Console.WriteHex((ulong)lpParam);
                OS.Hal.Console.Write(" flags=0x"); OS.Hal.Console.WriteHex(dwCreationFlags);
                OS.Hal.Console.WriteLine("");
            }

            if (!HandleTable.Init()) return 0;

            var entry = (delegate* unmanaged<void*, uint>)lpStartAddress;
            if (entry == null) return 0;

            bool suspended = (dwCreationFlags & CREATE_SUSPENDED) != 0;

            // Spawn first; SpawnHosted sets HostedEntry/HostedParam under
            // single-CPU cooperative invariant before EnqueueRunnable can
            // be observed by another thread.
            Thread? t = Scheduler.SpawnHosted(entry, lpParam,
                                              stackBytes: HostedDefaultStackBytes,
                                              owner: null,
                                              suspended: suspended);
            if (t == null) {
                if (OS.Kernel.Diagnostics.Probes.VerboseThreadLifecycle) OS.Hal.Console.WriteLine("[CT] SpawnHosted FAILED");
                return 0;
            }

            // Manual-reset Event so multiple Joins all unblock at exit.
            // Binding was allocated by SpawnHosted; we just attach the
            // join event here (kernel scheduler doesn't need to know).
            t.Binding!.JoinEvent = new Event(manualReset: true, initialState: false);

            ulong handle = HandleTable.Alloc(t);
            if (handle == 0)
            {
                // Out of slots. The thread is already enqueued; can't
                // un-spawn. Mark the entry null so trampoline early-Exits.
                t.Binding!.HostedEntry = null;
                if (OS.Kernel.Diagnostics.Probes.VerboseThreadLifecycle) OS.Hal.Console.WriteLine("[CT] HandleTable.Alloc FAILED");
                return 0;
            }

            if (lpThreadId != null) *lpThreadId = (uint)t.Id;
            if (OS.Kernel.Diagnostics.Probes.VerboseThreadLifecycle)
            {
                OS.Hal.Console.Write("[CT] OK id=");
                OS.Hal.Console.WriteUInt((uint)t.Id);
                OS.Hal.Console.Write(" handle=0x");
                OS.Hal.Console.WriteHex(handle);
                OS.Hal.Console.Write(" teb=0x");
                OS.Hal.Console.WriteHex((ulong)t.Teb);
                OS.Hal.Console.Write(" stackBase=0x");
                OS.Hal.Console.WriteHex((ulong)t.StackBase);
                OS.Hal.Console.Write(" stackTop=0x");
                OS.Hal.Console.WriteHex((ulong)t.StackTop);
                OS.Hal.Console.WriteLine("");
            }
            return handle;
        }

        [RuntimeExport("SharpOSHost_ExitThread")]
        public static void ExitThread(uint exitCode)
        {
            Thread? curr = Scheduler.Current;
            ManagedThreadBinding? bind = curr == null ? null : curr.Binding;
            if (bind != null)
            {
                bind.HostedExitCode = exitCode;
                bind.HasExited = true;
                if (bind.JoinEvent != null)
                    bind.JoinEvent.Set();
            }
            Scheduler.Exit();
            // unreachable
        }

        [RuntimeExport("SharpOSHost_GetCurrentThreadId")]
        public static uint GetCurrentThreadId()
        {
            Thread? curr = Scheduler.Current;
            return curr == null ? 0 : (uint)curr.Id;
        }

        // Win32 GetCurrentThread returns a pseudo-handle (-2) that always
        // refers to "the calling thread". Real handle is via OpenThread or
        // CreateThread's return. We mirror the pseudo-handle convention so
        // existing fork code that compared against -2 keeps working.
        [RuntimeExport("SharpOSHost_GetCurrentThread")]
        public static void* GetCurrentThread()
        {
            return (void*)(nint)(-2);
        }

        [RuntimeExport("SharpOSHost_WaitForSingleObject")]
        public static uint WaitForSingleObject(ulong handle, uint timeoutMs)
        {
            object? target = HandleTable.Lookup(handle);
            if (target == null)
            {
                // Phase E9.a/b: handle not in our HandleTable -- a fake
                // handle that fork PAL produced (CreateEventW / Mutex /
                // file mapping / etc. not yet routed through SharpOSHost).
                // The pre-E9 fake stub returned WAIT_OBJECT_0 always (lie:
                // "signaled"). Preserve that behavior so CoreCLR's
                // internal call sites that depend on it keep working,
                // but yield first -- a tight WaitForSingleObject loop on
                // a fake event (e.g. finalizer wait, IPC pump) would
                // otherwise busy-spin and starve the rest of the
                // cooperative scheduler. Skip yield only for ms == 0 polls.
                if (timeoutMs != 0) Scheduler.Idle();
                return WAIT_OBJECT_0;
            }

            // Win32 semantics: ms == 0 is a poll, ms == INFINITE blocks
            // until signaled, finite ms in between blocks up to that many
            // milliseconds. Finite timeouts use a HPET-deadline yield-poll
            // (cooperative-friendly — same pattern as Iocp.Wait): we
            // re-check IsSet on every Yield and exit either on signal or
            // when the deadline has passed. Less efficient than a real
            // composite Event+Timer wait, but it doesn't need cancel-on-
            // set plumbing across all primitives. SP1-class composite wait
            // is a future Phase F task.
            bool poll = (timeoutMs == 0);
            bool infinite = (timeoutMs == INFINITE);

            if (target is Thread t)
            {
                ManagedThreadBinding? bind = t.Binding;
                bool exited;
                if (bind != null) exited = bind.HasExited;
                else              exited = (t.State == ThreadState.Exited);
                if (exited) return WAIT_OBJECT_0;
                if (poll) return WAIT_TIMEOUT;
                if (infinite)
                {
                    if (bind != null && bind.JoinEvent != null) bind.JoinEvent.Wait();
                    else while (t.State != ThreadState.Exited) Scheduler.Idle();
                    return WAIT_OBJECT_0;
                }
                // Finite: the join event with a deadline (step208), else a poll.
                if (bind != null && bind.JoinEvent != null)
                    return bind.JoinEvent.Wait(timeoutMs) || bind.HasExited ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
                ulong deadlineT = ComputeDeadline(timeoutMs);
                while (true)
                {
                    bool nowExited = bind != null ? bind.HasExited : (t.State == ThreadState.Exited);
                    if (nowExited) return WAIT_OBJECT_0;
                    if (DeadlinePassed(deadlineT)) return WAIT_TIMEOUT;
                    Scheduler.Idle();
                }
            }

            if (target is Event e)
            {
                // A zero-timeout wait is still a wait: Win32 consumes the signal
                // of an auto-reset event on a successful poll, exactly as the
                // blocking paths below do. Reporting "signaled" without taking it
                // left the event set forever, and since WaitForMultipleObjects is
                // built out of these polls, WaitAny returned index 0 instantly on
                // every call — PSReadLine's editor span in that loop rather than
                // waiting for a key, and never drew anything.
                if (poll)
                {
                    if (!e.IsSet) return WAIT_TIMEOUT;
                    if (!e.IsManualReset) e.IsSet = false;
                    return WAIT_OBJECT_0;
                }
                if (infinite) { e.Wait(); return WAIT_OBJECT_0; }
                // Asleep until set or the deadline (step208), not a poll.
                return e.Wait(timeoutMs) ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
            }

            if (target is Semaphore s)
            {
                // Same rule as the event above: a successful poll takes a count.
                if (poll) return s.TryAcquire() ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
                if (infinite) { s.Wait(); return WAIT_OBJECT_0; }
                ulong deadlineS = ComputeDeadline(timeoutMs);
                while (true)
                {
                    if (s.TryAcquire()) return WAIT_OBJECT_0;
                    if (DeadlinePassed(deadlineS)) return WAIT_TIMEOUT;
                    Scheduler.Idle();
                }
            }

            if (target is Win32Mutex m)
            {
                // Poll: unowned or owned-by-current = signaled.
                if (poll)
                {
                    Thread? curr = Scheduler.Current;
                    if (m.Owner == null || m.Owner == curr)
                    {
                        uint rc = m.Wait();
                        return rc == 2 ? WAIT_ABANDONED : WAIT_OBJECT_0;
                    }
                    if (m.Owner.State == ThreadState.Exited)
                    {
                        uint rc = m.Wait();
                        return rc == 2 ? WAIT_ABANDONED : WAIT_OBJECT_0;
                    }
                    return WAIT_TIMEOUT;
                }
                if (infinite)
                {
                    uint code = m.Wait();
                    return code == 2 ? WAIT_ABANDONED : WAIT_OBJECT_0;
                }
                // Finite: yield-poll for acquire-or-deadline. Mutex.Wait is
                // blocking-acquire, so we just retry the poll branch above
                // until we either own it or time out.
                ulong deadlineM = ComputeDeadline(timeoutMs);
                while (true)
                {
                    Thread? curr = Scheduler.Current;
                    if (m.Owner == null || m.Owner == curr
                        || m.Owner.State == ThreadState.Exited)
                    {
                        uint rc = m.Wait();
                        return rc == 2 ? WAIT_ABANDONED : WAIT_OBJECT_0;
                    }
                    if (DeadlinePassed(deadlineM)) return WAIT_TIMEOUT;
                    Scheduler.Idle();
                }
            }

            // Unknown handle type for E9.b (IOCP / file handle / ...).
            return WAIT_FAILED;
        }

        // Bounded counterpart to the fork's "[weakstub]" markers: PSReadLine reads
        // keys on its own thread and hands them over through a wait handle, so a
        // wait that never really waits looks exactly like a dead keyboard.
        private static int s_waitTraceLeft = 24;

        private static void WaitTrace(string tag, uint a, uint b, uint c)
        {
            if (!Probes.ConsoleInputTrace || !ConsoleInput.SawKey || s_waitTraceLeft <= 0) return;
            s_waitTraceLeft--;
            OS.Hal.Console.Write(tag);
            OS.Hal.Console.WriteHexRaw(a, 1);
            OS.Hal.Console.Write(" all=");
            OS.Hal.Console.WriteHexRaw(b, 1);
            OS.Hal.Console.Write(" ms=");
            OS.Hal.Console.WriteHexRaw(c, 1);
            OS.Hal.Console.Write("\n");
        }

        // SharpOSHost_WaitForMultipleObjects — wait-any over an array of
        // handles (bWaitAll=0 only). PowerShell ConsoleHost error reporting
        // hits this via WaitHandle.WaitAny(new[] { writeHandle, closedHandle }).
        //
        // Wait-all is intentionally rejected with WAIT_FAILED: implementing it
        // as N sequential single-waits would irreversibly consume auto-reset
        // events / semaphores out of order. A proper atomic wait-all is a
        // Phase F task.
        //
        // Wait-any algorithm (cooperative-friendly):
        //   1. Validate all handles up front. Unknown → treat as "fake-event
        //      signaled" (consistent with single-wait leniency for fork PAL
        //      handles not yet routed through HandleTable).
        //   2. Cycle through handles polling each via WaitForSingleObject(ms=0).
        //      First one to report WAIT_OBJECT_0 / WAIT_ABANDONED → return
        //      that index biased by WAIT_OBJECT_0 / WAIT_ABANDONED_0.
        //   3. If nothing signaled: poll → WAIT_TIMEOUT, finite → yield-loop
        //      against HPET deadline, infinite → yield-loop forever.
        [RuntimeExport("SharpOSHost_WaitForMultipleObjects")]
        public static uint WaitForMultipleObjects(uint count, ulong* handles,
                                                   int waitAll, uint timeoutMs)
        {
            const uint MAXIMUM_WAIT_OBJECTS = 64;
            const uint WAIT_ABANDONED_0     = 0x00000080;

            WaitTrace("[wait] wfmo n=", count, (uint)waitAll, timeoutMs);

            if (count == 0 || count > MAXIMUM_WAIT_OBJECTS || handles == null)
                return WAIT_FAILED;
            if (waitAll != 0)
                return WAIT_FAILED;  // WaitAll not yet supported

            bool poll = (timeoutMs == 0);
            bool infinite = (timeoutMs == INFINITE);
            ulong deadline = (poll || infinite) ? 0UL : ComputeDeadline(timeoutMs);

            while (true)
            {
                for (uint i = 0; i < count; i++)
                {
                    uint rc = WaitForSingleObject(handles[i], 0);
                    if (rc == WAIT_OBJECT_0)  { WaitTrace("[wait] wfmo hit i=", i, count, timeoutMs); return WAIT_OBJECT_0 + i; }
                    if (rc == WAIT_ABANDONED) return WAIT_ABANDONED_0 + i;
                    // WAIT_TIMEOUT / WAIT_FAILED → keep scanning
                }
                if (poll) return WAIT_TIMEOUT;
                if (!infinite && DeadlinePassed(deadline)) return WAIT_TIMEOUT;

                // Idle, not Yield — and this one matters beyond its own cost.
                // A poller that yields without marking itself looks like a
                // thread with work to every other thread's idle check, so ONE
                // of them keeps the whole system awake. Measured: halt=13
                // against busy=23,000,000, with this loop as the top caller.
                //
                // Still a poll: waiting on several objects at once needs the
                // thread on several wait lists, and a thread has one wait
                // block. Real multi-wait is its own piece of work; marking it
                // idle at least lets the machine sleep when everyone is
                // waiting.
                Scheduler.Idle();
            }
        }

        // HPET-tick deadline for `timeoutMs` from now. Returns 0 if HPET
        // isn't initialised — the caller must treat 0 as "no deadline
        // measurement available" and fall back to infinite blocking.
        private static ulong ComputeDeadline(uint timeoutMs)
        {
            ulong freq = Hpet.FrequencyHz;
            if (freq == 0) return 0;
            ulong ticksPerMs = freq / 1000UL;
            if (ticksPerMs == 0UL) ticksPerMs = 1UL;
            return Hpet.ReadCounter() + (ulong)timeoutMs * ticksPerMs;
        }

        private static bool DeadlinePassed(ulong deadline)
        {
            if (deadline == 0) return false;   // no HPET → never time out
            return Hpet.ReadCounter() >= deadline;
        }

        [RuntimeExport("SharpOSHost_CloseHandle")]
        public static int CloseHandle(ulong handle)
        {
            // A file opened for writing (step258) closes its Fat32 file.
            if (HostedFiles.TryClose(handle, out bool closed)) return closed ? 1 : 0;
            return HandleTable.Free(handle) ? 1 : 0;
        }

        [RuntimeExport("SharpOSHost_Sleep")]
        public static void Sleep(uint ms)
        {
            Scheduler.Sleep(ms);
        }

        [RuntimeExport("SharpOSHost_SwitchToThread")]
        public static int SwitchToThread()
        {
            // Idle, not Yield. This is how CoreCLR's own spin loops give up
            // the CPU — Monitor contention, the thread pool, GC helpers — and
            // they call it in a tight loop with a QueryPerformanceCounter
            // check each turn. Yield returns immediately when nobody else is
            // runnable, so the loop became a busy-wait that read the HPET
            // forever: measured at 41% of all CPU samples in one clock read,
            // with two such threads owning the whole machine between them.
            //
            // Idle still returns immediately when another thread has real
            // work, so a genuine "let someone else run" is unaffected; it only
            // sleeps when there is nothing to run at all.
            Scheduler.Idle();
            return 1;
        }

        // Win32 ResumeThread returns the thread's PREVIOUS suspend count
        // (Win32 semantics). We don't keep a real suspend count yet --
        // honored values: 1 = was suspended, 0 = was already running,
        // 0xFFFFFFFF = error (unknown handle / wrong type). Sufficient
        // for CoreCLR which only checks the != -1 / != 0 distinctions.
        [RuntimeExport("SharpOSHost_ResumeThread")]
        public static uint ResumeThread(ulong handle)
        {
            object? target = HandleTable.Lookup(handle);
            if (target is not Thread t)
            {
                OS.Hal.Console.Write("[RT] BAD handle=0x");
                OS.Hal.Console.WriteHex(handle);
                OS.Hal.Console.WriteLine("");
                return 0xFFFFFFFF;
            }

            // MakeRunnable returns false if the thread isn't in `New` state
            // (i.e. already running / exited). Map to Win32 "previous
            // suspend count was 0" -- the resume was a no-op.
            bool wasSuspended = Scheduler.MakeRunnable(t);
            if (OS.Kernel.Diagnostics.Probes.VerboseThreadLifecycle)
            {
                OS.Hal.Console.Write("[RT] id=");
                OS.Hal.Console.WriteUInt((uint)t.Id);
                OS.Hal.Console.Write(wasSuspended ? " -> RUNNABLE" : " -> already-running/exited");
                OS.Hal.Console.WriteLine("");
            }
            return wasSuspended ? 1u : 0u;
        }
    }
}
