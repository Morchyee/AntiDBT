using System.Text.Json;
var repeats = args.Length > 0 ? int.Parse(args[0]) : 100;
var results = new List<object>();
int failures = 0;
foreach (var (name, scenario) in new (string, Func<Task>)[] {
    ("CounterLateFinally", MergeGateConcurrencyTests.CounterLateFinally),
    ("PhysicalLimitAcrossCancellation", MergeGateConcurrencyTests.PhysicalLimitAcrossCancellation),
    ("RevisionPhysicalLimit", MergeGateConcurrencyTests.RevisionPhysicalLimit),
    ("ReservationSurvivesCancelPending", MergeGateConcurrencyTests.ReservationSurvivesCancelPending) })
{
    var errors = new Dictionary<string, int>(); int passed = 0;
    for (int i = 0; i < repeats; i++)
        try { await MergeGateConcurrencyTests.Run(scenario).WaitAsync(TimeSpan.FromSeconds(20)); passed++; }
        catch (Exception ex) { errors[ex.Message] = errors.GetValueOrDefault(ex.Message) + 1; failures++; }
    results.Add(new { name, repeats, passed, failed = repeats - passed, errors });
}
var json = JsonSerializer.Serialize(new { results, failures }, new JsonSerializerOptions { WriteIndented = true });
Console.WriteLine(json);
if (args.Length > 1) File.WriteAllText(args[1], json);
return failures == 0 ? 0 : 1;
