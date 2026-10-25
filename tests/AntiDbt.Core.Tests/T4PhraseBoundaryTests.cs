using AntiDbt.Core;

internal static class T4PhraseBoundaryTests
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    public static void Run()
    {
        TestPhraseBoundaryAssessment_TailWords();
        TestPhraseBoundaryAssessment_DelimitersAndAbbreviationsAndNumbers();
        TestSelectCut_ProtectedNumbersAndTokens();
        TestStreamingSentenceManager_SilenceDeferralAndBoundedExtension();
        TestStreamingSentenceManager_Precedence();
        TestStreamingSentenceManager_RealTimeRawTextPriority();
        TestStreamingSentenceManager_NoDroppedOrDuplicatedTokens_RapidSpeech();
        TestStreamingSentenceManager_WordTimestampMapping();
        TestStreamingSentenceManager_PrefixConflict();
        TestDeterministicABComparison_ShortPausePrematureCut();
        TestAdaptiveEnergyDetector();
    }

    private static void TestPhraseBoundaryAssessment_TailWords()
    {
        // Conjunctions
        string[] conjunctions = ["because", "and", "or", "but", "so", "although", "while", "since", "if", "that", "plus"];
        foreach (var w in conjunctions)
        {
            var a = PhraseBoundaryEvaluator.Assess($"we did this {w}", "en");
            Check(a.HasUnfinishedTail, $"conjunction '{w}' should be marked as unfinished tail");
            Check(a.ShouldDeferSilence, $"conjunction '{w}' should defer silence");
            Check(!a.IsSentenceFinal, $"conjunction '{w}' must not be sentence final");
        }

        // Prepositions
        string[] prepositions = ["with", "without", "for", "to", "of", "in", "on", "at", "by", "about", "into", "through"];
        foreach (var w in prepositions)
        {
            var a = PhraseBoundaryEvaluator.Assess($"they went {w}", "en");
            Check(a.HasUnfinishedTail, $"preposition '{w}' should be marked as unfinished tail");
            Check(a.ShouldDeferSilence, $"preposition '{w}' should defer silence");
        }

        // Determiners
        string[] determiners = ["the", "a", "an", "this", "that", "these", "my", "your", "their"];
        foreach (var w in determiners)
        {
            var a = PhraseBoundaryEvaluator.Assess($"I saw {w}", "en");
            Check(a.HasUnfinishedTail, $"determiner '{w}' should be marked as unfinished tail");
            Check(a.ShouldDeferSilence, $"determiner '{w}' should defer silence");
        }

        // Auxiliaries
        string[] auxiliaries = ["is", "are", "was", "were", "have", "can", "will", "it's", "i'm"];
        foreach (var w in auxiliaries)
        {
            var a = PhraseBoundaryEvaluator.Assess($"it {w}", "en");
            Check(a.HasUnfinishedTail, $"auxiliary '{w}' should be marked as unfinished tail");
            Check(a.ShouldDeferSilence, $"auxiliary '{w}' should defer silence");
        }

        // Negations
        string[] negations = ["not", "no", "never", "can't", "don't", "won't", "without"];
        foreach (var w in negations)
        {
            var a = PhraseBoundaryEvaluator.Assess($"we do {w}", "en");
            Check(a.HasUnfinishedTail, $"negation '{w}' should be marked as unfinished tail");
            Check(a.ShouldDeferSilence, $"negation '{w}' should defer silence");
        }

        // English clause rules are disabled for non-English languages
        var nonEn = PhraseBoundaryEvaluator.Assess("we did this because", "zh");
        Check(!nonEn.HasUnfinishedTail, "English conjunctions should not trigger unfinished tail on non-English language tag");
    }

    private static void TestPhraseBoundaryAssessment_DelimitersAndAbbreviationsAndNumbers()
    {
        // Unbalanced delimiters
        var unclosedRound = PhraseBoundaryEvaluator.Assess("I said (hello", "en");
        Check(unclosedRound.HasUnbalancedDelimiter, "unclosed '(' must be detected");
        Check(unclosedRound.ShouldDeferSilence, "unclosed '(' should defer silence");

        var unclosedCjk = PhraseBoundaryEvaluator.Assess("会议安排（待定", "zh");
        Check(unclosedCjk.HasUnbalancedDelimiter, "unclosed '（' must be detected in CJK");

        var balanced = PhraseBoundaryEvaluator.Assess("I said (hello)", "en");
        Check(!balanced.HasUnbalancedDelimiter, "balanced delimiters must not be flagged");

        // Abbreviations
        var abbrev = PhraseBoundaryEvaluator.Assess("I met Dr.", "en");
        Check(!abbrev.IsSentenceFinal, "abbreviation 'Dr.' must not be marked sentence final");
        Check(abbrev.HasUnfinishedTail, "abbreviation tail must be flagged as unfinished");
        Check(abbrev.Reason == "abbreviation", "reason must be abbreviation");

        var usAbbrev = PhraseBoundaryEvaluator.Assess("welcome to the U.S.", "en");
        Check(!usAbbrev.IsSentenceFinal, "abbreviation 'U.S.' must not be marked sentence final");

        // Protected numbers / currency / time
        var currency = PhraseBoundaryEvaluator.Assess("total is $15.50", "en");
        Check(!currency.IsSentenceFinal, "number '$15.50' ending with digit must not be marked sentence final");

        var colonTime = PhraseBoundaryEvaluator.Assess("starts at 12:30:", "en");
        Check(colonTime.HasProtectedTail, "trailing colon must be marked protected tail");

        // Sentence final
        var completeEn = PhraseBoundaryEvaluator.Assess("This is complete.", "en");
        Check(completeEn.IsSentenceFinal, "period after regular word must be sentence final");
        Check(!completeEn.ShouldDeferSilence, "sentence final must not defer silence");

        var completeCjk = PhraseBoundaryEvaluator.Assess("这是一个完整的句子。", "zh");
        Check(completeCjk.IsSentenceFinal, "CJK period must be sentence final");
    }

    private static void TestSelectCut_ProtectedNumbersAndTokens()
    {
        // Safe cut checks: never cut inside numbers, currency, time, percentages
        string text = "total cost is $15.50 at 12:30 today";
        int dollarIndex = text.IndexOf('$');
        Check(!PhraseBoundaryEvaluator.IsSafeCut(text, dollarIndex + 1, "en"), "cannot cut between currency and digit");

        // Cut scoring: clause starter after punctuation or conjunction
        string compound = "we discussed the budget, and everyone agreed";
        var cut = PhraseBoundaryEvaluator.SelectCut(compound, compound.Length, "en");
        Check(cut is not null && cut.Value.Score > 0, "compound sentence should produce a positive scoring cut");
        Check(compound[cut!.Value.Index] == ' ', "cut must be at whitespace");

        // Non-spaced text returns null safely
        string cjk = "这是一段没有空格的中文文本";
        var cjkCut = PhraseBoundaryEvaluator.SelectCut(cjk, cjk.Length, "zh");
        Check(cjkCut is null, "non-spaced text must return null cut without error");
    }

    private static void TestStreamingSentenceManager_SilenceDeferralAndBoundedExtension()
    {
        var config = new SentenceConfiguration(
            SilenceMilliseconds: 500,
            EnableSemanticBoundaries: true,
            SemanticSilenceExtensionMilliseconds: 500);

        var manager = new StreamingSentenceManager(config, "en");

        // Partial at 1000ms
        var u1 = manager.Observe("we agree because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        Check(u1.Boundary is null && u1.Results.Single().Text == "we agree because", "partial should emit immediately");

        // At 1500ms: trailing silence is 500ms. Since "because" is an incomplete tail,
        // required silence is 500 + 500 = 1000ms. Silence boundary must be deferred!
        var u2 = manager.Observe("we agree because", TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(500));
        Check(u2.Boundary is null, "silence should be deferred on incomplete conjunction tail");
        Check(u2.Results.Count == 0, "no duplicate partial when text is unchanged");

        // At 2000ms: trailing silence reaches 1000ms. The bounded extension has elapsed.
        // Silence boundary MUST trigger to prevent infinite waiting!
        var u3 = manager.Observe("we agree because", TimeSpan.FromMilliseconds(2000), TimeSpan.FromMilliseconds(1000));
        Check(u3.Boundary == "silence", "silence must trigger after bounded extension expires");
        Check(u3.Results.Single().IsFinal, "result must be final on silence boundary");
        Check(u3.Results.Single().Text == "we agree because", "full text must be finalized");

        // Baseline comparison: with EnableSemanticBoundaries = false, 500ms silence triggers immediately
        var legacyConfig = new SentenceConfiguration(
            SilenceMilliseconds: 500,
            EnableSemanticBoundaries: false);
        var legacyManager = new StreamingSentenceManager(legacyConfig, "en");
        legacyManager.Observe("we agree because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var legacyU2 = legacyManager.Observe("we agree because", TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(500));
        Check(legacyU2.Boundary == "silence", "legacy policy must cut immediately at 500ms silence");
    }

    private static void TestStreamingSentenceManager_Precedence()
    {
        var config = new SentenceConfiguration(
            SilenceMilliseconds: 500,
            EnableSemanticBoundaries: true,
            SemanticSilenceExtensionMilliseconds: 500,
            MaximumSeconds: 9);

        // 1. EOF overrides semantic deferral
        var mEof = new StreamingSentenceManager(config, "en");
        mEof.Observe("we agree because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var uEof = mEof.Observe("we agree because", TimeSpan.FromMilliseconds(1200), TimeSpan.Zero, inputFinished: true);
        Check(uEof.Boundary == "input-finished", "EOF must take precedence over unfinished clause");
        Check(uEof.Results.Single().IsFinal, "EOF must finalize segment");

        // 2. Native endpoint overrides semantic deferral
        var mNative = new StreamingSentenceManager(config, "en");
        mNative.Observe("we agree because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var uNative = mNative.Observe("we agree because", TimeSpan.FromMilliseconds(1200), TimeSpan.Zero, nativeEndpoint: true);
        Check(uNative.Boundary == "native-endpoint", "native endpoint must take precedence over unfinished clause");
        Check(uNative.Results.Single().IsFinal, "native endpoint must finalize segment");

        // 3. Maximum duration overrides semantic deferral
        var mMax = new StreamingSentenceManager(config, "en");
        mMax.Observe("singlewordunfinished", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var uMax = mMax.Observe("singlewordunfinished", TimeSpan.FromMilliseconds(9100), TimeSpan.Zero);
        Check(uMax.Boundary == "maximum-duration", "maximum duration must take precedence over unfinished clause");
        Check(uMax.Results.Any(r => r.IsFinal), "maximum duration must emit final segment");

        var mMaxPhrase = new StreamingSentenceManager(config, "en");
        mMaxPhrase.Observe("we agree because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var uMaxPhrase = mMaxPhrase.Observe("we agree because", TimeSpan.FromMilliseconds(9100), TimeSpan.Zero);
        Check(uMaxPhrase.Boundary is "stable-boundary" or "maximum-duration", "max duration or stable boundary must trigger");
        Check(uMaxPhrase.Results.Any(r => r.IsFinal), "segment must be finalized without waiting");
    }

    private static void TestStreamingSentenceManager_RealTimeRawTextPriority()
    {
        var config = new SentenceConfiguration(
            SilenceMilliseconds: 500,
            EnableSemanticBoundaries: true,
            SemanticSilenceExtensionMilliseconds: 500);

        var manager = new StreamingSentenceManager(config, "en");

        // Partial results must be emitted immediately with every new word
        string[] stream = ["we", "we agree", "we agree that", "we agree that this", "we agree that this works."];
        for (int i = 0; i < stream.Length; i++)
        {
            var update = manager.Observe(stream[i], TimeSpan.FromMilliseconds((i + 1) * 300), TimeSpan.Zero);
            Check(update.Results.Count > 0, $"partial result must be emitted immediately for '{stream[i]}'");
            Check(!update.Results[0].IsFinal || i == stream.Length - 1, "intermediate updates must be partial");
        }
    }

    private static void TestStreamingSentenceManager_NoDroppedOrDuplicatedTokens_RapidSpeech()
    {
        // Stress test 30s and 120s with semantic boundaries enabled, across both reset modes
        foreach (int seconds in new[] { 30, 120 })
        foreach (bool resetSupported in new[] { true, false })
        {
            var config = new SentenceConfiguration(
                SilenceMilliseconds: 500,
                PreferredSeconds: 5,
                MaximumSeconds: 9,
                MaximumCharacters: 120,
                EnableSemanticBoundaries: true,
                SemanticSilenceExtensionMilliseconds: 500);

            var manager = new StreamingSentenceManager(config, "en", resetSupported);
            var finals = new List<AsrResult>();
            var seenRevisions = new Dictionary<string, int>();
            var words = new List<string>();
            string native = "";

            for (int i = 1; i <= seconds * 10; i++)
            {
                string word = $"word{i}";
                words.Add(word);
                native += " " + word;
                var result = manager.Observe(native, TimeSpan.FromMilliseconds(i * 100), TimeSpan.Zero);
                foreach (var row in result.Results)
                {
                    Check(!row.IsDeleted && row.Text.Length > 0, "emitted deleted or empty text");
                    if (seenRevisions.TryGetValue(row.SegmentId, out int rev))
                    {
                        Check(row.Revision > rev, "revision must be strictly monotonic");
                    }
                    seenRevisions[row.SegmentId] = row.Revision;
                    if (row.IsFinal) finals.Add(row);
                }
                if (result.ResetRecognizer) native = "";
            }

            finals.AddRange(manager.Observe(native, TimeSpan.FromSeconds(seconds), TimeSpan.Zero, inputFinished: true).Results.Where(x => x.IsFinal));
            Check(finals.Count >= seconds / 9, "continuous speech must keep generating bounded segments");
            Check(finals.All(x => (x.AudioEnd - x.AudioStart).TotalSeconds <= 9.001), "segment duration exceeded maximum limit");

            string actual = string.Join(" ", finals.Select(x => x.Text)).ToLowerInvariant();
            Check(actual == string.Join(" ", words), "words dropped or duplicated across semantic boundaries");
        }
    }

    private static void TestStreamingSentenceManager_WordTimestampMapping()
    {
        var config = new SentenceConfiguration(
            PreferredSeconds: 2,
            MaximumSeconds: 9,
            EnableSemanticBoundaries: true);

        var manager = new StreamingSentenceManager(config, "en");

        // Seed with a stable boundary
        string text = "first sentence completed and second sentence";
        int cutIndex = text.IndexOf(" and "); // whitespace before 'and'
        var wordStarts = new Dictionary<int, TimeSpan>
        {
            [cutIndex] = TimeSpan.FromMilliseconds(2300)
        };

        // Advance past preferred duration to trigger stable-boundary
        manager.Observe(text, TimeSpan.FromMilliseconds(1500), TimeSpan.Zero, wordStarts: wordStarts);
        var update = manager.Observe(text, TimeSpan.FromMilliseconds(2600), TimeSpan.Zero, wordStarts: wordStarts);

        if (update.Boundary == "stable-boundary")
        {
            var firstFinal = update.Results.First(r => r.IsFinal);
            Check(firstFinal.AudioEnd == TimeSpan.FromMilliseconds(2300), "AudioEnd must map to exact PCM word time");
        }

        // Test missing wordStarts falls back to audioEnd
        var mNoWords = new StreamingSentenceManager(config, "en");
        mNoWords.Observe(text, TimeSpan.FromMilliseconds(1500), TimeSpan.Zero);
        var uNoWords = mNoWords.Observe(text, TimeSpan.FromMilliseconds(2600), TimeSpan.Zero);
        if (uNoWords.Boundary == "stable-boundary")
        {
            var final = uNoWords.Results.First(r => r.IsFinal);
            Check(final.AudioEnd == TimeSpan.FromMilliseconds(2600), "null wordStarts must fall back to audioEnd");
        }
    }

    private static void TestStreamingSentenceManager_PrefixConflict()
    {
        var config = new SentenceConfiguration(EnableSemanticBoundaries: true);
        var manager = new StreamingSentenceManager(config, "en", supportsContextReset: false);

        // Force a split to establish committedPrefix
        manager.Observe("hello world", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        manager.Observe("hello world", TimeSpan.FromMilliseconds(2000), TimeSpan.FromMilliseconds(600)); // silence finalizes "hello world"

        // Next hypothesis replaces the prefix instead of extending it (oscillation)
        var update = manager.Observe("completely different hypothesis", TimeSpan.FromMilliseconds(2500), TimeSpan.Zero);
        // Prefix conflict handled safely: no crash, returns empty or safely resets
        Check(update is not null, "prefix conflict must not throw");
    }

    private static void TestDeterministicABComparison_ShortPausePrematureCut()
    {
        // Compare legacy vs semantic boundaries on the exact short pause fixture:
        // "because" at 1000ms, pause 500ms at 1500ms, then "we agree" at 2000ms with EOF.
        // Legacy cuts after "because" at 1500ms into 2 segments.
        // Semantic defers cut on "because", outputting 1 unified segment "because we agree".

        // 1. Legacy
        var legacyConfig = new SentenceConfiguration(SilenceMilliseconds: 500, EnableSemanticBoundaries: false);
        var legacyManager = new StreamingSentenceManager(legacyConfig, "en");
        var l1 = legacyManager.Observe("because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var l2 = legacyManager.Observe("because", TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(500));
        var l3 = legacyManager.Observe("we agree", TimeSpan.FromMilliseconds(2000), TimeSpan.Zero, inputFinished: true);

        var legacyFinals = l1.Results.Concat(l2.Results).Concat(l3.Results).Where(r => r.IsFinal).ToList();
        Check(legacyFinals.Count == 2, "legacy policy should split into 2 premature segments");
        Check(legacyFinals[0].Text == "because", "legacy segment 1 should be 'because'");
        Check(legacyFinals[1].Text == "we agree", "legacy segment 2 should be 'we agree'");

        // 2. Semantic
        var semanticConfig = new SentenceConfiguration(
            SilenceMilliseconds: 500,
            EnableSemanticBoundaries: true,
            SemanticSilenceExtensionMilliseconds: 500);
        var semanticManager = new StreamingSentenceManager(semanticConfig, "en");
        var s1 = semanticManager.Observe("because", TimeSpan.FromMilliseconds(1000), TimeSpan.Zero);
        var s2 = semanticManager.Observe("because", TimeSpan.FromMilliseconds(1500), TimeSpan.FromMilliseconds(500));
        Check(s2.Boundary is null, "semantic policy must defer silence on 'because'");
        var s3 = semanticManager.Observe("because we agree", TimeSpan.FromMilliseconds(2000), TimeSpan.Zero, inputFinished: true);

        var semanticFinals = s1.Results.Concat(s2.Results).Concat(s3.Results).Where(r => r.IsFinal).ToList();
        Check(semanticFinals.Count == 1, "semantic policy should merge into 1 complete segment");
        Check(semanticFinals[0].Text == "because we agree", "semantic segment should be 'because we agree'");
    }

    private static void TestAdaptiveEnergyDetector()
    {
        var detector = new AdaptiveEnergyDetector(baseThreshold: 0.008, initialNoiseFloor: 0.003, hangoverFrames: 3);

        // Quiet frames: silent
        for (int i = 0; i < 10; i++)
        {
            bool silent = detector.ProcessRms(0.002);
            Check(silent, "quiet frame should be silent");
            Check(!detector.InSpeech, "detector should not be in speech during quiet frames");
        }

        // Speech onset: RMS = 0.02 > onset threshold
        bool speechStart = detector.ProcessRms(0.020);
        Check(!speechStart, "speech onset should not be silent");
        Check(detector.InSpeech, "detector must be in speech after high energy frame");

        // Brief dip: RMS = 0.004 < offset threshold, but within hangover frames
        for (int i = 0; i < 3; i++)
        {
            bool hangover = detector.ProcessRms(0.004);
            Check(!hangover, $"hangover frame {i + 1} must maintain speech status");
            Check(detector.InSpeech, "detector must stay in speech during hangover");
        }

        // Fourth frame of low energy: hangover expired, transitions to silence
        bool silenceAfterHangover = detector.ProcessRms(0.004);
        Check(silenceAfterHangover, "frame after hangover expires must be silent");
        Check(!detector.InSpeech, "detector must leave speech state after hangover");

        // Reset
        detector.ProcessRms(0.020);
        Check(detector.InSpeech, "in speech before reset");
        detector.Reset();
        Check(!detector.InSpeech, "inSpeech must be false after reset");
    }
}
