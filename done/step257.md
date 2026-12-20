# step 257 — раскладка full-образа, CoreClrSession, отказ `.DLL` в трубе

## Почему

Первый пункт release.md §11: образ `-NoTests` вёз NormalHello и Bench, `tpa.txt`
перечислял StarlingProbe, даже когда его не было на ESP; в `CoreClrProbe` лежал
мёртвый `RunAssembliesInSequence`, а сам класс давно не проба, а сеанс CoreCLR
в ядре. Попутно — пункт «`.DLL` с `>` или `|` не стартует».

## Раскладка (`run_build.ps1`)

- NormalHello собирается и кладётся только в сборке с тестами — это census,
  который ядро запускает при загрузке (`Probes.HostedRunAtBoot`), а без тестов
  ядро ничего не запускает.
- Bench — тоже только с тестами.
- `tpa.txt` строится из `$tpaApps` — тех hosted-сборок, что реально легли на
  ESP (NormalHello, PowerShellBootstrap, Bench, StarlingProbe), плюс пробы
  HostedFault. Раньше NormalHello, PowerShellBootstrap, Bench и StarlingProbe
  дописывались безусловно.
- После записи `tpa.txt` с ESP удаляются NormalHello/Bench/StarlingProbe/
  HostedFault-сборки, которых нет в списке: `-NoTests` после сборки с тестами
  иначе оставлял их от прошлого раза.

## CoreClrSession

`OS/src/Kernel/Diagnostics/CoreClrProbe.cs` → `OS/src/Kernel/Exec/CoreClrSession.cs`,
пространство имён `OS.Kernel.Exec` (рядом с `CoreClrHost`). Удалены
`RunAssembliesInSequence`, `RunOne`, `RunHelloWorld`, массивы `s_hello*`,
неиспользуемый extern `coreclr_create_delegate` и переключатель
`Probes.SequentialAssemblyProbe`. Заголовок класса переписан: что он делает
сейчас, а не что делал на Phase 6.1.a. Упоминания в комментариях ядра, docs и
скриптах переименованы.

В файле не было прагмы CS0162, и ветки `Probes.HostedRunAtBoot` /
`Probes.Diagnostics` давали предупреждения в сборке ядра (и до шага:
`r256.log`). Прагма — как в `BootSequence.cs`. Предупреждения компоновщика
(дубли под `/FORCE:MULTIPLE`, LNK4099 у объектов CRT) были и раньше, но нигде не
описаны — внесены в `docs/build-warnings.md`.

## `.DLL` в трубе

Hosted-рантайм пишет стандартный вывод прямо на терминал
(`ConsoleWin32` → `HostedOut`/`HostedErr`), мимо труб процесса, а `Process.Start`
с `.dll` возвращал `DeviceError`: `sh: cannot start …: the start failed`. Теперь
`RunPipeline` отказывает до старта чего-либо, как `RunProgram` уже отказывал
аргументам: `sh: a managed program takes no pipes or redirects yet, refusing to
run …`, код 2. Настоящая труба для hosted — в donext (что для неё нужно, там же).

## Проверка

worktree, WHPX, батарея `apps_native/Shell/autorun.sh` + XMLTEST + две строки:

```
if /sharpos/NormalHello.dll > /x257.txt; then …; else echo "dllredir=$?"; fi   → dllredir=2
if /sharpos/NormalHello.dll | PIPECNT; then …; else echo "dllpipe=$?"; fi      → dllpipe=2
```

- `[sh] done ran=33 failed=0`; AOTTESTS 369/369 ×3 (+ 246/246 `--dynamic`),
  PROCTEST 85/0 и 80/0, DATATEST 367 / 364, JSONTEST 72, PIPEPERF 20, GVMTEST
  10, KQLTEST 7 + 9, XMLTEST 23/23 ×2; census OK=157 DEG=2 FAIL=18 (как в
  step256), `=== CoreClrSession ===`, NormalHello exitCode=42.
- `tpa.txt` с тестами: CoreLib, NormalHello, PowerShellBootstrap, Bench,
  HostedFailFast/Throw/Exit (StarlingProbe нет — нет `payloads/starling`).
- `-NoTests -NoRun` тем же worktree: в `tpa.txt` CoreLib и PowerShellBootstrap,
  на ESP в `\sharpos` только они — NormalHello, Bench и пробы HostedFault
  удалены.

Ловушка по дороге: правка `Executor.cs` пришлась на время полной сборки,
robocopy сохраняет время изменения, и `Shell.dll` из той сборки оказался новее
исходника — MSBuild счёл его актуальным, и первый прогон шёл со старой
оболочкой. Проверка — строка UTF-16 в бинарнике при контрольной строке рядом.

## Файлы

- `run_build.ps1` — `$tpaApps`, условная раскладка, уборка ESP.
- `OS/src/Kernel/Exec/CoreClrSession.cs` (был `Diagnostics/CoreClrProbe.cs`).
- `OS/src/Kernel/Diagnostics/Probes.cs` — без `SequentialAssemblyProbe`.
- `OS/src/Boot/BootSequence.cs` — вызовы `OS.Kernel.Exec.CoreClrSession`.
- комментарии: `UefiBootInfoBuilder`, `Font8x8`, `Ps2Keyboard`, `X64Asm`,
  `CoreClrHost`, `CoreClrTeb`, `TebFacade`, `ChkstkStub`, `Diagnostics`,
  `SehDispatch`, `StackBounds`, `OS.csproj`, `BenchHost.csproj`,
  `tools/verify_kernel_externals.ps1`, `docs/boot-order.md`,
  `docs/threading-architecture.md`.
- `apps_native/Shell/Executor.cs` — отказ `.dll` в `RunPipeline`.
- `docs/build-warnings.md` — компоновщик ядра с CoreCLR.
- `docs/coreclr-hosted-limits.md` — «Запуск из оболочки».
- `release.md` §11, `donext.md` — труба для hosted.

## Дальше

release.md §11: файловые операции pwsh (PAL), даты 1601, Ctrl+C в pwsh,
`BreakHandler` после выхода.
