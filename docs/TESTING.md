# Проверки

## Предложенный и ручной номер при создании — 16.11.2026

Добавлены `RegistrationNumberTests`, `RegistrationNumberClientTests` и проверки настоящих WPF-полей в прежнем STA-тесте. Схема/миграции/backup-guard и пользовательские данные не меняются; проверки создают только новые синтетические SQLite и файлы. Проверки предыдущих этапов ниже не доказывают эти изменения.

- Все три журнала и оба типа записок: предложение без записи/резервации; 9 → предложен 10 → сохранён 11 → следующий 12 → вручную 10 → следующий по-прежнему 12; разные годы, общий порядковый номер кодов/типов, совместимый `null` для прежних автоматических вызовов.
- Выданные/исправленные/архивные/удалённые номера, перезапуск и legacy `reserved_through`; запрет обычного изменения номера; положительность/Int64, прямые SQL-коллизии и rollback при сбое аудита. Два экземпляра с устаревшим предложением и гонка ручного создания с исправлением; отсутствие подмены/лишнего аудита.
- Исчерпанный Int64 без переполнения, сохранение настоящего пробела; общие папки и XLSX по **сохранённому** ручному номеру. Создание/восстановление backup с разреженными резервациями и историческим диапазоном, после восстановления пробел доступен, максимум и исходная БД не меняются.
- Клиент: предзаполнение, ручной ввод и смена даты/года, поздние ответы запросов, явная замена кнопкой, конфликт без потери полей/очереди файлов, ошибки ввода без автоматического fallback, read-only регистрации после сохранения. STA: подпись с годом, привязки, UI Automation names/live-region, клавиатурный фокус в узком окне и busy-блокировка во всех трёх разделах.

Release-сборка — **0 ошибок/предупреждений**. Итоговая выбранная выборка: **80 SQLite/файловых + 30 клиентских = 110 успешных**, **0 ошибок/пропусков**; полный набор не запускался. Из них 31 новый случай данных и 20 новых клиентских, плюс расширение прежнего STA-теста. Результаты: `artifacts/test-results/registration-numbers-implementation-20261116/{build-verified.log,data-final.trx,client-verified.trx,diff-check.log}`. `git diff --check` и отдельная whitespace-проверка двух новых файлов прошли. Снимки `screenshots/Editor-manual-number-{incoming,outgoing,memo}.png` просмотрены: год/ручной номер и отдельный код видны, пояснение помещается в узком окне; у новой карточки ненужное действие исправления скрыто до сохранения.

Промежуточный `client.trx` обнаружил ошибку новой тестовой фикстуры: после синтетического `Apply` оставался dirty-флаг, поэтому исправление закономерно было недоступно. Фикстура теперь моделирует завершённое сохранение. `client-final.trx` затем остановился на прежнем assertion нативного `IsMouseOver`; этот тест не изменялся, полный выбранный повтор `client-verified.trx` прошёл **30/30**. Промежуточные результаты сохранены, не заменяют итоговые.

**Допущение UX:** ручной номер при смене года сохраняется без дополнительного модального подтверждения; новый год и напоминание показаны рядом с полем, замена возможна только явной кнопкой. Существующие семидневные исправления/причины/архив/удаление, файловые ключи и подтверждения папок не менялись. Рабочая конфигурация/БД/вложения не открывались, коммитов нет. Полный набор, настоящий SMB/ACL, физический принтер/Office и ручная приёмка не проверялись. Инструмент независимого review в этой субсессии недоступен; собственная сверка связанных вызовов не выдаётся за независимый аудит.

Воспроизведение только выбранной выборки:

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
$data = 'FullyQualifiedName~RegistrationNumberTests|FullyQualifiedName~RegistrationCorrectionTests|FullyQualifiedName~OutgoingDocumentTests|FullyQualifiedName~MemoDocumentTests|FullyQualifiedName~BackupTests.WAL_snapshot_restores_all_journals'
$client = 'FullyQualifiedName~RegistrationNumberClientTests|FullyQualifiedName~OutgoingClientTests|FullyQualifiedName~MemoClientTests|FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Editor_blocks_editing|FullyQualifiedName~ClientTests.Editor_separates_registration_correction'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $data
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter $client
git diff --check
```

## Фильтр «Общая копия» — 15.11.2026

Release-сборка решения — **0 ошибок/предупреждений**. Выбранные **20 SQLite/файловых + 7 клиентских = 27 успешных**, **0 ошибок/пропусков**; полный набор не запускался. Из них 14 новых случаев данных и 3 клиентских, остальные — связанные регрессии, включая STA-загрузку окон. Результаты: `artifacts/test-results/shared-copy-filter-20261115/{build.log,build-final.log,data.trx,client.trx}`; сохранены синтетические UI-снимки в `screenshots/`. `git diff --check` и отдельная проверка whitespace новых тестовых файлов прошли.

Добавлен только параметр `DocumentFilter.SharedCopy`, его валидация/SQL-условие и выбор в прежнем окне фильтров. Схема/миграции, зависимости, вычисления карточки, операции копирования/переноса, реальные настройки/данные не менялись; коммитов нет.

- `SharedCopyFilterTests`: сверка с `DocumentStore`/`SharedCopyInfo.NeedsRetry` для входящих, исходящих и **обоих типов записок**. Отсутствие привязки с файлами/без, готовая/неготовая папка без вложений, полностью/частично скопированные и запланированные файлы, ошибки папки/файла (включая пустую строку), расхождения года/номера/**кода**, pending с ошибкой/без неё и отдельный прежний `MoveError` без pending. Все синтетические пути этой матрицы физически отсутствуют: сохранённый успех не становится ошибкой при поиске.
- Все четыре значения сочетаются с текущими/архивными/всеми документами. Проверены количество и вторая/запредельная страницы, весь результат `Rows` для печати и точные ID всех строк XLSX, независимо от страницы. Проверяется отсутствие побочных каталогов/аудита и изменений EF-модели.
- Отдельные сценарии проходят настоящее подтверждение при недоступном собственном корне, повтор, завершение **0 из 0**, локальную загрузку до копирования, успешное/автоматическое копирование, исправление только даты, исправление номера/кода, конфликт назначения/pending после перезапуска, отложенные файлы после переноса и явный повтор. Все четыре варианта раздела/типа. Неверные значения фильтра отвергаются Search/Rows/Export с 400, без выходного файла.
- Клиентские проверки охватывают неприменённый черновик, обновление/страницы применённой выборки, сводку/счётчик, сброс/смену и повторный выбор раздела, полный XLSX/строки печати, совпадение с предупреждением карточки. Прежний STA-тест расширен проверками нового выбора/доступного имени/клавиатурного фокуса в узком окне и видимости во всех трёх журналах; нового элемента в основном окне нет.

Воспроизведение только выбранных проверок:

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
$data = 'FullyQualifiedName~SharedCopyFilterTests|FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all|FullyQualifiedName~RegisteredMailTests.Offline_root_preserves|FullyQualifiedName~RegisteredMailTests.Registration_correction_requires|FullyQualifiedName~OutgoingDocumentTests.Code_only_correction|FullyQualifiedName~MemoDocumentTests.Validation_isolation_filters_archive_history|FullyQualifiedName~LocalJournalTests.Opens_without_accounts'
$client = 'FullyQualifiedName~SharedCopyFilterClientTests|FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Main_filter_badges|FullyQualifiedName~OutgoingClientTests.Section_switch|FullyQualifiedName~MemoClientTests.Memo_search_switches'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $data
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter $client
git diff --check
```

**Границы:** это фильтр сохранённых метаданных, не мониторинг доступности сети/диска и не автоматический повтор. Только новые синтетические SQLite/файлы `.local/test-runs/`; WPF-хост отменяет обычный startup, не открывая рабочую БД. Полный набор, реальные SMB/ACL, физический принтер/Office и ручные системные диалоги не проверялись. Независимый review-инструмент в этой сессии недоступен; выполнена собственная сверка связанных вызовов и семантики.

## Читаемость таблицы и карточки — 15.11.2026

Release-сборка решения — **0 ошибок/предупреждений**. Выбраны **18 клиентских + 5 SQLite/файловых = 23 успешных**, без ошибок/пропусков; полный набор не запускался. Результаты: `artifacts/test-results/readability-20261115/{build-final.log,client-final.trx,data-final.trx}`.

- Прежние MaterialDesign-шаблоны сохранены: усилены фон наведения/выбора, тёмная полоса выбранной строки и рамка фокусной ячейки. В STA-тесте проверены реальные `IsMouseOver` после движения указателя, выбранная строка с фокусом ячейки и после перехода на кнопку, приоритет выбора над наведением и фактические кисти шаблона. Положение указателя восстанавливается. Просмотрены `screenshots/Table-{hover-selected-focus,inactive-selection}.png`.
- Текстовые столбцы существующих разделов делят доступную ширину; даты/номер/год остаются фиксированными, тип записки и сумма компактнее. Проверены видимость/число прежних столбцов, минимумы и гибкие размеры всех трёх журналов; просмотрены `Main-readable-{JournalTab,OutgoingTab,MemoTab}.png`. Прежние проверки узкого окна, увеличенного шрифта и горизонтальной прокрутки сохранены. Площадь таблицы прежняя: **484/654 DIP (74%)** на 1360×780 и **224/394 DIP (57%)** на 760×520.
- Проверены подпись локального сохранения, её обновление при dirty/busy и доступное имя через UI Automation; фактическое сохранение новой карточки с вложением, архивное чтение. Проверены отдельные подписи общей копии: без подтверждения, успех, ошибка доступа, исправленная регистрация и незавершённый перенос; полные ошибки/пути, доступность прежних действий, автоматическое раскрытие при проблеме и предупреждение после ручного сворачивания. Проверены доступное имя общей копии, `LiveSetting` локального статуса, раскрытие регистрационных пояснений и доступный HelpText PDF-кнопки. Предупреждения об исходниках и очистке полей записки остались видимыми.
- Выборочные данные: подтверждение копирования/коллизии имён, недоступный корень с сохранением локальных вложений и повтором после перезапуска, исправление регистрации с прежней папкой, поиск/архив/история/Excel исходящих и записок. Только новые синтетические SQLite/файлы `.local/test-runs/`; рабочие настройки и данные не открывались.

Промежуточные логи сохранены: первая сборка обнаружила неоднозначный тип `DataGridTextColumn` в тесте; он уточнён. Первый UI-прогон потребовал ожидать обработку нативного движения мыши, следующий выявил неверное ожидание повторного автоматического раскрытия после ручного UI Automation collapse. Сценарии автоматического раскрытия теперь проверяются до ручного сворачивания, как отдельные состояния; проверки предупреждения после него сохранены. Итоговый `client-final.trx` — **18/18**.

Воспроизведение только выбранной выборки:

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
$client = 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Attachment_actions_distinguish|FullyQualifiedName~ClientTests.Editor_blocks_editing|FullyQualifiedName~ClientTests.Editor_separates_registration|FullyQualifiedName~ClientTests.Editor_exposes_a_separate_confirmed_move|FullyQualifiedName~ClientTests.Main_filter_badges|FullyQualifiedName~OutgoingClientTests.Section_switch|FullyQualifiedName~MemoClientTests.Memo_search_switches|FullyQualifiedName~WindowLayoutTests'
$data = 'FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all|FullyQualifiedName~RegisteredMailTests.Offline_root_preserves|FullyQualifiedName~RegisteredMailTests.Registration_correction_requires|FullyQualifiedName~OutgoingDocumentTests.Search_archive_restore_export_and_history|FullyQualifiedName~MemoDocumentTests.Validation_isolation_filters_archive_history'
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter $client
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $data
git diff --check
```

Изменены только четыре клиентских файла (`App.xaml`, `MainWindow.xaml`, `DocumentEditorWindow.xaml`, `DocumentEditorViewModel.cs`), `ClientTests.cs` и две страницы документации. Изменения подписей — только представление, не хранимые статусы. Схема, контракты, зависимости, код операций копирования/переноса и все подтверждения не менялись; коммитов нет.

**Ограничения:** не проверялись полный набор, настоящий экранный диктор/режим высокой контрастности/смена DPI, физическая клавиатура, ручные системные диалоги и реальная SMB-сеть. UI Automation и WPF-фокус проверены программно; отдельный тест наведения требует интерактивного Windows desktop. Существующие ограничения копирования/переноса сохранены, а не перепроверены целиком.

## Единый ряд разделов — 15.11.2026

Release-сборка решения — **0 ошибок/предупреждений**. Выбраны **13 клиентских + 4 SQLite/файловых = 17 успешных**, без ошибок/пропусков; полный набор не запускался. Свежие результаты: `artifacts/test-results/section-navigation-20261115/{build-verified.log,client-verified.trx,data.trx}`.

- В прежний STA-тест добавлены проверки всех шести переходов между тремя журналами, одного переносимого `JournalWorkspace`, сброса чужих фильтров/выбора и сохранения черновика при повторном выборе текущего раздела. Проверены UI Automation-имена и SelectionItem через дерево TabControl, фокус при последовательных стрелках вправо, возврат из сотрудников/истории через команду Ctrl+F и история выбранной карточки во всех трёх журналах; при занятости Ctrl+F не переключает раздел. Прежние проверки F5/обновления применённого поиска, фильтров, карточек, backup-окон и XAML-привязок сохранены.
- На **760×520** таблица занимает **224/394 DIP (57%)** рабочего блока; на **1360×780 — 484/654 DIP (74%)**. При **640×343 и FontSize=18** пройдены все три журнала: пять заголовков находятся в одном ряду без переполнения, текст заголовков действительно увеличен до 18, поле поиска не уже 160 DIP, таблица не ниже 142 DIP, пагинация доступна внешней прокруткой. Значки сотрудников/истории имеют цель 44 DIP, подписи-подсказки и доступные имена. Снимки `screenshots/Main-compact.png`, `Main-640-large-font-{JournalTab,OutgoingTab,MemoTab}.png` и `Main-640x343-large-font.png` просмотрены.
- Остальные клиентские проверки: три проверки моделей фильтров/переключения разделов и девять расчётов границ окон. Четыре проверки данных: изоляция/поиск/архив/история/Excel исходящих и записок, локальный перезапуск, WAL-backup всех журналов с восстановлением. Использованы только новые синтетические SQLite/файлы в `.local/test-runs/`.
- В первом прогоне `client.trx` новый тест ошибочно запрашивал SelectionItem у wrapper-peer самого TabItem; исправлен тестовый доступ через TabControlAutomationPeer. Проверки не ослаблены; окончательный результат — `client-verified.trx`, **13/13**. Это не ошибка приложения.

Изменены только `MainWindow.xaml`, `MainWindow.xaml.cs`, `ClientTests.cs`, `USER_GUIDE.md` и этот раздел. Сравнение SHA-256 с началом этапа подтвердило сохранность прочих незакоммиченных файлов, включая `App.xaml`, backup-окна и серверное резервирование; пункт «Резервная копия…» и его обработчик в MainWindow сохранены. Схема, зависимости и данные не менялись, коммитов нет.

Воспроизведение выбранной выборки:

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
$client = 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Main_filter_badges|FullyQualifiedName~OutgoingClientTests.Section_switch|FullyQualifiedName~MemoClientTests.Memo_search_switches|FullyQualifiedName~WindowLayoutTests'
$data = 'FullyQualifiedName~OutgoingDocumentTests.Search_archive_restore_export_and_history|FullyQualifiedName~MemoDocumentTests.Validation_isolation_filters_archive_history|FullyQualifiedName~BackupTests.WAL_snapshot_restores_all_journals|FullyQualifiedName~LocalJournalTests.Opens_without_accounts'
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter $client
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $data
git diff --check
```

**Ограничения:** обычный минимум окна **760×520** сохранён; 640×343 проверяется с временным уменьшением минимума в тесте, как при ограничении рабочей областью экрана. Настоящая смена DPI/масштаба Windows, экранный диктор, ручные системные диалоги и пользовательская приёмка не проверялись. Ctrl+F проверен через routed-команду и её штатный жест, стрелки — через WPF InputManager, не физической клавиатурой. При ещё более крупном шрифте/узкой области остаётся штатная прокрутка ряда вкладок; это не обещание размещения всех заголовков при любом масштабе.

## Полная совместимость типизированных backup-данных — 15.11.2026

Release-сборка: **0 ошибок/предупреждений**. Итоговая **выбранная** выборка: **159 SQLite/файловых + 1 WPF = 160 успешных**, **0 ошибок/пропусков**; полный набор не запускался. Свежие результаты: `artifacts/test-results/backup-values-20261115/{build-final.log,data-final.trx,client-final.trx,verified-summary.log,diff-check.log}`. Старые результаты ниже не считаются доказательством нового исправления.

Изменены только `BackupDatabaseGuard.cs`, общий `BackupStore.ValidateDatabase`, `BackupTests.cs` и документация. Проверка данных используется и созданием, и восстановлением до публикации; схема/миграции, зависимости, UI и рабочие данные не менялись. Добавлены **82 случая**, всего **135 BackupTests** и прежние **24 соседних регрессии**:

- **62 негативных архива** с правильными длинами/SHA-256 манифеста. До упаковки помощник подтверждает точный DDL, успешные `integrity_check` и `foreign_key_check`: отказ не объясняется другим повреждением/неверным хешем. Проверены `registration_date='2026-99-99'`, некалендарные/не-ISO/выходящие за DateOnly даты, nullable incoming/transfer; **-1 и max+1 для всех 11 DateTimeOffset-колонок** (включая legacy, audit, очередь, copy/move). Также Int32 overflow/underflow, nullable-числа, дробные/нечисловые/превышающие Int64 суммы, GUID/BLOB/неканонический регистр, boolean -1/2/REAL, BLOB вместо строки, неизвестные типы/коды/токен/hash/ID, служебные history/sequence. Проверяется отказ именно в ожидаемой колонке, без маркера и даже без `files/`, сохранность обоих архивов, основной SQLite/WAL/blobs и прежнего `LastBackup`.
- **Модельный проход по всем 107 скалярным колонкам 17 таблиц**, в том числе nullable и legacy: каждая непустая таблица поочерёдно получает одно некорректное значение; проверяется конкретная колонка. Для `audit.id INTEGER PRIMARY KEY` недопустимый storage class запрещает уже сам SQLite. Остальные значения отвергает scanner, без полагания на FK/CHECK/триггеры. Обработчик неизвестного CLR mapping (decimal в отдельной пустой тестовой модели) также обязан дать отказ, не пропуск.
- **11 случаев доменных границ**: неверные nullable-пары истории/owner/move, год вне 1900…9999, неположительные номера/оплата, отсутствующая сумма оплаты, отрицательный счётчик ошибок входа, недопустимые сочетания признаков/кода. Дополнительный тест обнаруживает плохой timestamp **после 4095 добавленных корректных 1-КиБ строк**; в этом прогоне отказ занял **53 мс**. Это точечная регрессия полного прохода, не нагрузочный benchmark максимального объёма.
- **2 положительных граничных восстановления** с последующей материализацией всех таблиц через EF и чтением карточек через `DocumentStore`: DateOnly min/max (для регистрации 1900…9999), все ticks 0/max, допустимые NULL, Int32 max, Int64 max для номеров/копеек. `Memo.Amount` → `Memo.ParseAmount` точно возвращает `long.MaxValue`, без округления. Есть и валидная високосная дата в исходной фикстуре.
- **3 отказа создания** для плохой даты/отрицательных/чрезмерных ticks: готовый архив/часть не публикуются, прежний `LastBackup` и байты источника/WAL сохраняются, временная SQLite удаляется. Отдельно проверена управляемая отмена scanner-а даже без достаточного числа VM-шагов для native callback.

Предыдущие регрессии опасных views/триггеров, точного DDL, SQLite progress budget, ZIP64/лимита метаданных, путей, writer-lock и WPF peer повторены. Большие каталоги опять остановлены на **16777216** байтах; managed-аллокации **177518856 / 50341344** байта, ниже прежнего assertion 256 МиБ. Это не замер RSS. Динамическое доступное имя даты/пути и прежние XAML-исправления сохранены.

Промежуточные `typed-initial.trx` / `typed-fixed.trx` фиксируют ошибки **фикстур**: сравнение WAL пересекалось с фоновой очисткой новой синтетической очереди; массовая порча колонки задевала FK/UNIQUE раньше scanner-а. Очередь перенесена только в извлечённый снимок, поколоночная порча ограничена одной строкой с отключёнными FK/CHECK/триггерами в тесте. Проверки сохранности не удалялись. Промежуточные ошибки не скрыты; окончательный результат — `data-final.trx`, **159/159**.

Воспроизведение (тот же целевой фильтр, не полный набор):

```powershell
$results = 'artifacts/test-results/backup-values-repeat-' + [Guid]::NewGuid().ToString('N')
dotnet build Journal.sln -c Release --no-restore --nologo
$filter = 'FullyQualifiedName~BackupTests|FullyQualifiedName~FileCleanupTests|FullyQualifiedName~OutputSafetyTests|FullyQualifiedName~LocalJournalTests.Opens_without_accounts|FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all|FullyQualifiedName~SqliteRegressionTests.Real_Sqlite'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $filter --logger 'trx;LogFileName=data.trx' --results-directory $results
Remove-Item Env:JOURNAL_UI_CAPTURE_DIR -ErrorAction SilentlyContinue
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName=Journal.Client.Tests.ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=client.trx' --results-directory $results
git diff --check
```

`git diff --check` и whitespace-проверка новых файлов прошли. SHA-256-сверка с началом этой задачи подтвердила, что прежние XAML/UI-исправления, startup, хранилища, миграции, зависимости и остальные файлы рабочего дерева не менялись; текущая правка ограничена перечисленными семью файлами backend/тестов/docs.

**Ограничения:** общий прежний бюджет SQLite 30 секунд/около 100 млн VM-инструкций не увеличен; полный проход может отказать большой корректной БД по ресурсу, а не подтвердить её частично. Максимальные объёмы/железные сбои/реальный SMB и ручные системные диалоги не проверялись. Это не ОС-песочница или жёсткий дедлайн синхронного диска; смысл текстового JSON/доступность внешних путей не удостоверяются. Повторный независимый reviewer недоступен, собственная проверка не выдаётся за независимый аудит. Только новые синтетические SQLite/файлы `.local/test-runs/`, без реальных данных и коммитов; [точные границы](BACKUP.md#полная-проверка-типизированного-чтения).

## Исправления независимого review резервирования — предыдущая проверка, 15.11.2026

Release-сборка: **0 ошибок и предупреждений**. Выбранная выборка — **77 SQLite/файловых + 1 WPF = 78 успешных**, **0 ошибок и пропусков**; полный набор не запускался. Результаты: `artifacts/test-results/backup-review-20261115/{build-review.log,data-review.trx,client-review.trx,verified-summary.log,diff-check.log}`.

Все четыре замечания проверены точечно:

1. Схема сравнивается не с утверждениями архива, а с эталоном из скомпилированных миграций в памяти. Добавлены отказы при `DROP TRIGGER reserve_registration_insert`, no-op под тем же именем, удалении audit-триггера при создании, лишнем опасном триггере, удалении обязательного unique-index и изменении таблицы. При сохранённых правильных определениях отдельно отвергаются удалённые резервации/счётчик и неверный раздел документа.
2. `__EFMigrationsHistory`, `audit` и `file_deletions`, заменённые views с бесконечным recursive CTE, отвергаются проверкой **схемы до чтения**; тест требует именно сообщение о схеме, не считает тайм-аут успешным отказом. Проверены virtual table, чрезмерный DDL, отключённые native-флаги views/триггеров/расширений, прерывание долгого запроса progress handler по отмене. Поломанная схема не мигрируется и не «чинится» из архива.
3. Синтетический ZIP64 с 500000 центральных записей и заявленным count `long.MaxValue`, а также обычный ZIP с длинными именами останавливаются после **16777216** прочитанных байт метаданных, до полной загрузки каталога и до создания папки результата. Измеренные аллокации текущего потока: **177522920** и **50338136** байт соответственно, оба ниже assertion **256 МиБ**. Это суммарные managed-аллокации конкретного .NET 10 reader, не замер RSS/native heap и не универсальная гарантия всех runtime. Проверен также успешный полный restore корректного небольшого ZIP64.
4. Настоящий UI Automation peer статуса последней копии получает весь текст с фактическими датой/полным путём успешной синтетической копии; после смены текста peer получает новое значение. Прежние XAML-проверки имён/привязок сохранены.

`BackupTests`: **53 случая** (прежние 34 + 19 новых); дополнительно прежние **24 регрессии** очистки/Windows-путей/SQLite/перезапуска/общей копии. Негативные архивы проверяются с сохранностью исходной БД/WAL, архива и вложений, без итогового маркера; при отказе metadata-budget новая папка вообще не создаётся. Штатная WPF-загрузка по-прежнему намеренно отменяет `App.OnStartup`, чтобы не читать рабочую конфигурацию; реальный startup MessageBox и системные диалоги вручную не проходились.

Воспроизведение:

```powershell
$results = 'artifacts/test-results/backup-review-repeat-' + [Guid]::NewGuid().ToString('N')
dotnet build Journal.sln -c Release --no-restore --nologo
$filter = 'FullyQualifiedName~BackupTests|FullyQualifiedName~FileCleanupTests|FullyQualifiedName~OutputSafetyTests|FullyQualifiedName~LocalJournalTests.Opens_without_accounts|FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all|FullyQualifiedName~SqliteRegressionTests.Real_Sqlite'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $filter --logger 'trx;LogFileName=data.trx' --results-directory $results
Remove-Item Env:JOURNAL_UI_CAPTURE_DIR -ErrorAction SilentlyContinue
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName=Journal.Client.Tests.ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=client.trx' --results-directory $results
git diff --check
```

Два промежуточных build-log фиксируют ошибки размещения `using` и EF-анализатора в новых тестах; они исправлены без отключения предупреждений. Все выполненные тестовые прогоны этой итерации прошли; окончательный результат выше относится к полной **выбранной**, не общей выборке.

Diff и связанные вызовы просмотрены; `git diff --check` и проверки новых файлов на whitespace прошли. Сверка SHA-256 с началом review-задачи подтверждает, что прежние `App.xaml`, startup-код, хранилища, миграции и зависимости не менялись. Изменения этой задачи ограничены backend-проверкой backup/двумя её помощниками, именем статуса в `BackupWindow.xaml`, целевыми тестами и документацией.

**Ограничения:** нет отдельного процесса/ОС-песочницы, жёсткого лимита RSS, проверки zero-day native-библиотек, аппаратного отказа/питания, настоящих SMB/ACL, предельных объёмов и ручной сквозной приёмки старта/диалогов. Повторный независимый reviewer в этой сессии недоступен; собственная проверка не выдаётся за независимый аудит. Вся работа — на новых синтетических SQLite/файлах `.local/test-runs/`, пользовательские данные и `REPORT.md` не изменялись, коммитов нет. Правила строгой совместимости схемы и бюджетов описаны в [BACKUP.md](BACKUP.md).

## Резервная копия SQLite и вложений — предыдущая проверка, 15.11.2026

Итоговая Release-сборка решения: **0 ошибок и предупреждений**. Повторена только целевая выборка: **58 SQLite/файловых + 1 WPF = 59 успешных**, **0 ошибок и пропусков**. Последний добавленный тест смешанного регистра GUID-ключей включён и прошёл. Полный набор не запускался.

Итоговые результаты: `artifacts/test-results/backup-completion-20261115/{build-verified.log,data-verified.trx,client-wpf-verified.trx,verified-summary.log,diff-check.log}`. Соседние `.log` содержат вывод команд. Прежние результаты в `backup/` не заменяют этот повтор после последних изменений.

- **34 случая `BackupTests`:** снимок трёх журналов с вложениями, историей и счётчиками; записи действительно находятся только в WAL, а самостоятельная копия восстанавливается без исходных WAL/SHM. Проверены пустой журнал, сохранность исходного архива/БД/WAL/blobs/внешней канарейки, отказ существующим архивам/папкам и защищённым путям, no-replace публикация при поздней коллизии, отсутствие/неверный размер локального вложения, освобождение writer-lock после ошибки. Проверены ожидание загрузки и сохранность очереди/байтов при занятом писателе через другие соединения, неизвестная дата прежних копий после перезапуска, восстановление без открытия повреждённой рабочей SQLite и GUID-ключи разного регистра в одной папке документа.
- **25 отрицательных случаев внутри этих 34:** неполный/оборванный архив, несовпадение SHA-256 и размеров, повреждённая SQLite даже с пересчитанным хешем, неизвестные схема/формат, WAL-зависимый заголовок, нарушенный FK, пересечение очереди удаления с вложениями, занятый migration-lock, лишние записи, дубликаты регистра, symlink, traversal/абсолютные/backslash/ADS-пути и превышение лимита. Отказы проверяются без итогового маркера успешного восстановления и без изменения исходных данных.
- **24 выбранные регрессии:** 4 `FileCleanupTests`, 17 `OutputSafetyTests` и по одному сценарию `LocalJournalTests.Opens_without_accounts…`, `RegisteredMailTests.Confirmation_copies_all…`, `SqliteRegressionTests.Real_Sqlite…`. Проверены короткое ожидание начала транзакции очистки, остановка при отмене, защита SQLite/хранилища и Windows-алиасов, сохранность локальных данных после перезапуска и прежнее подтверждённое копирование.
- **WPF:** реальная STA-загрузка окон, меню «Резервная копия…», обычное окно резервирования и режим `restoreOnly` — создание отключено, восстановление доступно. Прежние проверки компоновки, команд и исправленных XAML-привязок сохранены. Снимки окон не сохранялись.

Первый повтор (`data.trx`) дал **57 успешных / 1 ошибку**: сравнение физических байтов основного SQLite-файла в случае `migration-lock` допускало checkpoint между замерами, так как тест не удерживал WAL-снимок. Исправлен только тестовый порядок: читатель фиксируется до записи тестовых данных; прежние проверки БД/архива/вложений сохранены и добавлено сравнение WAL. Такой же порядок применён к проверке защищённых путей с физическим сравнением файлов. Итоговый повтор — `data-verified.trx`, **58/58**. Код приложения этим завершением не менялся.

Diff просмотрен вместе с новыми файлами и вызовами изменённых методов; `git diff --check` и проверка новых файлов на whitespace-ошибки прошли. Сверка SHA-256 файлов рабочего дерева с началом этого завершения подтвердила сохранность прежних изменений, включая `App.xaml` и `ClientTests.cs`. В этом завершении изменены только `tests/Journal.Tests/BackupTests.cs` и данный документ; это собственная проверка diff, не независимый аудит.

Воспроизведение только этой выборки, с новым каталогом результатов:

```powershell
$results = 'artifacts/test-results/backup-repeat-' + [Guid]::NewGuid().ToString('N')
dotnet build Journal.sln -c Release --no-restore --nologo
$filter = @(
  'FullyQualifiedName~BackupTests',
  'FullyQualifiedName~FileCleanupTests',
  'FullyQualifiedName~OutputSafetyTests',
  'FullyQualifiedName~LocalJournalTests.Opens_without_accounts',
  'FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all',
  'FullyQualifiedName~SqliteRegressionTests.Real_Sqlite'
) -join '|'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $filter --logger 'trx;LogFileName=data.trx' --results-directory $results
Remove-Item Env:JOURNAL_UI_CAPTURE_DIR -ErrorAction SilentlyContinue
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName=Journal.Client.Tests.ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=client-wpf.trx' --results-directory $results
git diff --check
```

**Границы проверки старта:** WPF-хост намеренно отменяет обычный `App.OnStartup`, чтобы не читать рабочую конфигурацию и не открывать пользовательскую БД. Проверены окно восстановления в нужном режиме и отдельно API восстановления при повреждённой исходной БД. Реальный переход «ошибка запуска → MessageBox → выбор архива/папки → подтверждение» вручную не проходился; повтор WPF не выдаётся за такую сквозную приёмку.

**Не проверялись:** полный набор, отдельные процессы/принудительное завершение, физический отказ диска/питания, реальные SMB/ACL/облачная синхронизация, предельные объёмы, ручные системные диалоги, публикация/установка и независимый аудит безопасности. Все SQLite, документы и файловые канарейки созданы заново в `.local/test-runs/`; пользовательские данные не открывались и не изменялись. Общие папки не входят в резервирование, автоматического перехода на восстановленную БД нет; ограничения описаны в [BACKUP.md](BACKUP.md). Существующие незакоммиченные исправления XAML и клиентского теста сохранены. `REPORT.md` не менялся; коммитов нет.

## Исправление дефектов audit-diff — 13.11.2026

Release-сборка решения: **0 ошибок/предупреждений**. Только целевая выборка: **123 SQLite/файловых + 4 клиентских = 127 успешных**, без ошибок/пропусков. `has-pending-model-changes` — расхождений нет; схема/миграции не изменены. Результаты: `artifacts/test-results/audit-fixes-review/{build-final.log,data-final.trx,client-final.trx,model-final.log}`. Прежний результат `audit-fixes/` (129 успешных) **не доказывал безопасность**: отмена после захвата lock и подмена до первого захвата ID в нём не покрывались; небезопасная автоматизация отозвана.

Перед исправлением **4 случая воспроизвели дефекты** (`audit-fixes-review/review-reproduction.trx`, ожидаемые неуспехи):

1. Реальный EF 10.0.12 задержан на 31 секунду после lock-INSERT, до подготовки истории. Отмена всего `MigrateAsync` оставила собственную строку `__EFMigrationsLock`; стек проходит через `HistoryRepository.CreateIfNotExistsAsync`, вне освобождающего `finally` реализации миграции. Тест затем освобождает **только свою** строку в новой изолированной БД.
2. Для входящих/исходящих/записок воспроизведено состояние после ошибочного захвата ID подменённого обычного стейджа: правильные маркер и ID, отсутствующий источник, чужое содержимое. Прежний fallback принимал такой каталог и переносил его. Это моделирование соответствующего устойчивого состояния, не случайный stress-race файлового наблюдателя.

Текущие **44 случая `AuditRegressionTests`**:

- 3 для миграций: чужой оставшийся lock останавливает инициализацию примерно через 30 секунд без удаления строки; живой EF-владелец освобождает собственный lock, ожидающий экземпляр продолжает. В новом случае короткий бюджет истекает **после** захвата, до истории на пустой SQLite: настоящие миграции завершаются без отмены и собственного оставшегося lock, повторная инициализация проходит.
- 28 для безопасного отказа папок: все три раздела, исправления в том же/другом году, offline-план/перезапуск/возврат доступа, сохранность локального скачивания и исходников, отсутствие создания корня/года/стейджа/назначения и записи нового ID. Существующие исходный/целевой/служебный каталоги с точным маркером не присваиваются при неподтверждённом корне. Стейдж с уже записанным точным ID не используется вместо отсутствующего источника; чужие байты остаются на месте. Прежняя пропавшая папка не заменяется даже после сброса `FolderReady` и исчезновения каталога года; противоречивые метаданные также не включают создание.
- 10 для корня: оба запрещённых имени, регистр/завершающий разделитель, отказ без изменения настройки/аудита; прежнее сохранённое значение не даёт привязать ни один раздел. Чтение исходной настройки оставлено доступным, чтобы окно настроек можно было открыть и исправить старое значение; после исправления подтверждение проходит.
- 3 для XLSX: входящие/исходящие/записки, литеральные `_xHHHH_`, `_x005F_`, нижний регистр hex, соседние/перекрывающиеся последовательности, XML-символы, кириллица/emoji/пробелы, отсутствие формул. Однопроходное SpreadsheetML-декодирование возвращает исходный текст.

Повторены **79 связанных прежних случаев** копирования/переноса существующего каталога, потери SQLite-ack, ID/маркера/no-replace/гонок/FS, разделов, XML/Excel, SQLite и неизвестной схемы; их проверки не ослаблялись. Клиент — 4 проверки регистрации/подтверждения переноса/busy/dirty/версий. Подтверждение теперь прямо сообщает, что создание новой папки при переносе не поддерживается.

Исследованы исходники **точно 10.0.12**: `Migrator`, `SqliteHistoryRepository`, `SqliteMigrationDatabaseLock`, `IMigrationsDatabaseLock`; публичные `DbCommandInterceptor`/`AddInterceptors`, native helpers проекта и `CreateDirectoryW`. Таймаут стоит перед acquisition INSERT через публичный interceptor; `MigrateAsync` вызывается без токена отмены. После успешного захвата ограничение больше не прерывает миграцию. Новых EF-internal service replacements/native PInvoke нет. `CreateDirectoryW` даёт BOOL, не непрерывный handle; имеющийся `OpenDirectoryForMove` открывает уже существующий объект. Поэтому создавать новый каталог в переносе небезопасно, и этот путь удалён, а не объявлен защищённым проверкой позднего ID.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
$filter = @(
  'FullyQualifiedName~AuditRegressionTests',
  'FullyQualifiedName~RegisteredMailMoveTests',
  'FullyQualifiedName~RegisteredMailTests',
  'FullyQualifiedName~RulesTests.Excel',
  'FullyQualifiedName~OutgoingDocumentTests.Offline_copy',
  'FullyQualifiedName~OutgoingDocumentTests.Foreign_outgoing',
  'FullyQualifiedName~OutgoingDocumentTests.Code_only_correction',
  'FullyQualifiedName~OutgoingDocumentTests.Search_archive',
  'FullyQualifiedName~MemoDocumentTests.Offline_copies',
  'FullyQualifiedName~MemoDocumentTests.Foreign_folders',
  'FullyQualifiedName~MemoDocumentTests.Validation_isolation',
  'FullyQualifiedName~SqliteTests.Existing_EF_schema',
  'FullyQualifiedName~SqliteRegressionTests.Real_Sqlite',
  'FullyQualifiedName~SqliteRegressionTests.Unknown_newer_schema',
  'FullyQualifiedName~OutputSafetyTests.Normal_download'
) -join '|'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $filter --logger 'trx;LogFileName=data-final.trx' --results-directory artifacts/test-results/audit-fixes-review
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~ClientTests.Editor_exposes_a_separate_confirmed_move|FullyQualifiedName~ClientTests.Editor_separates_registration|FullyQualifiedName~ClientTests.Editor_blocks_editing' --logger 'trx;LogFileName=client-final.trx' --results-directory artifacts/test-results/audit-fixes-review
dotnet ef migrations has-pending-model-changes --project src/Journal.Server --configuration Release --no-build
```

**Оставшееся ограничение:** исходный запрос восстановления никогда не созданной папки по исправленному пути безопасно не реализован. При неподтверждённом корне либо отсутствии и исходного каталога, и достоверного уже перенесённого назначения нужен администратор; ни stage-fallback, ни автоматического создания/перепривязки/сброса плана нет. SMB-перенос по-прежнему запрещён. Таймаут ограничивает только acquisition, а не общую длительность миграции после захвата; guard привязан к SQL SQLite-провайдера 10.0.12 и требует перепроверки при обновлении EF.

**Не проверялись:** полный набор, рабочие БД/документы, настоящие SMB/ACL/DFS/FAT32, физическая авария/питание, ручные WPF-диалоги и Office, публикация/установка. Все файлы и SQLite новые, синтетические, изолированные в `.local/test-runs/`; сеть имитировалась отсутствием собственных локальных каталогов. Коммитов нет.

## Служебные и докладные записки — предыдущая проверка, 13.11.2026

Итоговая Release-сборка решения: **0 ошибок и предупреждений**. Только выбранные проверки: **99 SQLite/файловых + 25 клиентских = 124 успешных**, **0 ошибок и пропусков**. После этого STA-тест окон повторён отдельно: **1/1 успешно** (повтор, не ещё один уникальный тест). Полный набор не запускался. Результаты: `artifacts/test-results/memo-documents/{build-final.log,data-final.trx,client-final.trx,client-wpf-repeat.trx,model-final.log,migration-forward-verified.sql,migration-structure-final.log}`. Более ранние разделы ниже — история, не замена этой проверки.

- **23 новых случая данных записок:** единая параллельная годовая нумерация обоих типов отдельно от входящих/исходящих, новый год/удаление/резервации; точный ввод рублей, обе десятичные точки, предельный Int64, отказ дробной копейке/переполнению/нулю/экспоненте, `typeof(amount_kopecks)='integer'`; автор и передача сотруднику/текстом без даты, сохранение отключённых прежних ссылок, отказ новым/несуществующим и одновременным представлениям передачи; FK `RESTRICT` для обеих ролей.
- **Поиск/сохранность:** русские строки/Ё, литеральные `%`/`_`, тип/автор/передача/получатели/точная сумма/тема, изоляция трёх журналов, архив/восстановление, stale-версия, XLSX A–K с точной текстовой суммой, история. Исправление резервирует номер для обоих типов, ошибка аудита откатывает регистрацию/счётчик/резервацию. Проверены локальные вложения/скачивание, недоступная папка и явный повтор после перезапуска, соседний корень, коллизии имён, сохранность исходников, отказ чужой папке и маркеру другого раздела, локальный NTFS-перенос с неизменным маркером.
- **76 выбранных прежних случаев:** 9 исходящих, 44 общих правил/Excel/путей/поиска и 23 точечных SQLite/файловых регрессии входящих. Включены реальная SQLite/WAL/FK/перезапуск, 40 параллельных номеров, наследуемые аккаунты/сеансы/видимость/история, старые схемы, срок исправления/резервации, подтверждённые копии и восстановление переноса после потерянного SQLite-ack. Не все классы запускались целиком.
- **Клиент:** три проверки моделей/печати записок, три исходящих, общий STA-показ окон/привязок, фильтры, busy/dirty/archive/версии/вложения/исправление/перенос; девять расчётов границ окон и три прежних сценария PDF-подсказок/очереди на синтетических данных. Настоящие WPF-окна проверены при создании/открытии/архиве записки, при передаче сотруднику, свободным текстом и очистке. Проверены отдельная вкладка, столбцы/фильтры, обязательные поля, отсутствие даты передачи/PDF-подсказок, сохранение через реальные bindings редактируемого ComboBox. Смена типа синхронизирует очищенные поля с сохранённой карточкой, не возвращает скрытый старый черновик. Прежние проверки компоновки/фокуса/прокрутки сохранены.
- **Миграция:** `has-pending-model-changes` — расхождений нет. Forward SQL от `OutgoingDocuments` просмотрен: одна транзакция, добавление полей/двух таблиц/индексов/триггеров, nullable inline-FK; без перестройки документов/истории, изменения старых пользовательских строк, сброса счётчиков или обращения к папкам. На настоящей предыдущей схеме проверены прежние входящий/исходящий, авторы/JSON истории, ключ/blob/байты, отключённое назначение и pending-план исходящей папки. Rootpage таблиц документов/истории не меняется, оба новых FK имеют `RESTRICT`, `integrity_check` — `ok`, `foreign_key_check` — 0 нарушений, Down отклоняется. Также повторены миграции из более ранних схем. **К рабочей БД SQL не применялся.**

Обнаруженные и исправленные проблемы:

1. Первое переключение вкладок в STA-хосте теста выполнялось без `DispatcherSynchronizationContext`: обычный `Application` startup намеренно отменён, а async-продолжение попадало в рабочий поток и пыталось менять привязанную коллекцию. Хост теперь явно устанавливает/проверяет WPF-контекст, как настоящий UI message loop. Тайм-ауты и assertions не ослаблены; итоговый объединённый прогон и отдельный повтор успешны.
2. При сохранённой смене типа записки модель окна удерживала скрытые поля прежнего типа и могла снова показать старую сумму/получателей. Теперь `Apply` синхронизирует сохранённые реквизиты; проверки обеих смен типа и UI усилены. Указаны обязательная тема и последствия смены типа, настройки общей папки описывают записки.
3. Первая расширенная выборка данных дала **96 успешных / 2 ошибки** только из-за устаревшего точного списка миграций. Все три найденных списка дополнены новым ID, точное сравнение сохранено; добавлена в выборку третья проверка SQLite/WAL/FK. Диагностический `data-verified.trx` оставлен, **не является итогом**; окончательный результат — `data-final.trx`, 99/99.

Воспроизведение итоговой выборки:

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
$dataFilter = @(
  'FullyQualifiedName~MemoDocumentTests',
  'FullyQualifiedName~OutgoingDocumentTests',
  'FullyQualifiedName~RulesTests',
  'FullyQualifiedName~SqliteTests.Existing_EF_schema',
  'FullyQualifiedName~SqliteTests.Optional_fields',
  'FullyQualifiedName~SqliteTests.Parallel_numbers',
  'FullyQualifiedName~SqliteRegressionTests.Real_Sqlite',
  'FullyQualifiedName~SqliteRegressionTests.Cyrillic_search',
  'FullyQualifiedName~SqliteRegressionTests.Database_constraints',
  'FullyQualifiedName~SqliteRegressionTests.Restart_preserves',
  'FullyQualifiedName~SqliteRegressionTests.Unknown_newer_schema',
  'FullyQualifiedName~LocalJournalTests.Opens_without_accounts',
  'FullyQualifiedName~LocalJournalTests.Legacy_accounts',
  'FullyQualifiedName~LocalJournalTests.Rows_and_excel',
  'FullyQualifiedName~RegistrationCorrectionTests.Invalid_requests',
  'FullyQualifiedName~RegistrationCorrectionTests.Used_numbers',
  'FullyQualifiedName~RegistrationCorrectionTests.Migration_preserves',
  'FullyQualifiedName~RegistrationCorrectionTests.Deadline_comes',
  'FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all',
  'FullyQualifiedName~RegisteredMailTests.Offline_root_preserves',
  'FullyQualifiedName~RegisteredMailTests.Additive_migration',
  'FullyQualifiedName~RegisteredMailMoveTests.Separate_move_preserves',
  'FullyQualifiedName~RegisteredMailMoveTests.Lost_SQLite_ack',
  'FullyQualifiedName~RegisteredMailMoveTests.Additive_migration',
  'FullyQualifiedName~OutputSafetyTests.Normal_download_and_export'
) -join '|'
$clientFilter = @(
  'FullyQualifiedName~MemoClientTests',
  'FullyQualifiedName~OutgoingClientTests',
  'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread',
  'FullyQualifiedName~ClientTests.Main_filter_badges',
  'FullyQualifiedName~ClientTests.Editor_separates_registration',
  'FullyQualifiedName~ClientTests.Editor_exposes_a_separate_confirmed_move',
  'FullyQualifiedName~ClientTests.Editor_blocks_editing',
  'FullyQualifiedName~ClientTests.Attachment_actions',
  'FullyQualifiedName~WindowLayoutTests',
  'FullyQualifiedName~PdfImportTests.Applying_confirmed_suggestions',
  'FullyQualifiedName~PdfImportTests.Cancelled_pdf_import',
  'FullyQualifiedName~PdfImportTests.New_card_stages'
) -join '|'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $dataFilter --logger 'trx;LogFileName=data-final.trx' --results-directory artifacts/test-results/memo-documents
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter $clientFilter --logger 'trx;LogFileName=client-final.trx' --results-directory artifacts/test-results/memo-documents
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName=Journal.Client.Tests.ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=client-wpf-repeat.trx' --results-directory artifacts/test-results/memo-documents
dotnet ef migrations has-pending-model-changes --project src/Journal.Server --configuration Release --no-build
# Только генерация SQL, не обновление рабочей SQLite:
dotnet ef migrations script 20261113091731_OutgoingDocuments 20261113112025_MemoDocuments --project src/Journal.Server --configuration Release --no-build --output artifacts/test-results/memo-documents/migration-forward-verified.sql
```

**Ограничения:** все документы/папки/SQLite созданы заново в изолированных `.local/test-runs/`; рабочие данные и личные PDF не открывались, документы наружу не отправлялись. Недоступность сети моделировалась отсутствующим локальным каталогом, не настоящим SMB. Не проверялись SMB/ACL/DFS/переподключение, физическое отключение питания, полный набор, аппаратная смена DPI, экранный диктор, ручная приёмка всех подтверждений, настоящий принтер/Office, новая публикация/установка и рабочая миграция. OCR-движок не менялся и заново не прогонялся. `REPORT.md` не изменялся; коммитов нет.

## Исходящие документы — предыдущая проверка, 13.11.2026

Итоговая Release-сборка после последних правок XAML/подсказок: **0 ошибок и предупреждений**. Запущены только выбранные тесты: **31 SQLite/файловый + 13 клиентских = 44 успешных**, **0 ошибок и пропусков**. Полный набор не запускался. Итоговые свидетельства: `artifacts/test-results/outgoing-documents/{data-verified.trx,client-verified.trx,migration-forward-verified.sql}`. История изменений — в GitHub; более ранние результаты ниже не заменяют эти проверки.

- **9 новых проверок данных исходящих:** единая параллельная годовая последовательность для 01–07 отдельно от входящих; новый год/удаление; валидация и SQL-защита кода/раздела/счётчиков; русскоязычный поиск/литеральные `%` и `_`/код-номер; архив/восстановление/Excel и stale-версии; исправления кода/даты/номера, аудит/резервации и полный откат при ошибке аудита; недоступная папка, локальное скачивание и явный повтор после перезапуска; соседний корень/коллизии имён/сохранность исходников; отказ присвоить чужую папку/неверный показанный корень; pending-перенос после смены только кода и второй локальный перенос с неизменным маркером.
- **22 выбранные регрессии входящих:** необязательные поля и перезапуск схемы; 40 параллельных номеров и отсутствие повторной выдачи; русскоязычный поиск; SQL-ограничения/append-only аудит; сохранность файлов/очереди/счётчиков; отказ неизвестной более новой схеме; отсутствие авторизации и сохранность наследуемых аккаунтов/сеансов/списков; экспорт всего фильтра; исправление регистрации/срок/резервации; миграции из прежних схем; подтверждённые копии/коллизии/повтор; локальный NTFS-перенос/потерянное SQLite-подтверждение и безопасное скачивание/экспорт. Запущены отдельные методы, не все классы.
- **Клиент:** три новых проверки исходящей карточки с отложенным вложением, защиты регистрации/кода/исполнителя при применении PDF и сброса фильтров при переключении разделов. Прежние проверки фильтров, busy/dirty/archive/версий, исправления и отдельного переноса также прошли. STA-тест реально показал входящие и исходящие окна, проверил столбцы разделов, код, поля адресата/исполнителя и PDF-проверку без ошибочной автоподстановки отправителя. Компактная таблица осталась **74% / 57%** рабочей области при 1360×780 / 760×520 DIP, прежние assertions сохранены. Проверены один синтетический текстовый PDF, сохранность заполненных полей/вложений и один настоящий локальный OCR синтетического русского скана. Личные PDF/`TemporaryLocalProbe` не запускались.
- **Миграция:** `has-pending-model-changes` не нашёл расхождений. Forward SQL просмотрен: одна транзакция, добавление полей/двух таблиц, замена уникального индекса/триггеров, без пересоздания таблиц документов/истории и без UPDATE/DELETE пользовательских строк. SQL только сгенерирован, к рабочей БД не применялся. Тест перехода с `RegisteredMailMoves` сохраняет прежние карточку/версию/время/историю/хеш/связи/файловый ключ/blob/план входящей папки; `integrity_check` даёт `ok`, `foreign_key_check` — 0 нарушений, разрушительный Down отклоняется.

В первом повторе STA-проверки обнаружена ошибка нового тестового вызова: переключение раздела запускалось вне контекста WPF Dispatcher, хотя обработчики приложения выполняются в нём. Вызов приведён к существующему образцу `Dispatcher.Invoke`; отдельный повтор и итоговый объединённый клиентский запуск успешны. Тайм-аут/проверки не ослаблялись. Неуспешный `client-attempt1.trx` и последующий отдельный `client-wpf-attempt2.trx` оставлены для диагностики, не являются итоговыми результатами.

Воспроизведение только этой выборки:

```powershell
dotnet build Journal.sln -c Release --no-restore
$dataFilter = @(
  'FullyQualifiedName~OutgoingDocumentTests',
  'FullyQualifiedName~SqliteTests.Existing_EF_schema',
  'FullyQualifiedName~SqliteTests.Optional_fields',
  'FullyQualifiedName~SqliteTests.Parallel_numbers',
  'FullyQualifiedName~SqliteRegressionTests.Cyrillic_search',
  'FullyQualifiedName~SqliteRegressionTests.Database_constraints',
  'FullyQualifiedName~SqliteRegressionTests.Restart_preserves',
  'FullyQualifiedName~SqliteRegressionTests.Unknown_newer_schema',
  'FullyQualifiedName~LocalJournalTests.Opens_without_accounts',
  'FullyQualifiedName~LocalJournalTests.Legacy_accounts',
  'FullyQualifiedName~LocalJournalTests.Rows_and_excel',
  'FullyQualifiedName~RegistrationCorrectionTests.Invalid_requests',
  'FullyQualifiedName~RegistrationCorrectionTests.Used_numbers',
  'FullyQualifiedName~RegistrationCorrectionTests.Migration_preserves',
  'FullyQualifiedName~RegistrationCorrectionTests.Deadline_comes',
  'FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all',
  'FullyQualifiedName~RegisteredMailTests.Offline_root_preserves',
  'FullyQualifiedName~RegisteredMailTests.Additive_migration',
  'FullyQualifiedName~RegisteredMailMoveTests.Separate_move_preserves',
  'FullyQualifiedName~RegisteredMailMoveTests.Lost_SQLite_ack',
  'FullyQualifiedName~RegisteredMailMoveTests.Additive_migration',
  'FullyQualifiedName~OutputSafetyTests.Normal_download_and_export'
) -join '|'
dotnet test tests/Journal.Tests -c Release --no-build --no-restore --filter $dataFilter --logger 'trx;LogFileName=data-verified.trx' --results-directory artifacts/test-results/outgoing-documents
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~OutgoingClientTests|FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Main_filter_badges|FullyQualifiedName~ClientTests.Editor_separates_registration|FullyQualifiedName~ClientTests.Editor_exposes_a_separate_confirmed_move|FullyQualifiedName~ClientTests.Editor_blocks_editing|FullyQualifiedName~ClientTests.Attachment_actions|FullyQualifiedName~PdfImportTests.Applying_confirmed_suggestions|FullyQualifiedName~PdfImportTests.Text_pdf_reads_first_page_only|FullyQualifiedName~PdfImportTests.Local_ocr_reads_a_synthetic_russian_scan' --logger 'trx;LogFileName=client-verified.trx' --results-directory artifacts/test-results/outgoing-documents
dotnet ef migrations has-pending-model-changes --project src/Journal.Server --configuration Release --no-build
# Генерация SQL, не обновление рабочей SQLite:
dotnet ef migrations script 20261112145045_RegisteredMailMoves 20261113091731_OutgoingDocuments --project src/Journal.Server --configuration Release --no-build --output artifacts/test-results/outgoing-documents/migration-forward-verified.sql
```

**Ограничения:** все базы/файлы новые, изолированные в `.local/test-runs/`; пользовательские данные и прежние каталоги не открывались/не удалялись. Недоступность сети моделировалась отсутствующим локальным каталогом, потеря подтверждения — тестовым состоянием/отказом SQLite; это не физическое отключение сервера, питания или процесса. **Настоящие SMB/ACL/DFS/переподключение не проверялись; SMB-перенос намеренно не реализован и не поддерживается.** Перенос проверялся только на локальной NTFS. Ручная приёмка всех диалогов/физической мышью/экранным диктором, принтер/Office, аппаратная смена DPI, рабочая миграция, публикация/установка и полный набор не выполнялись. `REPORT.md` не изменялся.

## Редизайн интерфейса — 13.11.2026

`dotnet build Journal.sln -c Release --no-restore --nologo`: **0 ошибок и предупреждений**. Только целевые **20 клиентских/компоновочных проверок**, все успешны, без пропусков; весь набор не запускался. После объединённого прогона STA-тест повторён отдельно **без сохранения снимков** и тоже успешен.

- Настоящие WPF-окна показаны на STA-потоке. При 1360×780 DIP таблица занимает 484 из 654 DIP рабочей области журнала (**74%**), при 760×520 — 224 из 394 DIP (**57%**). В 640×343 с увеличенным шрифтом проверена достижимость поиска и пагинации прокруткой; отдельно повторены 9 проверок расчёта границ при DPI 1–3× и разных положениях монитора/панели задач.
- Проверены четыре постоянных действия, меню «Ещё», привязки команд и доступность удаления только для архивной строки; прокрутка и фокус полей фильтров, отсутствие автоматического применения при закрытии, применение/сброс, сохранение неприменённых значений при обновлении. Отдельный тест проверяет уведомления всех 18 параметров поиска и полное описание применённых условий.
- В карточке проверены три вкладки, метка обязательной даты, доступность действий вложений через меню, раскрытие/сворачивание общей папки через UI Automation, полные пути и видимый статус остановки при исправленном номере, фокус доступной кнопки переноса. Первый и последний столбцы вложения достигаются горизонтальной и внешней прокруткой, ячейки получают фокус. Отдельно проверены pending/saved/dirty/busy/archive-состояния действий, защита версии и запрет закрытия во время операции.
- Ожидание `ApplicationIdle` не означает завершение анимации MaterialDesign: `IsExpanded` уже изменён, но содержимое ещё может быть `Collapsed`. Проверка теперь ограниченно ждёт фактической видимости и окончания появления содержимого, не отключает анимацию и затем проверяет кнопки в обеих областях прокрутки. Синтетическое вложение ставится через `StageFile`, а не добавляется напрямую в коллекцию без очереди. Для компактных диалогов проверяется достижимость содержимого, а не обязательное наличие прокрутки при полностью помещающихся полях.
- PDF-окно проверено на синтетическом изображении/строках: редактирование, очистка полей, выделение без потери прежних значений при ошибке, масштаб/совмещение рамки, режимы рядом и друг над другом, прокрутка и доступность применения. Ещё четыре точечных теста создают только синтетические PDF/файлы: отмена/постановка в очередь, несколько вложений, защита заполненных полей и отказ для повреждённого/слишком большого файла. OCR-движок в этой итерации не менялся и заново не прогонялся.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~Journal.Client.Tests.ClientTests|FullyQualifiedName~WindowLayoutTests|FullyQualifiedName~PdfImportTests.Cancelled_pdf_import|FullyQualifiedName~PdfImportTests.New_card_stages|FullyQualifiedName~PdfImportTests.Applying_confirmed|FullyQualifiedName~PdfImportTests.Empty_fields' --logger 'trx;LogFileName=ui-redesign-targeted.trx' --results-directory artifacts/test-results/ui-redesign
# Отдельный повтор WPF без JOURNAL_UI_CAPTURE_DIR:
dotnet test tests/Journal.Client.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName=Journal.Client.Tests.ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=ui-redesign-wpf-repeat.trx' --results-directory artifacts/test-results/ui-redesign
```

Итоговые TRX — `artifacts/test-results/ui-redesign/ui-redesign-targeted.trx` и `ui-redesign-wpf-repeat.trx`; синтетические снимки — `captures/`. Промежуточные диагностические/неуспешные прогоны оставлены отдельно и не являются итогом. Все файлы и SQLite — только новые изолированные `.local/test-runs/…`; путь `D:\Synthetic` в UI-проверке — строковая фикстура, операций переноса по нему нет. Рабочие базы, прежние файлы и реальные PDF не открывались. `TemporaryLocalProbe` намеренно не запускался: он читает личные PDF.

**Границы:** полный набор, аппаратное переключение DPI/мониторов, физическая работа мышью/экранным диктором, ручной проход всех подтверждений, SMB/ACL, реальный принтер/Office, публикация и установка не проверялись. Схема/миграции, бизнес-сервисы и зависимости редизайном не изменены. Ниже — история предыдущих итераций, не текущая компоновка.

## Удаление авторизации — 12.11.2026

Release-сборка прошла без ошибок и предупреждений. Точечные проверки: 27 SQLite/файловых, 9 клиентских и 1 WPF-тест; приложение также запущено локально без окна входа. Результаты — `.local/test-results/auth-removal/`. Полный набор, установка и реальные пользовательские базы не проверялись.

## Исправления ревью переноса: устаревший копировщик и ФС — 12.11.2026

Release-сборка решения — **0 ошибок/предупреждений**, только целевые **92 файловых/SQLite + 4 клиентских = 96** тестов, без ошибок/пропусков. Модель/миграции не менялись. Новый результат ограничивает перенос **локальной NTFS**; прошлые результаты ниже не являются обещанием поддержки SMB/FAT32.

13 новых случаев в `RegisteredMailMoveTests`:

- Два детерминированных барьера реальных событий EF: старый копировщик приостановлен после проверки регистрации/сохранения канонического корня, а затем отдельным случаем — в `EnsureFolder` после сброса `CopiedAt`, до публикации отсутствующей папки. Другой `LocalJournal` получает именно немедленный конфликт общей операции на исправление и перенос (не ждёт SQLite writer). После освобождения копировщик заканчивает, исправление/перенос проходят, старый путь не воссоздаётся, копии/подтверждения и байты назначения сохранены. Тем самым покрыта гонка **после** проверки, а не только повторная проверка перед ней.
- 8 отрицательных случаев политики ФС на моделируемых метаданных: FAT/FAT32/exFAT/ReFS/неизвестная и remote FAT32/NTFS, включая дополнительные флаги устройства. Remote NTFS не принимается за локальную. Это unit-проверка политики, **не** реальные FAT32-диск или SMB.
- Нативный положительный случай: локальный NTFS-ID остаётся тем же после реального rename между родителями. Прежние два сценария потери SQLite-ack после rename/подмены назначения также повторены.
- Общий mutex держится через незавершённое async-тело, исключает второго владельца, освобождается после async-ошибки; завершившийся без release тестовый поток создаёт настоящий `AbandonedMutex`, после которого операция и следующий повтор работают. Это abandon потока, не принудительное убийство процесса.
- Алиас SQLite через новый тестовый hard link получает тот же ключ mutex. SQLite через алиас не запускается (чтобы не создавать второе имя WAL); проверяется только открытие дескриптора/блокировка. Все файлы — новые тестовые, без очистки пользовательских/прежних данных.

Повторены целиком только связанные классы копирования/переноса/исправления регистрации и `OutputSafetyTests`; клиент — 4 теста модели/подтверждения и busy/dirty/версий, без нового STA-показа окон или ручного GUI.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~RegisteredMailMoveTests|FullyQualifiedName~RegisteredMailTests|FullyQualifiedName~RegistrationCorrectionTests|FullyQualifiedName~OutputSafetyTests' --logger 'trx;LogFileName=shared-folder-review-data-verified.trx' --results-directory artifacts/test-results/shared-folder-review
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests.Editor_exposes_a_separate_confirmed_move|FullyQualifiedName~ClientTests.Editor_separates_registration|FullyQualifiedName~ClientTests.Editor_blocks_editing' --logger 'trx;LogFileName=shared-folder-review-client-verified.trx' --results-directory artifacts/test-results/shared-folder-review
```

**Границы:** полный набор, реальные пользовательские БД/файлы, настоящий FAT32/SMB/ACL/DFS/переподключение, отдельные процессы/аварийное завершение процесса, питание, новая установка/публикация не проверялись. Mutex — нативный глобальный межпроцессный объект Windows; проверки выполнялись несколькими экземплярами и потоками одного тестового процесса. **Перенос по SMB/сетевым дискам отключён**, даже при сообщаемом NTFS. Для нового доступного неподдерживаемого корня отказ происходит до intent; при неизвестном/недоступном корне и у старых pending-планов состояние сохраняется, но rename без подтверждения локальной NTFS запрещён. Универсального восстановления старого pending на FAT32/SMB нет; такой план не присваивается похожей папке вслепую и требует внешнего разбора. Сетевое копирование не изменено и этой итерацией на SMB не проверено. TRX — `artifacts/test-results/shared-folder-review/`.

## Подтверждаемый перенос отдельной общей папки — 12.11.2026 (предыдущая итерация)

Release-сборка решения: **0 ошибок/предупреждений**. Только точечные проверки: **56 SQLite/файловых + 5 клиентских = 61**, без ошибок/пропусков; весь набор не запускался. Все операции — только на новых `.local/test-runs/sqlite_<GUID>/move_<GUID>/…` и отдельных клиентских SQLite. Рабочие БД/папки, прежние тестовые данные, сетевые ресурсы и пакеты не открывались/не перемещались/не удалялись.

- 15 новых `RegisteredMailMoveTests`: отдельный перенос между годами и затем в пределах года; неизменный исходный маркер; сохранность локальных файлов/исходников/версии/отложенных вложений; отсутствие копирования внутри переноса, отдельный последующий повтор копий.
- Занятое назначение: каталог с чужим файлом, каталог с копией правильного маркера, обычный файл. Сохранность источника/канареек и повтор после перемещения **собственной тестовой** помехи без удаления. Реальное native no-replace против появления каталога после открытия назначения.
- Недоступный корень имитируется переименованием исключительно своей свежей тестовой папки с сохранением содержимого; pending/ошибка переживают новый `LocalJournal`, при запуске файловых действий нет, повтор после восстановления работает. Изменившийся канонический корень и junction в годе назначения закрыты отказом.
- Сбой до rename: открытый без delete-sharing тестовый дочерний файл заставляет Windows отказать после записи directory ID; повтор отвергает подставленный источник с тем же маркером, после возврата настоящего каталога завершается. Это реальная проверка состояния между сохранением ID и rename.
- Сбой после rename до SQLite-ack имитируется запрещающим итоговый аудит триггером **только тестовой БД**: файловое переименование произошло, SQLite-привязка/аудит откатились, план/ID сохранились. После нового сеанса явный повтор признаёт только оригинальный каталог, не его копию с правильным маркером. Обычная правка/локальное добавление файлов разрешены, копирование/новая коррекция/окончательное удаление блокируются; восстановление плана разрешено и в архиве. Физического убийства процесса/отключения питания не было: проверены соответствующие устойчивые состояния, не авария оборудования.
- Параллельные экземпляры на одной тестовой SQLite: один итоговый аудит и одна папка. Реальные Windows-дескрипторы: pin копировщика не даёт переносить каталог, DELETE-lease переноса не даёт копировщику открыть его. Права, spoofed admin, stale-версия, неверные показанные пути и traversal отвергаются до durable intent; смена настройки не перенаправляет старую привязку. Reader не получает целевой путь.
- Добавочная миграция с настоящей предыдущей схемы сохраняет токен/маркер, пользователя/хеш, вложение/файловый ключ/байты и metadata копирования. Forward SQL — только семь nullable-столбцов и запись истории, без сетевых действий/пересоздания таблиц. Snapshot согласован. Дополнительно повторены прежние коррекции регистрации, выбранные основные копии/повторы/совместимость и `OutputSafetyTests` общей нативной защиты назначения.
- Клиент: новое отдельное действие/оба пути в вопросе, busy/dirty/роль/pending-состояния, отдельный повтор переноса, сохранность списка вложений; настоящее STA-показ/привязки всех окон и новой кнопки в переполнении панели. Предыдущие блокировки редактирования/версий сохранены. Ручного интерактивного подтверждения через GUI не было.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~RegisteredMailMoveTests|FullyQualifiedName~RegistrationCorrectionTests|FullyQualifiedName~RegisteredMailTests.Registration_correction|FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all|FullyQualifiedName~RegisteredMailTests.Offline_root_preserves|FullyQualifiedName~RegisteredMailTests.Recreated_directory|FullyQualifiedName~RegisteredMailTests.Shared_copy_does_not_bypass|FullyQualifiedName~RegisteredMailTests.Lost_marker|FullyQualifiedName~RegisteredMailTests.Additive_migration|FullyQualifiedName~OutputSafetyTests' --logger 'trx;LogFileName=shared-folder-move-data-final.trx' --results-directory artifacts/test-results/shared-folder-move
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Editor_exposes_a_separate_confirmed_move|FullyQualifiedName~ClientTests.Editor_separates_registration|FullyQualifiedName~ClientTests.Editor_blocks_editing' --logger 'trx;LogFileName=shared-folder-move-client-final.trx' --results-directory artifacts/test-results/shared-folder-move
dotnet ef migrations has-pending-model-changes --project src/Journal.Server --startup-project src/Journal.Server --configuration Release --no-build
# Только генерация SQL, не применение к рабочим данным:
dotnet ef migrations script 20261112113306_RegistrationCorrections 20261112145045_RegisteredMailMoves --project src/Journal.Server --startup-project src/Journal.Server --configuration Release --no-build --output artifacts/test-results/shared-folder-move/migration-forward.sql
```

Итоговые TRX/SQL — `artifacts/test-results/shared-folder-move/`. Промежуточные неуспешные native-пробы сохранены: они выявили запрет Windows на rename каталога с эксклюзивно открытым дочерним маркером. Исправление закрывает маркер только на rename при удерживаемом DELETE-дескрипторе каталога и повторно проверяет его до ack; проверки сохранности не ослаблялись.

**Не проверено:** настоящая SMB-сеть/ACL/DFS/переподключение и стабильность ID конкретного сервера, рабочие данные, авария питания/оборудования, полный набор, ручная GUI-приёмка, новая публикация/установка. Только rename в прежнем корне на одной ФС; нет cross-volume fallback, смены корня, слияния, автоматической отмены pending/пересоздания исчезнувшего источника. При отсутствии исходной папки и достоверного нового назначения нужен разбор/восстановление администратором, не пустой заменитель. Поддержка SMB не выводится из локальных NTFS-тестов. Исторические разделы ниже не описывают нынешнее отсутствие переноса или OCR.

## Локальный OCR PDF — 12.11.2026

Точечно: **10 `PdfImportTests` + 1 существующая STA-проверка ресурсов/окон**, все успешны, без пропусков. Проверены настоящий синтетический текстовый PDF (включая очень короткий текстовый слой) и русскоязычный скан через Windows/RapidOCR, только первая страница, эвристики/неоднозначность, запрет даты/номера из OCR, защита заполненных полей/регистрации/содержания и двух вложений, ошибки/размер. Новое окно реально загружено/показано с MaterialDesign; отмечены только отсутствовавшие поля. Сравнение Tesseract/RapidOCR на двух разрешённых PDF выполнено вне проекта, без копирования документов/вывода их содержания; это не эталонный замер точности. [Результаты, лицензии и ограничения](OCR.md).

```powershell
dotnet test tests/Journal.Client.Tests -c Release --filter 'FullyQualifiedName~PdfImportTests|FullyQualifiedName~Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=ocr-rapid-client-verified.trx' --results-directory artifacts/test-results/ocr
```

Полный набор, рабочая БД и чистая установка не запускались. Проверена только временная framework-dependent win-x64 публикация под `C:\Temp\opencode\journal-ocr-rapid-publish-check` (модели/notices/нативные DLL на месте; Tesseract/Leptonica/его модели, PDF и БД отсутствуют), не новый пользовательский установщик. Указанные ниже результаты — предыдущие итерации, их прежнее отсутствие OCR больше не описывает текущий исходный код.

## Исправление регистрации — 12.11.2026 (предыдущая итерация)

Release-сборка решения: **0 ошибок/предупреждений**. Только целевые проверки: **24 SQLite/файловых + 4 клиентских = 28**, все успешны, без пропусков. Полный набор не запускался. Результаты прежних итераций ниже сохранены как история, а не описание нынешних ограничений регистрации.

- Семь местных календарных дат от создания с включённым днём создания, граница полуночи/переход года, запрет времени до создания; не 168 часов. Истёкшая карточка не становится доступной после обычной правки/смены регистрационной даты/архива. Старую дату регистрации свежей записи исправлять можно.
- Валидация даты/года/положительного Int64/причины/версии; запрет изменения даты через обычный `Save`, отдельное исправление только даты. Сохранность других полей, назначений, доступа, локальных байтов, GUID и времени создания.
- Настоящие текущие права внутри `DocumentStore`, отказ поддельному административному флагу/чужому ID/ранее разжалованному автору, неавторизованному и читательскому/отозванному сеансу. Аудит содержит до/после/причину/настоящего автора и время.
- Резервации после исправления в другом/прежнем году, запрет возврата собственного прежнего номера и повторной выдачи после удаления/перезапуска; свободный новый пробел ниже счётчика разрешён, счётчик не снижается. Предел Int64 не оборачивается. Триггеры защищают диапазон, резервации, счётчик и обычный UPDATE регистрации.
- Конкурирующие исправления одной версии, двух документов на один номер и ручного исправления с автоматической выдачей; устаревшие карточка/файловая операция не затирают исправление. Принудительная ошибка вставки аудита откатывает реквизиты/версию/резервацию/счётчик целиком. Дополнительно повторены 40 параллельных автоматических регистраций и откат неверных ссылок.
- Реальная миграция из предыдущей схемы сохраняет карточку/версию/CreatedAt/UpdatedAt, логин/хеш, связи, метаданные копий, файловый ключ/байты, привязку/настройку папки, прежний аудит и канарейку общей папки. Исторический удалённый номер без счётчика и прежний диапазон до счётчика резервируются; диапазон с `long.MaxValue` не разворачивается в строки. Перезапуск не расширяет границу на новые свободные пробелы.
- Появившаяся после открытия формы привязка требует явного согласия оставить папку. Исправление не переносит/не переименовывает/не перезаписывает файлы, новый каталог не создаётся; последующие файлы остаются локальными с предупреждением. Расхождение и отказ повтора переживают перезапуск. Для ещё не привязанной карточки подтверждается новый путь. Повторён прежний основной сценарий здорового копирования/коллизий.
- Клиент: настоящее STA-показ/привязки нового окна и прежних окон; исходные дата/год/номер, пустая обязательная причина, отдельное действие и заблокированная обычная дата после создания; обновление даты/версии без потери прочих полей, запрет исправления при busy/dirty, ясный статус прежней папки и остановки копирования. Сохранены прежние блокировки формы на время записи.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~RegistrationCorrectionTests|FullyQualifiedName~RegisteredMailTests.Registration_correction|FullyQualifiedName~RegisteredMailTests.Confirmation_copies_all|FullyQualifiedName~SqliteRegressionTests.Real_Sqlite|FullyQualifiedName~SqliteRegressionTests.Database_constraints|FullyQualifiedName~SqliteTests.Existing_EF_schema|FullyQualifiedName~LocalJournalTests.First_run|FullyQualifiedName~SqliteTests.Parallel_numbers|FullyQualifiedName~SqliteTests.Failed_transaction' --logger 'trx;LogFileName=registration-correction-data-final.trx' --results-directory artifacts/test-results/registration-correction
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Editor_separates_registration|FullyQualifiedName~ClientTests.Editor_blocks_editing' --logger 'trx;LogFileName=registration-correction-client-final.trx' --results-directory artifacts/test-results/registration-correction
dotnet ef migrations has-pending-model-changes --project src/Journal.Server --startup-project src/Journal.Server --configuration Release --no-build
# Генерация SQL, не обновление рабочей БД:
dotnet ef migrations script 20261112102842_RegisteredMailCopies 20261112113306_RegistrationCorrections --project src/Journal.Server --startup-project src/Journal.Server --configuration Release --no-build --output artifacts/test-results/registration-correction/migration-forward.sql
```

Итоговые TRX и SQL — `artifacts/test-results/registration-correction/`. Модель и snapshot согласованы. Первые успешные 22+4 оставлены отдельно; итоговые после добавления конкурентной авто/ручной регистрации и повторения основного копирования — 24+4. Все проверки создавали новые `.local/test-runs/…`, рабочие/прежние тестовые данные не открывались и не изменялись.

**Не проверено:** полный набор, рабочая БД, настоящая сеть/SMB/ACL, ручное интерактивное нажатие всех действий диалога, новая публикация/установка, принтер/Office/Visual Studio. Перенос/переименование общей папки и OCR не реализованы. Уже начатая сетевая запись отдельного файла до исправления может завершиться в прежней подтверждённой папке; проверки есть перед следующим файлом, но живой SMB-сценарий не прогонялся. Старые инструкции/бинарные файлы в прежних пакетах не обновлялись.

## Исправления ревью общей копии — 12.11.2026

Release-сборка: **0 ошибок/предупреждений**. Только целевые проверки: **30 `RegisteredMailTests` (8 новых случаев) + 1 WPF = 31**, все успешны, без пропусков. Полный набор не запускался; схема и зависимости не менялись.

Новые случаи проверяют исчезновение папки с восстановлением всех прежних вложений либо устойчивым pending при недоступном локальном файле; обнаруженное отсутствие отдельной копии с отменой уже после фиксации pending; смену/очистку корня после показа пути и запрет перепривязки уже подтверждённой карточки; приоритет новых/ошибочных работ перед старой проверкой, включая старые сохранённые ошибки. Отмена имитирует общий бюджет детерминированно через реальные события EF, без ожидания 15 минут. Проверяется, что тайм-аут не помечает здоровые/непроверенные старые копии ошибочными и не повышает их приоритет в следующем повторе.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~RegisteredMailTests' --logger 'trx;LogFileName=registered-mail-review-data.trx' --results-directory artifacts/test-results/registered-mail-review
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread' --logger 'trx;LogFileName=registered-mail-review-ui.trx' --results-directory artifacts/test-results/registered-mail-review
```

Итоговые TRX — в `artifacts/test-results/registered-mail-review/`. Все операции выполнялись в новых `.local/test-runs/sqlite_<GUID>/…`: исчезновение имитируется переименованием отдельной собственной тестовой папки/копии с сохранением её байтов, пользовательские файлы не затрагиваются. Настоящая сеть, рабочая БД и интерактивное подтверждение через GUI не проверялись; WPF-тест проверяет показ/привязки окон, не ручной проход диалогов. Предыдущий более широкий прогон ниже относится к предыдущей итерации и целиком не повторялся.

## Дополнительная общая копия — 12.11.2026

Проверка намеренно точечная: **48 SQLite/файловых + 8 WPF/скачивания = 56**, все успешны, 0 пропусков. Release-сборка — 0 ошибок/предупреждений. Полный набор не запускался.

Итоговые свидетельства: `artifacts/test-results/registered-mail/registered-mail-data-final.trx`, `registered-mail-client-final.trx`; добавочный SQL — `migration-forward.sql`. Рабочая БД и настоящая сеть пользователя не открывались. Только новые изолированные папки `.local/test-runs/`, все исходники/канарейки тестов оставлены на месте. Тест валидной UNC-строки проверяет только синтаксис без сетевого I/O; SMB-приёмкой это не является.

Покрытие `RegisteredMailTests` (22 случая):

- Сохранение до подтверждения без сетевых папок; год именно даты регистрации; все локальные/последующие вложения, одинаковые имена/регистр/пустые файлы, сохранность исходников, отсутствие повторного чтения всех подтверждённых больших вложений при добавлении одного нового.
- Недоступный корень: локальные байты и метаданные доступны, результат сохраняется после перезапуска, ручной повтор копирует без повторной загрузки/изменения версии карточки.
- Чужая папка с канарейкой, с неправильным/без маркера: не присваивается и не меняется; потерянный маркер не восстанавливается в существующем каталоге; изменение канонического корня закрывается отказом.
- Уже занятое имя с идентичными байтами/каталогом/служебным именем маркера получает суффикс; предельные имена/расширения и Unicode остаются валидными.
- Потеря SQLite-подтверждения уже опубликованной копии: повтор без дубликата. Внешнее изменение общей копии: прежние байты не заменяются, корректная локальная версия получает суффикс. Настоящая гонка появления файла перед native no-replace rename не портит канарейку.
- Ошибка чтения одного локального blob не мешает копированию остальных; ошибка переживает перезапуск и снимается успешным повтором.
- Смена/очистка настройки не перенаправляет прежнюю карточку, новое подтверждение использует новый корень; удаление отдельного файла и всей карточки/локальная очередь не трогают общие копии/папку.
- Неадминистратор, отозванный сеанс и устаревшая версия не обходят проверки; технический путь не раскрывается читателю; внутреннее локальное хранилище не становится назначением.
- Настоящая миграция из **только исходной** схемы с прежними аккаунтом/хешем, номером/счётчиком, файлом и аудитом сохраняет их. Неизменность номера/года/append-only аудита проверяется прежними целевыми тестами.

Дополнительно повторены `OutputSafetyTests`, `FileCleanupTests`, выбранные миграционные/перезапускные тесты. WPF: реально показаны новые настройки и прежние окна, путь/состояния привязаны, новая кнопка доступна в переполнении, компактная таблица полностью доступна после прокрутки, обновление состояния копирования не продвигает версию поверх чужой правки; прежние блокировка редактирования/скачивание/тайм-аут/отмена сохранены.

```powershell
dotnet build Journal.sln -c Release --no-restore --nologo
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~RegisteredMailTests|FullyQualifiedName~OutputSafetyTests|FullyQualifiedName~SqliteRegressionTests.Real_Sqlite|FullyQualifiedName~SqliteRegressionTests.Database_constraints|FullyQualifiedName~SqliteRegressionTests.Restart_preserves|FullyQualifiedName~SqliteTests.Existing_EF_schema|FullyQualifiedName~LocalJournalTests.First_run|FullyQualifiedName~FileCleanupTests' --logger 'trx;LogFileName=registered-mail-data-final.trx' --results-directory artifacts/test-results/registered-mail
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread|FullyQualifiedName~ClientTests.Editor_blocks_editing|FullyQualifiedName~DownloadTests' --logger 'trx;LogFileName=registered-mail-client-final.trx' --results-directory artifacts/test-results/registered-mail
dotnet ef migrations has-pending-model-changes --project src/Journal.Server --startup-project src/Journal.Server --configuration Release --no-build
# Только генерация SQL, без обновления пользовательской БД:
dotnet ef migrations script 20261112061751_InitialSqlite 20261112102842_RegisteredMailCopies --project src/Journal.Server --startup-project src/Journal.Server --configuration Release --no-build --output artifacts/test-results/registered-mail/migration-forward.sql
```

Модель/snapshot/миграции соответствуют друг другу. Промежуточные `*-initial`, `*-regression`, `registered-mail-ui-verified.trx` сохранены, но **не являются итогом**: новые тесты выявили завершающий разделитель UNC и недостаток места в компактных главном окне/таблице вложений после добавления элементов. Исправлена логика/компоновка, не ослаблены assertions. Успешные итоговые файлы указаны выше.

Не проверено: реальная SMB/ACL/сетевая задержка/отключение оборудования, интерактивный ручной проход диалогов/CRUD, рабочая БД, полная тестовая матрица, новый пакет/установка/Visual Studio/Office/принтер и повторный аудит NuGet. Миграция/файловые операции проверены на синтетических новых каталогах. Исправление регистрационного номера/года в течение 7 дней, согласованный перенос/переименование и OCR **не реализованы** и такими тестами не подтверждаются.

## Минимальная длина пароля — 8 символов, 12.11.2026

`dotnet build Journal.sln -c Release --nologo`: **0 ошибок/предупреждений**. Только целевые тесты: **20 валидационных/SQLite + 1 WPF = 21**, все пройдены, без пропусков. TRX: `artifacts/test-results/password-minimum/{password-policy,password-hints}.trx`.

Проверены границы 7/8/9/11/12/200/201 символов (8 — минимум, не фиксированная длина), отказ для null/пустых/пробельных новых паролей, создание первого администратора через форму и bootstrap, создание пользователя, административный сброс и самостоятельная смена пароля. Проверены отзыв сеансов, сохранение хеша при редактировании без нового пароля и повторной инициализации, прежние пароли/хеширование/блокировка входа, конкурентный первый запуск и все три подсказки WPF.

```powershell
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~RulesTests.Weak_passwords|FullyQualifiedName~RulesTests.Password_length_limits|FullyQualifiedName~RulesTests.Empty_password|FullyQualifiedName~RulesTests.Password_hashes|FullyQualifiedName~LocalJournalTests.Eight_character|FullyQualifiedName~LocalJournalTests.First_run|FullyQualifiedName~LocalJournalTests.Concurrent_first_launches|FullyQualifiedName~SqliteRegressionTests.Missing_bootstrap|FullyQualifiedName~SqliteTests.Passwords_and_tokens'
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests.Wpf_resources_and_all_windows_load_on_an_sta_thread'
```

Полный набор, отдельный GUI smoke и публикация не запускались. Рабочие/существующие БД и пароли не изменялись; тесты создали новые изолированные каталоги. Архивные инструкции внутри устаревших опубликованных пакетов оставлены вместе с их прежними бинарными файлами без изменений.

## Последнее исправление независимого ревью: сохранение файлов и остановка очистки

Release-сборка: **0 ошибок/предупреждений**. Только целевые тесты: **24 SQLite/выходные файлы/очередь + 5 прежних регрессий скачивания = 29**, 0 ошибок и пропусков. Полный набор и GUI smoke в этой итерации не запускались.

- `artifacts/test-results/desktop-review/output-cleanup-verified.trx` — итоговые 24.
- `artifacts/test-results/desktop-review/download-verified.trx` — итоговые 5.

Новые `OutputSafetyTests` проверяют запрет БД/WAL/SHM/journal/внутренних blob и новых файлов в хранилище, регистр/`..`/точки/пробелы/ADS, hard links до и во время копирования, junction, фиксацию родительских каталогов и освобождение дескрипторов. Настоящий SUBST-алиас проверен и при смене цели прямо во время копирования. Есть проверки сырых UTF-16 имён без подмены имени кодировщиком, обычного скачивания/экспорта, безопасного отказа атомарной замены занятого файла и удаления временной копии. Канарейки и все данные — только в новых тестовых каталогах.

`FileCleanupTests` создают настоящую занятую SQLite: отмена инициируется обработчиком диагностического события **в момент SQLITE_BUSY** подтверждения удаления и записи ошибки повторной постановки. Проверены нормальное завершение worker, сохранение задания и успешный следующий проход после снятия блокировки. Отдельно проверен `Dispose` с faulted/cancelled задачей. Сохранён старый тест очереди со 100 неудачными удалениями; повторены сохранность при перезапуске и экспорт всей выборки.

Промежуточные неуспешные TRX оставлены на месте. Они выявили особенности Windows sharing и запрет относительного RootDirectory у Win32-обёртки rename на проверяемой старой Windows. Итог использует открытый файл и нативный handle-relative rename; успешные итоговые файлы указаны выше, не прежние `*-final.trx`.

```powershell
dotnet build Journal.sln -c Release
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~OutputSafetyTests|FullyQualifiedName~FileCleanupTests|FullyQualifiedName~SqliteTests.One_hundred_failed_deletions|FullyQualifiedName~LocalJournalTests.First_run|FullyQualifiedName~LocalJournalTests.Rows_and_excel'
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~DownloadTests'
```

Рабочие БД/файлы/службы и прежние тестовые данные не открывались и не изменялись. Временный SUBST создаётся только на свободной букве и снимается по точному собственному определению; junction/hard links относятся только к новым канарейкам. Новые пакеты не собирались. Ограничение назначения теперь явное: обычный локальный файл, без reparse/hard links; сетевое сохранение не поддерживается.

## Проверка перехода на один процесс (до исправления ревью) — 12.11.2026

Проверки намеренно ограничены сборкой и целевыми сценариями, **полный набор тестов не запускался**:

- `dotnet build Journal.sln -c Release --nologo`: 0 ошибок, 0 предупреждений, все 5 проектов собраны.
- `Journal.Tests`, целевой фильтр: **25 пройдено, 0 ошибок/пропусков**. TRX — `artifacts/test-results/desktop/desktop-critical.trx`.
- `Journal.Client.Tests`, фильтр `FullyQualifiedName~ClientTests|FullyQualifiedName~DownloadTests`: **8 пройдено, 0 ошибок/пропусков**. TRX — `artifacts/test-results/desktop/desktop-ui-files.trx`.
- Реальный Release WPF EXE: `scripts/Smoke-Client.ps1 -Executable src/Journal.Client/bin/Release/net10.0-windows/Journal.Client.exe`. Окно входа на новой изолированной БД, **один процесс, нет слушающих TCP-портов/дочерних процессов**, штатное закрытие с кодом 0. Опубликованный пакет этим запуском не проверялся.
- Синтаксис поставляемых PowerShell и исходных JSON проверен. Новые ZIP/установщик не собирались; старые пакеты не изменялись.

Целевые SQLite-сценарии: первый запуск/слабый пароль/администратор, конкурентные первые запуски без захвата учётной записи; повторное открытие с неизменными миграцией/snapshot/хешами/историей/файлами/номерами; отсутствие ASP.NET-хоста; запрет старых demo-аккаунтов/токенов; права и видимость во всех локальных операциях; экспорт/строки печати всей выборки, не страницы; отзыв доступа при отключении/смене пароля/выходе; 40 параллельных номеров, откат неверных ссылок, конкурентные правки и защита последнего администратора; русский поиск/Ё, WAL/FK, триггеры аудита, неизвестная схема, отсутствие bootstrap и устойчивая очередь файлов после перезапуска. Также проверен отказ PostgreSQL/memory/URI/shared-cache/UNC-настройкам до открытия.

WPF-сценарии: реально показанные окна с MaterialDesign, обычный и первичный вход без URL, доступность/прокрутка длинных ошибок, компактные таблицы и панели, нативное закрытие/границы; сохранение настоящего документа при заблокированном SQLite-писателе (редактирование выключено всё время ожидания); защита версии после работы с файлами; копирование с тайм-аутом/отменой/длинным именем без повреждения прежнего назначения.

Полезные старые SQLite/валидационные/XLSX/компоновочные тесты сохранены. HTTP-проверки прав адаптированы к `LocalJournal`. Удалены только тесты отсутствующих LocalTest/сетевых протоколов (Host/заголовки/URL-кодирование/HTTP-ответы). `PostgresFixture.cs`/`PostgresTests.cs` переименованы в `SqliteFixture.cs`/`SqliteTests.cs`; внешняя СУБД не нужна. Тесты не имеют условных пропусков.

### Повтор целевых проверок

```powershell
dotnet build Journal.sln -c Release
dotnet test tests/Journal.Tests -c Release --no-build --filter 'FullyQualifiedName~LocalJournalTests'
dotnet test tests/Journal.Client.Tests -c Release --no-build --filter 'FullyQualifiedName~ClientTests|FullyQualifiedName~DownloadTests'
.\scripts\Smoke-Client.ps1 -Executable .\src\Journal.Client\bin\Release\net10.0-windows\Journal.Client.exe
```

`Test.ps1 -Filter '…'` поддерживает выборочный запуск; без фильтра — полный набор только по явному выбору разработчика. Ключ `-Integration` оставлен для совместимости и не запускает серверы. Каждый прогон оставляет новые файлы в `.local/test-runs/` для осмотра. Чужие/рабочие/demo-каталоги не очищаются и не открываются тестами.

**Не проверено:** запуск кнопкой F5 в Visual Studio, настоящая рабочая БД (намеренно не открывалась), ручной GUI CRUD-проход по всем функциям, физический принтер/Office, новая публикация/установщик и чистая Windows, повторный NuGet-аудит. Совместимость проверена через сохранённую миграцию/реальные SQLite-файлы и повторное открытие, не через изменение рабочих данных. Для нестандартной существующей БД обязательно сначала проверить оба пути в настройках.

---

## Архив прежних проверок — не результат текущей версии

Ниже сохранены исторические свидетельства. Упомянутые API, LocalTest, команды запуска серверов, пакеты и полные прогоны относятся только к прежним версиям. Текущие инструкции и ограничения — выше и в [INSTALLATION.md](INSTALLATION.md).

### Исторический переход на SQLite/EF Core с локальным API — 12.11.2026

Release-сборка решения: **0 предупреждений, 0 ошибок**. Полный `scripts/Test.ps1 -Integration`: **137 пройдено, 0 ошибок, 0 пропусков** (112 серверных/контрактных и 25 WPF-клиентских). Прежние 123 сценария сохранены и переведены на SQLite; добавлено 14 регрессий. Старые имена файлов `Postgres*.cs` оставлены, но Npgsql/внешняя PostgreSQL/условные пропуски больше не используются.

Точные TRX:

- `artifacts/test-results/sqlite/sqlite-20261112-092936_net10.0_20261112093100.trx` — 112 серверных.
- `artifacts/test-results/sqlite/sqlite-20261112-092936_net10.0_20261112093031.trx` — 25 клиентских.

Проверено на реальных SQLite-файлах, **не EF InMemory**: применение и повтор миграции, соответствие model snapshot, заголовок SQLite, WAL, включённые FK; сохранность пользователей/паролей/сессий/истории/счётчиков после повторной инициализации. Отказ при неизвестной более новой схеме и безопасное завершение bootstrap после отсутствовавшего пароля.

- 40 действительно параллельных регистраций через `Task.Run`: уникальные 1–40, независимый новый год, после удаления всех — 41. Откат неверных ссылок не расходует номер; `Int64.MaxValue` не переполняется. Конкурентная правка одной версии и лишение прав последних администраторов фиксируются только один раз.
- Русский регистр и `Ё/ё` во всех текстовых фильтрах, литеральные `%`, `_` и кавычки, отсутствие SQL-инъекции. Кириллический логин уникален без учёта регистра. Поиск русского текста в JSON-аудите после удаления, поиск GUID и включительные UTC-периоды до `DateOnly.MaxValue`.
- Сотрудник/период совпадают в одном назначении; nullable-даты, отключённые сотрудники, формат списка/дат передач, сортировка входящих дат с NULL в конце, пагинация, большие номера страниц без переполнения.
- Видимость/права на чтение/поиск/rows/XLSX/файлы, 401/403/404/409; upload/download точных байтов, пустые файлы, stale-версии файлов, отказ 503 при недоступном blob без потери метаданных, запрет изменения архива. Удаление документа каскадирует метаданные/назначения, оставляет сотрудников/аудит и устойчивую очередь файлов; файлы удаляются после фиксации, в том числе после перезапуска. 100 ошибочных удалений не блокируют 101-е.
- Настоящие SQLite-триггеры запрещают менять номер/год и UPDATE/DELETE аудита; FK отвергают битые ссылки. Пароли/токены хешированы, блокировка входа и отзыв сессий сохранены.
- LocalTest: отдельная allowlist **БД и вложений**, проверка до инициализации в обычном запуске и PrepareOnly, запрет Production/Staging/сетевых адресов/прокси/browser-заголовков, заголовок и префикс токена. Положительные тесты используют новый content root под `.local/test-runs`, не существующую demo/рабочую БД. Рабочий API тоже отвергает сетевые соединения, включая Production; loopback HTTP разрешён намеренно.
- Все прежние WPF STA/компоновочные, download/cancellation, DTO/валидационные и XLSX-проверки проходят без удаления тестов. Скрипт `Start-LocalDemo.ps1 -PrepareOnly` проверен на отдельной SQLite demo-БД; PostgreSQL не запускалась и не останавливалась.
- Реальный Kestrel из Release проверен отдельно: единственный listener `127.0.0.1:5080`, SQLite-вход/административный запрос/logout, отказ 401 без заголовка и после logout, 403 при forwarded-заголовке. Собственный процесс завершён, службы не трогались. Логи — `.local/sqlite-api-smoke/9af585bdc9fc4e5c9c5bc6edee6d6924/`. Первый внешний PowerShell smoke ошибся на обёртке JSON-массива пользователей; после исправления самопроверки прошёл, API не ослаблялся.
- Публикация `scripts/Publish.ps1` прошла: автономные клиент/API и ZIP — `artifacts/sqlite/`, новые SHA-256 — `artifacts/sqlite/checksums.sha256`. В ZIP нет БД, `.local`, секретных локальных конфигов и Npgsql. **Опубликованный** API проверен на новой файловой БД в `.local/test-runs/published_185e5f1bdc4b463dbb8b0aaa13346dfb`: EF-миграция/native SQLite, вход, сотрудник/nullable-дата, русский поиск/Ё, binary upload/download, архив/восстановление/удаление, сохранность шести событий истории и следующий номер без повтора. `Smoke-Client.ps1` показал окно входа опубликованного WPF и завершил процесс с кодом 0. Новый установщик не собирался/не устанавливался.
- `dotnet list Journal.sln package --vulnerable --include-transitive` не нашёл известных уязвимых пакетов во всех пяти проектах по текущим источникам. Это не полный аудит безопасности. Все поставляемые PowerShell, JSON конфигурации/профилей и csproj синтаксически корректны.

Промежуточный запуск новых тестов остановился на xUnit-анализаторе (фильтрация перед `Assert.Single`); исправлена форма assertion, тест не удалён. Успешный итог — выше; промежуточные результаты сохранены.

Ниже — **история проверок прежней PostgreSQL-версии**, не подтверждение сетевого режима или актуальности старых пакетов. Текущие команды — в разделе «Команды».

## Последняя проверка: малая рабочая область и длинная ошибка — 11.11.2026

Release-сборка решения: **0 предупреждений, 0 ошибок**. Полный `scripts/Test.ps1 -Integration`: **123 пройдено, 0 ошибок, 0 пропусков** (25 клиентских и 98 серверных/контрактных, включая 15 PostgreSQL/HTTP-интеграций). Точные TRX: `artifacts/test-results/LATEST.txt`.

Оба дефекта сначала воспроизведены в STA-тесте на показанных окнах: область фильтров при 640×343 DIP и область полей входа при 360×360 DIP с ошибкой имели высоту 0. Соответствующие ожидаемо неуспешные прогоны сохранены как `artifacts/test-results/small-work-area/before-fix.trx` и `before-login-fix.trx`; это не итог проверки.

После исправления:

- Главное окно прокручивается целиком; конечная высота внутренней компоновки сохраняет ограниченный viewport и виртуализацию DataGrid. При 640×343 DIP внешний viewport равен 282 DIP, область фильтров — 70 DIP. Проверены полная видимость общего поиска, последнего расширенного фильтра и обеих кнопок пагинации после соответствующей прокрутки; привязки команд пагинации сохранены.
- Форма входа прокручивается целиком, включая заголовок, поля и действия. При 360×360 DIP viewport равен 241 DIP даже с ошибкой длиной 7700 символов. В обычном и LocalTest-виде проверены видимость и редактирование адреса с клавиатурным фокусом, прокрутка полного текста ошибки до конца, доступность и сохранение IsDefault у кнопки входа. Ошибка не обрезается и по-прежнему объявляется через LiveSetting.
- Регрессии добавлены в существующий единый STA smoke-тест, поэтому число клиентских тестов остаётся 25. Все прежние проверки окон, блокировки закрытия/редактирования, карточки, прав и загрузок проходят.

Отдельный прогон и снимки: `artifacts/test-results/small-work-area/client-small-work-area.trx`, `artifacts/ui-small-work-area/*.png`. Малые размеры заданы реально показанным окнам с пониженными оконными минимумами, как после ограничения рабочей областью; физические настройки монитора/DPI не менялись.

Логика авторизации, LocalTest, подтверждения и пользовательские данные не изменялись. Тесты PostgreSQL работали только в новых случайно названных БД; собственный portable-кластер после прогона остановлен. Настоящий вход в demo в этой итерации не повторялся; предыдущий GUI smoke приведён ниже. Публикации не было, прежние пакеты не актуализированы.

## Предыдущая проверка интерфейса и компактных окон — 11.11.2026

`dotnet build Journal.sln -c Release` — **0 предупреждений, 0 ошибок**. `scripts/Test.ps1 -Integration` — **123 пройдено, 0 ошибок, 0 пропусков**: 98 серверных/контрактных, включая 15 PostgreSQL/HTTP-интеграций, и 25 клиентских. Точные отчёты: `artifacts/test-results/LATEST.txt`.

- STA-тест реально показывает все окна, проверяет нативные кнопки и границы монитора, сворачивание/разворачивание и запрет нативного закрытия во время операции. Расчёты геометрии покрыты при DPI 100–300% и смещённых рабочих областях.
- При размере главного окна 760×520 DIP таблица имеет высоту 144 DIP, фильтры — видимую область 62 DIP; дополнительные действия доступны в меню переполнения однострочной панели.
- При размере карточки 620×440 DIP таблица вложений имеет высоту 142 DIP и полностью помещается в видимую область вкладки после прокрутки. Нижние кнопки остаются доступны; пояснение об обязательности полей перенесено в прокручиваемые реквизиты. Предупреждения и подтверждения сохранены.
- Подпись «Дата регистрации *» постоянная, связана с DatePicker и проверена с заполненной/пустой датой и фокусом клавиатуры.
- **Настоящий LocalTest GUI smoke прошёл**: исходный Release-клиент, вход без пароля, журнал, новая несохранённая карточка, вкладка файлов и прокрутка, выход и завершение клиента с кодом 0. Физическая проверка: DPI 120 (125%), рабочая область 1536×824 DIP; начальные размеры главного окна 1360×780 DIP, компактные 760×520 и 620×440 DIP; нативные рамки/кнопки и положения в рабочей области подтверждены. В компактных окнах высота обеих таблиц через UI Automation — 178 физических пикселей (142,4 DIP).

Журнал GUI: `artifacts/ui-design-final/localtest-gui.txt`; клиентские снимки на синтетических данных: `artifacts/ui-design-final/*.png`; регрессионный прогон: `artifacts/test-results/ui-design-final/client-layout.trx`. Локальный проверочный сценарий: `.local/ui-review/Smoke-LocalUi.ps1`.

Документы, вложения, пароли и права в demo GUI не сохранялись и не изменялись; штатные вход/выход создают служебные сеансы и аудит. Интеграционные тесты использовали новые случайные БД, без очистки существующих. Запущенные проверкой сервер и portable PostgreSQL остановлены. Публикация не выполнялась: прежние EXE/ZIP/установщик в `artifacts` не являются актуальной поставкой.

Не проверялись физический перенос между мониторами с разным DPI, все CRUD-сценарии через GUI, реальный принтер и установка. Visual Studio-профили вручную не запускались.

## Предыдущая проверка локального тестового входа (до переработки интерфейса)

Проверено 11.11.2026 после исправления изоляции цели БД: **114 тестов пройдено, 0 ошибок, 0 пропусков** — 98 серверных/контрактных (в том числе 15 реальных PostgreSQL/HTTP-интеграций) и 16 клиентских. Добавлено 13 проверок изоляции к прежнему прогону 101/101. Release-сборка — 0 предупреждений/ошибок. Этот результат предшествует итоговой проверке интерфейса выше.

Подготовка demo-БД проверена повторным запуском; реальный Kestrel слушал только `127.0.0.1:5080`, вход/административный запрос/logout через HTTP и отказы 401/403 проверены. Реальное окно WPF показало отключённый пароль; полная GUI end-to-end-проверка **не засчитана** из-за таймаута UI Automation, альтернативная команда повтора запрещена средой. Ручной запуск обоих LocalTest-профилей в Visual Studio остаётся проверкой на рабочем месте. Старые опубликованные EXE этим прогоном не перепубликовывались.

## Команды

```powershell
dotnet build Journal.sln -c Release
dotnet test Journal.sln -c Release
.\scripts\Test.ps1 -Integration
dotnet list Journal.sln package --vulnerable --include-transitive
# После публикации, в интерактивном Windows-сеансе:
.\scripts\Smoke-Client.ps1
```

Все SQLite/HTTP-интеграции выполняются и обычным `dotnet test`, без внешней СУБД, `JOURNAL_TEST_POSTGRES` и пропусков. Ключ `-Integration` сохранён для совместимости. `Test.ps1` больше не запускает/останавливает PostgreSQL. Старый `Start-TestPostgres.ps1` отказывает до действий.

Fixture создаёт новый файл `.local/test-runs/sqlite_<GUID>/journal.db` и отдельные вложения в `files/`; дополнительные изоляционные сценарии — только под тем же новым каталогом прогона. Тесты не открывают рабочую/demo-БД. БД/файлы остаются для проверки, автоматически не удаляются. Каталоги чужих прогонов также не очищаются.

## Автоматическое покрытие

- LocalTest: явный opt-in, отказ запуска в Production/Staging, запрет дополнительных Kestrel endpoints/автоматических forwarded headers, IPv4/IPv6/mapped-loopback, отказ при неизвестном/сетевом адресе и DNS-rebinding Host, browser/proxy-заголовки и обязательный специальный заголовок.
- Изоляция цели БД/файлов: разрешены только `<content root>/.local/local-test/journal.db` и `.../files`. Другие пути, UNC, memory/URI/shared-cache и PostgreSQL-строки отвергаются. Регрессии точки входа для LocalTest/PrepareOnly проверяют отказ до инициализации; положительный тест использует собственный новый content root, без обхода валидатора через DI.
- Реальная SQLite/HTTP: отдельный тестовый администратор без bootstrap-пароля, идемпотентный повторный запуск без изменения пользователя/аудита, отсутствие захвата существующего логина, сохранность обычного пользователя/пароля/сессии, защита последнего обычного администратора, отсутствие повторного включения отключённого тестового аккаунта. Тестовый токен не работает без заголовка/флага, по сети и в Production; logout его отзывает. Парольный вход для тестового пользователя закрыт даже после сброса пароля администратором.
- Формат тестового токена имеет префикс, несовместимый с прежней проверкой 64 hex-символов; обычные токены не меняются. Новый сервер не принимает legacy hex-сеанс для помеченного тестового пользователя даже при разрешённом локальном запросе.
- Клиент: отдельный маршрут с пустым `{}` без пароля, заголовок сохраняется на последующих запросах, удалённый HTTPS отвергается до отправки, обычный вход всё ещё передаёт пароль. STA-проверка окна: обычный режим сохраняет поля, локальный показывает предупреждение и не требует ввода пароля.
- Дата регистрации по умолчанию/обязательность, неизменный год, дубли назначений, ограничения видимости, JSON null, слабые пароли.
- Минимальная карточка без всех необязательных реквизитов: название отсутствует/пустое/пробельное/null; отправитель, содержание, входящие дата и номер, сотрудники/передачи и вложения могут отсутствовать. Ограничения длины заданного текста и корректность ссылок сохраняются.
- SQLite/API: создание с одной датой и телом `{}`, очистка реквизитов, нормализация null-текста в `""`, сохранение номера/истории, чтение/поиск/экспорт минимальной записи, отказ при null/неверной регистрационной дате. Повтор миграции не меняет запись/счётчик/аудит; прямой тест INSERT с пропущенными необязательными полями проверяет defaults и откатывается.
- Солёные проверяемые PBKDF2-хеши, хеширование bearer-токенов в БД, смена пароля и отзыв сеансов, блокировка после 5 ошибок.
- Параметризация SQL, литеральные `%` в поиске, белый список сортировки, страницы/диапазоны, один сотрудник и его дата в одном EXISTS.
- Проверка имён файлов, traversal/ADS/зарезервированные имена, разрешение любых расширений.
- XLSX: все XML-части корректны, отсутствуют формулы, экранирование, очистка недопустимых XML-символов. Содержание и список сотрудников разбиваются каждый на четыре ячейки без потери текста/разрыва суррогатных пар; проверены границы 32766/32767, список длиной 107500, лимит каждой ячейки, диапазон фильтра A–Q и явный отказ 422 вместо обрезания чрезмерного поля.
- **40 одновременных регистраций** в одном году: номера 1–40 без повторов; независимый следующий год начинается с 1; после удаления всех 40 следующий номер — 41, история удалённого документа сохранена.
- Откат создания при невалидной ссылке без частичного документа/номера; невозможность поменять год и перезаписать новую версию старой; нельзя окончательно удалить неархивный документ.
- Настоящая SQLite: видимость в деталях/поиске/экспорте/файлах, потоковая загрузка и лимит, очередь удаления, nullable-даты/отключённые сотрудники, конкурентное лишение прав последних администраторов, append-only-триггеры аудита.
- Очередь: 100 первых путей стабильно возвращают файловую ошибку, но 101-й удаляемый файл обрабатывается следующим проходом; ошибки остаются на повторную попытку, а не теряются.
- HTTP/TestServer: 401 без входа, 403 на изменение/аудит/файлы читателем, 404 для чужой карточки/файла, отсутствие чужих данных в rows/export; загрузка/скачивание, архив/восстановление/удаление и история; ошибочные/повторные фильтры и null; отзыв доступа при отключении; запрет сетевых соединений в Production при разрешённом loopback HTTP.
- WPF STA smoke: загрузка ресурсов MaterialDesign и построение **всех окон**, включая главную карточку и администрирование; дата назначения по умолчанию, отключение файлов до первого сохранения; запрет небезопасных URL, ISO-кодирование фильтров.
- Клиентская гонка после загрузки/удаления вложения: если промежуточный GET уже увидел чужое более новое изменение, он не подменяет edit-version при старых полях формы; требуется заново открыть карточку, чтобы не затереть чужую правку.
- Отложенный ответ сохранения: всё время ожидания редактирование выключено, доступны уведомления привязок; в реально показанной STA-карточке проверены readonly текста, отключение дат, назначений и видимости, затем их разблокирование.
- WPF: название без маркера обязательности, сохранение новой карточки с пустым названием и остальными пустыми реквизитами отправляет корректный запрос. XLSX сохраняет номер/дату записи без названия и остальных текстов.
- Управляемый HTTP-поток: заголовки приходят сразу, тело зависает. Проверены общий тайм-аут успешного и ошибочного ответа, явная отмена вызывающим кодом, сохранность прежнего файла и удаление `.part`. Тесты не ждут рабочие 15 минут, а используют короткий тайм-аут внедрённого тестового HttpClient.
- Скачивание с именами назначения длиной 220/255 символов, локальные имена открытия с сохранением расширений, включая предельную длину расширения и файл без расширения. Все записи тестов — только в сгенерированных каталогах проекта.

TRX-отчёты `Test.ps1` сохраняет в `artifacts/test-results/`. Отдельный файл `artifacts/package-audit.json` при проверке разработчиком содержит отчёт NuGet по известным уязвимостям; отсутствие уязвимостей в каталоге NuGet не означает отсутствия всех возможных ошибок.

## Что проверить на рабочем месте вручную

1. Права локального каталога БД/вложений под вашей учётной записью Windows, свободное место и запуск после перезагрузки; не сетевой/облачный диск.
2. Реальные окна WPF: изменения, история, видимость и отключение аккаунта на одном компьютере. Полная ручная GUI-приёмка именно SQLite-версии ещё нужна.
3. Открытие PDF/DOCX/скриптов штатными программами после предупреждения; антивирус/политики Office; очень большие локальные файлы.
4. Excel/LibreOffice открывает экспорт без запроса восстановления; большой журнал и Unicode. Автотесты проверяют OpenXML-структуру, но не запускают Office.
5. Реальная печать и Print to PDF: размеры страниц, поля, большие многостраничные содержания. Принтер в автоматических тестах не используется.
6. Новая публикация/установка/обновление/удаление клиента, сохранение конфигурации. Старые пакеты не актуальны, новая SQLite-публикация создаётся в `artifacts/sqlite/`. Установщик в этой итерации не проверен установкой.

Полного нагрузочного тестирования, аудита инфраструктуры и ручной приёмки всех экранов нет. Автоматические тесты не заменяют эти проверки.
