using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.FreeHand.Sessions;

// Both journals are append-only. Only the session lease can write them, and neither is a source of model messages or grants.
public sealed record FreeHandEvent(Guid TurnId, string Kind)
{
    [JsonRequired]
    public int SchemaVersion { get; init; } = 1;
    [JsonRequired]
    public Guid EventId { get; init; } = Guid.NewGuid();
    [JsonRequired]
    public long Seq { get; init; }
    [JsonRequired]
    public DateTimeOffset Timestamp { get; init; }
    public string? Text { get; init; }
    public string? MessageId { get; init; }
    public string[]? Paths { get; init; }
    public string? CallId { get; init; }
    public string? ToolName { get; init; }
    public string? ToolSource { get; init; }
    public string? ArgumentsHash { get; init; }
    public string? Command { get; init; }
    public int? TimeoutSeconds { get; init; }
    public bool? Background { get; init; }
    public string? JobId { get; init; }
    public string? RequestId { get; init; }
    public string? Mode { get; init; }
    public long? ModeRevision { get; init; }
    public string? Source { get; init; }
    public string? Status { get; init; }
    public int? ExitCode { get; init; }
    public bool? Truncated { get; init; }
    public TurnUsage? Usage { get; init; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(FreeHandEvent))]
[JsonSerializable(typeof(FreeHandMetadata))]
internal sealed partial class SessionJson : JsonSerializerContext;

internal sealed class FreeHandJournal(string file, TimeProvider clock)
{
    private const int MaxRecordBytes = 16 * 1024 * 1024;
    private long _sequence;
    private long _validLength;
    internal bool IncompleteTail { get; private set; }

    internal List<FreeHandEvent> Read(CancellationToken cancellationToken)
    {
        var records = new List<FreeHandEvent>();
        using var input = File.OpenRead(file);
        var buffer = new byte[16384];
        using var line = new MemoryStream();
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var offset = 0;
            while (offset < read)
            {
                var end = Array.IndexOf(buffer, (byte)'\n', offset, read - offset);
                var count = (end < 0 ? read : end) - offset;
                if (line.Length + count > MaxRecordBytes) throw new InvalidDataException("FreeHand journal record is too large.");
                line.Write(buffer, offset, count);
                if (end < 0) break;
                var item = JsonSerializer.Deserialize(line.GetBuffer().AsSpan(0, (int)line.Length), SessionJson.Default.FreeHandEvent);
                if (item is not { SchemaVersion: 1 } || item.Seq != _sequence + 1 || item.TurnId == Guid.Empty
                    || item.EventId == Guid.Empty || item.Timestamp == default || string.IsNullOrEmpty(item.Kind))
                {
                    throw new InvalidDataException("Invalid FreeHand journal record.");
                }
                records.Add(item);
                _sequence = item.Seq;
                _validLength += line.Length + 1;
                line.SetLength(0);
                offset = end + 1;
            }
        }
        IncompleteTail = line.Length > 0;
        return records;
    }

    internal FreeHandEvent Append(FreeHandEvent item)
    {
        item = item with { Seq = _sequence + 1, Timestamp = clock.GetUtcNow() };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(item, SessionJson.Default.FreeHandEvent);
        if (bytes.Length > MaxRecordBytes) throw new InvalidDataException("FreeHand journal record is too large.");
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidDataException("FreeHand journal must not be a link.");
        }
        using var output = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read);
        if (IncompleteTail)
        {
            output.SetLength(_validLength);
            IncompleteTail = false;
        }
        if (output.Length != _validLength) throw new InvalidDataException("FreeHand journal changed during the session.");
        output.Position = _validLength;
        output.Write(bytes);
        output.WriteByte((byte)'\n');
        output.Flush(flushToDisk: true);
        _validLength = output.Position;
        _sequence = item.Seq;
        return item;
    }
}
