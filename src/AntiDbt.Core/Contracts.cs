using System.Text.Json.Serialization;

namespace AntiDbt.Core;

public sealed record AudioChunk(byte[] Pcm, TimeSpan AudioStart, TimeSpan AudioDuration, long CapturedTimestamp);
public sealed record AsrResult(string SegmentId, int Revision, string Text, bool IsFinal,
    TimeSpan AudioStart, TimeSpan AudioEnd, string? Language = null, bool IsDeleted = false)
{
    // First event of an atomic provider reconciliation; subsequent events retain their normal shape.
    public int BatchSize { get; init; } = 1;
}
public sealed record TranslationRequest(long SessionId, string SegmentId, int Revision, string Text,
    string SourceLanguage, string TargetLanguage, IReadOnlyList<string> Context, string? Lookahead = null)
{
    // T3: terminology matches are carried with the request so every provider (including
    // fallback) sees the same protected source-to-target pairs.
    public IReadOnlyList<GlossaryEntry> Glossary { get; init; } = Array.Empty<GlossaryEntry>();
    public bool SchedulerManaged { get; init; }
    public ContextSnapshot? ContextSnapshot { get; init; }
}

public enum StopReason
{
    UserStop,
    Reconfigure,
    Shutdown
}

public interface IAudioSource : IAsyncDisposable
{
    long DroppedChunks => 0;
    long DroppedSamples => 0;
    string Name
    {
        get;
    }
    Task StartAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<AudioChunk> ReadChunksAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
public interface IAsrProvider
{
    IAsrSession CreateSession(AsrConfiguration configuration);
}
public interface IAsrSession : IAsyncDisposable
{
    // A planned handoff closes input and drains results without ending the user session.
    bool RotationRequested => false;
    long DroppedJobs => 0;
    Task ConnectAsync(CancellationToken cancellationToken);
    Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken);
    IAsyncEnumerable<AsrResult> GetResultsAsync(CancellationToken cancellationToken);
    Task CompleteAsync(CancellationToken cancellationToken);
}
public interface ITranslationProvider
{
    bool? SupportsContext => null;
    Task<string> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken);
}

public sealed record AsrConfiguration
{
    public string Provider { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public string Model { get; init; } = "";
    public string Language { get; init; } = "en";
    [JsonIgnore] public string ApiKey { get; init; } = "";
    public Dictionary<string, string> Options { get; init; } = new();
    [JsonIgnore] public Dictionary<string, string> Secrets { get; init; } = new();
}
public enum TranslationMode { Stable, Fast, Economy }

public sealed record TranslationConfiguration
{
    public string Provider { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public string Model { get; init; } = "";
    [JsonIgnore] public string ApiKey { get; init; } = "";
    public Dictionary<string, string> Options { get; init; } = new();
    [JsonIgnore] public Dictionary<string, string> Secrets { get; init; } = new();
    public TranslationMode Mode { get; init; } = TranslationMode.Stable;
    public int TimeoutSeconds { get; init; } = 30;
    public int DebounceMilliseconds { get; init; } = 350;
    public int ContextSentences { get; init; } = 4;
    // T3: hard character budget for the selected previous-final context. The selector
    // never sends more than this many characters, even if individual sentences are long.
    public int ContextCharacterBudget { get; init; } = 1200;
    public int LookaheadCharacterBudget { get; init; } = 400;
    public int MaxGlossaryMatches { get; init; } = 16;
    public int GlossaryCharacterBudget { get; init; } = 400;
    public List<GlossaryEntry> Glossary { get; init; } = new();
    public int SemanticWaitMilliseconds { get; init; } = 400;
    public bool EnableContextAwareTranslation { get; init; } = true;
    public bool EnableContextualRevision { get; init; } = true;
    public int MaxContextualRevisionsPerTenFinals { get; init; } = 2;
    public int MaxConcurrentContextualRevisions { get; init; } = 1;
    public int ContextualRevisionWindowSeconds { get; init; } = 3;
    public bool EnableSessionMemory { get; init; } = true;
    public int SessionMemoryTtlSeconds { get; init; } = 300;
    public int SessionMemoryMaxEntities { get; init; } = 64;
    public int SessionMemoryMaxPairs { get; init; } = 32;
    public int SessionMemoryCharacterBudget { get; init; } = 4000;
}
public sealed record AppSettings
{
    public string ClickThroughKey { get; init; } = "T";
    // Empty is the legacy sentinel; LanguageSettings.Upgrade derives it from Asr.Language.
    public string SourceLanguage { get; init; } = "";
    public string UiLanguage { get; init; } = "zh-Hans";
    public List<string> RecentLanguages { get; init; } = new();
    public string Theme { get; init; } = "System";
    public string FallbackTranslationProviderId { get; init; } = "";
    public bool FallbackEnabled { get; init; }
    public bool FallbackCostConsent { get; init; }
    public AsrConfiguration Asr { get; init; } = new();
    public TranslationConfiguration Translation { get; init; } = new();
    public Dictionary<string,AsrConfiguration> AsrProfiles { get; init; } = new();
    public Dictionary<string,TranslationConfiguration> TranslationProfiles { get; init; } = new();
    public string TargetLanguage { get; init; } = "zh";
    public string FontSize { get; init; } = "medium";
    public bool ShowSource { get; init; } = true;
    public bool Topmost { get; init; } = true;
    public string AudioDeviceId { get; init; } = "";
    public double? WindowLeft
    {
        get; init;
    }
    public double? WindowTop
    {
        get; init;
    }
    public int MaxHistory { get; init; } = 2000;
    public int SilenceSeconds { get; init; } = 7;
    public double BackgroundOpacity { get; init; } = 0.80;
}
