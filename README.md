# OpenVulScan

Open-source статический анализатор C# с целевым паритетом с PVS-Studio.

## Цель

Создать современный SAST-инструмент для C# (.NET 10+), который находит реальные дефекты безопасности и надёжности кода: null-dereference, dead code, taint-уязвимости (SQLi, XSS, path traversal) и др.

Целевой функциональный паритет: **~70–80 % диагностик PVS-Studio** (275 правил для C#) с сопоставимым уровнем ложных срабатываний.

## Быстрый старт

```bash
# Один раз после клонирования: восстановить закреплённый ovs и подключить commit gate (раздел ниже)
dotnet tool restore && dotnet ovs hook install

# Сборка
dotnet build

# Запуск тестов
dotnet test

# Анализ solution: отчёт для чтения в терминале
dotnet run --project src/OpenVulScan.Cli -- analyze MyApp.sln --pretty
```

### Форматы вывода `analyze`

По умолчанию `analyze` пишет SARIF 2.1.0 (с отступами) в stdout или в файл `--output`; `--format json`
и `--format text` дают JSON и по строке на находку. Во всех JSON-выводах (`analyze`, `rules list`,
`gate`) кириллица и символы `'`, `<`, `>`, `&` записываются как есть, без `\uXXXX`; экранируются только
невидимые bidi-символы, меняющие порядок текста (Trojan Source).

`--pretty` печатает отчёт для человека: находки сгруппированы по файлам (пути относительно текущего
каталога), колонки выровнены, в конце итог.

```text
src/App/Report.cs
  7:5  warning  V3022  Expression 'x > 0' is always true

src/App/UserService.cs
  12:9   warning  V3001  Identical sub-expressions 'a == b' on both sides of '&&'
  40:17  error    V3080  Possible null dereference of 'user'

3 findings (1 error, 2 warnings) in 2 files, 0 analysis failures
```

Цвет включается только при выводе в терминал: при `--output`, перенаправлении в файл или конвейер и
при заданной переменной `NO_COLOR` отчёт выходит без цвета. Управляющие и bidi-символы из путей и
сообщений показываются как `\uXXXX`. `--pretty` вместе с `--format` — ошибка.

### Уязвимые зависимости

`analyze` читает результаты NuGet audit из `obj/project.assets.json`, который пишет `dotnet restore`,
и выводит отдельный раздел: пакеты с известными уязвимостями (NU1901–NU1904), которые попадают в
вывод проекта. Пакет, исключённый из вывода через `ExcludeAssets`, в список не попадает, даже если
NuGet его отметил: в `project.assets.json` у такого пакета остаются только заглушки `_._`. Данные
берутся с последнего restore; чтобы увидеть новые advisory, выполните `dotnet restore --force`.

```text
Vulnerable dependencies
  src/App/App.csproj
    high      System.Security.Cryptography.Pkcs 9.0.0  https://github.com/advisories/GHSA-846f-f764-76mx
    check incomplete: Error occurred while getting package vulnerability data: ...

3 findings (1 error, 2 warnings) in 2 files, 0 analysis failures, 1 vulnerable dependency
```

Уязвимости не меняют код выхода. Проверка бывает неполной:

- NU1900 — источник данных об уязвимостях недоступен;
- NU1905 — источник из `auditSources` не отдаёт данных об уязвимостях;
- `NuGetAudit=false` — аудит выключен;
- `NuGetAuditMode=direct` — транзитивные пакеты не проверяются; это значение по умолчанию для проектов
  до net10.0, исправляется `<NuGetAuditMode>all</NuGetAuditMode>`;
- restore без NuGet audit (в `project.assets.json` нет `restoreAuditProperties`);
- проект с `packages.config`: его результаты аудита в `project.assets.json` не попадают;
- нечитаемый `project.assets.json`.

Если `auditSources` в NuGet.Config не заданы, NuGet берёт данные из источников пакетов и NU1905 не
выдаёт: частный фид без данных об уязвимостях следа не оставит. Чтобы такая проверка не прошла
незаметно, добавьте в `auditSources` nuget.org (`https://api.nuget.org/v3/index.json` или
`https://data.nuget.org/v3/index.json`).

Что делать с неполной проверкой, решает режим: `analyze --dependency-audit`, а для гейта и команд
`baseline` — ключ `dependencyAudit` в `.openvulscan.json`.

| Режим | Раздел | Неполная проверка |
|---|---|---|
| `off` | нет | не проверяется |
| `report` (по умолчанию) | есть | строка `check incomplete` в разделе |
| `required` | есть | отказ анализа V055: `analyze` выходит с кодом 1, гейт — с кодом 2, `baseline create` отказывает |

В `--format text` раздел выводится строками `[VULNERABLE]` и `[AUDIT]`, в JSON — массивами
`dependencyVulnerabilities` и `dependencyAuditGaps` (они есть всегда). В SARIF каждая уязвимость —
результат с `ruleId` NU1901–NU1904 (low — `note`, moderate — `warning`, high и critical — `error`),
неполная проверка — результат `DependencyAudit` уровня `note`; место у всех — файл проекта. Гейт и
команды `baseline` раздел не печатают и реагируют только на V055 в режиме `required`.

## Дорожная карта

| Фаза | Срок | Ключевой артефакт |
|---|---|---|
| **0. R&D** | 1–2 мес | ADR-001 + spikes (Roslyn CFG, MSBuildWorkspace, lattice) |
| **1. MVP** | 3–4 мес | CLI с 30 правилами, SARIF, baseline |
| **2. Intra DFA** | 4–6 мес | +40 правил, path-sensitive анализ |
| **3. Inter DFA** | 6–9 мес | +30–50 правил, межпроцедурный анализ, инкрементальный режим |
| **4. Taint** | 4–6 мес | OWASP-правила (SQLi, XSS, SSRF и др.) |
| **5. IDE/CI** | 3–6 мес | Rider 2026+ plugin, VS 2026 extension, MSBuild target, GitHub Action |
| **6. Калибровка** | 6+ мес | FP-rate ≤ 30 % (Level-1), ~200 правил |

## Структура репозитория

```
openvulscan/
├── src/                          # Исходный код
│   ├── OpenVulScan.Cli/          # dotnet tool entry point
│   ├── OpenVulScan.Core/         # IR, lattice, CFG, summaries
│   ├── OpenVulScan.Frontend/     # Roslyn workspace loader
│   ├── OpenVulScan.RuleEngine/   # Rule registry, scheduler
│   ├── OpenVulScan.Rules.Ast/    # AST-правила
│   ├── OpenVulScan.Rules.DataFlow/   # Data-flow правила
│   ├── OpenVulScan.Rules.PathSensitive/  # Path-sensitive правила
│   ├── OpenVulScan.Rules.Taint/  # OWASP / taint правила
│   ├── OpenVulScan.Rules.Performance/    # Unity/perf правила
│   ├── OpenVulScan.Sarif/        # SARIF/JSON/HTML emitters
│   ├── OpenVulScan.Cache/        # Инкрементальный кеш
│   └── OpenVulScan.Configuration/    # YAML/JSON конфигурация
├── tests/                        # Тесты
│   ├── OpenVulScan.Core.Tests/
│   ├── OpenVulScan.Rules.Tests/  # Snapshot-тесты правил
│   ├── OpenVulScan.Integration.Tests/
│   └── OpenVulScan.CorpusBench/  # Бенчмарки на корпусе
├── corpus/                       # Эталонные open-source проекты (git submodules)
├── docs/                         # Документация (DocFX)
├── samples/                      # Примеры написания правил
├── tools/                        # Вспомогательные утилиты
│   ├── update-cwe-mapping/
│   ├── corpus-runner/
│   └── rule-coverage-report/
└── .github/workflows/            # CI/CD
```

## Технологический стек

- **Runtime**: .NET 10 (LTS)
- **Frontend**: Roslyn 4.14+ (`Microsoft.CodeAnalysis.CSharp`)
- **CLI**: `System.CommandLine`
- **Тесты**: xUnit + Verify (snapshot)
- **CI**: GitHub Actions (matrix: Windows / Linux / macOS)

## Spikes

### V3001 – Identical Sub-expressions

Реализация в `spikes/Rule3001/`. Ходит по `IOperation`, на бинарных операторах сравнивает левое и правое поддерево по структурному равенству (`OperationKind` рекурсивно, затем значения/символы операндов).

**Проверяемые операторы:** `==`, `!=`, `+`, `-`, `*`, `/`, `%`, `&&`, `||`, `&`, `|`, `^`

**Исключены:** `=` (присваивание)

**Результаты:**
- 5 позитивных кейсов — все детектируются
- 3 негативных кейса — 0 ложных срабатываний

## Commit gate

`ovs gate` — pre-commit проверка для ИИ-агентов, которые коммитят в репозиторий. Она анализирует
ровно то, что лежит в индексе (рабочее дерево и индекс не изменяются), запускает только проверенные
правила из белого списка и блокирует коммит, если он добавляет находки сверх закоммиченного
baseline. Агент не может подавить находку: новые `// ovs:` подавления, `[SuppressMessage]`, записи
в baseline и правки конфигурации гейта считаются нарушением политики. Если анализ не удалось
выполнить (solution не загрузился, проекты не восстановлены), коммит тоже блокируется.

### Конфигурация

`.openvulscan.json` в корне git-репозитория (комментарии и висячие запятые допустимы):

```json
{
  "solution": "OpenVulScan.slnx",
  "baseline": ".openvulscan/baseline.tsv",
  "gate": { "rules": ["V3001", "V3022"] },
  "exclude": ["tests/Fixtures/**"],
  "dependencyAudit": "report"
}
```

- `solution` — обязательный путь относительно корня репозитория;
- `baseline` — по умолчанию `.openvulscan/baseline.tsv`;
- `gate.rules` — белый список правил; неизвестный код или пустой список — выход 2;
- `exclude` — glob-маски путей, которые гейт не проверяет;
- `dependencyAudit` — `off`, `report` (по умолчанию) или `required`; при `required` неполная проверка
  уязвимых зависимостей — отказ V055 (см. «Уязвимые зависимости»).

Наличие файла означает «в этой ветке гейт подключён»; без него гейт пропускает коммит.
Baseline создаётся командами `ovs baseline create|update|prune|diff`.

### Коды выхода

| Код | Значение |
|---|---|
| 0 | коммит проходит (в том числе нет изменений C#/проектов или гейт не подключён) |
| 1 | коммит добавляет новые находки или вызывает ошибки компиляции |
| 2 | анализ не выполнялся или ему нельзя доверять: проекты не загрузились или не восстановлены, инструмент не восстановлен или его версия не совпадает с закреплённой, есть неиндексированные правки проектных файлов, `gate.rules` пуст или содержит неизвестный код, ошибки компиляции есть и в HEAD, истёк лимит времени, проверка уязвимых зависимостей неполна при `dependencyAudit: required` (V055) |
| 3 | нарушение политики (подавления, baseline, защищённые файлы) |

Приоритет: 3 важнее 2, 2 важнее 1. Текстовый отчёт идёт в stderr; `--format json` пишет JSON в
stdout или в файл `--output`. `--worktree` анализирует файлы рабочего дерева (для CI),
`--policy-range <from>..<to>` добавляет изменения политики из диапазона коммитов.

### Установка

Закрепите опубликованную версию инструмента в манифесте инструментов и подключите хук. Гейт
проверяет и защищает оба места, где SDK ищет манифест в корне репозитория: `dotnet-tools.json`
(его создаёт `dotnet tool install` в .NET 10) и `.config/dotnet-tools.json`.

```bash
dotnet tool restore && dotnet ovs hook install
```

Повторите `dotnet tool restore` после клонирования репозитория и после смены закреплённой версии.

Порядок подключения: сначала закоммитьте конфиг, baseline и закреплённую версию. Сам этот коммит
гейт отклонит с кодом 3, поэтому делайте его с `git commit --no-verify` (или сначала сделайте
коммит, а потом выполните `hook install`). Коммиты, сделанные до установки хука, гейтом не
проверяются.

Если менеджера хуков нет, используйте `dotnet ovs hook install`: он ставит хук `pre-commit` и
ясно сообщает, если инструмент не восстановлен.

Для Claude Code `ovs guard claude-code` работает как хук `PreToolUse` (matcher
`Bash|PowerShell|Edit|Write|MultiEdit|NotebookEdit`, команда `DOTNET_NOLOGO=1 dotnet ovs guard claude-code`;
`DOTNET_NOLOGO=1` нужен, чтобы баннер первого запуска .NET не испортил JSON): он отклоняет команды,
обходящие гейт (`--no-verify`, правка хуков и конфига), и правки, которые меняют защищённые файлы или
добавляют подавления. Всё, что он не может проверить (лимиты разбора, бюджет 2 с), отклоняется.
Всегда завершается с кодом 0, отказ печатает как JSON. Это best effort: решают гейт коммита и CI.
Плагин Claude Code (ниже) подключает этот хук сам; ограничения описаны в ADR-005.

### Плагин Claude Code

Плагин `openvulscan` (`integrations/claude-code/openvulscan`, marketplace в
`.claude-plugin/marketplace.json`) нужен Claude Code 2.1.295 или новее, а на Windows ещё и Git Bash:
хук написан для bash. Подключите marketplace и плагин в закоммиченном `.claude/settings.json`
репозитория:

```json
{
  "extraKnownMarketplaces": {
    "openvulscan": { "source": { "source": "github", "repo": "OlegFM/OpenVulScan" } }
  },
  "enabledPlugins": { "openvulscan@openvulscan": true }
}
```

`enabledPlugins` сам плагин не скачивает, поэтому каждый разработчик один раз на клон выполняет:

```bash
claude plugin install openvulscan@openvulscan --scope project
```

Что делает плагин:

- Перед каждым вызовом `Bash`, `PowerShell`, `Edit`, `Write`, `MultiEdit` и `NotebookEdit` запускает
  `dotnet ovs guard claude-code`, если в репозитории есть `.openvulscan.json`. Guard отклоняет обход
  хука (`--no-verify`, `-n`, `core.hooksPath`, удаление хука), правку конфига, baseline, закреплённой
  версии и `global.json`, а также правки, которые добавляют подавления. Остальные вызовы проходят;
  на каждый уходит около 0,4 с.
- Добавляет skill `/openvulscan:fix <класс | коды | all>`: агент показывает найденные коды и число
  находок, после подтверждения исправляет унаследованные находки по семействам правил, выполняет
  `ovs baseline prune` и коммитит через гейт, по одному коммиту на семейство. Подавлять находки и
  править baseline вручную skill запрещает. О ложном срабатывании агент сообщает с минимальным
  примером.

Если каждая команда отклоняется с сообщением «OpenVulScan guard could not run», значит инструмент не
восстановлен: выполните `dotnet tool restore` в терминале. Пока он не восстановлен, guard
блокирует всё, и это сделано намеренно.

Guard не учитывает `exclude` из `.openvulscan.json`: правку файла с тестовыми данными, которая
добавляет комментарий `// ovs:`, он тоже отклонит. Такие правки делает человек.

Если вы используете менеджер хуков, подключите гейт одной из команд ниже. Перед `dotnet ovs gate`
в каждой стоит проверка конфига: гейт пропускается, только если `.openvulscan.json` нет ни в
индексе, ни в HEAD (так репозитории и ветки без гейта работают, а удаление конфига с диска не
отключает гейт).

Husky.Net, `.husky/task-runner.json`:

```json
{
  "tasks": [
    {
      "name": "ovs-gate",
      "group": "pre-commit",
      "command": "sh",
      "args": [
        "-c",
        "git cat-file -e :.openvulscan.json 2>/dev/null || git cat-file -e HEAD:.openvulscan.json 2>/dev/null || exit 0; exec dotnet ovs gate"
      ]
    }
  ]
}
```

lefthook, `lefthook.yml`:

```yaml
pre-commit:
  commands:
    ovs-gate:
      run: sh -c 'git cat-file -e :.openvulscan.json 2>/dev/null || git cat-file -e HEAD:.openvulscan.json 2>/dev/null || exit 0; exec dotnet ovs gate'
```

pre-commit, `.pre-commit-config.yaml`:

```yaml
repos:
  - repo: local
    hooks:
      - id: ovs-gate
        name: ovs gate
        entry: sh -c 'git cat-file -e :.openvulscan.json 2>/dev/null || git cat-file -e HEAD:.openvulscan.json 2>/dev/null || exit 0; exec dotnet ovs gate'
        language: system
        pass_filenames: false
        always_run: true
```

Гейт на большом solution идёт до 9 минут, поэтому агенту нужно запускать `git commit` с таймаутом
инструмента 10 минут.

### Что делает только человек

Подавлять находки, пополнять baseline, менять список `gate.rules` и закреплённую версию может
только человек: он вносит правку и коммитит с `git commit --no-verify` (иначе проверка политики
отклонит коммит). CI всё равно проверит находки этого коммита и покажет изменения политики для
ревью. Если гейт не пропускает коммит (код 2 или 3, либо находка кажется ложным срабатыванием),
агент не обходит его, оставляет изменения незакоммиченными и сообщает человеку.

Обновление версии инструмента: смените закреплённую версию и в том же коммите выполните
`ovs baseline update --rules <gate.rules>` (без `--rules` или `--tags` команда завершается с кодом 2),
затем `ovs baseline prune` для исчезнувших находок, чтобы находки, появившиеся или исчезнувшие с новой
версией анализатора, не легли на следующий коммит агента. Если гейт сообщает о не восстановленных
проектах, выполните `dotnet restore --force`.

Решение и допущения: [ADR-005](docs/adr/005-agent-commit-gate.md).

## CI/CD

Проект использует GitHub Actions с матричной сборкой (Ubuntu / Windows / macOS) на .NET 10.

Задание `gate` в `.github/workflows/build.yml` страхует локальный pre-commit хук: на каждой ОС
закреплённый `dotnet ovs gate --worktree` проверяет выгруженный коммит по закоммиченному baseline и
роняет сборку на новых находках, ошибках компиляции и несостоявшемся анализе (коды 1 и 2). На Ubuntu
гейт дополнительно получает `--policy-range` (для push — `before..after`, для PR — merge-base..head) и
выводит в сводку задания (job summary) изменения политики: новые подавления, записи baseline, правки
защищённых файлов. Они не роняют сборку, их просматривает человек.

### Настройка защиты ветки `main`

Чтобы блокировать слияние PR до успешного прохождения CI:

1. Откройте **Settings → Branches** в репозитории GitHub.
2. Нажмите **Add branch protection rule**.
3. В поле **Branch name pattern** введите `main`.
4. Включите опции:
   - **Require a pull request before merging**
   - **Require status checks to pass before merging**
   - В блоке статус-чеков отметьте:
     - `Build & Test (ubuntu-latest)`
     - `Build & Test (windows-latest)`
     - `Build & Test (macos-latest)`
5. Сохраните правило (**Create**).

Теперь PR в `main` будет заблокирован до тех пор, пока все задания workflow не завершатся успешно.

## Лицензия

- Код: [Apache 2.0](LICENSE)
- Реестр правил и API-модели: [CC-BY-4.0](LICENSE-RULES)
