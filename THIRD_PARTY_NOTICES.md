# Уведомления о сторонних компонентах

## Что входит в установщик Voice Input 1.3

| Компонент | Назначение | Лицензия | Источник |
|---|---|---|---|
| среда выполнения .NET 10 (самодостаточная) | Среда выполнения приложения и процесса локального распознавания, WPF, Windows Forms | MIT | https://github.com/dotnet/runtime |
| NAudio 3.3.0 | Захват звука Windows WASAPI и передискретизация в памяти | MIT | https://github.com/naudio/NAudio |
| transcribe.cpp 0.1.3 | Нативная среда распознавания речи GGUF для локального движка | MIT | https://github.com/handy-computer/transcribe.cpp |
| ggml | Тензорный бэкенд для CPU/Vulkan, поставляется с transcribe.cpp | MIT | https://github.com/ggml-org/ggml |
| tinyasr (коммит 074a327) | Нативная библиотека распознавания речи Telegram для движка «На этом компьютере (Telegram)», `runtime\tinyasr\tinyasr.dll` | GPL-3.0-or-later | https://github.com/dkaraush/tinyasr |
| Silero VAD | Детектор речи, нужен tinyasr, `runtime\tinyasr\silero_vad.onnx` | MIT | https://github.com/snakers4/silero-vad |

Среда transcribe.cpp поставляется с собственным каталогом `licenses/`, который сохраняется вместе с ней в папке `runtime` внутри папки приложения.

tinyasr распространяется по GNU GPL версии 3 или более поздней. Текст лицензии лежит в `runtime\tinyasr\licenses\tinyasr-GPL-3.0.txt`, ссылка на исходный код использованного коммита – в `runtime\tinyasr\licenses\tinyasr-SOURCE.txt`. Библиотека собрана без изменений исходного кода, рецепт сборки – `native/tinyasr` в репозитории Voice Input. Исходный код самого Voice Input открыт: https://github.com/pavel-logachev/voice-input.

## Внешние сервисы

Если в настройках выбран движок «OpenAI, через интернет», распознавание речи выполняет API транскрипции звука OpenAI с вашим собственным API-ключом. OpenAI – сервис, а не встроенный компонент; к отправляемому ему звуку применяются его условия и политика обработки данных.

Если выбран движок «Gemini, через интернет», речь распознает Gemini API от Google с вашим собственным API-ключом. Это тоже сервис, а не встроенный компонент; к звуку применяются условия Gemini API, на бесплатном и платном тарифах они разные.

Если выбран движок «Свой сервер», звук отправляется на сервис, указанный в настройках; к нему применяются условия этого сервиса.

## Модель для локального движка (не входит в установщик)

Модели не входят в установщик. Пользователь сам загружает нужную в настройках приложения, кнопкой «Загрузить модель»: GigaAM с Hugging Face, tinyasr с GitHub.

| Компонент | Назначение | Лицензия | Источник |
|---|---|---|---|
| GigaAM-v3 E2E RNNT Q4_K_M | Модель распознавания русской речи | MIT | https://huggingface.co/handy-computer/gigaam-v3-e2e-rnnt-gguf |
| GigaAM-v3 | Исходная модель и код обучения | MIT | https://github.com/salute-developers/GigaAM |
| tinyasr en-ru-uk | Модель распознавания русской, английской и украинской речи для движка «На этом компьютере (Telegram)» | GPL-3.0-or-later | https://github.com/dkaraush/tinyasr/tree/074a32767c4e9a1088355399156372b38ee09354/models |

Модели tinyasr обучены в основном на корпусе YODAS v3 (ESPnet, CC BY 3.0) – см. описание набора данных.

Это уведомление носит справочный характер и не заменяет текст лицензии, распространяемый каждым исходным проектом.
