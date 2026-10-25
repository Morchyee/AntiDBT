using AntiDbt.Quality;
using System.Text;
using System.Text.Json;

try
{
    if (args.Length < 2 || args[0] is not ("evaluate" or "validate" or "blind"))
    {
        Console.WriteLine("Offline only: validate INPUT.json | evaluate INPUT.json NEW-OUTPUT.json [--revision HASH] | blind INPUT.json NEW-OUTPUT-DIRECTORY");
        return 2;
    }
    if (args[0] == "validate" && args.Length != 2 || args[0] == "blind" && args.Length != 3 ||
        args[0] == "evaluate" && !(args.Length == 3 || args.Length == 5 && args[3] == "--revision"))
        throw new InvalidDataException("Invalid command arguments.");
    var info = new FileInfo(args[1]);
    if (info.Length > 16 * 1024 * 1024) throw new InvalidDataException("Corpus exceeds 16 MiB.");
    var bytes = File.ReadAllBytes(args[1]);
    string json = new UTF8Encoding(false, true).GetString(bytes);
    if (json.Length > 0 && json[0] == '\ufeff') json = json[1..];
    var corpus = BenchmarkJson.Parse(json);
    if (args[0] == "validate")
    {
        // Execute deterministic validation too: rejects bad replay ranges and review references.
        foreach (var sample in corpus.Samples) { ReplayEvaluator.Evaluate(sample); TranslationEvaluation.Evaluate(sample); }
        Console.WriteLine($"Valid schema v1: {corpus.Samples.Count} samples. No network executed."); return 0;
    }
    if (args[0] == "blind")
    {
        string itemsPath = Path.Combine(args[2], "blind-review.json"), keyPath = Path.Combine(args[2], "blind-key.json");
        if (File.Exists(itemsPath) || File.Exists(keyPath)) throw new IOException("Blind output already exists.");
        var pairs = corpus.Samples.Select(TranslationEvaluation.Blind).ToArray();
        BenchmarkJson.WriteNew(itemsPath, pairs.SelectMany(x => x.Items).ToArray());
        BenchmarkJson.WriteNew(keyPath, pairs.SelectMany(x => x.Keys).ToArray());
        Console.WriteLine($"Exported {pairs.Sum(x => x.Items.Length)} blind pairs; keep blind-key.json from reviewers."); return 0;
    }
    string revision = args.Length == 5 ? args[4] : "Not recorded (supply --revision)";
    var run = BenchmarkRunner.Run(corpus, BenchmarkJson.Sha256(bytes), revision);
    BenchmarkJson.WriteNew(args[2], run);
    Console.WriteLine($"Offline evaluation saved; {run.Results.Length} samples; deterministic digest {run.DeterministicResultsSha256}. Real audio/API execution: Not measured.");
    return 0;
}
catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or System.Text.RegularExpressions.RegexMatchTimeoutException)
{
    // Do not print input, credentials, endpoint/query strings, or exception messages.
    Console.Error.WriteLine($"Evaluation rejected ({e.GetType().Name}); check schema, limits and a fresh output path. No raw error details are logged.");
    return 1;
}
