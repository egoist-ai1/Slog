# Сторонние компоненты

## Слог 3.11.0 для Windows x64

Готовая сборка с TinyASR распространяется на условиях [GPL-3.0-or-later](https://www.gnu.org/licenses/gpl-3.0.html). Лицензия исходного кода Слога — MIT. Исходники программы, скрипты сборки и комплект исходников TinyASR находятся в [выпуске 3.11.0](https://github.com/egoist-ai1/Slog/releases/tag/v3.11.0).

- [TinyASR](https://github.com/dkaraush/tinyasr/tree/39021c5372df3d311c9968583c60331e03ab097b) и [модель en-ru-uk](https://huggingface.co/TelegramMessenger/TinyASR/tree/7a22af6ecb5b28aab96afb92be6b528b079a4d7d) распространяются по GPL-3.0-or-later. В Слоге 28 декабря 2026 года изменены потоковые гипотезы, обработка длинных фраз и выбор русских слов. Веса модели в публичной сборке не изменены. Текст лицензии — `Models/Licenses/TinyASR-GPL-3.0.txt`.
- [Silero VAD](https://github.com/snakers4/silero-vad) — MIT. Текст лицензии — `Models/Licenses/Silero-VAD-MIT.txt`.
- Таблица русских слов подготовлена из [wordfreq 3.1.1](https://pypi.org/project/wordfreq/3.1.1/) Робина Спира и соавторов. Данные и производная таблица — CC BY-SA 4.0. Обработка и авторы перечислены в `Models/Licenses/wordfreq-RU.md`.
- [OPUS-MT ru-en](https://huggingface.co/Helsinki-NLP/opus-mt-ru-en) разработан в Хельсинкском университете. Используется [квантованный вариант Xenova](https://huggingface.co/Xenova/opus-mt-ru-en/tree/afe8c6c738ec81b6d033fd8f44f9678a639a7c67). Условия CC BY 4.0 и атрибуция приведены в `Models/Translation/opus-mt-ru-en/OPUS-MT-ru-en-NOTICE.txt`.

Для этой сборки также применимы сведения о .NET, NAudio, ONNX Runtime и управляемых привязках sherpa-onnx ниже. Модели GigaAM, Whisper и Qwen, а также CUDA и Vulkan в неё не входят.

## Другие конфигурации и общие зависимости

Egoist Voice распространяется вместе с речевыми моделями и нативными библиотеками сторонних
авторов. Ниже перечислено всё, что попадает в установщик или в сборку, с указанием лицензии.

Исходный код самого Egoist Voice лицензирован отдельно — см. `LICENSE`.

Архивный установщик 2.2.1 дополнительно включает React/React DOM 19.2.8 (MIT) и Electron
44.2.0 (MIT и лицензии включённых компонентов Chromium/Node). Лицензия React
находится в архиве приложения установщика, лицензии Electron/Chromium поставляются
с его runtime. Эти компоненты не входят в установленный Voice.
Источники: https://github.com/facebook/react и https://github.com/electron/electron.

Компактная версия Portable RU включает GigaAM, sherpa-onnx, ONNX Runtime,
NAudio и .NET. Нативные CUDA, Vulkan и движок перевода в неё не входят.
Текстовая Qwen устанавливается отдельно от Portable; источник закреплённой модели:
https://huggingface.co/Qwen/Qwen3-4B-GGUF/tree/bc640142c66e1fdd12af0bd68f40445458f3869b

---

## Речевые модели (входят в установщик)

### GigaAM v4 — распознавание речи в Compact 3.5.0

GigaAM v4 RNN-T распознаёт русский и английский. Веса SberDevices распространяются под MIT. Набор INT8 собран из аудиопрепроцессора, общего энкодера, декодера и двух словарей. Слог запускает графы на CPU в ONNX Runtime 1.27.0 через Microsoft.ML.OnnxRuntime.Managed (MIT).

- Веса модели и лицензия: https://huggingface.co/ai-sage/GigaAM-v4
- Закреплённый экспорт ONNX и словари: https://huggingface.co/ai-babai/gigaam-v4-onnx/tree/b383b237364db47ff2e0682cde51be5396c97b7b
- Текст MIT для весов: `docs/models/GigaAM-v4-LICENSE.txt` в репозитории, `Models/Licenses/GigaAM-v4-MIT-LICENSE.txt` в Compact.

### GigaAM v3 — прежний профиль и исторический стенд

- Автор: Salute Developers (СберБанк)
- Источник: https://github.com/salute-developers/GigaAM
- Веса в формате sherpa-onnx: https://huggingface.co/Smirnov75/GigaAM-v3-sherpa-onnx
- Лицензия: **MIT**

Русская поставка 2.3.0 использует plain RNNT: `gigaam_v3_rnnt_encoder_int8.onnx`, `..._decoder.onnx`, `..._joint.onnx` и
`..._tokens.txt` рядом с EXE в `Models/Speech`; все четыре файла и исходная ревизия закреплены в model manifest. Исторический Full Preview 2 сохраняет свой
кэш при удалении приложения. Compact хранит модели рядом с EXE.

Русская поставка 2.4.0 дополнительно включает четыре hash-pinned E2E RNNT файла из той же ревизии `6888903da215c7735f51101d939f3bfa679fb2b8`. Plain RNNT определяет слова; E2E распознаёт то же аудио для пунктуации, регистра и подтверждения известных названий. Общий размер восьми файлов — 650 090 519 байт. Полный MIT notice модели и model card находятся в `Models/Licenses`.

Managed bindings sherpa-onnx включены как исходный UTF-8 fork `Egoist.Sherpa.Onnx.Utf8` 1.13.4.1, Apache-2.0, из commit `142807252687d81b40d6315f23470a1512a00de3`. Изменены Windows-маршалинг строк и проверки нулевых native handles; исходный публичный API сохранён. Native CAPI — официальный `sherpa-onnx-v1.13.4-win-x64-shared-MT-Release-no-tts-lib.tar.bz2`, SHA256 `9fd2bdb7fca85120e1e2099acb775c0079bdc1cd4c8d3de9a9eaee86394eb83e`. Синтез речи отключён; исходный GigaAM frontend сохранён. ONNX Runtime 1.27.0 берётся из hash-pinned runtime.win-x64 1.13.4; NuGet CAPI исключён. Native manifest и полные сторонние уведомления находятся в `vendor/sherpa-native-asr/1.13.4` и поставляются в `licenses/native-asr`. Исходники, patch и pinned manifest доступны в `vendor/sherpa-managed-utf8/1.13.4`; LICENSE, patch и manifest поставляются в `licenses/`. Экспериментальный исправленный frontend не входит в эту поставку.


---

## Библиотеки

| Компонент | Назначение | Лицензия | Источник |
|---|---|---|---|
| sherpa-onnx (`org.k2fsa.sherpa.onnx`) | рантайм GigaAM | Apache-2.0 | https://github.com/k2-fsa/sherpa-onnx |
| ONNX Runtime | исполнение ONNX-моделей | MIT | https://github.com/microsoft/onnxruntime |
| NAudio | захват звука | MIT | https://github.com/naudio/NAudio |
| .NET 8 | среда исполнения | MIT | https://github.com/dotnet/runtime |
| Inno Setup | сборка установщика | модифицированная BSD | https://jrsoftware.org/isinfo.php |

---

## Шрифты и иконки

Интерфейс использует системные шрифты Windows (`Segoe UI Variable`, `Segoe UI`). Они не входят в
установщик. Все иконки капсулы нарисованы векторно в коде приложения и не заимствованы.

---

## Тексты лицензий

Полные тексты MIT и Apache-2.0:

- MIT: https://opensource.org/license/mit
- Apache-2.0: https://www.apache.org/licenses/LICENSE-2.0

Полные тексты лицензий и copyright-уведомления включены в каталог `licenses/`.
MIT-лицензия исходников Egoist Voice не заменяет отдельные условия сторонних компонентов.

## Дополнения Full Preview 2

- **Qwen3-4B Q4_K_M**, Apache-2.0: официальный GGUF из указанного выше закреплённого revision.
  Текст лицензии — `licenses/Qwen3-4B-APACHE-2.0.txt`.
- **Hy-MT2-1.8B Q8_0**, Apache-2.0: модель перевода Tencent, revision
  `1cd5208700acedef4ef93019b6cfc148b8522d45`. `licenses/Hy-MT2-LICENSE.txt`.
- **llama.cpp b10219**, MIT: `licenses/llama.cpp-LICENSE.txt`.
- **Visual C++ 2022 Redistributable**, условия Microsoft: указатель на официальный список
  распространяемых компонентов — `licenses/Microsoft-Visual-Cpp-2022-REDIST.txt`.

Установщик Full сохраняет словарь, настройки, историю и кэш ASR/Qwen при обновлении и удалении.
Общий движок перевода учитывает владельцев Voice/Translator; чужой owner не удаляется.
