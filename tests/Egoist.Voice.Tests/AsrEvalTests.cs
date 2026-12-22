using System.Text.Json;
using Egoist.Voice.Services;

namespace Egoist.Voice.Tests;

public sealed class AsrEvalTests
{
    [Fact]
    public void Verbatim_evaluation_uses_product_defaults_and_preserves_internal_spacing()
    {
        var processor = App.CreateAsrEvalPostProcessor("verbatim");

        Assert.Equal(DictationSettings.Default.ToPostProcessingOptions(), processor.Options);
        Assert.Equal("привет   мир", processor.Process("  привет   мир  "));
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("dictionary")]
    public void Dictionary_evaluation_retains_the_existing_postprocessing_contract(string mode)
    {
        var processor = App.CreateAsrEvalPostProcessor(mode);

        Assert.True(processor.Options.ApplyDictionary);
        Assert.True(processor.Options.ApplyVoiceCommands);
        Assert.False(processor.Options.ApplyNumberNormalization);
        Assert.False(processor.Options.PreserveSpokenWords);
        Assert.Equal("Привет мир", processor.Process("  привет   мир  "));
    }

    [Fact]
    public void Unknown_postprocessing_mode_fails_without_echoing_the_input()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            App.CreateAsrEvalPostProcessor("private-input-sentinel"));

        Assert.DoesNotContain("private-input-sentinel", exception.Message);
    }

    [Fact]
    public void Aggregate_report_keeps_weighted_stage_counts_and_latencies_without_text()
    {
        var aggregate = new App.AsrEvalAggregate();
        aggregate.Add("секретный первый текст", "секретный первый", "секретный первый", "секретный первый текст",
            decodeMs: 10, pipelineMs: 12, formattingUnavailable: false);
        aggregate.Add("второй текст", "второй текст", "второй текст", "второй",
            decodeMs: 30, pipelineMs: 35, formattingUnavailable: true);

        var json = JsonSerializer.Serialize(aggregate.Summary());
        using var document = JsonDocument.Parse(json);
        var report = document.RootElement;

        Assert.Equal(2, report.GetProperty("clips").GetInt32());
        Assert.Equal(5, report.GetProperty("plain").GetProperty("ReferenceWords").GetInt32());
        Assert.Equal(1, report.GetProperty("plain").GetProperty("WordErrors").GetInt32());
        Assert.Equal(1, report.GetProperty("recognized").GetProperty("WordErrors").GetInt32());
        Assert.Equal(1, report.GetProperty("final").GetProperty("WordErrors").GetInt32());
        Assert.Equal(0.2, report.GetProperty("final").GetProperty("WordErrorRate").GetDouble(), precision: 6);
        Assert.Equal(10, report.GetProperty("decodeP50Ms").GetDouble());
        Assert.Equal(30, report.GetProperty("decodeP95Ms").GetDouble());
        Assert.Equal(35, report.GetProperty("pipelineP95Ms").GetDouble());
        Assert.Equal(12, report.GetProperty("firstPipelineMs").GetDouble());
        Assert.Equal(5, report.GetProperty("postProcessingP95Ms").GetDouble());
        Assert.Equal(1, report.GetProperty("formattingUnavailableClips").GetInt32());
        Assert.DoesNotContain("секретный", json);
        Assert.DoesNotContain("текст", json);
    }

    [Fact]
    public void Text_cost_is_the_paired_difference_on_each_utterance()
    {
        var aggregate = new App.AsrEvalAggregate();
        aggregate.Add("а", "а", "а", "а", 40, 41, false);
        aggregate.Add("б", "б", "б", "б", 10, 19, false);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(aggregate.Summary()));
        var summary = document.RootElement;
        Assert.Equal(41, summary.GetProperty("firstPipelineMs").GetDouble());
        Assert.Equal(9, summary.GetProperty("postProcessingP95Ms").GetDouble());
    }
}
