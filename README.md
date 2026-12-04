# Каталог поставщиков

Приложение WinUI 3 для Windows x64. Импортирует товары с сайтов и из прайсов и записывает их в книгу Excel с отдельным листом для каждого поставщика.

Прайсы PDF, XLS, XLSX, DOC и DOCX можно выбрать кнопкой импорта или перетащить в главное окно. Для DOC требуется Microsoft Word, для извлечения встроенных фотографий из XLS — Microsoft Excel. Импорт PDF использует текстовый слой.

## Установка

Скачайте `SupplierCatalog-Windows-x64.zip` из [GitHub Releases](https://github.com/gmmbcrimea/supplier-catalog/releases/latest), распакуйте архив целиком и запустите `SupplierCatalog.exe`.

Приложение проверяет обновления при открытии. Готовая версия запускается при следующем открытии программы. Книга Excel и настройки хранятся отдельно от версий приложения.

## Выпуск обновления

Увеличьте `Version` в проекте и соберите новую версию командой:

```powershell
dotnet publish -c Release -o bin/release-package
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory(
    (Resolve-Path bin/release-package).Path,
    (Join-Path $PWD 'SupplierCatalog-Windows-x64.zip'))
```

Создайте стабильный выпуск GitHub с тегом вида `v1.1.1` и приложите архив с указанным именем. Тег должен совпадать с версией проекта. Приложение проверяет размер архива и SHA-256, опубликованные GitHub.
