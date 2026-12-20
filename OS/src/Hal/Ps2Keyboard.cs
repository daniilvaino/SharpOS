namespace OS.Hal
{
    // Phase B#3 sub-step 1 — own i8042/PS-2 keyboard, independent of the
    // UEFI SimpleTextInput path (the Phase-B post-EBS off-ramp analogue
    // of the own 16550 UART vs the UEFI ConOut mirror).
    //
    // Deliberately NON-DESTRUCTIVE while UEFI is still alive: we only
    // read STATUS (0x64) and drain DATA (0x60) — no controller self-test
    // / reset / config-byte rewrite, because UEFI's own 8042 driver
    // still feeds the launcher and a 0xAA/0x60 sequence would disturb
    // shared controller state (targeted, not sledgehammer). Full
    // controller ownership (self-test, enable, IRQ1) belongs to the
    // post-EBS take-over (Phase C) / the interactive shell.
    //
    // Scancode set 1 (QEMU's i8042 runs translation on, emitting set-1
    // make/break: break = make | 0x80, 0xE0 = extended prefix). The
    // decoder is a pure function over (scancode, modifier state) — unit
    // testable headless with a synthetic script, no hardware needed.
    internal static class Ps2Keyboard
    {
        private const ushort Data = 0x60;
        private const ushort Status = 0x64;

        private const byte StsOutputFull = 0x01;  // OBF — byte waiting in 0x60
        private const byte StsAuxData = 0x20;      // data is from the mouse

        // Modifier latch (value-typed statics — no cctor trap).
        private static bool s_shift;
        private static bool s_caps;
        private static bool s_extended;
        private static bool s_ctrl;
        private static bool s_alt;

        // Live modifier latch, for consumers that report key *events* rather than
        // characters (the Win32 console input path needs dwControlKeyState).
        public static bool ShiftHeld => s_shift;
        public static bool CtrlHeld => s_ctrl;
        public static bool AltHeld => s_alt;
        public static bool CapsLockOn => s_caps;

        public static byte ReadStatus() => PortIo.In8(Status);

        // True iff an 8042 plausibly responds (QEMU/real: not the
        // all-ones float of an absent port).
        public static bool IsPresent() => PortIo.In8(Status) != 0xFF;

        // Non-blocking single-byte read of a *keyboard* scancode. Skips
        // mouse (AUX) bytes. Returns false when nothing is pending.
        public static bool TryReadScancode(out byte scancode)
        {
            scancode = 0;

            // "Is a byte waiting" and "take it" are one operation. Split by a
            // thread switch, two readers both see the byte and one of them
            // takes it twice — the other gets whatever arrived next, or
            // nothing. Losing a keystroke is the mild outcome; reading the
            // status of one byte and the data of another is the real one.
            OS.Kernel.Threading.Preemption.Suppress();
            byte sts = PortIo.In8(Status);
            bool pending = (sts & StsOutputFull) != 0;
            byte b = pending ? PortIo.In8(Data) : (byte)0;
            OS.Kernel.Threading.Preemption.Allow();

            if (!pending) return false;
            if ((sts & StsAuxData) != 0) return false;   // mouse byte — drop
            scancode = b;
            return true;
        }

        // Drain up to `max` pending keyboard bytes, decoding each through
        // the pure decoder. Returns the count drained (0 = idle).
        public static int Poll(int max)
        {
            int n = 0;
            while (n < max && TryReadScancode(out byte sc))
            {
                Decode(sc, out _, out _);
                n++;
            }
            return n;
        }

        public enum KeyKind { None, Char, Enter, Backspace, Escape, Control,
            Up, Down, Left, Right,
            // The rest of the navigation cluster. All are 0xE0-prefixed and
            // were previously classed Control, i.e. dropped: a line editor
            // needs them, so they get their own kinds rather than a guessed
            // character. Consumers that only know the older kinds ignore
            // these through their default case, as before.
            Delete, Insert, Home, End, PageUp, PageDown }

        // Pure: feed one set-1 scancode + current modifier latch, get a
        // classified key. Make codes only produce output; break codes
        // (>=0x80) only update modifier state. 0xE0 sets the extended
        // latch for the next byte (extended keys are classed Control
        // here — the line editor only needs Char/Enter/Backspace/Esc).
        public static KeyKind Decode(byte sc, out char ch, out byte make)
            => DecodeEx(sc, out ch, out make, out _, out _);

        // Full-information variant (step143): also reports the extended
        // (0xE0) latch and make/break so the app key service can forward
        // RAW key events (DOOM needs releases for held-key movement). The
        // legacy Decode contract is unchanged — breaks still classify as
        // None/Control for the shell/line-editor path.
        public static KeyKind DecodeEx(byte sc, out char ch, out byte make, out bool extended, out bool isBreak)
        {
            ch = '\0';
            make = (byte)(sc & 0x7F);
            isBreak = (sc & 0x80) != 0;
            extended = false;

            if (sc == 0xE0) { s_extended = true; return KeyKind.None; }
            bool ext = s_extended;
            extended = ext;
            s_extended = false;

            // Modifier make/break (left+right shift = 0x2A/0x36; ctrl 0x1D, alt 0x38 —
            // the extended variants are right-ctrl / right-alt and latch the same).
            if (make == 0x2A || make == 0x36) { s_shift = !isBreak; return KeyKind.Control; }
            if (make == 0x1D) { s_ctrl = !isBreak; return KeyKind.Control; }
            if (make == 0x38) { s_alt = !isBreak; return KeyKind.Control; }
            if (make == 0x3A && !isBreak) { s_caps = !s_caps; return KeyKind.Control; }
            if (isBreak) return KeyKind.None;          // ignore other releases
            if (ext)                                   // 0xE0-prefixed keys
            {
                switch (make)
                {
                    case 0x48: return KeyKind.Up;
                    case 0x50: return KeyKind.Down;
                    case 0x4B: return KeyKind.Left;
                    case 0x4D: return KeyKind.Right;
                    case 0x53: return KeyKind.Delete;
                    case 0x52: return KeyKind.Insert;
                    case 0x47: return KeyKind.Home;
                    case 0x4F: return KeyKind.End;
                    case 0x49: return KeyKind.PageUp;
                    case 0x51: return KeyKind.PageDown;
                    default:   return KeyKind.Control;  // other extended — n/a
                }
            }

            if (make == 0x1C) return KeyKind.Enter;
            if (make == 0x0E) return KeyKind.Backspace;
            if (make == 0x01) return KeyKind.Escape;

            if (make >= Set1Normal.Length) return KeyKind.Control;
            byte baseCh = Set1Normal[make];
            if (baseCh == 0) return KeyKind.Control;

            bool upper = s_shift ^ (s_caps && baseCh >= (byte)'a' && baseCh <= (byte)'z');
            byte outCh = upper ? Set1Shift[make] : baseCh;
            if (outCh == 0) outCh = baseCh;
            // Ctrl with a letter is its control character, as a terminal
            // delivers it: Ctrl+C = 0x03, Ctrl+L = 0x0C (a line editor's keys).
            if (s_ctrl && baseCh >= (byte)'a' && baseCh <= (byte)'z') outCh = (byte)(baseCh & 0x1F);
            ch = (char)outCh;
            return KeyKind.Char;
        }

        public static void ResetState()
        {
            s_shift = false; s_caps = false; s_extended = false;
            s_ctrl = false; s_alt = false;
        }

        // Set-1 make-code -> ASCII, index = scancode (0x00..0x39). 0 =
        // not a printable key. static readonly byte[] is safe here
        // (Phase 4, post GcStaticsMaterializer — same as Font8x8/
        // CoreClrSession). Shift table = the US-QWERTY shifted glyphs.
        private static readonly byte[] Set1Normal = new byte[0x40]
        {
            0,    0,    (byte)'1',(byte)'2',(byte)'3',(byte)'4',(byte)'5',(byte)'6', // 00-07
            (byte)'7',(byte)'8',(byte)'9',(byte)'0',(byte)'-',(byte)'=',0,(byte)'\t', // 08-0F (0E=bksp handled above, 0F=tab)
            (byte)'q',(byte)'w',(byte)'e',(byte)'r',(byte)'t',(byte)'y',(byte)'u',(byte)'i', // 10-17
            (byte)'o',(byte)'p',(byte)'[',(byte)']',0,    0,    (byte)'a',(byte)'s', // 18-1F (1C=enter,1D=ctrl)
            (byte)'d',(byte)'f',(byte)'g',(byte)'h',(byte)'j',(byte)'k',(byte)'l',(byte)';', // 20-27
            (byte)'\'',(byte)'`',0,   (byte)'\\',(byte)'z',(byte)'x',(byte)'c',(byte)'v', // 28-2F (2A=lshift)
            (byte)'b',(byte)'n',(byte)'m',(byte)',',(byte)'.',(byte)'/',0,   (byte)'*', // 30-37 (36=rshift)
            0,    (byte)' ',0,    0,    0,    0,    0,    0,                       // 38-3F (39=space)
        };

        private static readonly byte[] Set1Shift = new byte[0x40]
        {
            0,    0,    (byte)'!',(byte)'@',(byte)'#',(byte)'$',(byte)'%',(byte)'^', // 00-07
            (byte)'&',(byte)'*',(byte)'(',(byte)')',(byte)'_',(byte)'+',0,(byte)'\t', // 08-0F (Shift+Tab = back-tab)
            (byte)'Q',(byte)'W',(byte)'E',(byte)'R',(byte)'T',(byte)'Y',(byte)'U',(byte)'I', // 10-17
            (byte)'O',(byte)'P',(byte)'{',(byte)'}',0,    0,    (byte)'A',(byte)'S', // 18-1F
            (byte)'D',(byte)'F',(byte)'G',(byte)'H',(byte)'J',(byte)'K',(byte)'L',(byte)':', // 20-27
            (byte)'"',(byte)'~',0,    (byte)'|',(byte)'Z',(byte)'X',(byte)'C',(byte)'V', // 28-2F
            (byte)'B',(byte)'N',(byte)'M',(byte)'<',(byte)'>',(byte)'?',0,   (byte)'*', // 30-37
            0,    (byte)' ',0,    0,    0,    0,    0,    0,                       // 38-3F
        };
    }
}
