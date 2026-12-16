using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;

namespace Nextoken.Setup;

/// <summary>
/// Hugging Face の Llama 形式のモデル (config.json と model.safetensors、bfloat16) を、llama.cpp の GGUF (16 bit) にする。
/// 語彙は <see cref="Readings.TokenIndex"/> が持つので、GGUF には入れない。
/// </summary>
internal static class GgufConverter
{
    private const int Alignment = 32;
    private const int TypeF32 = 0, TypeF16 = 1;

    private sealed record Tensor(string Name, long[] Shape, long Offset, long Length, int Heads)
    {
        public long Count => Shape.Aggregate(1L, (a, b) => a * b);

        // 1 次元 (正規化の係数) は 32 bit のまま
        public int Type => Shape.Length > 1 ? TypeF16 : TypeF32;

        public long Bytes => Count * (Type == TypeF16 ? 2 : 4);
    }

    public static void Convert(string configPath, string safetensorsPath, string output)
    {
        using var config = JsonDocument.Parse(File.ReadAllBytes(configPath));
        var c = config.RootElement;
        if (c.GetProperty("model_type").GetString() != "llama") throw new InvalidDataException("Llama 形式のモデルではありません");
        int Int(string name) => c.GetProperty(name).GetInt32();
        var (layers, heads, width) = (Int("num_hidden_layers"), Int("num_attention_heads"), Int("hidden_size"));
        var kvHeads = c.TryGetProperty("num_key_value_heads", out var kv) && kv.ValueKind == JsonValueKind.Number ? kv.GetInt32() : heads;

        using var file = MemoryMappedFile.CreateFromFile(safetensorsPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using var view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        var headerLength = view.ReadInt64(0);
        var headerBytes = new byte[headerLength];
        view.ReadArray(8, headerBytes, 0, headerBytes.Length);
        using var header = JsonDocument.Parse(headerBytes);
        Tensor Find(string name, string source, int splitHeads = 0)
        {
            var t = header.RootElement.GetProperty(source);
            if (t.GetProperty("dtype").GetString() != "BF16") throw new InvalidDataException($"{source} が bfloat16 ではありません");
            var range = t.GetProperty("data_offsets");
            var start = range[0].GetInt64();
            return new(name, [.. t.GetProperty("shape").EnumerateArray().Select(x => x.GetInt64())], 8 + headerLength + start, range[1].GetInt64() - start, splitHeads);
        }

        var tied = !header.RootElement.TryGetProperty("lm_head.weight", out _);
        List<Tensor> tensors =
        [
            Find("token_embd.weight", "model.embed_tokens.weight"),
            Find("output_norm.weight", "model.norm.weight"),
            Find("output.weight", tied ? "model.embed_tokens.weight" : "lm_head.weight"),
        ];
        for (var i = 0; i < layers; i++)
        {
            var (to, from) = ($"blk.{i}.", $"model.layers.{i}.");
            tensors.AddRange(
            [
                Find(to + "attn_q.weight", from + "self_attn.q_proj.weight", heads),
                Find(to + "attn_k.weight", from + "self_attn.k_proj.weight", kvHeads),
                Find(to + "attn_v.weight", from + "self_attn.v_proj.weight"),
                Find(to + "attn_output.weight", from + "self_attn.o_proj.weight"),
                Find(to + "ffn_gate.weight", from + "mlp.gate_proj.weight"),
                Find(to + "ffn_up.weight", from + "mlp.up_proj.weight"),
                Find(to + "ffn_down.weight", from + "mlp.down_proj.weight"),
                Find(to + "attn_norm.weight", from + "input_layernorm.weight"),
                Find(to + "ffn_norm.weight", from + "post_attention_layernorm.weight"),
            ]);
        }

        using var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        using var w = new BinaryWriter(stream, Encoding.UTF8);
        void Text(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            w.Write((long)b.Length);
            w.Write(b);
        }
        var metadata = 0;
        var body = new List<Action>();
        void String(string key, string value) => Meta(key, 8, () => Text(value));
        void UInt(string key, int value) => Meta(key, 4, () => w.Write(value));
        void Float(string key, float value) => Meta(key, 6, () => w.Write(value));
        void Meta(string key, int type, Action value)
        {
            metadata++;
            body.Add(() =>
            {
                Text(key);
                w.Write(type);
                value();
            });
        }
        String("general.architecture", "llama");
        UInt("llama.context_length", Int("max_position_embeddings"));
        UInt("llama.embedding_length", width);
        UInt("llama.block_count", layers);
        UInt("llama.feed_forward_length", Int("intermediate_size"));
        UInt("llama.attention.head_count", heads);
        UInt("llama.attention.head_count_kv", kvHeads);
        Float("llama.attention.layer_norm_rms_epsilon", c.GetProperty("rms_norm_eps").GetSingle());
        UInt("llama.rope.dimension_count", width / heads);
        Float("llama.rope.freq_base", c.GetProperty("rope_theta").GetSingle());
        UInt("llama.vocab_size", Int("vocab_size"));
        String("tokenizer.ggml.model", "no_vocab");

        w.Write("GGUF"u8);
        w.Write(3);
        w.Write((long)tensors.Count);
        w.Write((long)metadata);
        foreach (var write in body) write();
        long offset = 0;
        foreach (var t in tensors)
        {
            Text(t.Name);
            w.Write(t.Shape.Length);
            // GGUF は内側の次元から書く
            foreach (var n in t.Shape.Reverse()) w.Write(n);
            w.Write(t.Type);
            w.Write(offset);
            offset = Align(offset + t.Bytes);
        }
        Pad(w, stream);
        foreach (var t in tensors)
        {
            Write(w, view, t);
            Pad(w, stream);
        }
    }

    private static long Align(long n) => (n + Alignment - 1) / Alignment * Alignment;

    private static void Pad(BinaryWriter w, FileStream stream)
    {
        w.Flush();
        w.Write(new byte[Align(stream.Position) - stream.Position]);
    }

    private static void Write(BinaryWriter w, MemoryMappedViewAccessor view, Tensor t)
    {
        var rows = t.Shape.Length > 1 ? t.Shape[0] : 1;
        var columns = (int)(t.Count / rows);
        var source = new ushort[columns];
        var row = new byte[columns * (t.Type == TypeF16 ? 2 : 4)];
        for (long i = 0; i < rows; i++)
        {
            // 回転位置埋め込みの成分の並びが、Hugging Face (前半・後半) と llama.cpp (交互) で違う
            var from = i;
            if (t.Heads > 0)
            {
                var size = rows / t.Heads;
                var (head, inner) = (i / size, i % size);
                from = head * size + inner % 2 * (size / 2) + inner / 2;
            }
            view.ReadArray(t.Offset + from * columns * 2, source, 0, columns);
            for (var j = 0; j < columns; j++)
            {
                var value = BitConverter.UInt32BitsToSingle((uint)source[j] << 16);
                if (t.Type == TypeF16) BitConverter.TryWriteBytes(row.AsSpan(j * 2), (Half)value);
                else BitConverter.TryWriteBytes(row.AsSpan(j * 4), value);
            }
            w.Write(row);
        }
    }
}
