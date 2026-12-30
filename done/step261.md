# step 261 — Okojo `f417329`, Lua-CSharp `0fb05ff`; Int128 в std, `Span.CopyTo` при перекрытии

## Почему

Последние два отстающих апстрима после step259: Okojo (+33 коммита) и
Lua-CSharp (+129). Делались параллельно двумя агентами, каждый в своей рабочей
копии и со своим QEMU, потом сведены и прогнаны вместе.

## Okojo `478ec2d` → `f417329` (2026-11-19)

Патч по шести проектам (`vendor/Okojo/src/*`): 82 файла, новый
`Bytecode/JsArrayLiteral.cs`. Один конфликт — `Objects/JsObject.cs`: вырез
`no static interface members` сохранён, новая логика (`SlotRef`, перепроверка
`NamedPropertyLayout`) встроена. Апстрим — в основном скорость VM: слоты
объектов, плотные массивы, вызовы, регулярные выражения, форматирование чисел;
исправления `-0` при умножении, `slice`, итераторов, `super`.

Новый Okojo потребовал от std:

- `Int128`/`UInt128` (`std-no-runtime/Int128.cs`, `UInt128.cs`, из .NET 10):
  без интерфейсов generic math, `Create*`/`TryConvert*` и разбора из UTF-8 —
  `SharpOS cut:`; деление через `X86Base.X64.DivRem`. Форматирование
  (`Number.Formatting.cs`, `CountDigits`), разбор (`Number.Parsing.Integer.cs`),
  `Math.BigMul(ulong, ulong)`/`(long, long)`, `ulong.Log2`, строки SR и
  ThrowHelper.
- Сняты прежние вырезы: члены `XxHash128` с `UInt128`, преобразования `Half`.
  Конвертеры Int128 в STJ по-прежнему вырезаны (нет разбора из UTF-8).

**Ошибка в std:** `Span<T>.CopyTo`/`TryCopyTo` (и `ReadOnlySpan`) копировали
вперёд и при перекрытии, когда приёмник правее источника, — данные размазывались.
Новое форматирование чисел Okojo сдвигает буфер внутри себя: `toFixed` давал
`"123.44"`. Теперь — `SpanHelpers.CopyElements`, который при перекрытии копирует
назад, как BCL. AOTTESTS: `CheckInt128` — 14 проверок Int128/UInt128 и
перекрытия.

`JS --gc-stress N` — как у AOTTESTS. Проверки агента — `apps_native/JsApp/esp/
okojo-check/` (`core`, `lang`, `stress`, `bench`, `probe`), в образе
`/bin/okojo-check/`.

## Lua-CSharp `a97aac8` → `0fb05ff` (2026-11-12)

Патч по `src/Lua` и `src/Lua.Annotations`: 64 файла, шесть новых (подхватываются
глобом). Пять конфликтов — все с нашими вырезами: `Dump.cs` (`.AsSpan()`
поставлен заново), `StandardIOStream.cs`, `FileHandle.cs` (метатаблица на каждый
дескриптор, без статического cctor), `StringHelper.cs` и `FileSystem.cs` — взяты
целиком. Апстрим сам убрал `Regex` из `StringHelper`, а временные файлы теперь
есть в std, поэтому эти два выреза сняты. От апстрима отличаются 13 файлов,
все с `SharpOS cut:`.

Отладчик и DAP апстрима — отдельные проекты (`src/Lua.Debugger*`: сокеты,
JSON), не взяты. В `src/Lua` от них — точка подключения (`ILuaDebugSession`,
поле `LuaGlobalState.Debugger`, у нас всегда null).

В std: `Path.GetRandomFileName` (`Bcl/Path.cs`, из .NET 10; байты —
`RandomNumberGenerator.Fill`), `Path.GetTempFileName` (`apps_native/sdk/
Path.AppHost.cs`, как `Path.Unix.cs`; `FileMode.CreateNew` вместо `mkstemps`).
`LUA --gc-stress N`.

Исправлено апстримом и видно у нас: `next` с чужим ключом (было `true nil`,
стало `invalid key to 'next'`), `string.format` (`%#.3g`, `%.0g`, `%u`,
`%d` от −2⁶³), тексты ошибок паттернов и сравнения.

## Проверка

Каждый агент — свои прогоны (QEMU, WHPX); затем общий прогон обоих обновлений:
`build.ps1` — 38 приложений, 0 ошибок, 0 предупреждений; штатная батарея
`ran=27 failed=1` — PROCTEST № 15 (доля счётчика рядом со сборщиком, тест на
время, плавает от нагрузки хоста); census OK=172 DEG=2 FAIL=16; halt и PANIC
нет. Сценарий JS+Lua: `ran=29 failed=2` — оба `object-super` (см. ниже); core
53/53 и под `--gc-stress 64`, lang 62/63, stress 15/15 под `--gc-stress 16`;
все проверки Lua, `LUA --gc-stress 16 --smoke`, стадия `SAMPLE_PIPEGEN | LUA |
KQL`.

До обновления те же JS-проверки: 13 провалов (core 5, lang 5, stress 3);
Lua-сценарий: 5 провалов — ровно то, что исправил апстрим.

Скорость, лучшее из прогонов, мс (JS) и с (Lua):

| | до | после |
|---|---|---|
| JS bench.js, всего | 1711 | 1174 |
| JS массивы push/pop | 178 | 82 |
| JS итераторы | 152 | 68 |
| Lua строки (format, gmatch, gsub) | 3,39 | 0,23 |
| Lua цикл | 0,20 | 0,06 |
| Lua методы через метатаблицы | 0,23 | 0,26 (шум WHPX?) |

Сборка шла в скрытой консоли (`Start-Process -WindowStyle Hidden`): иначе
каждая консольная программа сборки открывала окно и сворачивала полноэкранное
приложение пользователя.

## Открыто

- `object-super`: `{ __proto__: p, m() { return super.h() } }` —
  «super.h is not a function»; есть и в апстриме.
- `/tmp` в образе нет: `os.tmpname`/`io.tmpfile` работают после `mkdir /tmp`.
- `LuaPlatform.NumberFormat = LuaNumberFormat.Lua` (`%.14g`, как в C) не
  включён — LUA печатает числа форматом .NET.
- Проверки Lua в штатной `autorun.sh` нет; JS-проверки лежат в `/bin`, а не в
  `/tests`.
- `Span.CopyTo` в короткий приёмник бросает `IndexOutOfRangeException`, BCL —
  `ArgumentException`.

## Файлы

`vendor/Okojo/**` (+ PROVENANCE), `vendor/LuaCSharp/**` (+ PROVENANCE),
`std-no-runtime/{Int128,UInt128}.cs`, `std-no-runtime/Std.props`,
`std-no-runtime/Number/{Number.Formatting,Number.Parsing.Integer,
FormattingHelpers.CountDigits,Primitives.BitOperations,SR}.cs`,
`std-no-runtime/Runtime/{Math,Math.Decimal,Span,ReadOnlySpan}.cs`,
`std-no-runtime/Bcl/{ThrowHelper.CoreLib,Path}.cs`, `std-no-runtime/Half.cs`,
`std-no-runtime/IO/Hashing/XxHash128.cs`, `std-no-runtime/Text/Json/README.md`,
`apps_native/sdk/Path.AppHost.cs`, `apps_native/{JsApp,LuaApp,AotTests}/Program.cs`,
`apps_native/JsApp/esp/okojo-check/*.js`, `README.md`,
`docs/nativeaot-nostd-kernel-limits.md`, `sbom.cdx.json`, `donext.md`.
