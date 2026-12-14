<div align="center">

<img src="assets/logo.png" width="110" alt="">

# ЯйцеПлеер

Минималистичный монохромный медиаплеер для всех видео и аудио форматов на Windows

### [⬇ Скачать последнюю версию](../../releases/latest/download/YaytsePlayer-Setup.exe)

<sub>[English below](#english)</sub>

</div>

![Главный экран](docs/screenshot-main.png)

## Использование

1. Скачай [`YaytsePlayer-Setup.exe`](../../releases/latest/download/YaytsePlayer-Setup.exe) (или открой страницу [последнего релиза](../../releases/latest)).
2. Запусти установщик — права администратора не нужны. Плеер ставится в папку пользователя, добавляет ярлыки и регистрируется в «Открыть с помощью» и «Приложениях по умолчанию» (для видео и аудио используются разные иконки).
3. Перетащи видео, музыку или изображение в окно либо открой файл из Проводника.

### Просмотр ARW и PSD

Выдели файл в Проводнике и нажми `Пробел`. Колесо меняет масштаб, `1` показывает фактический размер предпросмотра, `0` вписывает кадр в окно. Для перехода в основной плеер нажми `Enter`. Там же доступна плёнка миниатюр по `L`.

- **ARW.** Плеер выбирает самое крупное встроенное JPEG-превью камеры и учитывает ориентацию снимка. Разрешение превью зависит от камеры. Проявка RAW и правки из XMP не применяются.
- **PSD.** Плеер показывает сохранённое сводное изображение. Если его нет, используется доступная миниатюра с соответствующей пометкой. Для полного просмотра сохрани PSD с максимальной совместимостью. Большие холсты ограничены 24 Мп и 8192 пикселями по длинной стороне. Цвета CMYK и HDR при просмотре приблизительные.
- Оба формата доступны только для просмотра. Редактирование, изменение размера файла и удаление в плеере отключены. При изменении размера окна QuickLook временно использует быстрый режим отрисовки.

Обновляется плеер сам: проверяет новые версии при запуске и раз в 20 минут, а также по кнопке **Настройки → «Проверить обновления»**. Заново скачивать установщик не нужно.

> [!WARNING]
> Файл не подписан цифровой подписью, поэтому Windows SmartScreen может показать «Система Windows защитила ваш компьютер». Нажми «Подробнее», затем «Выполнить в любом случае». Исходный код полностью открыт — плеер можно проверить и собрать самому.

## Что умеет

- **Любые форматы видео и аудио** на базе `libmpv` (FFmpeg + libass + аппаратное ускорение GPU `vo=gpu-next` / D3D11): MKV, MP4, AVI, MOV, WebM, FLV, WMV, TS, MP3, FLAC, WAV, OGG, Opus, AAC, M4A, AC3, DTS и др.
- **Точное управление скоростью:** шаг `±0,1×` клавишами `Z` / `C` (работает и в русской раскладке `Я` / `С`), сброс `X`, пресеты `0,5×`, `1×`, `1,5×`, `2×`, сохранение тона голоса.
- **Перемотка и покадровый просмотр:** стрелки `←` / `→` мотают на `±15 с`, а `Shift + ←` / `Shift + →` ставят на паузу и шагают ровно по одному кадру.
- **Поворот, отражение и зум:** поворот на `±90°` (`R` / `Shift+R`), GPU-отражение по горизонтали и вертикали (`H` / `V`), приближение колесом мыши и перемещение по увеличенному кадру зажатой ЛКМ.
- **Быстрый просмотр по Пробелу (QuickLook):** выдели любое видео, аудио или фото в Проводнике Windows (включая вкладки Windows 11) или на Рабочем столе и нажми `Space` — мгновенно откроется компактное окно предпросмотра с памятью масштаба (размера окна и зума между файлами); `Space` / `Esc` закрывает, `Enter` открывает в полном плеере с того же места.
- **Просмотр и редактирование фото:** поддержка `JPG`, `PNG`, `WebP`, `GIF`, `BMP`, `TIFF`, `ICO`, `AVIF`, `SVG` — плёнка миниатюр (`L`), масштабирование к фактическому размеру `1:1` (`1`), редактор обрезки/выравнивания/поворота (`E`) с 15 геометрическими пропорциями, изменение размера изображения, печать (`Ctrl+P`), безопасное удаление в Корзину (`Del`) и живая RGB-гистограмма (`I`).
- **О файле и живая RGB-гистограмма (`I`):** карточка с типом файла, разрешением, размером, битрейтом, кодеками и динамической цветовой гистограммой прямо в реальном времени.
- **Компактный аудиоплеер:** для музыки и голосовых сообщений открывается аккуратное компактное окно с логотипом-нотой и реальным 32-полосным FFT-спектром (WASAPI Process Loopback — реагирует на реальные частоты и громкость звука).
- **Чистый монохромный интерфейс:** видео во всё окно без верхних рамок, полупрозрачная нижняя панель с автоскрытием через 2,5 секунды, тёмная и светлая темы, русский и английский язык, плейлист, выбор дорожек и субтитров, снимки кадров (`S`).

<div align="center">
<img src="docs/screenshot-audio.png" width="540" alt="Компактный аудиоплеер">
</div>

## Горячие клавиши

| Клавиша | Действие |
|---|---|
| `Space` / `K` | Пауза / Воспроизведение |
| `Z` / `C` (`Я` / `С`) | Скорость `−0,1×` / `+0,1×` (`X` — сбросить на `1,0×`) |
| `←` / `→` | Перемотка на `±15 с` |
| `Shift + ←` / `Shift + →` | Пауза и шаг на 1 кадр назад / вперёд |
| `Колесо мыши` | Зум видео (`ЛКМ` — перетаскивание, `0` или `СКМ` — сброс 100%) |
| `R` / `Shift + R` | Поворот видео на `+90°` / `−90°` |
| `H` / `V` | Отражение по горизонтали / вертикали (GPU-шейдер) |
| `↑` / `↓` / `M` | Громкость `±5%` / выключить звук |
| `S` | Снимок кадра (PNG в `Изображения\YaytsePlayer`) |
| `F` / двойной клик | Полный экран |
| `T` | Поверх всех окон |

## Сборка из исходников

Нужна только Windows 10/11 (встроенный компилятор .NET Framework 4.8 `csc.exe`, отдельный SDK не требуется).

1. Положи в корень проекта `libmpv-2.dll` (x64, [shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake/releases)) и DLL от Microsoft WebView2 (`Microsoft.Web.WebView2.Core.dll`, `Microsoft.Web.WebView2.WinForms.dll`, `WebView2Loader.dll`).
2. Запусти `build.bat` (соберёт `YaytsePlayer.exe`) или `build_setup.bat` (соберёт `YaytsePlayer-Setup.exe` и `YaytsePlayer-Update.zip`).

| Путь | Что там |
|---|---|
| `src/PlayerForm.cs` | главное окно, прозрачный WebView2-оверлей поверх `libmpv`, хоткеи, компактный аудиорежим |
| `src/MpvEngine.cs` | обёртка над `libmpv-2.dll`, GPU-шейдеры отражения, зум, панорамирование, кеш метаданных |
| `src/AudioSpectrum.cs` | захват звука процесса через WASAPI Process Loopback и 2048-точечный FFT |
| `src/PhotoTools.cs` | разблокированная загрузка изображений с EXIF, миниатюры для плёнки, бикубический ресайз, печать и Корзина |
| `src/DocumentPreview.cs` | чтение встроенных JPEG из ARW и сводного изображения или миниатюры PSD |
| `src/QuickLook.cs` | фоновый трей-агент, перехват `Space` в Проводнике/Рабочем столе и нативное окно быстрого просмотра с памятью масштаба |
| `src/UpdateManager.cs` | проверка релизов на GitHub, фоновая загрузка и автоматическая установка обновлений |
| `ui/ui.html` | весь интерфейс плеера одним файлом |
| `installer/` | установщик (`Setup.cs`) и деинсталлятор (`Uninstall.cs`) с регистрацией видео/аудио иконок |

Запусти `tests/run.ps1` из PowerShell для проверки декодеров на тестовых файлах. Тесты не запускают установщик.

## Лицензирование

Проект распространяется по лицензии [MIT](LICENSE). Автор: owori.
`libmpv` и `WebView2` не входят в репозиторий и распространяются по своим лицензиям.

---

<a name="english"></a>
## English

YaytsePlayer is a minimalist monochrome Windows desktop player for all video and audio formats, powered by `libmpv` (`vo=gpu-next`) and `WebView2`.

**[⬇ Download the latest release](../../releases/latest/download/YaytsePlayer-Setup.exe)**: run `YaytsePlayer-Setup.exe` — no admin rights needed. Registers video and audio file associations (with separate Play and Music-Note icons) and updates itself automatically from GitHub Releases (Settings → Check for updates).

- Plays virtually every video and audio format with GPU hardware decoding.
- Smooth speed stepping (`Z`/`C` ±0.1×, `X` reset, presets `0.5×` / `1×` / `1.5×` / `2×`, pitch preservation).
- `←`/`→` ±15s seek, `Shift+←`/`→` single-frame step, mouse-wheel zoom + LMB pan, `±90°` rotation (`R`), GPU H/V flip (`H`/`V`), PNG screenshots (`S`).
- Spacebar Quick Preview (QuickLook) directly from Windows 10/11 Explorer (including tabs) and Desktop — press `Space` to peek, `Enter` to continue in the full player.
- Read-only Sony ARW and Photoshop PSD previews in QuickLook and the main window. The viewer uses the camera JPEG or the saved composite. Enable Maximize Compatibility in Photoshop to include a composite. If only a thumbnail is available, the viewer labels it.
- Real-time file metadata panel (`I`) with a live dynamic RGB + Luminance color histogram.
- Compact audio mini-player with a real 32-band WASAPI Process Loopback FFT visualizer.
- Dark & light monochrome themes, Russian & English UI, auto-hiding translucent bottom bar (2.5s AFK).

Licensed under [MIT](LICENSE).
