using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using qBitBotNew.Config;
using qBitBotNew.Models;
using qBitBotNew.Persistence;

namespace qBitBotNew.Services;

public sealed class RateLimiterService(
    IDbContextFactory<AppDbContext> dbFactory,
    IOptions<BotConfig> config)
{
    // userId → when they may next be sent an over-budget notice. In memory only:
    // a restart costs at most one extra notice per capped user.
    private readonly Dictionary<ulong, DateTimeOffset> _noticeSentUntil = [];

    /// <summary>
    /// True for the first over-budget ping in an hour (or until a slot opens, if sooner); false
    /// for the rest, so spamming mentions gets one notice instead of one each.
    /// </summary>
    public bool TryClaimBudgetNotice(ulong userId, DateTimeOffset? resetAt)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_noticeSentUntil)
        {
            if (_noticeSentUntil.TryGetValue(userId, out var existing) && existing > now)
                return false;
            // At most one notice an hour, sooner if a slot opens first, so someone retrying hours
            // later is told again how long is left rather than met with silence.
            var hourOut = now.AddHours(1);
            _noticeSentUntil[userId] = resetAt is { } r && r < hourOut ? r : hourOut;
            return true;
        }
    }

    // A request counts toward the budget only once FeedbackService records it, which is after the
    // Claude call. Without these reservations a burst of pings all passed the check before any
    // was recorded (24/20 on 2026-12-13). Each allowed check holds a slot until the response is
    // recorded, or until it expires for paths that end without recording (bare mention, failure).
    private static readonly TimeSpan ReservationLifetime = TimeSpan.FromMinutes(5);
    private readonly Dictionary<ulong, List<DateTimeOffset>> _reservations = [];
    private readonly SemaphoreSlim _checkLock = new(1, 1);

    public async Task<BudgetCheck> CheckBudgetAsync(ulong userId, CancellationToken ct = default)
    {
        var limit = config.Value.DailyTurnBudget;
        var id = userId.ToDbId();

        await _checkLock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var cutoff = now - TimeSpan.FromHours(24);

            // SQLite EF provider can't translate DateTimeOffset comparisons reliably, so the
            // time-window filter runs in memory. The DB-side filter is on UserId (long), which
            // bounds the dataset to a single user's history — small enough to be fine.
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var allTimestamps = await db.Feedback
                .Where(f => f.UserId == id)
                .Select(f => f.CreatedAt)
                .ToListAsync(ct);

            var recent = allTimestamps
                .Where(t => t >= cutoff)
                .OrderBy(t => t)
                .ToList();

            lock (_reservations)
            {
                if (!_reservations.TryGetValue(userId, out var pending))
                    _reservations[userId] = pending = [];
                pending.RemoveAll(expiry => expiry <= now);

                var used = recent.Count + pending.Count;
                if (used < limit)
                {
                    pending.Add(now + ReservationLifetime);
                    return new BudgetCheck(true, used, limit, null);
                }

                // Sliding window: next slot opens when the oldest counted call ages out past 24h.
                var resetAt = recent.Count > 0 ? recent[0].AddHours(24) : pending.Min();
                return new BudgetCheck(false, used, limit, resetAt);
            }
        }
        finally
        {
            _checkLock.Release();
        }
    }

    /// <summary>Frees the oldest reservation once the request it held for is recorded in the DB.</summary>
    public void ReleaseReservation(ulong userId)
    {
        lock (_reservations)
        {
            if (_reservations.TryGetValue(userId, out var list) && list.Count > 0)
                list.RemoveAt(0);
        }
    }
}
