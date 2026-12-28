# Egoist Voice — application map

## Слог 3.11.0

Связь клика и поля определяют MainWindow.ClickedField и FieldFocusWatch. Вставку и проверку префикса ведут InlineDictation, LiveEditSession и StreamingText. Историю целей одной записи хранит DictationTrail. Кратковременное восстановление находится в MainWindow.Unsent. За английский отвечают LiveTranslation, OfflineTranslationDrafts и OfflineTranslation.

## Изменения в 3.8.4

За связь клика с началом диктовки отвечают `MousePushToTalkService`, `FieldFocusWatch`, `PressTarget` и `MainWindow.TextDelivery.cs`. Проверку длины перед вставкой покрывает `DictationDeliveryServiceTests`, отложенную инициализацию словаря — `UserDictionaryLazyMatchingTests`.

Навигация и переключатели находятся в `Themes/SettingsNavigation.xaml`. Состояние окна и статистика памяти — в `SettingsWindow.Status.cs`. Вкладки собраны в `SettingsWindow.xaml`. Проверки — в `SettingsRefreshTests` и `CorrectionPanelTests`. [Сравнение семи страниц](<../reports/2026-12-25 Слог/Сравнение.html>).

По захвату см. `CaptureSessionBuffer`, `StreamingCaptureConverter`, `AudioSignalAnalyzer` и тесты `CaptureIsolationTests`, `StreamingConversionBoundaryTests`. Отмену ожидания движка проверяет `GigaAmV4LifetimeTests`, возвращение фокуса — `TakeFlowTests`.

## Compact 3.6.0

Границы быстрых нажатий, оценку фона и окончание записи проверяют `Services/AudioCaptureService.cs` и `AudioCaptureServiceTests`. Запись чисел проверяют `Core/RussianNumberNormalizer.cs`, `PostProcessingTests` и `DualHeadRussianSpeechTests`.

Окно на нажатии фиксируют `Services/PushToTalkInput.cs`, `GlobalHotkeyService.cs` и `MousePushToTalkService.cs`. Границу передачи фокуса в WPF контролируют `FieldFocusWatch.cs` и `MainWindow.TextDelivery.cs`. Размещение ведут `MainWindow.xaml.cs`, `Services/NativeMethods.cs`, `LiveEditSession.cs` и `CapsulePositionService.cs`. При импорте файлов `AudioSampleReader` использует `Services/StereoSpeechReader.cs` для двухканальной записи. [Проверки](<../reports/2026-12-22 Слог — диктовка/Отчёт.md>).

## Локальный Compact 3.5.0

Захват PCM → нормализация тихой речи → сегменты до 20 с → общий энкодер GigaAM v4 → дословный и оформленный выходы → проверка цифр → словарь или дословные исправления → вставка в подтверждённое поле. Точки входа: `Core/VoiceRuntimeProfile.cs`, `Services/RussianSpeechQualityService.cs`, `Services/GigaAmV4TranscriptionService.cs`, `Services/GigaAmV4Inference.cs`. Связку v3 можно выбрать в агрегатном стенде `EGOIST_EVAL_PROFILE=v3`.

## Локальный Compact 3.4.6

- `Core/AudioTranscriptComposer.cs` склеивает внутрисловный дефис без разрыва (`joinWithHyphen`), сохраняет стандартную отбивку длинного/короткого тире (`—`/`–`) и переиспользует массив выравнивания через `ArrayPool<int>.Shared`.
- `Core/TrustedSpellingCorrections.cs`, `Core/TranscriptNormalizer.cs` и `Core/BuiltInVocabulary.cs` дополнены исправлениями `трансгриб* -> транскриб*`, `мсипи|эмсипи -> MCP` и терминами `Egoist Gate`, `Antigravity`, `MCP`.
- `Services/RussianSpeechQualityService.cs` и `Services/GigaAmTranscriptionService.cs` реализуют `IReleasableTranscriptionEngine.ReleaseUnusedRecognizer()`, `UnloadFormatterIfIdleAsync()` (парковка модели пунктуации при сохранении готовности отображения в UI и автоматический допрогрев при следующей записи) и `CompactLargeObjectHeap()` после длинных диктовок (`>= 15` с).
- `Services/TrayService.cs`, `MainWindow.*` и `SettingsWindow.*` кэшируют GDI `MenuFont`, освобождают пересоздаваемые подменю трея, лениво создают `LocalTextFormatter`, снижают частоту опроса в Центре управления до 1 Гц, показывают таймер записи, быстрые переключатели контекстного меню и блок памяти процесса (`Память процесса`, `Разгрузить память`, `Выгружать модель пунктуации при простое`).

## Локальный Compact 3.4.5

`MainWindow.TextDelivery` вставляет итог целиком после окончания записи. Захват работает с тёплым буфером и адаптивным хвостом, модель слов и модель пунктуации получают полный PCM. Дополнительная проверка UI Automation читает признак парольного поля. Множественный выбор Mouse 3, 4 и 5 работает через один глобальный хук.

## Локальный Compact 3.4.3

`LiveEditSession` отмечает отправку непосредственно перед записью текста. Если черновик ничего не отправил, `MainWindow.LiveDraft` закрывает его и автоматически вставляет итог после отпускания кнопки. Если черновик уже отправлен, итог правит принадлежащий диктовке диапазон. Подтверждённая смена цели оставляет итог в буфере, а распознанное парольное поле блокирует доставку.

## Локальный Compact 3.4.2

Дословный черновик попадает только в совместимое поле, где стоит каретка. Выбор между нативным Edit/RichEdit и Windows UI Automation выполняется при нажатии кнопки. Капсула рисует по центру волну, прогресс и точки без текста. В остальных полях работает итоговая вставка после отпускания.

## Локальный Compact 3.4.1

В дословном режиме нативный Edit или безопасный RichEdit получает предварительный текст в диапазон диктовки. `MainWindow.LiveDraft` сшивает окна, применяет пунктуацию по аудио и оставляет включённой волну капсулы. `LiveEditSession` проверяет поле, текст и выделение перед записью изменения. Для других типов полей сохранены черновик в капсуле и итоговая вставка по отпусканию.

## Локальный Compact 3.4.0

- Капсула при удержании кнопки показывает предварительный текст из короткого окна кольцевого буфера. Окно ограничено текущей записью и 1,25 с PCM, проверка цели идёт через Windows UI Automation. Готовый результат после отпускания проходит через обычный полный аудиопуть.
- Настройки распознавания управляют черновиком и пунктуацией независимо. Готовность моделей отображается по состоянию загруженных движков. При выключении аудиопунктуации освобождается её нативная сессия, а модель слов остаётся готовой.
- Для локального обновления с сохранением выбора пользователя используется `Update-CompactInstallation.ps1 -PreserveSettings`. Этот режим оставляет файл настроек побайтово прежним.

## Russian Compact 2.4.2 quality profile

Warm WASAPI ring (2 s, timestamped) → take starts at press − 500 ms → complete session + adaptive release tail (min 250 ms, until 200 ms of silence, max 900 ms) → 16 kHz mono PCM → quiet-session acceptance without cropping → plain GigaAM v3 RNNT INT8 words → GigaAM v3 E2E RNNT INT8 on the same PCM → bounded punctuation/case projection → audio-confirmed known names → literal text rules → safe delivery. Both native engines use four CPU threads and greedy decoding; one user-facing profile. Disabling audio formatting retains the exact primary result. Capsule cadence remains 60 Hz (10 Hz reduced motion).

`RussianSpeechQualityService` serializes warm-up/decode, runs chunk planning and file reads off the WPF dispatcher and reports formatting availability. A formatter failure retains recognized words, announces delivery without formatting and allows retry on a later transcription after a 30-second backoff. `AudioTranscriptComposer` changes punctuation/initial case; `AudioConfirmedNameFormatter` replaces only catalogued unambiguous names with an exact Latin spelling confirmed by the secondary audio decoder and agreement of the whole chunk. Structured syntax and unknown names are protected. This is not arbitrary spelling/grammar rewriting.

Eight pinned model assets total 650090519 bytes. Source-only sherpa-onnx UTF-8 bindings fix Unicode model paths; official no-TTS native CAPI retains the stock frontend; ONNX Runtime stays unchanged. Build-RussianInstaller produces the native self-contained offline package; Update-CompactInstallation applies a verified transactional payload and preserves user Data. Full/translation flows below remain separate.

## Shipped Windows patch 2.4.1

`CaptureOperationQueue` owns FIFO native work outside the dispatcher and drains shutdown. `App` awaits background capture construction; `MainWindow` tracks init/start/release/cancel/model/translation work and exposes cached microphone state. `AudioCaptureService` resolves a fresh Windows default on Start and distinguishes transient unavailability from user pause; `MicrophoneDeviceCatalog` serializes topology observers. `SettingsWindow` refreshes inventory asynchronously, gates timers to visible pages and flushes volume before hiding. Capsule render/clock eligibility follows window visibility and reduced motion.

Bounded text repairs support catalogue-backed Russian-name/preposition joins and exact uppercase abbreviation repetition only with secondary audio confirmation and two unchanged anchors. Unknown words/endings are preserved. No general secondary lexical switching, gain/decoder parameter change or new model is selected. Final source Full1150/Compact1143+7 and cleanWindowsCI1150 pass; exact final UI24capsule/17settings/two startup modes and all545installedhashes match. Public release/tag66f79ad and installed2.4.1 are verified. [Resources](models/EVALUATION-2.4.1.md) distinguish background idle from cold CLI and unmeasured warm latency.

## Actors and flows

- Warm WASAPI pre-roll → user presses configured trigger → in-memory session +
  release tail → one 16 kHz mono conversion → local GigaAM
  ASR → target/utterance entity profile → deterministic canonicalization →
  normalization → safe clipboard/keystroke delivery.
- Esc cancels; rejected/quiet/short audio receives explicit state; sensitive password targets suppress copy/insert.
- Tray settings control triggers, sound and dictionaries; an explicit voice
  translation command routes text through the pinned current-user shared Engine
  client and fails closed before delivery on any translation error.

## Implementation map

- `Services/AudioCaptureService.cs` owns warm WASAPI, bounded pre-roll/session,
  release tail, level measurement, adaptive noise calibration and the explicit
  corpus-only WAV boundary. Current EV-2233 source adds an internal endpoint
  factory, native retirement outside callback locks with tracked cleanup and generation checks
  for stale callbacks, release tails and state notifications. Tests exercise the
  actual service with fake IWaveIn; no microphone is opened. This delta is shipped and installed in2.4.1. Root WPF files and the remaining `Services/`,
  `Core/` paths own UI, hooks, inference and delivery.
- `Core/BuiltInVocabulary.cs` owns canonical names and exact observed aliases;
  `Services/EntityProfilePolicy.cs` enables only justified technology/gaming
  ambiguities. `UserDictionary` preserves user-last precedence and regex limits.
- `Services/TranslatorClient.cs` owns the pinned named-pipe adapter, shared Host
  discovery/start without ownership, target-tier mapping and typed failures.
- `installer/EgoistVoiceCompact.iss` and `scripts/Build-CompactInstaller.ps1` build the current
  Compact setup; `installer/EgoistVoiceBootstrap.cs` with `New-/Test-EgoistVoiceSingleFile.ps1`
  (used by `Build-RussianInstaller.ps1`) own bounded extraction and embedded hash verification.
- `tests/Egoist.Voice.Tests/` owns source contracts; `tests/corpus/` describes private benchmark workflow.
- `scripts/` owns installer, release smoke, visual capture and operational helpers.
- `docs/HANDOFF-2.1.1.md` is the current predecessor to `STATUS.md`; historical detail remains linked, not copied.

## States to preserve

- idle/listening/processing/success/error/cancelled, model cold/ready/unloaded, translator verified/unavailable, delivery inserted/suppressed.
- Single-instance mutex, hook watchdog, GPU/CPU fallback and installer upgrade/uninstall lifecycle are durable reliability contracts.

## Resource maintenance 2.4.2

Published/installed source8ac retains the same profile/native weights. Short complete-array memory reuse avoids copy; partial/offsets remain bounded copies. Result marshals once; capture queue keeps completion-only barrier; disabled cue preload omitted. Full/CI1153,Compact1146+7,native16paritypairs and installed545hashes pass. ActualidleCPUavg0.0108%,resident1.135GB; no permanentRAM/personal acoustic/universal speed gain. [Evaluation](models/EVALUATION-2.4.2.md).
