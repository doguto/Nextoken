using System.Runtime.InteropServices;

namespace Nextoken.Readings;

/// <summary>読みと、その珍しさ (Mozc のコスト。小さいほどよく使う)。</summary>
internal readonly record struct Reading(string Text, int Cost);

/// <summary>
/// 表記 → ありうる読み。Mozc の辞書から作る (索引を作るときだけ使い、常駐中は持たない)。
/// モデルのトークンは語の途中で切れるので、活用語の漢字だけの読み (伺い/うかがい → 伺/うかが) も作る。
/// </summary>
internal sealed class ReadingDictionary
{
    /// <summary>1 つの表記について、一番よく使う読みからこれ以上離れた読みは捨てる (人名だけの読みなど)。</summary>
    private const int Spread = 5000;
    /// <summary>語をつなぐたびに足すコスト。つないだ読みより、辞書にある読みを優先する。</summary>
    private const int JoinCost = 1500;
    private const int MaxReadings = 8;
    private const int MaxPiece = 8;

    private readonly Dictionary<string, List<Reading>> _readings = [];

    public IEnumerable<KeyValuePair<string, List<Reading>>> Words => _readings;

    /// <param name="directory">Mozc の src/data (dictionary_oss/ と single_kanji/ がある)。</param>
    public static ReadingDictionary Load(string directory)
    {
        var d = new ReadingDictionary();
        var properNouns = File.ReadLines(Path.Combine(directory, "dictionary_oss", "id.def")).Where(x => x.Contains("固有名詞", StringComparison.Ordinal)).Select(x => x[..x.IndexOf(' ')]).ToHashSet();
        var names = new List<(string Surface, string Reading, int Cost)>();
        for (var i = 0; i < 10; i++)
            foreach (var line in File.ReadLines(Path.Combine(directory, "dictionary_oss", $"dictionary0{i}.txt")))
            {
                // 読み・左 ID・右 ID・コスト・表記
                var f = line.Split('\t');
                if (f.Length < 5) continue;
                if (properNouns.Contains(f[1])) names.Add((f[4], f[0], int.Parse(f[3])));
                else d.Add(f[4], f[0], int.Parse(f[3]));
            }
        foreach (var line in File.ReadLines(Path.Combine(directory, "single_kanji", "single_kanji.tsv")))
        {
            if (line.StartsWith('#') || line.Split('\t') is not [var reading, var kanji, ..]) continue;
            // 漢字 1 文字の読みの一覧にはコストが無い。辞書にある読みより後ろにする
            foreach (var c in kanji) if (Kana.IsKanji(c)) d.Add(c.ToString(), reading, 9000);
        }
        // 人名・地名だけの読み (明日 = ぬくい、大 = ひろし) は、普通の語と同じ表記なら入れない
        var words = d._readings.Keys.ToHashSet();
        foreach (var (surface, reading, cost) in names) if (!words.Contains(surface)) d.Add(surface, reading, cost);
        foreach (var list in d._readings.Values) Trim(list);
        return d;
    }

    internal void Add(string surface, string reading, int cost)
    {
        if (surface.Length == 0 || !surface.All(Kana.IsJapanese) || !reading.All(Kana.IsHiragana)) return;
        Put(surface, reading, cost);
        // 語尾のかなを外した漢字の読み。外した先がかなだけになるまで 1 文字ずつ
        for (int s = surface.Length - 1, r = reading.Length - 1; s > 0 && r > 0 && Kana.IsKana(surface[s]) && Kana.ToHiragana(surface[s]) == reading[r]; s--, r--)
            if (surface.AsSpan(0, s).ContainsAnyInRange('㐀', '鿿')) Put(surface[..s], reading[..r], cost + 500);
    }

    private void Put(string surface, string reading, int cost)
    {
        ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_readings, surface, out _);
        list ??= new(1);
        var at = list.FindIndex(x => x.Text == reading);
        if (at < 0) list.Add(new(reading, cost));
        else if (cost < list[at].Cost) list[at] = new(reading, cost);
    }

    private static void Trim(List<Reading> list)
    {
        list.Sort((a, b) => a.Cost != b.Cost ? a.Cost.CompareTo(b.Cost) : string.CompareOrdinal(a.Text, b.Text));
        var keep = list.FindIndex(x => x.Cost > list[0].Cost + Spread);
        if (keep < 0) keep = list.Count;
        if (keep < list.Count) list.RemoveRange(keep, list.Count - keep);
    }

    /// <summary>text のありうる読み (よく使う順)。日本語だけの文字列でなければ空。</summary>
    public List<Reading> Of(string text)
    {
        if (text.Length == 0 || !text.All(Kana.IsJapanese)) return [];
        // best[i] = text の先頭 i 文字の読み
        var best = new List<Reading>[text.Length + 1];
        best[0] = [new("", 0)];
        for (var end = 1; end <= text.Length; end++)
        {
            var found = new Dictionary<string, int>();
            for (var start = Math.Max(0, end - MaxPiece); start < end; start++)
            {
                if (best[start].Count == 0) continue;
                var piece = text[start..end];
                var readings = _readings.GetValueOrDefault(piece) ?? [];
                // 先頭から丸ごと辞書にある語は、その読みだけにする (明日 を 明 + 日 で あかひ と読まない)
                if (start == 0 && piece.Length > 1 && readings.Count > 0)
                {
                    found.Clear();
                    foreach (var r in readings) found[r.Text] = r.Cost;
                    break;
                }
                // かな 1 文字はそのまま読む。かなの語は辞書でコストが付くので、後に続くかなは安くする
                if (piece.Length == 1 && Kana.IsKana(piece[0])) readings = [new(Kana.ToHiragana(piece), start == 0 ? 3000 : 0), .. readings];
                foreach (var left in best[start])
                    foreach (var right in readings)
                    {
                        var reading = left.Text + right.Text;
                        var cost = left.Cost + right.Cost + (start == 0 || right.Cost == 0 ? 0 : JoinCost);
                        if (!found.TryGetValue(reading, out var old) || cost < old) found[reading] = cost;
                    }
            }
            best[end] = [.. found.Select(x => new Reading(x.Key, x.Value))];
            if (best[end].Count > 0) Trim(best[end]);
            if (best[end].Count > MaxReadings) best[end].RemoveRange(MaxReadings, best[end].Count - MaxReadings);
        }
        return best[^1];
    }
}
