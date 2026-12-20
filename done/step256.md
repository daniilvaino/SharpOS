# step 256 — апстримы: сервисные исправления dotnet в портах, ILC 8.0.34, TurboXml 2.2.0; SharpLibm internal

## Почему

Перед релизом 0.1 каждый компонент из `sbom.cdx.json` сверен с апстримом (gh
API, NuGet, GitHub Advisory DB). Порты dotnet в std отставали: на 10.0.8 (STJ,
Xml, Regex, …) и 8.0.27 (CoreLib, CBOR, Tar, Compression), с бюллетенями по
JSON, CBOR и ZIP. Компилятор приложений и ядра (ILCompiler 8.0.27) NuGet
помечал уязвимым, и сборка выдавала NU1903 на каждое приложение. Отдельно в
release.md стоял пункт про SharpLibm: после step252 std стала
`System.Private.CoreLib`, и `SharpLibm.Libm` торчал наружу всем приложениям.

## Как сверялось

Не по номерам версий, а по исходникам: `gh api compare` по **соседним** тегам
(v10.0.8…v10.0.16, v8.0.27…v8.0.34 — так список файлов не упирается в предел
GitHub в 300 файлов) с фильтром по каталогам наших портов, без тестов. Изменённые
файлы скачаны на обоих тегах, дифф апстрима наложен `patch` на наш порт
(`SharpOS cut:` сдвигают строки, но не мешают). Скрипты — в черновиках сессии,
в репозиторий не входят.

## Что взято

| Где | Исправление | Откуда |
|---|---|---|
| CBOR (`Formats/Cbor`, порт 8.0) | предел вложенности 64 (`EnsureMaxDepthNotExceeded`, данные AppContext `System.Formats.Cbor.CborReader.MaxDepth`); ключи карты хешируются Marvin | 8.0.32, 8.0.34 |
| `DateTimeParse` (порт форка 10.0.8) | буфер чисел (`stackalloc int[3]`) ограничен при разборе еврейских чисел — раньше запись за его конец | 10.0.16 |
| `ConcurrentQueueSegment` | хвост сдвигается до флага заморозки, флаг читается с acquire — гонка с `TryDequeue` | 10.0.13, в 8.0 не бэкпортирован |
| STJ `PropertyRef.Equals` | имя короче 8 байт совпадало по ключу с длинным | 10.0.13 — единственная правка исходников STJ до 10.0.16 |
| Xml (`XmlTextReaderImpl`, `…Helpers`) | инвалидация буфера атрибутов не повторяется квадратично; проверка дублей атрибутов — HashSet вместо сортировки, порог обхода 250 → 64 | 10.0.12, 10.0.16 |
| ILCompiler | 8.0.27 → 8.0.34: JIT — клонирование цикла с убывающим счётчиком выбирало не ту проверку границы (8.0.28), зависимость памяти во вложенных циклах (8.0.29); Brotli в пакете (8.0.33) | `toolchain.json` |
| TurboXml | 2.1.0 → 2.2.0: ссылки на символы вне `Char` отвергаются, нормализация концов строк и пробелов в атрибутах, `RejectFragments`, `TryReadNext(ref)` | дифф 2.1.0→2.2.0, 46 из 47 ханок сами |

Для этого std получил: `AppContext.TryGetSwitch`/`GetData` в ядре (двойник
приложений, всегда «не задано»); `MemoryExtensions.ContainsAnyExcept` с двумя,
тремя значениями и спаном значений; Xml — `LocalAppContextSwitches` с одним
переключателем и общий `System.LocalAppContextSwitches` (как есть из 10.0.16);
строки SR (`Cbor_Reader_MaximumDepthExceeded`,
`InvalidOperation_DateTimeParsing`).

TurboXml: ханка со ссылкой на символ пришлась на наш вырез `Rune`; проверка
`[WFC: Legal Character]` перенесена руками. `Rune` в std с тех пор появился, но
вырез оставлен: шаг не про него.

## Что не взято — и почему

- **Tar, исправления symlink-резолвера 8.0.28–8.0.32.** Они закрывают побег из
  каталога распаковки через символические ссылки, созданные предыдущими
  записями того же архива. На FAT ссылку не создать (`CreateAsSymbolicLink`
  бросает), жёсткая ссылка у нас — копия цели, и цели обеих уже в 8.0.27
  лексически ограничены каталогом. Перенос потребовал бы `FileId`, которого у
  FAT нет, ради цепочки, которая не собирается. Записано в шапке `TarEntry.cs`.
- **Dragon4 (10.0.15).** Правка в обобщённом коде 10.0; наш 8.0-код не
  обобщённый, для double там уже `1UL`.
- **ZIP, CVE-2026-133285.** Исправления в публичных тегах dotnet/runtime нет:
  исходники `System.IO.Compression` в 10.0.8 и 10.0.16 совпадают, наш порт 8.0.27
  совпадает с 8.0.34. Где правка — не найдено (donext).
- **Hosted-ярус** (форк на 10.0.8, PowerShell 7.6.5) — ребейз на 10.0.16 и
  PowerShell 7.6.11 — отдельный пункт release.md §11.

Encodings.Web, Pipelines, Regex, Immutable: исходники 10.0.8 и 10.0.16
совпадают — в SBOM версия 10.0.16 с этой пометкой.

## SharpLibm internal

В SharpLibm — свойство `SharpLibmInternal=true` → `SHARPLIBM_INTERNAL`:
модификатор доступа только у части `Libm.cs` (`internal` или `public`), у
остальных десяти частей `partial` он снят. std ставит свойство в `Std.props`
перед импортом. В самом SharpLibm и его NuGet-пакете класс остаётся `public`.
Правка — в подмодуле, нужен коммит в его репозитории.

## SBOM и происхождение

- Новые компоненты: `System.Formats.Cbor` (8.0.34), `System.Formats.Tar`
  (8.0.27, с причиной невзятых исправлений), `System.IO.Compression` (8.0.27 =
  8.0.34). Раньше они были видны только внутри «CoreLib ports», и сканер не
  связал бы их с бюллетенями по имени пакета.
- STJ, Encodings.Web, Pipelines, Regex, Xml, Immutable — 10.0.16; ILCompiler и
  TurboXml — новые версии.
- `std-no-runtime/IO/Compression/PROVENANCE.md` — у файлов порта была только
  шапка апстрима.

## Проверка

Рабочая копия, WHPX, полная сборка (с CoreCLR), батарея + XMLTEST:
`[sh] done ran=30 failed=0`, AOTTESTS 369/369 ×3, JSONTEST 72, DATATEST 367 (и
364 под `--gc-stress`), PROCTEST 85 и 80, XMLTEST 23/23, KQLTEST, GVMTEST,
PIPEPERF — без провалов, halt нет; перепись hosted OK=157 DEG=2 FAIL=18, как
до шага. Предыдущий прогон того же шага без TurboXml 2.2.0 дал провал PROCTEST
№15 (24,0 % — SYM-008, порог на разбросе WHPX); в последнем доля 26,5 %.

Новые проверки: DATATEST 17 — вложенность 69 массивов отвергается на 65-м
уровне (`reached 64`); XMLTEST — 100 атрибутов, дубль среди 101 (путь через
HashSet), два значения по 9000 символов через перезагрузку буфера.

## Файлы

std: `Formats/Cbor/{CborConformanceLevel,CborReader,CborReader.Array,
CborReader.Map,CborReader.String,SR}.cs`, `Globalization/{DateTimeParse,
SR.DateTime}.cs`, `Collections/Concurrent/ConcurrentQueueSegment.cs`,
`Text/Json/.../PropertyRef.cs`, `Xml/System/Xml/Core/{XmlTextReaderImpl,
XmlTextReaderImplHelpers,LocalAppContextSwitches}.cs`,
`Xml/System/LocalAppContextSwitches.Common.cs`, `Xml/README.md`,
`Formats/Tar/TarEntry.cs` (шапка), `IO/Compression/PROVENANCE.md`,
`Runtime/MemoryExtensions.Search.cs`, `Runtime/MinimalRuntime.Kernel.cs`,
`Std.props`. vendor: `TurboXml/TurboXml/*.cs` (+`SpanRange.cs`),
`TurboXml/PROVENANCE.md`. Подмодуль SharpLibm: `SharpLibm.props`, `README.md`,
`src/SharpLibm/*.cs`. Тесты: `apps_native/DataTest/ExternalFiles.cs`,
`apps_native/XmlTest/Program.cs`. Прочее: `toolchain.json`, `sbom.cdx.json`,
`docs/nativeaot-nostd-kernel-limits.md`, `docs/open-symptoms.md`, `release.md`,
`donext.md`.

## Дальше

release.md §11 — ребейз форка на v10.0.16 и PowerShell 7.6.11 (или строка в
limits); остальные пункты CoreCLR. Повторять сверку апстримов перед каждым
выпуском (donext).
