# Codex Switcher Q

*Your accounts. Your workspaces. One launcher.*

Независимое нативное Windows-приложение (**C# / .NET 10 / WPF**) для параллельного запуска и управления несколькими изолированными аккаунтами официального нативного клиента **ChatGPT / Codex (`OpenAI.Codex`, Microsoft Store)**.

> **Codex Switcher Q** — не браузерный клиент и не Electron-обёртка сайта. Каждый профиль запускает официальное установленное приложение ChatGPT со своей изолированной средой данных (`CODEX_HOME`, `CODEX_ELECTRON_USER_DATA_PATH` и `--user-data-dir`).  
> *Примечание: внутреннее имя решения, сборки и каталога данных оставлено как `ChatGPT Switcher Q` (`ChatGPTSwitcherQ.exe`, `%LOCALAPPDATA%\ChatGPTSwitcherQ\`) для полной совместимости обновлений и существующих профилей.*

---

## Возможности (v1.6.2)

- **Sunset Dark Liquid Glass** — тёмный интерфейс с полупрозрачными карточками, мягкими закатными градиентами, скруглениями Windows 11, цветной **DWM-рамкой** окон ChatGPT под акцент профиля, тёмным меню системного трея с иконками и статусами профилей и режимом уменьшенной анимации.
- **Чистый первый запуск** — стартовый экран с двумя пустыми карточками «Добавить аккаунт».
- **Полная изоляция профилей** — раздельные `codex\`, `electron\`, `config\` в `%LOCALAPPDATA%\ChatGPTSwitcherQ\profiles\profile-NNN\` с `cli_auth_credentials_store = "file"`, `mcp_oauth_credentials_store = "file"` и `[windows] sandbox = "unelevated"`.
- **Персональный `<ИмяАккаунта>.exe` и иконка профиля** — каждый профиль запускается через отдельный исполняемый файл с вшитым PE-ресурсом `RT_GROUP_ICON` (`ProfileSymbol`, `ChatGptBadge` или пользовательская картинка). Общие файлы рантайма подключаются через NTFS hardlink / junction (без дублирования гигабайт и без прав администратора). Корректные имя и иконка отображаются в панели задач Windows 11, Alt-Tab, Диспетчере задач, Микшере громкости и сторонних доках (Refract/Onde).
- **Параллельная работа и умные процессы** — запуск нескольких аккаунтов одновременно рядом с основным ChatGPT, фокус уже открытого окна при повторном клике, мягкое завершение через `WM_QUERYENDSESSION`/`WM_ENDSESSION`, защита основного ChatGPT при массовом закрытии, принудительное завершение только вручную из меню.
- **Динамическая сетка и список** — поддержка любого числа аккаунтов, режим **«Сетка / Компактный список»**, поиск (`Ctrl+F`), сортировка, закрепление, перетаскивание Drag & Drop, заметки, ярлыки `<ИмяАккаунта>.lnk`.
- **Глобальный быстрый переключатель** — Spotlight-окно по `Ctrl+Alt+Space` (настраивается), работает даже из системного трея.
- **Личные URI-протоколы и маршрутизатор `codex://`** — автоматическая схема `codex-q-<profileId>://` на каждый аккаунт и опциональный умный роутер ссылок `codex://` с подсветкой профиля «Ожидает вход».
- **Синхронизация из основного `.codex` в 1 клик** — выборочное копирование плагинов, MCP-серверов, `Skills` и `AGENTS.md` (с автобэкапом `config.toml` и сохранением уникальных плагинов профиля). Файлы авторизации (`auth.json`, ключи, `.env`) и `node_repl` никогда не копируются.
- **Умные уведомления** — неперехватывающие фокус карточки профилей с отдельной мелодией на профиль, автоподавлением при активном окне, центром истории уведомлений (последние 30 событий) и таймерами напоминаний на карточке (`30 мин / 1 ч / 2 ч / 5 ч`).
- **Инструменты продуктивности** — запуск терминала (Codex CLI) с чистым окружением профиля, мониторинг RAM и локальной активности за 5 ч, очистка кэша Electron в 1 клик, восстановление осиротевших профилей, автопроверка обновлений `OpenAI.Codex`.
- **RU / EN локализация** — мгновенное переключение языка в Настройках.
- **Безопасность по умолчанию** — без запроса паролей, без `shared`-режима подмены `auth.json`, без онлайн-скриптов установки, защита от path traversal / reparse points, атомарное сохранение `settings.json` с блокировкой и `.bak`, редактирование токенов/JWT в диагностике.

## Структура репозитория

```text
Codex-Switcher-Q/
├── src/                      # Исходный код (10 модулей .NET 10 / WPF, 0 сторонних NuGet-зависимостей)
├── tests/                    # Автоматические и рендер-тесты (xUnit)
├── assets/                   # Иконки приложения (ICO, PNG)
├── installer/                # Скрипт установщика Inno Setup (ChatGPTSwitcherQ.iss)
├── builds/                   # Готовый установщик и портативный EXE (v1.6.2, win-x64)
│   ├── ChatGPTSwitcherQ-Setup.exe
│   └── ChatGPTSwitcherQ.exe
├── docs/                     # Архитектура и аудит безопасности
├── ChatGPTSwitcherQ.slnx     # Файл решения .NET
├── CHANGELOG.md              # История изменений
├── LICENSE                   # Лицензия MIT
└── THIRD_PARTY_NOTICES.md    # Уведомления о сторонних референсах и тестовых пакетах
```

> **Совет для загрузки на GitHub:** файлы в `builds/` превышают ограничение веб-загрузки GitHub (25 МБ) и порог предупреждения Git (50 МБ). Рекомендуется хранить в репозитории исходники (`src/`, `tests/`, `assets/`, `installer/`, `docs/`), а `ChatGPTSwitcherQ-Setup.exe` и `ChatGPTSwitcherQ.exe` прикреплять в разделе **Releases**.

## Установка

1. Запустите `builds/ChatGPTSwitcherQ-Setup.exe` (установка per-user в `%LOCALAPPDATA%\Programs\ChatGPT Switcher Q\`, права администратора не требуются).
2. Либо используйте портативный файл `builds/ChatGPTSwitcherQ.exe` напрямую (self-contained, установка .NET Runtime не нужна).
3. Пользовательские профили хранятся отдельно в `%LOCALAPPDATA%\ChatGPTSwitcherQ\` и **не удаляются** при обновлении или удалении программы.

## Горячие клавиши

- `Ctrl+Alt+Space` — глобальный быстрый переключатель профилей (настраивается)
- `Ctrl+N` — добавить аккаунт
- `Ctrl+F` — поиск профилей
- `F5` — обновить статусы процессов
- `Esc` — закрыть открытое окно или диалог

## Сборка из исходников

Требуются Windows 10/11 x64 и **.NET 10 SDK** (для сборки установщика — дополнительно **Inno Setup 6/7**).

```powershell
# Если dotnet есть в PATH:
$dotnet = "dotnet"
# Либо локальная установка SDK:
# $dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"

# Сборка и тесты
& $dotnet build ChatGPTSwitcherQ.slnx -c Release
& $dotnet test tests\ChatGPT.SwitcherQ.Tests\ChatGPT.SwitcherQ.Tests.csproj -c Release --no-build

# Публикация self-contained single-file EXE (win-x64)
& $dotnet publish src\ChatGPT.SwitcherQ.App\ChatGPT.SwitcherQ.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o builds\publish
Copy-Item builds\publish\ChatGPTSwitcherQ.exe builds\ChatGPTSwitcherQ.exe -Force

# Сборка установщика Inno Setup
& "C:\Program Files\Inno Setup 7\ISCC.exe" installer\ChatGPTSwitcherQ.iss
```

## Ограничения

- Требуется установленное официальное приложение **`OpenAI.Codex`** из Microsoft Store.
- Протокол `codex://` по умолчанию привязан к основному пакету MSIX. Чтобы ссылки `codex://` открывали окно выбора профиля, включите маршрутизатор в Настройках и выберите **ChatGPT Switcher Q Router** в «Приложениях по умолчанию → CODEX».
- Бинарные файлы не подписаны коммерческим сертификатом EV Code Signing (Windows SmartScreen может показать предупреждение о неизвестном издателе).
- Это независимый неофициальный проект, не аффилированный с OpenAI.

## Благодарности

Реализация написана самостоятельно на C# / .NET 10 / WPF. При проектировании учитывались публично документированные подходы из MIT-проектов (`kociden/chatgpt-switcher`, `groov33/chatgpt-switcher`, `AliNajafpour/chatgpt-switcher`, `AI-Native-Lab/chatgpt-multi-accounts`, `GUHPY/multidesktop`). Подробнее — в [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).

## Лицензия

Распространяется под лицензией [MIT](LICENSE).
