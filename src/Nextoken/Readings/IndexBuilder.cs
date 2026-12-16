using System.Text.Json;

namespace Nextoken.Readings;

/// <summary>モデルの tokenizer.json と Mozc の辞書から、読みの索引を作る。</summary>
internal static class IndexBuilder
{
    /// <summary>トークンをまたぐ語 (今日 = 今 + 日) を入れるコストの上限。これより珍しい語は索引を大きくするだけで、予測に出ない。</summary>
    private const int MaxWordCost = 8000;

    /// <summary>Mozc のコストを確率の対数にする割り算。Mozc は -500 * log(確率) だが、単独の語のコストは文の中での読みの偏りより極端なので弱める。</summary>
    private const float CostScale = 1000;
    /// <summary>トークンをまたぐ語の重み。続きの漢字まで当たる見込みが低いので、1 トークンで作れる語を優先する。</summary>
    private const float SplitWordWeight = -2;

    public static TokenIndex Build(string tokenizerJson, ReadingDictionary dictionary, int vocabularySize)
    {
        var (pieces, scores) = ReadVocabulary(tokenizerJson, vocabularySize);
        var entries = new List<TokenIndex.Entry>();
        var reading = new string?[pieces.Length];
        var tokens = new Dictionary<string, int>();
        for (var i = 0; i < pieces.Length; i++)
        {
            if (TokenIndex.TextOf(pieces, i) is not { } text) continue;
            tokens.TryAdd(text, i);
            var readings = dictionary.Of(text);
            if (readings.Count > 0)
            {
                var total = readings.Sum(r => Math.Exp((readings[0].Cost - r.Cost) / CostScale));
                foreach (var r in readings) entries.Add(new(r.Text, i, "", (float)((readings[0].Cost - r.Cost) / CostScale - Math.Log(total))));
            }
            if (readings.Count > 0) reading[i] = readings[0].Text;
        }
        foreach (var (word, readings) in dictionary.Words)
        {
            if (word.Length < 2 || tokens.ContainsKey(word)) continue;
            // 最初のトークンになる、一番長い先頭
            var length = Math.Min(3, word.Length - 1);
            while (length > 0 && !tokens.ContainsKey(word[..length])) length--;
            if (length == 0) continue;
            List<Reading>? own = null;
            foreach (var r in readings)
            {
                if (r.Cost > MaxWordCost) break;
                own ??= dictionary.Of(word[..length]);
                // 先頭のトークンだけの読みで始まるなら、普通につなげて作れる
                if (own.Any(o => r.Text.StartsWith(o.Text, StringComparison.Ordinal))) continue;
                entries.Add(new(r.Text, tokens[word[..length]], word[length..], SplitWordWeight));
            }
        }
        return new(pieces, scores, reading, [.. entries]);
    }

    private static (string[] Pieces, float[] Scores) ReadVocabulary(string path, int size)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        var model = json.RootElement.GetProperty("model");
        if (model.GetProperty("type").GetString() != "Unigram") throw new InvalidDataException($"Unigram のトークナイザーではありません: {path}");
        var vocab = model.GetProperty("vocab");
        if (vocab.GetArrayLength() > size) throw new InvalidDataException($"トークナイザーの語彙がモデルより多いです: {path}");
        // モデルの語彙は 8 の倍数などに切り上げてあり、余りは使わない
        var pieces = new string[size];
        Array.Fill(pieces, "");
        var scores = new float[size];
        var i = 0;
        foreach (var item in vocab.EnumerateArray())
        {
            pieces[i] = item[0].GetString()!;
            scores[i++] = item[1].GetSingle();
        }
        return (pieces, scores);
    }
}
