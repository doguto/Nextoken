using System.Diagnostics;
using Nextoken;
using Nextoken.Llama;
using Nextoken.Readings;
using Nextoken.Setup;

const string Usage = """
    使い方: nextoken <コマンド> [--data フォルダー] [--threads 数]

      setup [--llama フォルダー]      llama.cpp・モデル・辞書を用意する
      index                           読みの索引だけを作り直す
      serve [--history ファイル]      標準入出力で依頼を受ける (IME から起動する)
      predict <前の文章> <読み>       1 回だけ予測する
      eval <cases.json> <out.json>    評価用の文章で予測する [--sentences 3] [--skip 1] [--confidence 0]
    """;

var options = new Dictionary<string, string>();
var words = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length) options[args[i][2..]] = args[++i];
    else words.Add(args[i]);
}
Console.OutputEncoding = new System.Text.UTF8Encoding(false);
var files = new DataFiles(Path.GetFullPath(options.GetValueOrDefault("data") ?? Path.Combine(AppContext.BaseDirectory, "data")));

try
{
    switch (words)
    {
        case ["setup"]:
            await Installer.Run(files, options.GetValueOrDefault("llama"));
            return 0;
        case ["index"]:
            Installer.BuildIndex(files);
            return 0;
        case ["serve"]:
            // 打つ操作より優先しない
            using (var self = Process.GetCurrentProcess()) self.PriorityClass = ProcessPriorityClass.BelowNormal;
            using (var model = Open()) new Server(new(model, TokenIndex.Load(files.Index), options.TryGetValue("history", out var history) ? new(history) : null)).Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
            return 0;
        case ["predict", var context, var reading]:
            using (var model = Open())
            {
                var predictor = new Predictor(model, TokenIndex.Load(files.Index));
                predictor.Predict(context, "", new());
                var started = Stopwatch.GetTimestamp();
                foreach (var p in predictor.Predict(context, reading, new(Count: Predictor.MaxCount, MinConfidence: 0, MinSaving: 0))!)
                    Console.WriteLine($"{p.Confidence,5:P0}  {p.Text}  ({p.Reading})");
                foreach (var p in predictor.Predict(context, reading, new())!) Console.WriteLine($"表示: {p.Text}");
                Console.WriteLine($"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            }
            return 0;
        case ["phrases", var phraseCases, var phraseOutput]:
            using (var model = Open()) Evaluation.Phrases(new(model, TokenIndex.Load(files.Index)), phraseCases, phraseOutput);
            return 0;
        case ["eval", var cases, var output]:
            using (var model = Open())
                Evaluation.Run(new(model, TokenIndex.Load(files.Index)), cases, output, int.Parse(options.GetValueOrDefault("sentences") ?? "3"), int.Parse(options.GetValueOrDefault("skip") ?? "1"),
                    float.Parse(options.GetValueOrDefault("confidence") ?? "0"));
            return 0;
        default:
            Console.Error.WriteLine(Usage);
            return 2;
    }
}
catch (Exception ex) when (ex is IOException or InvalidOperationException or PlatformNotSupportedException or HttpRequestException or InvalidDataException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

LanguageModel Open()
{
    Native.Load(files.Llama);
    // 全部のコアを使うと、入力先のアプリが引っかかる
    var threads = options.TryGetValue("threads", out var t) ? int.Parse(t) : Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
    return new(files.Model, contextSize: 1024, sequences: Continuations.Sequences, threads);
}
