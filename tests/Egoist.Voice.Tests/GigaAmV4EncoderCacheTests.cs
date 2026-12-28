using System.IO;
using System.Security.Cryptography;
using Egoist.Voice.Services;
using Cache = Egoist.Voice.Services.GigaAmV4EncoderCache;

namespace Egoist.Voice.Tests;

public sealed class GigaAmV4EncoderCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("EGOIST_VOICE_TEST_ROOT")
        ?? Path.GetTempPath(), "slog-cache-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _identity = RandomNumberGenerator.GetBytes(32);
    private int _loads;

    public GigaAmV4EncoderCacheTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Path.Combine(_root, Cache.Graph), [12, 34, 56]);
        File.WriteAllBytes(Path.Combine(_root, Cache.Weights), new byte[524301]);
        Cache.WriteSeal(_root, _identity);
    }

    private string Open(string path)
    {
        _loads++;
        return path;
    }

    [Fact]
    public void Non_local_paths_are_rejected_before_opening_assets()
    {
        Assert.Throws<IOException>(() => Cache.RequireLocalPath(@"\\host.invalid\share\data"));
        Assert.Throws<IOException>(() => Cache.RequireLocalPath(@"cache\relative"));
    }

    [Fact]
    public void Local_receipt_accepts_only_unchanged_files()
    {
        Assert.Equal(Path.Combine(_root, Cache.Graph), Cache.OpenVerified(_root, _identity, default, Open));
        Assert.Equal(1, _loads);
        Assert.Throws<IOException>(() => Cache.WriteSeal(_root, _identity));
    }

    [Theory]
    [InlineData(Cache.Graph, 1)]
    [InlineData(Cache.Weights, 0)]
    [InlineData(Cache.Weights, 131075)]
    [InlineData(Cache.Weights, 262150)]
    [InlineData(Cache.Weights, 393225)]
    [InlineData(Cache.Weights, 524300)]
    public void Corruption_including_last_byte_is_detected_before_opening_graph(string name, int index)
    {
        using (var stream = File.OpenWrite(Path.Combine(_root, name)))
        {
            stream.Position = index;
            stream.WriteByte(77);
        }
        Assert.Throws<InvalidDataException>(() => Cache.OpenVerified(_root, _identity, default, Open));
        Assert.Equal(0, _loads);
    }

    [Fact]
    public void Different_runtime_or_cpu_cannot_reuse_the_receipt()
    {
        var other = (byte[])_identity.Clone();
        other[0] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => Cache.OpenVerified(_root, other, default, Open));
        Assert.Equal(0, _loads);
    }

    [Fact]
    public void Cancellation_releases_files_and_does_not_open_session()
    {
        Assert.ThrowsAny<OperationCanceledException>(() => Cache.OpenVerified(_root, _identity, new(true), Open));
        using var handle = File.Open(Path.Combine(_root, Cache.Weights), FileMode.Open, FileAccess.Write, FileShare.None);
        Assert.Equal(0, _loads);
    }

    [Theory]
    [InlineData(Cache.Seal)]
    [InlineData(Cache.Graph)]
    [InlineData(Cache.Weights)]
    public void Missing_component_does_not_reach_native_code(string name)
    {
        File.Delete(Path.Combine(_root, name));
        Assert.Throws<FileNotFoundException>(() => Cache.OpenVerified(_root, _identity, default, Open));
        Assert.Equal(0, _loads);
    }

    [Fact]
    public void A_partial_attention_publish_is_resumable_only_for_an_exact_match()
    {
        byte[] expected = [1, 2, 3];
        Cache.VerifyDerivative(new MemoryStream(expected), expected);
        Assert.Throws<InvalidDataException>(() => Cache.VerifyDerivative(new MemoryStream([1, 2, 4]), expected));
        Assert.Throws<InvalidDataException>(() => Cache.VerifyDerivative(new MemoryStream([1, 2]), expected));
    }

    [Fact]
    public void Attention_and_base_receipts_are_not_interchangeable()
    {
        var key = Cache.AttentionIdentity(_identity);
        Assert.ThrowsAny<CryptographicException>(() => Cache.OpenVerified(_root, key, default, Open));
        File.Copy(Path.Combine(_root, Cache.Graph), Path.Combine(_root, Cache.AttentionGraph));
        Cache.WriteSeal(_root, key, Cache.AttentionGraph, Cache.AttentionSeal);
        Assert.Equal(Path.Combine(_root, Cache.AttentionGraph),
            Cache.OpenVerified(_root, key, default, Open, Cache.AttentionGraph, Cache.AttentionSeal));
        File.WriteAllBytes(Path.Combine(_root, Cache.AttentionGraph), [12, 34, 57]);
        Assert.Throws<InvalidDataException>(() =>
            Cache.OpenVerified(_root, key, default, Open, Cache.AttentionGraph, Cache.AttentionSeal));
        Assert.Equal(Path.Combine(_root, Cache.Graph), Cache.OpenVerified(_root, _identity, default, Open));
        Assert.Equal(2, _loads);
    }

    [Theory]
    [InlineData("00")]
    [InlineData("3A7F")]
    [InlineData("3F")]
    public void Malformed_onnx_fields_are_rejected_before_opening_a_session(string hex) =>
        Assert.Throws<InvalidDataException>(() => GigaAmV4Attention.Specialize(Convert.FromHexString(hex)));

    public void Dispose()
    {
        foreach (var name in new[] { Cache.Seal, Cache.Graph, Cache.Weights, Cache.AttentionGraph, Cache.AttentionSeal })
            File.Delete(Path.Combine(_root, name));
        Directory.Delete(_root);
    }
}
