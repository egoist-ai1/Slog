using Egoist.Voice.Core;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class PopularTermsTests
{
    [Theory]
    [InlineData("Обсуди патч в чате про майнкрафт и фортнайт.", "Обсуди патч в чате про Minecraft и Fortnite.")]
    [InlineData("Включи летал компани и роблокс.", "Включи Lethal Company и Roblox.")]
    [InlineData("Собери прототип в клод код и проверь ответ в дипсик.", "Собери прототип в Claude Code и проверь ответ в DeepSeek.")]
    [InlineData("Сделай вайб кодинг и отправь пулл реквест.", "Сделай вайб-кодинг и отправь пул-реквест.")]
    [InlineData("Кросс плей сломался после матч мейкинга.", "Кроссплей сломался после матчмейкинга.")]
    [InlineData("Отправь скрин шот и позвони по видео звонку.", "Отправь скриншот и позвони по видеозвонку.")]
    [InlineData("Перешли скрин шоты через вотсап и ай месседж.", "Перешли скриншоты через WhatsApp и iMessage.")]
    [InlineData("Сегодня играем в доту 2 и ка эс два.", "Сегодня играем в Dota 2 и CS2.")]
    [InlineData("Открой ChatGPT Клод Кот и Дипсик.", "Открой ChatGPT Claude Code и DeepSeek.")]
    [InlineData("Для вайбкодинго я использую курсор и кодекс.", "Для вайб-кодинга я использую Cursor и Codex.")]
    [InlineData("Проверь пинк на сервере и обнови драйвер.", "Проверь пинг на сервере и обнови драйвер.")]
    [InlineData("Готовь видеозвонок в Зуме и выключи микрофон.", "Готовь видеозвонок в Zoom и выключи микрофон.")]
    [InlineData("Спросил у друга про Стим и Эпик Геймс.", "Спросил у друга про Steam и Epic Games.")]
    [InlineData("В Гугл Хроме открой Ютуб и Твич.", "В Google Chrome открой YouTube и Twitch.")]
    [InlineData("В игре есть матч, мейкинг-кроссплей и голосовой чат.", "В игре есть матчмейкинг, кроссплей и голосовой чат.")]
    [InlineData("Отправь пул реквест на GitHub и проверь апи.", "Отправь пул-реквест на GitHub и проверь API.")]
    [InlineData("В пабджи и геншин импакт.", "В PUBG и Genshin Impact.")]
    [InlineData("Открой апекс легендс и бравл старс.", "Открой Apex Legends и Brawl Stars.")]
    [InlineData("Запусти джи ти эй 5 и марвел райвалс.", "Запусти GTA 5 и Marvel Rivals.")]
    [InlineData("Обсудим код ревью в гугл мит.", "Обсудим код-ревью в Google Meet.")]
    [InlineData("Собери бэк энд на фаст апи и фронт энд на некст джей эс.", "Собери бэкенд на FastAPI и фронтенд на Next.js.")]
    [InlineData("Добавь плей лист в яндекс музыке.", "Добавь плейлист в Яндекс Музыке.")]
    [InlineData("Проверь заказ на вайлдберриз и отправь в ватсапе.", "Проверь заказ на Wildberries и отправь в WhatsApp.")]
    [InlineData("Подключи GitHub копайлот и проверь фаст-апи.", "Подключи GitHub Copilot и проверь FastAPI.")]
    [InlineData("Скинь ссылку в телеграмме и ответь в whatsapp'е.", "Скинь ссылку в Telegram и ответь в WhatsApp.")]
    [InlineData("Открой свой плейлист в Яндекс Музыки.", "Открой свой плейлист в Яндекс Музыке.")]
    [InlineData("Играю в киберпанк 20 77.", "Играю в Cyberpunk 2077.")]
    [InlineData("СКРИН ШОТ с гейм плеем.", "СКРИНШОТ с геймплеем.")]
    public void Default_verbatim_recovers_terms_even_without_punctuation(string input, string expected)
    {
        var settings = DictationSettings.Default with { FormatSpeechPunctuation = false };
        var processor = new TranscriptPostProcessor(options: settings.ToPostProcessingOptions());
        Assert.Equal(expected, processor.Process(input));
        Assert.Equal(expected, processor.Process(expected));
    }

    [Theory]
    [InlineData("Наведи курсор на поле и прочитай трудовой кодекс.")]
    [InlineData("На почте потерялась телеграмма, в телеграмме было 5 слов.")]
    [InlineData("Пришли ссылку на бланк к бумажной телеграмме.")]
    [InlineData("Подписка для Яндекс Музыки.")]
    [InlineData("Апекс треугольника и блок нот в партитуре.")]
    [InlineData("Вайб-кодинг. Наведи курсор на поле.")]
    [InlineData("При вайб-кодинге перемести курсор на строку.")]
    [InlineData("Он изучает вайб-кодинг и уголовный кодекс.")]
    [InlineData("Клод Кот и его подруга пришли домой.")]
    [InlineData("Я подключил ChatGPT и спросил про котёнка по кличке Клод Кот.")]
    [InlineData("Пинк на сервере ведёт трансляцию.")]
    [InlineData("В зуме у камеры появился шум.")]
    [InlineData("Не меняй стимулятор, вуконга, хеллдайверс и гуляй дальше.")]
    [InlineData("The playwright received the prize.")]
    [InlineData("Сохрани по пути «C:\\Игры\\мой роблокс», проверь speech/скрин шот.txt.")]
    [InlineData("Проверь [пример вайб кодинг] и { \"мой роблокс\": false }.")]
    [InlineData("Проверь `переменная роблокс со значением вайб кодинг`.")]
    [InlineData("Проверь ``переменная ` роблокс и скрин шот``.")]
    [InlineData("Проверь роблокс_test, твич.tv и @твич.")]
    [InlineData("~~~\nПроверь роблокс и скрин шот.\n~~~")]
    public void Ordinary_speech_paths_and_code_remain_intact(string input)
    {
        Assert.Same(input, ContextualTerms.Apply(input, structure: false));
    }

    [Fact]
    public void Prose_around_code_and_paths_is_still_processed()
    {
        const string input = "Проверь `пример роблокс здесь` и «C:\\Игры\\кросс плей». Открой роблокс.";
        const string expected = "Проверь `пример роблокс здесь` и «C:\\Игры\\кросс плей». Открой Roblox.";
        Assert.Equal(expected, ContextualTerms.Apply(input, structure: false));
    }

    [Fact]
    public void Both_modes_use_the_same_contextual_switch()
    {
        const string input = "Перешли аудио сообщение через ай месседж.";
        foreach (var verbatim in new[] { true, false })
        {
            var settings = DictationSettings.Default with
            {
                PreserveSpokenWords = verbatim,
                FormatSpeechPunctuation = false
            };
            var processor = new TranscriptPostProcessor(UserDictionary.BuiltIn, settings.ToPostProcessingOptions());
            Assert.Equal("Перешли аудиосообщение через iMessage.", processor.Process(input));
            var disabled = settings with { ContextualTerms = false };
            Assert.Equal(input, new TranscriptPostProcessor(UserDictionary.BuiltIn, disabled.ToPostProcessingOptions()).Process(input));
        }
    }
}
