using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: DisableRuntimeMarshalling]

namespace Nextoken.Llama;

/// <summary>
/// llama.cpp b11719 の C API のうち、使う関数だけ。構造体の並びは版で変わるので、版を上げるときは llama.h と見比べて直す。
/// 並びが合わないまま動かないように、<see cref="Load"/> で既定値を確かめる。
/// </summary>
internal static unsafe partial class Native
{
    public const string Build = "b11719";
    private const string Lib = "llama";
    private const string Ggml = "ggml";

    [StructLayout(LayoutKind.Sequential)]
    public struct ModelParams
    {
        public nint Devices, TensorBuftOverrides;
        public int GpuLayers, SplitMode, LoadMode, LazyMode, MainGpu;
        public nint TensorSplit, Progress, ProgressData, KvOverrides;
        public byte VocabOnly, CheckTensors, UseExtraBufts, NoHost, NoAlloc, LoadMtp;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ContextParams
    {
        public uint Ctx, Batch, Ubatch, SeqMax, RsSeq, OutputsMax, OutputsMaxPerSeq;
        public int Threads, ThreadsBatch;
        public int CtxType, RopeScalingType, PoolingType, AttentionType, FlashAttnType;
        public float RopeFreqBase, RopeFreqScale, YarnExt, YarnAttn, YarnBetaFast, YarnBetaSlow;
        public uint YarnOrigCtx;
        public float DefragThold;
        public nint CbEval, CbEvalData;
        public int TypeK, TypeV;
        public nuint MoeCacheSize;
        public nint Abort, AbortData;
        public byte Embeddings, OffloadKqv, NoPerf, OpOffload, SwaFull, KvUnified;
        public nint Samplers;
        public nuint SamplerCount;
        public nint CtxOther;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Batch
    {
        public int Count;
        public int* Token;
        public float* Embd;
        public int* Pos;
        public int* SeqCount;
        public int** SeqId;
        public byte* Logits;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct QuantizeParams
    {
        public int Threads, Ftype, OutputType, EmbeddingType;
        public byte AllowRequantize, QuantizeOutput, OnlyCopy, Pure, KeepSplit, DryRun;
        public nint Imatrix, KvOverrides, TtOverrides, PruneLayers;
        public nuint MaxBufSize;
    }

    public const int FtypeQ4KM = 15;
    public const int LoadModeNone = 0;

    [LibraryImport(Lib)] public static partial void llama_backend_init();
    [LibraryImport(Lib)] public static partial void llama_log_set(delegate* unmanaged[Cdecl]<int, byte*, void*, void> callback, void* data);
    [LibraryImport(Lib)] public static partial ModelParams llama_model_default_params();
    [LibraryImport(Lib)] public static partial ContextParams llama_context_default_params();
    [LibraryImport(Lib)] public static partial QuantizeParams llama_model_quantize_default_params();
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial nint llama_model_load_from_file(string path, ModelParams p);
    [LibraryImport(Lib)] public static partial void llama_model_free(nint model);
    [LibraryImport(Lib)] public static partial nint llama_model_get_vocab(nint model);
    [LibraryImport(Lib)] public static partial int llama_vocab_n_tokens(nint vocab);
    [LibraryImport(Lib)] public static partial nint llama_init_from_model(nint model, ContextParams p);
    [LibraryImport(Lib)] public static partial void llama_free(nint ctx);
    [LibraryImport(Lib)] public static partial nint llama_get_memory(nint ctx);
    [LibraryImport(Lib)] public static partial void llama_memory_clear(nint mem, byte data);
    [LibraryImport(Lib)] public static partial byte llama_memory_seq_rm(nint mem, int seq, int p0, int p1);
    [LibraryImport(Lib)] public static partial void llama_memory_seq_cp(nint mem, int from, int to, int p0, int p1);
    [LibraryImport(Lib)] public static partial Batch llama_batch_init(int tokens, int embd, int seqMax);
    [LibraryImport(Lib)] public static partial void llama_batch_free(Batch batch);
    [LibraryImport(Lib)] public static partial int llama_decode(nint ctx, Batch batch);
    [LibraryImport(Lib)] public static partial float* llama_get_logits_ith(nint ctx, int i);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial uint llama_model_quantize(string input, string output, QuantizeParams* p);
    [LibraryImport(Ggml, StringMarshalling = StringMarshalling.Utf8)] private static partial void ggml_backend_load_all_from_path(string directory);

    private static readonly Dictionary<string, nint> Loaded = [];

    /// <summary>directory の llama.cpp を読み込む。プロセスで 1 回だけ呼ぶ。</summary>
    public static void Load(string directory)
    {
        directory = Path.GetFullPath(directory);
        // 依存する順に絶対パスで読む。PATH にある別の版を拾わない
        foreach (var name in new[] { "ggml-base", Ggml, Lib })
        {
            var file = Path.Combine(directory, OperatingSystem.IsWindows() ? name + ".dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so");
            if (!File.Exists(file)) throw new FileNotFoundException($"llama.cpp ({Build}) がありません: {file}");
            Loaded[name] = NativeLibrary.Load(file);
        }
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) => Loaded.GetValueOrDefault(name));
        llama_log_set(&Log, null);
        // CPU の命令 (AVX2・AVX512 など) に合う ggml-cpu-* を選ばせる
        ggml_backend_load_all_from_path(directory);
        llama_backend_init();

        var m = llama_model_default_params();
        var c = llama_context_default_params();
        var q = llama_model_quantize_default_params();
        if (m is not { VocabOnly: 0, UseExtraBufts: 1, MainGpu: 0 } || c is not { Ctx: 512, Batch: 2048, Ubatch: 512, YarnBetaFast: -1, DefragThold: -1, TypeK: 1, TypeV: 1, OffloadKqv: 1, OpOffload: 1, SwaFull: 1, KvUnified: 0, CtxOther: 0 } || q is not { QuantizeOutput: 1, DryRun: 0 })
            throw new InvalidOperationException($"llama.cpp の版が違います。{Build} を使ってください: {directory}");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Log(int level, byte* text, void* data)
    {
        // 4 = GGML_LOG_LEVEL_ERROR。標準出力は応答に使うので、標準エラーに出す
        if (level == 4) Console.Error.Write(Marshal.PtrToStringUTF8((nint)text));
    }
}
