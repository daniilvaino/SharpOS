namespace OS.Hal
{
    // Inline-asm-style CPU instruction helpers via shellcode buffer pattern.
    // Same approach как Cr3Accessor — write tiny instruction + ret bytes,
    // expose via delegate* unmanaged.
    //
    // Storage: external EfiLoaderCode buffer (passed via SetExecBuffer
    // from BootInfo.AsmExecBuffer at boot). KernelHeap-backed allocations
    // are NX after pager init enforces W^X — instruction fetch from such
    // address triggers #PF. EfiLoaderCode pages stay R+X.
    //
    // Used for CPU-level operations не expressible in managed C#:
    //   STI/CLI — RFLAGS.IF manipulation (e.g., re-enable interrupts after
    //             HW fault catch path bypasses IRETQ).
    //   HLT — halt CPU to wait for next interrupt.
    internal static unsafe partial class X64Asm
    {
        private const uint StiOffset = 0;
        private const uint CliOffset = 16;
        private const uint HltOffset = 32;
        private const uint MinBufferSize = 64;

        // Xsetbv parametric stub at 0x60 (96..~111). Clear of the
        // wrmsr GS-base stub at 64..82 (CoreClrSession) and the SehDispatch
        // capture block starting at 0x80=128.
        private const uint XsetbvOffset    = 0x60;
        private const uint XsetbvMinBuffer = 0x80;

        // ReadCr4 stub at 0x70 (112..115). Used to gate Xsetbv calls on
        // CR4.OSXSAVE (bit 18) — xsetbv #UDs if OSXSAVE=0. Buffer 1024.
        private const uint ReadCr4Offset    = 0x70;
        private const uint ReadCr4MinBuffer = 0x80;

        // Phase E2 TEB facade stubs — all live past SehDispatch capture
        // (0x80..~0x10C). 32-byte slots for readability.
        //   0x140: ReadGsQword(offset)  → gs:[offset] (parametric)
        //   0x160: WriteGsBaseMsr(value) → IA32_GS_BASE = value (parametric)
        //   0x180: ReadGsBaseMsr()       → IA32_GS_BASE (no args)
        private const uint ReadGsQwordOffset      = 0x140;
        private const uint WriteGsBaseMsrOffset   = 0x160;
        private const uint ReadGsBaseMsrOffset    = 0x180;
        private const uint TebStubsMinBuffer      = 0x1A0;

        // Phase E3 atomic primitives — 32-byte slots.
        //   0x1A0: CmpXchg64(loc, value, comparand) → old value
        //   0x1C0: Xchg64(loc, value)              → old value
        //   0x1E0: MemoryBarrier()                 → void (mfence)
        //
        // Generic MSR access, MXCSR, rdtsc and cpuid — past the original
        // 1 KiB, which is why the buffer is 2 KiB (UefiBootInfoBuilder).
        //   0x400: ReadMsr(index)         → value
        //   0x420: WriteMsr(index, value) → void
        //   0x440/0x460: Read/WriteMxcsr
        //   0x480: ReadTsc()              → value (10 bytes)
        //   0x4A0: Cpuid(leaf, sub, regs) → void (~25 bytes)
        //
        // These used to sit at 0x200..0x28C, which was not the gap it looked
        // like: SehDispatch lays its context-restore shellcode down at 0x200
        // on the first exception. Whichever was emitted second overwrote the
        // other, and it only held because every MSR/TSC/MXCSR call happened
        // during boot, before the first exception — a ReadTsc after one would
        // have jumped into the middle of the restore code.
        private const uint ReadMsrOffset      = 0x400;
        private const uint WriteMsrOffset     = 0x420;
        private const uint ReadMxcsrOffset    = 0x440;
        private const uint WriteMxcsrOffset   = 0x460;
        private const uint ReadTscOffset      = 0x480;
        private const uint MsrStubsMinBuffer  = 0x490;
        private const uint CpuidOffset        = 0x4A0;
        private const uint CpuidMinBuffer     = 0x4C0;
        private const uint CatchReturnOffset    = 0x4C0;
        private const uint CatchReturnMinBuffer = 0x4E0;
        private const uint ReadFlagsOffset      = 0x4E0;
        private const uint ReadFlagsMinBuffer   = 0x4F0;
        // Descriptor tables (step196, Tss): sgdt, lgdt, ltr — 4 bytes each.
        private const uint StoreGdtOffset       = 0x4F0;
        private const uint LoadGdtOffset        = 0x500;
        private const uint LoadTrOffset         = 0x510;
        private const uint DescriptorMinBuffer  = 0x520;
        // AVX state (step199): mov cr4, rcx (4 bytes) and xgetbv (11 bytes).
        private const uint WriteCr4Offset       = 0x520;
        private const uint XgetbvOffset         = 0x530;
        private const uint XstateMinBuffer      = 0x540;
        // The running thread's words (ThreadArea, [ThreadStatic]): 17 bytes.
        private const uint ThreadWordsOffset    = 0x540;
        private const uint ThreadWordsMinBuffer = 0x560;
        // RDRAND (HardwareRandom): 13 bytes.
        private const uint RdRandOffset         = 0x560;
        private const uint RdRandMinBuffer      = 0x570;

        private const uint CmpXchg64Offset       = 0x1A0;
        private const uint Xchg64Offset          = 0x1C0;
        private const uint MemoryBarrierOffset   = 0x1E0;
        private const uint AtomicsStubsMinBuffer = 0x200;

        // Phase E4 cooperative-switch primitives.
        //   0x28C: Fxsave(buf)               → fxsave [rcx]; ret      (4 bytes)
        //   0x380: CoopSwitch(curr, next)    → save 8 GPRs + fxsave + RSP swap
        //                                      + fxrstor + pop 8 + ret (~50 bytes)
        // Buffer is 1024 bytes; free zones used: 0x28C..0x300 (~116 B) and
        // 0x380..0x400 (~128 B). If future phases overflow, bump
        // UefiBootInfoBuilder.AsmBufferSize.
        // 32-bit compare-and-swap, in the gap left after the sti;hlt stub
        // (0x29C, 8 bytes) and clear of the IRETQ resume stub at 0x300.
        private const uint CmpXchg32Offset       = 0x2B0;
        private const uint CmpXchg32MinBuffer    = 0x2C0;

        private const uint FxsaveOffset          = 0x28C;
        private const uint FxrstorOffset         = 0x294;
        private const uint StiHltOffset          = 0x29C;
        private const uint CoopSwitchOffset      = 0x380;
        private const uint CoopSwitchMinBuffer   = 0x400;

        // IRETQ-resume stub. Lives at 0x300 — clear of X64Asm 0..63, the
        // CoreClrSession GS-base wrmsr at 64, and the SehDispatch capture
        // (0x80) / restore (0x200, ~0x28C) blocks. Buffer is 1024.
        private const uint ResumeOffset      = 0x300;
        private const uint ResumeMinBuffer   = 0x380;

        private static bool s_initialized;
        private static void* s_execBuffer;
        private static uint s_execBufferSize;
        private static delegate* unmanaged<void> s_sti;
        private static delegate* unmanaged<void> s_cli;
        private static delegate* unmanaged<void> s_hlt;
        private static bool s_xsetbvReady;
        private static delegate* unmanaged<uint, ulong, void> s_xsetbv;
        private static bool s_readCr4Ready;
        private static delegate* unmanaged<ulong> s_readCr4;
        private static bool s_readGsQwordReady;
        private static delegate* unmanaged<ulong, ulong> s_readGsQword;
        private static bool s_writeGsBaseMsrReady;
        private static delegate* unmanaged<ulong, void> s_writeGsBaseMsr;
        private static bool s_readGsBaseMsrReady;
        private static delegate* unmanaged<ulong> s_readGsBaseMsr;
        private static bool s_cmpXchg32Ready;
        private static delegate* unmanaged<uint*, uint, uint, uint> s_cmpXchg32;
        private static bool s_cmpXchg64Ready;
        private static delegate* unmanaged<ulong*, ulong, ulong, ulong> s_cmpXchg64;
        private static bool s_xchg64Ready;
        private static delegate* unmanaged<ulong*, ulong, ulong> s_xchg64;
        private static bool s_memoryBarrierReady;
        private static delegate* unmanaged<void> s_memoryBarrier;
        private static bool s_fxsaveReady;
        private static delegate* unmanaged<byte*, void> s_fxsave;
        private static bool s_stiHltReady;
        private static delegate* unmanaged<void> s_stiHlt;
        private static bool s_fxrstorReady;
        private static delegate* unmanaged<byte*, void> s_fxrstor;
        private static bool s_coopSwitchReady;
        private static delegate* unmanaged<byte*, byte*, void> s_coopSwitch;
        private static bool s_resumeReady;
        private static delegate* unmanaged<void*, void> s_resume;

        public static bool IsAvailable => s_initialized;

        public static void SetExecBuffer(void* buffer, uint size)
        {
            s_execBuffer = buffer;
            s_execBufferSize = size;
        }

        public static void Sti()
        {
            if (!s_initialized && !TryInitialize())
                return;
            s_sti();
        }

        public static void Cli()
        {
            if (!s_initialized && !TryInitialize())
                return;
            s_cli();
        }

        public static void Hlt()
        {
            if (!s_initialized && !TryInitialize())
                return;
            s_hlt();
        }

        // xsetbv — set extended control register XCR[selector] = value.
        // Win64 ABI: RCX = selector (uint), RDX = value (ulong).
        // Selector 0 == XCR0 (FP/SIMD enable mask). Bit 0 = x87, bit 1 = SSE,
        // bit 2 = AVX-YMM, bits 5-7 = AVX-512 ZMM (E0 PV2 lock keeps it at
        // 0x3 — FXSAVE-only safe; see docs/threading-architecture.md §5).
        // Returns false if exec buffer unavailable; true on issue (caller
        // observes effect via #UD on subsequent VEX or via cpuid OSXSAVE).
        public static bool Xsetbv(uint selector, ulong value)
        {
            if (s_execBuffer == null || s_execBufferSize < XsetbvMinBuffer)
                return false;
            if (!s_xsetbvReady)
            {
                EmitXsetbv((byte*)s_execBuffer + XsetbvOffset);
                s_xsetbv = (delegate* unmanaged<uint, ulong, void>)((byte*)s_execBuffer + XsetbvOffset);
                s_xsetbvReady = true;
            }
            s_xsetbv(selector, value);
            return true;
        }

        // step 118 Wave 4 — body now compile-time emitted via
        // EmitXsetbvBootAsm (BootAsm.Generator + Iced). See X64Asm.BootAsm.cs.
        // Original byte sequence preserved here as reference:
        //   48 89 D0        mov rax, rdx        ; EAX = low 32 of value
        //   48 C1 EA 20     shr rdx, 32         ; EDX = high 32 of value
        //   0F 01 D1        xsetbv              ; XCR[ECX] = EDX:EAX
        //   C3              ret
        private static void EmitXsetbv(byte* p) => EmitXsetbvBootAsm(p);

        // Read CR4. Use to gate features that depend on CR4 bits — e.g.
        // bit 18 (OSXSAVE) controls whether xsetbv is legal. Returns false
        // if exec buffer unavailable.
        public static bool TryReadCr4(out ulong cr4)
        {
            cr4 = 0;
            if (s_execBuffer == null || s_execBufferSize < ReadCr4MinBuffer)
                return false;
            if (!s_readCr4Ready)
            {
                byte* p = (byte*)s_execBuffer + ReadCr4Offset;
                EmitReadCr4BootAsm(p);            // mov rax, cr4 ; ret
                s_readCr4 = (delegate* unmanaged<ulong>)p;
                s_readCr4Ready = true;
            }
            cr4 = s_readCr4();
            return true;
        }

        // Read an 8-byte value at gs:[offset]. RCX=offset (Win64 arg1).
        // Phase E2 — TEB facade reads (e.g., gs:[0x30] for Self,
        // gs:[0x58] for TLS slot array). Returns 0 if exec buffer is
        // unavailable (callers either trust the env or check separately).
        public static ulong ReadGsQword(uint offset)
        {
            if (s_execBuffer == null || s_execBufferSize < TebStubsMinBuffer)
                return 0;
            if (!s_readGsQwordReady)
            {
                byte* p = (byte*)s_execBuffer + ReadGsQwordOffset;
                EmitReadGsQwordBootAsm(p);        // gs: mov rax, [rcx] ; ret
                s_readGsQword = (delegate* unmanaged<ulong, ulong>)p;
                s_readGsQwordReady = true;
            }
            return s_readGsQword(offset);
        }

        // Write IA32_GS_BASE (MSR 0xC0000101) — sets the gs base to `value`.
        // After this, gs:[N] resolves to (value + N). Reusable on every
        // cooperative context switch (E4) to swap TEBs.
        public static bool WriteGsBaseMsr(ulong value)
        {
            if (s_execBuffer == null || s_execBufferSize < TebStubsMinBuffer)
                return false;
            if (!s_writeGsBaseMsrReady)
            {
                byte* p = (byte*)s_execBuffer + WriteGsBaseMsrOffset;
                EmitWriteGsBaseMsrBootAsm(p);     // IA32_GS_BASE := rcx
                s_writeGsBaseMsr = (delegate* unmanaged<ulong, void>)p;
                s_writeGsBaseMsrReady = true;
            }
            s_writeGsBaseMsr(value);
            return true;
        }

        private static void* s_threadWords;

        /// <summary>
        /// A stub returning the running thread's words (ThreadArea): called
        /// as a function pointer by thread statics in the kernel and in apps.
        /// Null without the exec buffer.
        /// </summary>
        public static void* ThreadWordsStub()
        {
            if (s_threadWords == null)
            {
                if (s_execBuffer == null || s_execBufferSize < ThreadWordsMinBuffer)
                    return null;
                byte* p = (byte*)s_execBuffer + ThreadWordsOffset;
                EmitThreadWordsBootAsm(p);
                s_threadWords = p;
            }
            return s_threadWords;
        }

        // Read IA32_GS_BASE — used to capture the current gs base before
        // a swap so the caller can restore it (probes, exception handlers
        // that need to save/restore TEB context).
        public static bool ReadGsBaseMsr(out ulong value)
        {
            value = 0;
            if (s_execBuffer == null || s_execBufferSize < TebStubsMinBuffer)
                return false;
            if (!s_readGsBaseMsrReady)
            {
                byte* p = (byte*)s_execBuffer + ReadGsBaseMsrOffset;
                EmitReadGsBaseMsrBootAsm(p);      // RAX := IA32_GS_BASE
                s_readGsBaseMsr = (delegate* unmanaged<ulong>)p;
                s_readGsBaseMsrReady = true;
            }
            value = s_readGsBaseMsr();
            return true;
        }

        private static bool s_readMsrReady, s_writeMsrReady;
        private static delegate* unmanaged<uint, ulong> s_readMsr;
        private static delegate* unmanaged<uint, ulong, void> s_writeMsr;

        /// <summary>Read a model-specific register.</summary>
        public static bool ReadMsr(uint index, out ulong value)
        {
            value = 0;
            if (s_execBuffer == null || s_execBufferSize < MsrStubsMinBuffer)
                return false;
            if (!s_readMsrReady)
            {
                byte* p = (byte*)s_execBuffer + ReadMsrOffset;
                EmitReadMsrBootAsm(p);
                s_readMsr = (delegate* unmanaged<uint, ulong>)p;
                s_readMsrReady = true;
            }
            value = s_readMsr(index);
            return true;
        }

        /// <summary>Write a model-specific register.</summary>
        public static bool WriteMsr(uint index, ulong value)
        {
            if (s_execBuffer == null || s_execBufferSize < MsrStubsMinBuffer)
                return false;
            if (!s_writeMsrReady)
            {
                byte* p = (byte*)s_execBuffer + WriteMsrOffset;
                EmitWriteMsrBootAsm(p);
                s_writeMsr = (delegate* unmanaged<uint, ulong, void>)p;
                s_writeMsrReady = true;
            }
            s_writeMsr(index, value);
            return true;
        }

        private static ulong s_catchReturnCallback;

        /// <summary>
        /// Address of the return address for C++ catch funclets, or 0 without
        /// the exec buffer. An MSVC catch funclet returns the address to
        /// continue at in RAX; its <c>ret</c> lands here, which calls
        /// <paramref name="callback"/> (the catch is over) and goes on to it:
        /// <code>
        /// push rax; sub rsp,28h; mov rax,callback; call rax;
        /// add rsp,28h; pop rax; jmp rax
        /// </code>
        /// Entered at the parent's body RSP (16-aligned at a call site), so
        /// the push and 28h leave the call aligned. Volatile registers are
        /// dead at a catch continuation, as after any unwind.
        /// </summary>
        public static ulong CatchReturnStub(ulong callback)
        {
            if (s_execBuffer == null || s_execBufferSize < CatchReturnMinBuffer || callback == 0)
                return 0;
            byte* p = (byte*)s_execBuffer + CatchReturnOffset;
            if (s_catchReturnCallback != callback)
            {
                p[0] = 0x50;                                        // push rax
                p[1] = 0x48; p[2] = 0x83; p[3] = 0xEC; p[4] = 0x28; // sub rsp, 28h
                p[5] = 0x48; p[6] = 0xB8;                           // mov rax, imm64
                *(ulong*)(p + 7) = callback;
                p[15] = 0xFF; p[16] = 0xD0;                         // call rax
                p[17] = 0x48; p[18] = 0x83; p[19] = 0xC4; p[20] = 0x28; // add rsp, 28h
                p[21] = 0x58;                                       // pop rax
                p[22] = 0xFF; p[23] = 0xE0;                         // jmp rax
                s_catchReturnCallback = callback;
            }
            return (ulong)p;
        }

        /// <summary>The stub's address once emitted, else 0 (for the unwinder to recognise it).</summary>
        public static ulong CatchReturnStubAddress
            => s_catchReturnCallback == 0 ? 0 : (ulong)((byte*)s_execBuffer + CatchReturnOffset);

        private static bool s_cpuidReady;
        private static delegate* unmanaged<uint, uint, uint*, void> s_cpuid;

        /// <summary>
        /// Executes CPUID for <paramref name="leaf"/>/<paramref name="subleaf"/>;
        /// <paramref name="regs"/> receives EAX, EBX, ECX, EDX.
        /// </summary>
        public static bool Cpuid(uint leaf, uint subleaf, uint* regs)
        {
            if (regs == null || s_execBuffer == null || s_execBufferSize < CpuidMinBuffer)
                return false;
            if (!s_cpuidReady)
            {
                byte* p = (byte*)s_execBuffer + CpuidOffset;
                EmitCpuidBootAsm(p);
                s_cpuid = (delegate* unmanaged<uint, uint, uint*, void>)p;
                s_cpuidReady = true;
            }
            s_cpuid(leaf, subleaf, regs);
            return true;
        }

        private static bool s_readTscReady;
        private static delegate* unmanaged<ulong> s_readTsc;

        /// <summary>CPU timestamp counter.</summary>
        public static bool ReadTsc(out ulong value)
        {
            value = 0;
            if (s_execBuffer == null || s_execBufferSize < MsrStubsMinBuffer)
                return false;
            if (!s_readTscReady)
            {
                byte* p = (byte*)s_execBuffer + ReadTscOffset;
                EmitReadTscBootAsm(p);
                s_readTsc = (delegate* unmanaged<ulong>)p;
                s_readTscReady = true;
            }
            value = s_readTsc();
            return true;
        }

        private static bool s_rdRandReady;
        private static delegate* unmanaged<ulong*, int> s_rdRand;

        /// <summary>
        /// One RDRAND: true with 64 random bits in <paramref name="value"/>,
        /// false when the instruction said no data this time (CF clear —
        /// retry) or the stub cannot be placed. The caller checks CPUID first:
        /// on a CPU without RDRAND the instruction faults.
        /// </summary>
        public static bool RdRand(out ulong value)
        {
            value = 0;
            if (s_execBuffer == null || s_execBufferSize < RdRandMinBuffer)
                return false;
            if (!s_rdRandReady)
            {
                byte* p = (byte*)s_execBuffer + RdRandOffset;
                EmitRdRandBootAsm(p);
                s_rdRand = (delegate* unmanaged<ulong*, int>)p;
                s_rdRandReady = true;
            }
            ulong v;
            if (s_rdRand(&v) == 0) return false;
            value = v;
            return true;
        }

        private static bool s_readMxcsrReady, s_writeMxcsrReady;
        private static delegate* unmanaged<uint> s_readMxcsr;
        private static delegate* unmanaged<uint, void> s_writeMxcsr;

        /// <summary>SSE control word: rounding mode and exception masks.</summary>
        public static bool ReadMxcsr(out uint value)
        {
            value = 0;
            if (s_execBuffer == null || s_execBufferSize < MsrStubsMinBuffer)
                return false;
            if (!s_readMxcsrReady)
            {
                byte* p = (byte*)s_execBuffer + ReadMxcsrOffset;
                EmitReadMxcsrBootAsm(p);
                s_readMxcsr = (delegate* unmanaged<uint>)p;
                s_readMxcsrReady = true;
            }
            value = s_readMxcsr();
            return true;
        }

        public static bool WriteMxcsr(uint value)
        {
            if (s_execBuffer == null || s_execBufferSize < MsrStubsMinBuffer)
                return false;
            if (!s_writeMxcsrReady)
            {
                byte* p = (byte*)s_execBuffer + WriteMxcsrOffset;
                EmitWriteMxcsrBootAsm(p);
                s_writeMxcsr = (delegate* unmanaged<uint, void>)p;
                s_writeMxcsrReady = true;
            }
            s_writeMxcsr(value);
            return true;
        }

        // Phase E3 — atomic compare-exchange on a 64-bit memory location.
        // Win64 ABI:  RCX = location, RDX = value, R8 = comparand.
        // Semantics: if *location == comparand → *location = value, return
        // comparand. Else → return *location (unchanged). LOCK prefix on
        // cmpxchg makes the read-modify-write atomic across all cores.
        // Returns the value that WAS at *location before the call (matches
        // .NET Interlocked.CompareExchange convention).
        //
        //   4C 89 C0          mov rax, r8        ; RAX = comparand
        //   F0 48 0F B1 11    lock cmpxchg [rcx], rdx
        //   C3                ret                ; RAX = old *location
        public static ulong CmpXchg64(ulong* location, ulong value, ulong comparand)
        {
            if (s_execBuffer == null || s_execBufferSize < AtomicsStubsMinBuffer)
                return 0;
            if (!s_cmpXchg64Ready)
            {
                byte* p = (byte*)s_execBuffer + CmpXchg64Offset;
                EmitCmpXchg64BootAsm(p);          // mov rax,r8 ; lock cmpxchg [rcx],rdx
                s_cmpXchg64 = (delegate* unmanaged<ulong*, ulong, ulong, ulong>)p;
                s_cmpXchg64Ready = true;
            }
            return s_cmpXchg64(location, value, comparand);
        }

        // 32-bit compare-and-swap. Win64 ABI: RCX = location, EDX = value,
        // R8D = comparand; returns the previous value in EAX.
        //
        // The 64-bit form above cannot stand in for this one: a wider swap
        // would read and write the four bytes next door, and those belong to
        // someone else.
        //
        //   44 89 C0       mov eax, r8d       ; EAX = comparand
        //   F0 0F B1 11    lock cmpxchg [rcx], edx
        //   C3             ret                ; EAX = old *location
        public static uint CmpXchg32(uint* location, uint value, uint comparand)
        {
            if (s_execBuffer == null || s_execBufferSize < CmpXchg32MinBuffer)
                return 0;
            if (!s_cmpXchg32Ready)
            {
                byte* p = (byte*)s_execBuffer + CmpXchg32Offset;
                EmitCmpXchg32BootAsm(p);
                s_cmpXchg32 = (delegate* unmanaged<uint*, uint, uint, uint>)p;
                s_cmpXchg32Ready = true;
            }
            return s_cmpXchg32(location, value, comparand);
        }

        // Phase E3 — atomic exchange. Win64 ABI: RCX = location, RDX = value.
        // XCHG with a memory operand is implicitly locked (no F0 prefix
        // needed). Sets *location = value, returns previous *location.
        //
        //   48 87 11    xchg [rcx], rdx        ; swap; RDX = old *location
        //   48 89 D0    mov  rax, rdx          ; RAX = old (return value)
        //   C3          ret
        public static ulong Xchg64(ulong* location, ulong value)
        {
            if (s_execBuffer == null || s_execBufferSize < AtomicsStubsMinBuffer)
                return 0;
            if (!s_xchg64Ready)
            {
                byte* p = (byte*)s_execBuffer + Xchg64Offset;
                EmitXchg64BootAsm(p);             // xchg [rcx],rdx ; mov rax,rdx
                s_xchg64 = (delegate* unmanaged<ulong*, ulong, ulong>)p;
                s_xchg64Ready = true;
            }
            return s_xchg64(location, value);
        }

        // Phase E3 — full memory barrier (mfence). Serialises all prior
        // loads + stores against all subsequent loads + stores. Required
        // between unrelated atomic ops where ordering matters but cmpxchg/
        // xchg's implicit lock isn't on the dependency.
        //
        //   0F AE F0    mfence
        //   C3          ret
        public static void MemoryBarrier()
        {
            if (s_execBuffer == null || s_execBufferSize < AtomicsStubsMinBuffer)
                return;
            if (!s_memoryBarrierReady)
            {
                byte* p = (byte*)s_execBuffer + MemoryBarrierOffset;
                EmitMemoryBarrierBootAsm(p);      // mfence ; ret
                s_memoryBarrier = (delegate* unmanaged<void>)p;
                s_memoryBarrierReady = true;
            }
            s_memoryBarrier();
        }

        // Phase E4 — write the current FP/SIMD state to a 512-byte
        // 16-byte aligned buffer. Used at thread spawn to give each new
        // Thread a valid initial FXSAVE image (so the first fxrstor on
        // switch-in doesn't load garbage). RCX = buf (Win64 arg1).
        //
        //   0F AE 01    fxsave [rcx]
        //   C3          ret
        public static void Fxsave(byte* buf)
        {
            if (buf == null) return;
            if (s_execBuffer == null || s_execBufferSize < CoopSwitchMinBuffer)
                return;
            if (!s_fxsaveReady)
            {
                byte* p = (byte*)s_execBuffer + FxsaveOffset;
                EmitFxsaveBootAsm(p);             // fxsave [rcx] ; ret
                s_fxsave = (delegate* unmanaged<byte*, void>)p;
                s_fxsaveReady = true;
            }
            s_fxsave(buf);
        }

        /// <summary>
        /// Enable interrupts and halt until one arrives, as a single
        /// instruction pair. Returns once the CPU has been woken.
        /// </summary>
        /// <remarks>
        /// Only safe once something can actually wake us — with the legacy PIC
        /// masked and no timer armed this would sleep forever. Callers check
        /// LocalApic.IsEnabled.
        /// </remarks>
        private static delegate* unmanaged<ulong> s_readFlags;

        /// <summary>
        /// Whether interrupts are enabled (RFLAGS.IF): a deferred switch must
        /// not happen with them off (step196). False when the stub is not there.
        /// </summary>
        public static bool InterruptsEnabled()
        {
            if (s_readFlags == null)
            {
                if (s_execBuffer == null || s_execBufferSize < ReadFlagsMinBuffer)
                    return false;
                byte* p = (byte*)s_execBuffer + ReadFlagsOffset;
                p[0] = 0x9C;                     // pushfq
                p[1] = 0x58;                     // pop rax
                p[2] = 0xC3;                     // ret
                s_readFlags = (delegate* unmanaged<ulong>)p;
            }
            return (s_readFlags() & 0x200) != 0;
        }

        // A few bytes of code in the exec buffer, written on first use.
        private static void* Stub(uint offset, byte b0, byte b1, byte b2, byte b3)
        {
            byte* p = (byte*)s_execBuffer + offset;
            p[0] = b0; p[1] = b1; p[2] = b2; p[3] = b3;
            return p;
        }

        /// <summary>sgdt [rcx]: the 10-byte GDTR (limit, base) into <paramref name="gdtr"/>.</summary>
        public static bool StoreGdt(byte* gdtr)
        {
            if (s_execBuffer == null || s_execBufferSize < DescriptorMinBuffer) return false;
            ((delegate* unmanaged<byte*, void>)Stub(StoreGdtOffset, 0x0F, 0x01, 0x01, 0xC3))(gdtr);
            return true;
        }

        /// <summary>lgdt [rcx].</summary>
        public static bool LoadGdt(byte* gdtr)
        {
            if (s_execBuffer == null || s_execBufferSize < DescriptorMinBuffer) return false;
            ((delegate* unmanaged<byte*, void>)Stub(LoadGdtOffset, 0x0F, 0x01, 0x11, 0xC3))(gdtr);
            return true;
        }

        /// <summary>ltr cx: the task register to the TSS descriptor at <paramref name="selector"/>.</summary>
        public static bool LoadTaskRegister(ushort selector)
        {
            if (s_execBuffer == null || s_execBufferSize < DescriptorMinBuffer) return false;
            ((delegate* unmanaged<ushort, void>)Stub(LoadTrOffset, 0x0F, 0x00, 0xD9, 0xC3))(selector);
            return true;
        }

        /// <summary>mov cr4, rcx.</summary>
        public static bool WriteCr4(ulong value)
        {
            if (s_execBuffer == null || s_execBufferSize < XstateMinBuffer) return false;
            ((delegate* unmanaged<ulong, void>)Stub(WriteCr4Offset, 0x0F, 0x22, 0xE1, 0xC3))(value);
            return true;
        }

        /// <summary>xgetbv: XCR[selector]. Needs CR4.OSXSAVE, or it raises #UD.</summary>
        public static bool TryXgetbv(uint selector, out ulong value)
        {
            value = 0;
            if (s_execBuffer == null || s_execBufferSize < XstateMinBuffer) return false;
            byte* p = (byte*)s_execBuffer + XgetbvOffset;
            EmitXgetbvBootAsm(p);
            value = ((delegate* unmanaged<uint, ulong>)p)(selector);
            return true;
        }

        /// <summary>
        /// The interrupt path saves the full XSAVE image (x87, SSE, AVX) instead
        /// of FXSAVE's. Set once at boot, when XCR0 gains AVX state, together
        /// with re-emitting the common stub (Idt.UseXsave) and the resume stub.
        /// </summary>
        public static bool UsesXsave { get; private set; }

        public static void UseXsave()
        {
            UsesXsave = true;
            if (s_execBuffer != null && s_execBufferSize >= ResumeMinBuffer)
                EmitResume((byte*)s_execBuffer + ResumeOffset);
        }

        public static void StiHlt()
        {
            if (s_execBuffer == null || s_execBufferSize < CoopSwitchMinBuffer)
                return;
            if (!s_stiHltReady)
            {
                byte* p = (byte*)s_execBuffer + StiHltOffset;
                EmitStiHltBootAsm(p);
                s_stiHlt = (delegate* unmanaged<void>)p;
                s_stiHltReady = true;
            }
            s_stiHlt();
        }

        // Load FP/SIMD state from a 512-byte 16-byte aligned image. Lives at
        // FxsaveOffset + 8, inside the same free zone (fxsave is 4 bytes).
        //
        //   0F AE 09    fxrstor [rcx]
        //   C3          ret
        public static void Fxrstor(byte* buf)
        {
            if (buf == null) return;
            if (s_execBuffer == null || s_execBufferSize < CoopSwitchMinBuffer)
                return;
            if (!s_fxrstorReady)
            {
                byte* p = (byte*)s_execBuffer + FxrstorOffset;
                EmitFxrstorBootAsm(p);            // fxrstor [rcx] ; ret
                s_fxrstor = (delegate* unmanaged<byte*, void>)p;
                s_fxrstorReady = true;
            }
            s_fxrstor(buf);
        }

        // Phase E4 cooperative context switch + Phase E9.b gs-base swap.
        // RCX = curr context block, RDX = next context block.
        // ContextBlock layout (16-byte aligned):
        //   +0x00 SavedRsp     (ulong) — updated here
        //   +0x08 Teb          (ulong) — IA32_GS_BASE to load post-switch;
        //                                0 = skip (no per-thread TEB)
        //   +0x10 FxsaveArea   (512 bytes, 16-byte aligned)
        //
        // Saves 8 callee-saved GPRs + FP state of CURR, swaps RSP from
        // CURR to NEXT, restores 8 callee-saved GPRs + FP state of NEXT,
        // optionally loads new gs base (IA32_GS_BASE MSR) from next.Teb,
        // returns into NEXT's resumption point.
        //
        //   53            push rbx
        //   55            push rbp
        //   56            push rsi
        //   57            push rdi
        //   41 54         push r12
        //   41 55         push r13
        //   41 56         push r14
        //   41 57         push r15
        //   0F AE 41 10   fxsave  [rcx + 0x10]
        //   48 89 21      mov     [rcx], rsp
        //   48 8B 22      mov     rsp, [rdx]
        //   0F AE 4A 10   fxrstor [rdx + 0x10]
        //   ; Phase E9.b: optional gs-base swap.
        //   48 8B 42 08   mov     rax, [rdx + 8]    ; rax = next.Teb
        //   48 85 C0      test    rax, rax
        //   74 0E         jz      .skip_gs          ; skip if 0
        //   48 89 C2      mov     rdx, rax          ; rdx = Teb (full)
        //   48 C1 EA 20   shr     rdx, 32           ; edx = high 32
        //   B9 01 01 00 C0  mov   ecx, 0xC0000101  ; IA32_GS_BASE MSR
        //   0F 30         wrmsr                    ; gs_base = edx:eax
        //   ; .skip_gs:
        //   41 5F         pop r15
        //   41 5E         pop r14
        //   41 5D         pop r13
        //   41 5C         pop r12
        //   5F            pop rdi
        //   5E            pop rsi
        //   5D            pop rbp
        //   5B            pop rbx
        //   C3            ret
        // Total: 39 + 23 = 62 bytes.
        public static bool CoopSwitch(byte* currCtx, byte* nextCtx)
        {
            if (currCtx == null || nextCtx == null) return false;
            if (s_execBuffer == null || s_execBufferSize < CoopSwitchMinBuffer)
                return false;
            if (!s_coopSwitchReady)
            {
                byte* p = (byte*)s_execBuffer + CoopSwitchOffset;
                // step 119 Wave 5 — compile-time codegen via BootAsm.Generator
                // (walker now supports labels for the `jz .skip_gs` forward
                // jump). See X64Asm.BootAsm.cs.
                EmitCoopSwitchBootAsm(p);
                s_coopSwitch = (delegate* unmanaged<byte*, byte*, void>)p;
                s_coopSwitchReady = true;
            }
            s_coopSwitch(currCtx, nextCtx);
            return true;
        }

        // Restore all GPRs from an Idt.InterruptFrame and IRETQ back to the
        // faulting instruction (RIP/CS/RFLAGS/RSP/SS popped from the frame —
        // RFLAGS.IF is thus restored to its pre-fault value, unlike the
        // STI-bypass catch path). `frame` points at the InterruptFrame the
        // common stub built; its fields are sequential ulongs:
        //   Cr2=0 Rax=8 Rcx=16 Rdx=24 Rbx=32 Rsi=40 Rdi=48 Rbp=56
        //   R8=64 R9=72 R10=80 R11=88 R12=96 R13=104 R14=112 R15=120
        //   Vector=128 Err=136 Rip=144 Cs=152 Rflags=160 Rsp=168 Ss=176
        // We lea rsp→&Rip so the trailing IRETQ consumes Rip..Ss in order.
        // Never returns on success (iretq). Returns false only if the exec
        // buffer is unavailable (caller falls back to the panic path).
        public static bool TryResumeFrame(void* frame)
        {
            if (s_execBuffer == null || s_execBufferSize < ResumeMinBuffer)
                return false;
            if (!s_resumeReady)
                EmitResume((byte*)s_execBuffer + ResumeOffset);
            s_resume(frame);          // iretq — does not return
            return true;              // unreachable
        }

        // step 118 Wave 4 — body now compile-time emitted via
        // EmitResumeBootAsm (BootAsm.Generator + Iced). See X64Asm.BootAsm.cs.
        // 14× `mov reg, [rcx+disp]`, `lea rsp, [rcx+0x90]`, restore Rcx, iretq.
        // Iced picks disp8 for offsets <128 → resulting stub is shorter than
        // the original force-disp32 form; same semantics. RCX = frame*.
        private static void EmitResume(byte* p)
        {
            if (UsesXsave) EmitResumeXsaveBootAsm(p);
            else EmitResumeBootAsm(p);
            s_resume = (delegate* unmanaged<void*, void>)p;
            s_resumeReady = true;
        }

        private static bool TryInitialize()
        {
            if (s_initialized) return true;
            if (s_execBuffer == null || s_execBufferSize < MinBufferSize)
                return false;

            byte* stub = (byte*)s_execBuffer;

            // Zero only the slots we use (avoid touching unrelated memory).
            for (int i = 0; i < (int)MinBufferSize; i++) stub[i] = 0;

            // step 119 Wave 5 — compile-time codegen via BootAsm.Generator.
            EmitStiBootAsm(stub + StiOffset);
            EmitCliBootAsm(stub + CliOffset);
            EmitHltBootAsm(stub + HltOffset);

            s_sti = (delegate* unmanaged<void>)(stub + StiOffset);
            s_cli = (delegate* unmanaged<void>)(stub + CliOffset);
            s_hlt = (delegate* unmanaged<void>)(stub + HltOffset);
            s_initialized = true;
            return true;
        }
    }
}
