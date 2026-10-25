using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntiDbt.Quality;

public static class BenchmarkJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    public static Corpus Parse(string json)
    {
        if (json.Length > 16 * 1024 * 1024) throw new InvalidDataException("Corpus exceeds 16 MiB character limit.");
        var corpus = JsonSerializer.Deserialize<Corpus>(json, Options) ?? throw new InvalidDataException("Empty corpus.");
        Validate(corpus); return corpus;
    }
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options) + "\n";
    public static string Sha256(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    public static void WriteNew<T>(string path, T value)
    {
        string json = Serialize(value);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false)); writer.Write(json);
    }
    internal static void Validate(Corpus corpus)
    {
        if (corpus.SchemaVersion != 1 || string.IsNullOrWhiteSpace(corpus.Id) || corpus.Samples is null || corpus.Samples.Count > 1000)
            throw new InvalidDataException("Unsupported schema, missing corpus ID or excessive sample count.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var sample in corpus.Samples)
        {
            if (sample is null || string.IsNullOrWhiteSpace(sample.Id) || !ids.Add(sample.Id) || sample.Provenance is null ||
                sample.SentenceEvents is null || sample.AsrBatches is null || sample.Translations is null || sample.Terms is null ||
                sample.Reviews is null || sample.Timings is null || sample.VisibleFrames is null || sample.Telemetry is null || sample.Tags is null ||
                string.IsNullOrWhiteSpace(sample.SourceLanguage) || string.IsNullOrWhiteSpace(sample.TargetLanguage))
                throw new InvalidDataException("Missing required sample fields or duplicate sample ID.");
            if (sample.SentenceEvents.Count + sample.AsrBatches.Count > 20000 || sample.Translations.Count > 64 ||
                sample.Terms.Count > 1024 || sample.Timings.Count > 20000 || sample.VisibleFrames.Count > 20000 || sample.Telemetry.Count > 100000)
                throw new InvalidDataException("Sample exceeds the bounded evaluation budget.");
            if (sample.Provenance.Kind != EvidenceKind.Synthetic && string.IsNullOrWhiteSpace(sample.Provenance.Source) ||
                sample.Provenance.Kind == EvidenceKind.RecordedAudio && string.IsNullOrWhiteSpace(sample.Provenance.LicenseOrConsent))
                throw new InvalidDataException("Recorded evidence requires a source; recorded audio requires license/consent.");
            if (sample.Audio is { } audio && (audio.DurationMs is { } d && (!double.IsFinite(d) || d < 0) || audio.SampleRate <= 0 || audio.Channels <= 0))
                throw new InvalidDataException("Invalid audio metadata.");
            var c = sample.SentenceConfiguration;
            if (c is null || !double.IsFinite(c.MaximumSeconds) || c.MaximumSeconds < 2 || c.MaximumSeconds > 30 ||
                !double.IsFinite(c.PreferredSeconds) || c.PreferredSeconds < 1 || c.PreferredSeconds > c.MaximumSeconds ||
                c.SilenceMilliseconds is < 200 or > 3000 || c.MaximumCharacters is < 30 or > 1000 ||
                c.StabilityMilliseconds is < 100 or > 1000 || !double.IsFinite(c.VadThreshold) || c.VadThreshold < .0001 || c.VadThreshold > .1)
                throw new InvalidDataException("Invalid sentence configuration; use production-supported ranges.");
            if (sample.SentenceEvents.Any(x => x is null || x.Text is null) || sample.AsrBatches.Any(x => x is null || x.Results is null || x.Results.Any(r => r is null || r.Text is null)) ||
                sample.Translations.Any(x => x is null || x.Provider is null || x.Context is null || x.HumanErrors is null || x.Source is null) ||
                sample.Terms.Any(x => x is null || string.IsNullOrWhiteSpace(x.Source) || x.AllowedTargets is null || x.AllowedTargets.Length == 0 || x.AllowedTargets.Any(string.IsNullOrWhiteSpace)) ||
                sample.VisibleFrames.Any(x => x is null || x.Source is null || x.Translation is null || string.IsNullOrWhiteSpace(x.ViewId)) ||
                sample.Timings.Any(x => x is null) || sample.Telemetry.Any(x => x is null) ||
                sample.Boundaries is { } b && (b.Acceptable is null || b.Acceptable.Any(x => x is null) || b.Premature?.Any(x => x is null) == true))
                throw new InvalidDataException("Invalid/null nested observation.");
        }
    }
}
public static class BenchmarkRunner
{
    public static BenchmarkRun Run(Corpus corpus, string inputSha256, string codeRevision = "Not recorded")
    {
        BenchmarkJson.Validate(corpus);
        using var probe = ResourceProbe.Start();
        var results = new List<SampleResult>();
        foreach (var sample in corpus.Samples)
        {
            results.Add(new(sample, ReplayEvaluator.Evaluate(sample), TranslationEvaluation.Evaluate(sample),
                TimingMetrics.Evaluate(sample), TimingMetrics.Import(sample.Telemetry)));
            probe?.Observe();
        }
        // Raw source IDs, imported absolute clocks and measured runtime are not replay semantics.
        string digest = BenchmarkJson.Sha256(Encoding.UTF8.GetBytes(BenchmarkJson.Serialize(results.Select(x => x.Replay).ToArray())));
        var environment = new RunEnvironment(RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
            RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount,
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), codeRevision);
        return new(1, corpus.Id, "OfflineEvaluation; no ASR model, audio capture or network provider executed",
            DateTimeOffset.UtcNow.ToString("O"), environment, inputSha256, digest, probe?.Finish(), results.ToArray());
    }
}

internal sealed class ResourceProbe : IDisposable
{
    private readonly Process process;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly TimeSpan initialCpu;
    private readonly long initialWorkingSet;
    private long maxObserved;
    private bool available = true;
    private ResourceProbe(Process process)
    {
        this.process = process; initialCpu = process.TotalProcessorTime;
        initialWorkingSet = maxObserved = process.WorkingSet64;
    }
    public static ResourceProbe? Start()
    {
        Process? process = null;
        try { process = Process.GetCurrentProcess(); return new(process); }
        catch { process?.Dispose(); return null; }
    }
    public void Observe()
    {
        try { process.Refresh(); maxObserved = Math.Max(maxObserved, process.WorkingSet64); }
        catch { available = false; }
    }
    public ResourceMetrics? Finish()
    {
        Observe(); if (!available) return null;
        try
        {
            double elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            double cpu = (process.TotalProcessorTime - initialCpu).TotalMilliseconds;
            if (elapsed <= 0 || cpu < 0) return null;
            return new(elapsed, cpu, cpu / elapsed / Environment.ProcessorCount * 100,
                initialWorkingSet, process.WorkingSet64, maxObserved);
        }
        catch { return null; }
    }
    public void Dispose() => process.Dispose();
}
