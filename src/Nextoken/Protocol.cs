using System.Text.Json.Serialization;

namespace Nextoken;

/// <summary>依頼 (1 行の JSON)。新しい依頼を受け取ったら、終わっていない前の依頼はやめる。</summary>
/// <param name="Context">カーソルの前の文章。</param>
/// <param name="Reading">打ちかけの読み (ひらがな)。空なら、次の依頼に備えて前の文章の計算だけをする。</param>
/// <param name="Phrases">IME が覚えている、読みが Reading で始まる語句。前の文章に合うものだけを候補に加える。</param>
internal sealed record Request(int Id, string Context, string Reading, int Count = 1, float MinConfidence = 0.4f, IReadOnlyList<Phrase>? Phrases = null);

/// <param name="Count">これまでに確定した回数。</param>
internal sealed record Phrase(string Text, string Reading, int Count = 1);

/// <summary>応答 (1 行の JSON)。やめた依頼には応答しない。</summary>
internal sealed record Response(int Id, IReadOnlyList<Prediction> Predictions);

/// <summary>準備ができたときに 1 回だけ送る。</summary>
internal sealed record Ready(int Protocol);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Request))]
[JsonSerializable(typeof(Response))]
[JsonSerializable(typeof(Ready))]
internal sealed partial class ProtocolJson : JsonSerializerContext;
