using System.IO.Compression;
using System.Security.Cryptography;
using Nextoken.Llama;
using Nextoken.Readings;

namespace Nextoken.Setup;

/// <summary>動かすのに要るファイルの置き場所。</summary>
internal sealed record DataFiles(string Directory)
{
    public string Llama => Path.Combine(Directory, "llama");
    public string Model => Path.Combine(Directory, "model.gguf");
    public string Index => Path.Combine(Directory, "model.index");
    public string Downloads => Path.Combine(Directory, "downloads");
}

/// <summary>
/// llama.cpp・モデル・辞書を取ってきて、動かすのに要るファイルを作る。取ってくるものは版とハッシュを固定し、合わなければ止める。
/// </summary>
internal static class Installer
{
    private const string ModelUrl = "https://huggingface.co/llm-jp/llm-jp-3-440m/resolve/0bfbf24efdcc5e4c57327e9c52e8cd832637adc2/";
    private const string MozcUrl = "https://raw.githubusercontent.com/google/mozc/a069a88d4cb5c011de0f9aebb6c149a1c808d904/src/data/";

    private static readonly (string Name, string Sha256)[] ModelFiles =
    [
        ("config.json", "141b245479f544209323fe71a02eaa2c4d240cac5ef5ebc097d6068bf6be0d15"),
        ("tokenizer.json", "955dc1fa623fab38cc92a3f4ee172423ae6d73201c4207569bfdf5626bc733f0"),
        ("model.safetensors", "7aa49bb7535406e3d900f7d7e66b43f9cf00d740f2aa61fd57c0230900eb81bd"),
    ];

    private static readonly (string Name, string Sha256)[] MozcFiles =
    [
        ("dictionary_oss/dictionary00.txt", "9e07ce292932c4fff327ed8cb06274c09acca556bd8bdf7c7ef1f6173eae3b61"),
        ("dictionary_oss/dictionary01.txt", "836fd5fd8399510de0d8ef7b33be913cca6bbaee7b712cc8045fba03f4c75a89"),
        ("dictionary_oss/dictionary02.txt", "93943858d0cfd092b849a78def6901eaf228177e1ac5663544e865a3a1e45a9e"),
        ("dictionary_oss/dictionary03.txt", "cb9f1b0b4a7550d682d86244a021cd17e0b15366328819e69135b5f183a1a24b"),
        ("dictionary_oss/dictionary04.txt", "9fdc4e3948d03463de13ab5782adffbc11dd06e934cb80138c5920029cd3d2f6"),
        ("dictionary_oss/dictionary05.txt", "199e3b0f050b691823ae7ba943090d437f51af6436b27c5f3dc69cafa12000e4"),
        ("dictionary_oss/dictionary06.txt", "b95b14f7770ae2a824bc8e9fad8b03c1bc45c504f93a36554b8b56daa0368d2a"),
        ("dictionary_oss/dictionary07.txt", "7f53649b529d4c8c495d3a8dd9c4d489dfe7696080f7423107ff01331174be48"),
        ("dictionary_oss/dictionary08.txt", "50a31bb5fc1646721b00be371a5695dffab1292bda143e1e59cc70cbbdd8643f"),
        ("dictionary_oss/dictionary09.txt", "4e5fcd4cbfbf11395166a37b506f547fc54d20edc0884f5184ecd3fc705f0d9a"),
        ("dictionary_oss/id.def", "07a05a268c3783b7e02b36e4aa591555a2dd19a1f3c93891576740761c154f2d"),
        ("single_kanji/single_kanji.tsv", "bfa6a4be1319a144f770ba281dfc04091a05320e334357f949b293dc5f9c3d0c"),
    ];

    /// <param name="llamaDirectory">自分でビルドした llama.cpp を使うとき、その場所。null なら Windows 版を取ってくる。</param>
    public static async Task Run(DataFiles files, string? llamaDirectory)
    {
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        Directory.CreateDirectory(files.Downloads);
        if (llamaDirectory is not null) CopyLibraries(llamaDirectory, files.Llama);
        else if (!Directory.Exists(files.Llama)) await InstallLlama(http, files);
        Native.Load(files.Llama);

        foreach (var (name, sha256) in ModelFiles) await Download(http, ModelUrl + name, Path.Combine(files.Downloads, name), sha256);
        foreach (var (name, sha256) in MozcFiles) await Download(http, MozcUrl + name, Path.Combine(files.Downloads, "mozc", name), sha256);

        if (!File.Exists(files.Model))
        {
            Console.WriteLine("モデルを 4 bit に変換しています");
            var full = Path.Combine(files.Downloads, "model-f16.gguf");
            var quantized = files.Model + ".tmp";
            GgufConverter.Convert(Path.Combine(files.Downloads, "config.json"), Path.Combine(files.Downloads, "model.safetensors"), full);
            LanguageModel.Quantize(full, quantized, Environment.ProcessorCount);
            File.Move(quantized, files.Model);
            File.Delete(full);
        }
        Console.WriteLine("読みの索引を作っています");
        BuildIndex(files);
        Console.WriteLine($"できました: {files.Directory} ({files.Downloads} は消してもかまいません)");
    }

    public static void BuildIndex(DataFiles files)
    {
        int size;
        using (var config = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(files.Downloads, "config.json"))))
            size = config.RootElement.GetProperty("vocab_size").GetInt32();
        var index = IndexBuilder.Build(Path.Combine(files.Downloads, "tokenizer.json"), ReadingDictionary.Load(Path.Combine(files.Downloads, "mozc")), size);
        index.Save(files.Index + ".tmp");
        File.Move(files.Index + ".tmp", files.Index, overwrite: true);
        Console.WriteLine($"読み {index.EntryCount:N0} 件");
    }

    private static async Task InstallLlama(HttpClient http, DataFiles files)
    {
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            throw new PlatformNotSupportedException($"この OS 用の llama.cpp は用意していません。{Native.Build} をビルドして --llama で場所を指定してください (README)");
        var zip = Path.Combine(files.Downloads, "llama.zip");
        await Download(http, $"https://github.com/ggml-org/llama.cpp/releases/download/{Native.Build}/llama-{Native.Build}-bin-win-cpu-x64.zip", zip,
            "1b1234d208a8b851cc27cd3d96b850d1547a4e5cfc5cd75f0a9fdd1d4c5bea20");
        var extracted = Path.Combine(files.Downloads, "llama");
        ZipFile.ExtractToDirectory(zip, extracted, overwriteFiles: true);
        CopyLibraries(extracted, files.Llama);
    }

    /// <summary>推論に要るライブラリとライセンスだけを置く。</summary>
    private static void CopyLibraries(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var name = Path.GetFileName(file);
            var library = name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".so", StringComparison.Ordinal) || name.Contains(".so.") || name.EndsWith(".dylib", StringComparison.Ordinal);
            if (library && (name.Contains("ggml") || name is "llama.dll" || name.StartsWith("libllama.", StringComparison.Ordinal) || name.StartsWith("libomp", StringComparison.Ordinal)) || name.StartsWith("LICENSE", StringComparison.Ordinal))
                File.Copy(file, Path.Combine(to, name), overwrite: true);
        }
    }

    private static async Task Download(HttpClient http, string url, string path, string sha256)
    {
        if (File.Exists(path) && await Hash(path) == sha256) return;
        Console.WriteLine($"取得: {url}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var source = await http.GetStreamAsync(url))
        await using (var target = File.Create(path))
            await source.CopyToAsync(target);
        if (await Hash(path) is var actual && actual == sha256) return;
        File.Delete(path);
        throw new InvalidDataException($"ハッシュが合いません: {url} (期待 {sha256}、実際 {actual})");
    }

    private static async Task<string> Hash(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream));
    }
}
