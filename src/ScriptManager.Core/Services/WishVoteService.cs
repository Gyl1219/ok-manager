using System.Text.Json;

namespace ScriptManager.Core.Services;

/// <summary>
/// "I want this project" votes: one vote per project per machine, stored locally, plus an optional
/// bridge to a shared total when a backend is available.
///
/// The original launcher kept the whole feature — local count, an anonymous aggregate over a
/// self-hosted endpoint, and a public totals feed. OK-Manager has no such backend, so this port
/// keeps the local half and leaves the network half behind two small interfaces:
/// <see cref="IWishReporter"/> (send a vote/withdrawal) and <see cref="IWishTotalsProvider"/> (read
/// the aggregate). Implement neither and the feature is purely local; implement both and it behaves
/// like the original, including the "same machine counts once" rule.
///
/// Displayed count = max(shared total, local count), so a vote is never shown twice when it already
/// reached the aggregate, and is still visible when the backend is unreachable.
///
/// Ported from the author's PySide6 launcher. Optional: nothing calls it yet.
/// </summary>
public sealed class WishVoteService
{
    /// <summary>How long a fetched aggregate is reused.</summary>
    public static readonly TimeSpan TotalsTtl = TimeSpan.FromMinutes(10);

    private readonly string _storePath;
    private readonly IWishReporter? _reporter;
    private readonly IWishTotalsProvider? _totals;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Dictionary<string, WishVote>? _votes;
    private IReadOnlyDictionary<string, int> _totalsCache = new Dictionary<string, int>();
    private DateTimeOffset _totalsFetchedAt = DateTimeOffset.MinValue;

    public WishVoteService(
        string storePath,
        IWishReporter? reporter = null,
        IWishTotalsProvider? totals = null)
    {
        _storePath = Path.GetFullPath(storePath);
        _reporter = reporter;
        _totals = totals;
    }

    /// <summary>Whether this machine has voted for <paramref name="projectId"/>.</summary>
    public bool HasVoted(string projectId)
        => LoadVotes().TryGetValue(Normalize(projectId), out var vote) && vote.Voted;

    /// <summary>
    /// Votes for <paramref name="projectId"/>. Voting twice is a no-op, so a double click cannot
    /// inflate the count. Returns the resulting local count.
    /// </summary>
    public async Task<int> VoteAsync(string projectId, CancellationToken cancellationToken = default)
    {
        var key = Normalize(projectId);
        if (key.Length == 0)
            return 0;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        int count;
        try
        {
            var votes = LoadVotes();
            if (!votes.TryGetValue(key, out var vote) || !vote.Voted)
            {
                vote = new WishVote { Voted = true, Count = Math.Max(1, vote?.Count ?? 0) };
                votes[key] = vote;
                await SaveVotesAsync(votes, cancellationToken).ConfigureAwait(false);
            }

            count = vote.Count;
        }
        finally
        {
            _gate.Release();
        }

        if (_reporter is not null)
            await _reporter.ReportAsync(key, voted: true, cancellationToken).ConfigureAwait(false);

        return count;
    }

    /// <summary>
    /// Withdraws the vote for <paramref name="projectId"/>. Withdrawing without a vote is a no-op and
    /// the count never drops below zero. Returns the resulting local count.
    /// </summary>
    public async Task<int> UnvoteAsync(string projectId, CancellationToken cancellationToken = default)
    {
        var key = Normalize(projectId);
        if (key.Length == 0)
            return 0;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        int count;
        try
        {
            var votes = LoadVotes();
            if (votes.TryGetValue(key, out var vote) && vote.Voted)
            {
                vote = new WishVote { Voted = false, Count = Math.Max(0, vote.Count - 1) };
                votes[key] = vote;
                await SaveVotesAsync(votes, cancellationToken).ConfigureAwait(false);
            }

            count = votes.TryGetValue(key, out var current) ? current.Count : 0;
        }
        finally
        {
            _gate.Release();
        }

        if (_reporter is not null)
            await _reporter.ReportAsync(key, voted: false, cancellationToken).ConfigureAwait(false);

        return count;
    }

    /// <summary>
    /// Displayed counts by project: the shared aggregate where available, the local count otherwise.
    /// Refreshes the aggregate at most once per <see cref="TotalsTtl"/> unless <paramref name="force"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> GetCountsAsync(
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (_totals is not null &&
            (force || DateTimeOffset.UtcNow - _totalsFetchedAt > TotalsTtl))
        {
            try
            {
                _totalsCache = await _totals.GetTotalsAsync(cancellationToken).ConfigureAwait(false)
                               ?? new Dictionary<string, int>();
                _totalsFetchedAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Keep the previous aggregate; a failed refresh must not blank the counts.
            }
        }

        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, count) in _totalsCache)
            result[key] = Math.Max(0, count);

        foreach (var (key, vote) in LoadVotes())
        {
            var local = Math.Max(0, vote.Count);
            result[key] = result.TryGetValue(key, out var shared) ? Math.Max(shared, local) : local;
        }

        return result;
    }

    private Dictionary<string, WishVote> LoadVotes()
    {
        if (_votes is not null)
            return _votes;

        try
        {
            if (File.Exists(_storePath))
            {
                var data = JsonSerializer.Deserialize<Dictionary<string, WishVote>>(File.ReadAllText(_storePath));
                if (data is not null)
                {
                    _votes = new Dictionary<string, WishVote>(data, StringComparer.OrdinalIgnoreCase);
                    return _votes;
                }
            }
        }
        catch
        {
            // A corrupt store starts empty; the user can vote again.
        }

        _votes = new Dictionary<string, WishVote>(StringComparer.OrdinalIgnoreCase);
        return _votes;
    }

    private async Task SaveVotesAsync(Dictionary<string, WishVote> votes, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_storePath)!);
            var json = JsonSerializer.Serialize(votes, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_storePath, json, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A write failure leaves the in-memory vote in place for this session.
        }
    }

    private static string Normalize(string? projectId) => (projectId ?? string.Empty).Trim();

    private sealed class WishVote
    {
        public bool Voted { get; set; }
        public int Count { get; set; }
    }
}

/// <summary>Sends a vote or its withdrawal to a shared backend. Implement to enable the aggregate.</summary>
public interface IWishReporter
{
    Task ReportAsync(string projectId, bool voted, CancellationToken cancellationToken = default);
}

/// <summary>Reads the shared vote totals. Implement to show counts from all machines.</summary>
public interface IWishTotalsProvider
{
    Task<IReadOnlyDictionary<string, int>> GetTotalsAsync(CancellationToken cancellationToken = default);
}
