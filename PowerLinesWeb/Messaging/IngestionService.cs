using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PowerLinesWeb.Data;
using PowerLinesWeb.Forecasts;

namespace PowerLinesWeb.Messaging;

// Called with a fresh DbContext per delivery. Identical re-imports are no-ops.
public class IngestionService(ApplicationDbContext db, TimeProvider clock)
{
    readonly ApplicationDbContext db = db;
    readonly TimeProvider clock = clock;
    const long ingestionLock = 0x504c494e47455354; // "PLINGEST", shared by every web instance.

    IDbContextTransaction BeginIngestionTransaction()
    {
        // Coordinate fixture/result handlers before reading identities or quote revisions,
        // including handlers on separate RabbitMQ channels in the same app.
        // READ COMMITTED sees the preceding writer's commit after waiting for the lock;
        // SERIALIZABLE would retain an earlier snapshot and can still abort after waiting.
        var transaction = db.Database.BeginTransaction(System.Data.IsolationLevel.ReadCommitted);
        try
        {
            db.Database.ExecuteSql($"SELECT pg_advisory_xact_lock({ingestionLock})");
            return transaction;
        }
        catch
        {
            transaction.Dispose();
            throw;
        }
    }

    public void SaveFixture(Fixture incoming) => db.Database.CreateExecutionStrategy().Execute(() =>
    {
        db.ChangeTracker.Clear();
        SaveFixtureOnce(incoming);
    });

    void SaveFixtureOnce(Fixture incoming)
    {
        Validate(incoming.Division, incoming.HomeTeam, incoming.AwayTeam, incoming.Date);
        using var transaction = BeginIngestionTransaction();
        var candidates = db.Fixtures.Where(x => (incoming.SourceMatchId != null && x.SourceMatchId == incoming.SourceMatchId) ||
            (x.Division == incoming.Division && x.Date == incoming.Date && x.HomeTeam == incoming.HomeTeam && x.AwayTeam == incoming.AwayTeam)).ToList();
        if (candidates.Count > 1)
            throw new InvalidOperationException("Fixture source ID and match key identify separate rows.");
        var existing = candidates.SingleOrDefault();
        var now = clock.GetUtcNow().UtcDateTime;
        if (existing == null)
        {
            // A rename without a source identity must be resolved, never silently duplicated.
            if (db.Fixtures.Any(x => x.Division == incoming.Division && x.Date == incoming.Date && (x.HomeTeam == incoming.HomeTeam || x.AwayTeam == incoming.AwayTeam)))
                throw new InvalidOperationException("Ambiguous renamed fixture; check source identity first.");
            incoming.FixtureId = 0;
            incoming.MatchOdds = null;
            incoming.Created = now; incoming.Updated = now; incoming.Revision = 1;
            incoming.AnalysisStatus = "Awaiting analysis"; db.Fixtures.Add(incoming); existing = incoming;
        }
        else
        {
            if (existing.SourceMatchId != null && incoming.SourceMatchId != null && existing.SourceMatchId != incoming.SourceMatchId)
                throw new InvalidOperationException("Match key is already assigned to a different source ID.");
            existing.SourceMatchId ??= incoming.SourceMatchId;
            if (existing.Division != incoming.Division || existing.HomeTeam != incoming.HomeTeam || existing.AwayTeam != incoming.AwayTeam)
                throw new InvalidOperationException("Fixture identity correction requires explicit identity resolution.");
            if (existing.Date != incoming.Date && db.Results.Any(x => x.Division == existing.Division && x.Date.Date == existing.Date.Date && x.HomeTeam == existing.HomeTeam && x.AwayTeam == existing.AwayTeam))
                throw new InvalidOperationException("A completed fixture identity cannot be reused; resolve the repeated pairing explicitly.");
            var before = ForecastVersions.Hash(new { existing.Division, Date = existing.Date.Ticks, existing.HomeTeam, existing.AwayTeam, existing.HomeOddsAverage, existing.DrawOddsAverage, existing.AwayOddsAverage, existing.SourceFileHash, existing.PriceKind, QuoteObservedAt = existing.QuoteObservedAt.HasValue ? existing.QuoteObservedAt.Value.Ticks : (long?)null, existing.LifecycleStatus });
            existing.Date = incoming.Date;
            if (ValidPrices(incoming.HomeOddsAverage, incoming.DrawOddsAverage, incoming.AwayOddsAverage))
            { existing.HomeOddsAverage = incoming.HomeOddsAverage; existing.DrawOddsAverage = incoming.DrawOddsAverage; existing.AwayOddsAverage = incoming.AwayOddsAverage; }
            if (incoming.SourceFileHash != null)
            {
                existing.SourceUrl = incoming.SourceUrl; existing.SourceSeason = incoming.SourceSeason; existing.SourceFileHash = incoming.SourceFileHash;
                existing.SourceRowId = incoming.SourceRowId;
                if (ValidPrices(incoming.HomeOddsAverage, incoming.DrawOddsAverage, incoming.AwayOddsAverage))
                { existing.PriceKind = incoming.PriceKind; existing.PriceCollection = incoming.PriceCollection; existing.QuoteObservedAt = incoming.QuoteObservedAt; }
            }
            existing.LifecycleStatus = incoming.LifecycleStatus ?? "Scheduled";
            var after = ForecastVersions.Hash(new { existing.Division, Date = existing.Date.Ticks, existing.HomeTeam, existing.AwayTeam, existing.HomeOddsAverage, existing.DrawOddsAverage, existing.AwayOddsAverage, existing.SourceFileHash, existing.PriceKind, QuoteObservedAt = existing.QuoteObservedAt.HasValue ? existing.QuoteObservedAt.Value.Ticks : (long?)null, existing.LifecycleStatus });
            if (before != after) { existing.Revision++; existing.Updated = now; existing.AnalysisKey = null; existing.AnalysisStatus = "Awaiting analysis"; }
        }
        db.SaveChanges(); // Assign the stable database identity before archiving quotes.
        ArchivePrimary($"fixture:{existing.FixtureId}", incoming.SourceUrl, incoming.SourceFileHash, existing.Revision, incoming.PriceKind, incoming.QuoteObservedAt, incoming.HomeOddsAverage, incoming.DrawOddsAverage, incoming.AwayOddsAverage, now);
        foreach (var price in incoming.SourcePrices)
            ArchiveQuote($"fixture:{existing.FixtureId}:columns:{price.Columns}", (incoming.SourceUrl ?? "LegacyUnknown") + ":" + price.Columns, incoming.SourceFileHash, existing.Revision, price.Kind, null, price.Home, price.Draw, price.Away, now);
        db.SaveChanges(); transaction.Commit();
    }

    public void SaveResult(Result incoming) => db.Database.CreateExecutionStrategy().Execute(() =>
    {
        db.ChangeTracker.Clear();
        SaveResultOnce(incoming);
    });

    void SaveResultOnce(Result incoming)
    {
        Validate(incoming.Division, incoming.HomeTeam, incoming.AwayTeam, incoming.Date);
        if (incoming.FullTimeHomeGoals < 0 || incoming.FullTimeAwayGoals < 0 || incoming.FullTimeResult != (incoming.FullTimeHomeGoals > incoming.FullTimeAwayGoals ? "H" : incoming.FullTimeHomeGoals < incoming.FullTimeAwayGoals ? "A" : "D"))
            throw new FormatException("Invalid score/outcome");
        using var transaction = BeginIngestionTransaction();
        var candidates = db.Results.Where(x => (incoming.SourceMatchId != null && x.SourceMatchId == incoming.SourceMatchId) ||
            (x.Division == incoming.Division && x.Date == incoming.Date && x.HomeTeam == incoming.HomeTeam && x.AwayTeam == incoming.AwayTeam)).ToList();
        if (candidates.Count > 1)
            throw new InvalidOperationException("Result source ID and match key identify separate rows.");
        var existing = candidates.SingleOrDefault();
        var now = clock.GetUtcNow().UtcDateTime;
        if (existing == null)
        {
            if (db.Results.Any(x => x.Division == incoming.Division && x.Date == incoming.Date && (x.HomeTeam == incoming.HomeTeam || x.AwayTeam == incoming.AwayTeam)))
                throw new InvalidOperationException("Ambiguous renamed result; check source identity first.");
            incoming.ResultId = 0;
            incoming.Created = now; incoming.Updated = now; incoming.Revision = 1; incoming.ScoreRevision = 1;
            db.Results.Add(incoming); existing = incoming;
        }
        else
        {
            if (existing.SourceMatchId != null && incoming.SourceMatchId != null && existing.SourceMatchId != incoming.SourceMatchId)
                throw new InvalidOperationException("Match key is already assigned to a different source ID.");
            existing.SourceMatchId ??= incoming.SourceMatchId;
            if (existing.Date != incoming.Date || existing.Division != incoming.Division || existing.HomeTeam != incoming.HomeTeam || existing.AwayTeam != incoming.AwayTeam)
                throw new InvalidOperationException("Result identity correction requires explicit identity resolution.");
            var scoreChanged = existing.FullTimeHomeGoals != incoming.FullTimeHomeGoals || existing.FullTimeAwayGoals != incoming.FullTimeAwayGoals || existing.FullTimeResult != incoming.FullTimeResult;
            var changed = scoreChanged || (incoming.HalfTimeHomeGoals.HasValue && existing.HalfTimeHomeGoals != incoming.HalfTimeHomeGoals) || (incoming.HalfTimeAwayGoals.HasValue && existing.HalfTimeAwayGoals != incoming.HalfTimeAwayGoals) || (incoming.HalfTimeResult != null && existing.HalfTimeResult != incoming.HalfTimeResult);
            existing.FullTimeHomeGoals = incoming.FullTimeHomeGoals; existing.FullTimeAwayGoals = incoming.FullTimeAwayGoals; existing.FullTimeResult = incoming.FullTimeResult;
            // Missing source fields never erase known historical observations.
            if (incoming.HalfTimeHomeGoals.HasValue) existing.HalfTimeHomeGoals = incoming.HalfTimeHomeGoals;
            if (incoming.HalfTimeAwayGoals.HasValue) existing.HalfTimeAwayGoals = incoming.HalfTimeAwayGoals;
            if (incoming.HalfTimeResult != null) existing.HalfTimeResult = incoming.HalfTimeResult;
            if (ValidPrices(incoming.HomeOddsAverage, incoming.DrawOddsAverage, incoming.AwayOddsAverage))
            {
                changed |= existing.HomeOddsAverage != incoming.HomeOddsAverage || existing.DrawOddsAverage != incoming.DrawOddsAverage || existing.AwayOddsAverage != incoming.AwayOddsAverage || existing.PriceKind != incoming.PriceKind;
                existing.HomeOddsAverage = incoming.HomeOddsAverage; existing.DrawOddsAverage = incoming.DrawOddsAverage; existing.AwayOddsAverage = incoming.AwayOddsAverage;
                existing.PriceKind = incoming.PriceKind; existing.PriceCollection = incoming.PriceCollection; existing.QuoteObservedAt = incoming.QuoteObservedAt;
            }
            if (incoming.SourceFileHash != null)
            {
                changed |= existing.SourceFileHash != incoming.SourceFileHash;
                existing.SourceUrl = incoming.SourceUrl; existing.SourceSeason = incoming.SourceSeason; existing.SourceFileHash = incoming.SourceFileHash;
                existing.SourceRowId = incoming.SourceRowId;
            }
            if (scoreChanged) existing.ScoreRevision++;
            if (changed) { existing.Revision++; existing.Updated = now; }
        }
        db.SaveChanges();
        ArchivePrimary($"result:{existing.ResultId}", incoming.SourceUrl, incoming.SourceFileHash, existing.Revision, incoming.PriceKind, incoming.QuoteObservedAt, incoming.HomeOddsAverage, incoming.DrawOddsAverage, incoming.AwayOddsAverage, now);
        foreach (var price in incoming.SourcePrices)
            ArchiveQuote($"result:{existing.ResultId}:columns:{price.Columns}", (incoming.SourceUrl ?? "LegacyUnknown") + ":" + price.Columns, incoming.SourceFileHash, existing.Revision, price.Kind, null, price.Home, price.Draw, price.Away, now);
        db.SaveChanges(); transaction.Commit();
    }

    void ArchivePrimary(string match, string source, string hash, long revision, string kind, DateTime? observedAt, decimal home, decimal draw, decimal away, DateTime now)
    {
        if (!ValidPrices(home, draw, away)) return;
        // A metadata-free repeat does not make an old verified quote a new unknown offer.
        if (hash == null)
        {
            var previous = db.MarketQuotes.AsNoTracking().Where(x => x.MatchIdentity == match).OrderByDescending(x => x.Id).FirstOrDefault();
            if (previous != null && previous.Home == home && previous.Draw == draw && previous.Away == away) return;
        }
        ArchiveQuote(match, source, hash, revision, kind, observedAt, home, draw, away, now);
    }

    void ArchiveQuote(string match, string source, string hash, long revision, string kind, DateTime? observedAt, decimal home, decimal draw, decimal away, DateTime now)
    {
        if (!ValidPrices(home, draw, away)) return;
        source ??= "LegacyUnknown";
        var version = revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (db.MarketQuotes.Any(x => x.MatchIdentity == match && x.Source == source && x.Revision == version)) return;
        db.MarketQuotes.Add(new MarketQuote { MatchIdentity = match, Source = source, SourceFileHash = hash, Revision = version, Kind = kind ?? "LegacyAverageUnknown", ObservedAt = observedAt, IngestedAt = now, Available = false, Home = home, Draw = draw, Away = away });
    }

    static bool ValidPrices(decimal h, decimal d, decimal a) => h > 1 && d > 1 && a > 1;
    static void Validate(string division, string home, string away, DateTime date)
    {
        if (string.IsNullOrWhiteSpace(division) || string.IsNullOrWhiteSpace(home) || string.IsNullOrWhiteSpace(away) || home == away || date.Year < 1990)
            throw new FormatException("Invalid match identity");
    }
}
