namespace Ripcord.Core.Threading;

/// <summary>
/// Mutual exclusion for a few lines of code shared between the UI thread and a device or network thread. It
/// waits by spinning, never in a wait the UI thread can pump through: a contended <c>lock</c> on the UI thread
/// (a COM single-threaded apartment) keeps dispatching window messages, and XAML then re-enters and fails fast
/// with no managed exception. Every section it guards must be short and must not call out. Not re-entrant: a
/// thread that enters twice spins forever. Not for waiting on work.
/// </summary>
public sealed class SpinGate
{
    private int _held;

    /// <summary>Enter, spinning until free. Dispose the result to leave: <c>using (gate.Enter()) { ... }</c>.</summary>
    public Scope Enter()
    {
        if (Interlocked.CompareExchange(ref _held, 1, 0) != 0)
        {
            var spin = new SpinWait();
            do
            {
                // -1 keeps SpinWait away from Thread.Sleep(1), so a contended entry costs at most a few yields.
                spin.SpinOnce(sleep1Threshold: -1);
            }
            while (Interlocked.CompareExchange(ref _held, 1, 0) != 0);
        }

        return new Scope(this);
    }

    /// <summary>Held until disposed. A ref struct, so it cannot escape the block that entered.</summary>
    public readonly ref struct Scope
    {
        private readonly SpinGate _gate;

        internal Scope(SpinGate gate) => _gate = gate;

        public void Dispose() => Volatile.Write(ref _gate._held, 0);
    }
}
