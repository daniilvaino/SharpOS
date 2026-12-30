# step 259 — стадии труб в `/bin` (SAMPLE_*); апстримы; встроенные оболочки — объектами; три демо в `/games`

## Почему

На стенде с образом без тестов `PIPESPY` не нашёлся: PIPEFILT, PIPECNT,
PIPESPY и VIEWFILT были тестовыми стадиями (`/tests`, только в сборке с
тестами), а README показывал их в примерах «В оболочке» как всегда доступные —
половина примеров на образе без тестов не запускалась. Эти четыре программы
показывают главное в системе — объекты в трубах, — поэтому они стали примерами,
как `SAMPLE_PIPEGEN` и `SAMPLE_PIPESYNTH` (step220).

## Что сделано

- `.csproj` четырёх стадий: `<SharpOsCategory>tests</SharpOsCategory>` →
  `<SharpOsName>sample_…</SharpOsName>` (`tools/Apps.ps1`): `/bin`, все сборки.
  Цели сборки прежние (`PipeFilt`, `PipeCnt`, `PipeSpy`, `ViewFilt`).
- Вызовы по имени: PROCTEST, DATATEST (`Program.cs`, `ShellCommands.cs`),
  батарея `autorun.sh`, справка стадий (`NumberArg`), комментарии.
- PROCTEST передавал `--gc-stress` детям только с именем на `PIPE`: после
  step220 `SAMPLE_PIPEGEN.EXE` под стрессом шёл без него. Условие —
  `SAMPLE_PIPE`, генератор снова под стрессом вместе со стадиями.
- README: примеры, раскладка образа (`/bin` — шесть примеров труб, `/tests` —
  батарея и данные); donext — имена.

## Стенд (вне репозитория)

Стенд снова в строю: телефон на `192.168.1.208` (DHCP), ключ adb подтверждён
заново. Образ стенда пересоздан с нуля (MBR прежнего, свежий FAT32, ESP сборки
без тестов): на старом лежали тестовые программы, сценарий батареи и остатки
старого pwsh, а при чистке `vfat` телефона нашёл порчу FAT — SYM-010 в
`docs/open-symptoms.md`. Заливка по USB (adb, 115 МБ/с) вместо Wi-Fi (1,6 МБ/с).
На железе: лаунчер, TriCNES, AccuracyCoin 145/147 (два теста OAM2 на странице
22, «Advanced Sprite Evaluation»).

Урок: `run_build.ps1` собирает ядро и раскладывает **готовые** приложения;
приложения пересобирает `build.ps1`. Образ стенда 2026-12-29 ушёл с ядром
HEAD и приложениями от 2026-11-04 — нужна перезаливка после `build.ps1`.

## TriCNES: `3681e1b` → `d478528`

Апстрим с `d478528` (2026-12-24) — «MIT + NO CLAUDE License (MITNC-1.0)»:
Anthropic и её продукты исключены из лицензии; независимым лицензиатам
пользоваться своими инструментами для своих целей разрешено (п. 2(c)).
`d478528` меняет только `LICENSE`, код — `dbe2f7a` (2026-12-21). Флоу-даун
п. 1 выполняется сам: `run_build.ps1` кладёт `LICENSE` подмодуля в образ как
`TriCNES.txt`; SBOM — `LicenseRef-MITNC-1.0`. 21 коммит: перестройка PPU и шины ввода-вывода,
OAM2 и выборка спрайтов, DMC на LFSR, маппер 66 (GxROM, подхватывается глобом
`mappers\*.cs`), MMC3 и A12. Обёртка не менялась.

Новые предупреждения апстрима — CS0219 (отладочные `DeepLog_*`) и CS0649
(неиспользуемые биты регистров) — в `apps_native/TriCNES/.editorconfig` к
прежним; `docs/build-warnings.md` — строка TriCNES отдельно от Fami.

AccuracyCoin (QEMU, WHPX, «Start» по QMP, снимки экрана): со старым ROM
**146/147** — оба теста OAM2 проходят, упал «Stale Sprite Shift Regs» (FAIL 2,
стр. 22). Ошибка была в самом тесте: AccuracyCoin `725a87f` (2026-12-24, «Fixed
an issue with "Stale Sprite Shift Registers"») — **147/147**. Выход по Esc —
код 42.

## Остальные апстримы

Все компоненты SBOM сверены с апстримом. Подняты:

- **SharpCompress** 0.50.7 → 0.50.12: патч по `src/` лёг без конфликтов
  (27 файлов + `Common/DictionarySizeLimits.cs`) — ограничения словаря,
  проверки TAR/7z/Zip64, BZip2, обратные ссылки Deflate; solid-7z с Deflate.
- **Iced** 1.22.0: три строки в `FormatterOptions.cs`.
- **PeNet** 6.1.3: исходники те же, отличие только в csproj — правится PROVENANCE.
- **Meziantou.Framework.Language.Shell** `aebd59e` → `b16f359` (3.0.15):
  61 файл изменён, 22 новых. Новый вырез: `AlternateLookup<ReadOnlySpan<char>>`
  (API .NET 9) в `SyntaxFactory.GetCommonTrivia` — семь ключей сравниваются
  со спаном напрямую, тоже без выделений.
- **AccuracyCoin** `725a87f` (ROM 40976 байт, sha256 в PROVENANCE и SBOM);
  лицензия апстрима — та же MITNC-1.0, `LICENSE` заменён.
- **Fami** `18a7420` («Update to .NET 10»: csproj и окна настольной версии;
  ядро эмулятора, которое мы собираем, не менялось).

Не тронуты: Okojo (+33 коммита) и Lua-CSharp (+129) — отдельным шагом,
изменения большие; форк и PowerShell — по release.md §11. Остальное (MeltySynth,
ReadLine, BabyKusto, TurboXml, Kusto, Terminal.Gui v1, ManagedDoom, MOOS,
SharpLibm, t-digest) — без новых версий или без относящихся к нам правок.

### Что новому Meziantou понадобилось от std

Портированы из форка, как в BCL, с вырезами в заголовках:

- `System.Collections.Immutable`: `ImmutableArray<T>` с `Builder` и
  `Enumerator`, `IImmutableArray`, `IImmutableList`, `ImmutableCollectionsMarshal`,
  `ImmutableInterlocked` (без областей словаря и очереди). `SortedSet<int>` в
  `RemoveAll` — внутренним `SortedIndexSet` (список с вставкой двоичным поиском).
- `IStructuralEquatable`/`IStructuralComparable` и их реализация в `Array`
  (`Array.Structural.cs`); `Comparer<T>.Create`; `OverloadResolutionPriorityAttribute`.
- `Array.Length` — свойство над полем `_numComponents` (имя NativeAOT):
  компилятору оно нужно для шаблонов списков.
- `Array.TrueForAll`, `List<T>.FindIndex(int, …)`/`FindLastIndex(…)` с
  проверками BCL, `MemoryExtensions.LastIndexOfAny(v0, v1)`,
  `StartsWith(T)`/`EndsWith(T)`, `char.IsSeparator`,
  `string.Join(string, params ReadOnlySpan<string>)`.

## Встроенные команды оболочки — объектами (Gemini)

- `ls`, `dir`, `df`, `history`, `which`, `help`, `buildinfo`, `env` и `export`
  без аргументов отдают на выход типизированные сообщения (`DirEntry`,
  `VolumeInfo`, `EnvVar`, `HistoryEntry`, …; `Shell/BuiltinMessages.cs`) с
  `NotForTerminal`, а текст для экрана — в stdtext (FD 3) с `DescribesOutput`,
  как у `FETCH`. `echo`, `pwd`, `cat` остаются текстом ради сценариев.
  Концы обоих потоков создаются до запуска показа, чтобы экран читал их вместе
  (`Shell/ObjectBuiltins.cs`, `Executor.cs`, `Language.cs`).
- `ps` — так же: `ProcessRow` на выходе, таблица в stdtext.
- `PipeWriteEnd`: `IsScreen`, `Write<T>(PipeHints)`, `WriteTerminalText()`.
- Гонка владельца альтернативного экрана: `WriteString`/`WriteChar` в
  `AppServiceBuilder` выполняют запись и `NoteAlternateScreenOwner` без
  вытеснения — переключение между ними отдавало экран не тому процессу.

## Три демо в `/games`

`DONUT` (вращающийся тор по donut.c, `--frames N`, `--bench`), `LIFE` (игра
«Жизнь»), `FLUID` (SPH-жидкость по endoh1.c, IOCCC 2012) — `SharpOsCategory
games`, плитки в лаунчере (`Tiles.cs`).

## Время файлов в образе

`tools/New-EspImage.ps1`: mcopy ставил метки FAT в поясе машины сборки, а в
образе местное время — UTC (`TZ=+00:00`): файлы были «из будущего» на сдвиг
пояса. mcopy теперь под `TZ=UTC0`.

## Проверка

Рабочая копия, WHPX, `build.ps1` + батарея (`autorun.sh` + примеры README):
`[sh] done ran=38 failed=0`; AOTTESTS 369/369 ×3, 246/246 ×4, PROCTEST и
PROCTEST `--gc-stress 16`, DATATEST и `--gc-stress 16 --quick`, JSONTEST 72,
KQLTEST 7 + 9, GVMTEST, PIPEPERF, XMLTEST 23/23 ×2; census OK=172 DEG=2
FAIL=16; halt нет; fsck чистый.
`SAMPLE_PIPEGEN 1000 | SAMPLE_PIPESPY a | SAMPLE_PIPESPY b | SAMPLE_PIPECNT` —
обе стадии видят каждое сообщение по одному адресу, 0 выделений, 1000;
`SAMPLE_PIPESYNTH 20 | SAMPLE_VIEWFILT 3`; `which sample_pipespy` →
`/bin/SAMPLE_PIPESPY.EXE`; старое `PIPECNT` → 127.

После апстримов, порта std, демо и правки TZ — полная пересборка (`build.ps1`,
38 приложений, без предупреждений; CoreLib.App/Kernel — 0/0) и батарея с
примерами: `[sh] done ran=44 failed=0`; AOTTESTS 369/369 ×3, 246/246 ×4,
`--concurrent` ok; XMLTEST 23/23; census OK=172 DEG=2 FAIL=16; halt и PANIC
нет. `which donut/life/fluid` → `/games/…`; `donut --frames 20` — код 0;
`date` 01:25 UTC, а `ls -l` у файлов образа — 01:22: метки больше не в
будущем.

Первый прогон того же шага дал `failed=4`: без `build.ps1` в образ легли
старые PROCTEST/DATATEST, звавшие стадии по старым именам.

## Файлы

`apps_native/{PipeFilt,PipeCnt,PipeSpy,ViewFiltApp}/*.csproj` и `Program.cs`,
`apps_native/ProcTest/Program.cs`, `apps_native/DataTest/{Program,
ShellCommands}.cs`, `apps_native/Synth/Program.cs`,
`apps_native/PipeGen/LogEntry.cs`, `apps_native/Shell/{autorun.sh,Executor.cs,
Program.cs}`, `README.md`, `donext.md`, `docs/open-symptoms.md` (SYM-010).
TriCNES: подмодуль `apps_native/TriCNES/TriCNES`,
`apps_native/TriCNES/.editorconfig`, `docs/build-warnings.md`,
`sbom.cdx.json`, `README.md` («Чужой код в образе»).
Апстримы: `vendor/{SharpCompress,Iced,PeNet,Meziantou.Shell,AccuracyCoin}`
(с PROVENANCE), подмодуль `apps_native/Fami/Fami`.
std: `Collections/Immutable/*`, `Bcl/{Interfaces,Comparer,List}.cs`,
`Runtime/{Array,Array.Structural,MemoryExtensions.Search,MinimalRuntime.App,
MinimalRuntime.Kernel}.cs`, `Runtime/CompilerServices/OverloadResolutionPriorityAttribute.cs`,
`Char.Statics.cs`, `StringManipulation.cs`, `Std.props`,
`Pipes/{PipeEnds,PipeScreen}.cs`.
Оболочка и `ps`: `apps_native/Shell/{BuiltinMessages,ObjectBuiltins,Executor,
Language}.cs`, `Shell.csproj`, `apps_native/UtilsApp/SystemCommands.cs`,
`apps_native/DataTest/{FileApi,Names,UtilsTest}.cs`,
`OS/src/Kernel/Process/AppServiceBuilder.cs`.
Демо: `apps_native/{DonutApp,FluidApp,LifeApp}/`, `apps_native/Launcher/Tiles.cs`.
`tools/New-EspImage.ps1`, `docs/nativeaot-nostd-kernel-limits.md`.

## Дальше

Перезалить стенд после `build.ps1` в основном дереве; Okojo и Lua-CSharp —
отдельным шагом; release.md §11.
