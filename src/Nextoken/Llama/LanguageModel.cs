using System.Runtime.InteropServices;

namespace Nextoken.Llama;

/// <summary>バッチに入れる 1 トークン。Output があれば、そのトークンの次の確率 (正規化していない対数) を入れる。</summary>
internal readonly record struct Feed(int Token, int Position, int Sequence, float[]? Output);

/// <summary>GGUF のモデルと、その KV キャッシュ。1 つのスレッドから使う。</summary>
internal sealed unsafe class LanguageModel : IDisposable
{
    /// <summary>1 回に流すトークン数。入力途中の追加は数十トークンなので、計算用のメモリが小さくて済む値にする。</summary>
    private const int BatchSize = 128;

    private readonly nint _model, _context, _memory;
    private readonly Native.Batch _batch;

    public LanguageModel(string path, int contextSize, int sequences, int threads)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"モデルがありません: {path}");
        var mp = Native.llama_model_default_params();
        mp.GpuLayers = 0;
        // 計算用に重みを並べ替えて持つので、ファイルの写し (mmap) を残すとメモリが二重に要る
        mp.LoadMode = Native.LoadModeNone;
        _model = Native.llama_model_load_from_file(path, mp);
        if (_model == 0) throw new InvalidDataException($"モデルを読めません: {path}");
        var cp = Native.llama_context_default_params();
        cp.Ctx = (uint)contextSize;
        cp.Batch = cp.Ubatch = BatchSize;
        cp.SeqMax = (uint)sequences;
        // 1 回に確率を取り出す数。系列の数より少なくはできない
        cp.OutputsMax = (uint)sequences;
        cp.Threads = cp.ThreadsBatch = threads;
        // 系列 (候補) ごとに前の文章を複製せず、共有する
        cp.KvUnified = 1;
        _context = Native.llama_init_from_model(_model, cp);
        if (_context == 0) throw new InvalidOperationException("モデルの作業領域を作れません");
        _memory = Native.llama_get_memory(_context);
        _batch = Native.llama_batch_init(BatchSize, 0, 1);
        VocabularySize = Native.llama_vocab_n_tokens(Native.llama_model_get_vocab(_model));
        ContextSize = contextSize;
    }

    public int VocabularySize { get; }

    public int ContextSize { get; }

    public void Decode(ReadOnlySpan<Feed> feeds)
    {
        while (!feeds.IsEmpty)
        {
            var part = feeds[..Math.Min(BatchSize, feeds.Length)];
            feeds = feeds[part.Length..];
            var batch = _batch;
            batch.Count = part.Length;
            for (var i = 0; i < part.Length; i++)
            {
                batch.Token[i] = part[i].Token;
                batch.Pos[i] = part[i].Position;
                batch.SeqCount[i] = 1;
                batch.SeqId[i][0] = part[i].Sequence;
                batch.Logits[i] = part[i].Output is null ? (byte)0 : (byte)1;
            }
            var result = Native.llama_decode(_context, batch);
            if (result != 0) throw new InvalidOperationException($"モデルの計算に失敗しました ({result})");
            for (var i = 0; i < part.Length; i++)
                if (part[i].Output is { } output) new ReadOnlySpan<float>(Native.llama_get_logits_ith(_context, i), VocabularySize).CopyTo(output);
        }
    }

    /// <summary>系列 from の、end より前 (-1 なら全部) を系列 to にする。計算した中身は共有する。</summary>
    public void Fork(int from, int to, int end = -1)
    {
        Remove(to, 0);
        Native.llama_memory_seq_cp(_memory, from, to, -1, end);
    }

    public void Remove(int sequence, int fromPosition) => Native.llama_memory_seq_rm(_memory, sequence, fromPosition, -1);

    public void Clear() => Native.llama_memory_clear(_memory, 0);

    public void Dispose()
    {
        Native.llama_batch_free(_batch);
        Native.llama_free(_context);
        Native.llama_model_free(_model);
    }

    /// <summary>16 bit のモデルを 4 bit (Q4_K_M) に縮める。</summary>
    public static void Quantize(string input, string output, int threads)
    {
        var p = Native.llama_model_quantize_default_params();
        p.Threads = threads;
        p.Ftype = Native.FtypeQ4KM;
        if (Native.llama_model_quantize(input, output, &p) != 0) throw new InvalidDataException($"モデルを縮められません: {input}");
    }
}
