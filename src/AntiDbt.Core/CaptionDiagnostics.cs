using System.Threading.Channels;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AntiDbt.Core;

public static class CaptionErrorCategory
{
    public const string AsrTranscriptionError = "AsrTranscriptionError";
    public const string SegmentationCutError = "SegmentationCutError";
    public const string MissingContext = "MissingContext";
    public const string ModelTranslationError = "ModelTranslationError";
    public const string ProjectionMappingError = "ProjectionMappingError";
}

public sealed record CaptionDiagnostic(
    DateTimeOffset At, string Stage, string Event, long Session, string Segment,
    int Revision, int SourceLength, int TranslationLength, int Rows, string? Detail, double? AudioEnd,
    string? SourceText = null, string? TranslationText = null, string? Context = null, string? Lookahead = null, string? ErrorCategory = null);

public static class CaptionDiagnostics
{
    private static readonly object Sync = new();
    private static readonly Queue<CaptionDiagnostic> Entries = new();
    private static volatile string? _file;
    private static long dropped, failures;
    private static readonly Channel<(string? Path, CaptionDiagnostic? Entry, TaskCompletionSource? Barrier)> Pending =
        Channel.CreateBounded<(string?, CaptionDiagnostic?, TaskCompletionSource?)>(
            new BoundedChannelOptions(1024) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private static readonly Lazy<Task> Writer = new(() => Task.Run(WriteAsync));
    public static long Dropped => Interlocked.Read(ref dropped);
    public static long WriteFailures => Interlocked.Read(ref failures);
    internal static Func<Task>? BeforeWriteAsync { get; set; }
    private static readonly Regex SecretRegex = new(
        @"(?:api[_-]?key|bearer|token|secret|password)[\s=:""']+([A-Za-z0-9_\-\.]{8,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? Sanitize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return SecretRegex.Replace(text, "***REDACTED***");
    }

    public static void EnableFile(string path)
    {
        _ = Writer.Value;
        _file = Path.GetFullPath(path);
    }

    public static void DisableFile() => _file = null;

    public static async Task FlushAsync(CancellationToken token = default)
    {
        if (!Writer.IsValueCreated) return;
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Pending.Writer.WriteAsync((null, null, barrier), token);
        await barrier.Task.WaitAsync(token);
    }

    private static async Task WriteAsync()
    {
        await foreach (var item in Pending.Reader.ReadAllAsync())
        {
            if (item.Barrier is { } barrier) { barrier.TrySetResult(); continue; }
            try
            {
                if (BeforeWriteAsync is { } hook) await hook();
                var path = item.Path!;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length >= 2 * 1024 * 1024)
                    File.Move(path, path + ".previous", true);
                await File.AppendAllTextAsync(path, JsonSerializer.Serialize(item.Entry) + Environment.NewLine);
            }
            catch (Exception) { Interlocked.Increment(ref failures); }
        }
    }

    public static void Record(
        string stage, string action, long session = 0, string segment = "", int revision = 0,
        int sourceLength = 0, int translationLength = 0, int rows = 0, string? detail = null, double? audioEnd = null,
        string? sourceText = null, string? translationText = null, string? context = null, string? lookahead = null, string? errorCategory = null)
    {
        var entry = new CaptionDiagnostic(
            DateTimeOffset.UtcNow, stage, action, session, segment, revision,
            sourceLength, translationLength, rows,
            action == "reject-source-version-mismatch" && detail != null &&
                Regex.IsMatch(detail, @"\AexpectedVersion=\d+;actualVersion=\d+\z") ? detail : null,
            audioEnd is double value && double.IsFinite(value) ? value : null, ErrorCategory: errorCategory);

        lock (Sync)
        {
            if (Entries.Count >= 2048) Entries.Dequeue();
            Entries.Enqueue(entry);
        }
        if (_file is { } path && !Pending.Writer.TryWrite((path, entry, null)))
            Interlocked.Increment(ref dropped);
    }
    public static IReadOnlyList<CaptionDiagnostic> Snapshot() { lock (Sync) return Entries.ToArray(); }
}
