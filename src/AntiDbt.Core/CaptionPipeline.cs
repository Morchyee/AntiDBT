using System.Collections.Concurrent;
using System.Diagnostics;
namespace AntiDbt.Core;
public enum PipelineState
{
    Stopped, Connecting, Listening, Retrying, Stopping, Error
}
public sealed record PipelineStatus(PipelineState State, string Message, long DroppedChunks = 0);
public sealed record PipelineDropStats(long CaptureChunks, long CaptureSamples, long QueueChunks,
    long FailedSendChunks, long RecognitionJobs, long TranslationJobs);
public sealed class CaptionPipeline : IAsyncDisposable
{
    private readonly IAudioSource _audio; private readonly IAsrProvider _asr; private readonly AppSettings _settings;
    private readonly TranslationScheduler _translations; private readonly BoundedAudioQueue _queue = new(50);
    private CancellationTokenSource? _lifetime; private Task? _capture;
    private volatile bool _stopRequested, _captureEnded, _canDrain; private bool _disposed;
    private readonly SemaphoreSlim _stopGate = new(1, 1); private bool _stopCompleted; private volatile bool _stopAttempted;
    private readonly SemaphoreSlim _disposeGate = new(1, 1); private bool _disposalStarted;
    private readonly ConcurrentDictionary<string, long> _retryCooldowns = new();
    public SubtitleStore Store
    {
        get;
    }
    public LatencyMonitor AsrLatency { get; } = new();
    public LatencyMonitor TranslationLatency => _translations.RequestLatency;
    public LatencyMonitor UiRenderLatency { get; } = new();
    public AudioQueueStats AudioStats => _queue.GetStats();
    public long DroppedAudioChunks => _audio.DroppedChunks + _queue.DroppedChunks;
    private long _retiredRecognitionDrops, _failedSends;
    private IAsrSession? _activeSession;
    public PipelineDropStats Drops
    {
        get
        {
            lock (_resultGate)
                return new(_audio.DroppedChunks, _audio.DroppedSamples, _queue.DroppedChunks,
                    Interlocked.Read(ref _failedSends), _retiredRecognitionDrops + (_activeSession?.DroppedJobs ?? 0),
                    _translations.DroppedJobs);
        }
    }
    public long AudioDiscontinuities => _queue.Discontinuities;
    public TimeSpan StableHealthyPeriod { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMilliseconds(5000);
    public bool ClearStoreOnStart { get; set; }
    public bool TailIncomplete { get; private set; }
    public PipelineTelemetryCollector Telemetry { get; } = new();
    public event Action<PipelineStatus>? StatusChanged;
    public event Action<double>? AudioLevelChanged;
    public Task Completion { get; private set; } = Task.CompletedTask;
    public CaptionPipeline(IAudioSource audio, IAsrProvider asr, ITranslationProvider translator, AppSettings settings, SubtitleStore? store = null)
    {
        _audio = audio;
        _asr = asr;
        _settings = settings;
        Store = store ?? new(settings.MaxHistory);
        _translations = new(Store, translator, settings.Translation, settings.TargetLanguage, Telemetry);
        _translations.Error += message =>
        {
            if (_canDrain && !_stopRequested) Publish(PipelineState.Listening, message);
        };
    }
    public Task StartAsync(CancellationToken token = default)
    {
        // Publish the lifetime and completion together before Stop/Dispose can inspect them.
        if (!_stopGate.Wait(0)) throw new InvalidOperationException("Pipeline is starting or stopping.");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed || _disposalStarted, this);
            if (_lifetime is not null || _stopCompleted)
                throw new InvalidOperationException("Pipeline instances are single use.");
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            Completion = RunAsync(_lifetime.Token);
            return Task.CompletedTask;
        }
        finally { _stopGate.Release(); }
    }
    private void Publish(PipelineState state, string message) => StatusChanged?.Invoke(new(state, message, DroppedAudioChunks));
    private async Task CaptureAsync(CancellationTokenSource run)
    {
        var token = run.Token;
        var zeroDuration = TimeSpan.Zero;
        try
        {
            await foreach (var chunk in _audio.ReadChunksAsync(token))
            {
                double sum = 0;
                bool zero = true;
                for (int i = 0; i + 1 < chunk.Pcm.Length; i += 2)
                {
                    short sample = System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(chunk.Pcm.AsSpan(i));
                    zero &= sample == 0;
                    double value = sample / 32768d;
                    sum += value * value;
                }
                AudioLevelChanged?.Invoke(Math.Sqrt(sum / Math.Max(1, chunk.Pcm.Length / 2)));
                zeroDuration = zero ? zeroDuration + chunk.AudioDuration : TimeSpan.Zero;
                if (!zero || zeroDuration <= TimeSpan.FromSeconds(Math.Clamp(_settings.SilenceSeconds, 1, 60)))
                    _queue.Enqueue(chunk);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            _deviceFault = true;
            run.Cancel();
        }
        finally { _captureEnded = true; }
    }
    private long _userSession, _connectionEpoch, _rotations;
    private readonly object _resultGate = new();
    private ConnectionTimeline? _activeTimeline;
    private TimeSpan _captureCursor;
    private volatile bool _deviceFault;
    private readonly CancellationTokenSource _interruptConnection = new();
    public long UserSessionId => Interlocked.Read(ref _userSession);
    public long ConnectionEpoch => Interlocked.Read(ref _connectionEpoch);
    public long PlannedRotations => Interlocked.Read(ref _rotations);

    private async Task RunAsync(CancellationToken lifetime)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(lifetime, _interruptConnection.Token);
        var token = run.Token;
        bool failed = false;
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested && !_stopRequested)
            {
                var health = new ConnectionHealth();
                bool rotate;
                try
                {
                    rotate = await RunConnectionAsync(health, run);
                }
                catch (Exception error) when (!token.IsCancellationRequested && !_deviceFault)
                {
                    if (health.Stable) failures = 0;
                    if (_stopRequested || _captureEnded || failures >= 10 || IsTerminal(error))
                        throw;
                    var delay = RetryDelay(error, ++failures);
                    Publish(PipelineState.Retrying, $"识别连接中断，正在重试 {failures}/10");
                    // The failed transport is already disposed. Capture can continue
                    // into the bounded queue; pending translations still own their rows.
                    await Task.Delay(delay, token);
                    continue;
                }

                if (!rotate) break;
                Interlocked.Increment(ref _rotations);
                failures = 0;
            }
        }
        catch (Exception) when (_deviceFault || token.IsCancellationRequested) { }
        catch (ProviderException error)
        {
            failed = true;
            Publish(PipelineState.Error, $"{error.Kind}: {error.Message}");
        }
        catch (Exception)
        {
            failed = true;
            Publish(PipelineState.Error, "识别服务异常，请检查 API 权限和网络后重试");
        }
        finally
        {
            _canDrain = false;
            using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _audio.StopAsync(stopDeadline.Token); }
            catch { _deviceFault = true; }
            if (_capture is not null)
            {
                try { await _capture.WaitAsync(stopDeadline.Token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch { _deviceFault = true; }
            }
            if (_deviceFault)
            {
                failed = true;
                Publish(PipelineState.Error, "音频设备异常，请重新连接所选播放设备或在音频设置中改选。");
            }
            if (failed && _stopRequested) TailIncomplete = true;
            if (!lifetime.IsCancellationRequested)
                await DrainTranslationsAsync(lifetime);
            _translations.CancelPending();
            _queue.Clear();
            if (!failed)
                Publish(PipelineState.Stopped, TailIncomplete ? "已停止，尾部字幕可能不完整" : "已停止");
        }
    }

    private sealed class ConnectionHealth
    {
        public volatile bool ReceivedResult;
        public bool Stable;
    }

    private static bool IsTerminal(Exception error) => error is ProviderException
    {
        Kind: ProviderErrorKind.Configuration or ProviderErrorKind.Authentication or ProviderErrorKind.Quota
            or ProviderErrorKind.ModelUnavailable or ProviderErrorKind.UnsupportedLanguage
    };

    private TimeSpan RetryDelay(Exception error, int failures)
    {
        if (error is ProviderException { Kind: ProviderErrorKind.RateLimited, RetryAfter: { } interval })
        {
            if (interval > TimeSpan.FromMinutes(2))
                throw new ProviderException(ProviderErrorKind.RateLimited, $"服务限流冷却时间为 {interval.TotalSeconds:F0} 秒，超出自动重试上限，请稍后手动重试。", interval);
            return interval < TimeSpan.Zero ? TimeSpan.Zero : interval;
        }
        var factor = Math.Pow(2, Math.Min(failures - 1, 4));
        return TimeSpan.FromMilliseconds(Math.Min(MaxRetryDelay.TotalMilliseconds, InitialRetryDelay.TotalMilliseconds * factor));
    }

    private async Task<bool> RunConnectionAsync(ConnectionHealth health, CancellationTokenSource run)
    {
        var token = run.Token;
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var session = _asr.CreateSession(_settings.Asr);
        if (_capture is null) Publish(PipelineState.Connecting, "正在连接识别服务…");
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            await session.ConnectAsync(deadline.Token);
        }
        if (token.IsCancellationRequested || _stopRequested) return false;
        if (_capture is null)
        {
            try { await _audio.StartAsync(token); }
            catch (Exception) when (!token.IsCancellationRequested) { _deviceFault = true; throw; }
            token.ThrowIfCancellationRequested();
            _capture = CaptureAsync(run);
            token.ThrowIfCancellationRequested();
            _userSession = Store.BeginSession(ClearStoreOnStart);
            CaptionDiagnostics.Record("audio", "capture-after-asr-ready");
        }

        var timeline = new ConnectionTimeline(Interlocked.Increment(ref _connectionEpoch), _captureCursor);
        lock (_resultGate)
        {
            _activeSession = session;
            _activeTimeline = timeline;
        }
        _canDrain = true;
        Publish(PipelineState.Listening, "正在聆听系统音频");
        var reader = ReadResultsAsync(session, timeline, connection, health);
        try
        {
            bool rotate = await SendAudioAsync(session, timeline, reader, health, connection.Token);
            if (!rotate && _capture is not null) await _capture;
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(token);
            drain.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                await session.CompleteAsync(drain.Token);
                await reader.WaitAsync(drain.Token);
            }
            catch (OperationCanceledException) when (drain.IsCancellationRequested && !token.IsCancellationRequested)
            {
                TailIncomplete = true;
                connection.Cancel();
            }
            return rotate;
        }
        catch (Exception error) when (!token.IsCancellationRequested && !IsTerminal(error))
        {
            // A broken write may precede the reader's more specific provider
            // error by a few milliseconds. Never retry an authentication failure.
            if (!reader.IsCompleted)
                await Task.WhenAny(reader, Task.Delay(200, token));
            if (reader.IsFaulted) await reader;
            throw;
        }
        finally
        {
            _canDrain = false;
            lock (_resultGate)
            {
                _retiredRecognitionDrops += session.DroppedJobs;
                _activeSession = null;
                _activeTimeline = null;
            }
            _captureCursor = timeline.CaptureEnd;
            connection.Cancel();
            try { await reader.WaitAsync(TimeSpan.FromSeconds(1)); }
            catch { _ = reader.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted); }
        }
    }

    private async Task<bool> SendAudioAsync(IAsrSession session, ConnectionTimeline timeline, Task reader,
        ConnectionHealth health, CancellationToken token)
    {
        long connected = Stopwatch.GetTimestamp(), lastSent = connected;
        while (!_captureEnded || _queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (reader.IsCompleted)
            {
                await reader;
                throw new IOException("Recognition stream ended unexpectedly.");
            }
            if (!_stopRequested)
            {
                if (session.RotationRequested) return true;
                int trimmed = _queue.TrimStale(TimeSpan.FromSeconds(2));
                if (trimmed > 0)
                    Publish(PipelineState.Listening, $"正在聆听系统音频（跳过 {trimmed} 块过期积压）");
            }

            bool synthetic = !_queue.TryDequeue(out var chunk);
            if (synthetic)
            {
                if (_stopRequested || Stopwatch.GetElapsedTime(lastSent) <= TimeSpan.FromSeconds(2))
                {
                    await Task.Delay(20, token);
                    continue;
                }
                chunk = new(new byte[6400], TimeSpan.Zero, TimeSpan.FromMilliseconds(200), Stopwatch.GetTimestamp());
            }
            // Some providers emit their result synchronously from SendAudioAsync.
            timeline.Record(chunk!, synthetic, _queue.Discontinuities);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                try { await session.SendAudioAsync(chunk!.Pcm, deadline.Token); }
                catch
                {
                    if (!synthetic) Interlocked.Increment(ref _failedSends);
                    throw;
                }
            }
            lastSent = Stopwatch.GetTimestamp();
            if (health.ReceivedResult && Stopwatch.GetElapsedTime(connected) >= StableHealthyPeriod)
                health.Stable = true;
            if (_queue.Count > 0)
                await Task.Delay(Math.Clamp((int)chunk.AudioDuration.TotalMilliseconds, 1, 200), token);
        }
        return false;
    }

    private async Task DrainTranslationsAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try { await _translations.FlushAsync(deadline.Token); }
        catch (OperationCanceledException) { TailIncomplete = true; }
    }

    private async Task ReadResultsAsync(IAsrSession session, ConnectionTimeline timeline,
        CancellationTokenSource connection, ConnectionHealth health)
    {
        var token = connection.Token;
        try
        {
            var batch = new List<AsrResult>();
            var ends = new Dictionary<string, TimeSpan>();
            var deleted = new HashSet<string>();
            int expected = 1;
            await foreach (var result in session.GetResultsAsync(token))
            {
                token.ThrowIfCancellationRequested();
                health.ReceivedResult = true;
                var change = timeline.Normalize(result);
                CaptionDiagnostics.Record("asr", change.IsDeleted ? "delete-output" : string.IsNullOrWhiteSpace(change.Text) ? "empty-output" : change.IsFinal ? "final-output" : "partial-output",
                    _userSession, change.SegmentId, change.Revision, change.Text.Length, audioEnd: change.AudioEnd.TotalSeconds, sourceText: change.Text);
                if (batch.Count == 0) expected = Math.Clamp(change.BatchSize, 1, 1024);
                batch.Add(change);
                ends[change.SegmentId] = result.AudioEnd;
                if (batch.Count < expected) continue;
                lock (_resultGate)
                {
                    if (token.IsCancellationRequested || !ReferenceEquals(_activeTimeline, timeline)) return;
                    var applied = Store.ApplySources(_userSession, batch, deleted);
                    foreach (var id in deleted) _translations.CancelSegment(_userSession, id);
                    foreach (var segment in applied)
                        _translations.Schedule(timeline.WithLatency(segment, ends[segment.SegmentId], AsrLatency));
                }
                batch.Clear();
                ends.Clear();
                deleted.Clear();
            }
            if (batch.Count != 0) throw new InvalidDataException("Incomplete recognition batch.");
        }
        catch
        {
            try { connection.Cancel(); } catch (ObjectDisposedException) { }
            throw;
        }
    }
    public void SetTranslationMode(TranslationMode mode) => _translations.SetMode(mode);
    public Task<int> BackfillAsync(IReadOnlyList<CaptionSegment> rows, CancellationToken token) =>
        _translations.BackfillAsync(rows, token);

    public void ResetTranslationErrors() => _translations.ResetTerminalError();
    public bool RetryTranslation(long session, string segmentId, int revision)
    {
        if (_stopRequested || session != Store.CurrentSession)
            return false;

        var snapshot = Store.Snapshot();
        CaptionSegment? target = null;
        bool hasNewerRevision = false;

        foreach (var row in snapshot)
        {
            if (row.SessionId == session && row.SegmentId == segmentId)
            {
                if (row.Revision == revision && row.IsFinal)
                {
                    target = row;
                }
                else if (row.Revision > revision)
                {
                    hasNewerRevision = true;
                }
            }
        }

        if (target is null || hasNewerRevision || string.IsNullOrWhiteSpace(target.SourceText))
            return false;

        // Normal successful rows or rows without error cannot be retried
        if (target.TranslationText.Length > 0 || string.IsNullOrEmpty(target.TranslationError))
            return false;

        // Check provider rate limit cooldown
        if (_translations.IsRateLimited(out var remaining))
        {
            Publish(PipelineState.Listening, $"翻译服务限流中，请等待冷却时间结束（剩余 {Math.Ceiling(remaining.TotalSeconds)} 秒）");
            return false;
        }

        // Check provider terminal errors
        if (_translations.HasTerminalError(out var terminalKind))
        {
            Publish(PipelineState.Listening, $"翻译服务配置异常 ({terminalKind})，请先修改配置或凭据后再试");
            return false;
        }

        // Cooldown check (2 seconds per segment)
        string cooldownKey = $"{session}:{segmentId}";
        long now = Stopwatch.GetTimestamp();
        if (_retryCooldowns.TryGetValue(cooldownKey, out var lastRetryTicks))
        {
            if (Stopwatch.GetElapsedTime(lastRetryTicks, now) < TimeSpan.FromSeconds(2))
                return false;
        }

        _retryCooldowns[cooldownKey] = now;

        if (!Store.ClearTranslationError(session, segmentId, revision))
            return false;

        try
        {
            _translations.Schedule(target with { TranslationError = null });
            return true;
        }
        catch
        {
            return false;
        }
    }
    public Task StopAsync(CancellationToken token) => StopAsync(StopReason.UserStop, token);
    public async Task StopAsync(StopReason reason = StopReason.UserStop, CancellationToken token = default)
    {
        await _stopGate.WaitAsync(token);
        try
        {
            if (_stopCompleted || Completion.IsCompleted)
            {
                _stopCompleted = true;
                return;
            }
            if (_lifetime is null)
            {
                _stopCompleted = true;
                return;
            }
            _stopAttempted = true;
            _stopRequested = true;
            if (reason is StopReason.Reconfigure or StopReason.Shutdown)
            {
                Publish(PipelineState.Stopping, reason == StopReason.Reconfigure ? "正在切换配置并停止旧会话…" : "正在停止…");
                _lifetime.Cancel();
                _translations.CancelPending();
                if (reason == StopReason.Reconfigure)
                {
                    _translations.ResetTerminalError();
                    Store.BeginSession(false);
                }
                using var quickDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                quickDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await _audio.StopAsync(quickDeadline.Token);
                    await Completion.WaitAsync(quickDeadline.Token);
                    try { await _translations.FlushAsync(quickDeadline.Token); } catch { }
                    _stopCompleted = true;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Pipeline reconfiguration stop timed out before background session completion.");
                }
                return;
            }

            // Cancellation can synchronously publish Stopped. Announce Stopping first.
            Publish(PipelineState.Stopping, "正在停止并处理尾部字幕…");
            // No reader can drain a connection that is still starting or backing off.
            if (!_canDrain)
            {
                if (_capture is not null) TailIncomplete = true;
                _interruptConnection.Cancel();
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await _audio.StopAsync(deadline.Token);
                await Completion.WaitAsync(deadline.Token);
                _stopCompleted = true;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                TailIncomplete = true;
                _lifetime.Cancel();
                using var drainTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                drainTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await Completion.WaitAsync(drainTimeout.Token);
                    _stopCompleted = true;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException("Pipeline stop timed out before background session completion.");
                }
            }
            _translations.CancelPending();
            try { await _translations.FlushAsync(deadline.Token); } catch { }
        }
        finally { _stopGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        await _disposeGate.WaitAsync();
        try
        {
            if (_disposed)
                return;
            await _stopGate.WaitAsync();
            try { _disposalStarted = true; }
            finally { _stopGate.Release(); }
            _lifetime?.Cancel();

            Exception? stopEx = null;
            if (Completion.IsCompleted)
            {
                _stopCompleted = true;
            }
            else if (!_stopCompleted && !_stopAttempted)
            {
                try
                {
                    await StopAsync(StopReason.Shutdown);
                }
                catch (Exception ex)
                {
                    stopEx = ex;
                }
            }

            Exception? audioEx = null;
            try
            {
                await _audio.DisposeAsync();
            }
            catch (Exception ex)
            {
                audioEx = ex;
            }

            Exception? transEx = null;
            try
            {
                await _translations.DisposeAsync();
            }
            catch (Exception ex)
            {
                transEx = ex;
            }

            if (audioEx is not null)
                throw audioEx;
            if (transEx is not null)
                throw transEx;

            if (Completion.IsCompleted)
            {
                _disposed = true;
                _stopCompleted = true;
                _lifetime?.Dispose();
                _interruptConnection.Dispose();
                if (stopEx is not null && stopEx is not TimeoutException)
                    throw stopEx;
            }
            else
            {
                throw new TimeoutException("Pipeline DisposeAsync timed out; background session remains active.", stopEx);
            }
        }
        finally { _disposeGate.Release(); }
    }
}
