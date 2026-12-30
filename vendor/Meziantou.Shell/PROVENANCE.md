# Meziantou.Framework.Language.Shell

Разбор сценариев оболочки в дерево: POSIX sh, bash, zsh, PowerShell, cmd. На нём
стоит язык `SHELL.EXE` (`apps_native/Shell/Language.cs`), диалект — bash.

- Откуда: https://github.com/meziantou/Meziantou.Framework
- Лицензия: MIT (`LICENSE`)
- Снимок: коммит `b16f359315d61eb7155ef7ee22eee7c96f34a3d6`, 2026-12-30 (пакет 3.0.15)
- Взято: `src/Meziantou.Framework.Language` и
  `src/Meziantou.Framework.Language.Shell` целиком
- Подключение: `Meziantou.Shell.props`, исходниками, как и всё у приложений

## Почему не ShellSyntaxTree

ShellSyntaxTree, стоявший здесь до step236, — анализатор безопасности: он
отказывается от `if`, `while`, `x=1`, `[`, `{ }`, потому что не может доказать их
свойства. Для исполнителя это тупик. Этот разборщик даёт дерево всего языка.

## Что не исключено

Половины PowerShell и cmd компилируются: ничего, чего нет у нас, они не требуют.
`SHELL.EXE` от замены разборщика почти не вырос (1,37 МБ).

## Правки (`SharpOS cut:` в файле)

`Syntax/InternalSyntax/SyntaxFactory.cs`:

- `FrozenDictionary` → `Dictionary`: `System.Collections.Frozen` в std нет; две
  таблицы на десятки записей, собираются один раз. Порт Frozen ради них не окупается.
- `Enum.GetValues<SyntaxKind>()` → цикл от `None` до последнего вида: метаданных
  перечислений у нас нет, вызов вернул бы пустоту и молча оставил таблицу пустой.
- `FrozenDictionary.AlternateLookup<ReadOnlySpan<char>>` (step259) → сравнение спана
  с семью ключами таблицы пробелов, тоже без выделения: `AlternateLookup` — API
  .NET 9, std портирована с 8.

## Обновления

- step259: `aebd59e` → `b16f359` (2026-12-30, пакет 3.0.15) — дифф апстрима по
  двум каталогам наложен патчем, правки на месте не задеты. Разбор за линейное
  время (продолжения строк, индексы, перенаправления), исправления разбора cmd и
  PowerShell, синтаксические списки на `ImmutableArray<T>` — для него в std
  портирован `ImmutableArray<T>` (`std-no-runtime/Collections/Immutable/`).
