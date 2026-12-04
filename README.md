# Каталог поставщиков

Приложение WinUI 3 для Windows x64. Импортирует товары с сайтов и из прайсов и записывает их в книгу Excel с отдельным листом для каждого поставщика.

Прайсы PDF, XLS, XLSX, DOC и DOCX можно выбрать кнопкой импорта или перетащить в главное окно. Для DOC требуется Microsoft Word, для извлечения встроенных фотографий из XLS — Microsoft Excel. Импорт PDF использует текстовый слой.

## Установка

Скачайте `SupplierCatalog-Windows-x64.zip` из [GitHub Releases](https://github.com/gmmbcrimea/supplier-catalog/releases/latest), распакуйте архив целиком и запустите `SupplierCatalog.exe`.

Для запуска нужны установленные компоненты:

- .NET Runtime x64 версии 8.0 или новее. [Загрузки .NET](https://dotnet.microsoft.com/download/dotnet)
- Windows App Runtime 1.8 x64. Выберите последний установщик x64 в разделе Windows App SDK 1.8. [Загрузки Microsoft](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads-archive#supported-stable-releases)

Для автоматического чтения страниц с JavaScript дополнительно нужны Microsoft Edge и Node.js x64 версии 20 или новее. Кнопка с глобусом использует Microsoft Edge WebView2 Runtime. [Edge](https://www.microsoft.com/edge/download) · [Node.js](https://nodejs.org/download) · [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/)

Приложение при запуске скрывает служебные файлы. В обычном режиме Проводника остаются видны `SupplierCatalog.exe`, `README.md` и ваши файлы. При переносе копируйте папку целиком.

Приложение проверяет обновления при открытии. При следующем открытии готовое обновление заменяет файлы приложения в папке запуска. Ярлык должен указывать на `SupplierCatalog.exe` в этой папке: адрес файла сохраняется при обновлениях, а повторный запуск ярлыка активирует уже открытое окно. Книги Excel, настройки и файлы, не принадлежащие установке, сохраняются.

Если программа уже запускалась из кэша старого автообновления, один раз распакуйте версию 1.1.7 в папку, из которой хотите запускать каталог, и используйте ярлык на EXE в этой папке.

## Выпуск обновления

Увеличьте `Version` в проекте и опубликуйте в новую пустую папку:

```powershell
dotnet publish -c Release -o bin/release-package
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory(
    (Resolve-Path bin/release-package).Path,
    (Join-Path $PWD 'SupplierCatalog-Windows-x64.zip'))
```

Создайте стабильный выпуск GitHub с тегом вида `v1.1.1` и приложите архив с указанным именем. Тег должен совпадать с версией проекта. Приложение проверяет размер архива и SHA-256, опубликованные GitHub.
