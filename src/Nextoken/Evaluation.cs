using System.Diagnostics;
using System.Text.Json;

namespace Nextoken;

/// <summary>評価用の文章で予測し、選んだトークンと確率・かかった時間を JSON に書く。</summary>
internal static class Evaluation
{
    /// <param name="minConfidence">0 なら最後まで生成する (しきい値ごとの精度を測る)。実際の速さを測るときは、使う値にする。</param>
    /// <param name="cases">[{ prev: [前の文], cur: 打っている文の確定済みの所, read: 次の文節の読み }]。</param>
    public static void Run(Predictor predictor, string cases, string output, int sentences, int skip, float minConfidence)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(cases));
        using var stream = File.Create(output);
        using var w = new Utf8JsonWriter(stream);
        var first = new List<double>();
        var next = new List<double>();
        w.WriteStartArray();
        var number = 0;
        foreach (var x in json.RootElement.EnumerateArray())
        {
            if (number++ % skip != 0) continue;
            var previous = x.GetProperty("prev").EnumerateArray().Select(s => s.GetString()!).TakeLast(sentences)
                .Select(s => "。、！？!?\n」』）)".Contains(s[^1]) ? s : s + "。");
            var context = string.Concat(previous) + x.GetProperty("cur").GetString();
            var reading = x.GetProperty("read").GetString()!;
            w.WriteStartObject();
            w.WriteStartObject("res");
            for (var n = 1; n <= 3 && n < reading.Length; n++)
            {
                var started = Stopwatch.GetTimestamp();
                var tokens = predictor.Trace(context, reading[..n], new(MinConfidence: minConfidence));
                (n == 1 ? first : next).Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                w.WriteStartArray(n.ToString());
                foreach (var (text, _, probability) in tokens)
                {
                    w.WriteStartArray();
                    w.WriteStringValue(text);
                    w.WriteNumberValue(Math.Round(probability, 4));
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        Report("文章が変わった直後", first);
        Report("続けて打ったとき  ", next);
    }

    /// <param name="cases">[{ ctx, read, phrases: [語句] }]。</param>
    public static void Phrases(Predictor predictor, string cases, string output)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(cases));
        using var stream = File.Create(output);
        using var w = new Utf8JsonWriter(stream);
        var (search, fit) = (new List<double>(), new List<double>());
        w.WriteStartArray();
        foreach (var x in json.RootElement.EnumerateArray())
        {
            var reading = x.GetProperty("read").GetString()!;
            predictor.Predict(x.GetProperty("ctx").GetString()!, "", new());
            var started = Stopwatch.GetTimestamp();
            var lm = predictor.Trace(x.GetProperty("ctx").GetString()!, reading, new(MinConfidence: 0.2f));
            search.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            started = Stopwatch.GetTimestamp();
            var fits = predictor.Fit([.. x.GetProperty("phrases").EnumerateArray().Select(p => p.GetString()!).Take(Predictor.MaxPhrases)], reading);
            fit.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            w.WriteStartObject();
            w.WriteStartArray("lm");
            foreach (var p in lm)
            {
                w.WriteStartArray();
                w.WriteStringValue(p.Text);
                w.WriteNumberValue(Math.Round(p.Confidence, 4));
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteStartArray("fit");
            foreach (var f in fits)
            {
                w.WriteStartArray();
                w.WriteNumberValue(Math.Round(f.Constrained, 3));
                w.WriteNumberValue(Math.Round(f.Free, 3));
                w.WriteNumberValue(f.ConstrainedTokens);
                w.WriteNumberValue(f.FreeTokens);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        Report("探す", search);
        Report("語句", fit);
    }

    private static void Report(string name, List<double> times)
    {
        if (times.Count == 0) return;
        times.Sort();
        Console.WriteLine($"{name}: 中央値 {times[times.Count / 2]:F0} ms、95% {times[(int)(times.Count * .95)]:F0} ms ({times.Count} 回)");
    }
}
