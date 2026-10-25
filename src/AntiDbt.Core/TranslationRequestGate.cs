namespace AntiDbt.Core;

// Process-wide physical request accounting. A scheduler owns slot fairness, but
// abandoned provider calls outlive a scheduler during reconfiguration, so the
// hard network cap must not reset with a new scheduler instance.
internal static class TranslationRequestGate
{
    internal const int Limit = 16;

    private static int _outstanding;

    internal static int Outstanding => Volatile.Read(ref _outstanding);

    internal static bool TryEnter()
    {
        if (Interlocked.Increment(ref _outstanding) <= Limit)
            return true;
        Interlocked.Decrement(ref _outstanding);
        return false;
    }

    internal static void Exit() => Interlocked.Decrement(ref _outstanding);
}
