using AntiDbt.Core;
using System.Collections.Concurrent;
using System.Threading.Channels;

static class PipelineSessionTests
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(4);
    static readonly AppSettings Settings = new()
    {
        Translation = new() { DebounceMilliseconds = 0, EnableContextualRevision = false }
    };

    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static AsrResult Result(string text, int start = 0, int end = 200) =>
        new("same", 2, text, true, TimeSpan.FromMilliseconds(start), TimeSpan.FromMilliseconds(end), "en");

    static async Task UntilAsync(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(Limit);
        while (!ready()) await Task.Delay(5, deadline.Token);
    }

    sealed class Audio(bool failStart = false) : IAudioSource
    {
        public readonly Channel<AudioChunk> Input = Channel.CreateUnbounded<AudioChunk>();
        public int Starts;
        public string Name => "fixture";
        public Task StartAsync(CancellationToken token)
        {
            Starts++;
            if (failStart) throw new IOException("device unavailable");
            return Task.CompletedTask;
        }
        public void Push(int ms) => Input.Writer.TryWrite(new([1, 0], TimeSpan.FromMilliseconds(ms),
            TimeSpan.FromMilliseconds(200), System.Diagnostics.Stopwatch.GetTimestamp()));
        public IAsyncEnumerable<AudioChunk> ReadChunksAsync(CancellationToken token) => Input.Reader.ReadAllAsync(token);
        public Task StopAsync(CancellationToken token) { Input.Writer.TryComplete(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Provider : IAsrProvider
    {
        public readonly ConcurrentQueue<Stream> Streams = new();
        public IAsrSession CreateSession(AsrConfiguration configuration)
        {
            var stream = new Stream();
            Streams.Enqueue(stream);
            return stream;
        }
    }

    sealed class Stream : IAsrSession
    {
        public readonly Channel<AsrResult> Output = Channel.CreateUnbounded<AsrResult>();
        public volatile bool Rotate;
        public bool Completed;
        public int Sent;
        public bool RotationRequested => Rotate;
        public long DroppedJobs { get; set; }
        public Task ConnectAsync(CancellationToken token) => Task.CompletedTask;
        public Task SendAudioAsync(ReadOnlyMemory<byte> pcm, CancellationToken token)
        {
            Interlocked.Increment(ref Sent);
            return Task.CompletedTask;
        }
        public IAsyncEnumerable<AsrResult> GetResultsAsync(CancellationToken token) => Output.Reader.ReadAllAsync(token);
        public Task CompleteAsync(CancellationToken token)
        {
            Completed = true;
            Output.Writer.TryComplete();
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { Output.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    public static async Task HandoffAsync(bool fault)
    {
        var audio = new Audio();
        var provider = new Provider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new BarrierTranslator(async (request, token) =>
        {
            if (request.Text == "first")
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return "译:" + request.Text;
        });
        await using var p = new CaptionPipeline(audio, provider, translator, Settings)
            { InitialRetryDelay = TimeSpan.FromMilliseconds(5) };
        var states = new ConcurrentQueue<PipelineState>();
        p.StatusChanged += status => states.Enqueue(status.State);
        await p.StartAsync();
        long session = p.UserSessionId;
        var first = provider.Streams.Single();
        audio.Push(0);
        await UntilAsync(() => first.Sent == 1);
        first.Output.Writer.TryWrite(Result("first"));
        await entered.Task.WaitAsync(Limit);
        int changes = fault ? 1 : 12;
        for (int i = 1; i <= changes; i++)
        {
            var stream = provider.Streams.Last();
            stream.DroppedJobs = 2;
            if (fault) stream.Output.Writer.TryComplete(new IOException("transport"));
            else stream.Rotate = true;
            await UntilAsync(() => p.ConnectionEpoch == i + 1);
            Check(stream.Completed != fault, "wrong stream shutdown path");
        }
        var last = provider.Streams.Last();
        audio.Push(5000);
        audio.Push(9000);
        await UntilAsync(() => last.Sent == 2);
        last.Output.Writer.TryWrite(Result("second"));
        last.Output.Writer.TryWrite(Result("third", 200, 400) with { SegmentId = "next" });
        await UntilAsync(() => p.Store.Snapshot().Count == 3);
        Check(p.Store.CurrentSession == session && audio.Starts == 1, "session or capture restarted");
        release.TrySetResult();
        await p.StopAsync().WaitAsync(Limit);
        var rows = p.Store.Snapshot();
        Check(p.Store.CurrentSession == session && rows.All(r => r.SessionId == session && r.TranslationText == "译:" + r.SourceText), "pending translation lost");
        Check(rows[1].AudioStart.TotalMilliseconds == 5000 && rows[1].AudioEnd.TotalMilliseconds == 5200 &&
            rows[2].AudioStart.TotalMilliseconds == 9000 && rows[2].AudioEnd.TotalMilliseconds == 9200, "capture gaps shifted");
        Check(p.PlannedRotations == (fault ? 0 : changes) && !states.Contains(PipelineState.Error) &&
            states.Count(s => s == PipelineState.Retrying) == (fault ? 1 : 0), "incorrect retry budget");
        Check(p.Drops.RecognitionJobs == changes * 2, "lost previous stream drop count");
    }

    public static async Task DeviceAsync(bool startup)
    {
        var audio = new Audio(startup);
        var provider = new Provider();
        await using var p = new CaptionPipeline(audio, provider, new CountingTranslator(), Settings);
        var states = new ConcurrentQueue<PipelineStatus>();
        p.StatusChanged += states.Enqueue;
        await p.StartAsync();
        if (!startup) audio.Input.Writer.TryComplete(new IOException("capture failed"));
        await p.Completion.WaitAsync(Limit);
        Check(provider.Streams.Count == 1 && audio.Starts == 1 && !states.Any(s => s.State == PipelineState.Retrying),
            "device failure retried as network");
        Check(states.Last().State == PipelineState.Error && states.Last().Message.Contains("音频设备"), "wrong device feedback");
    }

    public static async Task DeviceDuringBackoffAsync()
    {
        var audio = new Audio();
        var provider = new Provider();
        await using var p = new CaptionPipeline(audio, provider, new CountingTranslator(), Settings)
            { InitialRetryDelay = TimeSpan.FromMinutes(1), MaxRetryDelay = TimeSpan.FromMinutes(1) };
        var states = new ConcurrentQueue<PipelineStatus>();
        p.StatusChanged += states.Enqueue;
        await p.StartAsync();
        provider.Streams.Single().Output.Writer.TryComplete(new IOException("transport"));
        await UntilAsync(() => states.Any(s => s.State == PipelineState.Retrying));
        audio.Input.Writer.TryComplete(new IOException("device disconnected"));
        await p.Completion.WaitAsync(Limit);
        Check(provider.Streams.Count == 1 && states.Last().State == PipelineState.Error &&
            states.Last().Message.Contains("音频设备"), "device loss failed to interrupt backoff");
    }

    public static async Task DeletionAsync(bool final, bool valid)
    {
        var provider = new Provider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken translationToken = default;
        var translator = new BarrierTranslator(async (request, token) =>
        {
            if (request.SegmentId == "same")
            {
                translationToken = token;
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return "译文";
        });
        await using var p = new CaptionPipeline(new Audio(), provider, translator, Settings);
        await p.StartAsync();
        var writer = provider.Streams.Single().Output.Writer;
        writer.TryWrite(Result("current phrase") with { IsFinal = final });
        await entered.Task.WaitAsync(Limit);
        writer.TryWrite(Result("") with { Revision = valid || final ? 3 : 1, IsDeleted = true, BatchSize = final ? 2 : 1 });
        writer.TryWrite(Result("marker") with { SegmentId = "marker" });
        await UntilAsync(() => p.Store.Snapshot().Any(r => r.SegmentId == "marker"));
        Check(translationToken.IsCancellationRequested == valid, "unexpected translation cancellation state");
        release.TrySetResult();
        await p.StopAsync().WaitAsync(Limit);
        var row = p.Store.Snapshot().SingleOrDefault(r => r.SegmentId == "same");
        Check(valid ? row == null : row?.TranslationText == "译文", "delete and cancellation diverged");
    }

    public static async Task TranslationDropsAsync()
    {
        var store = new SubtitleStore();
        long id = store.BeginSession();
        var blocked = new BarrierTranslator(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return ""; });
        await using var scheduler = new TranslationScheduler(store, blocked, Settings.Translation, "zh");
        for (int i = 0; i < 129; i++)
            scheduler.Schedule(store.ApplySource(id, Result("text " + i) with { SegmentId = i.ToString() })!);
        Check(scheduler.DroppedJobs == 1, "scheduler capacity loss not counted");
    }

    public static void Export()
    {
        CaptionSegment Cue(long session, string id, int start, int end) => new(session, id, 1, id, "", true,
            TimeSpan.FromMilliseconds(start), TimeSpan.FromMilliseconds(end), 0, null, "en");
        var rows = new[] { Cue(2, "restart", 250, 1250), Cue(1, "later", 2000, 4000) with { AudioStart = TimeSpan.FromSeconds(8) }, Cue(1, "early", -10, 3000),
            Cue(1, "tie", 2000, 2000), Cue(1, "gap", 9000, 9500) };
        string[] Times(string text) => text.Split('\n').Where(s => s.Contains("-->")).Select(s => s.Trim().Replace(',', '.')).ToArray();
        var srt = Times(SubtitleExporter.ToSrt(rows));
        Check(srt.SequenceEqual(Times(SubtitleExporter.ToVtt(rows))), "export clocks differ");
        Check(srt.SequenceEqual(new[] { "00:00:00.000 --> 00:00:02.000", "00:00:02.000 --> 00:00:03.000",
            "00:00:03.000 --> 00:00:04.500", "00:00:09.000 --> 00:00:09.500",
            "00:00:09.750 --> 00:00:10.750" }), "invalid cue order: " + string.Join(", ", srt));
    }
}
