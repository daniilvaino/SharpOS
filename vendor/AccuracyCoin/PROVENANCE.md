# AccuracyCoin — NES accuracy test cartridge

**Upstream:** https://github.com/100thCoin/AccuracyCoin
**Snapshot:** 2026-12-24, commit `725a87f04f9162a46c665d032056f3b1858281cb`
(step259; before it `b037b41`, 2026-11-04, MIT)
**License:** MITNC-1.0 (see [LICENSE](LICENSE), as upstream ships it since
2026-12-24) — MIT with Anthropic and its products excluded; © Chris Siebert. The ROM
is committed in the upstream tree next to that LICENSE, built from the author's own
`AccuracyCoin.asm`.
**Taken:** `AccuracyCoin.nes` only (40976 bytes, sha256
`f85ef400ac80ef827934bdb700040edf3185fa2f2f0f3333e719293dcfc57c0f`), iNES, mapper 0
(NROM), 32 KiB PRG.
**Not taken:** the assembly source, the tile sheets, `nesasm.exe` — the ROM is built
upstream; nothing here rebuilds it.

A large set of NES accuracy tests on one cartridge, by the author of TriCNES (also in
the image). Staged as `\games\ACCURACYCOIN.NES`; both emulators open it
(`TRICNES.EXE`/`FAMI.EXE` with the path, or from its tile in the launcher).
