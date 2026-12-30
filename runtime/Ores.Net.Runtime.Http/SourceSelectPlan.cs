using System.Text;

namespace Ores.Net.Runtime.Http;

public sealed class SourceSelectCase
{
    internal ISourceLineEndpoint Endpoint { get; }
    internal SourceSelectCase(ISourceLineEndpoint endpoint) => Endpoint = endpoint;
    public static SourceSelectCase ReadTail(SourceTextTail tail) => new(tail);
}

public sealed record SourceSelectedLine(long Index, SourceLineOutcome Outcome);

/// <summary>Stable fair read plan. A fresh invocation admits one lease per
/// distinct endpoint. Only its chosen reservation commits a record, and all
/// other admitted reservations are retired before the invocation returns.</summary>
public sealed class SourceSelectPlan : IDisposable
{
    private readonly ISourceLineEndpoint[] _endpoints;
    private int _cursor, _selecting;
    private bool _closed;

    private SourceSelectPlan(ISourceLineEndpoint[] endpoints) => _endpoints = endpoints;

    public static SourceSelectPlan FromList(params SourceSelectCase[] cases)
    {
        ArgumentNullException.ThrowIfNull(cases);
        if (cases.Length is < 1 or > 32 || cases.Any(one => one is null))
            throw new ArgumentException("Invalid source select plan");
        ISourceLineEndpoint[] endpoints = cases.Select(one => one.Endpoint).ToArray();
        if (endpoints.Distinct(ReferenceEqualityComparer.Instance).Count() != endpoints.Length)
            throw new ArgumentException("Duplicate endpoint in source read plan");
        return new SourceSelectPlan(endpoints);
    }

    internal bool Matches(SourceSelectCase[] cases) => cases.Length == _endpoints.Length &&
        cases.Select(one => one.Endpoint).SequenceEqual(_endpoints, ReferenceEqualityComparer.Instance);

    internal async Task<SourceSelectedLine> SelectAsync(CancellationToken cancellation)
    {
        if (_closed || Interlocked.CompareExchange(ref _selecting, 1, 0) != 0)
            throw new InvalidOperationException("Source select plan is closed or already active");
        CancellationTokenSource[] tokens = _endpoints.Select(_ => CancellationTokenSource.CreateLinkedTokenSource(cancellation)).ToArray();
        var tasks = new Task<ISourceLineReservation>[_endpoints.Length];
        int started = 0, winner = -1;
        try
        {
            for (; started < tasks.Length; started++)
                tasks[started] = _endpoints[started].ReserveLineAsync(tokens[started].Token);
            await Task.WhenAny(tasks);
            for (int offset = 0; offset < tasks.Length; offset++)
            {
                int candidate = (_cursor + offset) % tasks.Length;
                if (!tasks[candidate].IsCompleted) continue;
                winner = candidate;
                break;
            }
            if (winner < 0) throw new InvalidOperationException("Source selection lost ready outcome");
            _cursor = (winner + 1) % tasks.Length;
            for (int index = 0; index < tasks.Length; index++)
                if (index != winner) tokens[index].Cancel();
            try
            {
                using ISourceLineReservation reservation = await tasks[winner];
                return new SourceSelectedLine(winner, new SourceLineOutcome(reservation.Commit(), null));
            }
            catch (OperationCanceledException error) { return Failure(winner, 2, error); }
            catch (DecoderFallbackException error) { return Failure(winner, 1, error); }
            catch (UnauthorizedAccessException error) { return Failure(winner, 5, error); }
            catch (IOException error) { return Failure(winner, 3, error); }
            catch (InvalidOperationException error) { return Failure(winner, 4, error); }
        }
        finally
        {
            for (int index = 0; index < started; index++)
                if (index != winner) tokens[index].Cancel();
            for (int index = 0; index < started; index++)
            {
                if (index == winner) continue;
                try { (await tasks[index]).Dispose(); }
                catch (Exception) { /* A losing read has no committed outcome. */ }
            }
            foreach (CancellationTokenSource token in tokens) token.Dispose();
            Volatile.Write(ref _selecting, 0);
        }
    }

    private static SourceSelectedLine Failure(int index, long code, Exception failure) =>
        new(index, new SourceLineOutcome(null, new SourceIoError(code, failure.Message)));

    public void Close()
    {
        if (Volatile.Read(ref _selecting) != 0) throw new InvalidOperationException("Source select plan has a live invocation");
        _closed = true;
    }

    public void Dispose() => Close();
}
