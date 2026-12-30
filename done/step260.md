# step 260 — лицензии демо: FLUID под CC BY-SA 4.0, DONUT — свой

## Почему

Три демо step259 (Gemini) вошли в образ без записи о происхождении. Два из них
выросли из чужих работ: FLUID — порт endoh1.c, DONUT — по мотивам donut.c.

## Что выяснилось

- **endoh1.c** — Юсуке Эндо, IOCCC 2012, почётное упоминание («Most complex
  ASCII fluid»). Правила конкурса 2012 — CC BY-SA 3.0; сайт IOCCC сейчас ставит
  на всё содержимое CC BY-SA 4.0 (`ioccc.org/license.html`, FAQ 10.5).
  Исходники — `github.com/ioccc-src/winner/tree/master/2012/endoh1`. ShareAlike:
  переработка — под той же лицензией; 3.0 разрешает переработку под 4.0.
- **donut.c** — Энди Слоун (a1k0n), 2006. Лицензии нет ни в постах
  (2006, «Donut math» 2011, оптимизация 2021), ни на сайте. Порты на других
  языках выходят под лицензиями своих авторов.

## Что сделано

- FLUID: папка `apps_native/FluidApp` → `apps_native/CC_BY_SA_AHEAD_WARNING_FLUID`
  — копилефт виден по имени, как у `GPL_AHEAD_WARNING_DOOM_managed`; имя
  приложения берётся из `FluidApp.csproj` (`tools/Apps.ps1`), не из папки.
  Рядом — `LICENSE` (CC BY-SA 4.0, legalcode.txt с creativecommons.org); в
  шапке `Program.cs` — автор, ссылки, лицензия, перечень изменений. В образ:
  `/sharpos/licence/FLUID-endoh1-CC-BY-SA-4.0.txt` (`run_build.ps1`).
  SBOM — компонент `endoh1`, `CC-BY-SA-4.0`. README — в «Сторонних
  приложениях», и исключение в разделе «Лицензия».
- DONUT: `Program.cs` → `Donut.cs`; шапка — написан по «Donut math», а не
  переводом кода (математика тора не охраняется; свой рендер), CC0 как весь
  проект, автор и ссылки. README — в «Отдельное спасибо». В SBOM не входит:
  чужого кода нет.
- LIFE — своя реализация; фигуры (ружьё Госпера, R-пентамино, Acorn, Pulsar)
  — общеизвестные паттерны.
- README: TriCNES — 147/147 на AccuracyCoin (step259, новый ROM).

## Проверка

`build.ps1 Donut` и `build.ps1 Fluid` в рабочей копии — 0 предупреждений,
0 ошибок; SBOM разбирается как JSON. В QEMU не гонялось: код программ не
менялся, кроме комментариев.

## Файлы

`apps_native/CC_BY_SA_AHEAD_WARNING_FLUID/{FluidApp.csproj,Program.cs,LICENSE}`
(перенос из `apps_native/FluidApp/`), `apps_native/DonutApp/{Donut.cs,
DonutApp.csproj}`, `run_build.ps1`, `sbom.cdx.json`, `README.md`.
