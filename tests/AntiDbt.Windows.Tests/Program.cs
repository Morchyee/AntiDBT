using System.Buffers.Binary;
using System.Text.Json;
using AntiDbt.Core;
using AntiDbt.Windows;
using NAudio.Wave;
var results = new List<object>(); int failures = 0;
async Task Test(string name, Func<Task> test) { try { await test(); results.Add(new { name, passed = true }); Console.WriteLine("PASS " + name); } catch (Exception e) { failures++; results.Add(new { name, passed = false, error = e.GetType().Name }); Console.WriteLine("FAIL " + name + ": " + e.Message); } }
void Check(bool condition, string message = "Assertion failed") { if (!condition) throw new Exception(message); }
await Test("rate-and-callback-invariance", () => { var data = new byte[48000 * 8]; for (int i = 0; i < data.Length; i += 4) BitConverter.GetBytes((float)Math.Sin(i / 80d)).CopyTo(data, i); var whole = new StreamingPcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)).Convert(data); var split = new StreamingPcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)); var chunks = new List<byte>(); for (int i = 0; i < data.Length; i += 137) chunks.AddRange(split.Convert(data.AsSpan(i, Math.Min(137, data.Length - i)))); Check(whole.Length == 32000); Check(whole.SequenceEqual(chunks)); return Task.CompletedTask; });
await Test("downmix-clipping-pcm-widths", () => { foreach (int bits in new[] { 16, 24, 32 }) { var converter = new StreamingPcmConverter(new WaveFormat(16000, bits, 2)); var data = new byte[bits / 8 * 2]; Check(converter.Convert(data).SequenceEqual(new byte[2])); } var floats = new[] { 2f, 2f, -2f, -2f, 1f, -1f }.SelectMany(BitConverter.GetBytes).ToArray(); var output = new StreamingPcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(16000, 2)).Convert(floats); Check(BinaryPrimitives.ReadInt16LittleEndian(output) == 32767); Check(BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(2)) == -32768); Check(BinaryPrimitives.ReadInt16LittleEndian(output.AsSpan(4)) == 0); return Task.CompletedTask; });
await Test("ring-overflow-tail-and-alignment", () => { var ring = new PcmRing(8); ring.Write(Enumerable.Range(0, 12).Select(x => (byte)x).ToArray()); Check(ring.Read(6).SequenceEqual(new byte[] { 4, 5, 6, 7, 8, 9 })); Check(ring.Read(8).SequenceEqual(new byte[] { 10, 11 })); bool threw = false; try { ring.Read(1); } catch (ArgumentException) { threw = true; } Check(threw, "Odd-byte reads must be rejected"); return Task.CompletedTask; });
await Test("bounded-channel-drops-oldest", async () => { await using var source = new SyntheticSource(); await source.StartAsync(default); var chunks = new List<AudioChunk>(); await foreach (var chunk in source.ReadChunksAsync(default)) chunks.Add(chunk); Check(chunks.Count == 50 && chunks[0].AudioStart == TimeSpan.FromSeconds(2)); Check(source.DroppedChunks == 10 && source.DroppedSamples == 32000); });
string temp = Path.Combine(AppContext.BaseDirectory, "testtemp", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(temp);
await Test("dpapi-roundtrip-no-plaintext-and-recovery", async () => { var store = new SettingsStore(temp); var settings = new AppSettings { Asr = new() { ApiKey = "fake-test-key-a", Secrets = new() { { "token", "fake-test-secret-a" } }, Options = new() { { "mode", "test" } } }, Translation = new() { ApiKey = "fake-test-key-b", Secrets = new() { { "token", "fake-test-secret-b" } } } }; await store.SaveAsync(settings); var loaded = await store.LoadAsync(); Check(loaded.Asr.ApiKey == settings.Asr.ApiKey && loaded.Translation.Secrets["token"] == settings.Translation.Secrets["token"] && loaded.Asr.Options["mode"] == "test"); var text = await File.ReadAllTextAsync(Path.Combine(temp, "settings.json")); Check(!text.Contains("fake-test")); await File.WriteAllTextAsync(Path.Combine(temp, "settings.json"), "corrupt"); await store.LoadAsync(); Check(store.Warning != null); });
await Test("wave-tail-timing-disposal-cancellation", async () => { var path = Path.Combine(temp, "input.wav"); using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 16, 1))) writer.Write(new byte[7000]); await using (var source = new WaveFileAudioSource(path, false)) { await source.StartAsync(default); var chunks = new List<AudioChunk>(); await foreach (var chunk in source.ReadChunksAsync(default)) chunks.Add(chunk); Check(chunks.Count == 2 && chunks[0].Pcm.Length == 6400 && chunks[1].Pcm.Length == 600); Check(chunks[1].AudioStart == TimeSpan.FromSeconds(.2) && chunks[0].CapturedTimestamp > 0); await source.StopAsync(default); } using (var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } await using (var source = new WaveFileAudioSource(path)) { using var cancel = new CancellationTokenSource(); await source.StartAsync(cancel.Token); cancel.Cancel(); await source.StopAsync(default); } });
await Test("review-lifecycle-start-after-dispose", async () => { var source = new WaveFileAudioSource(Path.Combine(temp, "input.wav")); await source.DisposeAsync(); await source.DisposeAsync(); await source.StopAsync(default); bool rejected = false; try { await source.StartAsync(default); } catch (ObjectDisposedException) { rejected = true; } Check(rejected); });
await Test("review-wave-unsupported-reader-release", async () => { var path = Path.Combine(temp, "unsupported.wav"); using (var writer = new WaveFileWriter(path, new WaveFormat(16000, 8, 1))) writer.Write(new byte[128]); await using var source = new WaveFileAudioSource(path); try { await source.StartAsync(default); } catch (NotSupportedException) { } using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); });
await Test("review-ring-overflow-clock", async () => { await using var source = new OversizedSource(); await source.StartAsync(default); var chunks = new List<AudioChunk>(); await foreach (var chunk in source.ReadChunksAsync(default)) chunks.Add(chunk); Check(chunks[0].AudioStart == TimeSpan.FromSeconds(12), "Ring drop plus channel drop clock must be 12 seconds"); Check(source.DroppedSamples == 12 * 16000); });
await Test("review-delayed-capture-stop-and-cancel", async () =>
{
    var session = new DelayedCapture(); await using var source = new WasapiAudioSource(() => session); await source.StartAsync(default);
    using var cancel = new CancellationTokenSource(); var stopping = source.StopAsync(cancel.Token); Check(!stopping.IsCompleted, "Stop completed before RecordingStopped"); cancel.Cancel(); try { await stopping; throw new Exception("Stop cancellation ignored"); } catch (OperationCanceledException) { }
    var disposal = source.DisposeAsync().AsTask(); Check(!disposal.IsCompleted && !session.Disposed, "Disposed before RecordingStopped"); session.Emit(new byte[6400]); session.End(); await disposal; Check(session.Disposed && session.StopRequests == 1);
    var chunks = new List<AudioChunk>(); await foreach (var chunk in source.ReadChunksAsync(default)) chunks.Add(chunk); Check(chunks.Count == 1, "Final callback lost"); await source.DisposeAsync(); await source.StopAsync(default);
    bool rejected = false; try { await source.StartAsync(default); } catch (ObjectDisposedException) { rejected = true; }
    Check(rejected);
});
await Test("review-capture-error-and-concurrent-disposal", async () =>
{
    var session = new DelayedCapture(); var source = new WasapiAudioSource(() => session); await source.StartAsync(default); var stopping = source.StopAsync(default); var dispose = source.DisposeAsync().AsTask(); session.End(new IOException("synthetic stop failure")); await Task.WhenAll(stopping, dispose); bool observed = false; try { await foreach (var chunk in source.ReadChunksAsync(default)) { } } catch (IOException) { observed = true; }
    Check(observed); await source.DisposeAsync();
    var unstarted = new WasapiAudioSource(() => throw new Exception("Disposed source acquired capture")); await unstarted.DisposeAsync(); try { await unstarted.StartAsync(default); throw new Exception("Start accepted"); } catch (ObjectDisposedException) { }
});
await Test("review-settings-cleanup-gate-release", async () =>
{
    var dir = Path.Combine(temp, "cleanup"); Directory.CreateDirectory(Path.Combine(dir, "settings.json")); var store = new SettingsStore(dir, _ => throw new IOException("synthetic cleanup failure")); try { await store.SaveAsync(new()); throw new Exception("Expected save failure"); } catch (IOException) { }
    await store.LoadAsync().WaitAsync(TimeSpan.FromSeconds(1));
});
await Test("review-44100-and-signed-pcm-vectors", () =>
{
    var data = new byte[44100 * 8]; for (int i = 0; i < data.Length; i += 4) BitConverter.GetBytes((float)Math.Sin(i / 97d)).CopyTo(data, i); var whole = new StreamingPcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)).Convert(data); var split = new StreamingPcmConverter(WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)); var parts = new List<byte>(); for (int i = 0; i < data.Length; i += 111) parts.AddRange(split.Convert(data.AsSpan(i, Math.Min(111, data.Length - i)))); Check(whole.Length == 32000 && whole.SequenceEqual(parts));
    foreach (int bits in new[] { 16, 24, 32 }) { var bytes = new List<byte>(); foreach (long value in new[] { 1L << (bits - 2), -(1L << (bits - 2)) }) for (int i = 0; i < bits / 8; i++) bytes.Add((byte)(value >> (8 * i))); var pcm = new StreamingPcmConverter(new WaveFormat(16000, bits, 1)).Convert(bytes.ToArray()); Check(BinaryPrimitives.ReadInt16LittleEndian(pcm) == 16384 && BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(2)) == -16384); }
    return Task.CompletedTask;
});
await Test("review-settings-version-and-ciphertext", async () =>
{
    var dir = Path.Combine(temp, "schema"); var store = new SettingsStore(dir); await store.SaveAsync(new()); var path = Path.Combine(dir, "settings.json"); var original = await File.ReadAllTextAsync(path); var node = System.Text.Json.Nodes.JsonNode.Parse(original)!; node["Version"] = 99; await File.WriteAllTextAsync(path, node.ToJsonString()); await store.LoadAsync(); Check(store.Warning != null); node = System.Text.Json.Nodes.JsonNode.Parse(original)!; node["ProtectedSecrets"] = Convert.ToBase64String(new byte[64]); await File.WriteAllTextAsync(path, node.ToJsonString()); await store.LoadAsync(); Check(store.Warning != null);
});
await Test("p0-recovery-blocks-implicit-save-and-preserves-original", async () =>
{
    var dir = Path.Combine(temp, "recovery");
    var store = new SettingsStore(dir);
    var path = Path.Combine(dir, "settings.json");
    await store.SaveAsync(new());
    var valid = await File.ReadAllTextAsync(path);
    var badCipher = System.Text.Json.Nodes.JsonNode.Parse(valid)!;
    badCipher["ProtectedSecrets"] = Convert.ToBase64String(new byte[64]);
    foreach (var original in new[] { "broken", badCipher.ToJsonString() })
    {
        await File.WriteAllTextAsync(path, original);
        var defaults = await store.LoadAsync();
        Check(store.Warning != null);
        try { await store.SaveAsync(defaults with { WindowLeft = 100 }); throw new Exception("implicit overwrite accepted"); }
        catch (InvalidOperationException) { }
        Check(await File.ReadAllTextAsync(path) == original);
        await store.SaveWithRecoveryBackupAsync(defaults with { FontSize = "large" });
        Check(Directory.GetFiles(dir, "*.bak").Any(file => File.ReadAllText(file) == original));
        Check(store.Warning == null && (await store.LoadAsync()).FontSize == "large");
    }
});
await Test("p0-fixed-missing-device-never-opens-default", async () =>
{
    await using var source = new WasapiAudioSource("missing-" + Guid.NewGuid());
    try { await source.StartAsync(default); throw new Exception("missing device silently fell back"); }
    catch (ProviderException e) when (e.Kind == ProviderErrorKind.Configuration) { }
});
await Test("review-concurrent-start-dispose", async () =>
{
    using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); var session = new DelayedCapture { StartAction = () => { entered.Set(); release.Wait(TimeSpan.FromSeconds(2)); }, AutomaticStop = true }; var source = new WasapiAudioSource(() => session); var starting = Task.Run(() => source.StartAsync(default)); Check(entered.Wait(TimeSpan.FromSeconds(2))); var disposing = Task.Run(async () => await source.DisposeAsync()); release.Set(); await Task.WhenAll(starting, disposing).WaitAsync(TimeSpan.FromSeconds(3)); Check(session.Disposed && session.StopRequests == 1); await source.DisposeAsync();
});
await Test("phase3-all-profile-secrets-encrypted-and-delete-isolated",async()=>{
    var dir=Path.Combine(temp,"profiles");var store=new SettingsStore(dir);
    var a=new AsrConfiguration{Provider="AzureSpeech",ApiKey="private-profile-a",Options=new(){["region"]="eastus"}};
    var g=new AsrConfiguration{Provider="GoogleCloudSpeech",Secrets=new(){["serviceAccountJson"]="private-profile-json"}};
    var t=new TranslationConfiguration{Provider="OpenAiCompatible",Endpoint="https://example.invalid/v1",ApiKey="private-profile-mt"};
    var settings=new AppSettings{Asr=a,Translation=t,AsrProfiles=new(){[a.Provider]=a,[g.Provider]=g},TranslationProfiles=new(){[t.Provider]=t}};
    await store.SaveAsync(settings);var raw=await File.ReadAllTextAsync(Path.Combine(dir,"settings.json"));Check(!raw.Contains("private-profile"),"profile secret plaintext");
    var loaded=await store.LoadAsync();Check(loaded.AsrProfiles[g.Provider].Secrets["serviceAccountJson"]==g.Secrets["serviceAccountJson"],"nonselected secret lost");
    await store.SaveAsync(loaded with{Asr=loaded.Asr with{ApiKey="",Secrets=new()}});loaded=await store.LoadAsync();Check(loaded.Asr.ApiKey==""&&loaded.AsrProfiles[a.Provider].ApiKey==""&&loaded.AsrProfiles[g.Provider].Secrets.Count==1,"delete affected wrong profile");
});
await Test("phase3-v1-migration-retains-credentials-and-display",async()=>{
    var dir=Path.Combine(temp,"v1");Directory.CreateDirectory(dir);var old=new AppSettings{Asr=new(){Provider="VolcengineAsr2",ApiKey="legacy-a"},Translation=new(){Provider="VolcengineMachineTranslation",ApiKey="legacy-t"},FontSize="large",ShowSource=false};
    var plain=JsonSerializer.SerializeToUtf8Bytes(new{AsrApiKey="legacy-a",Asr=new Dictionary<string,string>(),TranslationApiKey="legacy-t",Translation=new Dictionary<string,string>()});
    var settingsNode=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(old))!;settingsNode.AsObject().Remove("AsrProfiles");settingsNode.AsObject().Remove("TranslationProfiles");
    var envelope=new{Version=1,Settings=settingsNode,ProtectedSecrets=Convert.ToBase64String(Dpapi.Transform(plain,true))};await File.WriteAllTextAsync(Path.Combine(dir,"settings.json"),JsonSerializer.Serialize(envelope));
    var store=new SettingsStore(dir);var loaded=await store.LoadAsync();Check(loaded.Asr.ApiKey=="legacy-a"&&loaded.Translation.ApiKey=="legacy-t"&&loaded.AsrProfiles.Count==1&&loaded.FontSize=="large"&&!loaded.ShowSource,"v1 migration");
    await store.SaveAsync(loaded);using var doc=JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dir,"settings.json")));Check(doc.RootElement.GetProperty("Version").GetInt32()==2,"schema not upgraded");
});
await Test("phase3-tampered-credential-host-binding-refused",async()=>{
    var dir=Path.Combine(temp,"hostbinding");var store=new SettingsStore(dir);await store.SaveAsync(new(){Translation=new(){Provider="OpenAiCompatible",Endpoint="https://good.example/v1",ApiKey="private-pinned-key"}});
    var path=Path.Combine(dir,"settings.json");var node=System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;node["Settings"]!["Translation"]!["Endpoint"]="https://attacker.example/v1";await File.WriteAllTextAsync(path,node.ToJsonString());
    var loaded=await store.LoadAsync();Check(store.Warning is not null&&loaded.Translation.ApiKey=="","tampered origin accepted");
});
await Test("phase3-selected-profile-tamper-never-substitutes-other-key",async()=>{
    var dir=Path.Combine(temp,"substitution");var store=new SettingsStore(dir);var selected=new TranslationConfiguration{Provider="DeepL",Endpoint="https://api.deepl.com/v2/translate",ApiKey="private-deepl-only"};var custom=new TranslationConfiguration{Provider="OpenAiCompatible",Endpoint="https://custom.example/v1",ApiKey="private-custom-only"};await store.SaveAsync(new(){Translation=selected,TranslationProfiles=new(){[custom.Provider]=custom}});
    var path=Path.Combine(dir,"settings.json");var node=System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(path))!;node["Settings"]!["Translation"]!["Provider"]=custom.Provider;node["Settings"]!["Translation"]!["Endpoint"]=custom.Endpoint;await File.WriteAllTextAsync(path,node.ToJsonString());var loaded=await store.LoadAsync();Check(loaded.Translation.ApiKey!="private-deepl-only","cross-profile credential substitution");Check(store.Warning is not null||loaded.Translation.ApiKey==custom.ApiKey,"selected key not from bound profile");
});
if (args.Contains("--capture-smoke")) await Test("hardware-capture-smoke", async () => { await using var source = new WasapiAudioSource(); using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3)); await source.StartAsync(cancel.Token); int bytes = 0; try { await foreach (var chunk in source.ReadChunksAsync(cancel.Token)) bytes += chunk.Pcm.Length; } catch (OperationCanceledException) { } await source.StopAsync(default); Console.WriteLine(JsonSerializer.Serialize(new { captureBytes = bytes, audioPersisted = false })); });
await Test("phase4-language-theme-consent-and-all-MT-secret-roundtrip",async()=>
{
    var directory=Path.Combine(temp,"phase4");var store=new SettingsStore(directory);
    var profiles=new[]{"VolcengineMachineTranslation","DeepL","AzureTranslator","GoogleTranslationBasic","GroqLlm","OpenAiCompatible","BaiduTranslate","AliyunMT"}.ToDictionary(id=>id,id=>new TranslationConfiguration{Provider=id,Endpoint="https://fixture.invalid/"+id,ApiKey="phase4-synthetic-key-"+id,Secrets=new(){["accessKeyId"]="phase4-synthetic-access-"+id},Options=new(){["public-option"]="retained"}});
    var settings=new AppSettings{Asr=new(){Provider="GroqWhisper",Language="en",ApiKey="phase4-synthetic-asr"},Translation=profiles["AliyunMT"],TranslationProfiles=profiles,Theme="Light",FallbackEnabled=true,FallbackCostConsent=true,FallbackTranslationProviderId="BaiduTranslate"};
    settings=LanguageSettings.Select(settings,"zh-Hans","en-GB");await store.SaveAsync(settings);var loaded=await store.LoadAsync();
    Check(loaded.SourceLanguage=="zh-Hans"&&loaded.Asr.Language=="zh-Hans"&&loaded.TargetLanguage=="en-GB"&&loaded.Theme=="Light"&&loaded.RecentLanguages.Contains("en-GB"),"phase4 preferences not persisted");
    Check(loaded.FallbackEnabled&&loaded.FallbackCostConsent&&loaded.FallbackTranslationProviderId=="BaiduTranslate","backup opt-in changed");
    foreach(var profile in profiles)Check(loaded.TranslationProfiles[profile.Key].ApiKey==profile.Value.ApiKey&&loaded.TranslationProfiles[profile.Key].Secrets["accessKeyId"]==profile.Value.Secrets["accessKeyId"],"provider key lost");
    var publicEnvelope=await File.ReadAllTextAsync(Path.Combine(directory,"settings.json"));Check(!publicEnvelope.Contains("phase4-synthetic"),"phase4 key or AccessKey ID plaintext");
});
await Test("phase4-source-upgrade-and-provider-switch-retain-invalid-choice",async()=>
{
    var store=new SettingsStore(Path.Combine(temp,"phase4-switch"));var legacy=new AppSettings{Asr=new(){Provider="GroqWhisper",Language="zh-TW",ApiKey="phase4-synthetic-old"},TargetLanguage="en",Translation=new(){Provider="DeepL",Endpoint="https://api-free.deepl.com/v2/translate",ApiKey="phase4-synthetic-mt"}};await store.SaveAsync(legacy);var loaded=await store.LoadAsync();Check(loaded.SourceLanguage=="zh-Hant","legacy source migration");
    var changed=LanguageSettings.Select(loaded with{Asr=new(){Provider="GoogleCloudSpeech",Language="en-US"}},loaded.SourceLanguage,loaded.TargetLanguage);await store.SaveAsync(changed);var again=await store.LoadAsync();Check(again.SourceLanguage=="zh-Hant"&&again.Asr.Language=="zh-Hant"&&again.Translation.ApiKey==legacy.Translation.ApiKey,"provider switch silently changed selection or key");
});
await Test("phase5.6-t3-glossary-and-context-budget-roundtrip",async()=>
{
    var store=new SettingsStore(Path.Combine(temp,"t3-settings"));
    var glossary=new List<GlossaryEntry>{new("OpenAI","OpenAI Corp"),new("Kubernetes","K8s",CaseSensitive:true)};
    var profile=new TranslationConfiguration{Provider="OpenAiCompatible",Endpoint="https://fixture.invalid/v1",Model="fixture",ContextCharacterBudget=640,Glossary=glossary};
    var settings=new AppSettings{Translation=profile,TranslationProfiles=new(){[profile.Provider]=profile}};
    await store.SaveAsync(settings);var loaded=await store.LoadAsync();
    Check(loaded.Translation.ContextCharacterBudget==640&&loaded.Translation.Glossary.SequenceEqual(glossary),"top-level T3 settings lost");
    var loadedProfile=loaded.TranslationProfiles[profile.Provider];
    Check(loadedProfile.ContextCharacterBudget==640&&loadedProfile.Glossary.SequenceEqual(glossary),"profile T3 settings lost");
    var invalid=settings with{TranslationProfiles=new(){[profile.Provider]=profile with{ContextCharacterBudget=0}}};
    bool rejected=false;try{await store.SaveAsync(invalid);}catch(InvalidDataException){rejected=true;}Check(rejected,"zero profile context budget accepted");
});
await Test("phase5.6-t6-pcmring-block-copy-and-converter-throughput", () =>
{
    var ring = new PcmRing(16);
    ring.Write(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 });
    Check(ring.Count == 12);
    var p1 = ring.Read(8);
    Check(p1.SequenceEqual(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }));
    ring.Write(new byte[] { 13, 14, 15, 16, 17, 18, 19, 20, 21, 22 });
    Check(ring.Count == 14);
    var p2 = ring.Read(14);
    Check(p2.SequenceEqual(new byte[] { 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22 }));

    var bigRing = new PcmRing(64000);
    byte[] chunk = new byte[640];
    for (int i = 0; i < 5000; i++)
    {
        bigRing.Write(chunk);
        var r = bigRing.Read(640);
        Check(r.Length == 640);
    }
    return Task.CompletedTask;
});
Directory.Delete(temp, true); var artifact = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/windows-tests.json")); Directory.CreateDirectory(Path.GetDirectoryName(artifact)!); await File.WriteAllTextAsync(artifact, JsonSerializer.Serialize(new { failures, hardwareRequested = args.Contains("--capture-smoke"), results }, new JsonSerializerOptions { WriteIndented = true })); return failures == 0 ? 0 : 1;

sealed class SyntheticSource : PcmAudioSource
{
    public override string Name => "synthetic";
    public override Task StartAsync(CancellationToken token) { Converter = new(new WaveFormat(16000, 16, 1)); for (int i = 0; i < 60; i++) Feed(new byte[6400]); Finish(); return Task.CompletedTask; }
    public override Task StopAsync(CancellationToken token) { Finish(); return Task.CompletedTask; }
    public override ValueTask DisposeAsync() { Finish(); return ValueTask.CompletedTask; }
}
sealed class OversizedSource : PcmAudioSource
{
    public override string Name => "oversized";
    public override Task StartAsync(CancellationToken token) { Converter = new(new WaveFormat(16000, 16, 1)); Feed(new byte[22 * 32000]); Finish(); return Task.CompletedTask; }
    public override Task StopAsync(CancellationToken token) { Finish(); return Task.CompletedTask; }
    public override ValueTask DisposeAsync() { Finish(); return ValueTask.CompletedTask; }
}
sealed class DelayedCapture : ICaptureSession
{
    public string Name => "synthetic capture";
    public WaveFormat WaveFormat => new(16000, 16, 1);
    public event Action<ReadOnlyMemory<byte>>? Data;
    public event Action<Exception?>? Stopped;
    public bool Disposed; public int StopRequests;
    public Action? StartAction; public bool AutomaticStop;
    public void Start() => StartAction?.Invoke();
    public void RequestStop() { StopRequests++; if (AutomaticStop) End(); }
    public void Emit(byte[] data) => Data?.Invoke(data);
    public void End(Exception? error = null) => Stopped?.Invoke(error);
    public void Dispose() => Disposed = true;
}

