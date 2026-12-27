# Архитектура ChatGPT Switcher Q (ARCHITECTURE.md)

> **Примечание:** документ описывает базовую архитектуру версии `1.0.0`. Последующие нововведения (протоколы `codex-q-<id>://`, синхронизация плагинов/MCP, уведомления, `QuickSwitcherWindow`, персональные `<ИмяАккаунта>.exe` с вшитыми иконками) перечислены в [`CHANGELOG.md`](../CHANGELOG.md).

## 1. Выбор технологического стека

Выбран стек: **C# / .NET 10 / WPF (x64, self-contained)**.

| Критерий | WPF (.NET 10) | WinUI 3 | Electron / Web |
|---|---|---|---|
| Нативный EXE, низкий RAM/CPU | ✅ ~40–65 МБ RAM, быстрый старт | ⚠️ Тяжелее App SDK runtime | ❌ 180–350 МБ RAM, нарушение духа задачи |
| Sunset Dark Liquid Glass (градиенты, многослойные тени, кастомные карточки, анимации, DWM Mica/Acrylic) | ✅ Полный контроль `ControlTemplate`, `RenderTransform`, `Storyboard`, `DropShadowEffect`, DWM `DwmSetWindowAttribute` | ✅ Хороший backdrop, сложнее произвольные слоистые тени и карточки | ⚠️ Не нативный |
| Локальный SDK на ПК | ✅ .NET `10.0.405` уже установлен | ⚠️ Требует дополнительных workload/SDK | ❌ |
| Self-contained публикация | ✅ `win-x64`, не требует ручной установки .NET Runtime | ⚠️ Сложнее в оффлайн-установщике | ❌ |
| Интеграция с Win32 (`NtQueryInformationProcess`, `WM_ENDSESSION`, `IPropertyStore`, `NotifyIcon`, `Mutex`) | ✅ Прямая и надёжная | ✅ Возможна, но больше обвязки | ❌ |
| Визуальная преемственность к PromptDeck | ✅ PromptDeck также построен на WPF + `Tokens.SunsetDark.xaml` | ⚠️ | ❌ |

## 2. Модульная структура решения (`ChatGPTSwitcherQ.slnx` / `.sln`)

```text
src/
├── ChatGPT.SwitcherQ.Core/            # Доменные модели, статусы, настройки, локализация (RU/EN), контракты (интерфейсы)
├── ChatGPT.SwitcherQ.Security/        # Валидация ID/путей, защита от reparse points/junctions, чтение только public display claims из JWT, редактирование логов
├── ChatGPT.SwitcherQ.Storage/         # Атомарное хранилище settings.json (Mutex/FileShare.None + temp/fsync/replace + .bak восстановление), журнал событий, резервные копии
├── ChatGPT.SwitcherQ.Profiles/        # ProfileService: CRUD, стабильные profile-NNN ID, config.toml (UTF-8 no-BOM), пиннинг, порядок, акценты, иконки, ярлыки
├── ChatGPT.SwitcherQ.Launcher/        # Обнаружение OpenAI.Codex (execution alias + AppModel registry + fallback), очистка окружения, изолированный запуск, контроль манифеста расширения
├── ChatGPT.SwitcherQ.ProcessManager/  # Чтение Win32 CommandLine (NtQueryInformationProcess, fail-closed!), сопоставление PID↔профиль, мягкий выход WM_QUERYENDSESSION/WM_ENDSESSION, BringForward, AppUserModelID + .ico бейджи, OpenAll/CloseAll
├── ChatGPT.SwitcherQ.Diagnostics/     # Проверка совместимости после обновлений ChatGPT, безопасный редактированный диагностический отчёт, размеры профилей
├── ChatGPT.SwitcherQ.Updater/         # Информация о версии и безопасная проверка локальной/официальной совместимости без удалённого выполнения скриптов
├── ChatGPT.SwitcherQ.UI/              # Дизайн-система Sunset Dark Liquid Glass (токены, кисти, шаблоны карточек, стили кнопок/полей/модалей, конвертеры, векторные иконки)
└── ChatGPT.SwitcherQ.App/             # WPF EXE (ChatGPTSwitcherQ.exe): MVVM ViewModels, MainWindow, AddAccountWizard, ProfileEditor, SettingsModal, DiagnosticsModal, DeleteConfirmModal, System Tray, Startup, single-instance Mutex

tests/
└── ChatGPT.SwitcherQ.Tests/           # Модульные, интеграционные, security и VM-тесты (фейковый launcher/process manager + реальный smoke-тест с флагом)
```

## 3. Хранилище данных (`%LOCALAPPDATA%\ChatGPTSwitcherQ\`)

```text
%LOCALAPPDATA%\ChatGPTSwitcherQ\
├── profiles\
│   ├── profile-001\
│   │   ├── codex\       # CODEX_HOME (config.toml UTF-8 no-BOM, auth.json, sqlite, sessions, mcp)
│   │   ├── electron\    # CODEX_ELECTRON_USER_DATA_PATH & --user-data-dir
│   │   └── config\      # badge.ico и служебные метаданные профиля (без секретов)
│   └── profile-002\
├── logs\
│   └── switcher.log     # Ротируемый журнал с редактированием чувствительных данных
├── cache\
├── backups\             # Автоматические резервные копии settings.json перед изменениями
├── settings.json        # Атомарно записываемый реестр профилей и настроек
├── settings.json.bak    # Последняя валидная копия
└── .lock                # Эксклюзивная блокировка на время операций записи
```

Модель идентификации:
- Стабильный ID формата `profile-001`, `profile-002`, … (только `^[a-zA-Z0-9_-]{1,32}$`, запрет зарезервированных имён Windows и служебных имён файлов).
- Email **никогда** не используется как идентификатор или имя каталога.
- Для обнаружения дублей авторизации в памяти вычисляется необратимый SHA-256 хэш от `(user_id|workspace_id)` — токены не сохраняются и не логируются.
- При удалении карточки по умолчанию **удаляется только запись из реестра** (и опциональный ярлык), папка профиля сохраняется. Полное удаление данных профиля требует отдельного явного подтверждения с проверкой отсутствия активного процесса и reparse points.

## 4. Механизм управления процессами (Fail-Closed + Zero Force-Kill by Default)

1. Получение списка процессов `ChatGPT.exe` (root-процессы без `--type=` и helper-процессы с `--type=`).
2. Чтение командной строки через **`NtQueryInformationProcess(ProcessCommandLineInformation = 60)`** с `PROCESS_QUERY_LIMITED_INFORMATION`:
   - Намного быстрее WMI (~2 мс против ~80 мс) и не зависит от службы WMI.
   - Фильтрация по пути: `OpenAI.Codex_` или `chatgpt-desktop.exe`.
   - При невозможности прочитать командную строку процесса возвращается флаг `InspectionIncomplete = true` (fail-closed: удаление/завершение блокируются, в UI показывается предупреждение).
   - Поддержка fallback: если `NtQueryInformationProcess` недоступен для процесса, используется `ManagementObjectSearcher` (либо возвращается явный fail-closed результат).
3. Сопоставление процесса с профилем по нормализованному полному пути `--user-data-dir=<profile>\electron`.
   - Основной экземпляр (`Main`) определяется как корневой процесс без `--user-data-dir` (или с путём `%APPDATA%\Codex\web\Codex` / `%APPDATA%\Codex`).
   - Switcher Q **никогда** не завершает основной `Main` при `Close All Managed Accounts`.
4. Мягкое завершение конкретного профиля:
   - Перечисление верхнеуровневых окон `Chrome_WidgetWin_1` данного PID.
   - Отправка `WM_QUERYENDSESSION`, затем `WM_ENDSESSION (wParam=1, lParam=ENDSESSION_CLOSEAPP)` через `SendMessageTimeout(SMTO_ABORTIFHUNG, 5000)`.
   - Ожидание выхода корневого PID **и всех helper-процессов** с тем же `--user-data-dir`.
   - Принудительное завершение **не выполняется** автоматически.
5. Дедупликация и фокус:
   - Клик по карточке работающего профиля вызывает `ShowWindow(SW_RESTORE)` + `SetForegroundWindow` (плюс повторный безопасный вызов `chatgpt-desktop.exe` с теми же папками, если окно скрыто в системный трей — доказано тестом 4 в `ENVIRONMENT_REPORT.md`).
6. Разделение кнопок панели задач Windows:
   - Для каждого профиля создаётся цветной многоразмерный `badge.ico` (16..256px).
   - После запуска процесса его видимые верхнеуровневые окна маркируются `AppUserModelID = ChatGPTSwitcherQ.<profileId>`, `RelaunchCommand`, `RelaunchDisplayName` и `RelaunchIconResource` через `SHGetPropertyStoreForWindow` + `ITaskbarList` refresh.
   - По желанию пользователя создаются индивидуальные ярлыки на рабочем столе с тем же `AppUserModelID` и уникальным `profileId`.

## 5. Жизненный цикл UI и дизайн Sunset Dark Liquid Glass

- **Окно**: Borderless `WindowChrome` с нативным скруглением Windows 11 (`DWMWA_WINDOW_CORNER_PREFERENCE = Round`), тёмным режимом DWM (`DWMWA_USE_IMMERSIVE_DARK_MODE`) и Acrylic/Mica backdrop поверх глубокого градиента `#101014` → `#17141F` с мягкими закатными свечениями (`#FF8A5B`, `#FF6478`, `#9467E8`).
- **Верхняя часть (центр)**: Название **ChatGPT Switcher Q**, подзаголовок *Your accounts. Your workspaces. One launcher.*, компактная панель действий (поиск, фильтр/сортировка, `Открыть все`, `Закрыть управляемые`, `Настройки`, `Диагностика`, индикатор основного ChatGPT).
- **Первый запуск (0 профилей)**: По центру — **две пустые вертикальные карточки Liquid Glass** (по мотивам композиции карточек PromptDeck: двойная тонкая рамка, аура, центрированная иконка `+`, «Добавить аккаунт», краткое описание, hover-подъём и нажатие).
- **Динамическая сетка (1, 2, 3, 5, 10+ профилей)**: Адаптивный `WrapPanel` с центрированием рядов внутри плавного `ScrollViewer`. После 1-го профиля — 1 карточка + 1 «Добавить аккаунт». При 2+ профилях — все карточки профилей (закреплённые первыми) + аккуратная карточка «Добавить аккаунт».
- **Карточка профиля**: Акцентная рамка, бейдж/иконка/инициалы, метка избранного, название, email (если найден не-секретный claim), план (`Plus`, `Team` и т.п.), живой статус (`Не запущен` / `Запускается` / `Работает` / `Требуется авторизация` / `Ошибка запуска`), кнопка `Открыть`/`Показать`, меню `⋮` (`Открыть`, `Перезапустить`, `Закрыть`, `Переименовать`, `Изменить иконку и цвет`, `Закрепить`, `Создать ярлык`, `Открыть папку профиля`, `Диагностика`, `Удалить профиль`).
- **Мастер добавления аккаунта**: Шаг 1 (название, цвет, иконка, создание ярлыка/автозапуска), Шаг 2 (автоматическое создание изолированной среды, проверка ChatGPT, запуск окна входа), Шаг 3 (живое ожидание успешного входа без перехвата паролей/токенов, возможность завершить сразу или пропустить и войти позже).
- **Режим уменьшенной анимации**: Автоматически уважает `SystemParameters.ClientAreaAnimation`, плюс ручной переключатель в настройках.
