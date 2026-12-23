using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Motorsports.CharacteristicsTests.Fixtures;
using Motorsports.Home;
using Motorsports.Infrastructure;
using Shouldly;

namespace Motorsports.CharacteristicsTests;

[Collection(MariaDbCollection.Name)]
public sealed class HomeCharacteristicsTests(MariaDbFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Home_overview_selects_due_rounds_acquisitions_and_ten_year_event_history_in_constant_queries()
    {
        await fixture.ResetSchemaAsync();
        await new DatabaseMigrator(fixture.CreateContextFactory(), NullLogger<DatabaseMigrator>.Instance).MigrateAsync(
            Ct
        );
        await fixture.ExecuteSqlAsync(
            """
            INSERT INTO `Country` (`ISO`, `Name`, `NiceName`) VALUES
              ('GB', 'UNITED KINGDOM', 'United Kingdom'),
              ('IT', 'ITALY', 'Italy'),
              ('BE', 'BELGIUM', 'Belgium');
            INSERT INTO `Sport` (`Name`, `FullName`) VALUES
              ('F1', 'Formula One'),
              ('MotoGP', 'Motorcycle Grand Prix');
            INSERT INTO `Status` (`Name`, `Step`) VALUES
              ('Scheduled', 0),
              ('ReadyToWatch', 1),
              ('Postponed', 10),
              ('Finished', 20);
            INSERT INTO `Venue` (`Name`, `Country`) VALUES ('Spa', 'BE'), ('Monza', 'IT');
            """
        );
        await fixture.ExecuteSqlAsync(
            """
            INSERT INTO `Team` (`Name`, `Sport`, `Country`) VALUES ('Ducati', 'MotoGP', 'IT'), ('Ferrari', 'F1', 'GB');
            INSERT INTO `Season` (`Sport`, `Label`) VALUES
              ('F1', '2025'),
              ('F1', '2026'),
              ('F1', 'Empty'),
              ('MotoGP', '2025'),
              ('MotoGP', '2026');
            INSERT INTO `SeasonEntry` (`Season`, `Team`, `Name`) VALUES
              (4, 1, 'Ducati GP25'),
              (5, 1, 'Ducati GP26');
            INSERT INTO `Participant` (`Title`, `FirstName`, `LastName`, `Country`)
              VALUES ('', 'Andrea', 'Rider', 'IT');
            INSERT INTO `Round` (`Date`, `Number`, `Name`, `Season`, `Venue`, `Status`, `WinningTeam`) VALUES
              ('2025-10-20', 1, 'F1 history', 1, 'Monza', 'Finished', NULL),
              ('2026-10-22', 0, 'Older non-championship event', 4, 'Spa', 'Finished', 1),
              ('2026-10-21', 1, 'Championship event', 4, 'Spa', 'Finished', 1),
              ('2026-10-22', 0, 'Postponed event', 4, 'Spa', 'Postponed', NULL),
              ('2026-10-24', 0, 'Future history event', 4, 'Spa', 'Finished', NULL),
              ('2026-10-23', 0, 'Very next event', 5, 'Spa', 'Scheduled', NULL),
              ('2026-10-24', 1, 'F1 due event', 2, 'Spa', 'Scheduled', NULL);
            INSERT INTO `Round` (`Date`, `Number`, `Name`, `Season`, `Venue`, `Status`, `Rating`, `Rain`, `WinningTeam`) VALUES
              ('2025-10-24', 4, 'F1 Spa history', 1, 'Spa', 'Finished', 8, 2, 2),
              ('2016-10-23', 2, 'Outside ten years', 1, 'Spa', 'Finished', 5, 1, NULL),
              ('2016-10-24', 3, 'At ten-year boundary', 1, 'Spa', 'Finished', 7, 3, NULL);
            INSERT INTO `RoundWinner` (`Round`, `Participant`) VALUES (2, 1), (8, 1);
            """
        );

        var queryCounter = new QueryCounter();
        var options = new DbContextOptionsBuilder<MotorsportsDbContext>();
        DatabaseConfiguration.Configure(options, fixture.ConnectionString);
        options.AddInterceptors(queryCounter);
        var factory = new PooledDbContextFactory<MotorsportsDbContext>(options.Options);

        var overview = await new HomeService(factory).GetHomeOverviewAsync(new DateOnly(2026, 10, 25), Ct);

        overview.VeryNextUp.ShouldNotBeNull();
        overview.VeryNextUp.Id.Value.ShouldBe(6);
        overview.VeryNextUp.Sport.Value.ShouldBe("MotoGP");
        overview.NextUp.Select(round => round.Sport.Value).ShouldBe(["F1"]);
        overview.RoundsToAcquire.Select(round => round.Id.Value).ShouldBe([6, 7]);
        var f1History = overview.NextUp.Single().EventHistory;
        f1History.Select(item => item.Id.Value).ShouldBe([8, 10]);
        var historicalWin = f1History.Single(item => item.Id.Value == 8);
        historicalWin.Rating.ShouldBe(8m);
        historicalWin.Rain.ShouldBe(2m);
        historicalWin.WinningTeamName!.ShouldContain("Ferrari");
        historicalWin.Winners.Single().ShouldContain("Andrea Rider");
        queryCounter.Count.ShouldBe(5);
        overview
            .CurrentSeasons.Select(season => (season.Sport.Value, season.Id.Value))
            .ShouldBe([("F1", 2), ("MotoGP", 5)]);
        var veryNextHistory = overview.VeryNextUp.EventHistory;
        veryNextHistory.Select(item => item.Id.Value).ShouldBe([4, 2]);
        veryNextHistory.ShouldAllBe(item => item.Number == 0);
        veryNextHistory.Single(item => item.Id.Value == 2).WinningTeamName!.ShouldContain("Ducati");
    }

    [Fact]
    public async Task Home_current_seasons_pick_the_latest_season_with_an_open_round_per_sport()
    {
        await fixture.ResetSchemaAsync();
        await new DatabaseMigrator(fixture.CreateContextFactory(), NullLogger<DatabaseMigrator>.Instance).MigrateAsync(
            Ct
        );
        await fixture.ExecuteSqlAsync(
            """
            INSERT INTO `Country` (`ISO`, `Name`, `NiceName`) VALUES ('BE', 'BELGIUM', 'Belgium');
            INSERT INTO `Sport` (`Name`) VALUES ('Alpha'), ('Bravo'), ('Charlie'), ('Delta'), ('Echo'), ('Foxtrot'), ('Golf');
            UPDATE `Sport` SET `Image` = 0x89504E470D0A1A0A WHERE `Name` = 'Alpha';
            INSERT INTO `Status` (`Name`, `Step`) VALUES
              ('Scheduled', 0),
              ('ReadyToWatch', 1),
              ('Postponed', 10),
              ('Finished', 20),
              ('Stopped', 21),
              ('Cancelled', 22);
            INSERT INTO `Venue` (`Name`, `Country`) VALUES ('Spa', 'BE');
            INSERT INTO `Season` (`Sport`, `Label`) VALUES
              ('Alpha', 'A-old'),
              ('Alpha', 'A-now'),
              ('Bravo', 'B-done'),
              ('Charlie', 'C-postponed'),
              ('Delta', 'D-cancelled'),
              ('Echo', 'E-stale-open'),
              ('Echo', 'E-newer-done'),
              ('Foxtrot', 'F-first'),
              ('Foxtrot', 'F-second'),
              ('Golf', 'G-empty');
            INSERT INTO `Round` (`Date`, `Number`, `Season`, `Venue`, `Status`) VALUES
              ('2026-01-10', 1, 1, 'Spa', 'Finished'),
              ('2026-02-10', 2, 1, 'Spa', 'Finished'),
              ('2026-03-01', 1, 2, 'Spa', 'Finished'),
              ('2026-04-01', 2, 2, 'Spa', 'Scheduled'),
              ('2026-05-01', 3, 2, 'Spa', 'Cancelled'),
              ('2026-06-01', 4, 2, 'Spa', 'Stopped'),
              ('2026-03-01', 1, 3, 'Spa', 'Finished'),
              ('2026-03-08', 2, 3, 'Spa', 'Stopped'),
              ('2026-03-01', 1, 4, 'Spa', 'Finished'),
              ('2026-03-08', 2, 4, 'Spa', 'Postponed'),
              ('2026-03-01', 1, 5, 'Spa', 'Finished'),
              ('2026-03-08', 2, 5, 'Spa', 'Cancelled'),
              ('2026-01-01', 1, 6, 'Spa', 'Finished'),
              ('2026-01-08', 2, 6, 'Spa', 'Scheduled'),
              ('2026-06-01', 1, 7, 'Spa', 'Finished'),
              ('2026-06-08', 2, 7, 'Spa', 'Finished'),
              ('2026-07-01', 1, 8, 'Spa', 'ReadyToWatch'),
              ('2026-07-01', 1, 9, 'Spa', 'Scheduled');
            """
        );
        var queryCounter = new QueryCounter();
        var options = new DbContextOptionsBuilder<MotorsportsDbContext>();
        DatabaseConfiguration.Configure(options, fixture.ConnectionString);
        options.AddInterceptors(queryCounter);
        var factory = new PooledDbContextFactory<MotorsportsDbContext>(options.Options);

        var overview = await new HomeService(factory).GetHomeOverviewAsync(new DateOnly(2026, 12, 31), Ct);

        overview
            .CurrentSeasons.Select(season => (season.Sport.Value, season.Id.Value, season.Label))
            .ShouldBe([
                ("Alpha", 2, "A-now"),
                ("Charlie", 4, "C-postponed"),
                ("Echo", 6, "E-stale-open"),
                ("Foxtrot", 9, "F-second"),
            ]);
        var current = overview.CurrentSeasons[0];
        (current.Start, current.End).ShouldBe((new DateOnly(2026, 3, 1), new DateOnly(2026, 6, 1)));
        (current.RoundCount, current.DoneRoundCount).ShouldBe((4, 3));
        overview.CurrentSeasons.Select(season => season.SportHasImage).ShouldBe([true, false, false, false]);
        var postponed = overview.CurrentSeasons[1];
        (postponed.RoundCount, postponed.DoneRoundCount).ShouldBe((2, 1));
        queryCounter.Count.ShouldBe(5);
    }

    private sealed class QueryCounter : DbCommandInterceptor
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            Interlocked.Increment(ref count);
            return ValueTask.FromResult(result);
        }
    }
}
