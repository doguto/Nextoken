namespace Nextoken.Llama;

/// <summary>
/// 前の文章と、その続きとして計算したトークンの木。続けて打つと、読みが変わっても同じ続きを何度も計算するので、次に使う確率と KV キャッシュの系列を残しておく。
/// </summary>
internal sealed class Continuations(LanguageModel model)
{
    /// <summary>
    /// 覚えておく続きの数。1 回の依頼で使う数 (<see cref="Predictor"/> の Width × トークン数 + 語句の分 = 53) より多くする。
    /// 次の確率 (語彙の数だけの float で約 400 KB) を、ここと llama.cpp の作業領域に持つので、増やすとメモリが要る。
    /// </summary>
    private const int Capacity = 56;
    /// <summary>モデルに要る系列の数。</summary>
    public const int Sequences = 1 + Capacity;
    /// <summary>前の文章を置く系列。続きは 1 番から。</summary>
    private const int ContextSequence = 0;

    /// <summary>木の 1 か所。Logits は、ここまで読んだ次のトークンの確率 (正規化していない対数)。</summary>
    internal sealed class Entry(int sequence, int depth, float[] logits)
    {
        public int Sequence { get; } = sequence;
        public int Depth { get; } = depth;
        public float[] Logits { get; } = logits;
        public Dictionary<int, Entry> Children { get; } = [];
        public long Used { get; set; }
    }

    private readonly Stack<int> _free = new(Enumerable.Range(1, Capacity).Reverse());
    // 確率を入れる場所は大きいので、系列ごとに 1 つを使い回す
    private readonly float[]?[] _buffers = new float[]?[Sequences];
    private List<int> _context = [];
    private long _request;

    /// <summary>前の文章の終わり。まだ計算していなければ null。</summary>
    public Entry? Root { get; private set; }

    /// <summary>前の文章を計算する。計算済みの先頭と、その続きとして計算したものは使い回す。</summary>
    /// <param name="cancelled">true になったら途中でやめて false を返す。</param>
    public bool Prepare(List<int> tokens, Func<bool>? cancelled)
    {
        _request++;
        var same = 0;
        while (same < Math.Min(tokens.Count, _context.Count) && tokens[same] == _context[same]) same++;
        var grown = Root is not null && same == _context.Count;
        if (grown) Advance(tokens);
        if (!grown || _context.Count != tokens.Count)
        {
            if (Root is not null) Drop(Root);
            Root = null;
            // 最後のトークンの確率が要るので、全部同じでも最後の 1 つは流し直す
            same = 0;
            while (same < Math.Min(tokens.Count - 1, _context.Count) && tokens[same] == _context[same]) same++;
            model.Remove(ContextSequence, same);
            _context = tokens[..same];
            // 長い文章の途中でもやめられるように、小分けに流す
            const int Chunk = 32;
            for (var i = same; i < tokens.Count; i += Chunk)
            {
                if (cancelled?.Invoke() == true) return false;
                var end = Math.Min(tokens.Count, i + Chunk);
                var feeds = new Feed[end - i];
                for (var j = i; j < end; j++) feeds[j - i] = new(tokens[j], j, ContextSequence, j == tokens.Count - 1 ? Buffer(ContextSequence) : null);
                model.Decode(feeds);
                _context = tokens[..end];
            }
            Root = new(ContextSequence, 0, Buffer(ContextSequence));
        }
        return true;
    }

    /// <summary>前の文章が、計算済みの続きの分だけ伸びたとき (予測どおりに確定した・文節が区切れた) は、そこまで根を進める。</summary>
    private void Advance(List<int> tokens)
    {
        while (_context.Count < tokens.Count && Root!.Children.Remove(tokens[_context.Count], out var next))
        {
            Drop(Root);
            model.Fork(next.Sequence, ContextSequence);
            next.Logits.CopyTo(Buffer(ContextSequence), 0);
            var root = new Entry(ContextSequence, 0, Buffer(ContextSequence));
            foreach (var (token, child) in next.Children) root.Children[token] = Lift(child);
            Release(next.Sequence);
            Root = root;
            _context = [.. _context, tokens[_context.Count]];
        }
    }

    private static Entry Lift(Entry entry)
    {
        var lifted = new Entry(entry.Sequence, entry.Depth - 1, entry.Logits) { Used = entry.Used };
        foreach (var (token, child) in entry.Children) lifted.Children[token] = Lift(child);
        return lifted;
    }

    /// <summary>それぞれの親に 1 トークン足した所を、足した順に返す。計算していないものだけを、まとめて流す。</summary>
    public List<Entry> Extend(IEnumerable<(Entry Parent, int Token)> steps)
    {
        var feeds = new List<Feed>();
        var entries = new List<Entry>();
        foreach (var (parent, token) in steps)
        {
            if (!parent.Children.TryGetValue(token, out var entry))
            {
                entry = Add(parent, token);
                model.Fork(parent.Sequence, entry.Sequence);
                feeds.Add(new(token, _context.Count + parent.Depth, entry.Sequence, entry.Logits));
            }
            entry.Used = _request;
            entries.Add(entry);
        }
        model.Decode([.. feeds]);
        return entries;
    }

    /// <summary>トークンの並びをそれぞれ根から計算し、通った所を返す (先頭は根)。並びは分かっているので、1 トークンずつ待たずにまとめて流す。</summary>
    public List<List<Entry>> Follow(IReadOnlyList<List<int>> paths)
    {
        var result = paths.Select(_ => new List<Entry> { Root! }).ToList();
        var waiting = Enumerable.Range(0, paths.Count).ToList();
        while (waiting.Count > 0)
        {
            var feeds = new List<Feed>();
            var added = new HashSet<Entry>();
            var later = new List<int>();
            var forks = new List<(Entry Last, Entry Entry)>();
            foreach (var i in waiting)
            {
                var entries = result[i];
                while (entries.Count <= paths[i].Count && entries[^1].Children.TryGetValue(paths[i][entries.Count - 1], out var known))
                {
                    // ほかの並びと先頭が同じで、その先頭をこれから流すところ。流し終わってから続ける
                    if (added.Contains(known)) break;
                    known.Used = _request;
                    entries.Add(known);
                }
                if (entries.Count > paths[i].Count) continue;
                if (entries[^1].Children.ContainsKey(paths[i][entries.Count - 1]))
                {
                    later.Add(i);
                    continue;
                }
                var parent = entries[^1];
                var rest = new List<Entry>();
                foreach (var token in paths[i][(entries.Count - 1)..]) rest.Add(Add(rest.Count > 0 ? rest[^1] : parent, token));
                // 1 本の系列に全部流し、後で途中までの系列に分ける
                var last = rest[^1];
                model.Fork(parent.Sequence, last.Sequence);
                for (var j = 0; j < rest.Count; j++)
                {
                    added.Add(rest[j]);
                    feeds.Add(new(paths[i][entries.Count - 1 + j], _context.Count + rest[j].Depth - 1, last.Sequence, rest[j].Logits));
                    if (rest[j] != last) forks.Add((last, rest[j]));
                }
                entries.AddRange(rest);
            }
            model.Decode([.. feeds]);
            foreach (var (last, entry) in forks) model.Fork(last.Sequence, entry.Sequence, _context.Count + entry.Depth);
            waiting = later;
        }
        return result;
    }

    private Entry Add(Entry parent, int token)
    {
        // 1 つ前の依頼でも使わなかったものから捨てる。それでも空かなければ、今の依頼で使っていないものを捨てる
        if (_free.Count == 0) DropUnused(Root!, _request - 1);
        if (_free.Count == 0) DropUnused(Root!, _request);
        var sequence = _free.Pop();
        return parent.Children[token] = new(sequence, parent.Depth + 1, Buffer(sequence)) { Used = _request };
    }

    private float[] Buffer(int sequence) => _buffers[sequence] ??= new float[model.VocabularySize];

    private void DropUnused(Entry entry, long since)
    {
        foreach (var (token, child) in entry.Children.ToList())
        {
            if (child.Used >= since)
            {
                DropUnused(child, since);
                continue;
            }
            entry.Children.Remove(token);
            Drop(child);
            Release(child.Sequence);
        }
    }

    /// <summary>entry の先を全部捨てる。</summary>
    private void Drop(Entry entry)
    {
        foreach (var child in entry.Children.Values)
        {
            Drop(child);
            Release(child.Sequence);
        }
        entry.Children.Clear();
    }

    private void Release(int sequence)
    {
        model.Remove(sequence, 0);
        _free.Push(sequence);
    }
}
