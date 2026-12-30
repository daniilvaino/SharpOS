# NativeAOT + NoStdLib (kernel tier): карта ограничений

Живой документ. Перечень managed-паттернов C#, которые **не работают** или работают с оговорками в **самом ядре SharpOS** (NativeAOT **8.0.34 / RTR major 9** + `NoStdLib=true` + наш `MinimalRuntime` без полной BCL; бампнут с 7.0.20 в step130 — вся батарея проб зелёная под ILC 8, `EnumToString` — с step252; 8.0.27 → 8.0.34 в step256 ради исправлений JIT в клонировании циклов).

**Область применения:** код ядра (`OS/`) **и** свободностоящих PE-приложений (`apps_native/`) — с step141 они компилят тот же std, поэтому карта у них общая, а немногочисленная app-специфика помечена по месту. ELF-ярус удалён (step137). У stock CoreCLR-hosted кода ещё другая поверхность — см. [`coreclr-hosted-limits.md`](coreclr-hosted-limits.md). Общий обзор всех трёх tier'ов с компаративной таблицей — в [`README.md`](../README.md).

Все пункты проверены на практике через `OS/src/Kernel/Diagnostics/NativeAotProbe.cs` — там живут минимальные repro-ы. Если что-то из этого списка понадобится для конкретной задачи — сначала убеждаемся что работаем через workaround, потом принимаем решение: либо оставить ограничение, либо дописать недостающий helper.

**Конвенция:**
- ❌ **Не работает** — компилируется или нет, но даёт `#GP`, halt-через-stub, либо silent corruption.
- ⚠️ **Работает через обход** — есть идиома которая даёт эквивалентное поведение.
- 🔧 **Не компилируется** — ILC/компилятор C# отвергает код без доп. заглушек.

**Важная терминология.** Когда пишем «halt», «уходит в стаб» — имеем в виду что наш `RhpInitialDynamicInterfaceDispatch` / `RhpFallbackFailFast` / `ThrowHelpers.Throw*` — это `while(true);`. В настоящем runtime там полноценная логика (asm-trampoline для dispatch, managed-exception throw для throws). У нас пока заглушка → код, которому не хватает логики, «зацикливается» ровно в этом `while`. Это **не баг нашей логики**, это **ненаполненный контракт с ILC**. Полный fix для каждого такого случая — портировать соответствующий asm/runtime helper (пример: `GcStackSpill` shellcode в kernel/Memory/, успешный пример реализации).

---

## 1. Static-field инициализация

### ✅ Lazy static reference field — РАБОТАЕТ (step 40-41)

Каноничный паттерн:
```csharp
private static readonly T s_default = new T();
public static T Default => s_default;
```

Работает напрямую на нашей сборке. Полное решение собрано из трёх частей:

1. **`System.Runtime.CompilerServices.ClassConstructorRunner` port** — `std-no-runtime/Runtime/ClassConstructorRunner.cs`. Methods: `CheckStaticClassConstructionReturnGCStaticBase`, `CheckStaticClassConstructionReturnNonGCStaticBase`, `CheckStaticClassConstruction`. Без recursion fix (state==2 → return immediately) на single-thread депозит deadlock'ит — мы добавили early-return.
2. **Drop `--resilient` ILC flag** — без этого ILC молча подставляет fallback stub'ы (sentinel `0xFFFFF0000000000E`) вместо нашего runner'а. CSproj `DropResilient` MSBuild target пере-эмитит `OS.ilc.rsp` без флага между `WriteIlcRspFileForCompilation` и `IlcCompile`.
3. **GC statics materialization** — `OS/src/Kernel/Memory/GcStaticsMaterializer.cs`. Port `StartupCodeHelpers.InitializeStatics`: walks `ReadyToRunSectionType.GCStaticRegion` (id=201), для каждого Uninitialized entry аллоцирует объект через `RhpNewFast`-equivalent, копирует preInit blob в raw data, заменяет tagged pointer на object reference. Без неё canonical pattern с implicit cctor крашится с `#GP` (sentinel `0xFFFF000000000010`) — ILC's TypePreinit interpreter эмитит descriptor cell, но без runtime materialization она остаётся unresolved.

Материализация идёт в Phase 2, сразу после `GcHeap.Init`, `PrepareOutOfMemory`, `NativeAotModuleInit` и таблицы `.pdata` (`BootSequence.Phase2_Runtime`). Код, исполняющийся раньше (баннер, инициализация кучи, exec-стабы), статиков с инициализацией использовать не может — там литерал `""` или factory-property. Приложения материализуют в `AppRuntime.Initialize` (`GcStaticsInit`).

### ✅ Explicit static cctor работает

```csharp
class C { public static T X; static C() { X = new T(); } }   // ok
```

Через тот же ClassConstructorRunner pathway. Reference и value поля — оба ОК.

### ✅ Прямое `s_field = new X(); ...; s_field.M()` работает

В пределах одного метода ILC видит что инициализация уже произошла, не вставляет cctor-check. Полезная лазейка для случаев когда хочется избежать static field вообще.

### 🟡 `[ThreadStatic]` (step209)

Работает в ядре и в приложениях. Проверки: проба ядра `thread-static probe`,
пять строк `thread static:` в AOTTESTS (своё значение у потока, ссылка
переживает сборку, обобщённый тип, тип с конструктором класса, второй поток
начинает с нуля) и `Random.Shared on two threads`.

- ILC собирает с `--noinlinetls`: каждое обращение — вызов
  `Internal.Runtime.ThreadStatics.GetThreadStaticBaseForType` (порт BCL), а не
  родной TLS образа (`.tls`, `_tls_index`), которого у приложения нет.
- Хранилище потока — `object[][]` в куче своего яруса; ссылка на него — слово
  потока в `ThreadArea` (страница контекста), найденное через `gs`. Ядро
  размечает слова ядра (`GcRoots.ExtraRoots`), приложение — свои
  (`AppGcService`).
- У каждого потока теперь свой TEB и своя копия `.tls` ядра. До step209 TEB был
  только у потоков CoreCLR, остальные жили со старым `GS`, и обход SEH на них
  читал `thread_local` чужого потока CoreCLR.
- Не сделано: обращение изнутри разделяемого обобщённого кода (ячейка словаря,
  §2 GVM) — исключение при встрече. В ядре — только после `Scheduler.Init`
  (раньше бросает `InvalidOperationException`).

---

## 2. Generics

### ✅ Вариантный interface dispatch (co/contravariance) — step148

`InterfaceDispatchResolver.FindImplSlot` при несовпадении MT-указателей
сравнивает `GenericDefinition` и, если совпало, проходит по аргументам с
вектором вариантности определения (порт `TypeParametersAreCompatible` из
`nativeaot/Runtime.Base/src/System/Runtime/TypeCast.cs`): ковариантный —
присваиваемость `src→dst`, контравариантный — наоборот, инвариантный —
тождество. Проверка присваиваемости — цепочка базовых типов плюс карта
интерфейсов, прямым сравнением.

Живой случай, на котором закрыто: ManagedDoom на переходе между уровнями
запрашивает `IReadOnlyList<Y>.get_Item` у `X[]`, где карта массива несёт
`IReadOnlyList<X>`.

**Границы.** Ветка намеренно консервативна и при любой неопределённости
отказывает (то есть остаётся прежняя паника, а не догадка): нет вектора
вариантности, арность вне `1..8`, значимые типы в аргументах, вложенная
вариантность внутри проверки присваиваемости. Последнее потребовало бы
защиты от циклов и пока не нужно.

Раскладка generic-полей MethodTable разобрана в `GcMethodTable`
(`GetGenericDefinition` / `GetGenericArgument` / `GetGenericVariance`) по
канону из `gc-experiment/dotnet-runtime-8.0`: хвостовые поля идут в порядке
`TypeManagerIndirection → WritableData → [DispatchMap] → [Finalizer] →
[OptionalFields] → [SealedVirtualSlots] → [GenericDefinition] →
[GenericComposition]`, каждое — 4-байтный относительный указатель. Арность
берётся из `ComponentSize` **определения**; при арности 1 аргумент лежит в
самом поле композиции, при большей — там относительный указатель на список.

**Историческое:** до step148 обходились типизацией хранилища конкретно
(jagged `T[][]`); так пропатчены 3 таблицы ManagedDoom, они оставлены как
есть.

### 🟡 `new T()` с `where T : new()` (step198)

`Activator.CreateInstance<T>` — порт NativeAOT CoreLib на интринсиках ILC
(`std-no-runtime/Runtime/Activator.cs`). Собирается (Kusto); отдельной проверки
нет. Не работает из общего кода, чей словарь строит разрешатель GVM: ячейка
конструктора по умолчанию — заглушка с `NotSupportedException`.

### 🟡 Generic virtual method (GVM) — step198

`obj.M<T>()` для виртуального/абстрактного/интерфейсного `M<T>`: ILC зовёт
`TypeLoaderExports.GVMLookupForSlot`, ответ ищет
`std-no-runtime/Runtime/GenericVirtualMethods.cs` по таблицам ILC в образе
(RTR 318/319 — таблицы GVM, 336 — точные экземпляры, 322 — шаблоны общего
кода, 335 — готовые словари). Недостающий словарь общего кода строится из
раскладки шаблона. Проверки: `GVMTEST` 10/10, `KQLTEST` 7/7 (парсер Kusto —
посетители `Accept<TResult>`).

Не сделано, исключение при встрече: вариантная интерфейсная диспетчеризация
GVM, unboxing-заглушки для структур-получателей, конструктор по умолчанию в
словаре, потоковые статики, редкие виды ячеек (ldtoken поля, constrained
static), тип ячейки, которого нет в образе (во время выполнения типы не
строятся). Только приложения: в ядре таблиц нет (`Rtr` не задан).

### ✅ Generic method + generic class + virtual override в generic abstract — работают (с оговорками)

Подтверждено probe для value-type параметра (`GenAbsIface<int>`, `EqualityComparer<int>`). Но:

### ✅ Virtual call на abstract generic base class — работает

Подтверждено probe `abs-gen<RefT> virtual` для T=class. Это была первоначальная гипотеза о причине halt в Dictionary, но она неверна — virtual через abstract class работает нормально и для value, и для reference T.

### ✅ Номер слота из карты диспетчеризации — относительно ОБЪЯВИВШЕГО типа

Запись `DispatchMapEntry.ImplMethodSlot` индексируется по таблице методов того типа,
**в чьей карте она найдена**, а не по типу объекта. Если номер выходит за размер той
таблицы — это индекс в её запечатанной (sealed) таблице, тоже принадлежащей объявившему
типу.

Разница видна только при наследовании, зато молча: у наследника слотов может быть
БОЛЬШЕ, и тогда запечатанный индех базового класса выглядит как законный слот наследника.
Найдено на `DelegateTreeBuilder<T>` (7 слотов) поверх `TreeBuilder<T>` (6 слотов + sealed):
карта говорила «слот 6» = sealed[0] базового, а читался пустой слот 6 наследника →
резолвер возвращал ноль → общая паника про отказ диспетчеризации.

В запечатанной таблице ILC держит **невиртуальные** методы, реализующие член интерфейса —
например обычное авто-свойство. Путь рядовой, а не экзотический.

Виртуальный слот при этом читается из таблицы **объекта** (иначе переопределение в
наследнике не сработает); запечатанный — из таблицы объявившего типа.

### ✅ Interface dispatch через generic interface со specialized T — работает

Probe `iface<RefT> dispatch`: `IGenericPickerRef<RefMarker> iface = new ...; iface.Pick(obj)` — работает. ILC specializes dispatch cell для конкретного `RefMarker`.

### ✅ Interface dispatch ВНУТРИ generic class (shared-generic, __Canon) — работает end-to-end

Пример:
```csharp
class GenericContainer<T> {
    IGenericPickerRef<T> _thing;
    int Call(T x) => _thing.Pick(x);   // halt тут при T=reference
}
```

Probe `shared-gen iface call: ok val=808` подтверждает end-to-end работоспособность. Dictionary<K,V> теперь держит поле типа `IEqualityComparer<TKey>` и использует его в Find/Remove/GetBucket — все обращения идут через shared-generic iface dispatch и разрешаются корректно.

**Причина (исторически):** ILC для `<T>` где T — reference type делит один canonical код между всеми T через `System.__Canon`. Interface dispatch cell при таком canonical коде не имеет pre-resolved target.

**Как устроено (step 31-32):**

**Инфраструктура готова и работает:**
- ✅ **Структуры** (`OS/src/Kernel/Memory/InterfaceDispatch.cs`): `InterfaceDispatchCell`, `InterfaceDispatchCache`, `InterfaceDispatchCacheEntry`, `DispatchCellInfo`, `InterfaceDispatchCacheHeader` — layout copy из `rhbinder.h` + `CachedInterfaceDispatch.h`.
- ✅ **`GcMethodTable` расширен** (`std-no-runtime/GC/MethodTable.cs`): `NumVtableSlots`, `NumInterfaces`, `HashCode`, `GetSlot(int)`, `GetInterfaceMap()`, `EEInterfaceInfo` с IAT-aware `GetInterfaceEEType()`.
- ✅ **Shellcode** (`OS/src/Kernel/Memory/InterfaceDispatchBridge.cs`): 195-байтный byte-emitter в C#, живёт в exec-stub buffer по offset 128 (буфер расширен с 128 до 512 байт в `UefiBootInfoBuilder.cs`). Fast path: null-check + single-slot cache check + tail-jmp. Slow path: spill (0xA8 stack) + call resolver + restore + jmp rax.
- ✅ **Managed wrapper** (`OS/src/Boot/InterfaceDispatchStub.cs`): `[RuntimeExport("RhpInitialDynamicInterfaceDispatch")]` + `[UnmanagedCallersOnly]`. Body: `Panic.Fail(...)` — выполняется только если patcher не сработал (noisy fallback вместо silent spin).
- ✅ **Patcher** (`OS/src/Kernel/Memory/InterfaceDispatchPatcher.cs`): в kernel boot (до `NativeAotProbe`, под firmware CR3) пишет `E9 rel32` в первые 5 байт managed wrapper, JMP на шеллкод. OVMF по умолчанию держит kernel image RWX, прямая запись проходит. Readback check. Для real HW с W^X — alias-mapping через pager root + CR3 switch (TODO).
- ✅ **Integration** (`OS/src/Kernel/Kernel.cs`): `InstallInterfaceDispatchBridge(bootInfo)` вызывается сразу после `GcStackSpill.TryInitialize`, логирует `iface dispatch bridge installed`.

**Верификация (probe выдал):**
- `iface<RefT> dispatch: ok val=808` — мономорфный iface-call идёт через fast path (ILC пре-выпек `m_pCache` — single-entry cache с tag=0, наш `cmp rax, [r11+16]` + `jmp [r11+24]` срабатывает). Resolver не зовётся.
- `shared-gen iface call` — slow path активируется, аргументы спилят, resolver зовётся, получает корректные `this/mt/cell/stub/cache`. ILC для shared-generic cell пишет:
  - `cache = 0xFFFF5583`, tag bits = 3 → `IDC_CachePointerIsInterfaceRelativePointer`. Реальный InterfaceType-указатель = `(&cell.m_pCache + (int32)cache) & ~0x3`.
  - Terminator cell в 2 cell-ах вперёд (`m_pStub == 0`), его `m_pCache = 0x01`: низкие 16 бит = slot=1 (не 0 — это shared-generic, slot 0 занят generic-context dictionary), биты 16-31 = cellType=0 (`InterfaceAndSlot`).

**Дополнительно реализовано (step 32):**
- `DispatchCellInfo` декодер (`InterfaceDispatchCell.GetDispatchCellInfo`) — walk forward до terminator, handle tag 0x1/0x2/0x3 (direct ptr, rel32, indirected rel32).
- `NativeFormatDecoder` + `OptionalFieldsReader` в `std-no-runtime/GC/` — 7/14/21/28/32-bit VLQ decoder + tag-value stream walker.
- `GcMethodTable` расширение: `HasOptionalFields`, `GetOptionalFieldsPtr`, `GetTypeManagerDispatchMapTable`, `HasDispatchMap`, `GetDispatchMap`, `GetBaseType`, `GetSealedVirtualSlot`.
- `NativeAotModuleInit` — одноразовая инициализация модуля: сканирует `.rdata` на signature `0x00525452` ('RTR'), находит ReadyToRunHeader, выделяет 56-байтный TypeManager в KernelHeap, заполняет `m_pDispatchMapTable` из секции `InterfaceDispatchTable` (id=203), записывает указатель на TypeManager в каждый слот секции `TypeManagerIndirection` (id=204). Lazy-init на первом вызове Resolve (anchor — `thisMT`).
- `DispatchMap` struct + walker по `(InterfaceIndex, InterfaceMethodSlot)` → `ImplMethodSlot`. Walk inheritance chain через `GetBaseType`.
- Если `ImplSlot >= NumVtableSlots` → sealed virtual side-table (rel32 → таблица → rel32 на target).
- Single-slot inline cache: при успешном resolve Resolve выделяет 48-байтный `InterfaceDispatchCache`, заполняет entry `{ thisMT, target }` и пишет нетегированный указатель в `cell.m_pCache`. Следующие вызовы с тем же MT идут по fast path шеллкода, минуя managed Resolve.

**Источники для порта:** живут в `gc-experiment/dotnet-runtime/src/coreclr/nativeaot/`:
- `Runtime.Base/src/System/Runtime/CachedInterfaceDispatch.cs` — `RhpCidResolve_Worker`.
- `Runtime.Base/src/System/Runtime/DispatchResolve.cs` — `FindInterfaceMethodImplementationTarget`.
- `Runtime/inc/rhbinder.h` — cell encoding.
- `Common/src/Internal/Runtime/MethodTable.cs` — `DispatchMap`, `OptionalFieldsReader`.
- `Common/src/Internal/Runtime/CompilerHelpers/StartupCodeHelpers.cs` — `InitializeGlobalTablesForModule` (мы воспроизвели минимальный путь через RTR scan).
- `Runtime/TypeManager.h`, `Runtime/TypeManager.cpp` — TypeManager layout, `m_pDispatchMapTable` = секция `InterfaceDispatchTable`.
- `Runtime/inc/ModuleHeaders.h` — ReadyToRunSectionType enum values (203, 204, ...).

**Риски:**
- Unwind info managed wrapper не синхронна с overwrite-нутым телом. Нерелевантно пока нет exception engine.
- Кэши single-slot не освобождаются (читатель на быстром пути мог взять старый указатель), но с step203 **общие**: кэш с теми же (интерфейс, слот, тип, цель) переиспользуется, так что их число ограничено различными четвёрками, а не числом смен типа. До step203 каждая смена типа в точке вызова стоила 72 Б `KernelHeap` навсегда — главный источник длины её списка (KQLBABY 4,9 → 188 с к концу батареи, `done/step202.md`).
- Real HW с W^X: прямая запись в .text не пройдёт, понадобится alias-map через pager root + CR3 switch. Not blocking для QEMU/OVMF.

**Что откладываем:**
- Multi-slot cache (`RhpInterfaceDispatch2/4/…/64`) — +200 строк, только если упрёмся в перформанс polymorphic call-sites.
- Cache eviction / free-list.
- `cmpxchg16b` atomic cell update — понадобится при многопоточности.
- Variant interfaces (контра-/ковариантность generic параметров).
- Default interface methods.
- IDynamicInterfaceCastable.

**Perf budget:** hit path ~5 инструкций (~5ns), miss path ~150-400ns (resolver). BCL native: ~3-5ns hit, ~500ns miss. Сопоставимо.

### ✅ Generic constraint `where T : IEquatable<T>`

Раньше: `key.Equals(other)` под этим constraint → `constrained.callvirt IEquatable<T>::Equals` → shared-generic iface dispatch → halt. Теперь: тот же путь, но резолвер работает — пробы `dict<int,int>` и `dict custom comparer` подтверждают. Если T реализует `IEquatable<T>` (наши примитивы — Int32/UInt32/Int64/UInt64/Byte/SByte/Int16/UInt16/Boolean/Char — теперь делают), вызов разрешается в их `Equals(T)` напрямую без boxing обоих операндов (boxing x для iface-проверки остаётся — 1 штука).

### ❌ Generic `as T` / `(T)` cast — `RhTypeCast_IsInstanceOf` / `RhTypeCast_CheckCast` отсутствуют

```csharp
T? CastAs<T>(object o) where T : class => o as T;          // LNK2001
T  CastChecked<T>(object o) where T : class => (T)o;        // LNK2001
```

```
OS.obj : error LNK2001: unresolved external symbol RhTypeCast_IsInstanceOf
OS.obj : error LNK2001: unresolved external symbol RhTypeCast_CheckCast
```

**Корень:** в `std-no-runtime/GC/GcRuntimeExports.cs` реализованы только конкретные варианты — `RhTypeCast_IsInstanceOfClass` / `RhTypeCast_IsInstanceOfException` / `RhTypeCast_IsInstanceOfInterface`. Они вызываются когда тип на месте каста известен ILC статически (`obj is Foo`, `(Foo)obj` где Foo — конкретный type-ref). При **generic** параметре (`as T` / `(T)x` в `Method<T>`) ILC эмитит лоупер на generic-helper'ы — а их у нас нет.

**Workaround:** если в API можно подставить конкретный тип, используем pattern matching:
```csharp
object? target = HandleTable.Lookup(handle);
if (target is not Iocp ev) return 0;   // ↔ RhTypeCast_IsInstanceOfClass, линкуется
```

Точно так же делают все остальные kernel-side bridges — `EventBridge` / `MutexBridge` / `SemaphoreBridge` / `ThreadStubs`. Никаких `HandleTable.LookupAs<T>(handle)`.

**Если generic-helper действительно нужен** (например, портируем generic-heavy BCL collection) — портировать `RhTypeCast_IsInstanceOf` / `RhTypeCast_CheckCast` из `gc-experiment/dotnet-runtime/src/coreclr/nativeaot/` по принципу [«воровать из BCL, не изобретать»](https://github.com/dotnet/runtime). Surfaced step103 → IocpBridge.

**Hosted tier** — изначально (step 103) **тоже падал**, но не из-за
RhTypeCast (JIT cast helper отлично делает `COMPlusThrow(kInvalidCastException)`),
а из-за трансляции C++ msc throws (code 0xE06D7363) в managed: на
TARGET_UNIX/SHARPOS `PAL_TRY/PAL_CATCH` оборачивал C++ throw как
`SEHException` без сохранения `EEException::m_kind`. **Фикс — там же,
step 103** (`reference_msc_throw_becomes_sehexception` РЕШЕНО):
двойной deref `args[1]` в `clrex.cpp:619` + `excep.cpp:5585` извлекает
оригинальный `EEException*`. Типизированные catches на конкретный
тип (`InvalidCastException`, и т.п.) теперь работают как ожидается.
В hosted tier'е generic `as T` ✅ — verified `constrained where T : class`
в `normal-hello` Sec 8 (step 119).

То есть **AOT-tier'е (kernel/ELF) и hosted tier'е были разные корни**:
- AOT: LNK2001 на `RhTypeCast_IsInstanceOf` / `RhTypeCast_CheckCast` —
  generic helper не реализован → нелинкуется. Сейчас.
- Hosted: msc-throw трансляция теряла EE-тип. Закрыто step 103.

---

## 3. Nullable\<T\>

### ✅ `Nullable<T>`: члены, упаковка и распаковка (step200)

Члены работают давно. Упаковка и распаковка — с step200: `RhBox` разворачивает
`T?` как NativeAOT (`null` или упакованный `T`), а смещение значения
(`GcMethodTable.NullableValueOffset`) читается по тегам optional fields
release/8.0 — до этого таблица тегов была старше .NET 8, смещение читалось
как 1, и каждое `object o = (long?)5` / `(long?)o` сдвигало значение на 7 байт.

---

## 4. Массивы

### ✅ Multi-dimensional arrays (step153)

```csharp
int[,] m = new int[3, 4];   // работает, включая m.Rank / m.GetLength(d)
```

ILC переводит `newobj` на массиве в `Internal.Runtime.CompilerHelpers.ArrayHelpers`
и ищет этот тип **по имени** в системном модуле; без него падает кодогенерация
всего метода, а в сообщении назван метод-владелец, а не отсутствующий помощник
(инициализатор поля `byte[2,1024]` читался как «Code generation failed for
`Ppu..ctor`»). Порт upstream-помощника —
`std-no-runtime/Runtime/ArrayHelpers.cs`, плюс `Rank`/`GetLength`/
`GetLowerBound` в `Runtime/Array.cs`.

Раскладка: `[MethodTable*][длина][границы 2×rank][элементы]`. Блок границ лежит
там, где у одномерного массива первый элемент, и `BaseSize` его уже учитывает —
поэтому обычный путь размещения считает размер верно без спецслучаев.

**❌ Не поддержано:** ненулевые нижние границы и MdArray ранга 1 (`int[*]`,
выразим только в IL) — бросают. Настоящий рантайм разруливает их через
рефлексию, которой здесь нет; выделять объект не той формы молча — хуже отказа.

**⚠️ Не проверено:** многомерные массивы **ссылок** (`object[,]`) — вопрос к
обходу кучи сборщиком, не к размещению. Живые потребители (Fami) обходятся
байтовыми.

### ⚠️ Reference-array assignment (stelem.ref) — требует helpers

`object[] arr; arr[i] = obj` требует `RhpStelemRef` — у нас реализован. Работает.

`arr.Contains(item)` на reference-array с value-типом: due to boxing-based equality, reference-сравнение двух отдельных боксов всегда false → `Contains` возвращает false даже если значения равны. Не крашит, но результат "не тот".

### 🟡 `stelem.ref`: null, границы, тип элемента (pipe_plan.md, п. 1)

`RhpStelemRef` (`std-no-runtime/GC/GcRuntimeExports.cs`) — порт
`TypeCast.StelemRef`: null-массив → `NullReferenceException`, индекс вне
границ (и отрицательный) → `IndexOutOfRangeException`, значение не того
типа → `ArrayTypeMismatchException`. Оба яруса. До этого проверок не было
никаких, а ILC перед вызовом границу не проверяет: запись за конец
массива ссылок молча портила память за ним.

Проба: `NativeAotProbe.Probe_StelemChecks` (ядро) и `CheckStelem` в
`AotTests` (приложение).

`RhpLdelemaRef` (`ref arr[i]`) — те же null и границы плюс точное совпадение
типа элемента (`ref` в ковариантный массив → `ArrayTypeMismatchException`).

### 🟡 Приведение массивов (pipe_plan.md, п. 6)

`RhTypeCast_*` и проверка типа в `stelem` идут через `AreTypesAssignable` —
порт `TypeCast.AreTypesAssignableInternal` (release/8.0) без кэша приведений и
обобщённой вариантности. До этого всё ходило по `GetBaseType()`, а у массива это
тип ЭЛЕМЕНТА: `string[] is string` и `int[] is ValueType` отвечали «да», ни один
массив не был `Array`, `int[]`→`uint[]` и `Derived[]`→`Base[]` — «нет». Теперь:
ковариантность ссылочных элементов, целые одного размера и enum (`int[]`↔`uint[]`,
`enum[]`↔`int[]`), массив — это `Object` и `Array`. Запись в `object[]` принимает
объект любого образа (иначе цепочка чужого объекта кончается чужим `Object`).

Остаётся: вариантность обобщённых интерфейсов и делегатов (`IEnumerable<object>`
← `List<string>`) — ни `is`, ни `stelem` её не знают.

Ловушка для проб: ILC сворачивает `x is Base[]` в точное сравнение таблицы, если
наследники `Base` нигде не создаются (массив `Derived[]` без единого `Derived`).
Проверка ковариантности должна класть в массив настоящий объект.

### ✅ Массивы реализуют `IEnumerable<T>` / `IList<T>` / `ICollection<T>` (step 142)

В NativeAOT интерфейсы SZ-массивов приходят НЕ из CoreCLR-шного
SZArrayHelper, а из **`System.Array<T>`**: ILC берёт interface list +
dispatch map array-MT из этого класса, а `this` внутри его методов — сам
`T[]` (реинтерпретация `Unsafe.As<T[]>`). До step142 наш `Array<T>` был
пустой заглушкой в MinimalRuntime — array-MT нёс `NumInterfaces=0`, и любой
интерфейсный вызов на массиве умирал в диспатче (в т.ч. с corrupted-`this`
джампами через мусорную мапу — ManagedDoom KeyBinding, done/step142).

Порт upstream `Array<T>` (`std-no-runtime/Runtime/ArrayT.cs`:
IEnumerable<T>/ICollection<T>/IList<T>/IReadOnlyList<T> + ArrayEnumerator)
делает массивы честными интерфейсными источниками на обоих тирах: LINQ по
массиву, `T[]` в `IEnumerable<T>`/`IReadOnlyList<T>`-параметр — работают.
Mutating-поверхность (`Add/Remove/Insert/RemoveAt/Clear`) бросает
NotSupportedException — BCL-контракт fixed-size коллекции.

**Необобщённые `ICollection`/`IList` на массиве (step230).** У upstream они
только на `System.Array`, и рантайм доходит до них, поднимаясь от типа массива
к базовому. Наш резолвер (`FindImplSlot`) по цепочке массива не ходит — его
«родственный» тип — элемент, не база, — и `string[]` как `IList`
(`ListView`/`ComboBox` Terminal.Gui берут источник так) ронял ядро паникой
`iface-resolve: no impl slot` (так же — `ICloneable`). Теперь `Array<T>`
перечисляет их сам, с семантикой `System.Array` (`IsReadOnly` false,
`IsFixedSize` true, `Clear` обнуляет), и записи лежат в карте каждого типа
массива. AOTTESTS — 8 проверок.

**Perf-примечание:** наш `Enumerable` дополнительно несёт array-специфичные
перегрузки (`Select/Where/Contains/.../Min/Max(this T[] ...)`, step142) —
они биндятся раньше интерфейсной формы и обходят диспатч+боксинг совсем.
Семантика идентична; это ускорение, больше не workaround.

**✅ String — НЕ массив: `IEnumerable<char>` работает (step 141).** В отличие
от массивов, `string` — обычный класс: интерфейс объявлен на типе
(`SystemString.Enumerator.cs`), ILC кладёт его в DispatchMap, рантайм-диспатч
резолвится. `s.Last()` / `s.FirstOrDefault()` / `s.All(c => ...)` компилятся
и работают. `foreach (char c in str)` идёт мимо enumerator'а (Roslyn лоурит в
`Length` + `get_Chars` — индексатору обязателен `[IndexerName("Chars")]`,
иначе CS0656).

Repro: `OS/src/Kernel/Diagnostics/NativeAotProbe.cs` —
`Probe_ArrayCovariance` тестирует только positive monomorphic case;
negative throwing-test намеренно пропущен (silent corruption убил
бы probe runner). CoreCLR-side `work/normal-hello` Sec 8 тестирует
оба варианта (positive + ATME-throwing).

### ✅ `[ModuleInitializer]` (step251)

Roslyn собирает инициализаторы в конструктор класса `<Module>`, ILC кладёт
его в секцию RTR `ModuleInitializerList` (213; на RTR 9 — 4-байтовые
относительные указатели). Сток вызывает их из `__managed__Main`, мимо которой
входят и ядро (`EfiMain`), и приложения. Вызываем сами: ядро — в конце Phase 2
(`NativeAotModuleInit.RunModuleInitializers`), приложение — в конце
`AppRuntime.Initialize`, до `Main` (`GcStaticsInit.RunModuleInitializers`).
Статики и куча к этому моменту есть. Пробы: ядро — `[ModuleInitializer]`
(`probe_report` — `ModuleInitializer`), приложение — AotTests.

---

## 5. Delegates / Lambdas

### ✅ `yield return` — работает

```csharp
IEnumerable<int> Foo() { yield return 1; yield return 2; }
```

Долго значилось как «Roslyn крашится на iterator rewrite»: переписыватель
итераторов ищет опорные типы **по имени и сигнатуре** через `.Single()`, и на
отсутствующем получал `Sequence contains no elements` — то есть падал сам
компилятор, до ILC. Не хватало трёх: `Interlocked.CompareExchange`,
`Environment.CurrentManagedThreadId`, `InvalidOperationException(string)`.
Все три лежат в `std-no-runtime/Threading.cs`, и с ними `yield`
компилируется и исполняется обычным порядком (generic-итераторы тоже —
на них стоит mini-LINQ, step134).

Урок общего свойства: отказ переписывателя означает «не нашёл тип», а не
«среда не тянет». Список недостающего компилятор называет сам, по одному за
попытку.

### ✅ Managed delegate + lambda — РАБОТАЕТ (step 131)

```csharp
Func<int,int,int> f = (a,b) => a+b;   // static/open-static thunk
Func<int,int> g = adder.Add;          // closed-instance thunk
Action both = a1 + a2;                 // multicast (Delegate.Combine)
Array.Sort(arr, (a,b) => a.CompareTo(b));  // non-capturing lambda + Comparison<T>
```

`System.Delegate`/`MulticastDelegate` завендорены из dotnet/runtime v8.0.27
(точный layout `m_firstParameter`/`m_helperObject`/`m_extraFunctionPointerOrData`/
`m_functionPointer`, полный `Initialize*` набор, `GetThunk` 0-5). Работают: static
метод-группа, closed-instance, multicast (Combine/Remove/GetInvocationList),
GC-survival (GCDesc делегатного типа трассирует `m_firstParameter`/`m_helperObject`),
non-capturing лямбды (`<>c` синглтон), `Array.Sort` с `Comparison<T>`. Боевая
валидация — оригинальный Iced `BlockEncoder` (`Array.Sort(blocks, (a,b)=>...)`).

**❌ Вырезано → `NotSupportedException`:** reflection-поверхность
(`Delegate.Method`/`DynamicInvoke`/`CreateDelegate`, всё через `MethodInfo`),
`GetFunctionPointer`, GVM / delegate-to-interface Initialize, open-instance
invoke, variance-cast (`Func<string,bool>`→`Func<object,bool>`). Serialization
(`[Serializable]`/`GetObjectData`) — тоже нет. Доделка по первому потребителю.

**`delegate* unmanaged<T>` / `delegate*<T>`** (IL function pointers) — работают
как и раньше, отдельный механизм (не требует Delegate-инфраструктуры).

### ❌ Делегат на **интерфейсный** метод

```csharp
IAsyncStateMachine box = ...;
Action a = box.MoveNext;        // рантайм: delegate to interface method not supported
Action b = () => box.MoveNext();  // обход: обычный интерфейсный вызов внутри замыкания
```

Связывание делегата с интерфейсным слотом не поддержано, хотя сама
интерфейсная диспетчеризация работает полностью. Собирается молча, падает при
исполнении — то есть ошибка рантаймовая, а не компиляторная, и в отладке видна
только по сообщению. Правило: если приёмник делегата объявлен интерфейсом,
пишем лямбду. Всплыло в построителе асинхронных методов (§5.1).

**App-tier (freestanding PE): те же файлы с step 141.** FreestandingPe.props
компилит тот же `Delegate.cs`/`MulticastDelegate.cs`/`ActionFunc.cs` (плюс
LINQ/StringBuilder/полный Bcl-набор) — app-std теперь зеркалит kernel-список
OS.csproj, tier-specific остались только backend'ы (GcMemorySource.AppStatic,
StringRuntime.RhNewString, DebugOutput.AppHost). Матрица делегатов и все
вырезки выше применимы к аппам as-is (боевой потребитель — ManagedDoom,
done/step141.md).

### ✅ `Task` / `async` / `await` — работают

`Task.Run`, `Task.Delay`, `Wait(token)` и полноценный `async`/`await` собираются
и исполняются на обоих AOT-ярусах (проба ядра `TaskProbe` → `async=3/3`,
батарея приложения `AotTests` 42/42). Поддержка — `std-no-runtime/`:
`Threading.Tasks.cs` (задачи), `Threading.Tasks.Await.cs` (`TaskAwaiter`,
`AsyncTaskMethodBuilder`, `IAsyncStateMachine`), плюс подложка потоков на ярус
(`KernelScheduler` / `AppServices`).

С step198 — `Task<T>`, `ValueTask[<T>]`, `IValueTaskSource`/
`ManualResetValueTaskSourceCore`, async-потоки (`IAsyncEnumerable<T>`,
`await foreach`, `IAsyncDisposable`, `WithCancellation`), `ConfigureAwait` на
`Task[<T>]`; `Stream.*Async` — синхронная база. AotTests (`AsyncShape.cs`).

Это **не планировщик**, но с пулом (step174, `TaskPool`): потоки ждут работу,
новый стартует, только когда есть очередь, нет свободных и никто не стартует —
бесконечный цикл Terminal.Gui держит свой поток, не задерживая очередь.
`Task.Wait`, `ManualResetEventSlim`, `Monitor` блокируются в ядре
(`WaitOnAddress`/`WakeByAddressAll`; приложениям — службы в хвосте таблицы),
а не опрашивают флаг через `Sleep(1)`. Ноутбук: 0.3 мкс на задачу на тёплом
пуле (было 307 мкс при 100 Гц); первые задачи приложения — ~1.5–2 мс на старт
пула, причина не найдена. Очереди продолжений нет: `await` незавершённой задачи
занимает поток пула.

**Ограничения по замыслу:**

- продолжение исполняется на потоке, **завершившем ожидание**; контекст
  синхронизации не захватывается. Коду, рассчитывающему вернуться в свой
  поток, этого недостаточно;
- `ThreadPool.QueueUserWorkItem` — поверх `Task.Run` (step224).

**Две ловушки, стоившие отладки.** Построитель и машина состояний — **структуры**,
и компилятор копирует их свободно: возобновление копии теряет всё после первого
ожидания, а ленивое создание задачи даёт **две** задачи (ждём одну, завершается
другая). Всё, что обязано пережить копирование, держим за одной ссылкой, а
машину упаковываем один раз при первой приостановке. Вторая — делегат на
интерфейсный метод, см. выше.

Отдельно стоит записать, почему фронт так долго считался закрытым: он был не
сломан, а **заслонён**. Без `Task` асинхронный метод падал на типе возврата
раньше, чем включался переписыватель, поэтому список недостающего не был виден
никогда. Появился `Task` — и компилятор назвал требования сам, по одному.

### 🟡 `ConcurrentDictionary<TKey, TValue>` — порт BCL, с вырезами

`std-no-runtime/Bcl/ConcurrentDictionary.cs`, порт dotnet/runtime v10.0.8; оба
яруса собирают. Проверки — `CheckConcurrentDictionary` в `AotTests` (11). Вместе с
ним добавлены `System.Threading.Volatile` (порт CoreLib), `KeyNotFoundException`,
`Monitor.IsEntered`, `Environment.ProcessorCount` (= 1), `Array.MaxLength`,
`ReadOnlyCollection<T>.Empty`, `MemoryExtensions.ContainsAnyExcept/IndexOfAnyExcept`,
`HashHelpers.FastMod`.

Вырезано (список — в шапке файла):

- нет неуниверсального `IDictionary` (вместо него объявлен `ICollection`),
  `AlternateLookup`, ограничения `allows ref struct` у перегрузок с `TArg`;
- нет `NonRandomizedStringEqualityComparer` — строковые ключи хешируются
  переданным компаратором, перехеширования при коллизиях нет;
- полоса блокировок не растёт (`MaxLockNumber` = 1). Причина была в
  `Monitor`: до step211 записи его таблицы на 64 объекта не освобождались, и
  около 60 словарей за жизнь процесса её исчерпывали. С step211 запись
  возвращается, когда объект никто не держит и не ждёт, и 64 — предел
  одновременно взятых замков; полосу можно поднимать.

### 🟡 Ожидание и потоки: `Monitor.Wait`/`Pulse`, `SemaphoreSlim`, `BlockingCollection`, `Thread.Start` (step223)

Пришли с SharpCompress (пул потоков Zstd); оба яруса собирают, прогоном
проверены только в приложении (COMPRESSTEST).

- `Monitor.Wait`/`Pulse`/`PulseAll` — счётчик импульсов на слоте замка: `Wait`
  читает его под замком, отдаёт замок целиком и ждёт смены слова
  (`WaitOnAddress`). **`Pulse` будит всех ждущих**, а не одного — очереди нет;
  код BCL перепроверяет условие в цикле, лишнее пробуждение стоит оборота.
  Таймауты — по миллисекунде за оборот, как у `ManualResetEventSlim`.
- `SemaphoreSlim`, `ConcurrentQueue<T>`, `BlockingCollection<T>`,
  `LazyInitializer` — BCL 8 целиком; проверка STA в `BlockingCollection`
  вырезана (апартаментов нет).
- `WaitHandle`, `EventWaitHandle`, `ManualResetEvent`, `AutoResetEvent` — над
  словом, не над ручкой ОС: нет `Handle`/`SafeWaitHandle`, именованных событий,
  `SignalAndWait`. `WaitAny`/`WaitAll` по нескольким ручкам **опрашивают раз в
  миллисекунду**. `CancellationToken.WaitHandle` и `Task` как `IAsyncResult` —
  на них.
- `Thread(ThreadStart)`/`Start`/`Join` — через `ThreadBackend.Spawn`, ту же
  дверь, что `Task.Run`. Id поток узнаёт при старте.
- `Environment.TickCount`/`TickCount64` — HPET в ядре, счётчик `Stopwatch` в
  приложении; ноль без HPET.
- `Task.ConfigureAwait(ConfigureAwaitOptions)` — `SuppressThrowing`,
  `ForceYielding`; контекста для захвата нет.

---

## 6. Exceptions

### ✅ `try` / `catch` / `finally` / `when`-фильтр / `throw` — работают

Полный конвейер закрыт в step90 (Phase D; C++ catch по FH3 — только с step172, §15): personality-функции FH3/FH4,
раскрутка по `.pdata`/`.xdata`, funclet-и, фильтры, аппаратный сбой →
управляемое исключение (`#PF` → `NullReferenceException`, `#DE` →
`DivideByZeroException`), `Exception.StackTrace` через обход `.pdata`.

Исключение из `catch`-фанклета (прямо или из вызова в нём) с step213 идёт к
обработчикам снаружи и не ловится своим же `catch`; `try` внутри `catch`
ловит своё (`DispatchEx.AdoptRunningFunclet`, проверки в AOTTESTS). До
step213 — переполнение стека, на втором круге `#DF`.

Практическое следствие для портов из BCL: **бросать по-настоящему**.
`ArgumentException`, `InvalidOperationException` и прочие пишутся как в
оригинале, а не подменяются на `Panic.Fail`. Halt остаётся только для
невосстановимых путей самого ядра.

### ⚠️ `ThrowHelpers` в приложениях — всё ещё заглушка

В `apps_native/sdk/MinimalRuntime.cs` `Internal.Runtime.CompilerHelpers.ThrowHelpers`
остаётся halt-only копией: сгенерированный ILC-ом бросок при выходе за границы
массива или переполнении **в приложении** даёт остановку, а не исключение.
Явный `throw` в коде приложения при этом работает — конвейер общий с ядром
(step139/140: приложения одалживают рантайм ядра через таблицу служб).

---

## 7. Equality / Hashing

### ✅ `EqualityComparer<T>.Default` работает для value-типов через IEquatable<T>

`DefaultComparer<T>.Equals(x, y)` сначала пробует `x is IEquatable<T> eq ? eq.Equals(y)`. Для value-типов boxing x происходит один раз (для iface-cast), но сам compare идёт через типизированный `Equals(T)` без boxing обоих операндов. Для reference-типов, не реализующих `IEquatable<T>`, fallback на `Object.Equals` (reference-equality по умолчанию; override на пользовательском классе для value-equality).

Наши примитивы (Int32/UInt32/Int64/UInt64/Byte/SByte/Int16/UInt16/Boolean/Char) реализуют `IEquatable<T>` + перегружают `Equals(object)`/`GetHashCode` — паттерн из NativeAOT Runtime.Base's Primitives.cs с recursive `private T _value;` field.

Что **не** покрыто:
- `Single`, `Double` — нет IEquatable. Floating-point equality редко нужен как ключ Dictionary.
- `IntPtr`, `UIntPtr` — нет IEquatable.

Добавить по потребности.

---

## 8. Прочие известные рабочие паттерны

Подтверждено через probe, работает "как в обычном C#":

| Паттерн | Комментарий |
|---|---|
| `virtual`/`abstract` dispatch | Без ограничений |
| Interfaces | Дженерик интерфейсы тоже работают |
| Generic methods и classes | `new T[n]`, `Box<T>.Value` и т.д. |
| `is`/`as` | Для reference-типов |
| Boxing/unboxing | `object o = 5; int x = (int)o` |
| `Array.Length` | После того как добавили `public readonly int Length` в `System.Array` |
| `enum` + bit flags | Включая `[Flags]` |
| `checked { ... }` arithmetic | Работает (overflow throw идёт через ThrowHelpers, т.е. halt) |
| `foreach` через struct Enumerator | Duck-typing, без IEnumerator boxing |
| `foreach` через `IEnumerable<T>` | Interface dispatch работает — ключевой тест для LINQ-compat |
| `fixed (T* p = &x)` на примитивах/strings | Работает в unsafe |
| `stackalloc T[n]` для unmanaged T | Работает |
| Zero-init on allocation | **Починили** в `GcHeap.AllocateRaw` (step 31). До этого был silent bug |
| `new string(char[])` / `(char[], int, int)` | Работает (step 133). Были placeholder-ctor'ы без парного `Ctor`-метода → ILC codegen падал `Expected method 'Ctor' not found on type 'string'`. Добавлены `String.Ctor(char[])` / `Ctor(char[],int,int)` (FastAllocateString + fixed-fill), куда ILC редиректит `newobj`. Первый потребитель — `System.Text.Encoding` |
| `String.Trim/TrimStart/TrimEnd(char)` + `params char[]` | Работает (step 133). Раньше был только parameterless overload |
| `System.Text.Encoding` | 🟡 **BCL 8 целиком** (step226, v8.0.27, оба яруса): `Encoding`, `UTF8`/`ASCII`/`Latin1`/`Unicode`/`UTF32`/`UTF7`, `Encoder`/`Decoder` с состоянием, fallback-классы (замена, исключение, best-fit Latin1), `EncodingProvider`/`RegisterProvider`, `GetEncoding` по номеру и имени, `GetEncodings`, `TranscodingStream`, векторный `Ascii.Utility`/`Utf8Utility`. До step226 — своя частичная иерархия (step133). Не порт: публичные `Ascii.Equals/ToUpper/ToLower/Trim` — нужна обобщённая математика (`INumberBase<T>`), её в std нет; остался прежний частичный `Ascii` (`IsValid`, `To*InPlace`). Сериализация вырезана. Ядро прогоном: `Encoding.UTF8` и т. п. — после Phase 2 (GC-статики) |
| Кодовые страницы | 🟡 step226: `System.Text.Encoding.CodePages` v8.0.27, приложения, строкой `std-no-runtime/Text/CodePages/CodePages.props` (её тянет `SharpCompress.props`): все страницы .NET — Windows-125x, DOS, ISO-8859, KOI8, Shift-JIS, GB18030, EUC, ISO-2022, ISCII; `codepages.nlp` 612 КБ ресурсом. Свои копии `DecoderNLS`/`EncoderNLS`/`EncodingTable` переименованы (в апстриме — отдельная сборка), `ReaderWriterLockSlim` заменён одним `Monitor` (нет `[ThreadStatic]`). Подробно — `std-no-runtime/Text/CodePages/README.md` |
| Ресурсы сборки (`Assembly.GetManifestResourceStream`) | ✅ **Починили** (step226): с step212 считались рабочими через секции ReadyToRun 324/325, но ILC кладёт манифест-ресурсы только модулям с метаданными отражения (`ResourceDataNode` → `GetCompilationModulesWithMetadata`), а у приложений их нет — в образе не было ни одного (данные Intl у Okojo, `codepages.nlp`). Теперь `std-no-runtime/ManifestResources.targets` превращает каждый `EmbeddedResource` в данные образа (`ReadOnlySpan<byte>` за `new byte[] {…}`), поток — `UnmanagedMemoryStream` поверх них, как у BCL. Пометка одного типа метаданными через rd.xml ресурсы не вернула (проверено сборкой) |
| `System.Numerics.Vector<T>` | ✅ step226: BCL 8 целиком; `Vector2`/`Vector4`/`Plane`/`Quaternion` нет (преобразования с ними — под `SHARPOS_NUMERICS_VECTORS`) |
| `Marshal`, `SafeBuffer`, `UnmanagedMemoryStream` | 🟡 step226: из `Marshal` — только `AllocHGlobal`/`FreeHGlobal`/`ReAllocHGlobal`/`*CoTaskMem` (тела BCL для Unix, поверх `NativeMemory` — память в управляемой куче); `SafeBuffer`, `SafeHandleZeroOrMinusOneIsInvalid`, `UnmanagedMemoryStream` — BCL 8 |
| `Object.MemberwiseClone` | ✅ step226: есть (до этого не было вовсе; порты звали `SharpOS.Std.ObjectCloning`) |
| `Dictionary<K,V>` порядок перечисления | Порядок **вставки**, как в BCL (step 164). До этого хранилищем был `LowLevelDictionary` — цепочки в корзинах, перечисление в порядке хеша; `TreeView` из Terminal.Gui рисует корневые узлы в порядке перечислителя, и отсортированный список выходил перемешанным. Порт хранилища из dotnet/runtime v8.0: корзины индексов над плотным массивом записей, знаковое кодирование free-list, пересборка цепочек при росте (`Bcl/Dictionary.Storage.cs`) |
| `System.Runtime.Intrinsics.Vector128/256` | **Работает** (step 165; с релиза 0.1 — всё семейство `Scalar`, `Vector64/128/256/512` из CoreLib v8.0 целиком, кроме преобразований в `System.Numerics.Vector<T>/Vector2–4/Plane/Quaternion`, которых в std нет). Порт из dotnet/runtime v8.0 в наш std; ILC узнаёт интринсики **по пространству имён и имени типа**, поэтому это единственное место, где правило именования уступает — имя и есть механизм. Три условия, каждое стоило прогона: `[Intrinsic]` обязан висеть и на ТИПЕ (иначе структура раскладывается как два `ulong`), сигнатуры обязаны совпадать с оригиналом дословно (перегрузка под `ushort` там, где в CoreLib `Equals<T>`, никогда не станет инструкцией), и ILC подменяет каждый член отдельно (операторы `-`/`~` без атрибута остались managed). Запасные пути сравнений/вычитания ОТКАЗЫВАЮТ, а не считают: не зная знаковости элемента, они бы гадали. `Vector256.IsHardwareAccelerated` = false — AVX не в целевом наборе ILC. Состояние AVX с step199 сохраняется прерываниями (XSAVE, на процессорах с AVX), так что включить целевой набор можно; кооперативное переключение — FXSAVE, чего по Win64 ABI достаточно |
| `System.Runtime.Intrinsics.X86` (`Sse`…`Sse42`, `Aes`, `Pclmulqdq`, `Popcnt`, `Lzcnt`, `Bmi1/2`, `Avx`, `Avx2`, `Fma`, `X86Serialize`, `AvxVnni`) | ✅ (релиз 0.1). CoreLib v8.0 как есть — под ILC 8. Без набора инструкций ILC берёт SSE2 и «оптимистичные» SSE3–4.2, AES, PCLMULQDQ, POPCNT, LZCNT, MOVBE, SERIALIZE: их `IsSupported` читает `g_cpuFeatures` при выполнении. Флаги считает ядро (порт `minipal_getcpufeatures`, `HardwareIntrinsicFlags`), отдаёт `AppServiceTable.IntrinsicFlags`; приложение пишет их в свой `g_cpuFeatures` (`[CoffDataSymbol]`, `/EXPORT:…,DATA`, поиск по таблице экспорта своего образа). AVX/AVX2/FMA ILC держит за `false` (не оптимистичны). AVX-512 нет: XCR0 ядра — x87/SSE/AVX. Arm и Wasm — как BCL собирает их под x64: `PlatformNotSupported`. `X86Base.CpuId` в ядре — через `X64Asm.Cpuid`, в приложении — `PlatformNotSupportedException` |
| `System.IO.Hashing` | 🟡 (релиз 0.1). BCL v8.0 как есть, с векторным путём: CRC32/CRC64 — PCLMULQDQ, где он есть, иначе таблица; xxHash32/64/3/128 (с `HashToUInt128`/`GetCurrentHashAsUInt128` — `UInt128` в std с обновления Okojo). `AppendAsync` — через `Stream.CopyToAsync` |
| Сжатие: `System.IO.Compression` и SharpCompress | 🟡 (релиз 0.1, ярус приложений, `vendor/SharpCompress/SharpCompress.props`). `DeflateStream`/`GZipStream`/`ZLibStream`/`ZipArchive`/`ZipFile` — BCL 8 как есть, нативный zlib заменён управляемым zlib SharpCompress на уровне `Interop.ZLib` (семь функций; gzip-обёртка и `Z_BUF_ERROR` — свои). SharpCompress 0.50.7 целиком: zip, 7z, rar, tar.*, gzip, bzip2, xz, zstd, шифрованные zip (WinZip AES), 7z (AES), RAR5. Вырезы — в `PROVENANCE.md`: кодовые страницы имён (тома многотомных архивов вернулись с Regex, step225), `File.OpenHandle`. Исправлена ошибка апстрима: `DeflateStream` с `leaveOpen: true` не писал ничего (с 0.45.0). COMPRESSTEST 44/44 |
| Криптография | 🟡 (релиз 0.1). `HashAlgorithm`, `SHA1/256/384/512`, `HMAC*`, `IncrementalHash`, `Rfc2898DeriveBytes`/PBKDF2, `Aes`, `CryptoStream` — BCL 8, управляемые пути сборки для браузера; SHA-256 — своя реализация std (общая с мостом CoreCLR); AES — `RijndaelManagedTransform` из .NET Framework (referencesource), **табличный, не постоянного времени**. MD5, SHA-3, их HMAC — `PlatformNotSupportedException`, как у BCL без поставщика; `Create(string)` через `CryptoConfig` — тоже. Асимметричной криптографии нет |
| `GCHandle`, `SafeHandle`, `NativeMemory` | 🟡 (step223). `GCHandle` — своя таблица (массив из статика — корень обоих сборщиков); **слабые ручки держат объект сильно**, как `WeakReference<T>`. `SafeHandle` — BCL 8; **финализаторы не исполняются**, без `Dispose` ручка не освобождается. `NativeMemory` — массивы управляемой кучи, удерживаемые таблицей до `Free` (сборщики не двигают объекты); выравнивание 16, считается в пределах кучи |
| `[UnmanagedFunctionPointer]`, маршалинг делегатов | 🔴 Атрибута нет намеренно: с ним ILC строит заглушки маршалинга, которым нужен `InteropHelpers` NativeAOT (не портирован), и падает. Без атрибута код, которому маршалинг нужен, не собирается — ошибка видна сразу |
| `AsyncStateMachineAttribute`, `IteratorStateMachineAttribute` | ✅ step223. Roslyn ставит их, только если типы есть; без них анализ потоков данных ILC (`CompilerGeneratedState`) не находил метод-владелец машины состояний и падал `KeyNotFoundException` на обобщённом async-методе с замыканием |
| `System.Formats.Tar` | 🟡 (релиз 0.1, ярус приложений). BCL v8.0: `TarReader`/`TarWriter` (V7, Ustar, Pax, Gnu), `TarFile.CreateFromDirectory`/`ExtractToDirectory`, синхронно и асинхронно. Проверено против архивов GNU tar 1.35 (форматы gnu и pax, путь длиннее 100 байт). Вырезы: `ParseOctal` без `INumber<T>` (только `uint`/`ulong`); обход каталога — `Directory.GetFileSystemEntries` вместо `FileSystemEnumerable`; жёсткая ссылка при распаковке — копия цели (у FAT ссылок нет); исправления распаковки символических ссылок из 8.0.28–8.0.32 не взяты — на FAT ссылку не создать, побег из каталога через неё невозможен (step256). Права Unix не сохраняются (FAT), время — до двух секунд |
| `ArrayPool<T>` | **Пулит** (step208): порт BCL, `Shared` — `ConfigurableArrayPool` (корзины под `lock`), а не `TlsOverPerCoreLockedStacksArrayPool` (его кэш на `[ThreadStatic]`, работающем с step209; порт не сделан). До step208 не хранил ничего, и `BinaryWriter` над `MemoryStream` шёл в 10–20 раз медленнее хоста. Массив из `Rent` — с прежним содержимым, как в BCL |
| `typeof(T)` / `System.Type` | **Работает в приложениях с step175, в ядре нет.** Тип — это указатель на MethodTable, `==` сравнивает указатели; два объекта, описывающих один тип, равны, не будучи одним объектом — на этом держится равенство `record`. Нужны три вещи разом: `Type.GetTypeFromHandle` (`apps_native/sdk/MinimalRuntime.cs`), `Internal.Runtime.CompilerHelpers.LdTokenHelpers` (ILC ищет по имени в системном модуле) и `IsExternalInit` (без него не компилируется ни один `init`-аксессор, а значит и ни одна запись). Отражения нет и не будет без метаданных: ни `Name`, ни членов, ни `Type.GetType(string)`. В ядре `Type` остался пустой заглушкой — `typeof` там не используется |
| `record` / `init`-аксессоры | **Работают в приложениях с step175.** Следствие строки выше: компилятор генерирует `EqualityContract => typeof(X)` и сравнение типов. До step175 попытка собрать любую запись давала `CS0656 GetTypeFromHandle`/`op_Equality`, а `init` — `CS0518 IsExternalInit`. Первый потребитель — `vendor/ShellSyntaxTree`, построенный на записях целиком |
| `Enum.IsDefined(Type, object)` | **Заглушка: всегда `true`** (`apps_native/sdk/MinimalRuntime.cs`, step175). Правдивый ответ требует списка объявленных значений, то есть метаданных перечисления, которых ILC нам не эмиттит. Из трёх способов быть неправым выбран наименее плохой: бросок уронил бы каждого вызывающего, `false` отверг бы корректные данные, `true` верен для любого значения, которое программа сама же и построила. Неверен для значения, подделанного приведением или прочитанного извне — и этого не заметит |
| `ConditionalWeakTable<K,V>` | **Partial: ссылки сильные, не слабые** (`std/.../Runtime/ConditionalWeakTable.cs`). Слабых дескрипторов нет ни у одного из сборщиков, поэтому запись живёт, пока жива таблица, — ключ не освобождается. Поиск по тождеству ссылки, как и положено: хеш — адрес объекта (законно, никто не двигает объекты), потому что `Dictionary` по умолчанию звал бы `Equals` записи, и два разных, но равных узла слились бы в один. Годится для побочных данных на короткоживущих объектах (разбор одной команды); для долгоживущих или многочисленных — течь. Настоящее лечение — слабые дескрипторы в сборщике. Первый потребитель — `vendor/ShellSyntaxTree` |
| `Span<T>.ToString()` / `ReadOnlySpan<T>.ToString()` | **Починили** (step 165). Возвращал `null`, что ломает контракт `object` и читается потребителем как «значения не было» — так терялось имя приложения из разобранного манифеста. Для символов возвращает содержимое; тип элемента различается по РАЗМЕРУ, потому что `typeof` в std не используется нигде (спан `ushort` поэтому отрисуется текстом) |
| `char.IsBetween` / `IsAscii*` (.NET 7 API) | Работает (step 165): `IsBetween`, `IsAsciiDigit`, `IsAsciiLetter`, `IsAsciiLetterOrDigit`, `IsAsciiHexDigit`, `IsAscii` |
| `IsExternalInit`, `SkipLocalsInitAttribute` | Работают (step 165). Типы-маркеры, реализовывать нечего — под каноническими именами без оговорок |
| Исполнение KQL | 🟡 (step200, `vendor/BabyKusto`, MIT, поверх `vendor/KustoLanguage`). KQLTEST (половина движка, до релиза 0.1 — KQLBABY) 6/6: where/project/take, summarize by, sort, extend, contains, print. Глагол конвейера `KQL 'запрос'` (`apps_native/KqlApp`): сообщения входа — таблица `Input`, читается по мере прихода (step201): `where` отвечает сразу, `sort`/`summarize` ждут конца, `take` прекращает чтение; запрос из одних `where`/`take`/`sort` пересылает исходные блоки входа (без копии, тип входа); над Expando и `extend` — столбцы-числа, bool и строки пишутся в само сообщение (`ExpandoEdits`), блок идёт дальше; над классом (step204–205) `extend` существующих полей — числа, bool, `DateTime`, `TimeSpan` на месте, строка — новой записью в хвост блока, тот же тип и адрес; хвост `project`/`project-away`/`project-rename` по именам над Expando — правки самого блока, порядок ключей прежний; над классом (step228) `project`/`-keep`/`-away`/`-rename`/`-reorder` в конце, после `where`/`take`/`sort`: колонка — поле-запись входа (объект, массив), под своим или новым именем, берётся графом из блока (`ExpandoEdits.CopyOut`/`SetGraph`, ссылки пересчитаны), своего типа; одна такая колонка — сообщение и есть эта запись, иначе Expando с записями внутри (описание — каталог KQL и схема входа, `RegionSchema.Merge`). Иной результат — Expando, вложенные записи в нём — через `JsonNode`, тоже Expando: `project` после `summarize`/`extend`, `extend` с `dynamic` над Expando, одна колонка-запись над Expando. Схема (step205) — из объявления писателя (служба `PipeWaitSchema`), запрос связывается до первого сообщения, ошибка связывания — код 2 и на пустом входе; над Expando таблица открытая: каждое названное в запросе имя — свой столбец `dynamic`, значение из сообщения, своего рода, null где ключа нет. Ошибка посреди потока обрывает выход. Столбцы — поля типа; вложенные объекты, массивы и Expando — `dynamic` через `JsonNode`: поля, сравнения и арифметика с числом, строкой, bool и `dynamic` (вырез BabyKusto, типы — как связывает Kusto.Language), `tostring`/`tolong` (через текст узла). Ошибки запроса с позицией. PROCTEST 18 (10/10), 19 (8/8), KQLTEST 9/9. Вырезы BabyKusto: `isnull(dynamic)`, `isnotnull` (step205). `matches regex` и `extract()` вернулись с Regex (step225). Вырезано: `url_decode`/`url_encode_component` (нет `System.Uri`). `dynamic` переводится в `JsonNode` на каждое сообщение |
| Разбор XML | **Работает** (step 165, `vendor/TurboXml`, BSD-2-Clause; с step225 — в std обоих ярусов через `TurboXml.props`, проверка в AOTTESTS). `XmlReader`/`XmlWriter`/`XDocument` нет — порт `System.Xml` по первому потребителю. SAX: обработчик — структура, значения приходят спанами, аллокаций нет. Правок в библиотеку 176 строк, из них 145 — изъятия (потоковые перегрузки, тела методов по умолчанию); вырезов SIMD ноль. Потребитель — чтение манифеста приложения из `RT_MANIFEST` |
| `System.Xml` — `XmlReader` | 🟡 (step231, приложения; строкой `std-no-runtime/Xml/Xml.props`). Читатель форка .NET 10: `XmlReader.Create`, `XmlTextReader`, `XmlReaderSettings`, `NameTable`, `XmlNamespaceManager`, `XmlConvert`, `XmlException` с позицией, `ReadContentAs*`, `ReadSubtree`. Исправления читателя из 10.0.9–10.0.16 взяты (step256). XMLTEST 23 проверки. Вырезано: DTD (`DtdProcessing.Parse` — `NotSupportedException`; `Prohibit` по умолчанию и `Ignore` — как upstream), валидация (DTD/XSD, `SchemaInfo`), `ReadInnerXml`/`ReadOuterXml` (нужен `XmlWriter` — не портирован), асинхронные методы, бинарный XML, `XmlUrlResolver` (резолвер — файловый); `ReadContentAs(Type)` — через `XmlConvert` (примитивы, даты, `Guid`, base64). Нет `XmlWriter`, `XmlDocument`, `XDocument`, XPath, XSLT. Подробно — `std-no-runtime/Xml/README.md` |
| System.Text.Json | 🟡 (step224, приложения; строкой `std-no-runtime/Text/Json/Json.props` в csproj). STJ форка .NET 10 **целиком**, с `System.Text.Encodings.Web` и `System.IO.Pipelines`; до step224 — вырезка ридера/писателя в `vendor/SystemTextJson`. JSONTEST 72/72 под QEMU: ридер кусками, писатель, `JsonDocument`, `JsonNode`, `JsonSerializer` туда и обратно. **`JsonSerializer` — только через генератор источников**: метаданных отражения нет, контракт типа даёт `JsonSerializerContext` (`[JsonSerializable]`), как в upstream при выключенном `IsReflectionEnabledByDefault`. Без контекста — только типы со встроенным конвертером значения (числа, строки, даты, `Guid`, `JsonElement`, `JsonNode`); остальное — `NotSupportedException` с подсказкой. Генератор — из пакета .NET 10 под SDK, версии библиотеки (step252, `std-no-runtime/Libraries/PackGenerators.props`): он знает атрибуты членов по сборке с именем `System.Text.Json`, а библиотека с этого шага и есть такая сборка (`std-no-runtime/Libraries/System.Text.Json`); пока STJ компилировался в приложение, нужна была копия генератора форка. Перечисления — числами по умолчанию, как в upstream; имена перечислений есть с step252, `JsonStringEnumConverter` прогоном не проверен. Вырезано: `Int128`/`UInt128`, F#-типы, `Vector<T>`-цикл в Encodings.Web, пулящий построитель async в Pipelines. Подробно — `std-no-runtime/Text/Json/README.md` |
| `System.Text.RegularExpressions` | 🟡 (step225, приложения; строкой `std-no-runtime/Text/RegularExpressions/Regex.props`, её же тянут `Json.props` и `SharpCompress.props`). Библиотека форка .NET 10 **целиком**: интерпретатор, NonBacktracking, `[GeneratedRegex]` — генератор из пакета .NET 10 под SDK, версии библиотеки (step252, `std-no-runtime/Libraries/PackGenerators.props`; пакет net8.0 не знает частичных свойств; до step252 — копия генератора форка). С step252 библиотека — своя сборка (`std-no-runtime/Libraries/System.Text.RegularExpressions`). `RegexOptions.Compiled` идёт интерпретатором — `RuntimeFeature.IsDynamicCodeCompiled` = false, как у NativeAOT. Вырезано: компиляторы (Reflection.Emit), `CompileToAssembly`, сериализация, `IEnumerator<ValueMatch>` у `ValueMatchEnumerator` (ref struct как аргумент типа требует `allows ref struct`, ILC 8 не умеет). `SearchValues<string>` под неё — Aho-Corasick, Rabin-Karp и запасные; векторные Teddy/ThreeChars вырезаны (нужны `Vector512`, `PackedSpanHelpers`), результат тот же. `IgnoreCase` — по инвариантной культуре (`Ordinal`, `InvariantModeCasing`). Проверка — `apps_native/RegexTest` (три движка). Подробно — `std-no-runtime/Text/RegularExpressions/README.md` |
| `Array.Empty<T>()` | ✅ **Починили** (step225): возвращал новый массив на каждый вызов; BCL отдаёт один на тип, и чужой код сравнивает по ссылке (Aho-Corasick `SearchValues<string>` падал `InvalidCastException`). В приложениях теперь `EmptyArray<T>.Value`, как в BCL (ILC предвычисляет); в ядре — по-прежнему новый массив: его GC-статики появляются с Phase 2, а std исполняется раньше (ярусная пара `Runtime/Array.Empty.*`). Флаг готовности не годится: изменяемая статика лишает предвычисления все `static readonly … = Array.Empty<…>()`, и их конструкторы идут до кучи |
| `Environment.TickCount64` в приложениях | ✅ **Починили** (step225): был нулём, пока приложение не звало `TaskBackendInstaller.Install()` — таймаут Regex не наступал. Часы ставит `AppRuntime.Initialize` |
| Формы `System.Reflection` | 🟡 **Без метаданных** (step224, `Runtime/Reflection.Members.cs`, `Type.Reflection.cs`). `MemberInfo`/`PropertyInfo`/`FieldInfo`/`MethodInfo`/`ConstructorInfo`/`ParameterInfo`, `BindingFlags`, `CustomAttributeExtensions` — чтобы BCL-код с отражением **собирался**. Отвечает правду только то, что есть в MethodTable: `IsClass`/`IsValueType`/`IsAbstract`/`IsSealed`, `IsConstructedGenericType`, `GetInterfaces` (карта интерфейсов). Поиск членов — `null`, множественные — пустые массивы, атрибуты — пусто, `Type.GetType(string)` — `null`, `MakeGenericType` — `NotSupportedException`. `Activator.CreateInstance(Type)` — значимый тип нулями; ссылочный — `NotSupportedException` |
| Имена перечислений: `ToString`, `Format`, `GetName(s)`, `GetValues`, `Parse`, `IsDefined` | 🟡 step252: из метаданных образа, как в стоке — ILC пишет их, потому что CoreLib теперь отдельная сборка `System.Private.CoreLib`; `ImageMetadata` находит определение типа по MethodTable (`TypeMap` 301, `CommonFixupsTable` 308, `EmbeddedMetadata` 313; читатель — стоковый `Internal.Metadata.NativeFormat`), поля — как стоковый `NativeFormatEnumInfo`. Перечисления любые, приватные вложенные тоже. `ToString` — `G`/`D`/`X`/`F` с разбором `[Flags]` по BCL 8; `Parse` — число или имена через запятую, `ignoreCase`. Оговорки: `GetValues(Type)` — `object[]` упакованных значений (нет `Array.CreateInstance`); перечисление, вложенное в обобщённый тип, — числом (сток читает его через определение); у `Enum` нет `IFormattable`. `Type.GetTypeCode(enum)` — код нижележащего типа; `Convert.ChangeType` в перечисление — `InvalidCastException` |
| `ExecutionContext`, `ThreadPool.QueueUserWorkItem` | 🟡 step224: `ExecutionContext.Capture`/`Run`/`SuppressFlow` есть, но **ничего не течёт** — `AsyncLocal` нет, захватывать нечего. `QueueUserWorkItem` — поверх `Task.Run` |
| `System.Math` / `MathF` | **Работает, правильно округлено** (step198). Переходы на SharpLibm (сабмодуль `SharpLibm/`, MIT): CORE-MATH через CoreMathSharp с ≈80 исправленными ошибками порта. Проверка — репозиторий SharpLibm-tests: double бит в бит с MPFR на ≈30 млн худших случаев CORE-MATH, float — со всеми 2³² входами C CORE-MATH; точные операции бит в бит с libc-test. `Math.Round` — roundeven, как BCL; `%` для double/float — `fmod`. Флагов исключений, режимов округления и errno нет (CLI фиксирует к ближайшему; для C-вызывающих через экспорты — дальнейшая задача). `LibmPatcher` при SSE4.1 переписывает floor/ceil/trunc/rint/nearbyint на `roundsd`, при FMA3 и AVX-состоянии в XCR0 (step199) — `fma`/`fmaf` на `vfmadd`. Сверх `Math`: функции Бесселя, `erfinv`/`erfcinv`, `compoundn` (step199; не правильно округлены, границы в ulp — README SharpLibm) |
| Даты и время | 🟡 **Порт BCL** (step212): `DateTime`, `DateTimeOffset`, `TimeSpan`, `DateOnly`, `TimeOnly`, `DateTimeFormat`/`DateTimeParse` (все стандартные и пользовательские форматы), `DateTimeFormatInfo` с данными инвариантной культуры, `GregorianCalendar`, `ISOWeek`. `TimeZoneInfo` — режим `Invariant` BCL: системный пояс один, UTC (`Local` = UTC, а с `TZ=+03:00` в окружении — фиксированный сдвиг без летнего времени, step216; «Etc/UTC», «UCT», «Zulu» — синонимы), остальные id — `TimeZoneNotFoundException`; `CreateCustomTimeZone` и правила перехода работают. Вид по умолчанию — как в .NET: `ToString()` → `10/26/2026 14:05:09`, `"o"` у `Kind=Local` с `+00:00`. `MinValue`/`MaxValue`/`UnixEpoch`/`TimeSpan.Zero` — свойства, не статические поля: ядро строит даты до Phase 2. Форматирование и разбор поднимают статики — до Phase 2 только `new DateTime(...)` и `UtcNow` |
| `System.Uri` | 🟡 **Порт System.Private.Uri** (.NET 10, step212) с тем, что он тянет: `SearchValues` (байты и символы; скалярные запасные реализации BCL, без векторных; без `SearchValues<string>`), `IdnMapping` (управляемая ветка инвариантного режима, без nameprep), `Hashtable`, `Ascii` (семейство `IsValid`), `Interlocked.And/Or`. std — Unix-платформа (`OperatingSystem.IsWindows()` = false): `/home/x` — неявный file-URI, `file:///C:/x`.`LocalPath` = `C:/x`. Прогоном не проверен |
| `RandomNumberGenerator` | 🟡 **Порт BCL поверх RDRAND** (step212). Ядро: `OS/src/Hal/HardwareRandom.cs` — CPUID.1:ECX[30], заготовка `rdrand` в буфере `X64Asm` (0x560), до 10 повторов на слово при CF=0; ставится в `BootSequence` рядом с часами. Приложения: служба `RandomFillAddress` в конце таблицы (ABI не меняется), `AppRuntime` подключает её в `SystemRandom`. Без RDRAND — `CryptographicException`: предсказуемые байты под криптографическим именем хуже отказа. `run_build` — `-cpu qemu64,+nx,+rdrand` (голый qemu64 инструкцию не объявляет). AOTTESTS: две проверки (два набора различны и не нулевые; `GetInt32` в диапазоне). `Random`, `Guid.NewGuid` и соль хешей по-прежнему засеваются не от него |
| Продолжения `Task` | 🟡 step212: `ContinueWith` (все перегрузки с `Action`/`Func`, state, `TaskContinuationOptions`), `WhenAny`, `WhenAll`, `WaitAsync`, `TaskCompletionSource(state, options)`, `AsyncState`. Список действий у задачи, их запускает `Complete`: `ExecuteSynchronously` — на завершившем потоке, остальное — на пуле, `RunContinuationsAsynchronously` — всегда на пул. Замок списка — futex-слово, без статического конструктора (Task живёт с ранней загрузки). `TaskScheduler` — только `Default`/`Current` (пул), свой не подключить. Одно исключение вместо `AggregateException`. Продолжение на `Task.Delay` ждёт на потоке пула (эта задача завершается ожиданием). `await` по-прежнему ждёт на пуле, продолжения не использует |
| `System.Array` как необобщённая коллекция | ✅ step212 (step230: и на самом `T[]` через интерфейс — `Array<T>` перечисляет `ICollection`/`IList`, см. §массивы): `ICloneable`, `IList`/`ICollection`/`IEnumerable` как в BCL, `SetValue` (ссылка — с проверкой типа элемента; значимый тип — только упаковка ровно этого типа, без расширения примитивов), `Array.IndexOf(Array, object)`, `Clone`, `Fill`, `Clear(Array)`, `Copy` с `long`; `IndexOf<T>` без ограничения `IEquatable<T>` (через `EqualityComparer<T>.Default`). Повод: C# 14 строит для `[x]` с типом `IEnumerable<T>`/`IReadOnlyList<T>` свой список, который отдаёт массив как `ICollection`; без этого интерфейса у `Array` компилятор **падал** (`Unexpected value 'NoConversion'`) вместо ошибки. Там же `ReadOnlySpan<T>.CastUp` — им C# 14 выражает ковариантные преобразования спанов |
| Ресурсы образа | ✅ step212: `Assembly.GetManifestResourceNames`/`GetManifestResourceStream` — ILC кладёт ресурсы сборки в секции ReadyToRun 324/325 (индекс и данные), std читает их по `GenericVirtualMethods.Rtr`; `Type.Assembly` — одна сборка на образ. Поток — `MemoryStream` над копией. В ядре ресурсов нет (Rtr = null) |
| Текст: нормализация, текстовые элементы, регионы | ✅ step212: `string.Normalize`/`IsNormalized` — как BCL в инвариантном режиме (строка без изменений, проверка формы); `StringInfo`/`TextElementEnumerator` — графемы по UAX#29 через порт `TextSegmentationUtility`; `RegionInfo` — инвариантный режим: по имени регион не находится (`ArgumentException`), `CurrentRegion` — «IV»; `string.Compare(…, CultureInfo, CompareOptions)`. В пространствах кроме `System.Text` std пишет `System.Text.Rune` полностью: у Terminal.Gui свой `System.Rune` |
| Мелочи BCL step212 | Сравнения строк и спанов со `StringComparison` (`Contains`/`IndexOf`/`LastIndexOf`/`Replace`/`Equals`/`CompareTo`), `IndexOfAny[Except]InRange`, `Concat` над спанами, `Join<T>`, `ToLower(culture)`, `char.GetUnicodeCategory`; интерполяция в `StringBuilder` (`AppendInterpolatedStringHandler`); `Dictionary`/`Stack.EnsureCapacity`, копирующие конструкторы `Dictionary`; `ReferenceEqualityComparer`, `IEqualityComparer<in T>`; `Convert` Base64/hex/`ToDecimal`; `Path.HasExtension`/`GetFullPath(path, base)`; `Math.Clamp(double/float)`; `Unsafe.BitCast` (форма .NET 8); `RuntimeHelpers.IsReferenceOrContainsReferences`; `GC.CollectionCount`; `Type.IsByRef`/`IsPointer`/`IsInstanceOfType`; `Enum.ToObject` и `Parse` (числом); `Timeout`; исключения `StackOverflow`/`Unreachable`/`Timeout`/`Rank`/`CultureNotFound`; `BigInteger.Parse(span, provider)`; `ManualResetEventSlim.Wait(TimeSpan)` |
| Мелочи BCL step232 | `ImmutableStack<T>`, с step259 `ImmutableArray<T>` с `Builder` и `ImmutableCollectionsMarshal` (остальной `System.Collections.Immutable` не портирован; вырезы — `Immutable.SharpOS.cs`), `Array` как `IStructuralEquatable`/`IStructuralComparable`, `Comparer<T>.Create`, `OverloadResolutionPriorityAttribute`; `StringBuilder.AppendFormat` — через `string.Format`, на одну строку больше BCL; `char.IsLetter`/`IsDigit`/`IsLetterOrDigit`/`IsWhiteSpace(string, int)`; `string.IndexOf`/`IndexOfAny`/`LastIndexOf` с диапазоном; `Stack<T>(IEnumerable<T>)`; `IServiceProvider`, `CollectionBuilderAttribute` |
| Скрипты: LUA и JS | 🟡 step212. `vendor/LuaCSharp` (Lua 5.2) и `vendor/Okojo` (ECMAScript) компилируются прямо в приложения, вырезы — в их `PROVENANCE.md`. Lua-CSharp — снимок 0fb05ff (ошибки и форматы как в 5.2; `os.tmpname`/`io.tmpfile` — где есть `/tmp` или `TMPDIR`); отладчик и DAP апстрима не взяты. Оба: `-e`, файл, приглашение; стадия конвейера — функция над сообщением (таблица/объект из `View`, назад — Expando или строка; первое значение задаёт тип выхода). Lua в трубе пишет `print` в поток ошибок; вне трубы — текстом через `Console` (иначе `io.stdout`, открытый библиотекой байтами, отнимает вывод у печати результатов). JS: без `require`/`import`, API Node и браузера, без `WebAssembly`; объекты в приглашении печатаются сырым `ToString()`. Имя поля сообщения перед передачей в Okojo копируется (`SOSR004`) |
| `List<T>.ToArray()` | Работает (step 135, instance-метод как в BCL). Раньше не было → `list.ToArray()` в vendored-коде без `using System.Linq` не резолвился. Instance-метод приоритетнее LINQ-extension |
| `System.Linq` LINQ-to-objects | **Partial** (step 134, `std/.../Linq/Enumerable.cs`). Lazy yield-операторы (Where/Select/SelectMany/Skip/Take/Concat/Distinct/Reverse/Cast/OfType/OrderBy) + материализующие (ToArray/ToList/ToDictionary/Count/Any/All/First/Last/Single/ElementAt/Contains/Aggregate/Sum/Min/Max/Average). OrderBy — стабильный merge-sort. **Source ОБЯЗАН быть `List<T>`/`IEnumerable<T>`, НЕ голый массив** (§4 array-IEnumerable). С step212 — `ThenBy`/`ThenByDescending` и `IOrderedEnumerable<T>` (сортировка по цепочке ключей, стабильная). Deferred: GroupBy, Join, Zip, Union/Intersect/Except, nullable-numeric aggregates. Generic yield-итераторы (`Where<T>`/`Select<T,R>`) РАБОТАЮТ |

---

### ✅ PeNet native-PE parsing работает (step 133) — реальный сторонний парсер на нашей std

Milestone-1 срез [PeNet](https://github.com/secana/PeNet) (Apache-2.0, `vendor/PeNet/`, glob в OS.csproj как `vendor/Iced/`) парсит PE32+ на bare metal: DOS → NT → optional header → 16× data directory → section table. 16/16 probe-проверок зелёные (`Probe_PeNet`, категория `[PeNet]` в `probe_report.ps1`).

Обкатывает разом: GC-alloc (`byte[]`/`char[]`/`string`/`List<T>`), `Span`/`ReadOnlySpan`+ctors, `MemoryMarshal.Read<T>`, virtual/interface dispatch (`SafeParser<T>`, `IRawFile`), делегаты (`Array.Sort(sh, Comparison)` — method-group→`Comparison<T>`, step 131), try/catch (`SafeParser`), новый `Encoding`, `new string(char[])`.

**Форк/cut** (см. `PeNet/PROVENANCE.md`): `BufferFile` перенесён с `Memory<byte>` на `byte[]` (нет `Memory<T>`/`System.Range` в std); косметические `*Resolved` хелперы обрезаны (`Enum.GetValues<T>()` требует reflection-метаданных — их нет; `static readonly Dictionary = new(){...}` = cctor-trap → factory property).

**Phase 2 (step135):** imports / exports / base relocations завендорены (разблокировано mini-LINQ — парсеры юзают `List<T>.ToArray`/`.Last`). Парсеры инстанцируются напрямую (минуя `DataDirectoryParsers`). `RvaToOffset` перетипизирован на `ImageSectionHeader[]` (upstream `ICollection<T>` + `.ElementAt` упал бы на массиве — см. §4). Синтетический PE с import/export/reloc таблицами парсится 6/6. Осталось cut: TLS/Debug/LoadConfig (`Marshal`), .NET-метаданные, ресурсы, authenticode.

### ✅ PE-loader stage 1-3 (step136) — flatten / relocate / bind IAT

`OS/src/Kernel/Pe/` — kernel-side PE-loader как **чистые трансформы над byte[]** (страницы/исполнение НЕ трогаются — самый безопасный инкремент; финальный map-into-pages + jump будет с реальным PE-аппом):

- **`PeImageLayout.TryFlatten`** — raw PE → in-memory image layout (SizeOfImage-буфер: headers@0 + секции по RVA, BSS/паддинг = 0).
- **`PeRelocations.TryApply`** — base relocations по `.reloc` (DIR64/HIGHLOW, `delta = actualBase - preferredBase`); no-move → no-op, moved-без-reloc → fail.
- **`PeImports.TryResolve`** — парсит импорты по **файлу** (RvaToOffset→file-offset), биндит IAT-слоты **flattened-образа** через `resolver(ImportFunction)→addr`. PE32 (32-битные слоты) пока не поддержан.

16/16 probe (`Probe_PeLoad`/`PeReloc`/`PeImports`, категория `[PeLoad]`).

### ✅ PE-loader execute + freestanding PE build (step137) — лаунчер РАБОТАЕТ

**Kernel execute-side:** `PeLoader.TryLoad(MemoryBlock)` — flatten → map contiguous phys→VA@ImageBase (RWX) → blit → `LoadedImage` → тот же `ProcessImageBuilder`+`JumpStub`. Проверка `MZ` в `AppServiceBuilder` (не PE — `Unsupported`); лаунчер при загрузке грузит `LauncherBoot` (до step171 — `ElfValidation`). **JumpStub entry-ABI**: startup block кладётся в **RCX** (Win64 arg0), не RDI (SysV-legacy от ELF) — иначе win64 PE-апп читает адрес entry как startup → #GP.

**Build-side (без WSL):** freestanding win-x64 PE через `dotnet publish -r win-x64` (рецепт в app-csproj, gated win-x64): `/ENTRY:SharpAppBootstrap /SUBSYSTEM:NATIVE /BASE:0x400000 /FIXED /NODEFAULTLIB` (с step194 — без `/FIXED`, образ перемещаемый; сейчас `/BASE:0x200000000000` = слот 0) + снятие SDK-рантайма (`ExcludeNativeAotRuntime`: `Runtime.WorkstationGC`/`VxsortEnabled`/`bootstrapper.obj`) + `DebuggerSupport=false` + `IlcDehydrate=false` + `__security_cookie` через CoffStub.Generator + `__managed__Startup` no-op стаб. Апп на net8.0. HelloSharpFs исполнен на bare metal, TUI-файлпикер видит `.EXE`, self-launch с nested-лимитом. ELF выпилен из app-batch (kernel ELF-файлы — Stage B, пока живут unused).

### 🟡 Процессы: несколько приложений сразу (step194)

Приложение — процесс: свой главный поток, свой диапазон адресов
(`0x2000_0000_0000 + слот × 1 ГиБ`, 16 слотов), запись в таблице процессов
(`AppProcess`/`AppProcesses`). Образ перемещаемый (`/FIXED` снят), загрузчик
применяет DIR64-релокации на месте; нет таблицы перемещений — отказ с причиной.
Адресное пространство и CR3 одни на всех, ничего не переотображается.
`SharpOS.AppSdk.Process`: `Start(путь, аргументы, input, output)` возвращается
сразу, `WaitForExit` ждёт по адресу, `HasExited`, `ExitCode`, `Id`, `Kill` (137);
`TryRunApp` = старт + ожидание. Всё «текущее приложение» — в записи процесса
(фабрика и «называтель» исключений, код выхода, ABI, владелец альтернативного
экрана); поток принадлежит процессу. Завершение (выход, 134, 137) снимает
остальные потоки, закрывает концы труб (0 — конец потока, иначе обрыв),
возвращает блоки, память, стеки, слот. Необработанное исключение в рабочем
потоке больше не останавливает машину: `[app] ИМЯ: unhandled ТИП: текст`.
Проверено `PROCTEST.EXE` (59 проверок; под `--gc-stress 16` во всех процессах
сразу — всё, кроме замеров 12 и 14). С step196: слот размечен — образ, адреса
кучи (+64 МиБ, 640 МиБ), стеки потоков в верхних 256 МиБ окнами по 4 МиБ
(главный 1 МиБ, рабочие 256 КиБ, под стеком 3 МиБ пустоты); переполнение стека
— выход 134 с сообщением, двойной сбой обрабатывается на своём стеке (TSS,
IST1); куча приложения не в образе — страницы даёт ядро по мере роста
(`HeapCommit`; бюджет — весь диапазон, ядро отказывает, когда у машины
остаётся 64 МиБ, step214), пустой сегмент возвращается, большой объект —
сегмент своего размера в любой момент, пока хватает бюджета. Жёлтое:

- **Один процессор, только QEMU.** Изоляции нет (unikernel): процесс может
  писать в чужую память.
- **Поток снимается не мгновенно.** В коде приложения — на следующем тике; в
  службе через переходник — на возврате; ожидания по адресу и сон обрываются.
  Службы, опубликованные без переходника (трубы, `WaitOnAddress`, обменная
  куча), возвращают управление в код приложения, и поток снимается тиком —
  окно в квант. Ожидание на блокировке ядра не обрывается (её отпускает
  владелец).
- **Отложенный тик (step196):** тик внутри подавленного вытеснения
  запоминается, переключение — на выходе из подавления; поток убитого процесса
  снимается и там. Собирающий без перерыва поток оставляет счётчику в другом
  процессе 93 % его времени (PROCTEST 15).
- **Старт + выход:** на ноутбуке 5,6 мс отдельно и 10 мс внутри батареи
  (было 106), ≈44 мс под QEMU (было ≈0,5 с до step196): пул кучи не
  обнуляется, низкие отображения ядра копируются один раз за загрузку, файл
  программы — из кэша ядра (64 МиБ), чисто завершившийся ребёнок приложения
  не пишет строк в журнал ядра (строка на железе — 5–8 мс). Раскладка по
  фазам — PROCTEST 14 (`[perf] proc.*`). Процесс в
  простое держит ≈1,3 МиБ (стек 1 МиБ + первый сегмент кучи) плюс образ.
- **Предел 16 процессов** (`AppProcesses.MaxRunning`), `Start` сверх — исключение.
- **Имя типа исключения** — по типам std (`ExceptionNames`): тип приложения
  называется ближайшим базовым типом std («a type derived from …»).

Было до step194: одно приложение за раз, вложенный запуск на потоке родителя,
родитель снимался с отображения на время ребёнка (до 4 уровней, step175).

### ⚙️ PE-app tier — общий SDK + тест-батарея (step138), и его REDUCED runtime

Общий рецепт вынесен в `apps_native/sdk/FreestandingPe.props` (импортится каждым app-csproj — тот несёт только `IlcSystemModule` + свои исходники). `FetchApp` мигрирован на PE (первый non-launcher PE-апп). Новый `apps_native/AotTests/` — батарея из 14 проверок app-рантайма (`new object()`/`new int[]`/`new string(char[])`/string-ops/`List<T>`/`Dictionary<K,V>`/`EqualityComparer<T>`), печатает `ok`/`FAIL` + exit=pass-count. Build-скрипты PE-only: `build_launcher.ps1` (был `_win`), `build_fetch.ps1`, `build_aottests.ps1`; WSL/ELF-скрипты удалены.

**Батарея прошла границу app-tier рантайма: 20/20 (step139 — interface dispatch, step140 — исключения).** Freestanding PE-апп несёт **минимальный** рантайм (GC + прямые вызовы); interface dispatch **и** managed EH разблокированы через **handoff + shared kernel-движок** (см. ниже). Tier-B halt-on-throw снят для PE-аппов.

| App-tier операция | Статус | Механизм |
|---|---|---|
| `new object/int[]/string(char[])`, string concat/eq/PadRight, `List<T>` add/index/count/ToArray, `Dictionary` add/count/missing-key | ✅ | Прямые вызовы + GC |
| `List<T>.Contains`, `Dictionary.TryGetValue`, `EqualityComparer<int>.Default.Equals` | ✅ (step139) | `DefaultComparer.Equals` → `x is IEquatable<T>` (isinst) + `eq.Equals(y)` (dispatch) через shared kernel-мост |
| `throw`/`catch`, `try/finally`, finally-on-unwind, catch-by-base, `e.Message`, multi-catch | ✅ (step140) | app `throw` → kernel `RhpThrowEx` (handoff) → `DispatchEx` идёт по кадрам аппы через её `.pdata` (multi-image function-table) → апп catch/finally funclet. **step197:** throw из finally, вызванного на обычном пути (выход из `foreach`/`using`), возобновлял catch того же метода с кадром фанклета — итератор разматывал фанклет по unwind info корня; теперь по своей, клаузы родителя до фанклета пропускаются (DATATEST 12–15) |
| `GC.Collect` при нескольких потоках | 🟡 (step169) | `AppGC` берёт у ядра обход корней: стек собирающего потока, стеки остальных (`KernelGC.MarkOtherThreadStacks`) и сквозь переходники служб (`TryUnwindServiceThunk`) — спящий поток стоит внутри `Sleep`. До step169 объект, живой только у другого потока, освобождался. AotTests «other thread's stack roots survive collect». **step175:** обход читал только прерываемые диапазоны `GcInfo`, а таблицу точек безопасности пропускал не читая — кадр на адресе возврата (то есть почти любой кадр обхода) объявлялся неразметимым, и его локальные ссылки подметались живыми. Добавлены `FindSafePoint` + разбор набора живых слотов (косвенная таблица с RLE и простая битовая карта) и сдвиг смещения на −1 внутрь инструкции `call`. Касается обоих сборщиков — обходчик общий. **step189:** ещё четыре ошибки корней (стресс труб): консервативный внутренний указатель принимался за начало объекта (теперь карта начал объектов в сегменте); стековые слоты декодировались не по стоку (дельта знаковая, флаг Untracked до выбора); живость полностью прерываемых методов считалась неверно — задача пула подметалась на ходу; рабочие регистры неактивных кадров шли в корни. **step190:** исключения в диспетчеризации (объект и кадр аппаратного сбоя) — корни каждого потока (`MarkExceptionChain`). **step197:** кадр finally, вызванного на обычном пути, разматывался кодами корня метода — обход перескакивал кадр родителя; теперь фанклет разматывается своей записью и родитель обходится в точке вызова (DATATEST 15 под `--gc-stress`). **Ограничение (почему 🟡):** один процессор — «остановка мира» есть подавление вытеснения на всю сборку (пауза для всех потоков; на SMP нужны точки безопасности или IPI); вытесненный поток сканируется консервативно (лишнее удерживается); обходятся потоки всех программ |
| Большой объект в куче приложения | 🟡 (step196) | куча ленивая (`HeapCommit`), большой объект получает сегмент своего размера (256 КиБ·2^k); PROCTEST 17 — `byte[8<<20]`, `List<int>` на миллион. Бюджет с step214 — весь диапазон кучи (640 МиБ) за вычетом резерва ядра, до того 64 МиБ: предел одного объекта был ≈31,75 МиБ; новый не мерян. До step196 — пул в образе, отказ уже на ≈256 КиБ |
| Вывод строками | ✅ (step169) | запись, кончающаяся `\n`, не рисует экран сама (перевод строки рисует не чаще 60/с, остальное — помпа или `TryReadKey`); прочие записи (кадры интерфейса) рисуют сразу. 0.43 мс на строку под QEMU, как у hosted |
| Поток ошибок (stderr) | ✅ (step167) | `AppHost.WriteError(string)` → служба `WriteErrorAddress` → канал `AppErr` (COM4 / `last_err.log`); без службы — обычный вывод. С step208 и `System.Console.Error` (`TextWriter` поверх той же службы) |

**Interface dispatch в аппах — как закрыто (step139, handoff, НЕ export-table):** разведка показала, что kernel-resolver (`InterfaceDispatchResolver`) **пурный на major-9** — резолвит целиком из MT+cell, работает на foreign app-MT (тот же ILC8/major-9 layout в shared-адресном). Плюс апп исполняется **внутри адресного пространства ядра**. Поэтому НЕ портируем машинерию и НЕ строим export table: ядро **отдаёт адрес** уже построенного bridge-шеллкода (`InterfaceDispatchBridge.ShellcodeStart`) через `AppServiceTable.InterfaceDispatchBridgeAddress`, а апп патчит свой `[RuntimeExport("RhpInitialDynamicInterfaceDispatch")]` стаб абсолютным `mov rax,<addr>; jmp rax` (`InterfaceDispatchTrampoline`, вызывается в `AppRuntime.Initialize`). Kernel-шеллкод читает cell аппы → зовёт kernel-resolver → ходит по MT аппы → tail-jmp в метод аппы. **Второй корень:** примитивы app-std были голые (`struct Int32 { }`) → int не IEquatable<int> → `x is IEquatable<T>` = false → dispatch не звался; исправлено — примитивы аппы реализуют `IEquatable<T>`/`IComparable<T>` (зеркало `OS/src/Boot/MinimalRuntime.cs`).

**EH в аппах — как закрыто (step140, multi-image function-table + throw handoff):** managed-EH-путь (`RhpThrowEx`→`DispatchEx`→`StackFrameIterator`/`CoffEhDecoder`) был **single-image** — `CoffRuntimeFunctionTable` зашит на kernel-образ, кадры аппы (RVA от 0x400000) не находились (`FindRecordIndex`→-1). Сделано:
1. **Multi-image реестр** в `CoffRuntimeFunctionTable` (`RegisterImage`/`UnregisterImage`/`TryResolvePc`/`ImageBaseForRecord`) — kernel остаётся image 0 (все kernel-only и SEH-потребители не тронуты), аппы — доп. образа. `MethodInfo`/`EHEnum` несут `ImageBase`; managed-путь (`CoffMethodLookup`/`CoffEhDecoder`/`StackFrameIterator`/`CoffMethodGcInfo`) резолвит per-PC образ. Инвариант регрессии: extras=0 → идентично старому пути (ядро 16/16 EH-проб зелёные весь рефактор).
2. **PeLoader** парсит data-dir #3 и `RegisterImage(imageBase, records, count)`; `UnregisterImage` на teardown (`UnmapMappedRange`).
3. **`RhpThrowEx` handoff** — адрес kernel-`RhpThrowEx` (`ThrowExStub.GetMethodAddress`) в `AppServiceTable.RhpThrowExAddress`; апп tail-jmp'ит свой стаб (`ThrowExTrampoline`). `ExInfoHead.s_head` — kernel-глобал (ок при single-thread ExInfo). Матч catch-типа (`IsAssignableFromClass`) — pure MT-identity, app-safe.
4. **`System.Exception` + `Exceptions.Derived.cs`** в app Compile list.

Батарея AotTests 20/20 (6 EH-кейсов). **Отложено:** `RhpRethrow` handoff (`throw;`), rich stack-trace (`AppendStackFrame` аллоцирует в kernel-heap → cross-heap ref, латентно), конкурентный throw kernel↔app (single `s_head`).

**Запись файлов из приложения (step197):** службы `FileOpen/Read/Write/Close`
(FAT32: создание, обрезка, дописывание; длинные имена с псевдонимом 8.3;
относительные пути — от рабочей папки процесса). `FileStream` на запись,
`File.WriteAllText/WriteAllBytes/AppendAllText`, `StreamWriter(path, append)`,
`AppFile` (SDK). Конец процесса закрывает его файлы с тем, что пришло. Писатель
у файла один: второе открытие на запись — `IOException` (иначе цепочка одного
из двух терялась). С step208 — служба `FileManage`: `File.Delete` (записи
длинного имени тоже, цепочка освобождается; открытый файл и журнал загрузки —
`IOException`), `Directory.CreateDirectory` (с родителями), `Directory.Delete`
(пустой; `recursive` — сначала содержимое), `Directory.Exists`; `File.Exists`
отвечает «нет» на каталог, как в BCL. Дальше в том же шаге: `File.Move`/
`Directory.Move` (служба `FileManage`, оп 5), рост каталога, `GetFiles`/
`GetDirectories`/`EnumerateFiles` с шаблонами и `AllDirectories`, `FileInfo`,
`DirectoryInfo`, `DriveInfo` (оп 6), `File.Copy`, `GetLastWriteTime`; пути и имена
в UTF-8 (до step208 — только ASCII, не-ASCII в листинге было `?`); регистр 8.3 по
флагам байта 12; служба `FileControl` — позиция, длина, `SetLength`, режим
открытия 3 (на обновление); `FileStream` на запись и чтение-запись — `Seek`,
`SetLength`, `Read`; `File.OpenWrite` не обрезает (раньше обрезал);
`DateTime.Now` в приложениях — настоящая дата (служба процессов, оп 19; раньше
год один плюс время с загрузки). Ядро: сброс кэша устройства (AHCI 0xEA, USB
SCSI 0x35) при закрытии файла, правке каталога и выключении; FSInfo ведётся;
кэш одиночных секторов (`CachedDisk`). Пути с step215 — как в Unix: разделитель
`/`, `PATH` через `;` (как в CoreCLR), `System.IO.Path` с поведением Unix (`/`, корень один, без
дисков); `\` на входе API принимается за разделитель, на выходе не бывает. Ярус
CoreCLR — по-прежнему `C:\sharpos\…` (`WindowsPath` в PAL). Проверка — DATATEST 21–26, после прогона
`fsck.fat` (`run_build.ps1`, `last_fsck.log`). Жёлтое: `FileStream` только на
чтение по-прежнему грузит файл целиком; `EnumerateFiles` не ленивый; у
`FileInfo`/`DirectoryInfo` (с релиза 0.1 — наследники `FileSystemInfo`, как в
BCL) время создания и доступа — время записи, атрибуты — только Directory/Archive,
`UnixFileMode` — `PlatformNotSupportedException`, ссылок нет (`LinkTarget` null);
`SetLastWriteTime` с релиза 0.1 (служба `FileManage` оп 7, до двух секунд, 1980–2107);
`FileStreamOptions`/`FileOptions` — режим и доступ, `DeleteOnClose`; `Path.GetTempPath`,
`GetTempFileName`, `GetRandomFileName` — как в Unix (`TMPDIR` или `/tmp/`; своей `/tmp`
у тома нет — без неё `GetTempFileName` бросает `DirectoryNotFoundException`); `char.ToUpperInvariant`
знает ASCII, Latin-1, греческий и кириллицу, не весь Unicode; имя длиннее ~85
кириллических символов не влезает в буфер листинга программ (256 байт UTF-8);
рабочая папка — до 260 символов; у PowerShell (PAL) `CreateDirectoryW`
по-прежнему отвечает «уже есть», `DeleteFileW` — «не найден».

**Окно консоли (step211):** `Console.WindowWidth`/`WindowHeight` (и
`BufferWidth`/`BufferHeight`) — служба `ConsoleSize`, 0 без терминала;
`SetCursorPosition`, `CursorVisible`, `Title` — ESC/OSC в вывод. Как BCL на Unix,
кроме геттеров `CursorVisible` и `Title`: там исключение, здесь записанное
значение.

**Ввод терминала — байты (step217, 🟡):** служба `TerminalRead` отдаёт клавиши,
как их шлёт xterm (UTF-8, CR, DEL, управляющие байты, CSI/SS3 с модификаторами
`1;m`, ESC перед клавишей для Alt, F1–F12), и ответы терминала. `Console.ReadKey`,
`KeyAvailable`, `CursorLeft`/`CursorTop`/`GetCursorPosition` (`CSI 6n`) разбирают
их в SDK (`TerminalKeys`); одинокий Esc — по паузе 50 мс. Без раскладок, только US.

**Ctrl+C (step253, 🟡):** сигнал группе, владеющей терминалом (`TerminalInterrupt`;
свободный терминал — группе программы, запущенной ядром). Процесс без обработчика
завершается с 130 — из цикла, сна, ожидания в ядре. `Console.CancelKeyPress` и
`PosixSignalRegistration` (порт BCL 8) ставят поток-слушатель: обработчики идут в
нём, `Cancel` отменяет завершение; Ctrl+C, пришедший пока обработчик ещё не
вернулся, завершает процесс. `Console.TreatControlCAsInput` — Ctrl+C байт 0x03 для
этого процесса, остальные в группе сигнал получают (оболочка у приглашения,
Terminal.Gui). Оболочка запускает каждую программу заданием (step253 — и через
`RunProgram`, раньше только конвейер). SIGWINCH (step254) — той же группе при
смене размера основной панели (боковая панель, альтернативный экран), только
слушающим, в своём потоке-слушателе; по умолчанию ничего. Ctrl+C определяется по
модификаторам фильтра экрана (`InputPump`), левый и правый Ctrl — раздельно.
Жёлтое: SIGQUIT/SIGTERM/SIGHUP регистрируются, но их ничто не шлёт; встроенные
команды оболочки Ctrl+C не прерывает.

**Одна клавиша — два пути (step243):** ядро определяет клавишу один раз: символ,
код UEFI и Shift/Ctrl/Alt на момент события (биты 10–12 сырого события).
`SharpOS.Std.ConsoleKeys` строит из этого `ConsoleKeyInfo` (`FromKeyboard`) и байты
xterm (`ToTerminal`); разбор байтов в SDK берёт символы оттуда же. Сырой путь
(`AppHost.TryReadKey`, `KeyInfo.ToConsoleKeyInfo()`) — Terminal.Gui (карта стокового
`WindowsDriver`, настоящие отпускания, Alt один — меню), игры и эмуляторы
(физическая клавиша). Байты теряют то же, что у xterm: Shift при Ctrl+буква,
модификаторы на Enter/Backspace/Esc, Ctrl+H/I/J/M — это Backspace/Tab/Enter.

**Владелец терминала (step234, 🟡):** ввод — у одной группы процессов
(`TerminalOwner`, как `tcsetpgrp`). Программа начинает в группе запустившего;
оболочка открывает на конвейер задание (`Process.BeginForegroundJob`): все стадии
и `WRITE` — новая группа, терминал её до конца задания. Чтение (байты и сырые
события) чужой группой отвечает «ничего», клавиши ждут владельца; сигнала
остановки нет. Группа опустела — терминал возвращается по цепочке передавших, а
нет их — идёт любому читающему. Лаунчер заданий не открывает: он ждёт программу
синхронно и делит терминал с ней. Фонового запуска (`&`) в оболочке нет.

**Сведения о системе (step211, 🟡 в госте не проверено):** `Process.GetSystemInfo()`
— запись `SharpOS.Std.SystemInformation.SystemInfo` (сборка, прошивка, CPU,
память, носитель, ввод, экран, таймеры, шины, питание), ядро шлёт её по трубе
(служба процесса, операция 21); программа FETCH (step216: SYSINFO слит в неё —
запись в stdout с подсказкой «не для терминала», панель в stdtext). Старая маска
`PlatformCapabilities` (что умела прошивка до ExitBootServices, `ExternalElf` и
два флага, которые никто не ставил) и строка `caps:` баннера удалены в step238:
мосты к прошивке сами отвечают, чего у неё нет.

**`AppHost.WriteString`/`WriteChar`/`WriteUInt`/`WriteHex` — устарели (step213):**
пишут мимо стандартного выхода, при сборке — предупреждение `SHARPOS0001`.
Вывод программы — `Console`; рисование на терминале — `AppHost.Terminal`.

**`Console` — стандартный выход (step212, 🟡):** `Console.Out`/`Write`/`WriteLine`
— труба строк, сообщение на строку (`Pipe.ConsoleText`), если выход отдан трубе
или файлу; иначе терминал, без буфера. У трубы один тип: открыв stdout типом
`T`, программа получает честный отказ на `Console.WriteLine` и наоборот; текст
рядом с данными — `Pipe.Text` (stdtext, пока прямо на терминал) или
`Console.Error`. Строка без `\n` в конце работы уходит при выходе
(`AppRuntime.Finish`, step214). `shell | …`: команды оболочки пишут в трубу
копиями её выхода. Концы с номерами (step212): `n> f`,
`n>> f`, `n>&m`, `n>&-` на любой стадии, по порядку, как в sh (`3>&1 1>&-` —
stdtext вместо выхода); `Process.Start(…, ends:)` передаёт до 8 концов,
`Pipe.Nowhere()` — конец в никуда. `1>&2` и `1>&3` без перенаправления 2 и 3
(step218) — экран, как и у них; `n>&m` с m от 4 без перенаправления — отказ.

**Вывод на экран (step218):** запись приложения кладётся в очередь байт
целиком и отдаётся движку терминала в конце записи; рисует насос ввода раз в
10 мс или читатель, ждущий клавишу. Записи двух программ на экране не режут
друг друга. Кадр полноэкранной программы, посланный несколькими записями
(SDK режет по 4 КиБ), может на один интервал показаться наполовину, если
насос придёт между кусками.

**Экран через оболочку (step219):** stdout и stdtext последней стадии, не
перенаправленные, — трубы с атрибутом «экран» (`Pipe.CreateScreen`, служба
`PipeAttributes`); оболочка показывает их (`Pipe.Show`): строки, байты, объект
строкой; с подсказкой «не для терминала» — ничего. Программе там терминал
(`Pipe.OutputIsTerminal`, isatty): `Console` пишет без буфера, курсор, цвета,
`Clear`, эхо `ReadKey` идут тем же потоком. С step239 и stderr — экранная
труба, и все три читает один `Pipe.Show` в порядке отправки: ядро нумерует каждое
сообщение сквозным номером при постановке в очередь, служба `NextOf` говорит, какую
трубу читать следующей. stderr печатается каналом ошибок (COM4), баннер `[app]`
идёт через stdtext. Мимо оболочки остаются прямые записи `AppHost.Terminal`
(приглашение, редактор строки) и сообщение о падении программы — порядок с ними не
гарантирован. Без потоков в оболочке или на старом ядре — как раньше, стадия
пишет на терминал сама.

**Перекладка терминала (step239):** при сужении основной панели (открылся
инспектор) длинная строка перекладывается целиком, текст растёт вниз, пока под
курсором есть место; две ошибки XtermSharp исправлены (`PROVENANCE.md`).

**Синхронный вывод (step241):** `ESC[?2026h` … `ESC[?2026l` — кадр рисуется
целиком, когда программа его закончит; незакрытый кадр держит экран не дольше
150 мс. `AppHost.Terminal.Write` длиннее одного куска (4 КиБ) оборачивает сам.
Полная очередь экрана (64 КиБ) не теряет текст: писатель кормит движок сам;
символ пропадает только из записи изнутри движка (строка лога во время кормления),
где ждать — значит ждать себя. Счётчики — в строке `[screen]` отчёта простоя
(`held=`, `expired=`, `drops=`).

**Текст терминала не на экране (step242):** `Console` и stdtext в трубу, которую не
показывает оболочка (`> f`, `3> f`, `| CONVERT`), помечают её `ConsoleText`;
получатель, делающий из неё простой текст — WRITE и `CONVERT --to lines`, — убирает
управляющие последовательности (`Pipe.PlainText`). Программа ничего не спрашивает;
спросить может — `Console.IsOutputRedirected`, получатель — `Pipe.InputIsConsoleText`.
Строка данных (`Pipe.Write<string>`) остаётся как есть. Метка — у трубы, не у
сообщений: промежуточная стадия (`PROG | SORT > f`) её не передаёт.

**Строки данных на экране (step238):** строка из трубы без пометки `TerminalText` —
данные: цвет (`ESC[…m`) работает, прочие управляющие знаки видны (`^[`, `^H`), как
в `less`, и не исполняются; в полях объектов — все. Экран переключает только
текст терминала (`Console`). В Unix (`cat`) и Windows (`type`, `Get-Content`)
байты из файла исполняются терминалом.

**Панели (step219, инспектор — step237):** боковая панель справа (`AppHost.Terminal.SidePanel`,
`WriteSide`) — свой терминал со своим вводом, как панель tmux: служба
`TerminalSideControl` (хвост таблицы) — клавиши панели байтами терминала, пока
фокус у неё (первое чтение делает программу читателем), показать, спрятать,
состояние. F12 — показать/спрятать (спрятанную человеком панель программа не
открывает), Ctrl+Tab — фокус, у спрятанной с читателем — показать с фокусом; Esc
— фокус назад. Её пишет оболочка: инспектор (`apps_native/Shell/Inspector.cs`)
хранит вывод 16 команд копией (`InspectNode`: 8 уровней, 256 элементов массива,
100 000 узлов на команду; текст 8 Ми знаков — строками, с step238; байты 256 КиБ), рисует окно сам
(без переноса и прокрутки движка), клавиши читает своим потоком. `Pipe.Show`
отдаёт инспектору каждое сообщение stdout (`IScreenInspector`); stdtext — текст
для человека — только в ленте; серия однотипных
объектов в ленте — первая строка и сводка, переписываемая на месте (раз в
100 мс). Без панелей и в сценарии — по строке на объект, как раньше. Настройки —
переменные окружения, читаются при каждом использовании (`export` — сразу):
`INSPECTOR=auto|on|off`, `INSPECTOR_WIDTH` (%), `INSPECTOR_KEEP`,
`INSPECTOR_DEPTH=auto|N` (auto — столько целых уровней, сколько помещается),
`INSPECTOR_SUMMARY=on|off`; по умолчанию — в `/config/system.env`. Прокрутка
1000 строк у основной — Shift+PgUp/PgDn/Home/End; боковая без читателя
прокручивается стрелками. Клавиши экрана ядро берёт в
`InputPump`, на скан-кодах, до любого читателя (step234): работают и пока никто
не читает. На альтернативном экране не берёт: они программы. Программе, рисующей
на кадровом буфере с основного экрана, прокрутка перекрывает кадр до следующего.
Программе смена размера панели не сообщается: `Console.WindowWidth` по запросу.

**`Console.IsOutputRedirected` / `IsErrorRedirected` / `IsInputRedirected` (step240):**
как в BCL — `isatty` нашей модели: экранная труба оболочки — терминал; файл,
следующая стадия, «никуда» — перенаправлен; ввод — с клавиатуры или нет.

**Консоль и потоки для портов (step208, json2dir):** `Console.OpenStandardInput`
— стандартный вход трубы байтами (`Pipe.ReadBytes`; без входа — пустой поток,
клавиатура — у `ReadKey`; открывается один раз), `Console.Error` — поток ошибок
(экран, COM4, журнал), `Stream.CopyTo`, `File.GetAttributes` (`Directory` или
`Archive`; битов атрибутов FAT нет), атрибуты `Supported/UnsupportedOSPlatform`.
Нет `Thread(ThreadStart)` (`Start`/`Join`) — сознательно, потоки через `Task.Run`;
нет `File.CreateSymbolicLink`, `Get/SetUnixFileMode` — у FAT нет ни того, ни
другого. До step197 запись бросала `IOException` (служб не было).
**Версия ABI таблицы служб** сверяется при старте
приложения (`AppRuntime.Initialize`): несовпадение — сообщение и выход, а не
чтение чужой формы таблицы; копия константы в SDK (`AppStartupBlock`) стояла на
V2 и привязана к `AppServiceTable.CurrentAbiVersion` (п. 8).

**Окружение процесса (step207):**
- `Environment.GetEnvironmentVariable` / `SetEnvironmentVariable`. Хранит ядро, в записи процесса; потомок получает копию, `Process.Start(…, environment:)` задаёт своё.
- Имена без учёта регистра, как в Windows.
- `Environment.CurrentDirectory` — рабочая папка процесса (с step197; раньше std всегда отвечал `\`).
- pwsh на CoreCLR-ярусе читает загрузочное окружение через PAL, затем прежние подстановки.

Жёлтое:
- нет `GetEnvironmentVariables` (нужен необобщённый `IDictionary`); список — `EnvironmentStore.GetAll`;
- `GetEnvironmentStringsW` в PAL не отвечает окружением — `dir env:` в pwsh его не покажет;
- `Path.GetFullPath` достраивает относительный путь от `C:\sharpos\` (на это опирается PAL), а не от рабочей папки.
- пустое значение удаляет переменную (`export A=` в оболочке — тоже), как в Windows.

**Оболочка (step236, окружение — step208):** язык — обход дерева `vendor/Meziantou.Shell`, диалект bash (`apps_native/Shell/Language.cs`): `if`, `while`, `until`, `for`, `case`, `break N`, `continue N`, `{ }`, `( )`, `!`, переменные оболочки и `X=1 программа`, `$?`, `$#`, `$1`, `"$@"`, `${x:-слово}` и ещё три формы, `$(…)`, обратные кавычки, `$((…))` (long), деление на поля (только пробел, таб, перевод строки: `IFS` нет), шаблоны путей (без учёта регистра, как FAT), `test` и `[`, `< файл` — `READ` рядом со стадией. Составная команда стадией конвейера или с перенаправлением — отдельный `SHELL -c` с переменными в окружении. `$(…)` исполняется в той же оболочке с сохранением переменных, окружения и каталога; вывод последней стадии читается задачей, поэтому нужны потоки (`CanShow`). Сценарий и приглашение копят строки, пока разбор кончается ошибкой в конце текста (`IsIncomplete`). Отклоняется целиком до исполнения, код 2, с местом в строке: функции, here-документы, `[[ ]]`, `(( ))`, массивы, `&`, `<(…)`, прочие `${…}`. **Жёлтое:** вечный цикл Ctrl+C не прервать (§10 релиза). Проверка — DATATEST, тесты 19 и 32. Дополнение (`$ИМЯ`, `KQL '…'` в строке, интерактивный `… | KQL` по столбцам) — тест 20 через `SHELL --complete` и `KQL --complete`; сам редактор строки и продолжение незакрытой конструкции — только руками.

**Команды (step235):** `apps_native/UtilsApp`, одна программа `UTILS.EXE`, имена — псевдонимы оболочки: `Process.Start("head")` их не найдёт. Фильтры пересылают блоки под описанием входа; `sort` и `tail` держат их в памяти обмена, предел объёма не мерялся. `ps`/`kill` — операции 24 и 25 службы Process, `kill` снимает любой процесс, кроме себя. **`Thread.Sleep` без `TaskBackendInstaller` не ждёт**: в программе без бэкенда потоков — `AppThreads.Sleep`. Проверка — DATATEST, тест 31. Жёлтое: hosted-ярус и железо не гонялись; `uniq` без `-k` не видит различий глубже строки экрана; `sleep` не прерывается Ctrl+C.

**HW-fault в приложении (pipe_plan.md, п. 3–5):** сбой в коде приложения даёт
исключение типа приложения от его фабрики (`SetHwExceptionFactoryAddress`), и
`catch (Exception)` приложения его ловит; IF восстанавливается до диспетчера.
Необработанное исключение в любом потоке приложения завершает процесс с
кодом 134 (`JumpStub.TryAbortCurrentApp`, с step194 и в рабочем потоке),
остальные процессы работают. Поток снимается вне кода ядра (см. «Процессы»),
блокировки ядра за ним не остаются. Проба — `HwFaultProbe` в `AotTests`
(режимы 1–3), `PROCTEST.EXE` (тесты 7, 8).

**Непереведённый объект области** (pipe_plan.md, «Проверить опытом», 3): в слове
таблицы нечётный ключ. Вызов виртуального метода, приведение к классу и
интерфейсный вызов с настоящей диспетчеризацией бросают
`AccessViolationException`, которое ловится и в приложении, и в ядре. Интерфейсный
вызов шёл через резолвер ядра под мостом без таблиц раскрутки: исключение было
ядерным и гасило приложение с кодом 134. Теперь резолвер видит невыровненное
слово таблицы и отдаёт вместо метода бросающую заглушку, исключение получается
типа вызвавшего. Ключ нечётный и неканонический, поэтому таблица с битом отметки
сборщика (нечётная, но каноническая после снятия бита) за ключ не принимается.
**Не ловится ничем:** интерфейс, у которого не больше трёх реализаций, ILC
компилирует в сравнения таблиц, а последний тип считает по умолчанию (одна
реализация — прямой вызов, ключ не читается вовсе). Непереведённый объект молча
выполняет чужой метод: `--untranslated-interface1..3` возвращают 31, 4, 41;
настоящая диспетчеризация начинается с четырёх. Защита ключом — вторая линия;
первая — перевод «всё или ничего».

---

### 🟡 Области между образами (pipe_plan.md, «Проверить опытом»)

`std-no-runtime/Exchange/`: граф объектов складывается в самодостаточную область
(в слове таблицы ключ типа, ссылки смещениями) прямо в блоке `ExchangeHeap`;
получатель переводит её на месте «всё или ничего» и читает настоящими объектами.
Проверено с приложением-производителем и ядром-получателем
(`RegionIntakeProbe`): печать по схеме без объявлений типов, отказ без единой
записи на чужом ключе, перевод, чтение графа, пока два потока ядра выделяют
память, а третий собирает (вытеснение включено, байты области и куча ядра
целы). Обратно — ядро пишет граф в блоки приложения, приложение печатает,
переводит и читает под нагрузкой своего сборщика (`CheckRegionFromKernel`).
Службы `ExchangeAllocate`/`ExchangeFree` для приложений. Жёлтое: ключи
считаются при старте из своей раскладки, а не литералами генератора (нет
самопроверки образа против объявления); многомерные массивы не проверены; трубы
как таковой нет.

### 🟡 Родные трубы (step189)

Транспорт в ядре (`OS/src/Kernel/Pipes/`), API в std (`std-no-runtime/Pipes/`:
`PipeWriter<T>.Copy/Move`, `PipeReader<T>.Receive` → `Region<T>` с `Root`,
`ToHeap`, `Dispose`; `RawPipeReader` — без класса, по описанию), каталог
`[Message]` от генератора, сверка типа при соединении, предел очереди
(приложение ждёт, ядро отбрасывает по политике и считает потери), барьер записи
в регион, анализатор ссылок региона (SOSR001–006). С step191 сообщением
может быть любой тип каталога: `string`, массивы примитивов и `[Message]`-типов,
`Expando` (std, «имя → значение»); структуры std (`DateTime`, `TimeSpan`,
`Guid`, `ConsoleKeyInfo`, `Vector3`) — в каталоге как значения. Жёлтое:

- **Литерал в регион не ловится барьером.** ILC пишет ссылку на замороженный
  объект образа простым `mov`, без вызова барьера. При сборке его ловит
  SOSR006 (step190), если цель известна как ссылка региона; иначе — обратный
  проход (`Move`).
- **Отказ барьера — намеренный сбой страницы** (`ExchangeArena.StoreFaultAddress`),
  не `throw`: барьер зовут из методов без кадра, со стеком, сдвинутым на 8, и
  исключение доходило до диспетчера ядра невыровненным.
- **Анализатор приблизителен:** не различает коррелированные ветки; локальная,
  получившая ссылку региона на одном пути, — ссылка региона везде; результаты
  методов (не свойств) не протягиваются (`?.`, приведения, `as`, `?:`, `??`,
  свойства и индексаторы — с step190); `Dispose` в явном `finally` учитывает
  только как отпускание.
- **Барьер byref** (`RhpByRefAssignRef`, общий шеллкод): отказ ловится с step190
  — до того диспетчер не выходил из шеллкода и исключение уходило мимо всех
  catch. Путь проверен структурой с тремя ссылками (с двумя ILC копирует через
  регистры и `RhpCheckedAssignRef`).
- **Обобщённые `[Message]`-типы не поддержаны** (SOSM006); поля-перечисления
  описаны базовым целым типом, имена членов — в каталоге (с step197 и у
  перечисления поля без своего `[Message]`; кроме private/protected вложенных).
- **Вид и удобный слой (step192):** `View` — чтение чужого объекта по имени,
  запись значений на месте, `ToExpando`, `Into<T>` (по именам), `Pipe.Read/Write`,
  `foreach` с закрытием конца, `Regions`, `Where`, `WriteTo` (блоком, у вида —
  без перевода), `ToHeap()` у любого объекта сообщения. Чужой блок с step205
  проверяется при обращении, а не проходом при приёме: каждая запись, к которой
  идёт вид, — внутри блока, выровнена, ключ описан, целиком до конца; массивы
  Expando — того типа, что в раскладке; цепочка корзины — не больше записей.
  Правка (`ExpandoEdits`) проходит блок целиком один раз перед первой. Сравнение
  вида с `long` и вида с видом не теряет знак `UInt64` (step205). Жёлтое:
  замеры только под QEMU; запись во временный вид C# не
  пускает (CS1612); `dynamic` — с step193 (ниже); ILC без `--scan` — девиртуализации по
  «созданным» типам нет (тест 19 — сторож на случай её включения).
- **Скорость нижнего слоя (step195):** план на тип (размер, слоты ссылок) из
  GCDesc один раз; «таблица → план» и «ключ → план» — совершенный хеш;
  переиспользуемые писатель и читатель региона на конец трубы; обход без
  рекурсии. Ноль выделений на сообщение в приложении и ядре на путях `Copy`,
  приём на месте, `Move` (через `WriteTo`), чтение видом, `WriteTo`. Граф из
  100 объектов: полный путь ≈0,75 мкс на объект под QEMU, в 6 раз быстрее
  ручных `BinaryWriter` + `BinaryReader`. Жёлтое: цикл `Regions` выделяет
  обёртку на сообщение (её держит пользователь); `ToHeap` выделяет копии по
  природе; замеры только под QEMU.
- **Арена обменной кучи фиксирована, 32 МиБ** (рост — В3).
- **Между приложениями (step194):** по имени — те же правила, что с ядром;
  концы при старте — `Pipe.Create()` (`WriteEnd`/`ReadEnd`), `Process.Start(…,
  input:, output:)`; у запущенного `Pipe.Read()`, `Read<T>()`, `Write<T>()`,
  `WriteTo()` без имени — стандартные вход и выход (нет входа — пустой поток,
  нет выхода — печать на экран строкой вида). Писатели удобного слоя бросают
  `PipeException`. Оболочка: `a | b | c`. Только QEMU, один процессор;
  сообщение приложение → приложение: запись 25,5 + чтение 17,2 мкс под QEMU, 0,4 + 3,4 мкс на ноутбуке (step194).
- **Внешние данные (step197):** `Pipe.ReadBytes/WriteBytes` (`Stream`; `byte[]`
  и `string` как UTF-8 + LF, куски до 64 КиБ), `ReadText/WriteText`; экран
  печатает `byte[]` текстом, если это UTF-8 без управляющих, иначе размер и hex;
  необработанный обрыв стандартного конца — тихий выход 141. С step205 выход,
  закрываемый, пока на потоке идёт исключение (`using (writer)`, `WriteTo`,
  стадия KQL), обрывается, а не кончается: сосед видит сбой, а не конец
  потока (`PipeTransport.End`, служба `PipeBreak`; признак — голова цепочки
  исключений потока). Программы `READ`,
  `WRITE`, `CONVERT` (`--from json|jsonl|cbor|cborseq|lines|externalpipe`,
  `--to json|jsonl|cbor|cborseq|lines|externalpipe`; step206), оболочка
  `> файл`/`>> файл`, код конвейера — первая слева стадия с кодом не 0 и не 141.
  С step206 `> файл` хранит поток объектов как есть (externalpipe: описание
  трубы и блоки), `READ` отдаёт те же сообщения под тем же описанием, класс не
  нужен; `>>` — только тех же типов, иначе отказ; поток строк и `byte[]` —
  байтами. Формат 2 (step239) хранит и подсказки писателя («не для
  терминала»): `FETCH > f; READ f` показывает запись только в инспекторе, как
  сам FETCH; файлы формата 1 читаются. Пометка ставится на любую трубу вывода,
  не только на экранную. CBOR: документ (тег 55799, массив) и последовательность (RFC 8742);
  `byte[]`, `DateTime`, `Guid`, `float` переживают туда и обратно, `TimeSpan`
  — строкой.
  `Into<T>` из `Expando` (сужение с проверкой, строка → перечисление, `DateTime`/
  `TimeSpan`/`Guid` разбором). `Pipe.From/To(строка)` — через `SHELL.EXE -c`,
  `PipelineException` со стадией и кодом. Проверка — `DATATEST.EXE`. Жёлтое:
  только QEMU; файл слева от `>` и `<` не поддержаны; JSON экранирует
  не-ASCII (`\uXXXX`, как `JavaScriptEncoder.Default`).
- **Expando и правки на месте (step201):** таблица записей в порядке вставки
  и корзины (FNV-1a по UTF-16 — часть формата); скаляры без упаковки, род
  значения меняется; вид находит поле по корзине, индексы проверяются.
  Стадия `RawPipeReader.Edit` владеет принятым сообщением: `ExpandoEdits.Set/
  Remove` — на месте, в хвост блока, рост вдвое или сжатие (`EditCost`);
  `Set<T>` для чисел, bool и char — без упаковки. Проверки: AotTests (Expando
  в куче; pipe 20 — все четыре пути), PIPEPERF 7: правка существующей записи
  и удаление — ноль выделений; поиск не зависит от числа записей (4–256:
  ≈120–140 нс в куче, ≈750–870 нс видом под QEMU); 100 стадий по полю и 1 000
  добавлений/удалений — значения верны, блок ограничен. KQL `extend` над
  Expando пишет на месте; с step204 и над типом с полями: `extend Weight =
  Weight * 2` пишет число или bool в само поле сообщения (`View`), блок идёт
  дальше тем же адресом и типом, значение вне диапазона поля — ошибка
  (PROCTEST 18). Жёлтое: добавлять и удалять поля — только у Expando; у типа
  с полями на месте пишутся числа и bool, строка поля — новые сообщения;
  значения правки Expando — скаляры, строки, null (объект —
  `NotSupportedException`); замеры только под QEMU.
- **Порча кучи до барьера объяснена (step189)** — четыре ошибки поиска корней,
  см. §10 и `done/step189.md`; не труба.

### 🟡 `dynamic` без рефлексии (step193)

Поверхность компилятора в std (`std-no-runtime/Dynamic/CompilerSurface.cs`:
`CallSite<T>`, `Binder`, `CSharpArgumentInfo`, флаги, `ExpressionType`,
`RuntimeBinderException` — имена и значения .NET 8); свой связыватель
(`DynamicRuntime`); переходник на каждый тип делегата места вызова и таблицы
членов пишет генератор (`generators/Dynamic.Generator`); после компиляции
`Dynamic.Check` сверяет каждый `CallSite<T>` в IL с переходниками (SOSD100 —
ошибка сборки). `Expando` и вид (`View`) отвечают сами (`IDynamicObject`); вид
кэшируется по форме. Общий набор из 118 случаев совпадает с настольным .NET 8
(`tools/DynamicReference`). Проверено в приложениях; в ядре не гонялось. Жёлтое:

- **Нет вывода типов** обобщённого метода (`RuntimeBinderException`); с явными
  аргументами типа — только экземпляры, названные в местах вызова.
- **Запрещено анализатором:** `ref`/`out` (SOSD001), структура-переменная
  получателем вызова или записи по индексу (SOSD002), параметр обобщения в
  статическом типе операнда (SOSD003), именованные аргументы (SOSD004), тип,
  который сгенерированный код не может назвать — закрытый вложенный (SOSD005),
  больше 15 операндов (SOSD006).
- **Члены — только `public` и `internal` своей сборки,** в типах, которые
  генератор видит: свои, их базы и интерфейсы, закрытые обобщённые из
  исходника или `[assembly: DynamicTypes(typeof(…))]`; члены анонимных типов —
  через свидетеля. Методы расширения не связываются (как и в C#).
- **События не связываются:** `IsEvent` всегда «нет», `+=` — арифметика.
- **Нет:** `decimal`; запись в элемент массива структур со ссылками;
  многомерные массивы через `dynamic`; вариантные приведения (`List<string>` →
  `IEnumerable<object>`); наследование интерфейсов у получателя, типизированного
  интерфейсом; `Nullable<T>` — значение без подъёма пользовательских операторов.
- **Тексты ошибок** — как у Microsoft.CSharp там, где сверены набором; имя
  чужого типа без таблицы имён — `type@адрес`.
- **Цена:** приложение без `dynamic` не платит ничего; первые операции —
  +110 КБ образа. С step196 место вызова с 1–3 операндами — без массива
  аргументов; поле через `dynamic` ≈0,5–1 мкс под QEMU, выделение — только
  упаковка результата-числа (у Expando — ни одного); `bool` — кэшированные
  объекты.
- Попутно добавлены помощники ILC, которых не было ни в одном ярусе:
  `RhpDbl2ULng`, `RhpDblRem`, `RhpFltRem` (`fmod` из musl).

## 9. Self-modifying code: serializing instruction missing (QEMU-only correct)

### ⚠️ Patchers не делают pipeline flush после записи shellcode

**Симптом:** на QEMU TCG работает; на реальном x86 железе CPU может выполнить **stale prefetched bytes** функции, в которую только что записали shellcode. QEMU TCG re-reads инструкции каждый раз (interpreter), реальный CPU prefetches.

**Затронуто:** все patcher'ы в проекте, которые пишут shellcode в `.text` и **скоро** вызывают результат:

- `OS/src/Kernel/Memory/ByRefAssignRefPatcher.cs`
- `OS/src/Kernel/Memory/InterfaceDispatchPatcher.cs`
- `OS/src/PAL/SharpOSHost/ChkstkPatcher.cs`
- `OS/src/Hal/PortIoPatcher.cs`
- `OS/src/Boot/EH/CaptureContextPatcher.cs`
- `OS/src/Boot/EH/ThrowExPatcher.cs`
- `OS/src/Boot/EH/CallCatchFuncletPatcher.cs`
- `OS/src/Boot/EH/RethrowPatcher.cs`
- `OS/src/Boot/EH/CallFinallyFuncletPatcher.cs`
- `OS/src/Boot/EH/CallFilterFuncletPatcher.cs`
- `OS/src/Boot/BootStackSwitchPatcher.cs` (step104) — особо опасен, патчит и **сразу** вызывает.

**Корень:** Intel SDM Vol 3 §8.1.3 «Self-Modifying Code» требует serializing instruction (`cpuid` / `wbinvd` / `mfence`+`lfence` / cross-modify protocol) между записью байт и их execution. Без этого CPU может выполнить cached/prefetched stale bytes.

**Fix (отложено):** добавить `X64Asm.SerializeCpu()` (выполняет `cpuid` с eax=0) и вызывать после каждого patcher'а перед первым use. Альтернатива — `wbinvd` (тяжелее, но гарантия). Сейчас QEMU forgiving поведение скрывает баг.

**Поверхность нарушения:**
- Boot-time patchers — все вызываются один раз очень рано, типичный сценарий race'а минимальный (между write и call идёт много инструкций, prefetch успевает обновиться). Но **гарантии нет**.
- `BootStackSwitchPatcher` особенно — patch + immediate `fn(...)` через function pointer без задержки.

См. также аналогичную QEMU-vs-hardware проблему: `reference_aot_mmio_poll_hoist` (LICM с MMIO).

---

## 10. Kernel GC sweep — precise via NativeAOT GcInfo (step 110)

### ✅ `KernelGC.Collect()` теперь безопасно зовётся из любого места

Step 110 заменил conservative ScanStack на precise per-frame walker
который читает GcInfo blob который NativeAOT эмиттит на каждый
скомпилированный метод (в .xdata после UNWIND_INFO + EHINFO).

Pipeline:
1. **`GcContextSpill`** shellcode захватывает все 16 GP regs + Rsp + Rip
   в `Context*`, вызывает managed callback.
2. **`KernelGcPreciseWalk.RunFromCurrentFrame`** обходит frame'ы через
   `SehUnwind.VirtualUnwind` (применяет UNWIND_CODE'ы для размотки
   callee-saved + Rsp).
3. **`CoffMethodGcInfo`** для каждого PC находит RUNTIME_FUNCTION → 
   gcInfo blob.
4. **`CoffGcInfoDecoder`** декодит header + slot table + transitions,
   возвращает live slots at PC.
5. **`CoffGcInfoResolver`** для каждого live slot'а вычисляет pointer
   value (регистр через Context, stack — через Rsp+offset или
   FpBase+offset).
6. **`GcMark.MarkFromRoot`** обрабатывает каждый value с его
   существующими фильтрами (canonical, в heap, MT-not-in-heap).

`KernelGC.Collect()` по дефолту выбирает precise path когда
`KernelGcPreciseWalk.IsAvailable` (=`GcContextSpill` инициализирован
и `.pdata` смонтирована — то есть после Phase2). Раньше Phase2 (когда
ExecStubBuffer ещё не сконфигурирован) — fallback на conservative
ScanStack (только smoke-test-callers через `CaptureStackTop` discipline).

### ✅ Остальные потоки (закрыто; приложения — step169)

`KernelGC.MarkOtherThreadStacks` обходит каждый припаркованный поток от
контекста, оставленного переключением (`RunFromParkedThread`), а
вытесненный — дальше, через кадр прерывания (`RunFromInterruptFrame`).
С step169 тот же обход получает колбэк и отдаётся сборщику приложений
(`AppGcService.WalkRoots`).

Граница «приложение → ядро»: службы вызываются через переходники без
`.pdata` и GcInfo, и обход останавливался на первом из них — кадры
приложения у потока, спящего в `Sleep`, не обходились.
`AppServiceBuilder.TryUnwindServiceThunk` переступает переходник по его
форме. Любой новый обход, пересекающий эту границу (EH сквозь службу,
профайлер), должен делать то же.

Остаток: куча ядра собирается при отказе выделения и перед ростом, когда число
сегментов удвоилось (`CollectBeforeGrowing`, step194), но страниц сегментов не
отдаёт. Строки ядра с step203 — в управляемой куче (в `KernelHeap` — только до
`GcHeap.Init`, изнутри его критической секции и во время сборки).

### 🟡 Точный обход — и для `GC.Collect`, и для сборки при нехватке (pipe_plan.md, п. 2)

Раздел выше говорил, что `KernelGC.Collect()` выбирает точный путь, но хук
`GC.s_collectHook` (им пользуются `GC.Collect` и аллокатор при нехватке места)
стоял на `CollectConservative`. Тот сканирует только стек, на котором бежит, и
только ниже вершины загрузочного потока: на любом другом потоке и внутри службы
приложения (стек `0x7FFF…`) он не видел ни одного стекового корня, а стеки
остальных потоков не обходил вовсе. Теперь хук — `KernelGC.Collect`.

- **Кадры ядра под приложением.** Обход для кучи ядра останавливается на
  переходнике службы или первом кадре чужого образа (кадры приложений держат
  объекты приложения; образ вложенного родителя снят с отображения) и
  продолжается с каждого `JumpContext` потока (`ContinueBelowApps`): адрес
  возврата в `JumpStub.Run` и все регистры, которые ядро отдало заглушке.
  Ссылка на объект ядра, которую держат только кадры приложения, не видна —
  таких путей сейчас нет. Проба `Probes.KernelGcAcrossApp`: строка, живущая
  только в кадре `RunExternalApp`, переживает сборку из службы дочернего
  приложения (`[kgc-probe] … ok`).
- **Из прерывания не собирает.** `Thread.InterruptDepth` (счётчик на потоке,
  ведёт `Idt.Dispatch` для таймера); сборка внутри обработчика отказывает
  (`KernelGC.DeclinedInInterrupt`), аллокация, которая её просила, падает. Тот
  же счётчик не даёт ловушке из 4б свернуть приложение по исключению в
  обработчике.
- **Вытесненный поток** сканируется консервативно от точки остановки до
  `StackTop` плюс регистры кадра (`ScanInterruptedConservatively`); точно — только
  если остановлен не на своём стеке. Так же — кадр аппаратного сбоя, пока его
  исключение диспетчеризуется (step190, `ExInfo.FaultFrame`).
- Маркировщик приложений отбрасывает кандидатов с таблицей типа вне своего
  образа (`GcMark.MethodTableLow/High` из стартового блока) — как ядро с step169.
- **step193 — четыре потери корней, найденные `dynamic` под стрессом:**
  слоты `caller-SP` (аргументы, переданные через стек) читались от `Rsp +
  SizeOfStackOutgoingAndScratchArea` вместо SP вызывающего — теперь от SP
  после раскрутки кадра; тонкий заголовок GcInfo с флагом регистра базы
  оставлял регистр «никаким» (в стоке — RBP), и FP-относительные слоты таких
  методов не размечались вовсе; переполнение стека разметки (4096) молча
  отбрасывало подграфы — теперь проходы по куче, как `process_mark_overflow`;
  во время `catch`-фанклета обход обрывался на заглушке броска — теперь
  стек от места броска обходится из `ExInfo.ExContext`. Пропуск кадра,
  обрыв обхода приложения и упор в предел кадров печатаются (`[gc] …`).

### ⚠️ Кадр больше 4096 GC-слотов не обходится

`CoffGcInfoDecoder.MaxBuffered` = 4096: у кадра с большим числом слотов
обходчик печатает `[gc] frame with N GC slots not walked: its roots are lost`
и пропускает его — живые объекты кадра подметаются. Встретилось на
сгенерированном методе регистрации `dynamic` (step193, 4780 слотов; генератор
теперь режет его на куски). Огромный метод с сотнями временных ссылок упрётся
в то же.

### ✅ Стресс сборщика (step190)

`SharpOS.Std.NoRuntime.GcStress`: сборка перед каждым N-м выделением, обход
кучи до пометки и после прохода (кто сломал — программа или сборщик), заливка
умерших `0xCC`. Ядро — `KernelGC.Stress(N)` / `Probes.GcStressEvery`;
приложение — `AOTTESTS.EXE --gc-stress N K …` (K — ядро, проба op 11). Под ним
прошли: AotTests при N=1 (458 781 сборка), при K=1, `--pipe-stress` при N=K=1;
в autorun — проход с малым N. Найдено и закрыто: граф `Region.Lay` держался
только адресами; кадры под аппаратным сбоем не обходились (теперь —
`ExInfo.FaultFrame` + `MarkExceptionChain`); цепочка `ExInfo` теряла записи при
броске из catch; декодер `GcInfo` вис на кадре с >32 слотами; отказ барьера
byref не ловился. Подробно — `done/step190.md`.

### 🟡 Вытеснение под лаунчером (pipe_plan.md, п. 9)

Один процессор, модель `preempt_disable`: критические секции — участки
`Preemption.Suppress()`; вытесняется и ядро, и приложения
(`Probes.PreemptLauncher`; запасной `PreemptAppCodeOnly` — только код
приложений). Сверх уже размеченного добавлено: секции в очередях и реестре
планировщика, `NativeArena`; повторно входимая блокировка `Fat32` (не
`Suppress` — операции ждут диск); `ExInfoHead.s_head` переключается с потоком;
заголовок объекта пишется внутри критической секции аллокатора
(`GcHeap.AllocateObject/AllocateArray` — иначе сборка в другом потоке
возвращала только что выделенный блок в список свободных); потокобезопасный
запуск статических конструкторов (ждут владельца; внутри прерывания — прежнее
однопоточное правило); у приложений аллокатор и сборщик — секции на счётчике
ядра (`AppServiceTable.PreemptionDepthAddress`). В `DispatchEx` подавления нет
намеренно: состояние на стеке потока, а счётчик утекал, когда `finally`
бросал во втором проходе. Проба — три проверки вытеснения в `AotTests`. Для
SMP всего этого мало: нужны настоящие блокировки (pipe_plan.md, п. 10).

### 🟡 Выделение: контекст и сдвиг указателя, сборка без поколений (step208)

Объект до 2 КиБ берётся из контекста выделения — прогона обнулённой памяти
(до 32 КиБ: свободный блок целиком или нетронутый конец сегмента) — сдвигом
указателя. Остаток прогона всегда накрыт маркером свободного блока, поэтому
обходы кучи о контексте не знают; сбрасывается он в `BeginFreelistRebuild`
(иначе проход сборки отдаст его байты второй раз). Крупные объекты — прежний
путь через список свободных блоков. Пустые сегменты обычного размера приложение
ядру не отдаёт: отданное тут же просилось обратно. Сборка у приложения с
step214 — перед ростом, когда куча удвоилась (`CollectBeforeGrowing`, как у
ядра); до того — при исчерпании бюджета, и каждая стадия конвейера держала
весь бюджет мусором.

У приложений `RhpNewFast`/`RhpNewArray` сперва идут быстрым путём
(`GcHeap.TryAllocateFast`): секция — инкремент счётчика вытеснения по указателю,
без вызовов. Ядро — прежним путём (`GcHeap.Allocate`): у него хук «не внутри
прерывания».

Под WHPX (`PIPEPERF --micro` против той же `Micro.cs` на CoreCLR в QEMU):
`new` объекта из двух полей — 8,3–8,8 нс против 5–7, строка из 5 символов —
18–19 против 12–15. Массивам и словарям дороже проход сборки по всей куче:
поколений нет (donext).

---

## 11. Железо vs эмулятор: MMIO и HPET (step 149)

### ⚠️ Прошивка отдаёт HPET остановленным, но с выставленным ENABLE_CNF

**Симптом:** на железе `hpet=STUCK` — счётчик не двигается за 5M чтений. В QEMU/VBox не воспроизводится.

**Корень:** UEFI при teardown останавливает счётчик, **не** сбрасывая бит разрешения. `config |= 1` — no-op, запустить не может. Оживляет только цикл halt → counter=0 → enable (счётчик по спеке пишется только остановленным).

**Fix:** `Hpet.EnsureRunning()` — проверяет движение, один раз перезапускает. Зовётся из `Init` и **сразу после `ExitBootServices`** (до потребителей: AHCI-таймауты, `Stopwatch`, `TimerQueue`).

**Диагностика:** `[ebsx] hpet cfg0/cfg1/ctr/pte/caps` — `pte` бит 4 (PCD) отделяет stale-чтения от реально стоящего счётчика.

### ⚠️ Чтения статика вокруг выделения сворачиваются в одно

**Симптом:** тест меряет, во что обошлось выделение, — снимает счётчик до и
после `new byte[N]` — и разность всегда ноль. Выглядит как «работа не
выполнялась»: свободный список не тронут, сегмент не вырос, ничего не
произошло. На деле всё произошло.

```csharp
ulong before = GcHeap.FreelistProbeCount;   // чтение статика
byte[] big = new byte[4096];                // newarr -> helper
ulong delta = GcHeap.FreelistProbeCount - before;   // всегда 0
```

**Корень:** ILC моделирует `newarr`/`newobj` как выделение, которое **не пишет
пользовательские статики**. Это верно для любого аллокатора, кроме нашего:
`RhpNewArray` — наш собственный код, и счётчики ведёт он же. Компилятор об этом
не знает и сворачивает два чтения в одно.

Любой непрозрачный вызов между ними ломает сворачивание — отсюда самый
коварный признак: **добавление печати рядом «чинит» измерение**. Три подряд
неверных диагноза в step178 пришли отсюда; каждый раз прибор, поставленный
ближе к месту, менял результат.

**Fix:** геттеры диагностических счётчиков — `[MethodImpl(NoInlining)]`
(`GcHeap`, `GcSweep`). Невстраиваемый вызов свернуть нельзя. `volatile` не
годится: C# запрещает его для `ulong`.

**Правило для тестов:** если разность счётчика вокруг действия равна нулю, это
сначала подозрение на сворачивание и только потом на то, что действие не
выполнилось. Проверяется добавлением непрозрачного вызова — если разность
изменилась, виноват прибор.

### ⚠️ Счётчик HPET бывает 32-битным и обходится за 300 с (step177)

**Симптом:** на ноутбуке (`64bit=no`, 14.318 МГц) машина встаёт примерно через
полторы минуты работы лаунчера. Тики идут, дампы печатаются, все потоки в
`Waiting` и ни одно значение не меняется часами. В QEMU (`64bit=yes`) не
воспроизводится никогда.

**Корень:** `ReadCounter` читал 64 бита и утверждал в комментарии, что верхняя
половина нулевая. Верно ровно до первого обхода. Дальше всякое
`deadline = now + delta` указывает туда, куда счётчик уже не попадёт: `Sleep`,
`Monitor.Wait` с таймаутом, `WaitOnAddress`, `WaitForExit`, `ComputeDeadline`
CoreCLR (все его конечные ожидания), спины AHCI и xHCI, калибровка APIC.

**Fix:** эпоха в `Hpet.s_latch`, шаг — **знаковая** 32-битная разница
(`Hpet.Extend`); двигают её все читатели попутно и тик APIC раз в 64 такта.
Запас — половина диапазона (150 с). `TryForceRestart` обнуляет защёлку вместе
со счётчиком. **Не SMP-корректно** — нужен seqlock перед вторым ядром.

**Приложениям** мало сырого адреса: в хвосте `AppServiceTable` появились
`HpetCounterBits` и `HpetLatchAddress`, SDK-`Stopwatch` повторяет формулу и
защёлку только читает.

**Тесты:** `hpet.extend` / `hpet.wrap` (`HpetWrapProbe`, фаза 3 — драйвер поверх
буфера, два обхода за микросекунды) и `CheckClockWrap` в `AotTests`.

### ⚠️ MapFixed молча пропускал уже отображённые страницы

Firmware-унаследованные mapping'и (HPET, ECAM, framebuffer, ABAR) обходили `MapFixed` целиком (`if (TryQueryKernel(p)) continue;`) — атрибуты не применялись, включая бит записи. На 2 MiB-странице `TrySetKernelFlagsEx` кеш-биты не трогает (сиблинги могут держать код ядра) → нужен split.

**Fix:** `MapFixed(..., MemoryKind)` — `Normal` / `Device` (PCD|PWT) / `Framebuffer` (PWT). Для не-`Normal` флаги переустанавливаются принудительно; large page расщепляется через `Unmap` + `MapKernel`; после — `FlushTlbAll` + `wbinvd`.

**`wbinvd` обязателен:** пометить страницу uncached ≠ выбросить уже закешированное. Без него CPU продолжает отвечать из stale-строки. Стаб — `Cr3Accessor.TryInvalidateCaches()` (третий рядом с CR3 read/write, Iced+legacy compare). Это же даёт готовый serializing-инструмент для §9.

---

## 12. USB / xHCI (step 150)

### ✅ Свой xHCI-стек: клавиатура как системный ввод, флешка как Disk

Красть неоткуда: в донорах из `gc-experiment/usb/` **ноль** файлов с xHCI (все
микроконтроллерные). Транспорт написан по спеке; для сверки годится Haiku (MIT),
Linux `xhci*.c` — табу (GPL).

**Работает:** передача владения от прошивки (до неё порты обслуживает SMM и
перетирает наши записи), сброс, кольца команд/событий, scratchpad, сброс порта,
`Address Device`, управляющие передачи, HID boot-протокол → set-1 scancodes
(`ScancodeSource` — все 5 потребителей ввода не тронуты), BOT+SCSI → `UsbDisk`.

**Гочи:**
- MMIO-регистры читаются только на естественной ширине: `HCIVERSION` как ushort
  по +2 даёт 0 (QEMU не декодирует sub-dword) — читать dword целиком.
- Биты изменений `PORTSC` — write-1-to-clear: read-modify-write разрушителен.
- Порт USB 2.0 приходит connected, но disabled — обмена нет до сброса порта.
- Input context очищать перед `Configure Endpoint` (остатки от `Address Device`
  применятся повторно).
- HID шлёт **состояние**, не события: make/break восстанавливать диффом отчётов.
- Один запрос чтения в полёте на устройство, иначе выстрел пачкой.
- `-Usb` без `-NoPs2` уже ломал ввод: QEMU при `usb-kbd` шлёт клавиши туда, а
  шелл читал только i8042.
- Сбой команды BOT лечится только восстановлением (step208): STALL в данных — снять
  HALT и дочитать статус; остальное — Reset Recovery (класс-сброс, CLEAR_FEATURE на
  обе трубы; на хосте Reset Endpoint из Halted, иначе Stop + drop/add, чтобы
  сбросить toggle). Без этого первый таймаут рассинхронизирует устройство до
  перезагрузки: диск «пуст», каждая команда ждёт таймаут.
- **Сканкоды читает из железа только насос ввода** (step212). `ScancodeSource.TryReadScancode`
  при пустом кольце лез в железо сам, параллельно с `InputPump`: код, взятый насосом,
  но ещё не положенный в кольцо, обгонялся следующим (отпускание Shift раньше своей
  клавиши), а очередь `UsbKeyboard` без защиты делили два потока. Быстрый набор
  выходил с Shift не на тех клавишах и пропусками, серия Backspace — мусором. Теперь
  после старта насоса читатели берут только кольцо; `Push` под `Preemption.Suppress`.
- `SYNCHRONIZE CACHE` отвечает, когда носитель записал всё: таймаут статуса 60 с,
  а не 5. Под QEMU с `cache=writeback` первый сброс ждал, пока хост сбросит весь
  образ (2,8 с); `run_build.ps1` ставит `cache=unsafe`.

**Прерывания (step210):** interrupter 0 на MSI или MSI-X, как только local APIC наш;
`TryWaitEvent` спит, пока кольцо событий пусто (§16). Без MSI — опрос, как раньше.

**Не поддержано:** хабы, мышь (кольцо событий одно на все устройства — нужны
очереди по слотам), передача > 64 KiB. На железе — §14, §15:
флешка за хабом не видна, система останавливается с сообщением о диске.

### 🟡 FAT32: запись

`Fat32.TryCreateFile` — цепочка кластеров + запись каталога. Только 8.3: reader
принципиально не фабрикует короткое имя из длинного (§ `feedback`/FAT-инвариант),
значит и writer не вправе. Запись зеркалится во **все** копии FAT; верхние 4 бита
записи FAT сохраняются; дата из CMOS (нулевые поля = месяц 0 → невалидно), эпоха
FAT = 1980, не `FILETIME`/1601.

Рост файла, длинные имена — step197. step208: удаление, каталоги,
переименование и перенос, рост каталога (`Fat32Remove.cs`, `Fat32Create.cs`),
запись в любое место и `SetLength` (`Fat32Files.cs`), регистр 8.3, FSInfo
(`Fat32FsInfo.cs`), сброс кэша устройства, кэш секторов (`CachedDisk.cs`).
**Нет:** атрибутов (только чтение, скрытый), времени создания и доступа на
запись, FAT12/16 на запись, нескольких томов.

---

## 13. Видеопамять — только для записи (step 151)

### ⚠️ Чтение из framebuffer'а может быть в 50 раз медленнее записи

Замер `FbPerfProbe` на трёх машинах:

| | fill | scroll (read+write) |
|---|---|---|
| QEMU | 2071 MiB/s | 3622 MiB/s |
| ноут | 264 | 622 |
| десктоп | 199 | **4** |

Прошивка размечает область как uncacheable через MTRR — это **сильнее** наших PTE,
`MemoryKind.Normal` там ничего не даёт. Симптомы: секундная развёртка терминала,
неиграбельный DOOM. В эмуляторе не воспроизводится (обычная RAM).

**Правило: любое «прочитать и переложить» внутри экрана — баг**, даже когда выглядит
оптимизацией. Было три места: прокрутка терминала (перенос пикселей), DOOM
(`rep[x] = dstRow[x]` при размножении строки — ~5 MiB чтений на кадр), `FbConsole.Checksum`
(оракул, помечен как последний читатель).

**Fix:** рисовать из своего состояния. Терминал перерисовывает знаки, DOOM собирает строку
в RAM. Выбор пути — **по измерению** (`FbPerfProbe.ScrollMibPerSecond < 100`), не по догадке.

**PAT/WC:** единственное направление, в котором MTRR-разметку можно ослабить — в сторону
write-combining (`MemoryTypes`, PAT-запись 1 = WC). Включать **только** там, где чтения
измеренно мертвы: WC ускоряет запись и добивает чтение. Сквозная запись (step 149) и WC
«всем подряд» — обе делали хуже, пока экран читался.

### ⚠️ GOP SetMode убивает раннюю консоль

Консоль прошивки привязана к её режиму; после `SetMode` она рисует в никуда, а нашей ещё
нет → немая загрузка без единой строки. Переключать **только** если текущий режим больше
предела (`Probes.DisplayMax*`).

`virtio-vga` в QEMU не годится: нет линейного буфера, кадр обновляется командой передачи —
post-EBS это развёртка. `bochs-display` + EDID.

---

## 14. PCI/USB на реальном железе (step 151)

- **Шины обходить через мосты**, не диапазоном: AMD-контроллер (`dev 0 func 3`) сидел за
  мостом вне 0..7 — устройства для нас не существовало. Плюс: все сегменты MCFG, границы
  шин сегмента, переполнение таблицы не обрывает скан.
- **Загрузочный носитель спрашивать у прошивки** (`BootMedium`, device path до EBS) —
  авторитетно, дешевле перебора.
- **Несколько xHCI одновременно**: на десктопе флешка и клавиатуры на разных контроллерах.
- **События xHCI фильтровать по слоту**: transfer event у клавиатуры и у диска одного типа,
  без фильтра нажатие завершает чтение с диска.
- **Дескриптор устройства — в две фазы** (8 байт → `Evaluate Context` → 18): иначе
  transaction error на железе.
- **`REQUEST SENSE` обязателен**: свежее USB-устройство не отвечает, пока не спросят причину.
- **Наличие контроллера ≠ наличие носителя**: в q35 AHCI есть всегда; критерий — читается
  ли LBA 0.

---

## 15. Железо: ноутбук и ПК (step 172)

- **Аллокатор при неудаче не отдаёт общий объект.** `FastAllocateString` до кучи возвращал
  замороженный `String.Empty` из .data; вызывающий писал в него на месте, вендор прошивки
  "American Megatrends" затёр литерал `"\n"`. Теперь: до кучи — `Panic`, неудача —
  `OutOfMemoryException`, отрицательная длина — `OverflowException`.
- **OOM как в NativeAOT**: исключение создаётся сразу после `GcHeap.Init`
  (`GcHeap.PrepareOutOfMemory`, ядро и PE-приложения); бросается свежее, при неудаче —
  заготовка. Потолок одного выделения — 0x7FFF0000.
- **Прошивка защищает образ**: новые AMI/EDK2 отображают код RO, данные NX — первая запись
  патчера фолтит в обработчик прошивки, экран чёрный. `UefiImageProtection` снимает защиту
  через `EFI_MEMORY_ATTRIBUTE_PROTOCOL`, без него — правкой таблиц страниц (CR0.WP снят).
- **Загрузочный диск — только названный прошивкой** (`BootMedium`: USB 3/5, SATA 3/0x12 с
  портом, NVMe 3/0x17). SATA — ровно тот контроллер и порт; NVMe и неизвестное — нет диска.
  Угаданный диск был разделом прошивки диска Windows. Без диска лаунчер и CoreCLR не
  стартуют, причина — одной строкой (`BootDisk.MissingReason`).
- **COM1 без чипа не трогать**: запись в отсутствующий порт на AM5 — ~99 мкс на знак.
- **FH3 C++ catch** (`__CxxFrameHandler3`) до step172 не ловил ничего: IP-to-state map —
  RVA образа, а не смещение в функции. Починен вместе с catch-фанклетами, `throw;`,
  исключениями из catch и деструкторами при размотке (`done/step172.md` §6).

---

## 16. Тик и ожидания (step 173)

- **Любое ожидание квантовано тиком** (`Probes.TimerHz`, 1000 Гц; было 100): разбуженный
  поток только встаёт в очередь и бежит, когда будивший заблокируется или придёт тик;
  простой — HLT до прерывания, а прерывание одно — тик; `Sleep(1)` = до следующего тика;
  активация для остановки потока под сборку доставляется на тике. При 100 Гц это давало
  фиксированные 10 мс там, где ждут: задачи, эхо клавиш.
- **Вытеснение включено** на время сессии CoreCLR при загрузке
  (`Probes.PreemptHostedSession`) и для лаунчера с программами
  (`Probes.PreemptLauncher`, `Phase5_Apps`).
- **Профайлер сэмплирует на тике**: событие короче 1/TimerHz он не видит.
- **Потоки приложения умирают с ним** (step174, с step194 — с процессом): `EndProcess`
  снимает рабочие потоки (`EndProcessThreads`: `RequestKill` и ожидание), поток уходит
  через `JumpStub.LeaveApp`. Стек в слоте, ядерная половина, страж и контекст
  возвращаются (`ReapDead`); у потоков ядра и хостовых CoreCLR — нет.
- **Засыпание атомарно с проверкой**: `AddressWait.WaitOnAddress` и `Scheduler.Sleep`
  ставят поток в очередь под `Suppress`; иначе тик между проверкой и постановкой теряет
  поток или пробуждение. Ожидание с таймаутом — сон на таймере, не цикл с `Yield`.
- **Подстройка частоты тика** правит только устойчивую ошибку (окна согласны) и проверяет
  правку: разброс окон — потерянные тики QEMU, их «исправление» раскручивало машину до
  47 тыс. прерываний в секунду.
- **Счётчики планировщика по прогону**: `sched.switches`, `sched.halt.*` (простой до
  прерывания), `sched.sleeps`, `sched.spawn.*`, `wait.address.*`, `wait.wakes`.

### 🟡 Прерывания устройств и сон драйверов (step210)

- **MSI/MSI-X** (`Hal/Msi.cs`): список возможностей PCI, адрес local APIC, вектор с
  0x30 (`DeviceIrq`, до 8 источников), INTx выключен. Включается, когда APIC наш
  (после ExitBootServices); раньше — опрос. IOAPIC не поднят: устройства без MSI
  остаются на опросе.
- **AHCI:** прерывания порта (`PxIE`: D2H, PIO/DMA setup, SDB, ошибки). Команда
  ждёт во сне до прерывания (`IrqWait`), команды разделяет замок, а не запрет
  вытеснения.
- **xHCI:** при MSI/MSI-X контроллер сам сбрасывает `IMAN.IP` — обработчик будит
  по вектору, не по IP. `ERDP` пишется с EHB, иначе следующих прерываний нет.
  Флешка, клавиатура, CDC и CTAP делят замок контроллера (`XhciController.Enter`).
- **Пробуждение не из обработчика:** обработчик ставит бит, планировщик забирает
  их одним `xchg` в `DequeueRunnable` и будит обычным путём. Очереди планировщика
  защищены запретом вытеснения, а не прерываний: правка их из обработчика ломала бы
  очередь посреди `EnqueueRunnable`.
- **Замок драйвера реентерабелен для владельца** (`OwnedLock`): операции FAT32
  зовут друг друга под одним замком.
- **Журнал загрузки (step238)** — обычный файл `\sharpos\bootlog.txt`, создаётся
  заново при каждой загрузке и растёт по мере записи, размер в каталоге верный.
  Печать только ставит знак в очередь 64 КиБ; поток ядра раз в 50 мс пишет
  очередь и синхронизирует файл (данные, FAT, размер), выключение — ещё раз
  перед питанием. Вывод полноэкранной программы (альтернативный экран) в журнал
  не пишется. Сбой теряет не больше 50 мс; не поместившееся в очередь
  отмечается строкой `[bootlog] N bytes lost`. Предел — 16 МиБ. С step239 строка
  копится в буфере своего потока и встаёт в очередь целиком (8 потоков разом);
  USB-порт стенда сбрасывает тот же поток (до этого — только первые 512 байт). До step238 файл
  предразмечался (16 МиБ пробелов, 1 МиБ без тестов) и писался секторами, а с
  step210 после монтирования до диска не доходило ничего: запись из печати
  откладывалась всегда.
- **`SpinYieldLock`** при занятости зовёт `Scheduler.Idle`: ждущий блокировки FAT32,
  пока владелец спит в драйвере, уходит в HLT до прерывания, а не крутится.
- **Из обработчика прерывания и из критической секции диск не пишется:**
  `BootLog` только ставит строку в очередь, `IrqWait.Sleep` там не спит и не уступает
  (драйвер опрашивает). Уступка из тика до EOI усыпляла поток навсегда, а
  уступка внутри стоп-мира сборки приложения давала другому его потоку выделить
  объект, который разметка уже прошла, — его подметали под чтением файла.
- Проверка: проба `[diskyield]` — во время чтения 9,4 МБ поток-счётчик получает
  процессор (AHCI и USB); итог прогона — `device interrupts …, sleeps …, wakes …` в
  строке `[fs] device cache flushed`.
- Под QEMU команда AHCI обычно завершается раньше, чем драйвер засыпает: за
  батарею ~110 тыс. прерываний и ~1,8 тыс. снов.
- **Не сделано:** очередь команд (одна команда в полёте), NCQ, прерывания у
  драйверов без MSI, пробуждение без ожидания следующего прохода планировщика
  (занятый поток отдаёт процессор разбуженному на ближайшем `Yield` или тике).

### 🟡 Без прошивки после ExitBootServices (step210)

- **Хвост IDT:** векторы 32–255, кроме наших, ведут на одну заглушку —
  счётчик, первые восемь в лог с RIP (`[idt] unexpected interrupt`), EOI, возврат.
  Раньше там оставались скопированные записи прошивки.
- **Выключение:** ACPI S5 (PM1a/PM1b_CNT из FADT, SLP_TYP из пакета `\_S5_` в
  DSDT, разобранного по форме байтов, без интерпретатора AML; SCI_EN через
  SMI_CMD при нужде), затем сброс через 0xCF9 и через 8042 (0x64), UEFI
  `ResetSystem` — последним. Проверено под QEMU с `-no-shutdown`: машина в
  `paused (shutdown)` без сброса процессора — выключил S5.
- **Не сделано:** блоки PM1 в памяти (только порты), регистр сброса ACPI из FADT,
  отдельная команда перезагрузки, другие состояния сна.

---

## 17. Часы и таймауты (step 182)

- **`DateTime.UtcNow` идёт только в приложениях, и только монотонно.**
  `System.DateTime.Clock.Install` до step182 не вызывался **нигде**: `UtcNow` всегда
  отдавал `MinValue`. Теперь `AppRuntime.Initialize` ставит источник поверх того же
  HPET, который уже питает `Stopwatch`. Эпоха — `MinValue` плюс аптайм: настоящей даты
  приложению никто не отдаёт, службы времени в таблице нет. Интервалы верны, число — нет.
- **В ядре `DateTime.UtcNow` по-прежнему константа.** Источник там не подключён; ядро
  время читает через `Hpet`/`PerfCounters`, а не через `DateTime`.
- **Следствие, которое это чинит: таймауты Terminal.Gui не срабатывали никогда.**
  `MainLoop` считает срок как `(DateTime.UtcNow + span).Ticks` и сравнивает с
  `DateTime.UtcNow.Ticks`; при неподвижных часах срок недостижим. Молча: ни исключения,
  ни сообщения — обработчик просто не вызывается. Всё, что в библиотеке живёт таймаутом
  (анимация, отложенная работа, ожидание без блокировки цикла), до step182 было мертво.
- **Условие в пути вывода исполняется с первой строки ядра.** `OutputRouting.SinksFor`
  зовётся на каждый символ, в том числе до материализации GC-статик, поэтому всё, до чего
  оно дотягивается, обязано быть примитивным статиком (§1). Чтение ссылочного
  `TerminalConsole.s_terminal` до проверки `s_ready` останавливало загрузку сразу после
  строк `[uefi]` — они идут в ConOut напрямую и потому были последним, что видно.

## 18. USB: что стек ещё не умеет (step 182)

- **Горячего подключения нет.** Шина перечисляется один раз, `UsbBus.Start` из
  `PostEbsBoot`; наблюдателя за изменением состояния портов в стеке нет.
  Переподключение любого устройства (в том числе перепрошивка ключа — для шины это
  отключение и подключение) оставляет устаревший слот: управляющие передачи в него не
  отвечают, дескриптор не читается. Лечится только перезагрузкой.
- **Опрос конечной точки не отменяет свою же передачу.** Чтение CDC держит один запрос в
  полёте между опросами (`ReadOutstanding`/`ReadPending`, как у HID) и читает в свою
  страницу DMA. До step182 каждый пустой опрос стоил Stop Endpoint + Set TR Dequeue — два
  круга по командному кольцу, 25 раз в секунду; это съедало всё время простоя машины
  (`[idlewait] usb` ≈ 1.07e9 тиков за окно) и выглядело как медленная перерисовка
  полноэкранной программы. Счётчик `usb.abort.*` теперь показывает такие отмены отдельно
  от ожиданий.
- **Стащенное завершение несёт длину.** Событие, поглощённое чужим ожиданием, помечается
  на конечной точке вместе с остатком: для клавиатуры это не важно (отчёт фиксированный),
  для последовательного порта чтение трёх байт в 512-байтовый пакет отдало бы 509 байт
  мусора.

---

## 19. CBOR и поверхность, которую он потребовал (step 183)

- **`System.Formats.Cbor` есть**, порт из dotnet/runtime 8.0 в родном
  пространстве имён. Читает и пишет; `Ctap2Canonical` работает — ответ
  аппаратного ключа на `getInfo` прошёл строгий режим с первого захода.
  **Запись ни разу не исполнялась**: собирается, первым потребителем будет
  `makeCredential`.
- **Сервисные исправления до 8.0.34** (step256): вложенность глубже 64 —
  `CborContentException` (как upstream, предел — AppContext-данные
  `System.Formats.Cbor.CborReader.MaxDepth`; у нас их не задать, всегда 64),
  ключи карты хешируются Marvin.
- **Вырезано** (перечислено в заголовке каждого файла): `Read/WriteHalf` и
  `HalfHelpers` — нет `System.Half`; `Read/Write` для `BigInteger`, `decimal`,
  `DateTimeOffset` — нет этих типов; конструктор сериализации у
  `CborContentException`. Механизм тегов оставлен: он от вырезанного не зависит.
  Половинная точность **читается** — разбор binary16 написан руками, без типа.
- **Появилось в std** ради этого порта и годится всем: `Memory<T>` /
  `ReadOnlyMemory<T>` (только на массиве — ни строк, ни `MemoryManager`; позже — строки, с step224 — и `MemoryManager`),
  `SpanAction<T,TArg>`, `HashCode` (FNV-1a, **не** xxHash, зерно не случайное),
  `MemoryExtensions.SequenceCompareTo`, биты `BitConverter`
  (`Int32BitsToSingle` и три парных), `Interlocked.Exchange<T>`,
  `HashSet.RemoveWhere`, `ArrayPool.Create`, `DecoderFallbackException` и
  `EncoderFallbackException`, четыре перегрузки `Encoding` со спанами.
- **`UTF8Encoding` умеет строгий режим**: конструкторы с флагами и настоящая
  проверка — сверхдлинные формы, суррогаты, выход за последнюю плоскость,
  обрывы. По умолчанию по-прежнему подмена на U+FFFD, как в BCL.
- **SHA-256 переехал в std** (`Security/Sha256.cs`): потоковое
  `SharpOS.Std.Security.Sha256` для моста к форку и
  `System.Security.Cryptography.SHA256.HashData` для всех остальных. В ядре
  прежнего файла больше нет.
- **P-256 нет вообще.** Из-за этого недоступны: проверка подписи аттестации и
  протокол clientPIN (ему нужен ECDH). Ключ с установленным PIN ответит на
  `makeCredential` кодом `0x31` или `0x36`, и это не поломка, а отсутствующая
  возможность.

---

## 20. 🟡 Форматирование чисел — порт BCL (release/8.0)

Неполно: культура только инвариантная; нет обобщённой арифметики, `Rune`; разбор чисел — старый, только десятичный;
форматирование читает статик `NumberFormatInfo` и не годится до материализации
статиков (кроме неотрицательных целых без формата).

- **`ToString` / `TryFormat` примитивов — настоящий BCL .NET 8**
  (`gc-experiment/dotnet-runtime-8.0`, v8.0.27). `std-no-runtime/Number/`:
  `Number.Formatting` — как в .NET 8, обобщённый по `TChar` (`char` — UTF-16,
  `byte` — UTF-8): B/C/D/E/F/G/N/P/R/X и пользовательские шаблоны
  `"#,##0.00;(#)"`; `Grisu3` + `Dragon4` + `BigInteger` + `DiyFp`,
  `NumberFormatInfo` (с UTF-8-аксессорами), `ISpanFormattable`,
  `IUtf8SpanFormattable`, внутренние `IUtfChar<T>` и `ValueListBuilder<T>`,
  `System.Numerics.BitOperations` (с `Crc32C`), `FormattingHelpers.CountDigits`,
  `System.Index`. Byte…UInt64, IntPtr/UIntPtr, Single, Double реализуют
  `IFormattable`, `ISpanFormattable`, `IUtf8SpanFormattable`; Char и Byte —
  `IUtfChar`. Члены — в одном файле `Number/Primitives.Formatting.cs` для обоих
  ярусов, сами структуры в двух `MinimalRuntime.cs` объявлены `partial`.
- **Статические абстрактные члены интерфейсов работают:** в `RuntimeFeature`
  обоих `MinimalRuntime.cs` объявлен `VirtualStaticsInInterfaces` (без него
  CS8919), ILC 8 разрешает вызовы на точных инстанциациях.
- **Культура одна — инвариантная**, и её данные — исходные инициализаторы
  `NumberFormatInfo`: `"Infinity"` / `"-Infinity"` / `"NaN"`, валюта `¤`,
  проценты `"50 %"`. `CultureInfo.NumberFormat` и `GetFormat(typeof(...))`
  есть; для `typeof` в ядро перенесён `Type` из app-SDK (только тождество).
- **`decimal` (step198)** — порт `System.Decimal` + `DecCalc` .NET 8:
  арифметика, округления, `Parse`/`TryParse`, форматы `FormatDecimal`;
  `Math.Round/Floor/Ceiling` для него. Проверки — `CheckDecimal` в AotTests (17).
- **`Int128`/`UInt128`** — порт .NET 10 (`std-no-runtime/Int128.cs`,
  `UInt128.cs`; ради Okojo, `toFixed`): арифметика, деление (`X86Base.X64.DivRem`),
  сдвиги, преобразования, `BigMul`, форматирование `FormatInt128`/`FormatUInt128`
  .NET 8, разбор — парсерами release/7.0 (UTF-16). 🟡: без интерфейсов generic
  math и `CreateChecked<TOther>` и прочих обобщённых членов, без разбора из UTF-8.
- **Вырезано:** форматирование `Half` (печатается как `float`); аппаратные ветки `BitOperations` (нет
  `Intrinsics.X86/Arm/Wasm`, работает штатный программный путь); база
  `IBinaryInteger<T>` у `IUtfChar` (семейства generic math нет, форматтер
  зовёт только `CastFrom`); `CultureData`; проверка `NativeDigits` по таблицам
  Unicode; `System.Text.Rune` в UTF-8-пути одиночного символа (кодируется
  руками, байты те же). `MemberwiseClone` / `Array.Clone` нет —
  `NumberFormatInfo.Clone` копирует поля руками. Разбор целых
  (`Number.Parsing`) **не** портирован — их `Parse` остался прежним, десятичным;
  плавающая точка портирована (см. ниже, `double/float.Parse`).
- **Поменялся вывод `double`/`float`:** по умолчанию кратчайшая строка,
  возвращающая то же число (`0.1+0.2` → `0.30000000000000004`, `1e20` →
  `1E+20`), а не прежние 6 знаков после точки. Неверный формат бросает
  `FormatException`, а не печатает число как есть.
- **Ранняя загрузка:** таблицы — данные образа (`ReadOnlySpan<T>`, u8-литерал,
  span поверх строкового литерала) или `switch`; кэш строк малых чисел
  (`s_smallNumberCache`) не перенесён — это GC-статик на пути
  `int.ToString()`. Поэтому неотрицательные целые статиков не трогают.
  Отрицательные числа, форматные строки и плавающая точка читают
  `NumberFormatInfo.InvariantInfo` (ленивый статик) — до `GcStaticsMaterializer`
  их звать нельзя. Консоль ядра печатает через
  `SharpOS.Std.NoRuntime.NumberFormatting`.
- **Попутно появилось в std:** `string` → `ReadOnlySpan<char>` (неявное
  преобразование), `string.CopyTo/TryCopyTo(Span<char>)`, кортежные
  `Math.DivRem`, `BitConverter.DoubleToUInt64Bits` и три парных,
  `double/float.IsFinite/IsNegative/…`, `uint.Log2`, `uint/ulong.LeadingZeroCount`,
  `Encoding.TryGetBytes`, `NumberStyles.AllowBinarySpecifier/BinaryNumber`,
  `ICloneable`, `DigitShapes`, `System.Index`, внутренний `System.ThrowHelper`,
  `ArgumentException.ThrowIfNullOrEmpty`; `ArgumentNullException.ThrowIfNull`
  теперь бросает, а не зависает.
- **`RhpStackProbe` в ядре:** у `Dragon4` кадр больше страницы, ILC зовёт пробу
  стека. Как у приложений (`StackProbeStub`) — экспорт с телом-заглушкой, которое
  `ChkstkPatcher` заменяет на `ret` вместе с `__chkstk`: защитных страниц нет.
- Проверки: `std: format …` в `StdSurfaceProbe` (в том числе `B` и UTF-8),
  `string.Format` в `NativeAotProbe`, десять `format …` в AotTests.

- **Разбор `double`/`float` — порт BCL** (для `System.Text.Json`): `Number.Parsing`
  (половина с плавающей точкой: `NumberStyles`/`NumberFormatInfo`-сканер, NaN/Infinity)
  и `Number.NumberToFloatingPointBits` взяты из **release/7.0** — в 8.0 они обобщены
  по `IBinaryFloatParseAndFormatInfo<TFloat>` (generic math, его в std нет), результат
  тот же. `double/float.Parse/TryParse` со всеми перегрузками BCL. Вокруг: `Utf8Parser`,
  `Utf8Formatter` (поверх UTF-8-пути `Number.Formatting`), `Base64` (скалярно, без
  Avx2/Ssse3), `StandardFormat`, `HexConverter`, `IBufferWriter<T>`/`ArrayBufferWriter<T>`,
  `OperationStatus`, `Math.BigMul`. Целые `Parse` по-прежнему старые.

---

## 21. 🟡 Звук (step246, step247)

- **Intel HD Audio** (класс PCI 04/03 — QEMU `ich9-intel-hda` + `hda-output`,
  `run_build -AudioCard hda`, по умолчанию): `Hal/Audio/Hda/`, порт драйвера
  SerenityOS (BSD-2). CORB/RIRB, дерево кодека, поиск в ширину от подключённого
  выходного пина (line out, динамик, наушники) до ЦАП, питание, усилители на 0 дБ,
  EAPD; 48 кГц (иначе 44.1). Поток без прерывания — тот же доливающий поток, что у
  AC'97, по позиции LPIB. Пробуется первым, AC'97 — если HDA нет.
- **AC'97** (Intel ICH 8086:2415 — QEMU `-device AC97`, `run_build -Audio` /
  `-AudioWav <файл>`): `Hal/Audio/Ac97.cs`, порт MOOS. 48 кГц, стерео, 16 бит. Без
  прерывания: поток ядра раз в 5 мс доливает кольцо из 32 буферов по 21 мс на 4 вперёд
  (~85 мс задержки) и гасит проигранные — пропуск слышен как тишина.
- **PC speaker** (step248): канал 2 PIT, порт 0x61; `Console.Beep` (BCL), служба
  `Speaker`, `beep`. Сам динамик не обнаружить — проверяется только, что канал 2
  считает. Тон гасит ядро по сроку.
- **Приложениям:** службы `AudioWrite`/`AudioControl`, в SDK `SharpOS.AppSdk.Audio`
  (`Write(ReadOnlySpan<short>)`, `SampleRate`, `QueuedFrames`, `FreeFrames`, `Clear`);
  `tone [HZ [MS]]`. Не ждёт: берёт, что влезло в очередь (128 КиБ, ~680 мс).
- **Микшер** (step250): до 16 потоков, каждый со своей очередью и процессом,
  сумма с ограничением; потоки закрываются с процессом. `AudioWrite` — поток
  процесса по умолчанию, `AudioStream` (SDK) — дополнительные.
- **Программы со звуком** (step249–250): DOOM — эффекты (`SharpSound`) и музыка
  (`SharpMusic`: MeltySynth + TimGM6mb, свой поток); Fami — APU с пересчётом в
  частоту карты и подстройкой по очереди; TriCNES звук не генерирует.
- **Железо** (step250): ноутбук Ryzen 3 7320U — Realtek ALC236 на аналоговом
  контроллере AMD, встроенный динамик; HDMI-контроллер видеоядра пропускается.
- **Жёлтое:** только 48 кГц (пересчёт частоты — у программы); громкости потоков нет
  (каждая программа сама); маршрут один — первый подходящий пин (динамик), без
  переключения на наушники по гнезду. Буферы AC'97
  ниже 4 ГиБ: драйвер отказывается («memory above 4 GiB»), если страницы выданы
  выше. Кодеки с особенностями (GPIO-усилители, вендорские глаголы) не учтены — на
  стенде (ALC236) не понадобились.

---

## Быстрый протокол при встрече новой проблемы

1. Добавить минимальный repro в `NativeAotProbe.cs`.
2. Запустить. Если `#GP` → смотреть RAX/RCX на crash site. Non-canonical high bits (`0xF...`, `0x08_F...`) — обычно ILC-emitted helper не найден.
3. Для помощника — искать в `dotnet-runtime/src/coreclr/nativeaot/` по имени класса из error message или по эвристикам (`Rhp*`, `Rh*`).
4. Если helper нельзя добавить (как ClassConstructorRunner) — переписать код под workaround, добавить пункт сюда.

---

*Этот документ обновляется при каждой новой найденной проблеме. Источник правды по части "что нельзя" в нашей среде.*
