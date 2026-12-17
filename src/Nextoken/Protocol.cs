using System.Text.Json.Serialization;

namespace Nextoken;

/// <summary>依頼 (1 行の JSON)。新しい依頼を受け取ったら、終わっていない前の依頼はやめる。</summary>
/// <param name="Context">カーソルの前の文章。</param>
/// <param name="Reading">打ちかけの読み (ひらがな)。空なら、次の依頼に備えて前の文章の計算だけをする。</param>
/// <param name="HintConfidence">MinConfidence に届く候補が無いとき、一番確かな 1 つがこれに届けば、控えめに出すもの (応答の Hint が true) として返す。0 なら返さない。</param>
/// <param name="Phrases">IME が覚えている、読みが Reading で始まる語句。前の文章に合うものだけを候補に加える。</param>
internal sealed record Request(int Id, string Context, string Reading, int Count = 1, float MinConfidence = 0.4f, IReadOnlyList<Phrase>? Phrases = null, float HintConfidence = 0);

/// <param name="Count">これまでに確定した回数。</param>
internal sealed record Phrase(string Text, string Reading, int Count = 1);

/// <summary>IME が確定した文章の知らせ (1 行の JSON)。応答はしない。serve に --history を付けたときだけ覚える。</summary>
internal sealed record Note(Learning? Learn = null, string? Forget = null);

/// <param name="Before">確定する前の、カーソルの前の文章。</param>
internal sealed record Learning(string Before, IReadOnlyList<LearnedClause> Clauses);

/// <param name="Reading">読み (ひらがな)。分からなければ空。</param>
/// <param name="Predicted">返した候補をそのまま確定したもの。読みは、返したときのものを使う。</param>
internal sealed record LearnedClause(string Text, string Reading = "", bool Predicted = false);

/// <summary>応答 (1 行の JSON)。やめた依頼には応答しない。</summary>
/// <param name="Hint">下限に届かなかったので、一番確かな 1 つだけを返したか。</param>
internal sealed record Response(int Id, IReadOnlyList<Prediction> Predictions, bool Hint = false);

/// <summary>準備ができたときに 1 回だけ送る。</summary>
internal sealed record Ready(int Protocol);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Note))]
[JsonSerializable(typeof(Response))]
[JsonSerializable(typeof(Ready))]
internal sealed partial class ProtocolJson : JsonSerializerContext;
