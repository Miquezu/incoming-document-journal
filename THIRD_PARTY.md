# Сторонние компоненты

Прямые runtime-зависимости заданы точными версиями в csproj:

- .NET / WPF и Microsoft.Extensions.Configuration (Json, EnvironmentVariables, Binder) — Microsoft, MIT / соответствующие runtime notices. Identity/PasswordHasher в приложении отсутствуют.
- CommunityToolkit.Mvvm — .NET Community Toolkit, MIT.
- MaterialDesignThemes (+ транзитивные MaterialDesignColors, Microsoft.Xaml.Behaviors.Wpf) — лицензии их NuGet-пакетов, преимущественно MIT.
- OpenMcdf 3.4.0 — [MPL-2.0](https://www.mozilla.org/MPL/2.0/), чтение контейнера `.doc`; используется без изменений. `LICENSE-OpenMcdf.txt` включён в поставку. Исходный код компонента: [OpenMcdf 3.4.0](https://github.com/openmcdf/openmcdf/tree/v3.4.0).
- Microsoft.EntityFrameworkCore.Sqlite / EF Core / Microsoft.Data.Sqlite — Microsoft, MIT. SQLitePCLRaw — лицензии соответствующих NuGet-пакетов; встроенная SQLite — public domain. `Microsoft.EntityFrameworkCore.Design` используется для создания миграций, а не вместо runtime-хранения.
- PdfPig 0.1.16 — Apache-2.0, текст первой страницы PDF; RapidOcrNet 4.2.0 и публичные модели PP-OCRv5 Cyrillic (PaddleOCR/RapidAI) — Apache-2.0. Транзитивные ONNX Runtime 1.29.0 — MIT, SkiaSharp 3.119.1 — MIT и notices его нативных компонентов, Clipper2 2.0.0 — BSL-1.0. Лицензии, upstream notices и происхождение/хеши моделей: `src/Journal.Client/Ocr/rapid/licenses/` и `Ocr/MODELS.md`, включены в публикацию вместе с PdfPig notices. Рендер PDF — системный Windows.Data.Pdf, не внешний PDFium/Ghostscript. [Сравнение с Tesseract и границы проверки](docs/OCR.md). Tesseract/Leptonica и Python в поставку не входят: у проверенной .NET-обёртки обнаружены старые встроенные image-codecs. Для ONNX OCR может потребоваться Microsoft Visual C++ 2022 x64 runtime (не скачивается приложением); чистая установка не проверялась.

Тесты: xUnit, Visual Studio test runner, Microsoft.NET.Test.Sdk; лицензии поставляются с соответствующими NuGet-пакетами. Для перечня всех транзитивных зависимостей используйте `dotnet list Journal.sln package --include-transitive`.

Npgsql и PostgreSQL не являются зависимостями приложения. Существующие portable PostgreSQL-файлы под `.local/` и прежние дистрибутивы оставлены без удаления, но текущие скрипты/тесты ими не пользуются. У прежнего PostgreSQL — PostgreSQL License, у включённых DLL — свои лицензии; это относится только к старым файлам, не новой SQLite-поставке.

Установщик компилируется внешним Inno Setup. Компилятор не является runtime-зависимостью приложения и не включается в клиент. При распространении дистрибутивов сохраняйте notices включённого .NET runtime и выполняйте условия лицензий используемых компонентов. Файлы `.local/` и тестовые секреты не предназначены для распространения.
