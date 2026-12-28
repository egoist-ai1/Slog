using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class TinyAsrNativeTests
{
    [Fact]
    public void Partial_replaces_open_and_tail_but_never_the_committed_prefix()
    {
        var events = new TinyAsrEvents();
        Assert.Equal("Привет, мир", events.Apply("""
            [{"type":"commit","words":[{"text":"Привет,"}]},
             {"type":"partial","open":[],"tail":[{"text":"мир"}]}]
            """));
        Assert.Equal("Привет, как дела...", events.Apply("""
            [{"type":"partial","open":[{"text":"как"}],"tail":[{"text":"дела..."}]}]
            """));
        Assert.Equal("Привет, как дела...", events.Apply("[]"));
        Assert.Equal("Привет, как дела...", events.Apply("""[{"type":"eou","at":3.1,"p":0.93}]"""));
        Assert.Equal("Привет, как дела?", events.Apply("""
            [{"type":"commit","words":[{"text":"как"},{"text":"дела?"}]}]
            """, final: true));
    }

    [Fact]
    public void Repeated_commits_preserve_repetitions_and_finish_discards_unconfirmed_text()
    {
        var events = new TinyAsrEvents();
        Assert.Equal("да да нет", events.Apply("""
            [{"type":"commit","words":[{"text":"да"}]},
             {"type":"commit","words":[{"text":"да"}]},
             {"type":"partial","open":[{"text":"нет"}],"tail":[]}]
            """));
        Assert.Equal("да да", events.Apply("[]", final: true));
    }

    [Fact]
    public void Replace_rewrites_all_words_and_respects_paragraphs_and_join()
    {
        var events = new TinyAsrEvents();
        events.Apply("""
            [{"type":"commit","words":[{"text":"старое"}]},
             {"type":"partial","open":[{"text":"лишнее"}],"tail":[]}]
            """);
        var text = events.Apply("""
            [{"type":"replace","words":[{"text":"Раз"},{"text":".","join":true},
              {"text":"\n\n","join":true},{"text":"Два!"}]}]
            """, final: true);
        Assert.Equal("Раз.\n\nДва!", text);
    }

    [Fact]
    public void Empty_partial_clears_previous_hypothesis_and_sessions_are_independent()
    {
        var first = new TinyAsrEvents();
        var second = new TinyAsrEvents();
        first.Apply("""[{"type":"partial","open":[],"tail":[{"text":"фраза"}]}]""");
        second.Apply("""[{"type":"commit","words":[{"text":"текст"}]}]""");
        Assert.Empty(first.Apply("""[{"type":"partial","open":[],"tail":[]}]"""));
        Assert.Equal("текст", second.Text);
    }

    [Fact]
    public void File_pieces_join_across_chunk_boundaries_and_preserve_json_escapes()
    {
        var events = new TinyAsrEvents();
        events.AppendPiece("""[{"text":"Открой","start":0.52,"end":0.90},{"text":"Санкт"}]""");
        events.AppendPiece("[]");
        events.AppendPiece("""[{"text":"-Петербург","join":true},{"text":"\"Яндекс\"."}]""");
        Assert.Equal("Открой Санкт-Петербург \"Яндекс\".", events.Text);
    }

    [Theory]
    [InlineData("секрет")]
    [InlineData("""{"text":"секрет"}""")]
    [InlineData("""[{"type":"commit","words":[{"text":["секрет"]}]}]""")]
    [InlineData("""[{"type":"секрет"}]""")]
    public void Invalid_json_or_schema_does_not_expose_transcript_in_error(string json)
    {
        var error = Assert.Throws<InvalidDataException>(() => new TinyAsrEvents().Apply(json));
        Assert.DoesNotContain("секрет", error.ToString());
    }

    [Fact]
    public void Closing_model_does_not_free_library_until_both_users_are_released()
    {
        var calls = new List<nint>();
        using var library = new TinyAsrNative.Handle(1, calls.Add);
        using var model = new TinyAsrNative.Handle(2, calls.Add, library);
        using var session = new TinyAsrNative.Handle(3, calls.Add, model);
        using var file = new TinyAsrNative.Handle(4, calls.Add, model);
        library.Dispose();
        model.Dispose();
        Assert.Empty(calls);
        file.Dispose();
        file.Dispose();
        Assert.Equal(new nint[] { 4 }, calls);
        session.Dispose();
        session.Dispose();
        Assert.Equal(new nint[] { 4, 3, 2, 1 }, calls);
    }

    [Fact]
    public void Null_native_result_neither_owns_memory_nor_keeps_model_alive()
    {
        var calls = new List<nint>();
        using var model = new TinyAsrNative.Handle(1, calls.Add);
        Assert.Throws<InvalidOperationException>(() => new TinyAsrNative.Handle(0, calls.Add, model));
        model.Dispose();
        Assert.Equal(new nint[] { 1 }, calls);
    }
}
