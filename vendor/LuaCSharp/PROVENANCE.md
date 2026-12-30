# Lua-CSharp — vendored cut

**Upstream:** https://github.com/nuskey8/Lua-CSharp
**Snapshot:** commit `0fb05ff0457b7174baec4b546c86d900090f0f5c` (2026-11-12,
"Merge pull request #400 from nuskey8/fix/debugger-review-findings"), package
version 0.5.8
**License:** MIT (see [LICENSE](LICENSE)) — © 2025 Yusuke Nakada
**Purpose:** a Lua 5.2 interpreter written in C#: the `LUA` program
(`apps_native/LuaApp`) — scripts, a prompt, and a stage of an object pipeline
(a message in as a Lua table, a table or text out).

## Included

`src/Lua/**/*.cs` and `src/Lua.Annotations/**/*.cs` — the interpreter, its
standard libraries and the attribute types it uses. Compiled straight into the
app image (`LuaApp.csproj`), with no project of their own.

`SharpOS/GlobalUsings.cs` is ours, not upstream's: the implicit usings the
upstream project gets from the SDK, plus two aliases for names std's
internal types share with Lua's once both are compiled into one assembly.

## Excluded

- The upstream projects (`*.csproj`), `tests/`, `sandbox/`, `docs/`, `tools/`,
  `editor-extensions/`, and the `Lua.Unity` and `Lua.SourceGenerator` packages.
- `src/Lua.Debugger` and `src/Lua.Debugger.Dap` — the embedded debugger and
  its Debug Adapter Protocol server (sockets, JSON). Separate projects
  upstream; nothing here attaches a debugger. What stays in `src/Lua` is the
  VM's side of it (`Runtime/LuaDebugCode.cs`, `LuaGlobalState.Debugger`):
  without an attached session the field is null and the VM runs the
  prototype's own code.
- `src/Lua/InternalVisibleTo.cs` — present but not compiled (one assembly here).
- `src/Lua/Internal/ValueStringBuilder.cs` — present but not compiled: std has
  the same BCL type.

## Local edits

Each is marked `SharpOS cut:` at the place. The reasons are the target
runtime's, not the library's:

- **No default or static interface members** (CS8701 on this runtime):
  `ILuaStream`, `ILuaFileSystem`, `LuaUserData` — the default bodies moved to
  `LuaStreamDefaults` and to the implementers (`BufferedOutputStream`,
  `ConsoleStandardIO`, `LuaStream`, `MemoryStreams`, `StandardIOStream`,
  `FileHandle`, `MathematicsLibrary`).
- **No `ExecutionContext`** (one context here): `ValueTaskEx`.
- **No processor-time counter per process**: `SystemOsEnvironment` answers
  `os.clock` from `Stopwatch` since the program started.
- **C# 14 first-class spans**: `Dump.cs` passes an explicit `.AsSpan()`, where
  upstream (C# 13) relied on the array overload.

Nothing else is changed; the sources are otherwise as published and diff
cleanly against the snapshot.

## Updates

- **a97aac8 → 0fb05ff** (129 commits, 2026-10-25 → 2026-11-12): upstream's
  diff of `src/Lua` and `src/Lua.Annotations` applied as a patch over the copy
  here; the hunks touching marked edits merged by hand (`Dump.cs`,
  `StandardIOStream.cs`, `FileHandle.cs`). Mostly Lua 5.2 compatibility:
  stdlib argument checks and error texts, `invalid key to 'next'`,
  `string.format` and patterns, dates, I/O and UTF-8 reads, bytecode
  validation (`BytecodeVerifier.cs`), call frames of 32 bytes, an opt-in
  `LuaPlatform.NumberFormat` (Lua's `%.14g`; the default stays .NET's).
  Two cuts are gone with it:
  - `StringHelper.ToRegex` — upstream dropped it (and its `Regex` use).
  - `FileSystem`'s temporary files — `os.tmpname` and `io.tmpfile` raised
    an error here. std now has `Path.GetTempPath`, `Path.GetRandomFileName`
    and (app tier) `Path.GetTempFileName`, ported from dotnet/runtime; they
    work wherever `TMPDIR` or `/tmp` exists (the image has no `/tmp` of its
    own: `mkdir /tmp` first).
