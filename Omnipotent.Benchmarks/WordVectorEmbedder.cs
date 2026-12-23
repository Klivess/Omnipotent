using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.Omniscience.Replica;

namespace Omnipotent.Benchmarks;

/// <summary>An embed queue whose model is a small table, a chosen vector per word, so the vector leg runs without
/// the 90 MB download. Also compiled into Omnipotent.Tests.</summary>
internal static class WordVectorEmbedder
{
    /// <summary>A one-word query embeds to that word's vector over 3 (its two marker tokens count as zeros), scaled to
    /// length one.</summary>
    public static RagEmbedQueue Create(KliveRAGDb db, string directory, IReadOnlyList<(string Word, float[] Vector)> words)
    {
        string[] markers = ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]"];
        string vocab = Path.Combine(directory, "words.vocab.txt");
        File.WriteAllText(vocab, string.Join("\n", markers.Concat(words.Select(w => w.Word))) + "\n");

        const int dims = ReplicaEmbedder.EmbeddingDim;
        var rows = new float[(markers.Length + words.Count) * dims];
        for (int i = 0; i < words.Count; i++) words[i].Vector.CopyTo(rows, (markers.Length + i) * dims);

        var queue = new RagEmbedQueue(db, new HttpClient(), _ => { });
        object embedder = Field(typeof(RagEmbedQueue), "embedder").GetValue(queue)!;
        Field(typeof(ReplicaEmbedder), "tokenizer").SetValue(embedder, BertTokenizer.Create(vocab, new BertOptions
        {
            LowerCaseBeforeTokenization = true,
            ApplyBasicTokenization = true,
        }));
        Field(typeof(ReplicaEmbedder), "session").SetValue(embedder, new InferenceSession(Model(rows, dims)));
        return queue;
    }

    private static FieldInfo Field(Type type, string name)
        => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new MissingFieldException(type.Name, name);

    /// <summary>The ONNX file of last_hidden_state = rows[input_ids], written as protobuf by hand.</summary>
    private static byte[] Model(float[] rows, int dims)
    {
        byte[] node = Join(Text(1, "rows"), Text(1, "input_ids"), Text(2, "last_hidden_state"), Text(4, "Gather"));
        byte[] table = Join(Number(1, rows.Length / dims), Number(1, dims), Number(2, 1), Text(8, "rows"),
            Bytes(9, MemoryMarshal.AsBytes(rows.AsSpan()).ToArray()));
        byte[] graph = Join(Bytes(1, node), Text(2, "words"), Bytes(5, table),
            Bytes(11, Tensor("input_ids", 7)), Bytes(11, Tensor("attention_mask", 7)), Bytes(11, Tensor("token_type_ids", 7)),
            Bytes(12, Tensor("last_hidden_state", 1, Bytes(1, Number(1, dims)))));
        return Join(Number(1, 8), Bytes(7, graph), Bytes(8, Number(2, 13)));
    }

    private static byte[] Tensor(string name, int type, params byte[][] extraDims)
    {
        byte[] shape = Join([Bytes(1, Text(2, "batch")), Bytes(1, Text(2, "tokens")), .. extraDims]);
        return Join(Text(1, name), Bytes(2, Bytes(1, Join(Number(1, type), Bytes(2, shape)))));
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));
    private static byte[] Bytes(int field, byte[] value) => Join(Varint(field << 3 | 2), Varint(value.Length), value);
    private static byte[] Number(int field, long value) => Join(Varint(field << 3), Varint(value));

    private static byte[] Varint(long value)
    {
        var bytes = new List<byte>();
        for (; value > 127; value >>= 7) bytes.Add((byte)(value & 127 | 128));
        bytes.Add((byte)value);
        return bytes.ToArray();
    }
}
