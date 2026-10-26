extern alias baseline;
extern alias current;

using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NAudio.Wave;
using Old = baseline::AntiDbt;
using New = current::AntiDbt;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly byte[] Packet = CreatePacket(3840, 5606);
    private static long sink;

    private static void Main(string[] args)
    {
        string output = args[0];
        int warmup = int.Parse(args[1], CultureInfo.InvariantCulture);
        int rounds = int.Parse(args[2], CultureInfo.InvariantCulture);
        if (warmup < 1 || rounds < 2) throw new ArgumentOutOfRangeException(nameof(args));
        Directory.CreateDirectory(output);
        WriteJson(output, "environment.json", new
        {
            utc = DateTimeOffset.UtcNow,
            framework = RuntimeInformation.FrameworkDescription,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            logicalProcessors = Environment.ProcessorCount,
            gcServer = GCSettings.IsServerGC,
            gcLatencyMode = GCSettings.LatencyMode.ToString(),
            stopwatchFrequency = Stopwatch.Frequency,
            tieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"),
            tieredPgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO"),
            warmup, rounds,
            packetSha256 = Hash(Packet),
            allocationScope = "managed calling-thread delta and process-wide managed allocated-byte delta; not working set/native allocations; setup and input creation excluded",
            timingScope = "synchronous hot-path operations only; setup, GC and result validation excluded",
            percentile = "nearest rank: sorted[ceil(p * N)-1]; population standard deviation",
            isolation = "same process, alternating baseline/current order each round; no CPU affinity or external-load isolation"
        });
        var parity = CheckParity();
        WriteJson(output, "parity.json", parity);
        Console.WriteLine($"Parity: {parity.Count} exact baseline/current result comparisons passed.");
        var samples = new List<Sample>();
        string[] workloads = ["ring-read-write", "ring-overwrite", "converter-48k16-stereo", "store-existing-update", "store-ordered-append", "store-out-of-order-append"];
        foreach (string workload in workloads)
        {
            for (int i = 0; i < warmup; i++)
            {
                Execute(workload, false);
                Execute(workload, true);
            }
            for (int round = 0; round < rounds; round++)
            {
                bool currentFirst = round % 2 != 0;
                samples.Add(Execute(workload, currentFirst) with { Round = round + 1, Order = 1 });
                samples.Add(Execute(workload, !currentFirst) with { Round = round + 1, Order = 2 });
            }
            Console.WriteLine($"Measured {workload}: {rounds} rounds per version ({warmup} warmups excluded).");
        }
        WriteJson(output, "raw-samples.json", samples);
        var csv = new StringBuilder("workload,variant,round,order,elapsed_ms,thread_allocated_bytes,process_allocated_bytes,gen0,gen1,gen2,checksum\n");
        foreach (var s in samples)
            csv.AppendLine(FormattableString.Invariant($"{s.Workload},{s.Variant},{s.Round},{s.Order},{s.ElapsedMs:R},{s.ThreadAllocatedBytes},{s.ProcessAllocatedBytes},{s.Gen0},{s.Gen1},{s.Gen2},{s.Checksum}"));
        File.WriteAllText(Path.Combine(output, "raw-samples.csv"), csv.ToString());
        var summaries = samples.GroupBy(x => (x.Workload, x.Variant)).Select(group =>
        {
            var times = group.Select(x => x.ElapsedMs).Order().ToArray();
            double mean = times.Average();
            return new
            {
                workload = group.Key.Workload, variant = group.Key.Variant, n = times.Length,
                p50Ms = Percentile(times, .50), p95Ms = Percentile(times, .95), meanMs = mean,
                stddevMs = Math.Sqrt(times.Sum(t => (t - mean) * (t - mean)) / times.Length),
                threadAllocatedBytesMean = group.Average(x => x.ThreadAllocatedBytes),
                threadAllocatedBytesP50 = Percentile(group.Select(x => (double)x.ThreadAllocatedBytes).Order().ToArray(), .5),
                processAllocatedBytesMean = group.Average(x => x.ProcessAllocatedBytes),
                gen0Total = group.Sum(x => x.Gen0), gen1Total = group.Sum(x => x.Gen1), gen2Total = group.Sum(x => x.Gen2)
            };
        }).ToArray();
        WriteJson(output, "summary.json", summaries);
        foreach (var s in summaries)
            Console.WriteLine(FormattableString.Invariant($"{s.workload} {s.variant}: P50={s.p50Ms:F4} P95={s.p95Ms:F4} mean={s.meanMs:F4} stddev={s.stddevMs:F4} ms; thread allocation={s.threadAllocatedBytesMean:F0} B"));
        GC.KeepAlive(sink);
    }

    private static Sample Execute(string workload, bool isCurrent)
    {
        Func<long> operation = Prepare(workload, isCurrent);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long processBytes = GC.GetTotalAllocatedBytes(true);
        long threadBytes = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        long checksum = operation();
        long elapsed = Stopwatch.GetTimestamp() - start;
        long threadDelta = GC.GetAllocatedBytesForCurrentThread() - threadBytes;
        long processDelta = GC.GetTotalAllocatedBytes(true) - processBytes;
        sink ^= checksum;
        return new(workload, isCurrent ? "current" : "baseline", 0, 0,
            elapsed * 1000d / Stopwatch.Frequency, threadDelta, processDelta,
            GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1, GC.CollectionCount(2) - gen2, checksum);
    }

    private static Func<long> Prepare(string workload, bool isCurrent)
    {
        if (workload.StartsWith("ring-", StringComparison.Ordinal))
        {
            bool overwrite = workload == "ring-overwrite";
            if (isCurrent)
            {
                var ring = new New.Windows.PcmRing();
                ring.Write(new byte[638080]);
                return () => RunRing(ring.Write, ring.Read, overwrite);
            }
            else
            {
                var ring = new Old.Windows.PcmRing();
                ring.Write(new byte[638080]);
                return () => RunRing(ring.Write, ring.Read, overwrite);
            }
        }
        if (workload == "converter-48k16-stereo")
        {
            if (isCurrent)
            {
                var converter = new New.Windows.StreamingPcmConverter(new WaveFormat(48000, 16, 2));
                return () => RunConverter(converter.Convert);
            }
            else
            {
                var converter = new Old.Windows.StreamingPcmConverter(new WaveFormat(48000, 16, 2));
                return () => RunConverter(converter.Convert);
            }
        }
        bool update = workload == "store-existing-update";
        bool disorder = workload == "store-out-of-order-append";
        if (isCurrent)
        {
            var store = new New.Core.SubtitleStore(10000);
            long session = store.BeginSession();
            for (int i = 0; i < 2000; i++) store.ApplySource(session, NewSource(i, 1, i));
            var inputs = Enumerable.Range(0, 1000).Select(i => NewSource(update ? i : 2000 + i, update ? 2 : 1, disorder ? 1999 - i : update ? i : 2000 + i)).ToArray();
            return () => { long sum = 0; foreach (var input in inputs) sum += store.ApplySource(session, input)!.Revision; return sum; };
        }
        else
        {
            var store = new Old.Core.SubtitleStore(10000);
            long session = store.BeginSession();
            for (int i = 0; i < 2000; i++) store.ApplySource(session, OldSource(i, 1, i));
            var inputs = Enumerable.Range(0, 1000).Select(i => OldSource(update ? i : 2000 + i, update ? 2 : 1, disorder ? 1999 - i : update ? i : 2000 + i)).ToArray();
            return () => { long sum = 0; foreach (var input in inputs) sum += store.ApplySource(session, input)!.Revision; return sum; };
        }
    }

    // Shared driver delegates invoke the untouched compiled implementation, not an approximation.
    private delegate int WritePcm(ReadOnlySpan<byte> data);
    private delegate byte[] ConvertPcm(ReadOnlySpan<byte> data);
    private static long RunRing(WritePcm write, Func<int, byte[]> read, bool overwrite)
    {
        long sum = 0;
        for (int i = 0; i < 10000; i++)
        {
            sum += write(Packet);
            var bytes = read(overwrite ? 1920 : 3840);
            sum += bytes.Length + bytes[0] + bytes[^1];
        }
        return sum;
    }
    private static long RunConverter(ConvertPcm convert)
    {
        long sum = 0;
        for (int i = 0; i < 2000; i++)
        {
            var bytes = convert(Packet);
            sum += bytes.Length + bytes[0] + bytes[^1];
        }
        return sum;
    }

    private static List<object> CheckParity()
    {
        var checks = new List<object>();
        var random = new Random(5606);
        foreach (int capacity in new[] { 2, 30, 128, 640000 })
        {
            var old = new Old.Windows.PcmRing(capacity);
            var now = new New.Windows.PcmRing(capacity);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int i = 0; i < 1000; i++)
            {
                int length = random.Next(0, Math.Min(capacity, 10000) + 1) * 2;
                byte[] data = new byte[length]; random.NextBytes(data);
                Equal(old.Write(data) == now.Write(data), "ring dropped samples");
                int readLength = random.Next(0, Math.Min(capacity, 10000) + 1) * 2;
                byte[] left = old.Read(readLength), right = now.Read(readLength);
                Equal(left.AsSpan().SequenceEqual(right) && old.Count == now.Count, "ring output/count");
                hash.AppendData(right);
            }
            checks.Add(new { kind = "ring", capacity, operations = 1000, sha256 = Convert.ToHexString(hash.GetHashAndReset()) });
        }
        foreach (int rate in new[] { 8000, 16000, 44100, 48000 })
        foreach (int bits in new[] { 16, 24, 32 })
        foreach (int channels in new[] { 1, 2 })
        {
            var format = new WaveFormat(rate, bits, channels);
            byte[] data = CreatePacket(1001 * format.BlockAlign, rate + bits + channels);
            var old = new Old.Windows.StreamingPcmConverter(format);
            var now = new New.Windows.StreamingPcmConverter(format);
            var output = new List<byte>();
            for (int offset = 0; offset < data.Length;)
            {
                int count = Math.Min((offset % 137) + 1, data.Length - offset);
                byte[] left = old.Convert(data.AsSpan(offset, count)), right = now.Convert(data.AsSpan(offset, count));
                Equal(left.AsSpan().SequenceEqual(right), "fragmented converter bytes");
                output.AddRange(right);
                offset += count;
            }
            Equal(output.ToArray().AsSpan().SequenceEqual(new New.Windows.StreamingPcmConverter(format).Convert(data)), "whole/split converter bytes");
            checks.Add(new { kind = "converter", rate, bits, channels, inputSha256 = Hash(data), outputSha256 = Hash(output.ToArray()), bytes = output.Count });
        }
        foreach (string mode in new[] { "update", "append", "disorder" })
        {
            var old = new Old.Core.SubtitleStore(10000);
            var now = new New.Core.SubtitleStore(10000);
            long a = old.BeginSession(), b = now.BeginSession();
            for (int i = 0; i < 2000; i++) { old.ApplySource(a, OldSource(i, 1, i)); now.ApplySource(b, NewSource(i, 1, i)); }
            for (int i = 0; i < 1000; i++)
            {
                int id = mode == "update" ? i : i + 2000, rev = mode == "update" ? 2 : 1;
                int time = mode == "disorder" ? 1999 - i : id;
                old.ApplySource(a, OldSource(id, rev, time)); now.ApplySource(b, NewSource(id, rev, time));
            }
            string[] left = old.Snapshot().Select(x => $"{x.SegmentId}|{x.Revision}|{x.SourceText}|{x.TranscriptStart.Ticks}").ToArray();
            string[] right = now.Snapshot().Select(x => $"{x.SegmentId}|{x.Revision}|{x.SourceText}|{x.TranscriptStart.Ticks}").ToArray();
            Equal(left.SequenceEqual(right), "store final rows/order");
            checks.Add(new { kind = "store", mode, rows = right.Length, sha256 = Hash(Encoding.UTF8.GetBytes(string.Join('\n', right))) });
        }
        return checks;
    }
    private static Old.Core.AsrResult OldSource(int id, int revision, int time) => new($"s{id:D5}", revision, $"caption {id} revision {revision}", false, TimeSpan.FromSeconds(time), TimeSpan.FromSeconds(time + 1), "en");
    private static New.Core.AsrResult NewSource(int id, int revision, int time) => new($"s{id:D5}", revision, $"caption {id} revision {revision}", false, TimeSpan.FromSeconds(time), TimeSpan.FromSeconds(time + 1), "en");
    private static byte[] CreatePacket(int count, int seed) { byte[] data = new byte[count]; new Random(seed).NextBytes(data); return data; }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static void Equal(bool condition, string reason) { if (!condition) throw new InvalidOperationException($"Baseline/current parity failed: {reason}"); }
    private static double Percentile(double[] values, double percentile) => values[(int)Math.Ceiling(percentile * values.Length) - 1];
    private static void WriteJson(string output, string name, object value) => File.WriteAllText(Path.Combine(output, name), JsonSerializer.Serialize(value, JsonOptions));
    private sealed record Sample(string Workload, string Variant, int Round, int Order, double ElapsedMs, long ThreadAllocatedBytes, long ProcessAllocatedBytes, int Gen0, int Gen1, int Gen2, long Checksum);
}
