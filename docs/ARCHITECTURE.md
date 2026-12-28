# Egoist Voice — architecture

## Выпуск 3.11.0

Конфигурация Compact с TinyAsr=true загружает проверенную tinyasr.dll и локальные модели из Models. Для живого перевода и команд используется один экземпляр OPUS-MT. Общий клиент прежнего движка в эту поставку не входит. Обновление не меняет пользовательскую Data. [Сборка и проверки](releases/3.11.0.md).

## Scope

Локальное Windows dictation app записывает микрофон по hotkey/mouse trigger, распознаёт речь on-device, нормализует текст и безопасно вставляет его в активное приложение.

## Verified boundaries

### Возврат после перехвата фокуса в 3.8.7 · 25.12.2026

`FieldFocusWatch` хранит идентификатор одного окна, которое забрало фокус после отпускания кнопки мыши, и сверяет время WinEvent с физическим отпусканием. Для подтверждённого начального редактора без нового ввода допускается возврат за 1 000 мс. Сброс фокуса самого редактора по-прежнему ограничен 220 мс. Только стабильный снимок того же редактора завершает эпизод. Возврат не снимает неоднозначность, не отменяет явный ввод и не переключает окна.

`MainWindow.TextDelivery` проверяет редактор после возврата и оставляет обе обычные проверки перед вставкой. `DictationDeliveryService` разрешает повторное подтверждение только до попытки отправить текст и при нетронутом или успешно восстановленном буфере. Предел — один перехват окном и один самостоятельный сброс фокуса после подтверждённого возврата. `GigaAmV4TranscriptionService` повторно использует рабочий поток стандартного пула при декодировании подготовленных отсчётов.

### Ввод и чтение записей в 3.8.6 · 25.12.2026

`FieldFocusWatch` хранит до 16 различных меток движения без отдельного выделения массива. Сверка с сообщением Windows требует точного совпадения в пределах 32 мс от последней метки, с учётом перехода счётчика через ноль. Следующий клик, клавиатура или нераспознанное событие удержания фиксируются отдельно. Порог краткого ухода фокуса остаётся 220 мс. `DictationDeliveryService` записывает только категорию первого действия при переходе к ручной вставке.

`AudioSampleReader` для файлов от 5 секунд при целочисленном понижении частоты до 16 кГц ограничивает выходные запросы WDL исходя из 24 576 входных отсчётов. Для дробного отношения частот, коротких файлов и непрерывного чтения прежние границы запросов сохранены. Ограничение моночтения до 4 096 отсчётов перед WDL остаётся. Прямой захват микрофона не менялся.

### Чтение файлов в 3.8.5 · 25.12.2026

В `RussianSpeechQualityService` только движок с двумя выходами использует `ReadBorrowedChunks`. Память действительна до следующего шага или закрытия перечислителя. Код ждёт окончания декодирования, переносит остаток с перекрытием в начало и возвращает массив в пул с очисткой. Для клиентов, сохраняющих данные, `ReadChunks` возвращает независимые массивы. Разбиение получает только заполненную часть памяти. Для многопоточных сессий ONNX Runtime `spin_backoff_max=8` при прежнем бюджете 150 мкс.

В `AudioSampleReader` адаптер `BoundedFileReader` заполняет запросы к монофайлу частями до 4 096 отсчётов. Короткое ненулевое чтение продолжается до заполнения запроса или конца потока. Размеры запросов WDL сохранены для побитового совпадения звука. Для стерео остаётся `StereoSpeechReader`. Поток от микрофона не проходит через этот адаптер.

### Диктовка в 3.8.4 · 25.12.2026

- Для неподвижного клика не более чем за 200 мс до запуска мышью хук передаёт точку на время диктовки. Виртуальные Edit и ComboBox со сведениями о геометрии сверяются по координатам и RuntimeId. При запоздалом ответе UIA повторяется только проверка той же точки. Отпускание левой кнопки в ней в течение 500 мс от нажатия не считается новым кликом. Координаты не записываются в журнал.
- Короткая пара событий внутри редактора и последующее единственное переключение окна учитываются раздельно. Допуск 220 мс ограничивает каждую часть, промежуток между ними и одиночный уход. События с неизвестным окном, повторное переключение и посторонний ввод продолжают блокировать возобновление. При тайм-ауте проверки длины нативного поля возможен один повтор чтения в пределах бюджета подтверждения.
- В `UserDictionary` буквальные правила создают регулярные выражения при первом прохождении фильтров. Готовый экземпляр публикуется атомарно. Пользовательские шаблоны проверяются при загрузке.

- За жизненный цикл устройства отвечает `AudioCaptureService`. Кольцо и границы записи принадлежат `CaptureSessionBuffer`, потоковую конверсию выполняет `StreamingCaptureConverter`, анализ уровня и шума вынесен в `AudioSignalAnalyzer.cs`. Для целочисленного понижения частоты преобразователь WDL использует 4 096 выходных отсчётов, для дробного — 16 384.
- В `GigaAmV4TranscriptionService` ожидающий запрос может отмениться до захвата блокировки движка. В `GigaAmV4Inference` параметры сессии освобождаются после создания каждого графа. Входной PCM и признаки освобождаются после их последнего потребителя.
- `SettingsWindow.Status.cs` сравнивает снимки состояния, обновляет объём памяти только на странице моделей. История и личные замены загружаются при входе в соответствующий раздел. Стандартные вкладки и флажки WPF используют шаблоны `Themes/SettingsNavigation.xaml`.
- `FieldFocusWatch` сообщает остаток текущего интервала 96 мс. Если есть допустимый возврат фокуса, `MainWindow.TextDelivery.cs` может дождаться его до повторного чтения окна. Сигналы неоднозначности не очищаются. Обязательны проверка исходного поля и повторные подтверждения цели.

### Диктовка в 3.8.3

- Таймер отпускания отсчитывает остаток окна 70 или 250 мс от исходного события Up. Ранний вызов таймера не обходит проверку дребезга. Метрика `dispatch` охватывает время до начала завершения диктовки, `perceived` отсчитывается от Up до последней отметки. Видимое изменение редактора проверяется отдельно по событию `input`.
- При расчёте паузы и длительности речи перекрывающиеся интервалы аудиопакетов учитываются однократно, включая переход через Up. Границы ожидания окончания речи прежние. Если остановка уже выполняется в пуле без контекста синхронизации, преобразование PCM продолжается на том же потоке.
- Если UI Automation временно возвращает `Group` только для чтения вместо ранее подтверждённого `Edit`, допустима одна повторная проверка через 16 мс в пределах общего бюджета 160 мс на эту фазу. Нужны тот же провайдер и фокус, достоверный начальный снимок и отсутствие вмешательства. Ввод по-прежнему требует идентичности исходного поля и всех штатных проверок. При нехватке времени для повтора сохраняется штатный путь для доступного только для чтения элемента. Неизвестное или защищённое поле блокирует выдачу.
- Для отказа перед вставкой различаются `final-container`, `final-readonly`, `final-identity` и `final-field`. В журнал не попадают содержимое поля, аудио и диктовка.

### Диктовка в 3.8.2

- Для диктовки мышью каждый краткий сброс фокуса проверяется отдельно. После 96 мс без нового события `FieldFocusWatch` запрашивает метаданные поля. Отсчёт 220 мс для следующего сброса начинается заново только при совпадении исходного доступного поля и отсутствии вмешательства. Исходный снимок никогда не заменяется. Смена окна остаётся отдельным ограничением.
- Проверка возврата выполняется только по событию и не занимает второй слот UI Automation. При отпускании новые промежуточные проверки прекращаются. Перед записью в буфер и перед вставкой действуют прежние обязательные проверки.
- Мышиный хук сверяет метки собственной кнопки, двух последних движений и прокрутки. После отпускания отслеживание движения ограничено завершением записи, следующим нажатием или 30 секундами. Действующий обработчик отмены отмечает факт постороннего нажатия во время диктовки. Коды нажатых клавиш, координаты и содержимое поля не сохраняются. Завершение предыдущей фразы не снимает защиту следующей.
- При переходе к ручной вставке `DictationDeliveryService` пишет в журнал причину без текста. Возможны `initial-readonly`, `readonly`, `identity`, `input`, `focus`, `capacity`, `final-field`, `final-focus` и `send`.

### Диктовка в 3.8.1

- Для замедленного произношения GTA 5 в конце перечисления игр обе гипотезы должны указывать на игру. Если согласованные варианты обрыва не получили достаточного подтверждения в основном окне, Слог проверяет те же признаки на 160 мс раньше. Прежний порог сохранён. Декодер повторно не запускается.
- Для энкодера GigaAM отключён кэш планов размещения промежуточных тензоров разных размеров. На фрагментах от 5 секунд освобождаются свободные блоки CPU-арены препроцессора и энкодера. Короткие фразы обходятся без дополнительного RunOptions. Модель остаётся загруженной. При шести потоках энкодера декодер использует четыре потока. Для профилей с двумя–пятью потоками энкодера сохранено два потока декодера.
- Одна подписка отслеживает поле с нажатия до доставки. Рабочий поток отдельно отмечает время готовности метаданных. Запоздалое подтверждение может завершиться после отпускания только для уже полученного снимка доступного поля. Уход до снимка, повторный уход и посторонние действия блокируют восстановление.

### Диктовка в 3.8.0

- `SpokenGameEnding` проверяет неоднозначное окончание перечисления игр при включённых терминах и пунктуации. Он читает только 20 каналов готового тензора на интервале 18 кадров. При ровном шуме корректируется положение этого интервала. Звуковые данные остаются прежними. [Калибровка и ограничения](gta-ending.md).
- `GigaAmV4Inference.DecodeHead` собирает первые 256 символов каждой гипотезы на стеке и сохраняет более длинный вывод блоками. `AudioTranscriptComposer` ограничивает объём токенов на стеке, для больших фраз есть запасной путь.
- Повторный уход из окна после возврата блокирует восстановление. На время финальных проверок дополнительно отслеживается `EVENT_SYSTEM_FOREGROUND`.

- `TakeContext` хранит исходную цель до конца одной диктовки. Повторного выбора поля, активации чужого окна и повторной отправки клавиш нет. Виртуальное поле должно совпасть по HWND, идентификатору провайдера, источнику PID, типу элемента и RuntimeId. Проверки до буфера и до вставки остаются независимыми. Перед вводом ещё раз сверяется номер буфера.
- Для UI Automation после подтверждения исходного поля `FieldFocusWatch` отличает одиночный эпизод продолжительностью до 220 мс от долгого ухода в другое окно. Если на границе доставки поле ещё перекрыто, доступно до 6 ожиданий по 16 мс до захвата буфера. Обычный путь проходит без этих ожиданий. Если защита не подтверждает возврат, работают прежние ограничения ручной вставки, пароля и неизвестной цели.
- Пока удерживается кнопка мыши, существующий поток мыши один раз в 80 мс сверяет метку ввода Windows. Обычное перемещение указателя допускается. При клике или постороннем вводе автодоставка в виртуальное поле блокируется, в том числе при быстром переходе А → Б → А. Проверка снимается при отпускании, остановке или обнаружении вмешательства. Содержимое клавиш и координаты не хранятся. Возможен ввод между замерами.
- `ChromiumFieldWarmup` заранее запрашивает фокус также у перечисленных в нём браузеров, редакторов и мессенджеров. В фоне нет постоянного обхода окон. `SpokenRatioNormalizer` форматирует графики и явные дроби до словаря. Дроби в тексте отделены от путей. `PopularTerms` переиспользует отобранные варианты `BuiltInVocabulary` и добавляет их в тот же индекс `ContextualTerms`. Модель, её веса и число запусков декодера не изменились.

### Compact 3.7.1

- `RussianSpeechQualityService` сверяет короткие технические фразы по двум вариантам текущего звука. `SpokenSqlEnding` проверяет только расхождение на последнем SQL после «запросы на языке» и родственных оборотов. Проверка использует тот же срез звука, что и декодер, и ищет шипящий звук между голосовыми участками в последних двух секундах. Это эвристика, зависящая от голоса и фона. Повторного запуска нейросети нет.
- Для слова «поды» учитываются форма команды, соседнее имя Kubernetes, признаки работы с документом и варианты слияния предлога с названием. Текст команды сам по себе не разрешает менять одиночное «под». Восстановление по двум гипотезам зависит от включённых пунктуации и уточнения терминов.

- В GigaAM v4 при загрузке графов на существующей вспомогательной задаче выполняется пробное форматирование двух фиксированных строк. Отказ необязательного прогрева текста не блокирует инициализацию графов. Звук и личный словарь для этого не используются.
- `SpellingIndex` группирует формы по первым 1–3 символам. Для дополнительных плоскостей Unicode остаётся однобуквенный ключ. `ContextualTerms` различает краткие формы по ближайшему контексту. Для «Эмси-сервер» требуется подтверждение MCP из второго варианта того же звука с совпадением окружающих слов. Настройка терминов действует на эту проверку и итоговый обработчик.
- `GigaAmAudioChunker` сначала ищет обычную паузу. Если её нет и расчётный порог достиг верхнего ограничения, берётся наименее энергичное окно длиной 320 мс в конце фрагмента. Не менее 15% проверенных кадров должны быть громче этого окна в 1,5 раза по RMS. Перекрытие 240 мс сохраняется. Такой разрез сам по себе не создаёт абзац.
- В агрегате `--asr-eval` есть `modelWarmUpMs` и время первой фразы после прогрева. Метрики `postProcessingP50Ms` и `postProcessingP95Ms` считают выбор профиля и финальную обработку по каждой записи. Согласование двух гипотез и нормализация чисел уже входят в `decode`. Для групп добавлены шум, длинная речь, тихая фонетика и границы.

### Compact 3.7.0

- `TranscriptPostProcessor` применяет лёгкий индекс `ContextualTerms` в обоих режимах. Для неоднозначных слов учитывается ближайшая часть фразы. Дословный путь по-прежнему не инициализирует большой словарь. Модель и число проходов распознавания прежние.
- `DictationLayout` зависит от пунктуации и отдельного флажка. Он сохраняет слова и явные переносы. В режиме со словарём дополнительно удаляет только явно оборванное начало. Для известных терминалов автоматическая структура отключена.
- `CorrectionStore` атомарно пишет только явные пары в `Data/corrections.json`. `MainWindow` фиксирует настройки и снимок замен на момент начала остановки. Личные пары применяются после обработки команд и форматирования, без повторного разбора и без каскада. Перевод проходит отдельно.
- При непрерывном уверенном сигнале от 120 мс, не ниже −50 дБ и на 12 дБ выше фона достаточно 20 мс паузы перед отпусканием. Нижняя граница после отпускания остаётся 220 мс. Рост RMS тихого пакета за последние 40 мс отменяет новый быстрый путь. Рост более чем на 10% также отменяет досрочное завершение после обычной паузы. Дополнительного прохода по PCM нет.

### Compact 3.6.1

В `MainWindow.Takes.cs` запуск захвата ставится в очередь до первого показа капсулы. Первичный опрос устройства уже находится в той же очереди. Для запуска достаточно его завершения на рабочем потоке. Состояние ручной паузы перепроверяется перед Start. Следующая запись ждёт освобождения микрофона предыдущей. При ошибке показа начавшаяся запись отменяется.

### Compact 3.6.0

- `AudioCaptureService` запоминает время каждого следующего нажатия и уровень шума в момент нажатия. В кольце начало ограничено 500 мс до нажатия и концом предыдущей фразы. Отложенный старт копирует данные до следующего нажатия. Когда его событие запоздало, конвертер ограничивает выдачу уже обработанных отсчётов. Кольцо сохраняет их для следующей фразы.
- Для досрочной остановки нужны 60 мс речи, 40 мс тишины перед отпусканием и минимум 220 мс тишины как минимум в трёх пакетах после отпускания. Иначе действуют обычные 250 мс ожидания, 200 мс тишины и предел 900 мс. Новое нажатие разделяет записи сразу. У короткой фразы между двумя нажатиями фон может оцениваться по уровню на входе в запись.
- `RussianNumberNormalizer` проверяет явные количества, ряды цифр и границы диапазонов в обоих выходах GigaAM v4. Масштаб в «от 2 до 3 тысяч» остаётся общим. Настройка пунктуации не отключает цифры.

- Мышь и WM_HOTKEY фиксируют HWND, PID и HWND фокуса до передачи в окно. На первом нажатии после смены HWND или PID мышь заново определяет принадлежность игре. В потоке мыши временный FieldFocusWatch закрывает промежуток до подписки WPF. Метка времени события Windows отделяет запоздавшие события от последующих переходов. Подписку снимает её владелец при отпускании или остановке потока.
- ChromiumFieldWarmup обслуживает msedge, chrome, Codex и ChatGPT. При прямом переходе из игры задача уходит в пул без ожидания, в остальных случаях через 16 мс. Автоматизация не читает содержимое поля. Задержка, неизвестная цель и пароль сохраняют защиту вставки. Для истории требуется подтверждённое исходное поле даже при исключении ASR.
- Капсула использует координаты нативной каретки, поля или окна. Снимок UIA может уточнить монитор в рамках текущей записи. Перетаскивание записывает в settings.json прежние Left, Top и WindowWidth, а также необязательный Anchor с относительными X и Y. Автоматическое перемещение не перезаписывает настройку.
- StereoSpeechReader сводит входные стереофайлы до ресемплинга блоками по 40 мс. При подавлении суммы относительно разности более чем на 20 дБ включается вычитание с переходом 5 мс. Сохраняются ограничения на моно и стерео. Модели, сетевые права и вызовы перевода не меняются.

### Локальный Compact 3.5.13

- При нулевом PID UI Automation `ResolveFieldProcess` принимает PID владельца HWND фокуса только после проверки принадлежности элемента дереву этого HWND через `RawViewWalker`. Обход ограничен 40 узлами. Признак источника PID, RuntimeId и HWND участвуют в повторной проверке. Правила для паролей, неподтверждённых целей и запоздалых ответов сохранены.
- `ForegroundApplicationMonitor` следит за активным окном из потока мыши либо из окна приложения при управлении только клавиатурой. Для msedge, chrome и Codex `ChromiumFieldWarmup` через 100 мс запрашивает сфокусированный элемент без имени и текста. Устаревшие запросы пропускаются. Одновременно допускаются два обращения. Снимок для диктовки получают заново.
- `TakeContext` сохраняет наблюдение за фокусом во время записи и распознавания. Для поля без собственного PID дополнительно сверяется время ввода в ходе проверки. Перед очисткой буфера под блокировкой проверяются окно, фокус и актуальность подтверждения. Та же проверка нужна для сохранения исходного текста при ручной вставке. `TextInsertionService` вызывает проверку фокуса перед `SendInput`.
- Windows не предоставляет атомарной операции проверки UIA и отправки клавиш. Полностью ненаблюдаемый программный переход между проверками не распознаётся.

### Локальный Compact 3.5.12

- Для поля UI Automation учитываются PID провайдера, HWND фокуса и RuntimeId. `FieldFocusWatch` отслеживает смену фокуса в окне и дочернем процессе. Если наблюдение недоступно или начальный ответ получен после отпускания, автоподстановка блокируется. Для подтверждения цели остаётся бюджет 160 мс, для первого ответа при записи — до секунды.
- Для EDIT и RichEdit проверяются лимит длины и размер выделения без чтения текста поля. В EDIT с ES_NUMBER допустимы только цифры после удаления завершающей точки предложения и крайних пробелов. Когда безопасное поле не вмещает текст или формат не подходит, в буфер передаётся весь оригинал. Неподтверждённые и парольные цели не получают текст.
- `ClipboardService` различает пустой буфер и недоступный снимок. Маркер записи и номер изменения защищают новую копию. Следующая диктовка дожидается уже начатого восстановления. При отсутствии поддерживаемых форматов и включённом восстановлении запись отменяется.
- `TranscriptChunkJoiner` сохраняет повторы по границе абзацев и различает знаки в числах и именах. `RussianSpeechQualityService` сравнивает слова перед переносом оформления. `AudioSampleReader` подбирает первый буфер под размер записи и продолжает чтение до конца потока.

### Локальный Compact 3.5.10

- В подтверждённых однострочных полях `DictationField.PrepareText` сворачивает переносы в разделитель между словами, пропуская его сразу после `« ( [ {` и перед `» ) ] }` или знаком пунктуации. Без переноса возвращается исходная строка. До 512 символов включительно временный буфер размещается на стеке. Проверка доступности поля и исходный текст для ручной вставки остаются в `DictationDeliveryService`.

### Локальный Compact 3.5.9

- В `QuietSpeechNormalizer` при тихом сигнале целевой уровень меняется с −6 до −14 дБ по мере увеличения длительности от 0,4 до 1 с. На запись применяется один коэффициент, предел усиления 30 дБ. Порог тишины и захват остаются как в 3.5.8.
- Словарь версии 11 различает полную и сокращённую формы названий, поддерживает смешанные написания. Буквальные правила не склеивают слова через границу строки. `DictationWordBoundary` проверяет границы обычного текста, фрагменты адресов, ключи и секции. Пользовательские регулярные выражения и правила без ограничения целого слова по-прежнему выполняются отдельно.
- `AudioConfirmedNameFormatter` индексирует формы имён один раз. Замена сохраняет требование подтверждения второй гипотезой. При превышении времени на правило словаря журнал не содержит текст замены.

### Локальный Compact 3.5.8

- В `CaptureSessionBuffer` при подтверждённых 60 мс речи, 40 мс тишины перед отпусканием и трёх полных тихих пакетах после отпускания достаточно 200 мс суммарной паузы и минимум 60 мс после отпускания. При возобновлении речи действует обычное ожидание. В скрытом простое оценивается шум каждого пятнадцатого пакета, кольцевой буфер получает все пакеты.
- `GigaAmV4Inference` сохраняет 160 мс по краям речи при обрезке избыточной внешней тишины. `IdleWorkingSet` просит Windows уменьшить рабочий набор до 110 МиБ при превышении 192 МиБ в простое. Размер может вырасти при возобновлении работы.
- `UserDictionary` хранит кандидатов в битовой маске и после замены обновляет последующие совпадения. Технические имена требуют подтверждения второй гипотезой и проверки границ. Пути, идентификаторы и URL защищены от фонетических замен.
- `LiveEditSession` передаёт в `DictationField` признаки нативного многострочного EDIT и ES_NUMBER. В первом случае переносы приводятся к CRLF, во втором автоматически вставляется только непустая строка цифр 0–9. Несовместимый текст доступен для ручной вставки с прежними проверками поля.

### Локальный Compact 3.5.7

- `CaptureSessionBuffer` учитывает непрерывную тишину с обеих сторон отпускания кнопки при подтверждённой речи после нажатия. Минимум после отпускания в этом случае составляет 80 мс при суммарной паузе 250 мс. Если речь возобновилась, действует обычный минимум 250 мс с 200 мс тишины. При скрытых индикаторах в простое измеряется один пакет из десяти, кольцо получает все пакеты.
- `IRussianDualHeadEngine` принимает `ReadOnlyMemory<float>`. GigaAM v4 использует срезы исходного буфера для фрагментов и обрезки внешней тишины. Начало среза выровнено по шагу признаков 160 отсчётов. Вокруг речи сохраняется запас 200 мс.
- `TakeContext` фиксирует окно при нажатии. `MainWindow.TextDelivery` проверяет HWND, UI Automation RuntimeId, доступность и признак пароля без чтения текста. Первый запрос должен начаться за 160 мс. Его бюджет до секунды. Метаданные исходного поля необходимо получить до отпускания кнопки. Заново искать исходное поле запрещено.
- Для ответа дольше 160 мс `FieldFocusWatch` требует совпадения процесса UIA с процессом окна. Время события Windows сравнивается со временем получения идентификатора. Допустим один короткий пассивный уход после получения снимка. Проверяются ввод, движение указателя и отметка отпускания кнопки. Если подписку создать нельзя, виртуальное поле не подтверждается. На проверки перед буфером и вставкой отводится по 160 мс. Одновременно допускается четыре запроса, максимум два на процесс. Зависший провайдер занимает слот до фактического возврата.
- Перед каждой записью и вставкой `DictationDeliveryService` проверяет поле. Переносы превращаются в пробелы только для подтверждённых однострочных полей. При смене обычного поля исходный текст остаётся для ручной вставки. При неизвестном или защищённом поле доставка прекращается, при необходимости выполняется откат.
- `ClipboardService` готовит данные до захвата буфера. При возврате снимка и замене текста для ручной вставки сверяет номер и собственную метку под той же блокировкой, что и запись. Временное окно существует только на время операции. Отложенное восстановление после удачной вставки запускается через 280 мс.

### Локальный Compact 3.5.0

- `VoiceRuntimeProfile` выбирает пять файлов GigaAM-v4 RNN-T по хешам из `GigaAmV4Models`. `GigaAmV4Inference` последовательно вызывает граф признаков, INT8-энкодер и декодер ONNX Runtime 1.27.0. Оба выхода используют одну кодировку PCM. `OrtValue` передаёт промежуточные тензоры между графами без копий в управляемую память.
- `RussianSpeechQualityService` сериализует прогрев, предпросмотр и финальную диктовку. Верхняя граница сегмента v4 — 20 с. Когда аудиопунктуация выключена, сервис берёт дословный выход и пишет числа цифрами. В оформленном режиме сравнивает цифры обеих гипотез и при расхождении сохраняет числительные дословного выхода, перенося знаки из оформленного.
- В v4 пунктуация использует общий энкодер и отдельной выгрузки её модели нет. Старый выбор остаётся в JSON настроек для совместимости с 3.4.6. Манифест Compact фиксирует пять файлов моделей, ревизию исходников и хеши установленного пакета. Прежние профили v3 доступны историческим проверкам.
- См. [локальный выпуск](releases/3.5.0.md) и [план внедрения](superpowers/plans/2026-12-04-slog-gigaam-v4.md).

### Локальные изменения 3.4.2

`AutomationLiveEditTarget` привязывает провайдер к захваченному HWND и runtime ID элемента. Перед отправкой Unicode проверяет точный текстовый диапазон UIA и поколение ручного ввода. В один момент исполняется один вызов внешнего провайдера с ограниченным ожиданием. Парольные элементы распознаются до запроса текста. Без подтверждённой цели нативный предпросмотр не запускается.

### Локальные изменения 3.4.1

Предпросмотр работает последовательно для текущего дубля без накопления очереди. Штатный Win32-контрол получает минимальную замену изменившегося фрагмента по своему HWND. Обычный итог применяется после завершения предварительной операции, Esc откатывает подтверждённый диапазон. Прямой предпросмотр принадлежит дословному режиму. У произвольных WPF, браузерных и Electron-контролов отдельный протокол редактирования.

### Локальные изменения 3.4.0

- `CaptureSessionBuffer` позволяет черновику прочитать короткое PCM-окно из кольца. Пересчёт окна в mono 16 кГц выполняется вне замка. Финальный накопитель сэмплов использует прежний размер блока и выдаёт тот же PCM.
- `MainWindow.LiveDraft` владеет предпросмотром в границах `TakeContext`. Предпросмотр пропускает кадр, когда движок занят финальным распознаванием. Содержимое гипотез не попадает в диагностический журнал.
- Сессия GigaAM E2E освобождается при выключении аудиопунктуации через общую очередь ASR. При активной пунктуации обе модели постоянно готовы. Для автоматической выгрузки применяется порог допуска 1 000 мс от следующего нажатия.

### Исторические границы 2.4.x

- WPF app owns tray/settings, recording capsule, global input hooks and safe text delivery.
- Shared-mode WASAPI remains warm with a bounded 320 ms idle pre-roll. Release
  keeps a 350 ms tail. Capture downmixes/resamples incrementally to 16 kHz mono in memory;
  ordinary dictation never writes WAV. Only explicit private-corpus recording
  may persist a completed take.
- Current EV-2233 source separates capture lifecycle ownership from audio-buffer locking. An internal endpoint factory retains the production shared WASAPI/MMDevice path and permits hardware-free service tests. Endpoint/handler retirement is reserved under the state lock; Stop/Dispose/Join occurs outside both locks. Callback retirement runs on an owned worker, ordinary terminal disposal drains tracked cleanup, and session/lifecycle generations reject obsolete tails and notifications. No per-buffer worker is created. DSP, accepted PCM, pre-roll320ms and tail350ms are unchanged. This lifecycle delta is shipped and installed in2.4.1; real-driver timing remains unverified.
- The current source resolves the Windows default endpoint on every Start in default mode. Explicit device selection and deliberate user pause retain their intent; transient device loss/re-add is operational state. Device notifications are coalesced by one tracked worker. A bounded FIFO capture-operation queue moves Start/Select/Pause/Resume/cancel/dispose from the WPF dispatcher; shutdown drains startup, capture, model and translation readiness tasks before disposal. UI/tray/settings read cached state and asynchronously refresh inventory.
- Native animation subscriptions require loaded, visible, nonminimized listening state. Repeating capsule clocks and settings polling suspend while hidden/minimized; settings level polling belongs only to the visible Audio page. Rapid page changes remove old transition clocks, pending volume flushes before hide/close and Windows reduced motion is respected. Active recording suppresses the start cue invocation so cue-buffer suppression cannot discard the first speech callback; optional preview and stop/error cues remain.
- Russian 2.4.1 retains the2.4.0 profile and uses plain GigaAM v3 RNNT INT8 for words plus E2E RNNT INT8 for audio punctuation/case, four CPU threads per engine, sequential greedy decoding. Bounded projection preserves primary words; conservative known-name spelling requires exact secondary audio confirmation. A serialized service owns initialization, cancellation, formatter fallback and 30-second retry backoff. Unicode native paths use pinned source UTF-8 bindings. Native CAPI is the official no-TTS x64 MT v1.13.4 build with the unmodified stock frontend; ONNX Runtime is unchanged. Historical Full code retains conditional Whisper fallback,
  profile-aware deterministic entity repair, normalization and commands.
- GigaAM keeps batches of up to six comparable chunks, but decodes the final tail
  separately when it is shorter than half the longest member. A one-item batch uses
  single-stream decode. Temporary file-reader buffers are cleared in `finally`.
- Recording retains 16 kHz float blocks instead of the complete raw device stream.
  The existing WDL settings and end flush preserve bit-for-bit input parity in the
  tested formats. Stop allocates one contiguous float array for the existing ASR API;
  memory grows with duration and briefly includes both copies. Cancellation clears
  owned blocks. Quiet pre-roll/tail and chunk pauses
  use recording-relative levels. The stop sound plays after capture stops.
- The scarlet capsule uses eight FFT bands (70–8000 Hz) mapped onto fifteen tapered
  bars in a 256 × 48 DIP capsule, with an 8 ms attack and 80 ms release. Its waveform loop runs only while recording, budgeted to 60 Hz (10 Hz reduced motion); stable drawings and sub-pixel changes do not invalidate the visual. Timer text changes once a second;
  FFT buffers are reused and display analysis never modifies recognition samples.
- Literal mode is the default, including older settings without the new field. It
  preserves decoder text except an explicit trusted spelling pass for reported
  Egoist product-name aliases and the missing letter in `репозиторй`; it disables
  the general dictionary/commands/translation/Qwen and
  suppresses optional Whisper refinement. It cannot repair acoustic recognition errors.
- Optional automatic Qwen formatting preserves words, order, numbers, paths and negation.
  Manual spelling correction remains a reviewed proposal with conservative validation.
  An owned-host lease spans startup and generation. Production has no idle unload
  timer; explicit shutdown/settings changes own its lifetime. The automatic two-second budget
  includes startup waiting. Batch/microbatch limits are 512/256; context remains 2048.
- Manual Qwen correction can use a second word-preserving punctuation pass when the
  accepted correction needs sentence formatting. Both passes share one budget; a
  failed second pass retains the accepted correction. Critical pronouns are protected.
- Russian RC2 bundles GigaAM in `Models`; Qwen in `TextModels` and llama.cpp in
  `TextRuntime` are optional builder inputs, omitted from the default package.
  Explicit environment overrides take precedence, then
  bundled assets, then existing installed locations. This Compact-based package owns
  no shared translation engine. Its Inno defaults are seeded only for new settings.
- Entity catalogue v2 is whole-token bounded. Safe names are global; ambiguous
  names require a local target/utterance domain and carry term-specific negative
  contexts. Exact split/join repairs replace no arbitrary edit-distance span.
- Historical E2E GigaAM contextual bias used a pinned optional official SentencePiece model to
  generate exact Sherpa BPE resources. It is a paired-corpus candidate, not the
  interactive default. Plain RNNT uses 34 character tokens and does not load E2E BPE; hotword diagnostics reject unsupported requests.
- Translation commands use the hash-pinned shared `net8.0` client over the
  current-user named pipe. Voice may start the installed Host, but never owns,
  kills or logs its source/result payload.
- Installer packages self-contained .NET/native runtimes while large speech models live under user-local storage and survive upgrade.
- Russian RC3 uses an offline React/Electron shell around the same silent Inno
  engine. The shell owns its temporary profile, bounded IPC actions, payload hashes,
  folder selection and progress display. It blocks closing during installation;
  successful install and launch depend on native exit and process-start results.
  Electron is not installed into Voice. Native Inno remains the owner of uninstall,
  shortcuts, autostart and Restart Manager; explicit unchecked options remove the
  previous autostart value/owned desktop shortcut during an upgrade.

## Целевые рамки и разделяемый движок (решения 2026-08-02)

- Voice остаётся на `net8.0-windows`. Совместимость обеспечивает Translator:
  `Egoist.Translation.Contracts` и `.Client` становятся мультитаргетными
  `net8.0;net10.0`. Voice ссылается только на них и никогда на `Core` или
  `EngineHost`.
- Порт `47821` и прямой HTTP chat-completions удалены из достижимого Voice
  пути. `EV-2206` использует только проверенный current-user named pipe.
- Разделяемый движок перевода живёт в
  `%LOCALAPPDATA%\EGOIST\TranslationEngine\v1\` и принадлежит обоим
  приложениям через реестр владельцев. Установщик Voice пишет и удаляет
  **только** `owners\egoist-voice.owner.json`. Full Offline setup consumes the
  exact Translator bundle and commits Host -> Q8/runtime pack -> owner; reuse
  requires complete manifest/hash/file-set verification. Because the preserved
  ASR + GPU + MT payload exceeds Inno's single-file ceiling, Inno creates
  private build-time slices. A small versioned bootstrap embeds them into one
  outer EXE, verifies footer/manifest and every segment SHA-256 before launch,
  checks temporary-drive space, forwards arguments, waits for completion and
  removes its task-owned extraction directory.
- GitHub delivery reuses those exact private Inno files without recompressing
  or changing product bytes. `EgoistVoiceWebBootstrap` prefers a complete
  colocated set for Full Offline use; otherwise it downloads from one pinned
  release tag into a versioned user-local cache, resumes `.part` files when
  GitHub honors Range, restricts redirects to HTTPS GitHub asset hosts and
  launches Inno only after declared size and SHA-256 pass. Success removes the
  online cache; download or install failure preserves it for retry.
- ASR-модели Voice остаются в `%LOCALAPPDATA%\EgoistVoice\Models` и в каталог
  разделяемого движка не переезжают.
- Диктовка не зависит от перевода: при любом состоянии движка, включая его
  полное отсутствие, запись, распознавание, нормализация и вставка текста
  продолжают работать. Это проверяемое свойство `EV-2212`, а не побочный
  эффект.
- Нормативный текст модели владения —
  [`COEXISTENCE-CONTRACT.md`](../../egoist-translator/docs/program/COEXISTENCE-CONTRACT.md).

## Source of truth

- [`README.md`](../README.md) — product behavior, commands, privacy and release path.
- [`docs/HANDOFF-2.1.1.md`](./HANDOFF-2.1.1.md) — current exact dirty candidate and pending gate.
- [`docs/v2/`](./v2/) — audit, market, specification and roadmap.
- `.sln`, `.csproj`, source and tests — executable truth.

## Unknowns

- Любая деталь, не подтверждённая указанными источниками или свежей проверкой,
  считается `not verified` и не должна достраиваться по предположению.

## 2.4.2 resource ownership

Short memory dictation reuses the entire original float array when offset0/count==array length; slices retain bounded copies. Each native stream Result is marshaled once. Capture queue stores a completion-only barrier; typed results remain caller-owned. Disabled feedback cues are loaded only if enabled or explicitly previewed. Models/native runtime/CPU4/arena/PCM stay unchanged. Generic queue ownership does not establish an ordinary idle leak. [EV-2234](tickets/EV-2234-current-model-resource-minimization.md).
