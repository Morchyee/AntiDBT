using System.Diagnostics;
using AntiDbt.Core;

internal sealed record T3CaseResult(string Name, bool Passed, string? Error);

internal static class T3ContextGlossaryTests
{
    public static async Task<IReadOnlyList<T3CaseResult>> RunAllAsync()
    {
        var results = new List<T3CaseResult>();

        async Task Run(string name, Func<Task> test)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await test().WaitAsync(TimeSpan.FromSeconds(20));
                results.Add(new T3CaseResult($"{name} ({stopwatch.ElapsedMilliseconds} ms)", true, null));
            }
            catch (Exception ex)
            {
                results.Add(new T3CaseResult($"{name} ({stopwatch.ElapsedMilliseconds} ms)", false, ex.Message));
            }
        }

        await Run("T3/GlossaryWholeWordAndCaseFolding", () => { GlossaryWholeWordAndCaseFolding(); return Task.CompletedTask; });
        await Run("T3/GlossaryCaseSensitiveProtection", () => { GlossaryCaseSensitiveProtection(); return Task.CompletedTask; });
        await Run("T3/GlossaryMultiwordAndSymbols", () => { GlossaryMultiwordAndSymbols(); return Task.CompletedTask; });
        await Run("T3/GlossaryFingerprintVersioning", () => { GlossaryFingerprintVersioning(); return Task.CompletedTask; });
        await Run("T3/GlossaryDuplicateSourceLastWins", () => { GlossaryDuplicateSourceLastWins(); return Task.CompletedTask; });
        await Run("T3/TerminologyDeduplicatesAcrossFields", () => { TerminologyDeduplicatesAcrossFields(); return Task.CompletedTask; });
        await Run("T3/ContextRespectsCharacterBudget", () => { ContextRespectsCharacterBudget(); return Task.CompletedTask; });
        await Run("T3/ContextKeepsChronologicalOrder", () => { ContextKeepsChronologicalOrder(); return Task.CompletedTask; });
        await Run("T3/ContextPrioritizesTermBearingSentence", () => { ContextPrioritizesTermBearingSentence(); return Task.CompletedTask; });
        await Run("T3/ContextTruncatesOversizedNearest", () => { ContextTruncatesOversizedNearest(); return Task.CompletedTask; });
        await Run("T3/ContextZeroCountAndBudget", () => { ContextZeroCountAndBudget(); return Task.CompletedTask; });
        await Run("T3/ContextFingerprintSensitivity", () => { ContextFingerprintSensitivity(); return Task.CompletedTask; });
        await Run("T3/CacheKeyVersioning", () => { CacheKeyVersioning(); return Task.CompletedTask; });
        await Run("T3/SchedulerCarriesMatchedGlossary", SchedulerCarriesMatchedGlossary);
        await Run("T3/SchedulerAppliesContextBudget", SchedulerAppliesContextBudget);
        await Run("T3/SchedulerKeepsCacheHitForStableInput", SchedulerKeepsCacheHitForStableInput);
        await Run("T3/ContextCrossSessionIsolation", () => { ContextCrossSessionIsolation(); return Task.CompletedTask; });
        await Run("T3/GlossaryCandidateIgnoredUntilConfirmed", () => { GlossaryCandidateIgnoredUntilConfirmed(); return Task.CompletedTask; });
        await Run("T3/GlossaryBudgetLimitsMatchCountAndChars", () => { GlossaryBudgetLimitsMatchCountAndChars(); return Task.CompletedTask; });
        await Run("T3/ContextWordBoundaryTruncation", () => { ContextWordBoundaryTruncation(); return Task.CompletedTask; });
        await Run("T3/LateSlowResponsePreservesSourceVersionQualification", LateSlowResponsePreservesSourceVersionQualification);
        await Run("T3/DeterministicContextGlossaryABComparison", DeterministicContextGlossaryABComparison);

        return results;
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static void GlossaryWholeWordAndCaseFolding()
    {
        var glossary = new UserGlossary([
            new GlossaryEntry("OpenAI", "开放人工智能"),
            new GlossaryEntry("AI", "人工智能")
        ]);

        Check(glossary.Match("OpenAIer").Count == 0, "OpenAI matched inside OpenAIer");
        Check(glossary.Match("xAI").Count == 0, "AI matched inside xAI");
        Check(glossary.Match("OPENAI").Single().Target == "开放人工智能", "case-insensitive match failed");
        Check(glossary.Match("OpenAI的模型").Single().Source == "OpenAI", "Latin term adjacent to CJK did not match");
        Check(glossary.Match("We use AI.").Single().Source == "AI", "standalone AI did not match");
        Check(glossary.Match("OpenAI and AI").Count == 2, "both glossary terms should match");
    }

    private static void GlossaryCaseSensitiveProtection()
    {
        var glossary = new UserGlossary([
            new GlossaryEntry("iPhone", "iPhone", CaseSensitive: true)
        ]);

        Check(glossary.Match("iphone").Count == 0, "case-sensitive term matched lowercase text");
        Check(glossary.Match("IPHONE").Count == 0, "case-sensitive term matched uppercase text");
        Check(glossary.Match("iPhone").Single().Target == "iPhone", "case-sensitive exact match lost target casing");
    }

    private static void GlossaryMultiwordAndSymbols()
    {
        var glossary = new UserGlossary([
            new GlossaryEntry("Visual Studio", "VS"),
            new GlossaryEntry("C++", "C++")
        ]);

        var matches = glossary.Match("I use visual studio and C++.");
        Check(matches.Count == 2, $"expected two matches, got {matches.Count}");
        Check(matches.Any(x => x.Source == "Visual Studio") && matches.Any(x => x.Source == "C++"),
            "multiword or symbol term was not matched");
    }

    private static void GlossaryFingerprintVersioning()
    {
        var a = new UserGlossary([
            new GlossaryEntry("OpenAI", "开放人工智能"),
            new GlossaryEntry("Kubernetes", "K8s")
        ]);
        var b = new UserGlossary([
            new GlossaryEntry("Kubernetes", "K8s"),
            new GlossaryEntry("OpenAI", "开放人工智能")
        ]);
        var changedTarget = new UserGlossary([
            new GlossaryEntry("OpenAI", "Open AI"),
            new GlossaryEntry("Kubernetes", "K8s")
        ]);
        var changedCase = new UserGlossary([
            new GlossaryEntry("OpenAI", "开放人工智能", CaseSensitive: true),
            new GlossaryEntry("Kubernetes", "K8s")
        ]);

        Check(a.Fingerprint == b.Fingerprint, "fingerprint must not depend on entry order");
        Check(a.Fingerprint != changedTarget.Fingerprint, "target change did not change fingerprint");
        Check(a.Fingerprint != changedCase.Fingerprint, "case-sensitivity change did not change fingerprint");
        Check(UserGlossary.Empty.Fingerprint == new UserGlossary([]).Fingerprint, "empty glossary fingerprint is not stable");
    }

    private static void GlossaryDuplicateSourceLastWins()
    {
        var glossary = new UserGlossary([
            new GlossaryEntry("OpenAI", "开放人工智能"),
            new GlossaryEntry("openai", "OpenAI 公司")
        ]);

        Check(glossary.Entries.Count == 1, "case-folded duplicate sources were not consolidated");
        Check(glossary.Match("OpenAI")[0].Target == "OpenAI 公司", "later duplicate glossary entry did not win");
    }

    private static void TerminologyDeduplicatesAcrossFields()
    {
        var service = new TerminologyService([
            new GlossaryEntry("OpenAI", "开放人工智能"),
            new GlossaryEntry("Kubernetes", "K8s")
        ]);

        var matches = service.MatchAll("OpenAI runs on Kubernetes.", "We use OpenAI.", "Kubernetes", null);
        Check(matches.Count == 2, $"expected deduplicated matches, got {matches.Count}");
        Check(matches.Select(x => x.Source).SequenceEqual(new[] { "Kubernetes", "OpenAI" }),
            "terminology matches were not deterministic");
    }

    private sealed record Fixture(SubtitleStore Store, long Session, CaptionSegment Current, string[] Previous);

    private static Fixture BuildFixture(IReadOnlyList<string> previous, string currentText)
    {
        var store = new SubtitleStore();
        long session = store.BeginSession();
        for (int i = 0; i < previous.Count; i++)
            Add(store, session, $"p{i}", previous[i], i);
        var current = Add(store, session, "current", currentText, previous.Count);
        return new Fixture(store, session, current, previous.ToArray());
    }

    private static CaptionSegment Add(SubtitleStore store, long session, string id, string text, int index)
    {
        var row = store.ApplySource(session, new AsrResult(id, 1, text, true,
            TimeSpan.FromMilliseconds(index * 1000), TimeSpan.FromMilliseconds(index * 1000 + 900), "en"));
        return row ?? throw new Exception($"fixture source {id} was rejected");
    }

    private static string Filler(string prefix, int length)
    {
        if (prefix.Length >= length) return prefix[..length];
        return prefix + new string('x', length - prefix.Length);
    }

    private static void ContextRespectsCharacterBudget()
    {
        var previous = Enumerable.Range(0, 10)
            .Select(i => Filler($"{i:D2} ", 140))
            .ToArray();
        var fixture = BuildFixture(previous, "current sentence.");
        var selection = TranslationContextSelector.Select(fixture.Store.Snapshot(), fixture.Current, 4, 250);

        Check(selection.CharacterCount <= 250, $"context used {selection.CharacterCount} characters");
        Check(selection.Sentences.Count is >= 1 and <= 4, "context sentence count was not bounded");
        Check(selection.Sentences[^1] == previous[^1], "nearest sentence was not retained");
        Check(selection.Sentences.Sum(x => x.Length) <= 250, "joined context exceeded its budget");
    }

    private static void ContextKeepsChronologicalOrder()
    {
        var previous = new[] { "one.", "two.", "three.", "four.", "five." };
        var fixture = BuildFixture(previous, "current.");
        var selection = TranslationContextSelector.Select(fixture.Store.Snapshot(), fixture.Current, 4, 1200);

        Check(selection.Sentences.SequenceEqual(previous.Skip(1)), "context was not emitted in transcript order");
    }

    private static void ContextPrioritizesTermBearingSentence()
    {
        var term = Filler("Kubernetes ", 100);
        var recent2 = Filler("recent two ", 100);
        var recent3 = Filler("recent three ", 100);
        var nearest = Filler("nearest ", 130);
        var fixture = BuildFixture([term, recent2, recent3, nearest], "current.");
        var glossary = new UserGlossary([new GlossaryEntry("Kubernetes", "K8s")]);

        var withTerms = TranslationContextSelector.Select(fixture.Store.Snapshot(), fixture.Current, 4, 260, glossary);
        var withoutTerms = TranslationContextSelector.Select(fixture.Store.Snapshot(), fixture.Current, 4, 260);

        Check(withTerms.Sentences.Contains(term), "term-bearing sentence was not selected");
        Check(withTerms.Sentences.SequenceEqual(new[] { term, nearest }), "term priority did not preserve transcript order");
        Check(!withoutTerms.Sentences.Contains(term), "term sentence should not fit without priority");
        Check(withTerms.CharacterCount <= 260, "term-priority context exceeded its budget");
    }

    private static void ContextTruncatesOversizedNearest()
    {
        var nearest = Filler("nearest ", 400);
        var fixture = BuildFixture([nearest], "current.");
        var selection = TranslationContextSelector.Select(fixture.Store.Snapshot(), fixture.Current, 4, 80);

        Check(selection.Sentences.Count == 1, "oversized nearest sentence was dropped");
        Check(selection.Sentences[0].Length <= 80, "oversized nearest sentence exceeded the budget");
        Check(nearest.EndsWith(selection.Sentences[0], StringComparison.Ordinal),
            "oversized context should retain the fragment nearest to the current sentence");
    }

    private static void ContextZeroCountAndBudget()
    {
        var fixture = BuildFixture(["alpha.", "beta."], "current.");
        var snapshot = fixture.Store.Snapshot();

        Check(TranslationContextSelector.Select(snapshot, fixture.Current, 0, 1200).Sentences.Count == 0,
            "zero sentence count returned context");
        Check(TranslationContextSelector.Select(snapshot, fixture.Current, 3, 0).Sentences.Count == 0,
            "zero character budget returned context");
        Check(TranslationContextSelector.Select(snapshot, fixture.Current, 3, -10).Sentences.Count == 0,
            "negative character budget returned context");
    }

    private static void ContextFingerprintSensitivity()
    {
        string baseline = ContextFingerprint.Compute(["alpha.", "beta."], null);
        Check(baseline == ContextFingerprint.Compute(["alpha.", "beta."], null), "context fingerprint was not deterministic");
        Check(baseline != ContextFingerprint.Compute(["beta.", "alpha."], null), "context order did not change fingerprint");
        Check(baseline != ContextFingerprint.Compute(["alpha.", "beta."], "gamma."), "lookahead did not change fingerprint");
        Check(ContextFingerprint.Compute([], null) != ContextFingerprint.Compute([], ""), "null and empty lookahead were conflated");
    }

    private static void CacheKeyVersioning()
    {
        string glossary = new UserGlossary([new GlossaryEntry("OpenAI", "开放人工智能")]).Fingerprint;
        string otherGlossary = new UserGlossary([new GlossaryEntry("OpenAI", "Open AI")]).Fingerprint;

        string baseline = TranslationCacheKey.Compute("en", "zh", "OpenAI works.", ["alpha."], null, glossary);
        Check(baseline == TranslationCacheKey.Compute("en", "zh", "OpenAI works.", ["alpha."], null, glossary),
            "cache key was not deterministic");
        Check(baseline != TranslationCacheKey.Compute("en", "zh", "OpenAI works.", ["beta."], null, glossary),
            "context change did not change cache key");
        Check(baseline != TranslationCacheKey.Compute("en", "zh", "OpenAI works.", ["alpha."], null, otherGlossary),
            "glossary change did not change cache key");
        Check(baseline != TranslationCacheKey.Compute("en", "zh", "OpenAI runs.", ["alpha."], null, glossary),
            "source change did not change cache key");
        Check(baseline != TranslationCacheKey.Compute("en", "ja", "OpenAI works.", ["alpha."], null, glossary),
            "target language change did not change cache key");
        Check(baseline.StartsWith(TranslationCacheKey.Version + ":", StringComparison.Ordinal),
            "cache key was not versioned");
    }

    private static async Task SchedulerCarriesMatchedGlossary()
    {
        var fixture = BuildFixture(["We use Kubernetes.", "Unrelated history."], "OpenAI works.");
        using var fake = new ScriptedTranslator();
        var config = new TranslationConfiguration
        {
            Provider = "DeepL",
            DebounceMilliseconds = 0,
            ContextSentences = 4,
            EnableContextAwareTranslation = true,
            Glossary =
            [
                new GlossaryEntry("OpenAI", "开放人工智能"),
                new GlossaryEntry("Kubernetes", "K8s"),
                new GlossaryEntry("AI", "人工智能")
            ]
        };
        await using var scheduler = new TranslationScheduler(fixture.Store, fake, config, "zh");

        scheduler.Schedule(fixture.Current);
        var env = await fake.NextAsync();
        Check(env.Request.Glossary.Select(x => x.Source).SequenceEqual(new[] { "Kubernetes", "OpenAI" }),
            $"unexpected glossary matches: [{string.Join(", ", env.Request.Glossary.Select(x => x.Source))}]");
        Check(!env.Request.Glossary.Any(x => x.Source == "AI"), "AI matched inside OpenAI");
        Check(env.Request.Context.Contains("We use Kubernetes."), "context did not carry the glossary term source");
        fake.Complete(env, "OpenAI 可用。");
        await scheduler.FlushAsync(CancellationToken.None);
    }

    private static async Task SchedulerAppliesContextBudget()
    {
        var term = Filler("Kubernetes ", 100);
        var recent2 = Filler("recent two ", 100);
        var recent3 = Filler("recent three ", 100);
        var nearest = Filler("nearest ", 130);
        var fixture = BuildFixture([term, recent2, recent3, nearest], "current.");
        using var fake = new ScriptedTranslator();
        var config = new TranslationConfiguration
        {
            Provider = "DeepL",
            DebounceMilliseconds = 0,
            ContextSentences = 4,
            ContextCharacterBudget = 260,
            Glossary = [new GlossaryEntry("Kubernetes", "K8s")]
        };
        await using var scheduler = new TranslationScheduler(fixture.Store, fake, config, "zh");

        scheduler.Schedule(fixture.Current);
        var env = await fake.NextAsync();
        Check(env.Request.Context.Contains(term), "scheduler ignored term-priority context");
        Check(env.Request.Context.SequenceEqual(new[] { term, nearest }), "scheduler context order or budget was wrong");
        Check(env.Request.Context.Sum(x => x.Length) <= 260, "scheduler exceeded the context budget");
        fake.Complete(env, "当前。");
        await scheduler.FlushAsync(CancellationToken.None);
    }

    private static async Task SchedulerKeepsCacheHitForStableInput()
    {
        var store = new SubtitleStore();
        long session = store.BeginSession();
        var first = Add(store, session, "first", "same source.", 0);
        var second = Add(store, session, "second", "same source.", 1);
        using var fake = new ScriptedTranslator { AutoResponder = request => "译:" + request.Text };
        var config = new TranslationConfiguration
        {
            DebounceMilliseconds = 0,
            ContextSentences = 0,
            EnableContextAwareTranslation = false,
            Glossary = []
        };
        await using var scheduler = new TranslationScheduler(store, fake, config, "zh");

        scheduler.Schedule(first);
        await scheduler.FlushAsync(CancellationToken.None);
        scheduler.Schedule(second);
        await scheduler.FlushAsync(CancellationToken.None);

        Check(fake.CapturedRequests.Count == 1, $"stable input caused {fake.CapturedRequests.Count} provider calls");
        Check(store.Snapshot().All(x => x.TranslationText == "译:same source."), "cache hit did not translate the second row");
    }

    private static void ContextCrossSessionIsolation()
    {
        var store = new SubtitleStore();
        long session1 = store.BeginSession();
        var s1_p0 = Add(store, session1, "s1_p0", "session 1 text.", 0);
        long session2 = store.BeginSession();
        var s2_p0 = Add(store, session2, "s2_p0", "session 2 text.", 0);
        var s2_current = Add(store, session2, "s2_current", "session 2 current.", 1);

        var selection = TranslationContextSelector.Select(store.Snapshot(), s2_current, 4, 1200);
        Check(selection.Sentences.Count == 1, $"expected 1 context sentence, got {selection.Sentences.Count}");
        Check(selection.Sentences[0] == "session 2 text.", "session 1 leaked into session 2 context");
        Check(selection.Items is not null && selection.Items.All(x => x.SegmentId == "s2_p0"), "cross-session metadata leaked");
    }

    private static void GlossaryCandidateIgnoredUntilConfirmed()
    {
        var unconfirmed = new GlossaryEntry("AutoCandidate", "机器候选") { IsConfirmed = false, Origin = "candidate" };
        var confirmed = new GlossaryEntry("ConfirmedTerm", "已确认术语") { IsConfirmed = true, Origin = "user" };
        var glossary = new UserGlossary([unconfirmed, confirmed]);

        Check(glossary.Entries.Count == 1, "unconfirmed candidate was included in active glossary");
        Check(glossary.Match("AutoCandidate is present.").Count == 0, "unconfirmed candidate matched");
        Check(glossary.Match("ConfirmedTerm is present.").Count == 1, "confirmed term did not match");
    }

    private static void GlossaryBudgetLimitsMatchCountAndChars()
    {
        var entries = Enumerable.Range(0, 30)
            .Select(i => new GlossaryEntry($"Term{i:D2}", $"译名{i:D2}"))
            .ToArray();
        var service = new TerminologyService(entries);

        string sample = string.Join(" ", entries.Select(x => x.Source));
        var bounded = service.MatchBounded(10, 100, sample);

        Check(bounded.Count <= 10, $"bounded match count was {bounded.Count}");
        Check(bounded.Sum(x => x.Source.Length + x.Target.Length) <= 100, "bounded match chars exceeded budget");
    }

    private static void ContextWordBoundaryTruncation()
    {
        // SafeTail snaps to word boundary
        string text = "Alpha beta gamma delta epsilon.";
        // Slicing inside 'gamma' should cleanly snap to 'delta epsilon.'
        var (cutTail, truncatedTail) = TranslationContextSelector.SafeTail(text, 18);
        Check(truncatedTail, "expected tail truncation");
        Check(!cutTail.StartsWith("mma"), $"cut started in the middle of a word: {cutTail}");
        Check(cutTail == "delta epsilon.", $"expected 'delta epsilon.', got '{cutTail}'");

        // SafeHead snaps to word boundary
        string headText = "First second third fourth fifth.";
        string cutHead = TranslationContextSelector.SafeHead(headText, 15);
        Check(cutHead == "First second", $"expected 'First second', got '{cutHead}'");
    }

    private static async Task LateSlowResponsePreservesSourceVersionQualification()
    {
        var store = new SubtitleStore();
        long session = store.BeginSession();
        var initial = store.ApplySource(session, new AsrResult("seg1", 1, "initial text", true, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"))!;

        using var fake = new ScriptedTranslator();
        var config = new TranslationConfiguration
        {
            DebounceMilliseconds = 0,
            ContextSentences = 0
        };
        await using var scheduler = new TranslationScheduler(store, fake, config, "zh");
        scheduler.Schedule(initial);

        var env = await fake.NextAsync();
        // In the meantime, source is corrected, bumping SourceVersion
        var corrected = store.ApplySource(session, new AsrResult("seg1", 2, "corrected text", true, TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"))!;
        Check(corrected.SourceVersion > initial.SourceVersion, "SourceVersion was not bumped on correction");

        // Late response arrives with old translation
        fake.Complete(env, "旧译文");
        await scheduler.FlushAsync(CancellationToken.None);

        var snap = store.Snapshot().Single(x => x.SegmentId == "seg1");
        Check(snap.TranslationText != "旧译文", "late slow translation with stale SourceVersion overwrote updated source");
    }

    private static async Task DeterministicContextGlossaryABComparison()
    {
        var storeA = new SubtitleStore();
        long sessionA = storeA.BeginSession();
        var p0A = Add(storeA, sessionA, "p0", "We run Kubernetes clusters.", 0);
        var p1A = Add(storeA, sessionA, "p1", "OpenAI models are connected.", 1);
        var curA = Add(storeA, sessionA, "cur", "Docker containers deploy smoothly.", 2);

        using var fakeA = new ScriptedTranslator { AutoResponder = req => "Legacy:" + req.Text };
        var configA = new TranslationConfiguration
        {
            DebounceMilliseconds = 0,
            ContextSentences = 0,
            Glossary = []
        };
        await using var schedA = new TranslationScheduler(storeA, fakeA, configA, "zh");
        schedA.Schedule(curA);
        await schedA.FlushAsync(CancellationToken.None);

        var reqA = fakeA.CapturedRequests.Single().Request;
        Check(reqA.Context.Count == 0, "legacy config had context");
        Check(reqA.Glossary.Count == 0, "legacy config had glossary");

        var storeB = new SubtitleStore();
        long sessionB = storeB.BeginSession();
        var p0B = Add(storeB, sessionB, "p0", "We run Kubernetes clusters.", 0);
        var p1B = Add(storeB, sessionB, "p1", "OpenAI models are connected.", 1);
        var curB = Add(storeB, sessionB, "cur", "Docker containers deploy smoothly.", 2);

        using var fakeB = new ScriptedTranslator { AutoResponder = req => "Contextual:" + req.Text };
        var configB = new TranslationConfiguration
        {
            Provider = "DeepL",
            DebounceMilliseconds = 0,
            ContextSentences = 4,
            ContextCharacterBudget = 1200,
            Glossary = [
                new GlossaryEntry("Kubernetes", "K8s"),
                new GlossaryEntry("Docker", "容器平台")
            ]
        };
        await using var schedB = new TranslationScheduler(storeB, fakeB, configB, "zh");
        schedB.Schedule(curB);
        await schedB.FlushAsync(CancellationToken.None);

        var reqB = fakeB.CapturedRequests.Single().Request;
        Check(reqB.Context.Count == 2, $"expected 2 context sentences, got {reqB.Context.Count}");
        Check(reqB.ContextSnapshot is not null && reqB.ContextSnapshot.Items.Count == 2, "context snapshot missing in reqB");
        Check(reqB.Glossary.Any(g => g.Source == "Docker"), "Docker glossary term missing");
        Check(reqB.Glossary.Any(g => g.Source == "Kubernetes"), "Kubernetes glossary term from context missing");
    }
}
