using System.Globalization;

namespace Nextoken.Personal;

/// <summary>
/// 候補が当たる確率。モデルの確率と、その人の履歴での使われ方から決める。ranker.txt は、1 人の 1 年分の文章で作った決定木の集まり (勾配ブースティング)。
/// 入っているのは分かれ目の数だけで、文章は入っていない。
/// </summary>
internal sealed class Ranker
{
    private readonly record struct Branch(int Feature, double Threshold, int Left, int Right, double Value);

    private readonly double _base;
    private readonly Branch[][] _trees;

    private Ranker(IReadOnlyList<string> lines)
    {
        _base = Number(lines[0]);
        _trees = [.. lines.Skip(1).Select(l => l.Split(' ').Select(Parse).ToArray())];
    }

    public static Ranker Load()
    {
        using var reader = new StreamReader(typeof(Ranker).Assembly.GetManifestResourceStream("ranker.txt")!);
        return new([.. reader.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)]);
    }

    public float Score(ReadOnlySpan<double> features)
    {
        var sum = _base;
        foreach (var tree in _trees)
        {
            var at = 0;
            while (tree[at].Feature >= 0) at = features[tree[at].Feature] <= tree[at].Threshold ? tree[at].Left : tree[at].Right;
            sum += tree[at].Value;
        }
        return (float)(1 / (1 + Math.Exp(-sum)));
    }

    private static Branch Parse(string text)
    {
        if (text[0] == '=') return new(-1, 0, 0, 0, Number(text[1..]));
        var parts = text.Split(':');
        return new(int.Parse(parts[0], CultureInfo.InvariantCulture), Number(parts[1]), int.Parse(parts[2], CultureInfo.InvariantCulture), int.Parse(parts[3], CultureInfo.InvariantCulture), 0);
    }

    private static double Number(string text) => double.Parse(text, CultureInfo.InvariantCulture);
}
