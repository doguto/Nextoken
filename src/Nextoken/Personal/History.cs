using System.Globalization;
using System.Text;

namespace Nextoken.Personal;

/// <summary>
/// その人が確定した文章の履歴。1〜3 文節の語句ごとに、何回、どの文字の後に使ったかを数える。
/// ファイルは 1 行に 1 回の確定: 時刻 (UNIX 秒) TAB 前の文字 TAB (文字 TAB 読み) の繰り返し。追記するだけなので、IME の側で行を消してもよい (変わっていたら読み直す)。
/// </summary>
internal sealed class History(string path, TimeProvider? time = null)
{
    private const int MinReading = 3, MaxReading = 20, MaxClauses = 3;
    /// <summary>引くときに使う、読みの先頭の長さ。</summary>
    private const int MaxPrefix = 3;
    /// <summary>覚えておく前の文字の数 (短い方と長い方)。</summary>
    private const int Near = 1, Far = 3;
    /// <summary>1 回に比べる語句の数。</summary>
    private const int MaxCandidates = 40;
    /// <summary>語句を消した記録。</summary>
    private const string Forgotten = "!";

    private sealed class Entry(string text, string reading)
    {
        public string Text { get; } = text;
        public string Reading { get; } = reading;
        public int Count { get; set; }
        /// <summary>前の文字 (短い方・長い方) ごとの回数。ほとんどの語句は 1〜2 回しか使わないので、辞書にせず並べておく。</summary>
        public (string Key, int Count)[] After { get; set; } = [];

        public int CountAfter(string key)
        {
            foreach (var (k, n) in After) if (k == key) return n;
            return 0;
        }

        public void AddAfter(string key)
        {
            for (var i = 0; i < After.Length; i++)
            {
                if (After[i].Key != key) continue;
                After[i].Count++;
                return;
            }
            After = [.. After, (key, 1)];
        }
    }

    /// <summary>候補にする語句。</summary>
    /// <param name="Count">この読みで始まる語句を使った回数。</param>
    /// <param name="Near">そのうち、直前の 1 文字が同じもの。</param>
    /// <param name="Far">そのうち、直前の 3 文字が同じもの。</param>
    internal readonly record struct Phrase(string Text, string Reading, int Count, int Near, int Far);

    internal sealed record Matches(IReadOnlyList<Phrase> Phrases, int Count, int Near, int Far);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<(string Text, string Reading), Entry> _entries = [];
    private readonly Dictionary<string, List<Entry>> _prefixes = [];
    /// <summary>同じ「前の文字」は 1 つの文字列を使い回す。</summary>
    private readonly Dictionary<string, string> _keys = [];
    private (long Length, DateTime Written) _stamp;
    private long _checked;

    /// <summary>ファイルが変わっていたら読み直す。1 秒に 1 回まで。</summary>
    public void Refresh()
    {
        if (_checked != 0 && _time.GetElapsedTime(_checked) < TimeSpan.FromSeconds(1)) return;
        _checked = _time.GetTimestamp();
        if (Stamp() == _stamp) return;
        _entries.Clear();
        _prefixes.Clear();
        _keys.Clear();
        try
        {
            if (File.Exists(path))
                foreach (var line in File.ReadLines(path)) Read(line.Split('\t'));
            _stamp = Stamp();
            // 読んだ行のごみが多い
            GC.Collect();
        }
        catch (IOException)
        {
            // 書き換えている途中。次にもう一度読む
        }
    }

    /// <summary>確定した文節を覚える。</summary>
    /// <param name="before">確定する前の、カーソルの前の文章。</param>
    /// <param name="clauses">文字と読み。読みが分からないもの (英単語など) は、読みを空にする。</param>
    public void Learn(string before, IReadOnlyList<(string Text, string Reading)> clauses)
    {
        if (clauses.Count == 0) return;
        Refresh();
        string[] fields = [Key(before), .. clauses.SelectMany(c => new[] { Clean(c.Text), Clean(c.Reading) })];
        Append(fields);
        Count(fields);
    }

    /// <summary>この語句を使った記録を無かったことにする。</summary>
    public void Forget(string text)
    {
        Refresh();
        Append([Forgotten, Clean(text), ""]);
        Remove(Clean(text));
    }

    /// <summary>この書き方で使ったことがあるか。</summary>
    public bool Uses(string text, string reading) => _entries.TryGetValue((text, reading), out var entry) && entry.Count > 0;

    /// <summary>打ちかけの読みの続きになる語句。使った回数と、前の文字が同じかで選ぶ。</summary>
    public Matches Find(string context, string typed, int minSaving, int maxLength)
    {
        var key = Key(context);
        var (nearKey, farKey) = ("1" + key[^Math.Min(Near, key.Length)..], "3" + key);
        if (!_prefixes.TryGetValue(typed[..Math.Min(MaxPrefix, typed.Length)], out var entries)) return new([], 0, 0, 0);
        var all = new List<(Entry Entry, int Near, int Far)>();
        var (count, nearCount, farCount) = (0, 0, 0);
        foreach (var e in entries)
        {
            if (e.Count == 0 || e.Reading.Length - typed.Length < minSaving || e.Text.Length > maxLength || !e.Reading.StartsWith(typed, StringComparison.Ordinal)) continue;
            var item = (Entry: e, Near: e.CountAfter(nearKey), Far: e.CountAfter(farKey));
            all.Add(item);
            count += e.Count;
            nearCount += item.Near;
            farCount += item.Far;
        }
        var phrases = new Dictionary<string, Phrase>();
        foreach (var (e, _, _) in all.OrderByDescending(x => x.Entry.Count + 5 * x.Near + 20 * x.Far).ThenBy(x => x.Entry.Reading, StringComparer.Ordinal).Take(MaxCandidates))
        {
            // この語句を先頭にした、もっと長い語句の分も数える
            var sum = new Phrase(e.Text, e.Reading, 0, 0, 0);
            foreach (var (other, n, f) in all)
                if (other == e || other.Reading.Length > e.Reading.Length && other.Reading.StartsWith(e.Reading, StringComparison.Ordinal)) sum = sum with { Count = sum.Count + other.Count, Near = sum.Near + n, Far = sum.Far + f };
            if (!phrases.TryGetValue(e.Reading, out var known) || known.Count < sum.Count) phrases[e.Reading] = sum;
        }
        return new([.. phrases.Values], count, nearCount, farCount);
    }

    private void Read(string[] fields)
    {
        // 時刻 TAB 前の文字 TAB 文字 TAB 読み …
        if (fields.Length < 4) return;
        if (fields[1] == Forgotten) Remove(fields[2]);
        else Count(fields[1..]);
    }

    private void Count(string[] fields)
    {
        var before = fields[0];
        for (var i = 1; i + 1 < fields.Length; i += 2)
        {
            var (text, reading) = ("", "");
            for (var j = i; j + 1 < fields.Length && j < i + 2 * MaxClauses; j += 2)
            {
                // 句読点は、語句の最後には付けず、次の文節につながるときだけ入れる。文が終わっていれば、つなげない
                var body = fields[j].TrimEnd(Punctuation);
                if (fields[j + 1].Length == 0 || body.Length == 0) break;
                text += body;
                reading += fields[j + 1];
                if (reading.Length is >= MinReading and <= MaxReading) Add(text, reading, before);
                if (fields[j].AsSpan(body.Length).ContainsAny(SentenceEnds)) break;
                text += fields[j][body.Length..];
            }
            before = Key(before + fields[i]);
        }
    }

    private void Add(string text, string reading, string before)
    {
        if (!_entries.TryGetValue((text, reading), out var entry))
        {
            _entries[(text, reading)] = entry = new(text, reading);
            for (var n = 1; n <= MaxPrefix; n++)
            {
                if (!_prefixes.TryGetValue(reading[..n], out var list)) _prefixes[reading[..n]] = list = [];
                list.Add(entry);
            }
        }
        entry.Count++;
        foreach (var key in (string[])["1" + before[^Math.Min(Near, before.Length)..], "3" + before]) entry.AddAfter(_keys.TryGetValue(key, out var same) ? same : _keys[key] = key);
    }

    private void Remove(string text)
    {
        foreach (var entry in _entries.Values.Where(e => e.Text == text))
        {
            entry.Count = 0;
            entry.After = [];
        }
    }

    private void Append(string[] fields)
    {
        try
        {
            File.AppendAllText(path, $"{_time.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}\t{string.Join('\t', fields)}\n", new UTF8Encoding(false));
            _stamp = Stamp();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"履歴を書けません: {ex.Message}");
        }
    }

    private (long, DateTime) Stamp() => new FileInfo(path) is { Exists: true } f ? (f.Length, f.LastWriteTimeUtc) : default;

    internal static readonly char[] Punctuation = [.. "、。，．,.！？!?… 　\n"];
    private static readonly System.Buffers.SearchValues<char> SentenceEnds = System.Buffers.SearchValues.Create("。！？!?…\n");

    /// <summary>同じ文の中の、直前の文字。文の始めは ^。</summary>
    internal static string Key(string before)
    {
        var line = string.Concat("^", before.AsSpan(before.AsSpan().LastIndexOfAny(SentenceEnds) + 1));
        // 前の文字だけを渡されたとき (履歴の行) は、もう ^ が付いている
        if (line.StartsWith("^^", StringComparison.Ordinal)) line = line[1..];
        return Clean(line[^Math.Min(Far, line.Length)..]);
    }

    private static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
