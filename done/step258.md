# step 258 — запись файлов на hosted-ярусе

## Почему

release.md §11: PowerShell `mkdir`/`New-Item`/удаление «молча успешны», даты
файлов 1601. Причина шире: hosted-ярус не умел писать вообще — `CreateFileW` с
`GENERIC_WRITE` отказывал, `DeleteFileW`/`CreateDirectoryW`/`RemoveDirectoryW`
отвечали заглушками, не передавая путь в ядро. В цензе FAIL `File.WriteAllText`
и `File.ReadAllText`.

## Как устроено

Логика — в C# ядра, PAL форка — форма ABI и широкий путь как есть.

- **`OS/src/PAL/SharpOSHost/HostedFiles.cs`** (новый). Один нормализатор пути
  `FatPath` (`\\?\` и `C:` снимаются; `C:\` — корень тома FAT). Экспорты:
  `CreateDirectory`, `RemoveDirectory`, `DeleteFile`, `MoveFile` (с
  `MOVEFILE_REPLACE_EXISTING`), `CopyFile` (содержимое и время, как Windows),
  `FileCreate` (все пять disposition; запись — описатель Fat32, чтение — старый
  буфер `CrtHeapStubs.FileOpen`; `ERROR_ALREADY_EXISTS` при успехе как в Win32),
  `WriteFile` (позиция из `OVERLAPPED` — так пишет `FileStream`),
  `FileSeekForRead`, `FileSetLength`, `FileSetInformation` (класс 5 —
  подсказка размера, принимается; 6 — `EndOfFile`; 0 — время записи,
  откладывается до закрытия: `Fat32.Close` ставит «сейчас»).
- **`FileState`** получил `FatHandle`; флаг `FlagFatFile` уводит
  `FileRead`/`FileGetSize`/`FileSetPosition` в Fat32, `CloseHandle` закрывает
  файл и ставит отложенное время.
- **`FileSystemQuery.cs`**: `GetFileInfo` (атрибуты, размер, время — из
  `Fat32.StatEntry`, а не правило «без расширения — каталог»), `FindDirEntry`
  (для `NtQueryDirectoryFile`, с временем записи), новый `FindFileEntry` — шаблон
  `FindFirstFileW` разбирается в ядре: голое имя — сама запись, `*`/`?` —
  фильтр каталога. Пути — `char*`, без перевода в ASCII.
- **`WindowsPath.Normalize`**: корень диска сохраняет разделитель (`C:\`).
- Форк (`crt_imp_stubs.cpp`, `winapi_shim.cpp`): `CreateFileW` зовёт
  `SharpOSHost_FileCreate`; `ReadFile`/`WriteFile` с `OVERLAPPED`; новые
  `SetEndOfFile`, `SetFileInformationByHandle`, `FlushFileBuffers`,
  `GetFileSizeEx`, `MoveFileExW`, `CopyFileExW`, `GetFileInformationByHandle`;
  `FILE_FLAG_BACKUP_SEMANTICS` открывает то, что лежит по пути;
  `DeleteFileW`, `Create/RemoveDirectoryW` передают путь; `GetFileAttributes(Ex)W`
  и `FindFirstFileW` — широкий путь в ядро; `sharpos_wpath_to_ascii` и разбор
  шаблона в PAL удалены. Слабые определения `SharpOSHost_*` — только заглушки.

## Четыре корня, найденные по ходу

1. **`Directory.Delete(recursive)`** — `FileNotFoundException` на
   `\\?\C:\sharpos\probe.dir`. `RemoveDirectoryRecursive` добавляет `\\?\`,
   `FindDirEntry` снимал только `C:`. Вторая половина: `FindFirstFileW` без
   маски (BCL спрашивает саму папку перед спуском) отдавал первую запись
   родителя — имя из шаблона PAL отбрасывал.
2. **Кириллица** — создавалась (`CreateFileW` широкий), но не находилась:
   `GetFileAttributesW` и каталоги шли через `sharpos_wpath_to_ascii`, которая
   отказывала на не-ASCII.
3. **PowerShell `Move-Item`/`Remove-Item`: «An object at the specified path
   C:\ does not exist».** `Get-PSDrive C` показал Root = `C:`. Корень диска
   PowerShell берёт из `DriveInfo.RootDirectory` → `Path.GetFullPath("C:\")` →
   наш `GetFullPathNameW`, а `WindowsPath.Normalize` срезал хвостовой
   разделитель и у корня. Найдено пробой ценза `DriveInfo(C).RootDirectory`.
   Отладочный вывод PAL при работе hosted-программы заглушён
   (`HostedAppQuietConsole`), поэтому вопрос задан пробами, а не трассой.
4. **PowerShell `Copy-Item`: «Cannot overwrite the item b.txt with itself».**
   Источник и цель сравниваются по `GetFileInformationByHandle` (серийный номер
   тома + номер файла), а `CreateFileW` с `FILE_FLAG_BACKUP_SEMANTICS` выдавал
   описатель каталога на любой путь — и на файл, и на отсутствующий; номер у
   всех 0. Теперь флаг открывает то, что лежит по пути (каталог — описатель
   каталога, файл — обычное открытие, ничего — «не найден»), а номер файла —
   хеш нормализованного пути (`FileState.Identity`, `SharpOSHost_FileIdentity`/
   `PathIdentity`): у FAT нет номеров узлов.

## Проверка

WHPX, рабочая копия, сборка с тестами.

- Ценз: **OK=172 DEG=2 FAIL=16** (step257: 157/2/18). Закрыты
  `WriteAllText`/`ReadAllText`; +13 проб FS — все OK: `Directory.Exists`
  отсутствующего, `CreateDirectory`, `AppendAllText`, `Move`, `Copy` (с отказом
  без `overwrite`), имя «файл.txt» (запись, `Exists`, `GetFiles("файл.*")`,
  удаление), `GetLastWriteTimeUtc`, `SetLastWriteTimeUtc` (2021-03-04 05:06:08
  туда и обратно), `Delete(recursive)`, `FileInfo("C:\")`,
  `DirectoryInfo("C:\")`, `GetFileSystemEntries("C:\", "sharpos")`,
  `DriveInfo("C").RootDirectory`.
- PowerShell 7.6.5 (клавиши по QMP, `work/tmp/keys258.py`): `Test-Path C:/` →
  True, `Get-PSDrive C` — Root `C:\`, `mkdir t258`, `Set-Content`/`Add-Content`/
  `Get-Content` (hello, world), `Get-ChildItem` с датой 12/20/2026, `Move-Item`,
  `Copy-Item` (копия читается), `Remove-Item` файла, `Remove-Item t258
  -Recurse` → `Test-Path t258` False. Пять прогонов: каждый следующий снимал
  очередной корень (журналы `work/tmp/a258p*.log` рабочей копии).
- Батарея (`s258b.sh` = autorun + отказы `.DLL`): `[sh] done ran=33
  failed=0`; AOTTESTS 369/369 ×3 и 246/246 ×4, PROCTEST 85/0 и 80/0, DATATEST
  367 и 364, JSONTEST 72, PIPEPERF 20, GVMTEST 10, KQLTEST 7 + 9, XMLTEST 23 ×2;
  `dllredir=2`, `dllpipe=2`; ни `halting`, ни паники.

## Что осталось

- Атрибуты — только «каталог»/«обычный»; у корня диска даты нет (1601).
- Буфер файла, открытого на чтение, не освобождается (donext).
- Сборка форка вне vcvars падает на `ILCompiler_inbuild` (нет vswhere) — после
  `coreclr_static.lib`, ядру не мешает; `.ninja_deps` форка ломался —
  `-NinjaClean`.
- После `exit` pwsh оболочка продолжила работу во всех трёх прогонах; пункт
  `BreakHandler` — про Ctrl+C после выхода, не тронут.

## Файлы

Ядро: `OS/src/PAL/SharpOSHost/HostedFiles.cs` (новый), `FileSystemQuery.cs`,
`CrtHeapStubs.cs`, `ThreadStubs.cs`, `FileSystemPolicy.cs`, `ConsoleWin32.cs`,
`Clock.cs`, `WindowsPath.cs`. Ценз: `apps_managed/normal-hello/Program.cs`.
Форк: `src/coreclr/pal/sharpos/crt_imp_stubs.cpp`, `winapi_shim.cpp`.
Документы: `docs/coreclr-hosted-limits.md` §2 и сводка ценза, README (запись
файлов, hosted 🔴 → 🟡), release.md §11, donext.
