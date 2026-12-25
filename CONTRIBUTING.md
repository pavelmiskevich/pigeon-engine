# Как участвовать

## Сборка и тесты

Нужен .NET SDK 10.

```sh
dotnet build PigeonEngine.slnx
dotnet test --solution PigeonEngine.slnx
```

Проверка детерминизма ядра в браузере (нужны Node.js и Chrome):

```sh
dotnet publish tests/Pigeon.Wasm.Harness -c Release -o artifacts/wasm-harness
cd tools/wasm-check && npm ci && node run.mjs
```

Ядро — проекты со свойством `PigeonCore=true` (`Common`, `Core`, `World.Abstractions`,
`AI`, `Simulation`, `World.Desktop`, `World.City`, `World.City.Generation`). Оно не зависит
от ОС, UI, сети, БД и DI-контейнера; нарушение ломает сборку или архитектурные тесты
(`tests/Pigeon.Architecture.Tests`).

## Ветвление и PR

- Работаем в ветках от `main`: `feature/<что>`, `fix/issue-<N>-<slug>`, `chore/<что>`.
  Если у работы есть ишью, номер входит в имя: `fix/issue-102-x11-workarea`,
  `feature/89-home-dwell`.
- Каждый PR — в `main`, с `Closes #N` на связанное ишью.
- Перед отправкой: сборка и тесты зелёны, в PR честно указано, что прогонялось.
- Секреты (ключи, токены, `.env`) в репозиторий не попадают.

## Метки ишью

Каждое открытое ишью получает полный набор: **одна** метка типа, **одна** приоритета,
**одна** размера и **одна или несколько** зон.

### Тип (`type:`)

| Метка | Значение |
|-------|----------|
| `type: ✨ feature` | новая возможность или улучшение |
| `type: 🐛 bug` | что-то работает не так |
| `type: 📚 docs` | документация: ТЗ, ADR, README, roadmap |
| `type: 🔒 security` | безопасность и недоверенные данные |
| `type: 🔧 chore` | сопровождение: CI, рефакторинг, зависимости |
| `type: 🗺️ epic` | эпик — крупная веха, декомпозиция задач |

### Приоритет (`priority:`)

| Метка | Значение |
|-------|----------|
| `priority: low` | не обязательно |
| `priority: medium` | скоро |
| `priority: 🔥 high` | нужно к следующему релизу |

### Размер (`size:`)

| Метка | Значение |
|-------|----------|
| `size: S` | примерно один вечер |
| `size: M` | два-три вечера |
| `size: L` | больше трёх вечеров |

### Зона (`area:`)

Можно несколько — ишью может затрагивать несколько зон.

| Метка | Зона |
|-------|------|
| `area: simulation` | ядро: `Common`, `Core`, `AI`, `Simulation`, контракты `World.Abstractions` |
| `area: desktop` | хост и платформы: `Pigeon.Desktop.*`, рендеринг, оверлеи, спрайты |
| `area: world` | миры: `Pigeon.World.*` — топология мониторов, город и его генерация |
| `area: persistence` | хранение: SQLite, журнал снапшотов, архив `.pigeon` |
| `area: tooling` | CI, `tools/`, `build/`, тестовая инфраструктура, сопровождение репозитория |

### Этап (`mvp-…`)

Сверх набора ишью может нести одну этапную метку:

| Метка | Этап |
|-------|------|
| `mvp-0` | MVP-0 — технический фундамент |
| `mvp-1` | MVP-1 — Desktop Core (Windows, L2) |

Шаблоны в `.github/ISSUE_TEMPLATE/` проставляют `type:` и `priority:` автоматически;
остальное добавляет тот, кто делает триаж.

Стандартные метки GitHub (`bug`, `enhancement`, `documentation`, `epic`) в репозитории
остались, но в триаже не используются — тип задают метки `type:`.

Метки `источник: …` служат для аудита и вручную не назначаются.
