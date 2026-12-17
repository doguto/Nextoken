using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Nextoken;

/// <summary>
/// 標準入出力で依頼を受ける。標準入力が閉じたら終わるので、IME が落ちても残らない。
/// 打った文章を扱うので、依頼の中身はどこにも書かない (標準エラーにも出さない)。
/// </summary>
internal sealed class Server(Predictor predictor)
{
    public const int Protocol = 1;

    private static readonly ProtocolJson Json = new(new JsonSerializerOptions(ProtocolJson.Default.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    // 待っている依頼は最新の 1 つだけ持つ。打つのが速いと、古い依頼の答えはもう要らない
    private readonly object _gate = new();
    private Request? _pending;
    // 確定の知らせは捨てずに、次の依頼より先に済ませる
    private readonly Queue<Note> _notes = [];
    private volatile bool _superseded;
    private bool _closed;

    public void Run(Stream input, Stream output)
    {
        using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        writer.WriteLine(JsonSerializer.Serialize(new Ready(Protocol), Json.Ready));
        var reader = new Thread(() => Read(input)) { IsBackground = true };
        reader.Start();
        while (Next(out var notes) is var request && (request is not null || notes.Count > 0))
        {
            foreach (var note in notes)
            {
                if (note.Learn is { } learning) predictor.Learn(learning);
                if (note.Forget is { } text) predictor.Forget(text);
            }
            if (request is null) continue;
            var options = new PredictOptions(request.Count, request.MinConfidence) { HintConfidence = request.HintConfidence };
            if (predictor.Predict(request.Context, request.Reading, options, () => _superseded, request.Phrases) is { } predictions)
                writer.WriteLine(JsonSerializer.Serialize(new Response(request.Id, predictions, options.IsHint(predictions)), Json.Response));
            Collect();
        }
    }

    private long _collected = GC.GetTotalAllocatedBytes();

    /// <summary>ごみが溜まっていたら、答えを返した後に片付ける。GC に任せると、キャッシュの大きい CPU では 100 MB 以上溜まるまで動かない。</summary>
    private void Collect()
    {
        const int Garbage = 16 << 20;
        if (GC.GetTotalAllocatedBytes() - _collected < Garbage) return;
        GC.Collect(0);
        _collected = GC.GetTotalAllocatedBytes();
    }

    private void Read(Stream input)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        while (reader.ReadLine() is { } line)
        {
            Request? request = null;
            Note? note = null;
            try
            {
                note = JsonSerializer.Deserialize(line, Json.Note);
                if (note is { Learn: null, Forget: null }) request = JsonSerializer.Deserialize(line, Json.Request);
            }
            catch (JsonException)
            {
                Console.Error.WriteLine("読めない依頼を無視しました");
            }
            var valid = request is { Context: not null, Reading: not null };
            if (!valid && note?.Learn is null && note?.Forget is null) continue;
            lock (_gate)
            {
                if (valid)
                {
                    _pending = request;
                    _superseded = true;
                }
                else _notes.Enqueue(note!);
                Monitor.Pulse(_gate);
            }
        }
        lock (_gate)
        {
            _closed = true;
            Monitor.Pulse(_gate);
        }
    }

    private Request? Next(out List<Note> notes)
    {
        lock (_gate)
        {
            while (_pending is null && _notes.Count == 0 && !_closed) Monitor.Wait(_gate);
            var request = _pending;
            _pending = null;
            notes = [.. _notes];
            _notes.Clear();
            _superseded = false;
            return request;
        }
    }
}
