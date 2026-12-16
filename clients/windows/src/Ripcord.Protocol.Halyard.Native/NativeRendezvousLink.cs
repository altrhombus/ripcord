using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Ripcord.Protocol.Halyard.Discovery;

namespace Ripcord.Protocol.Halyard.Native;

/// <summary>One of our rendezvous legs as the engine bound it, for an OFFER.</summary>
/// <param name="LocalPort">The bound port: our LOCAL candidate's.</param>
/// <param name="Reflexive">What STUN said the NAT presents for it, when a server answered.</param>
/// <param name="EndpointIndependent">
/// Whether the NAT maps consistently (a console elsewhere can reach the reflexive address); null when only one
/// server answered.
/// </param>
public readonly record struct RendezvousLeg(int LocalPort, (string Address, int Port)? Reflexive, bool? EndpointIndependent);

/// <summary>
/// The account route's bridge between the session thread, which owns the engine client, and the cloud half, which
/// runs the signaling: the Mac's <c>RendezvousLink</c>.
///
/// <para>
/// The cloud half is given this once the session has bound its control leg (<see cref="ControlLeg"/>, what our
/// OFFER advertises). It asks the session thread to open the association (<see cref="BeginAsync"/>) and to
/// register on it (<see cref="RegisterAsync"/>), each a job the thread runs against the client, and then lets the
/// session go on to its connect (<see cref="Proceed"/>), handing over the A/V leg's negotiation and what must stay
/// alive for the stream: the cloud session it joined. Or it gives up (<see cref="Abandon"/>).
/// </para>
/// </summary>
public sealed class NativeRendezvousLink
{
    private readonly BlockingCollection<Job> _jobs = new();
    private string? _closed;

    internal NativeRendezvousLink(RendezvousLeg controlLeg) => ControlLeg = controlLeg;

    /// <summary>Our control leg: its port and reflexive address go in our OFFER and ACCEPT.</summary>
    public RendezvousLeg ControlLeg { get; }

    /// <summary>
    /// After our OFFER, before our ACCEPT: aim the control leg at the console's chosen candidate and put our Init
    /// on the wire (<c>ripcord_client_rendezvous_begin</c>).
    /// </summary>
    public Task BeginAsync(
        IPEndPoint console, ReadOnlyMemory<byte> localHashedId, ReadOnlyMemory<byte> consoleHashedId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(console);
        if (console.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("The engine reaches consoles over IPv4 only.", nameof(console));
        }

        if (localHashedId.Length != 20 || consoleHashedId.Length != 20)
        {
            throw new ArgumentException("Both signaling ids must be 20 bytes.");
        }

        var job = new Begin(console, localHashedId.ToArray(), consoleHashedId.ToArray());
        return Post(job, job.Done.Task, cancellationToken);
    }

    /// <summary>
    /// <c>/sess/rgst</c> on the session's own association, under the seed the console published. Null when it
    /// registered, or the reason it did not.
    /// </summary>
    public Task<string?> RegisterAsync(ReadOnlyMemory<byte> seed, string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(accountId);
        var job = new Register(seed.ToArray(), accountId);
        return Post(job, job.Done.Task, cancellationToken);
    }

    /// <summary>
    /// The rendezvous is done: the session goes on to its connect. <paramref name="media"/> negotiates the A/V leg
    /// when the engine asks for it; <paramref name="lifetime"/> is what must stay alive until the stream ends (the
    /// cloud session joined, the push channel), which the session disposes after it.
    /// </summary>
    public void Proceed(
        Func<RendezvousLeg, CancellationToken, Task<HalyardMediaEndpoint?>> media, IAsyncDisposable? lifetime)
    {
        ArgumentNullException.ThrowIfNull(media);
        if (!TryAdd(new Go(media, lifetime)) && lifetime is not null)
        {
            // Too late: the session has already given up. What would have been kept alive goes now.
            _ = lifetime.DisposeAsync().AsTask();
        }
    }

    /// <summary>The cloud half failed or stopped: the session ends without a connect, saying why.</summary>
    public void Abandon(string reason) => TryAdd(new GiveUp(reason));

    // ---- the session thread's side ----

    internal bool TryTake(int waitMs, out Job? job) => _jobs.TryTake(out job, waitMs);

    /// <summary>
    /// The session has moved on, to its connect or its end: a job asked for after this fails, and one still
    /// queued fails with the reason.
    /// </summary>
    internal void Close(string reason)
    {
        _closed ??= reason;
        _jobs.CompleteAdding();
        while (_jobs.TryTake(out Job? job))
        {
            job.Refuse(reason);
        }
    }

    private Task<T> Post<T>(Job job, Task<T> done, CancellationToken cancellationToken)
    {
        if (!TryAdd(job))
        {
            return Task.FromException<T>(new InvalidOperationException(
                $"The session is no longer running its rendezvous: {_closed ?? "it ended"}."));
        }

        return done.WaitAsync(cancellationToken);
    }

    private bool TryAdd(Job job)
    {
        try
        {
            return _jobs.TryAdd(job);
        }
        catch (InvalidOperationException)
        {
            // Completed for adding: the session has moved on.
            return false;
        }
    }

    internal abstract record Job
    {
        public abstract void Refuse(string reason);
    }

    internal sealed record Begin(IPEndPoint Console, byte[] LocalHashedId, byte[] ConsoleHashedId) : Job
    {
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Refuse(string reason) => Done.TrySetException(new InvalidOperationException(reason));
    }

    internal sealed record Register(byte[] Seed, string AccountId) : Job
    {
        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Refuse(string reason) => Done.TrySetResult(reason);
    }

    internal sealed record Go(
        Func<RendezvousLeg, CancellationToken, Task<HalyardMediaEndpoint?>> Media, IAsyncDisposable? Lifetime) : Job
    {
        public override void Refuse(string reason)
        {
            if (Lifetime is not null)
            {
                _ = Lifetime.DisposeAsync().AsTask();
            }
        }
    }

    internal sealed record GiveUp(string Reason) : Job
    {
        public override void Refuse(string reason)
        {
        }
    }
}
