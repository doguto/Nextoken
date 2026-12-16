using System.Runtime.InteropServices;
using System.Text;

namespace Nextoken.Readings;

/// <summary>
/// 読みで縛って生成するときの、1 つの読み方の途中。
/// Rest は、まだ使っていない打った読み。Surface は、次に必ず続く表記 (今日 が 今 + 日 に分かれるときの 日)。
/// Tail は、打った読みより先まで読みが分かっている分 (きょ に 今日 を当てたときの う)。
/// Weight は、最後に進めたトークンをこう読む確率の対数 (0 以下)。
/// </summary>
internal readonly record struct ReadingState(string Rest, string Surface, string Tail, float Weight = 0)
{
    /// <summary>打った読みを使い切ったか (ここから先は自由に続ける)。</summary>
    public bool Done => Rest.Length == 0 && Surface.Length == 0;
}

/// <summary>
/// モデルの語彙と、読み → トークンの索引。1 つのファイル (.index) から読む。
/// </summary>
internal sealed class TokenIndex
{
    private const uint Magic = 0x3149544E; // "NTI1"

    /// <summary>読み Reading で始められるトークン。Surface は、トークンの後に必ず続く表記 (無ければ空)。Weight は、トークンをこう読む確率の対数。</summary>
    internal readonly record struct Entry(string Reading, int Token, string Surface, float Weight);

    private readonly Entry[] _entries;
    private readonly string?[] _reading;
    private readonly Dictionary<string, List<int>> _byText = [];
    private int _surfaceLength;

    public TokenIndex(string[] pieces, float[] scores, string?[] reading, Entry[] entries)
    {
        Pieces = pieces;
        Scores = scores;
        _reading = reading;
        Array.Sort(entries, static (a, b) => string.CompareOrdinal(a.Reading, b.Reading) is not 0 and var c ? c : a.Token.CompareTo(b.Token));
        _entries = entries;
        for (var i = 0; i < pieces.Length; i++)
        {
            if (Text(i) is not { Length: > 0 } text) continue;
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(_byText, text, out _);
            (list ??= new(1)).Add(i);
            _surfaceLength = Math.Max(_surfaceLength, text.Length);
        }
    }

    /// <summary>トークンの元の綴り (▁ は空白)。</summary>
    public string[] Pieces { get; }

    /// <summary>Unigram の対数確率 (文章をトークンに分けるときに使う)。</summary>
    public float[] Scores { get; }

    public int EntryCount => _entries.Length;

    /// <summary>予測に使える文字のトークンなら、その文字。制御記号・バイト・空白を含むものは null。</summary>
    public string? Text(int token) => TextOf(Pieces, token);

    internal static string? TextOf(string[] pieces, int token)
    {
        if ((uint)token >= (uint)pieces.Length) return null;
        var p = pieces[token];
        return p.Length == 0 || p.Contains('▁') || p[0] == '<' || (p.Length > 2 && p[0] == '[' && p[^1] == ']') ? null : p;
    }

    /// <summary>トークンの一番よくある読み。日本語でなければ null。</summary>
    public string? ReadingOf(int token) => _reading[token];

    public IReadOnlyList<int> Tokens(string text) => _byText.TryGetValue(text, out var list) ? list : [];

    /// <summary>states から 1 トークン進められるもの。</summary>
    public Dictionary<int, List<ReadingState>> Step(IReadOnlyList<ReadingState> states)
    {
        var next = new Dictionary<int, List<ReadingState>>();
        void Add(int token, ReadingState state)
        {
            ref var list = ref CollectionsMarshal.GetValueRefOrAddDefault(next, token, out _);
            list ??= new(1);
            if (!list.Contains(state)) list.Add(state);
        }
        foreach (var (rest, surface, tail, _) in states)
        {
            if (surface.Length > 0)
            {
                for (var n = 1; n <= Math.Min(surface.Length, _surfaceLength); n++)
                    foreach (var token in Tokens(surface[..n])) Add(token, new(rest, surface[n..], tail));
                continue;
            }
            if (rest.Length == 0) continue;
            // 読みが、残りの読みより短いか同じ: 残りが減る
            for (var n = 1; n < rest.Length; n++)
            {
                var reading = rest.AsSpan(0, n);
                for (var i = LowerBound(reading); i < _entries.Length && reading.SequenceEqual(_entries[i].Reading); i++)
                    Add(_entries[i].Token, new(rest[n..], _entries[i].Surface, "", _entries[i].Weight));
            }
            // 読みが、残りの読みで始まる: 使い切る
            for (var i = LowerBound(rest); i < _entries.Length && _entries[i].Reading.StartsWith(rest, StringComparison.Ordinal); i++)
                Add(_entries[i].Token, new("", _entries[i].Surface, _entries[i].Reading[rest.Length..], _entries[i].Weight));
        }
        return next;
    }

    private int LowerBound(ReadOnlySpan<char> reading)
    {
        int low = 0, high = _entries.Length;
        while (low < high)
        {
            var mid = (low + high) >>> 1;
            if (_entries[mid].Reading.AsSpan().SequenceCompareTo(reading) < 0) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    public void Save(string path)
    {
        using var w = new BinaryWriter(File.Create(path), Encoding.UTF8);
        w.Write(Magic);
        w.Write(Pieces.Length);
        for (var i = 0; i < Pieces.Length; i++)
        {
            w.Write(Pieces[i]);
            w.Write(Scores[i]);
            w.Write(_reading[i] ?? "");
        }
        w.Write(_entries.Length);
        foreach (var e in _entries)
        {
            w.Write(e.Reading);
            w.Write(e.Token);
            w.Write(e.Surface);
            w.Write(e.Weight);
        }
    }

    public static TokenIndex Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"読みの索引がありません: {path}");
        using var r = new BinaryReader(new MemoryStream(File.ReadAllBytes(path)), Encoding.UTF8);
        if (r.ReadUInt32() != Magic) throw new InvalidDataException($"読みの索引ではないか、版が違います: {path}");
        var n = r.ReadInt32();
        var (pieces, scores, reading) = (new string[n], new float[n], new string?[n]);
        // 同じ読みが何度も出るので、文字列を共有してメモリを減らす
        var pool = new Dictionary<string, string>();
        string Pooled(string s) => pool.TryGetValue(s, out var shared) ? shared : pool[s] = s;
        for (var i = 0; i < n; i++)
        {
            pieces[i] = r.ReadString();
            scores[i] = r.ReadSingle();
            reading[i] = r.ReadString() is { Length: > 0 } s ? Pooled(s) : null;
        }
        var entries = new Entry[r.ReadInt32()];
        for (var i = 0; i < entries.Length; i++) entries[i] = new(Pooled(r.ReadString()), r.ReadInt32(), Pooled(r.ReadString()), r.ReadSingle());
        return new(pieces, scores, reading, entries);
    }
}
