# pigeon-engine

Pigeon — живой цифровой голубь. Один Pigeon Engine, два мира: реальный рабочий стол
пользователя (Desktop Pet, local-first) и процедурный город в браузере (Browser Game).

Проект на стадии MVP-1 — Desktop Core: голубь уже живёт на рабочем столе Windows.
Документация — в [docs/](docs/README.md):

- [состояние проекта](docs/roadmap/status.md) — что готово и с чего продолжать;
- [техническая спецификация](docs/spec/PIGEON_Technical_Specification.md);
- [матрица возможностей платформ](docs/platform/capability-matrix.md);
- [план MVP-0](docs/roadmap/mvp-0.md);
- [архитектурные решения (ADR)](docs/adr/README.md).

## Сборка

Нужен .NET SDK 10.

```sh
dotnet build PigeonEngine.slnx
dotnet test --solution PigeonEngine.slnx
```

Проверка ядра в браузере (нужны Node.js и установленный Chrome): эталонные хеши симуляции и
генерации в .NET WebAssembly должны совпасть с CoreCLR.

```sh
dotnet publish tests/Pigeon.Wasm.Harness -c Release -o artifacts/wasm-harness
cd tools/wasm-check && npm ci && node run.mjs
```

## Запуск голубя

Сборка листов спрайтов и запуск хоста (Windows):

```sh
dotnet run --project tools/Pigeon.SpriteBake -c Release   # листы в assets/sprites/pigeon-black
dotnet run --project src/Pigeon.Desktop -c Release        # голубь на рабочем столе
```

Остальные команды (проба возможностей, прототипы) — в [status.md](docs/roadmap/status.md).

## Структура

| Каталог | Содержание |
|---------|-----------|
| `src/` | Движок, миры, хранение, хост Desktop и платформенные адаптеры |
| `tools/` | Утилиты: `pigeon-probe`, `wasm-check` (запуск WASM-харнесса в headless Chrome), `Pigeon.JevProbe` (замер Jev, ключ — только из `OPENROUTER_API_KEY`) |
| `prototypes/` | Прототипы MVP-0, не переносятся в `src/` как есть |
| `tests/` | Тесты; `Pigeon.Architecture.Tests` проверяет правила зависимостей ядра; `Shared/` — эталонные сценарии детерминизма; `Pigeon.Wasm.Harness` — те же сценарии в браузере |
| `build/` | Общие файлы сборки: запрещённые API для ядра и генератора мира |
| `docs/` | Спецификация, ADR, план работ, исследования |

Ядро — проекты со свойством `PigeonCore=true`: `Common`, `Core`, `World.Abstractions`, `AI`,
`Simulation`, `World.Desktop`, `World.City`, `World.City.Generation`. Оно не зависит от ОС, UI,
сети, БД и DI-контейнера, собирается как trim- и AOT-safe, а время и случайность получает
только через абстракции (ТЗ §3.2–3.3). Нарушение ломает сборку или архитектурные тесты.

Проекты, которые относятся к более поздним этапам (`Pigeon.AI.Jev`, `Pigeon.AI.Llm`,
`Pigeon.Persistence.PostgreSql`, `Pigeon.Web.Client`, `Pigeon.Server`, `web/`), создаются вместе
с первой задачей, которой они нужны. Тестовые проекты — вместе с первым кодом, который они
проверяют.

## Лицензия

Лицензия не предоставляется. Все права защищены.

## Обновление зависимостей

Dependabot еженедельно проверяет GitHub Actions, пакеты NuGet и npm в `tools/wasm-check`.
В процессах CI и ручной пробы Jev действия закреплены полным SHA. Комментарий рядом
с ним показывает основной выпуск. Для проверки WebAssembly используется `npm ci`.

Прямые версии NuGet указаны в `Directory.Packages.props`. Пока не фиксируем транзитивные
версии через `packages.lock.json`. Матрица собирает разные наборы зависимостей для
четырёх платформ и WebAssembly. Для общего режима `--locked-mode` сначала понадобится
единая процедура обновления графов для всех целевых сред. До этого повторная сборка
может получить другие транзитивные версии. При подготовке воспроизводимого выпуска
следует зафиксировать граф приложения для каждого целевого идентификатора среды.
