# Интерфейс Android USB Camera и дизайн Windows 11

> **Статус.** Этот бриф — дизайн-спецификация интерфейса. Приложение переписано на C# с нативным WinUI 3
> (см. `README.md`), поэтому разделы 1, 4 и 6 описывают прежнюю версию на WebView2 и приведены как история;
> разделы 2 и 3 (правила Windows 11 и решения) реализованы нативными контролами WinUI 3:
> Mica (`MicaBackdrop`), системные тема/акцент/контрастные темы, Segoe UI Variable и type ramp, сетка 4 px,
> `SettingsCard` и `NavigationView`, `InfoBar` для ошибок, `ToggleSwitch` для настроек, которые действуют сразу,
> клавиатура и Narrator (`AutomationProperties`), Per-Monitor DPI, значок в области уведомлений с нативным меню.
> Настройки изображения (зум, зеркало, яркость, контраст, насыщенность) вынесены со страницы Settings в правую
> панель главного окна (`SplitView`, `PanePlacement="Right"`): рядом с превью при ширине страницы от 880 epx,
> поверх него (Acrylic, light dismiss) в узком окне; группы Framing и Color, кнопка Reset; изменения действуют сразу.


Краткий дизайн-бриф: какие правила Microsoft применимы к этому приложению и что мы из них делаем.
Используются только первичные источники (learn.microsoft.com). Язык интерфейса остаётся английским, как был.

## 1. Как устроен интерфейс сейчас (инвентаризация)

Технология: Go + Edge WebView2 (`go-webview2`), вся страница в одном `studio.html`; нативные части — окно верхнего уровня, значок в области уведомлений и `MessageBox`.

| Элемент | Где | Поведение |
|---|---|---|
| Главное окно 1120×735, мин. 650×500 | `gui_windows.go` | стандартная рамка; закрытие прячет в трей (если включено `CloseToTray`) |
| Шапка: логотип, название, «пилюля» состояния | `studio.html` | Connecting / Camera active / Paused / Reconnecting / Error / Stopped |
| «Video monitor»: превью 16:9, статистика (fps · Mbps · время), метка 720p/1080p, скорость, кнопка Start/Stop | `studio.html` | превью приходит через `window.onMonitor` |
| Карточка «Camera for Google Meet / Android USB Camera» + значок «In use / Not in use» | `studio.html` | показывает, читает ли приложение виртуальную камеру |
| Карточка телефона (модель, Android, батарея, температура, предупреждения) | `studio.html` | только для источника Android |
| Строка сообщения (ошибка, переподключение) | `studio.html` | текст `status` из Go |
| Панель Settings: вкладки Stream / Image / App; Apply, Reset | `studio.html` | Apply применяет всё разом; Reset возвращает значения по умолчанию |
| Stream: Device, адрес iPhone, Camera + «Refresh list», Resolution, Frame rate (15/24/30), Bitrate, Reconnect automatically, Pause when unused | `studio.html` | |
| Image: Digital zoom, Brightness, Contrast, Saturation, Mirror image | `studio.html` | |
| App: Keep running in the tray, Start with Windows | `studio.html` | |
| Меню значка в трее: Show window, Start/Stop camera, Mirror image ✓, Start with Windows ✓, Exit | `tray_windows.go` | ПКМ — меню, двойной клик — показать окно |
| Уведомления трея (balloon): «stream lost», «phone is hot», «keeps running here» | `tray_windows.go` | |
| `MessageBox`: `--check`, `--unregister`, фатальная ошибка | `main_windows.go` | системные диалоги |

Что не соответствует Windows 11: собственная «мятная» палитра вместо темы и акцентного цвета системы (тема всегда тёмная); логотип и шапка дублируют заголовок окна; карточки с радиусом 17 px; шрифт Consolas в значениях; вес 650 и отрицательный `letter-spacing`; вкладки без ARIA-ролей; самодельные контролы без Win11-состояний; нет Mica и тёмной рамки окна; программа не DPI-aware (размытость при 125–200 %); контекстное меню трея всегда светлое; щелчок по значку (UIA/клавиатура) не обрабатывается.

## 2. Что говорит руководство Windows 11 (и что из этого берём)

| Тема | Правило | Источник |
|---|---|---|
| Принципы | Эффективность, понятность, ощущение «родного» приложения Windows | [Design principles](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/design-principles) |
| Сетка и отступы | Кратно 4 epx; 8 между кнопками и между заголовком и контролом; 12 между областями и между контролом и подписью; 16 от края поверхности до текста | [Content layout and spacing](https://learn.microsoft.com/en-us/windows/apps/design/style/spacing) |
| Шрифт | Segoe UI Variable, Regular для текста, Semibold для заголовков (не Bold, не Italic), sentence case везде | [Typography](https://learn.microsoft.com/en-us/windows/apps/design/style/typography) |
| Type ramp | Caption 12/16, Body 14/20, Body Strong 14/20 Semibold, Subtitle 20/28 Semibold, Title 28/36 Semibold | там же |
| Цвет | Тема и акцентный цвет берутся из системы; акцент — только для важного и интерактивного; контраст текста ≥ 4.5:1; цвет не единственный признак | [Color](https://learn.microsoft.com/en-us/windows/apps/design/style/color), [Theming](https://learn.microsoft.com/en-us/windows/apps/develop/ui/theming), [Accessible text](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/accessible-text-requirements) |
| Контрастные темы | Не полагаться на них как на замену контрасту; использовать системные цвета; проверять в Settings → Accessibility → Contrast themes | [Contrast themes](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/high-contrast-themes) |
| Материалы | Mica — непрозрачная основа окна (тонируется обоями), показывает активное/неактивное окно; Acrylic — только для временных всплывающих поверхностей | [Materials](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/materials) |
| Геометрия | Окна, flyout, диалоги — 8 px; элементы на странице (кнопки, поля, карточки) — 4 px; ToolTip — 4 px; углы не скругляются у развёрнутого окна | [Geometry](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/geometry) |
| Значки | Segoe Fluent Icons, моно-линия 1 epx, размер = размер шрифта (16 epx) | [Iconography](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/iconography) |
| Движение | Быстро и сдержанно: 83–167 мс; уважать «Animation effects» | [Motion](https://learn.microsoft.com/en-us/windows/apps/design/signature-experiences/motion) |
| Заголовок окна | 32 px, Mica, значок 16 px; цвета меняются с темой и контрастом | [Title bar](https://learn.microsoft.com/en-us/windows/apps/design/basics/titlebar-design) |
| Кнопки | Одна главная (акцентная) кнопка на область, остальные стандартные | [Buttons](https://learn.microsoft.com/en-us/windows/apps/design/controls/buttons) |
| Переключатели и флажки | ToggleSwitch — когда изменение вступает в силу сразу; CheckBox — когда нужен дополнительный шаг (Apply) | [Toggle switch / check box](https://learn.microsoft.com/en-us/windows/apps/design/controls/toggles), [CheckBox](https://learn.microsoft.com/en-us/windows/apps/design/controls/checkbox) |
| Выпадающий список | ComboBox для вторичных значений; < 5 вариантов — радиокнопки | [ComboBox](https://learn.microsoft.com/en-us/windows/apps/design/controls/combo-box) |
| Ползунок | Для относительных величин, мгновенный отклик, подписи значений | [Slider](https://learn.microsoft.com/en-us/windows/apps/design/controls/slider) |
| Вкладки / верхняя навигация | Верхняя навигация (NavigationView Top) на широких окнах | [NavigationView](https://learn.microsoft.com/en-us/windows/apps/design/controls/navigationview) |
| InfoBar | Встроенное сообщение об изменении состояния приложения (потеря связи, ошибка), уровни Informational/Success/Warning/Error, не перекрывает контент | [InfoBar](https://learn.microsoft.com/en-us/windows/apps/design/controls/infobar) |
| Диалоги | Для блокирующей информации; системный `MessageBox` остаётся допустимым для вне-оконных случаев | [Dialogs](https://learn.microsoft.com/en-us/windows/apps/design/controls/dialogs-and-flyouts/dialogs) |
| Клавиатура | Клавиатура — основной способ ввода: полный Tab-порядок, видимый фокус, стрелки внутри групп | [Keyboard accessibility](https://learn.microsoft.com/en-us/windows/apps/design/accessibility/keyboard-accessibility) |
| Область уведомлений | Одиночный щелчок — самое полезное (окно); двойной — команда по умолчанию; ПКМ — контекстное меню с командой по умолчанию **жирным**; уведомления только когда стоит прерывать | [Notification area](https://learn.microsoft.com/en-us/windows/win32/shell/notification-area), [UX guidelines](https://learn.microsoft.com/en-us/windows/win32/uxguide/winenv-notification) |

## 3. Решения для этого приложения

1. Mica (`DWMWA_SYSTEMBACKDROP_TYPE`) на окне + прозрачный фон WebView2; без Mica (Windows < 22621, отключены эффекты, контрастная тема) — сплошной фон из токенов темы.
2. Тема (светлая/тёмная) — по системе, меняется «на лету»; рамка окна — `DWMWA_USE_IMMERSIVE_DARK_MODE`.
3. Акцентный цвет — палитра из `HKCU\…\Explorer\Accent\AccentPalette` (Dark1 в светлой теме, Light2 в тёмной, как в WinUI), обновляется при смене в системе.
4. Токены цветов WinUI (текст 100/79/54/36 %, карточки, обводки) вместо собственной палитры.
5. Segoe UI Variable + type ramp; Segoe Fluent Icons для значков; сетка 4 px; радиусы 4 / 8 px.
6. Контрастные темы: `forced-colors` + системные цвета. Уменьшенное движение: `prefers-reduced-motion`.
7. DPI: Per-Monitor v2, размеры окна и минимум масштабируются, `WM_DPICHANGED`.
8. Флажки остаются флажками (есть кнопка Apply, поведение не меняем); оформляются как CheckBox WinUI.
9. Меню трея: тёмное по системной теме, команда по умолчанию жирным, значок трея с протоколом версии 4 (клавиатура, одиночный щелчок).

### Соответствие «элемент → руководство → что делаем»

| Сейчас | Руководство | Делаем |
|---|---|---|
| Шапка с логотипом и названием | Заголовок окна уже содержит значок и название | Убираем шапку; название — в заголовке окна, состояние — «значок состояния» рядом с заголовком страницы |
| Пилюля состояния | Цвет не единственный признак; InfoBadge/статус | Точка + текст, `role=status` |
| «Video monitor» h1 с кеглем до 39 px | Title 28/36 Semibold | Title 28/36 (на узком окне Subtitle 20/28) |
| Превью в карточке 17 px | Контейнер 8 px, вложенные 4 px | Превью 8 px, фон чёрный (видео) |
| Статистика Consolas | Один шрифт | Caption Segoe UI Variable, цифры моноширинные (`tabular-nums`) |
| Кнопка Start/Stop | Главное действие — акцентная | Start — акцент, Stop — стандартная, 32 px высотой |
| Карточки «Camera for…», телефон | Settings-карточки: значок 16–20, Body + Caption, 4 px | Те же данные, оформление карточек |
| «In use» | Статус/Badge | Бейдж: акцент, когда «In use» |
| Сообщение об ошибке | InfoBar | InfoBar (Error / Warning) с значком, встроенный |
| Вкладки Stream/Image/App | Верхняя навигация с индикатором 3 px | `role=tablist`, стрелки, индикатор в цвете акцента |
| `select` | ComboBox: 32 px, 4 px, шеврон | ComboBox-стиль |
| Сегменты 15/24/30 fps | Радио-группа/ToggleButton | `role=radiogroup`, выбранный — акцент, стрелки |
| Ползунки | Slider: трек 4 px, ползунок 20 px, акцентная часть | Slider WinUI, значение справа, Body |
| Флажки + пояснения | CheckBox 20 px, 4 px, Caption для пояснения | CheckBox WinUI |
| Apply / Reset | Одна акцентная кнопка | Apply — акцент, Reset — стандартная |
| «Refresh list» | HyperlinkButton | Кнопка-ссылка в цвете акцента |
| Меню трея | Контекстное меню, команда по умолчанию жирным, тема | Тёмное/светлое по системе, «Show window» по умолчанию |
| Окно | Mica, 8 px, тёмный заголовок | DWM-атрибуты, DPI |
| `MessageBox` | Допустим как системный диалог | Без изменений (стали чёткими благодаря DPI-awareness) |

## 4. Ограничения технологии

- WebView2 — не WinUI: нативных контролов нет, поэтому стили WinUI воспроизведены в CSS по токенам из руководства. Переход на WinUI/Win32-контролы потребовал бы переписать приложение и добавить тяжёлые зависимости — не делаем.
- Mica для окна с WebView2 достигается прозрачным фоном браузера над системным backdrop окна; это поддерживаемый способ, но зависит от версии Windows (≥ 22621).
- Тёмное меню трея использует недокументированные функции `uxtheme` (ординалы 135/136), как и большинство Win32-приложений; при отказе меню остаётся светлым.


## 5. Что реализовано

- `studio.html`: токены WinUI (светлая/тёмная/контрастная темы), Segoe UI Variable, type ramp, сетка 4 px, радиусы 4/8 px, Segoe Fluent Icons, ComboBox/CheckBox/Slider/сегментный переключатель/InfoBar/вкладки с ARIA и стрелками, фокус, `prefers-reduced-motion`, `forced-colors`.
- `theme.go`, `theme_windows.go`: акцентная палитра (с тестом разбора), Mica, тёмная рамка, DPI-awareness (Per-Monitor v2), тёмное меню.
- `window_windows.go`: подкласс окна — `WM_DPICHANGED`, минимальный размер с учётом DPI, смена темы/акцента «на лету».
- `tray_windows.go`: значок версии 4 (клавиатура, точка вызова меню), команда по умолчанию жирным, меню открывается над панелью задач.
