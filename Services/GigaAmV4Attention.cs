using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Egoist.Voice.Core;
using Microsoft.ML.OnnxRuntime;

namespace Egoist.Voice.Services;

// Offline specialization for the pinned GigaAM v4 export, batch size one.
// Only called on an authenticated ORT export, never on a user-supplied graph.
internal static class GigaAmV4Attention
{
    private const string Table = "model.encoder.encoder.rope_bank.tables.ed32_S10000_b10000.";
    private const string Cos = Table + "cos";
    private const string Sin = Table + "sin";
    private const string Zero = "slog.rope.zero";
    private const string Offset = "slog.rope.offset";
    private const string EncoderHash = "4cc7dd3e2a5f1503239df920976d419287f67df87f1849fff0c34ce4b3d58e20";

    // During offline preparation require bitwise equality on two lengths before
    // publishing the receipt. Run the graphs in sequence to limit peak memory.
    internal static byte[] Probe(InferenceSession encoder)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var options = new RunOptions();
        var random = new Random(27001);
        foreach (var frames in new[] { 9, 251 })
        {
            var features = new float[64 * frames];
            for (var i = 0; i < features.Length; i++) features[i] = random.NextSingle() * 2 - 1;
            using var signal = OrtValue.CreateTensorValueFromMemory(features, [1, 64, frames]);
            using var length = OrtValue.CreateTensorValueFromMemory(new long[] { frames }, [1]);
            using var result = encoder.Run(options, new[] { "audio_signal", "length" },
                new[] { signal, length }, new[] { "head_outputs", "encoded_len" });
            hash.AppendData(MemoryMarshal.AsBytes(result.First().GetTensorDataAsSpan<float>()));
            hash.AppendData(MemoryMarshal.AsBytes(result.Last().GetTensorDataAsSpan<long>()));
        }
        return hash.GetHashAndReset();
    }

    internal static byte[] Specialize(byte[] model)
    {
        if (!EncoderHash.Equals(GigaAmV4Models.Encoder.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unknown GigaAM encoder.");
        var fields = Parse(model);
        var graph = fields.Single(f => f.Id == 7);
        var rewritten = Rewrite(Parse(graph.Data));
        return Pack(fields.Select(f => f == graph ? new Field(7, rewritten) : f));
    }

    private static byte[] Rewrite(List<Field> graph)
    {
        var nodes = graph.Where(f => f.Id == 1).Select(f => new Node(f)).ToList();
        var layers = nodes.Where(n => n.Name.Contains("/self_attn/", StringComparison.Ordinal))
            .ToDictionary(n => n.Name, StringComparer.Ordinal);
        var tensors = graph.Where(f => f.Id == 5).ToDictionary(f => Text(Parse(f.Data), 8), StringComparer.Ordinal);
        foreach (var table in new[] { Cos, Sin })
        {
            var fields = Parse(tensors[table].Data);
            if (!fields.Where(f => f.Id == 1).Select(f => f.Value).SequenceEqual([1L, 1L, 10000L, 16L]) ||
                fields.Single(f => f.Id == 2).Value != 1)
                throw new InvalidDataException("Unexpected position table.");
            // Same mapped bytes. The native operation expects a 2D view.
            tensors[table] = new Field(5, Pack(fields.Where(f => f.Id != 1)
                .Concat([Int(1, 10000), Int(1, 16)])));
        }

        tensors.Add(Offset, Tensor(Offset, [0]));
        // Zero coefficients keep the two products separate. A single fused
        // rotation changes rounding and can change tokens in later layers.
        tensors.Add(Zero, new Field(5, Pack([Int(1, 10000), Int(1, 16), Int(2, 1),
            Str(8, Zero), new Field(9, new byte[10000 * 16 * sizeof(float)])])));

        var replacements = new Dictionary<string, Node[]>();
        for (var stage = 0; stage < 3; stage++)
        {
            var heads = stage == 1 ? 16 : 12;
            var shape = $"slog.rope.shape.{heads}";
            var flat = $"slog.rope.flat.{heads}";
            tensors.TryAdd(shape, Tensor(shape, [1, -1, heads, 32]));
            tensors.TryAdd(flat, Tensor(flat, [1, -1, heads * 32]));
            for (var i = 0; i < (stage == 1 ? 11 : 4); i++)
            {
                var prefix = $"/encoders.{stage}/layers.{i}/self_attn/";
                Node Get(string suffix, string op)
                {
                    var n = layers[prefix + suffix];
                    if (n.Op != op || n.Outputs.Length != 1 || n.Outputs[0] != n.Name + "_output_0")
                        throw new InvalidDataException("Unexpected attention layout.");
                    return n;
                }
                foreach (var suffix in new[] { "Reshape", "Reshape_3", "Reshape_6", "Reshape_7" })
                {
                    var n = Get(suffix, "Reshape");
                    replacements.Add(n.Name, [Make(n.Name, "Reshape", n.Outputs[0],
                        [n.Inputs[0], suffix == "Reshape_7" ? flat : shape])]);
                }
                foreach (var (from, to) in new[] { ("Transpose", "Reshape_2"), ("Transpose_1", "Reshape_5") })
                {
                    var input = Get(from, "Transpose").Outputs[0];
                    var target = Get(to, "Reshape");
                    var name = target.Name;
                    var a = name + ".cos";
                    var b = name + ".sin";
                    Node Product(string id, string cos, string sin) =>
                        Make(id, "RotaryEmbedding", id, [input, Offset, cos, sin],
                            Str(7, "com.microsoft"), Attr("interleaved", 1), Attr("num_heads", heads),
                            Attr("rotary_embedding_dim", 32));
                    replacements.Add(name, [Product(a, Cos, Zero), Product(b, Zero, Sin),
                        Make(name, "Add", target.Outputs[0], [a, b])]);
                }
            }
        }

        // ORT emits nodes in topological order. Retain only dependencies of the
        // original outputs. Drop stale, optional shape annotations.
        var needed = graph.Where(f => f.Id == 12).Select(f => Text(Parse(f.Data), 1)).ToHashSet();
        if (!needed.SetEquals(["head_outputs", "encoded_len"])) throw new InvalidDataException();
        var keep = new Stack<Field>();
        foreach (var node in nodes.AsEnumerable().Reverse())
        {
            if (!node.Outputs.Any(needed.Contains)) continue;
            if (replacements.Remove(node.Name, out var group))
                foreach (var part in group.Reverse()) Retain(part);
            else
                Retain(node);
        }
        void Retain(Node n)
        {
            if (n.Op != "RotaryEmbedding" && n.Inputs.Any(s => s is Cos or Sin))
                throw new InvalidDataException("Unexpected position table consumer.");
            keep.Push(n.Source);
            needed.UnionWith(n.Inputs);
        }
        if (replacements.Count != 0) throw new InvalidDataException("Incomplete attention graph.");
        return Pack(keep.Concat(graph.Where(f => f.Id is not (1 or 5 or 13)))
            .Concat(tensors.Where(t => needed.Contains(t.Key)).Select(t => t.Value)));
    }

    private sealed class Node
    {
        internal readonly Field Source;
        internal readonly string Name, Op;
        internal readonly string[] Inputs, Outputs;

        internal Node(Field source)
        {
            Source = source;
            var fields = Parse(source.Data);
            Name = fields.FirstOrDefault(f => f.Id == 3).Data is { } name ? Encoding.UTF8.GetString(name) : "";
            Op = Text(fields, 4);
            string[] Strings(int id) => fields.Where(f => f.Id == id).Select(f => Encoding.UTF8.GetString(f.Data)).ToArray();
            Inputs = Strings(1);
            Outputs = Strings(2);
        }
    }

    private static Node Make(string name, string op, string output, string[] inputs, params Field[] extra) =>
        new(new Field(1, Pack(inputs.Select(s => Str(1, s)).Concat([Str(2, output), Str(3, name), Str(4, op)]).Concat(extra))));

    private static Field Attr(string name, long value) => new(5, Pack([Str(1, name), Int(3, value), Int(20, 2)]));
    private static Field Tensor(string name, long[] data) => new(5, Pack([Int(1, data.Length), Int(2, 7),
        Str(8, name), new Field(9, MemoryMarshal.AsBytes(data.AsSpan()).ToArray())]));

    // ONNX ModelProto / GraphProto / NodeProto / TensorProto. Only varints
    // and length-delimited fields occur at the levels edited in this export.
    // All other nested messages, including external data locations, are opaque.
    private readonly record struct Field(int Id, byte[] Data, long Value = 0, bool IsNumber = false);
    private static Field Str(int id, string text) => new(id, Encoding.UTF8.GetBytes(text));
    private static Field Int(int id, long value) => new(id, [], value, IsNumber: true);
    private static string Text(List<Field> fields, int id) => Encoding.UTF8.GetString(fields.Single(f => f.Id == id).Data);

    private static List<Field> Parse(byte[] data)
    {
        using var stream = new MemoryStream(data, false);
        using var input = new BinaryReader(stream);
        var fields = new List<Field>();
        while (stream.Position < stream.Length)
        {
            var tag = input.Read7BitEncodedInt();
            if (tag < 8) throw new InvalidDataException();
            if ((tag & 7) == 0)
                fields.Add(Int(tag >> 3, input.Read7BitEncodedInt64()));
            else
            {
                if ((tag & 7) != 2) throw new InvalidDataException("Unexpected ONNX field type.");
                var length = input.Read7BitEncodedInt();
                if (length < 0 || length > stream.Length - stream.Position) throw new InvalidDataException();
                fields.Add(new(tag >> 3, input.ReadBytes(length)));
            }
        }
        return fields;
    }

    private static byte[] Pack(IEnumerable<Field> fields)
    {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream);
        foreach (var field in fields)
        {
            output.Write7BitEncodedInt((field.Id << 3) | (field.IsNumber ? 0 : 2));
            if (field.IsNumber) output.Write7BitEncodedInt64(field.Value);
            else
            {
                output.Write7BitEncodedInt(field.Data.Length);
                output.Write(field.Data);
            }
        }
        return stream.ToArray();
    }
}
