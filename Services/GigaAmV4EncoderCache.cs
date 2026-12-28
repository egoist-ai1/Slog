using System.Buffers;
using System.IO;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using Egoist.Voice.Core;
using Microsoft.ML.OnnxRuntime;

namespace Egoist.Voice.Services;

// An optional, local derivative of the installed encoder. Never needed for
// dictation and never generated while the user is starting a recording.
internal static class GigaAmV4EncoderCache
{
    internal const string Graph = "encoder.onnx";
    internal const string Weights = "weights.bin";
    internal const string Seal = "local.bin";
    internal const string AttentionGraph = "attention.onnx";
    internal const string AttentionSeal = "attention.bin";
    private const int Parts = 4;

    private static string Folder => Path.Combine(VoiceRuntimeProfile.DataRoot, "Cache", "GigaAmV4");

    internal static byte[] Identity()
    {
        // Do not use the APIC id (leaf 1 EBX). It differs across cores.
        if (!X86Base.IsSupported) throw new PlatformNotSupportedException();
        var cpu = X86Base.CpuId(1, 0);
        var features = X86Base.CpuId(7, 0);
        using var native = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "onnxruntime.dll"));
        var runtime = Convert.ToHexString(SHA256.HashData(native));
        var key = FormattableString.Invariant(
            $"encoder-v1|{GigaAmV4Models.Encoder.Sha256}|{runtime}|{cpu.Eax:X}|{cpu.Ecx:X}|{cpu.Edx:X}|{features.Ebx:X}|{features.Ecx:X}|{features.Edx:X}|{Avx2.IsSupported}|{Avx512F.IsSupported}");
        return SHA256.HashData(Encoding.UTF8.GetBytes(key));
    }

    internal static InferenceSession? TryLoad(int threads, CancellationToken token, out bool attention)
    {
        attention = false;
        try
        {
            RequireLocalPath(Folder);
            if (!File.Exists(Path.Combine(Folder, Seal))) return null;
            var identity = Identity();
            InferenceSession Load(string path) => GigaAmV4Inference.CreateEncoder(path, threads, optimized: true);
            if (File.Exists(Path.Combine(Folder, AttentionSeal)))
            {
                try
                {
                    var session = OpenVerified(Folder, AttentionIdentity(identity), token, Load, AttentionGraph, AttentionSeal);
                    attention = true;
                    return session;
                }
                catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
                {
                    token.ThrowIfCancellationRequested();
                    AppLog.Write($"Attention graph unavailable ({error.GetType().Name}). Trying base cache.");
                }
            }
            return OpenVerified(Folder, identity, token, Load);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            token.ThrowIfCancellationRequested();
            AppLog.Write($"Local encoder unavailable ({error.GetType().Name}). Using original model.");
            return null;
        }
    }

    internal static void Prepare()
    {
        var encoder = GigaAmV4Models.Encoder;
        var source = ModelManager.GetModelPath(VoiceRuntimeProfile.ModelsRoot, encoder);
        var folder = Folder;
        RequireLocalPath(folder);
        RequireLocalPath(Path.GetDirectoryName(source)!);
        using var input = OpenAsset(Path.GetDirectoryName(source)!, encoder.FileName);
        if (input.Length != encoder.SizeBytes ||
            !Convert.ToHexString(SHA256.HashData(input)).Equals(encoder.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected source encoder.");
        var identity = Identity();
        var threads = GigaAmV4Models.GetDefaultThreads(Environment.ProcessorCount);
        void Validate(string directory)
        {
            // Keep the verified base graph and its weights locked throughout conversion.
            OpenVerified(directory, identity, default, path =>
            {
                PrepareAttention(directory, path, identity, threads);
                return true;
            });
        }
        if (Directory.Exists(folder))
        {
            // No silent replacement of an existing cache or user files.
            Validate(folder);
            return;
        }

        var staging = folder + "-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            using (GigaAmV4Inference.CreateEncoder(source, threads, saveTo: Path.Combine(staging, Graph))) { }
            WriteSeal(staging, identity);
            Validate(staging);
            Directory.Move(staging, folder);
        }
        finally
        {
            // Only retire our own known files. Never recursively delete an arbitrary directory.
            if (Directory.Exists(staging))
            {
                RequireLocalPath(staging);
                foreach (var file in new[] { Graph, Weights, Seal, AttentionGraph, AttentionSeal }) File.Delete(Path.Combine(staging, file));
                Directory.Delete(staging);
            }
        }
    }

    internal static byte[] AttentionIdentity(byte[] identity) =>
        SHA256.HashData([.. identity, .. "slog-attention-v1"u8]);

    private static void PrepareAttention(string folder, string source, byte[] identity, int threads)
    {
        var key = AttentionIdentity(identity);
        var target = Path.Combine(folder, AttentionGraph);
        var receipt = Path.Combine(folder, AttentionSeal);
        InferenceSession Load(string path) => GigaAmV4Inference.CreateEncoder(path, threads, optimized: true);
        byte[] Probe(string path)
        {
            using var encoder = Load(path);
            return GigaAmV4Attention.Probe(encoder);
        }
        var expected = Probe(source);
        void Verify(string seal)
        {
            var observed = OpenVerified(folder, key, default, Probe, AttentionGraph, seal);
            if (!expected.AsSpan().SequenceEqual(observed))
                throw new InvalidDataException("Attention graph probe mismatch.");
        }
        if (File.Exists(receipt))
        {
            Verify(AttentionSeal);
            return;
        }

        var bytes = GigaAmV4Attention.Specialize(File.ReadAllBytes(source));
        var id = Guid.NewGuid().ToString("N");
        var graph = Path.Combine(folder, id + ".onnx");
        var sealName = id + ".bin";
        var sealPath = Path.Combine(folder, sealName);
        if (!File.Exists(target))
        {
            var output = new FileStream(graph, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (output) output.Write(bytes);
                File.Move(graph, target);
            }
            finally { File.Delete(graph); }
        }

        // If interrupted after the graph rename, resume only for the same bytes.
        // Do not sign or load a file someone else placed in the directory.
        using var published = OpenAsset(folder, AttentionGraph);
        VerifyDerivative(published, bytes);
        try
        {
            WriteSeal(folder, key, AttentionGraph, sealName);
            Verify(sealName);
            File.Move(sealPath, receipt);
        }
        finally { File.Delete(sealPath); }
    }

    internal static void VerifyDerivative(Stream input, ReadOnlySpan<byte> expected)
    {
        if (input.Length != expected.Length ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(input), SHA256.HashData(expected)))
            throw new InvalidDataException("Unexpected existing attention graph.");
    }

    internal static void RequireLocalPath(string path)
    {
        var root = Path.GetPathRoot(path);
        if (root is not { Length: 3 } || !Path.IsPathFullyQualified(path) ||
            new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new IOException("Local fixed drive required for the encoder cache.");
        var current = root;
        foreach (var part in Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            var d = new DirectoryInfo(current);
            if (d.LinkTarget is not null || d.Exists && (d.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Redirected cache directory.");
        }
    }

    private static FileStream OpenAsset(string folder, string name)
    {
        var path = Path.Combine(folder, name);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Redirected asset.");
        return File.OpenRead(path);
    }

    internal static void WriteSeal(string folder, byte[] identity, string graphName = Graph, string sealName = Seal)
    {
        using var graph = OpenAsset(folder, graphName);
        using var weights = OpenAsset(folder, Weights);
        var hashes = HashAssets(graph, weights, default);
        var seal = ProtectedData.Protect(hashes, identity, DataProtectionScope.CurrentUser);
        using var output = new FileStream(Path.Combine(folder, sealName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(seal);
    }

    internal static T OpenVerified<T>(string folder, byte[] identity, CancellationToken token, Func<string, T> open,
        string graphName = Graph, string sealName = Seal)
    {
        token.ThrowIfCancellationRequested();
        RequireLocalPath(folder);
        using var file = OpenAsset(folder, sealName);
        if (file.Length is < 1 or > 8192) throw new InvalidDataException("Invalid cache receipt.");
        var seal = new byte[(int)file.Length];
        file.ReadExactly(seal);
        var expected = ProtectedData.Unprotect(seal, identity, DataProtectionScope.CurrentUser);
        // Keep both file handles open without write/delete sharing through ORT initialization.
        using var graph = OpenAsset(folder, graphName);
        using var weights = OpenAsset(folder, Weights);
        if (!CryptographicOperations.FixedTimeEquals(expected, HashAssets(graph, weights, token)))
            throw new InvalidDataException("Invalid encoder cache.");
        token.ThrowIfCancellationRequested();
        return open(Path.Combine(folder, graphName));
    }

    private static byte[] HashAssets(FileStream graph, FileStream weights, CancellationToken token)
    {
        if (graph.Length is < 1 or > 64L * 1024 * 1024 || weights.Length is < Parts or > 1024L * 1024 * 1024)
            throw new InvalidDataException("Unexpected encoder size.");
        var hashes = new byte[(Parts + 1) * SHA256.HashSizeInBytes];
        SHA256.HashData(graph, hashes.AsSpan(0, SHA256.HashSizeInBytes));
        var length = weights.Length;
        var handle = weights.SafeFileHandle;
        var options = new ParallelOptions { MaxDegreeOfParallelism = Parts, CancellationToken = token };
        Parallel.For(0, Parts, options, i =>
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                var offset = length * i / Parts;
                var end = length * (i + 1) / Parts;
                while (offset < end)
                {
                    token.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(buffer.Length, end - offset);
                    var read = RandomAccess.Read(handle, buffer.AsSpan(0, count), offset);
                    if (read == 0) throw new EndOfStreamException();
                    hasher.AppendData(buffer, 0, read);
                    offset += read;
                }
                hasher.GetHashAndReset(hashes.AsSpan((i + 1) * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        });
        return hashes;
    }
}
