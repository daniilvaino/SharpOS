# CoreCLR-hosted (stock .NET on bare metal): карта ограничений

Живой документ. Перечень того, что **работает / не работает** когда
стоковый `dotnet build` DLL исполняется **байт-в-байт** на форк-CoreCLR
(`dotnet-runtime-sharpos`, статически слинкован в kernel-образ;
steps 68–73, 98, 99). Это **третий tier** SharpOS:

- ядро (`OS/`) — kernel NativeAOT+NoStdLib → [`nativeaot-nostd-kernel-limits.md`](nativeaot-nostd-kernel-limits.md);
- PE-приложения (`apps_native/`) — NativeAOT через AppSDK, тот же std что у ядра → [`nativeaot-nostd-kernel-limits.md`](nativeaot-nostd-kernel-limits.md);
- **этот файл** — гостевой стоковый .NET поверх нашего PAL.

Общая компаративная таблица — в [`README.md`](../README.md).

Все пункты проверены практикой через scaffold `work/normal-hello/`
(gitignored) — там живут repro-пробы (coverage-батарея step-72 +
PAL/OS census step-73). Хелпер `Probe(name, body)` печатает имя ДО тела
(некатчабл trap/hang → висячая строка = виновник), затем
классифицированный вердикт.

**Конвенция:**
- ✅ **Работает** — доказано прогоном.
- 🟡 **Деградирует** — не кидает, но значение неверное/частичное (ловимо).
- ❌ **PAL-STUB** — ловимый `SEHException` («External component has thrown an exception»): trap-stub в PAL поднял native SEH, он дошёл до managed как generic-исключение.
- ❌ **MANAGED-EXC** — чистое BCL-исключение (`FileNotFound`/`CultureNotFound`/`ZLibException`): managed-слой **сбриджен**, отсутствует только нативный backend.
- ❌ **OOM** — `OutOfMemoryException`.
- ⏭️ **SKIPPED** — в пробах отключено (доказанный hard-panic-класс).
- 💥 **HARD-PANIC** — **некатчабл**: нативный C-SEH (`__C_specific_handler`) → размотчик `SehUnwind` не находит handler (`invalid Rip` в стеке) → `[SehDispatch] no handler matched → HALT`. Это **единый отложенный фронтир** (см. §11).

**Терминология.** «PAL-STUB» ловится (`try/catch` приложения работает —
заслуга managed-EH-фиксов step-69…72). «HARD-PANIC» **не** ловится:
размотчик ломается раньше, чем дойдёт до CLR-кадра, который превратил
бы SEH в managed-исключение. Корень HARD-PANIC — upstream-дефект
`SehUnwind`/frame-chain, который step-71/72 чинили **локально для своих
консьюмеров** (`CallCatchFunclet`, `GetStackSlot`), а сам размотчик
отложили. Подробности — `done/step071.md`, `done/step072.md`,
agent-memory `project_string_as_methodtable_shared_root`,
`project_reflection_json_baremetal_step72`.

---

## 0. Что РАБОТАЕТ (фундамент — steps 68–73)

Доказано coverage-батареей 21/21 + census'ом:

- **Исполнение**: RyuJIT (JIT-on-first-call), R2R, type loader, generics
  + shared-generics, cctor (`DoRunClassInit`), interface/virtual dispatch.
- **GC/память**: CoreCLR mark-sweep, `new`/массивы/строки, `GC.Collect`,
  precise+conservative stack-root scan, 16 MiB BigStack, `GetTotalMemory`.
- **Язык/BCL**: arith+`Math`-интринсики, `string`/`StringBuilder`,
  `Span`/`stackalloc`, `List`/LINQ, `Dictionary`, generics/tuple/pattern,
  nullable, `DateTime`/`TimeSpan` арифметика, `Guid`, `record`/`with`,
  рекурсия, `checked`-overflow, **`yield`/итераторы** (state-machine
  codegen — не зависит от threading-PAL).
  > ✅ **Generic `as T` / `(T)x` с `where T : class` работает с step 103**
  > (`reference_msc_throw_becomes_sehexception` РЕШЕНО). Корень был не в
  > RhTypeCast, а в трансляции C++ msc throws (code 0xE06D7363) в
  > managed: на TARGET_UNIX/SHARPOS `PAL_TRY/PAL_CATCH` оборачивал C++
  > throw как `SEHException` без сохранения оригинального типа. Фикс
  > step 103: двойной deref `args[1]` в `clrex.cpp:619` +
  > `excep.cpp:5585` для извлечения `EEException*` — типизированные
  > catches (`InvalidCastException` и т.п.) теперь срабатывают как
  > положено. Verified пробой `constrained where T : class` в
  > `normal-hello` Sec 8.
  > **Историческое предупреждение** (актуально только pre-step-103,
  > сохранено как контекст для понимания корня позднее
  > `TerminateProcess(COR_E_EXECUTIONENGINE)` на Regex/Culture probes —
  > их корень был **тот же** msc-throw-trans path).
  > **Полный fix:** уже в `clrex.cpp:619`, см. step 103 done writeup —
  > case `0xE06D7363` парсит ThrowInfo и возвращает оригинальный
  > CLRException-derived throwable.
- **Exceptions**: `try/catch/finally/throw`, фильтры, rethrow,
  multi-frame, native-origin (`COMPlusThrow`), HW-fault→`catch`,
  `StackTrace` — сквозь JIT-кадры.
- **Reflection**: type/assembly metadata, `GetConstructors`/
  `GetParameters`, generic instantiation, `GetCustomAttributesData`,
  `NullabilityInfoContext`, `DynamicMethod`/LCG, **reflection-mode
  `System.Text.Json`** (Serialize/Deserialize/JsonDocument) + source-gen.
- **Текст/числа**: полный **UTF-8/Unicode** (кириллица+эмодзи),
  `String.Normalize`, `Regex`, `Convert.ToBase64String`,
  `Random.Shared` (managed PRNG), `Stopwatch`/`Environment.TickCount64`
  (монотонны, по HPET — step 168), `Path.GetFullPath`.
- **Время**: `DateTime.UtcNow` — реальное CMOS-время (step-73 мост; §1).
- **Self-ID**: `FrameworkDescription=.NET 10.0.7-dev`,
  `Environment.Version 10.0.7`, target `.NETCoreApp v10`, assembly
  identity, `ProcessPath`, `ProcessorCount`, `PID`, GC settings.

Веха: `done/step072.md` — байт-в-байт reflection-mode System.Text.Json.

---

## 1. Время / часы

- ✅ `DateTime.UtcNow` — **РАБОТАЕТ (step 73 quick-win)**. Реальное
  CMOS-время (проверено: `Year=2026`). Мост:
  `OS/src/PAL/SharpOSHost/Clock.cs` (`SharpOSHost_GetUtcFileTime` /
  `SharpOSHost_GetSystemTime` ← `Hal.Rtc`, days_from_civil → FILETIME с
  эпохи 1601) ← fork `GetSystemTimeAsFileTime`/`GetSystemTime`. CMOS
  трактуется как UTC (bare metal без tz DB). RTC-fail → 0 (старое 1601,
  без фолта).
- ❌ PAL-STUB `DateTime.Now` — local/timezone-конвертация (нет tz DB;
  отдельный фронт, не «быстрый»).
- ✅ `Stopwatch.GetTimestamp`, `Environment.TickCount64`, QPC — монотонны и
  точны (step 168). Все часы идут через `SharpOSHost_GetUtcFileTime`: якорь
  «секунды RTC + HPET» берётся один раз, дальше — HPET. Было: CMOS на каждый
  вызов (~10 мкс) плюс фаза HPET внутри секунды — откаты до секунды, бенч
  насчитывал −442 мс на 574. Стало: <1 мкс, откатов 0, `Stopwatch` = HPET
  ядра. Абсолютная ошибка — меньше секунды (зерно RTC). `GetSystemTime`
  (SYSTEMTIME) по-прежнему читает CMOS напрямую.

---

## 1b. Производительность (steps 168–169)

Числа и их история — [`docs/perf-progress.md`](perf-progress.md); эталон —
тот же `Bench.dll` на Debian в том же QEMU.

- ✅ Бюджет gen0 по размеру кешей: `GetLogicalProcessorInformation` отдаёт
  кеши из CPUID ядра (`SharpOSHost_GetCacheDescriptors`). Было: пусто, gen0 по
  умолчанию, 78 сборок на бенче выделений; стало 2, как у Linux.
- ✅ Быстрые аллокаторы (`JIT_NewS`, `FastAllocateString`) включены: символы
  `AllocFast.asm` переименованы под `TARGET_SHARPOS` (коллизия с ядерными
  `RhpNewFast`/`RhNewString`).
- ✅ Вывод: ~0.4 мс на строку под QEMU (экран, COM3, дисковый лог), перерисовки
  не чаще 60 раз в секунду. ×1.7 к Linux, у которого в эталоне нет фреймбуфера.
- 🟡 Исключения: ~59 мкс на бросок, ×1.5 к Linux в том же QEMU (step170; было
  120 мкс). Сняты: замеры ядра по HPET на пути размотки, побайтовые
  `memcpy`/`memset` (копии `CONTEXT` на каждом кадре), вычисление аргументов
  выключенной трассы EH в форке. Остаток — собственная работа CoreCLR
  (`StackFrameIterator`, GcInfo, размотка), без явных лишних трат.
- ✅ PowerShell интерактивно — как Debian в том же QEMU (step171): приглашение
  6.1–6.5 с (Debian 5.8), `ls` 0.95 с (0.76), автодополнение Tab 0.6 с (0.9).
  Замер — `run.<app>.first_input_ms` и `key.*` ядра, сверен с видео по кадрам;
  таблица в [`docs/perf-progress.md`](perf-progress.md).
- 🟡 На железе (step172–173, ноутбук против Windows на нём же, тёплое к
  тёплому, сессия без переписи — `Probes.HostedRunAtBoot = false`):
  выделение, сборка gen0 и полная, строки, коллекции, JIT — вровень или
  быстрее; исключения ×1.2–1.9; `tasks` ×2–6 (одно ядро); PowerShell
  упирается в чтение с флешки. После переписи куча 106 МиБ и 144 тыс.
  объектов в очереди финализации — каждая сборка gen0 стоит ~10 мс.
  Таблицы — `done/step172.md` §8–9, `done/step173.md`.
- ✅ Тик 1000 Гц (step173; был 100): задачи 15 → 3 мкс, эхо клавиш в
  PowerShell < 20 мс (было 20–46).
- ✅ Лимит кучи GC — половина usable-памяти, 64 МиБ…1 ГиБ (step172; был
  фиксированный 64 МиБ, JIT-стресс на VirtualBox упирался в OOM).

---

## 2. Файловая система (System.IO)

Managed-слой **сбриджен** (отдаёт чистые BCL-исключения, не trap).
После step-99 базовые stat-getters работают, write/enum-with-results
ждут писемой FS.

- ✅ `Path.GetFullPath` (чистый managed).
- ✅ `Directory.GetCurrentDirectory` → `\sharpos` (step 99: forwards
  to `SharpOSHost_GetSystemString(KindCurrentDir)`).
- ✅ `Path.GetTempPath` → `\sharpos\tmp\` (step 99: KindTempPath).
- ✅ `Directory.Exists("." | "\sharpos")` → `true`. Другие пути
  возвращают `false` без trap'а (step 99: `SharpOSHost_GetFileAttributes`).
- ✅ `Directory.EnumerateFiles(.)` → пустая итерация (step 99:
  `FindFirstFileW` stub возвращает `INVALID_HANDLE_VALUE` +
  `ERROR_FILE_NOT_FOUND`, BCL отдаёт `IEnumerable<>` без элементов).
- ❌ MANAGED-EXC `File.WriteAllText` → `UnauthorizedAccessException`
  (host-шим **read-only**, FAT writer не реализован).
- ❌ MANAGED-EXC `File.ReadAllText` → `FileNotFoundException`
  (плумбинг функционален; файла нет т.к. write denied).
- ❌ MANAGED-EXC `File.Delete` → `FileNotFoundException`
  (`DeleteFileW` отдаёт `ERROR_FILE_NOT_FOUND`).

Важно: host-шим **открывает существующие `\sharpos\*`** (доказано
загрузкой сборок: `[host] FileOpen "\sharpos\fx\*.dll" → ok`). Значит
`File.ReadAllText`/`FileStream` **реального `\sharpos\`-файла должны
работать** — IO-плумбинг функционален. Следующий тапль: read-only мост
`System.IO` → `SharpOSHost_FileOpen/Read/Size` + writable FAT для
полного rw-цикла.

---

## 3. OS-идентификация / machine / user

После step 99 — все ✅. Реализованы через
`SharpOSHost_GetSystemString(kind)` (`OS/src/PAL/SharpOSHost/SystemIdentity.cs`)
с kind-таблицей `MachineName`/`UserName`/`SystemDir`/`HostName`/`OsName`/
`TimeZoneName`. PAL — только zero-extension ASCII → UTF-16 + Win32
length-protocol. Версия → `SharpOSHost_GetOSVersion`.

- ✅ `RuntimeInformation.OSDescription` (через `RtlGetVersion`).
- ✅ `RuntimeInformation.RuntimeIdentifier` → `unknown` (managed).
- ✅ `Environment.OSVersion` → 10.0.26100.
- ✅ `Environment.MachineName` → `SHARPOS` (`GetComputerNameW`/`Ex`).
- ✅ `Environment.UserName` → `local` (через secur32 sentinel +
  `GetUserNameExW`).
- ✅ `Environment.SystemDirectory` → `\sharpos\system32`.
- ✅ `Dns.GetHostName` → `sharpos` (через
  `SystemNative_GetHostName` → `KindHostName`).

Замечание: `Process.GetCurrentProcess().ProcessName`/`WorkingSet64` → 🟡
`InvalidOperationException: Process has exited` — CoreCLR думает что
Unix, лезет в `\proc\self\stat`. По-прежнему deferred (`Process` модели
у нас нет).

---

## 4. Environment-переменные

- ✅ `Environment.GetEnvironmentVariable("PATH")` — одиночная.
- ✅ `Environment.GetEnvironmentVariables()` — пустой словарь (step 73
  fix `GetEnvironmentStringsW` → double-NUL block, переподтверждено
  в census step 99).

---

## 4b. Вытеснение управляемого кода — ✅ (step158)

Гейт `Probes.PreemptHostedSession` **включён**. Под вытеснением стабильно
проходят: счёт на четырёх потоках с самопроверкой (27–51 тыс. раундов),
компиляция одним потоком (~1600 методов) и четырьмя (~4000–4800, две пробы),
перепись `OK=152 DEG=2 FAIL=18`, запуск приложения и `exitCode=42`. Пробы
`Preemption` и `PreemptedAlloc` — PASS (вторая падала до шага).

Что для этого потребовалось — шесть дефектов одного рода, код, не защищавший
ничего, потому что при добровольном переключении защищать было не от чего:

1. правка таблиц страниц и выдача кадров без сериализации;
2. `Scheduler.Exit` считал пустую очередь готовых тупиком — после перехода
   ожиданий на настоящую блокировку это норма;
3. проверка-и-постановка в очередь в `Event.Wait` двумя шагами → потерянное
   пробуждение;
4. **взаимного исключения в рантайме не было вообще** — `EnterCriticalSection`
   и прочие были пустыми телами; первым попался распределитель кучи кода
   `EECodeGenManager::AllocCodeWorker`. Реализовано в `HostLocks.cs`, PAL —
   только переходники;
5. освобождение в куче ядра без защиты при защищённом выделении;
6. `Halt` и `FailFast` были пустым циклом: поток оставался готовым, до
   безопасной точки не доходил, и сборщик ждал его вечно (`act=2753/1/3358`).

**Седьмой дефект — подмена адреса возврата.** Рантайм останавливает поток в
скомпилированном коде, подменяя на стеке адрес возврата на свою заглушку
(`Thread::HijackThread`). Восстановление клало адрес не в ту ячейку, и заглушка
уходила по сохранённому **результату метода**: проба с меткой `0x5EED0000|номер`
падала с `RIP = 0x5EED0AD6`. Выключено точечно в `GetReturnAddressHijackInfo`
под `TARGET_SHARPOS`; `FEATURE_HIJACK` целиком не снимался. Цена: приостановка
идёт через безопасные точки и активацию, то есть медленнее. Подтверждение —
десять прогонов подряд без отказа (до правки отказ был примерно в трети).

Диагностика: `[prof]` печатает замеры по потокам, `yieldsInCrit`/`critDepth` для
критических участков и `act=` для активаций; отказ выборки инструкции печатает
происхождение страницы. Символизация — `sharpos.map` (`/MAP` в `OS.csproj`).

## 4c. Предкомпиляция и Ctrl+C (step159)

**ReadyToRun — ✅, но только своего формата.** Рантайм грузит образы того же
номера формата, что и он сам (`readytoruninfo.cpp`: минимум = максимум = 16 для
.NET 10). Дистрибутив PowerShell 7.5 нёс формат 10, и все его сборки
отвергались: `System.Management.Automation` (19 МБ) компилировался заново при
каждом запуске — это и был долгий старт и пауза на первой команде. Решение —
PowerShell 7.6.5 (`net10.0`, формат 16), выкладывается из `payloads\pwsh\` через
`run_build.ps1`. `System.Private.CoreLib` остаётся наш: он и рантайм — одно целое.

Диагностика: строки `[r2r] <сборка>: accepted|<причина>` по одной на модуль,
категория `TraceGate.R2r`. Видны при выключенном `HostedAppQuietConsole`.

**Ctrl+C — ✅ (step159).** Отменяет выполняющуюся команду. Потребовалось три
вещи: передавать ядру указатель зарегистрированного обработчика (форк его
выбрасывал), забирать клавиши потоком `InputPump` независимо от читателя (обе
клавиатуры опрашиваются по запросу, а во время команды не спрашивает никто), и
доставлять событие с потока, известного рантайму — `SharpOSHost_AttachCurrentThread`,
знакомство отложено до первой доставки. Реализован `FlushConsoleInputBuffer`:
обработчик зовёт его первым, и его отсутствие валило оболочку.

## 4a. Интерактивная консоль (step 147)

Поверхность, которую требует PSReadLine. Ввод — событийный
(`ReadConsoleInput`), а не построчный: редактор ведёт эхо и отрисовку сам.

- ✅ `ReadConsoleInput` / `PeekConsoleInput` / `GetNumberOfConsoleInputEvents`
  — `INPUT_RECORD` с key-down, VK и `dwControlKeyState`. Реализация блокирующая
  и кооперативная: пока клавиш нет, отдаёт процессор планировщику.
- ✅ `GetConsoleScreenBufferInfo` — реальная геометрия и позиция курсора из
  движка терминала (синтетические 80×25 остались как headless-фолбэк).
- ✅ `GetConsoleCursorInfo` / `SetConsoleCursorInfo` — форма курсора
  сообщается, установка принимается. **Отсутствие этого экспорта роняло
  `EntryPointNotFound` на первой же нажатой клавише** и валило весь рендер
  PSReadLine — внешне выглядело как мёртвая клавиатура.
- ✅ `GetCurrentConsoleFontEx` — клетка `8×8`, `FF_MODERN` без
  `TMPF_TRUETYPE`. Запись ограничена переданным `cbSize`.
- ✅ `SetConsoleOutputCP` / `SetConsoleCP` — успех; движок декодирует UTF-8
  независимо от кодовой страницы.
- ✅ stdout и stderr раздельно (step 167): на экране вперемешку, в логах —
  COM3 (`last_app.log`) и COM4 (`last_err.log`); без этих портов — туда же,
  куда лог ядра. Проба переписи `Console.Error.WriteLine` оставляет маркер.
- ✅ Клавиатура: буквы/цифры/пунктуация, Enter, Backspace, Escape, Tab и
  Shift+Tab, стрелки, `Delete`/`Insert`/`Home`/`End`/`PageUp`/`PageDown`.
- 🟡 История PSReadLine читается, но не пишется — носитель read-only.
  Профиль в `$PSHome\profile.ps1` ставит `HistorySaveStyle SaveNothing`,
  иначе каждая команда заканчивается красным `Access denied`.
- ❌ Мышь, изменение размера окна, `ReadConsoleOutput` / `ScrollConsoleScreenBuffer`
  — не реализованы; PSReadLine их не требует.

Диагностический рычаг: `Probes.HostedAppQuietConsole = false` возвращает
строки `[GetProcAddress ...] unknown name=`, которые называют недостающий
экспорт прямым текстом. За step147 они трижды указали корень.

---

## 5. Threading

После step 98 (Phase E9.a) — все core примитивы ✅, остаются только
ThreadPool/Task/Timer на E10-E11.

- ✅ `Thread.CurrentThread.ManagedThreadId`, `Interlocked.*`,
  `lock`/`Monitor` (uncontended).
- ✅ `new Thread(λ).Start()` / `.Join()` (step 98). Маршрут:
  `Thread::CreateNewOSThread` → `SharpOSHost_CreateThread`
  (с `CREATE_SUSPENDED`) → `Scheduler.SpawnHosted` (per-thread TEB +
  TLS, gs-base swap в CoopSwitch) → `SharpOSHost_ResumeThread`
  (`MakeRunnable`). `Join` → `WaitForSingleObject` → `JoinEvent.Wait`.
- ✅ `Thread.Sleep(1)` — через `SharpOSHost_Sleep` →
  `Scheduler.Sleep` (TimerQueue + HPET).
- ✅ `ThreadPool.QueueUserWorkItem` — step103+ (LocalAlloc + CondVar +
  GetSystemTimes + IOCP shim landed).
- ✅ `Task.Run + .Result` — step103+ через ThreadPool + Task continuation.
- ✅ `Task.Delay(1).Wait(2s)` — step111+step112 закрыли:
  1. **QPC/Stopwatch tied to HPET** (FILETIME 100ns + HPET sub-second
     mix) — `ProcessorIdCache.ProcessorNumberSpeedCheck` (System.
     Threading.Lock cctor) больше не deadlock'ает в managed-spin без
     yield (раньше QPC инкрементил `static int64_t` на 1 за вызов,
     `t < oneMicrosecond` навсегда true).
  2. `WaitForMultipleObjects/Ex` n=1 forward к `WaitForSingleObject`
     (раньше no-op `return 0` = WAIT_OBJECT_0 → MRES.Wait busy-spin).
  3. `WaitForSingleObject` finite timeout: Event и Thread (через
     `JoinEvent`) — с step208 сон на списке ожидания и таймере сразу
     (`Event.Wait(timeoutMs)`); Semaphore/Mutex — по-прежнему HPET-deadline
     yield-poll. Опрос Event с таймаутом не засыпал рядом с занятыми потоками
     и читал HPET каждый круг (7,7 мкс под WHPX) — съедал переключения труб.
  4. `AddressWait.WaitOnAddress` finite timeout: с step174 — сон на
     бакете и таймере сразу (как `Semaphore.WaitUntil`), не опрос с `Yield`;
     проверка и постановка — под `Suppress`.
- ✅ `Task.Delay(3s).Wait(1s)` — Wait timeout honoured **+** long-task
  shutdown safety: `GetThreadIOPendingFlag` stub (step112) даёт
  `PortableThreadPool.WorkerThread.IsIOPending` чисто завершиться;
  раньше worker exit path кидал `EntryPointNotFoundException` без
  catch выше → uncaught propagation → HALT.
- ✅ `System.Threading.Timer (50ms)` — step114 probe green. Earlier
  step103 Timer skip is obsolete.

NB: `yield`/итераторы — **НЕ** threading (см. §0, ✅). Не путать.

---

## 6. Crypto / RNG

После step 99 — все census-probe'ы ✅. SHA-256 алгоритм в managed C#
(`OS.Kernel.Crypto.Sha256`, FIPS 180-4), PAL forwarders в обоих ABI
(BCrypt + OpenSSL EVP).

- ✅ `Guid.NewGuid`, `Convert.ToBase64String`, `Random.Shared.Next`
  (managed).
- ✅ `RandomNumberGenerator.Fill` — через
  `SystemNative_GetCryptographicallySecureRandomBytes` или
  `CryptoNative_GetRandomBytes` → `SharpOSHost_FillRandom`
  (kernel-side RNG).
- ✅ `SHA256.HashData` — через `CryptoNative_EvpDigestOneShot` или
  `BCryptCreateHash/HashData/FinishHash` → `SharpOSHost_Sha256_*` →
  `OS.Kernel.Crypto.Sha256`.

---

## 7. Globalization / encoding / regex / compression

- ✅ `Encoding.UTF8` roundtrip (кириллица + эмодзи), `String.Normalize(FormD)`,
  `CultureInfo.InvariantCulture`, `Regex.IsMatch` — **в памяти**
  (bytes↔string) корректно.
- ⚠️ **Отображение** не-ASCII в консоли — мусор (`â`/`ð¡`). НЕ баг
  рантайма: `SharpOSHost_DebugWrite(byte*)` кастит UTF-8-байты по-байтно
  в `char` и шлёт в UEFI ConOut, а firmware-шрифт эмодзи-глифов не
  имеет. На UEFI-текст-консоли не лечится (правильный i18n — Phase B
  own-console / позже). Вывод программ держать ASCII; не-ASCII только
  если действительно нужен и есть свой рендерер.
- ❌ MANAGED-EXC `CultureInfo.GetCultureInfo("ru-RU")` →
  `CultureNotFoundException` — **активен globalization-invariant mode**
  (ICU нет; именованные культуры не поддерживаются **by design**,
  invariant работает; не баг).
- ❌ MANAGED-EXC `GZipStream` → `ZLibException` («underlying
  compression routine could not be loaded») — нативный zlib отсутствует
  (чисто, ловимо).

---

## 8. Сеть / создание процессов

- ❌ PAL-STUB `new Socket(...)` — ловимый `SEHException` (§11 закрыт
  step 81); ждёт winsock-поверхность (`WSAStartup`/`socket`/`bind`/...).
- ✅ `Dns.GetHostName` → `sharpos` (step 99: через
  `SystemNative_GetHostName` → `KindHostName`).
- ❌ PAL-STUB `Process.Start(dummy)` — нет процессной модели на SharpOS;
  ловимо без halt'а.

Сетевого стека (winsock) и спавна процессов нет (ожидаемо).

### Запуск из оболочки

- 🟡 `x.dll` — только сам по себе: без аргументов, труб и перенаправлений.
  Оболочка отказывает до старта (step257); вывод hosted-рантайма идёт прямо на
  терминал, мимо труб процесса. Труба для hosted — в donext.

### Гибель программы — гибель системы (step255)

CoreCLR слинкован в образ и инициализирован один раз: процесс рантайма — вся
машина. Проба `apps_managed/HostedFault` (`HostedExit`, `HostedThrow`,
`HostedFailFast`), прогоны 349/350:

- 💥 `Environment.Exit` → `EEShutDown` → `ExitProcess` (CRT-заглушка форка) →
  `SharpOSHost_Panic`.
- 💥 необработанное исключение → `[unhandled] …` в журнале приложения,
  `[PANIC] unhandled exception`.
- 💥 `Environment.FailFast` → `EEPolicy::HandleFatalError` → `SafeExitProcess`;
  `TerminateProcess` возвращает → `int3` → `#BP`, дамп регистров, halt.

До step255 программа шла с `Console.Quiet` и все три останавливались без строки
в журнале; теперь `Panic.Fail`, `SharpOSHost_Panic` и `PanicDump` включают
консоль первыми. Переполнение стека — та же семантика, что в .NET: процесс
умирает.

---

## 11. Единый некатчабл корень — ЗАКРЫТ (step 90) ✅

**Статус:** закрыт. `Socket` / OpenSSL `RNG` / `SHA256` и прочие
P/Invoke-через-stub trap'ы теперь ловятся как catchable `SEHException`
— верифицировано полным census-прогоном (`OK=20 DEG=2 FAIL=22`, ноль
HALT'ов; см. `done/step081.md`). Threading-cohort (`new Thread()`,
`ThreadPool`, `Task.Run`, `Timer`, `Thread.Sleep`) **остаётся**
гарантированным HALT — это другой класс (direct `SharpOSHost_Panic`
в `SleepEx`/`SwitchToThread`-стабах, C-SEH не поднимается, walker
не запускается). Threading-PAL — отдельный фронт (Phase E).

**Что было** (до step 90). Симптом во всех 💥-случаях:

```
[__C_specific_handler] ... filter returned 0
[seh] invalid Rip=0x<стек-адрес> — stop walk
[SehDispatch] no handler matched — HALT
[PANIC] unhandled exception
```

**Root cause (step-89 диагностика, см. `done/step080.md`).** Walker
**корректно** размотает все стандартные кадры по UNWIND_INFO — это
проверено per-opcode трейсом и сверкой с источником `dotnet-runtime-
sharpos`. Точка отказа — кадр, чья начальная сигнатура (`53 56 55 48
8B EC 48 8B D9 8B 4B 08`…) и custom personality `CallDescr-
WorkerUnwindFrameChainHandler` однозначно идентифицируют его как
**`CallDescrWorkerInternal`** (handwritten asm trampoline в
`src/coreclr/vm/amd64/CallDescrWorkerAMD64.asm`), через который
CoreCLR проводит managed-to-unmanaged transitions.

CoreCLR'овский **stub-mechanism** (P/Invoke, reflection invoke,
helper-method transitions) НЕ использует обычный `call`/`ret` —
вместо retaddr-слота на стеке пушится указатель на `Frame*`
структуру (per-thread linked list, head в `Thread::m_pFrame`).
Кадр между «callee» и «caller» физически разорван — настоящий
continuation context живёт **в `Frame*`-объекте**, не в стеке.

Наш walker наивно читает `*rsp` как return-address и попадает на
этот self-referential `Frame*` указатель (= стековый адрес) → fails
IsValidIp → HALT. Personality routine этого кадра
(`CallDescrWorkerUnwindFrameChainHandler` — см. `vm/exception-
handling.cpp:2114`) в **search-pass — no-op**, потому что в реальном
Windows OS-dispatcher сам подхватывает FrameChain через
`Thread::m_pFrame` после возврата personality `ExceptionContinue-
Search`. Наш SehDispatch этого механизма НЕ имеет.

**Не «port RtlVirtualUnwind» и не «PE/Win64 dispatcher protocol»** —
эти теории были опровергнуты в step-89. Реальный fix — **интеграция
walker'а с CoreCLR's per-thread FrameChain**:

1. При обнаружении stub-frame'а (по personality address —
   `CallDescrWorkerUnwindFrameChainHandler`, `FixContextHandler`,
   `ReverseComUnwindFrameChainHandler`, etc.) обратиться к
   `GetThread()->m_pFrame`.
2. Дёрнуть текущий top `Frame*`, вызвать его виртуал
   `UpdateRegDisplay(REGDISPLAY*)` — `Frame*` сам знает, где лежит
   настоящий caller's Rip/Rsp/Rbp/saved-regs.
3. Продолжить раскрутку с восстановленного контекста, поп'нуть
   `Frame*` с FrameChain.

**Что сделано** (step 90). Реализовано ровно три части — без
порта `RtlVirtualUnwind`, без threading-PAL:

1. Форк: два `SharpOSHost_*` helper'а в `vm/exceptionhandling.cpp`,
   возвращают/обновляют `Thread::m_pFrame` (read и pop).
2. Kernel C# `SehDispatch.TryActivateFrameChain(Context*)`:
   читает `m_pFrame`, для активного `InlinedCallFrame` (frameId=1,
   `m_pCallerReturnAddress != 0`) overrid'ит `ctx->{Rip,Rsp,Rbp}`
   из полей `CallerRA`/`CallSiteSP`/`CalleeSavedFP`. Анти-
   реактивация через `CallSiteSP > ctx->Rsp` guard (не нужно
   поп'ать в search pass — pop делает personality во время
   unwind через `CleanUpForSecondPass`).
3. Hook'и в **обоих** walker'ах SehDispatch — search pass
   (`DispatchException`) и unwind pass (`RtlUnwind`) — при
   `IsValidIp(controlPc) == false` пробуем FrameChain skip
   до bail-а.

Frame layout в форке **без vtable** (ID-based dispatch — см.
`vm/frames.h`):
```
+0:  FrameIdentifier _frameIdentifier   (1 = InlinedCallFrame)
+8:  PTR_Frame       m_Next              (~0 = FRAME_TOP)
+24: m_pCallSiteSP                       (caller's RSP)
+32: m_pCallerReturnAddress              (caller's RIP — managed JIT)
+40: m_pCalleeSavedFP                    (caller's RBP)
```

Step-71 (`CallCatchFunclet` RBP) и step-72 (`GetStackSlot` GC RBP)
остаются локальными пластырями для **двух других** классов кадров
(native-origin throw + GC stack-slot RBP). step-89 диагностический
trace-scaffolding (gated `const bool TraceUnwind/Trace = false` в
`SehUnwind`/`SehDispatch`) живёт в коде на случай повторных
раскопок (ILC дед-кодит когда `false`).

**Не покрыто** (если когда-то потребуется): другие Frame-типы
(`HelperMethodFrame`, `TransitionFrame`, `PInvokeCalliFrame`,
`UMThunkUnwindFrameChainHandler`'ные кадры и т.д.). В текущей
census-батарее они не триггерятся; если будущий probe их встретит,
расширение TryActivateFrameChain тривиально (добавить ветку по
`frameId`).

---

## 12. Runtime mechanics / EH gaps (step 119)

Открыты при расширении пробной батареи `normal-hello` секциями 8–11
(RUNTIME MECHANICS / ADVANCED / STRING.FORMAT / REGEX LADDER). Три
новых класса limit'ов, общий корень — **CLR-internal C++ exception
path** (`0xE06D7363 .PEAVEEMessageException@@`). Стоковый CoreCLR
оборачивает это в managed exception на ранней стадии EH dispatch;
наш hosted runtime пробрасывает дальше, не материализуя managed-layer
wrap'ы на inner frames.

### 🔴 LIMIT-12.1 — `Exception.StackTrace` == `null`, всегда

Было записано как «пустой для EE-internal», и это оказалось неверно вдвойне:
пусто не только там, и не «пусто», а **null**.

Symptom: `.StackTrace` возвращает `null` там, где стоковый CoreCLR отдал бы
полную трассу.

Repro (step177): блок `[trace-measure]` в `normal-hello` печатает
`e.StackTrace` дословно для трёх случаев и ничего не утверждает. Все три:

```
[trace-measure] managed throw:  type=InvalidOperationException len=-1
[trace-measure] rethrow:        type=InvalidOperationException len=-1
[trace-measure] ee-internal:    type=OutOfMemoryException      len=-1
```

`len=-1` — это `null`. Обычный управляемый `throw` — тоже.

Корень: геттер CoreCLR отдаёт `null` ровно когда `_stackTrace` пуст и
`_remoteStackTraceString` пуст, то есть когда **не записано ни одного кадра**.
Значит дело не в том, что `SehUnwind` заполняет поле частично, — наш первый
проход не приводит в движение `StackTraceInfo` рантайма вообще.

Это отличает ярус от двух других: в ядре и в приложениях кадры собираются и с
step177 форматируются в текст (`eh L18` зелёный), здесь собирать нечего.

Workaround: никакого. Тесты на содержимое трассы на этом ярусе смысла не
имеют, пока не заработает запись кадров; исключение при этом ловится, тип и
сообщение на месте.

### 🟡 LIMIT-12.2 — EE-internal exceptions пробивают managed catch на inner frames

Symptom: `try { thingThatThrowsEEInternal(); } catch (Exception) { }` —
catch **не срабатывает**, exception летит в top-level handler как
если бы inner try-catch отсутствовал.

Repro: `normal-hello` Sec 9 `absurd-size alloc -> deterministic
exception` — `new int[int.MaxValue]` бросает через EE C++ path,
inner `catch (OutOfMemoryException)`/`catch (OverflowException)`/
`catch (Exception)` не ловят, exception летит в outer Probe()
handler где CoreCLR translates как OOM. Probe помечено `Skip()` с
явной пометкой.

Корень: тот же frame-walker — managed catch frame не обнаруживается
SehDispatch'ем для EE-internal C++ exception. Возможно `FrameChain`
walker не активирует `InlinedCallFrame` skip-through для этого
конкретного call-site (как было с Socket до Phase D / step 90).

Workaround: catchable на top-level handler. Внутренние exception-typed
catches вокруг alloc-heavy code не надёжны.

### 🟡 LIMIT-12.3 — Cctor exception → raw, не оборачивается в `TypeInitializationException`

Symptom: stock CoreCLR оборачивает любой exception из cctor body в
`TypeInitializationException` с `InnerException = original`. Наш hosted
runtime пробрасывает **raw original** exception без обёртки.

Repro: `normal-hello` Sec 8 `cctor throws -> TIE (or raw on SharpOS
hosted)` — выкидывает `InvalidOperationException("boom in cctor")` из
cctor body. Stock ожидал бы `catch (TypeInitializationException)`; на
нас catch'ает `catch (InvalidOperationException)` напрямую. Probe был
расширен для приёма обоих вариантов.

Корень: ClassConstructorRunner / cctor dispatch в нашем форке не
делает explicit wrap exception'а перед throw. В стоке это уровень
`EEFileLoad` wrap в CorHost'е.

Workaround: catch по конкретному типу — работает.
`catch (TypeInitializationException)` — нет.

### Скан-точка

Эти три (плюс related XMM-lost P0-1 и CollidedUnwind P0-2 из
`donext.md`) — связаны общим SehUnwind / FrameChain walker'ом. Скорее
всего после P0-1 / P0-2 фиксов LIMIT-12.1 / 12.2 закроются попутно.

**step172:** до него наш `__CxxFrameHandler3` не ловил ни одного
C++-исключения в образе (IP-to-state map сравнивалась со смещением в функции
вместо RVA) — все `EX_TRY/EX_CATCH` CoreCLR были мертвы, деструкторы при
размотке не звались. Починено вместе с catch-фанклетами, `throw;` и
исключениями из catch (`done/step172.md` §6). Вероятный общий корень
LIMIT-12.1–12.3; **не перепроверено** — Sec 9 `absurd-size alloc` всё ещё
`Skip()`, rethrow-пробы не проверяют содержимое `StackTrace`.

---

## 13. CONTEXT: не объявлять флаги для областей, которые не заполняем (step 152)

### ✅ `#XM` на VirtualBox — ЗАКРЫТ

`HwFaultBridge` строил CONTEXT из аппаратной ловушки и ставил `CONTEXT_FULL`, то
есть «здесь есть и FP-состояние», при **нулевой** области `FltSave` (в коде так и
было: «Xmm registers — leave 0»). CoreCLR верит флагам и делает restore → `MXCSR = 0`
→ **сняты маски всех исключений SSE**. Дальше любая операция с плавающей точкой даёт
`#XM`, включая безобидную (`mulsd` при пересчёте байтов: со снятыми масками ловушку
вызывает даже неточный результат).

**Fix:** `CONTEXT_CONTROL | CONTEXT_INTEGER` вместо `CONTEXT_FULL`.

**Правило:** нули для FP-состояния — это не «пусто», а конкретная и вредная
конфигурация. Не объявлять того, чего не заполняем.

**Почему только VBox:** QEMU/TCG не возбуждает `#XM` за незамаскированные исключения
SSE — дефект был общим и латентным, наказывала только аппаратная виртуализация.
Ср. §13/§14 в `nativeaot-nostd-kernel-limits.md` (видеопамять, xHCI) — тот же класс.

**Побочно снят мнимый второй дефект:** тройная ошибка в раскрутке стека при выводе
из обработчика была тем же корнем — `#XM` внутри dispatch поверх уже обрабатываемой
ловушки. После фикса прогон с `HostedAppQuietConsole = false` чист на обеих машинах.

**Проверено на железе:** census `OK=147 DEG=2 FAIL=18`, exitCode=42; интерактивный
PowerShell 7.5.5 с USB-клавиатурой. Тир по-прежнему IL-only (без R2R), планирование
кооперативное.

---

## Сводка census

| Step | OK | DEG | FAIL | HALT | Δ |
|------|----|-----|------|------|---|
| 73 | 19 | 2 | 20 | 1 | baseline (пост-FrameChain) |
| 81 (D) | 20 | 2 | 22 | 0 | §11 закрыт; HALT'ов больше нет |
| 87 | 19 | 2 | 20 | 0 | firmware-free CoreCLR (свой FAT/AHCI/EBS) |
| 94 (E1-E4) | 20 | 2 | 22 | 0 | scheduler online, ping-pong |
| 98 (E9.a) | 22 | 2 | 22 | 0 | `new Thread()/.Start()/.Join()` + `Thread.Sleep` |
| 99 (PAL cleanup) | 37 | 2 | 7 | 0 | identity-strings + version + TZ + SHA-256 (kernel C#) + FS-attr stubs + RNG |
| **100 (E9.b)** | **37** | **2** | **7** | **0** | Event/Semaphore/Mutex реально работают (был fake-handle WAIT_OBJECT_0 lie); census без сдвига -- нет специальной пробы под Monitor.Wait/Pulse |
| 107 | 42 | 2 | 7 | 0 | Regex.IsMatch + 4 другие пробы закрыты via Object::Validate non-heap guard (interpreter GC info false-positive) |
| **108** | **42** | **2** | **7** | **0** | VirtualBox first-class: GPT FAT-mount + AHCI multi-PRDT corruption fix (FIS->Count vs PRDT-loop counter split) + FAT read perf (BulkBytes 64K, FAT-sector cache, contig-run coalesce, CopyBlock) + BigStack out of GcHeap. Census без сдвига -- та же поверхность что step107, теперь работает и под QEMU и под VBox |
| **112** | **44** | **2** | **7** | **0** | SehUnwind заполняет `KNONVOLATILE_CONTEXT_POINTERS` (real root для phantom-OBJECTREF класса); +2 OK: `Task.Delay(1).Wait(2s)` + `Task.Delay(3s).Wait(1s)` (Wait timeout honoured + long-task shutdown safety через `GetThreadIOPendingFlag` stub). `DynamicMethod.GetILGenerator` теперь Heisenbug-free (раньше fluctuated между ✅ и `TerminateProcess(COR_E_EXECUTIONENGINE)` через layout shifts). n=5 stable (QEMU 3x + VirtualBox 2x). |
| **113** | **54** | **2** | **7** | **0** | ThreadPool stress 1000x20 + hill-climbing green; silent qemu-exit root = `sqrt`↔`lm_sqrt` infinite recursion fixed by direct `sqrtsd`; step72 RBP override removed after clean validation. |
| **114** | **51** | **2** | **7** | **0** | Release CoreCLR (`/Ox`) on bare metal, FH4 C++ EH personality, weak `SharpOSHost_HeapAlloc` fallback fix for Release `malloc` strong-fold. QEMU+VirtualBox green. |
| 109 | 42 | 2 | 7 | 0 | NativeArena: 14 GcHeap.AllocateRaw call-sites переехали (CRT malloc, TEB/TLS, SEH structs, Sha256State, TPA buf, PE file buffers). M1-M4 из memory-ownership §9 закрыты. PhaseReport capacity baseline. |
| **110** | **42** | **2** | **7** | **0** | Precise GC walker: PE .pdata→UNWIND_INFO→gcInfo decoder (header + slot table + transitions + per-PC live state). GcContextSpill shellcode + SehUnwind frame iteration + slot address resolver. KernelGC.Collect использует precise по дефолту, GC.ReclamationDisabled = false (sweep реально освобождает). M5 закрыт. Pioneered BinaryPrimitives full surface в std. |
| **119** | **113** | **2** | **8** | **0** | Comprehensive runtime mechanics probe battery: Sec 8 RUNTIME MECHANICS (27 sub-probes: boxing × 6, array covariance × 4, interface dispatch × 4, virtual × 3, generic sharing × 4, cctor × 4, module init × 1, write barrier × 3), Sec 9 ADVANCED (11: GC roots through EH, finally ordering nested, exception filter, throw/throw ex rethrow, GC+Span, Array.Copy overlap, thread handoff+GC, XMM6+ across throw, OOM, nested PAL), Sec 10 STRING.FORMAT (8), Sec 11 REGEX LADDER (9: L0-L8 + Compiled). +59 проб vs step 114. Открыты §12 limit'ы: StackTrace empty for EE-internal, EE exceptions bypass inner catches, cctor exception not wrapped in TIE. |
| **172** | **157** | **2** | **18** | **0** | +проба финализаторов (1000/1000 отработали). Одинаково на QEMU, VirtualBox, ноутбуке и ПК; C++ catch в CoreCLR заработал (§12). |

Оставшиеся FAIL после step 100:
- `Socket ctor (TCP)` — нужна winsock-поверхность (ws2_32).
- `File.WriteAllText` / `File.Delete` — нужна writable FAT.
- `File.ReadAllText` — нет пробного файла (вытекает из `File.WriteAllText`).
- `CultureInfo.GetCultureInfo("ru-RU")` — by design (globalization-invariant
  mode CoreLib).
- `GZipStream` — нужна zlib P/Invoke поверхность.
- `Process.Start(dummy)` — нет процессной модели.
- `Process.GetCurrentProcess().*` — 🟡 (DEG): CoreCLR думает что Unix,
  лезет в `\proc\self\stat`.

**Однострочно:** вычислительное ядро .NET (JIT/GC/generics/LINQ/
exceptions/reflection/System.Text.Json/yield/Unicode/Regex) — рабочее
на голом железе; PAL-пробелы в OS-сервисы в основном **деградируют
управляемо** (catchable SEH / чистые BCL-исключения). Некатчабл-корень
§11 закрыт step112. Приоритет фронтов теперь: Release/D10-D11 hardening
→ IST для #PF (#DF на своём стеке с step196: TSS, IST1) → finalizers/GC-production или Roslyn resolver+IO.

---

*Repro: `work/normal-hello/Program.cs` (gitignored scaffold). Пересборка
только тест-DLL; форк/ядро без изменений; вывод чистый при
`Verbose=false` + boot-probes off + EH-trace gated. Обновлять при каждом
новом census-прогоне.*
