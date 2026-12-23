using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Motorsports.CharacteristicsTests.Fixtures;
using Motorsports.Common;
using Motorsports.Infrastructure;
using Motorsports.Infrastructure.Lookups;
using Motorsports.Participants;
using Motorsports.Seasons;
using Motorsports.Seasons.Pages;
using Motorsports.Sports;
using Motorsports.Teams;
using MudBlazor.Services;
using Shouldly;

namespace Motorsports.CharacteristicsTests;

[Collection(MariaDbCollection.Name)]
public sealed class SeasonCharacteristicsTests(MariaDbFixture fixture)
{
    private static CancellationToken Ct => Xunit.TestContext.Current.CancellationToken;

    private sealed class Services
    {
        public required IDbContextFactory<MotorsportsDbContext> Factory { get; init; }
        public required LookupCache Cache { get; init; }
        public required SportService Sports { get; init; }
        public required TeamService Teams { get; init; }
        public required ParticipantService Participants { get; init; }
        public required SeasonService Seasons { get; init; }
        public required SeasonEntryService Entries { get; init; }
    }

    private async Task<Services> StartAsync(TimeSpan? maxAge = null)
    {
        await fixture.ResetSchemaAsync();
        var factory = fixture.CreateContextFactory();
        await new DatabaseMigrator(factory, NullLogger<DatabaseMigrator>.Instance).MigrateAsync(Ct);
        await fixture.ExecuteSqlAsync(
            """
            INSERT INTO `Country` (`ISO`, `Name`, `NiceName`) VALUES ('GB','UNITED KINGDOM','United Kingdom');
            INSERT INTO `Status` (`Name`, `Step`) VALUES ('Scheduled', 0);
            """
        );
        var cache = new LookupCache(
            factory,
            TimeProvider.System,
            Options.Create(new LookupCacheOptions { MaxAge = maxAge ?? TimeSpan.FromSeconds(30) }),
            NullLogger<LookupCache>.Instance
        );
        return new Services
        {
            Factory = factory,
            Cache = cache,
            Sports = new SportService(factory, cache, new SportFormValidator()),
            Teams = new TeamService(factory, new TeamFormValidator(), cache),
            Participants = new ParticipantService(factory, new ParticipantFormValidator(), cache),
            Seasons = new SeasonService(factory, cache, new SeasonFormValidator()),
            Entries = new SeasonEntryService(factory, cache, new SeasonEntryFormValidator()),
        };
    }

    [Fact]
    public async Task Season_create_displays_inline_validation_instead_of_blocking_submission()
    {
        var services = await StartAsync();
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddSingleton(services.Cache);
        context.Services.AddSingleton(services.Seasons);
        var page = context.Render<SeasonCreate>();

        await page.WaitForAssertionAsync(() => page.Find("form").HasAttribute("novalidate").ShouldBeTrue());
        await page.Find("form").SubmitAsync();

        await page.WaitForAssertionAsync(() => page.Markup.ShouldContain("Select a sport."));
        page.FindComponent<SeasonFields>().Find("input").HasAttribute("required").ShouldBeFalse();
        page.FindComponent<SeasonFields>().Instance.Errors.Has(nameof(SeasonForm.Label)).ShouldBeFalse();
    }

    [Fact]
    public async Task Season_edit_displays_inline_validation_instead_of_blocking_submission()
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);
        var id = (await services.Seasons.CreateAsync(new SeasonForm { Sport = "F1", Label = "2026" }, Ct)).Value;
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddSingleton(services.Cache);
        context.Services.AddSingleton(services.Seasons);
        var page = context.Render<SeasonEdit>(parameters => parameters.Add(component => component.Id, id));

        await page.WaitForAssertionAsync(() => page.Find("form").HasAttribute("novalidate").ShouldBeTrue());
        await page.InvokeAsync(() =>
            page.FindComponent<SeasonFields>().Instance.Form.Label = new string(
                'x',
                SeasonFormValidator.MaxLabelLength + 1
            )
        );
        await page.Find("form").SubmitAsync();

        await page.WaitForAssertionAsync(() => page.Markup.ShouldContain("Label can have at most 100 characters."));
        (await services.Seasons.GetAsync(id, Ct))!.Label.ShouldBe("2026");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Season_pages_save_without_a_label(bool editing)
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddSingleton(services.Cache);
        context.Services.AddSingleton(services.Seasons);
        var id = editing
            ? (await services.Seasons.CreateAsync(new SeasonForm { Sport = "F1", Label = "2026" }, Ct)).Value
            : 0;
        IRenderedComponent<IComponent> page = editing
            ? context.Render<SeasonEdit>(parameters => parameters.Add(component => component.Id, id))
            : context.Render<SeasonCreate>();
        await page.WaitForAssertionAsync(() => page.Find("form").HasAttribute("novalidate").ShouldBeTrue());
        var fields = page.FindComponent<SeasonFields>();
        fields.Find("input").HasAttribute("required").ShouldBeFalse();
        if (editing)
        {
            await fields.Find("input").InputAsync(new ChangeEventArgs { Value = "" });
        }
        else
        {
            await page.InvokeAsync(() => fields.Instance.Form.Sport = "F1");
        }

        await page.Find("form").SubmitAsync();
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        await page.WaitForAssertionAsync(() => navigation.Uri.ShouldContain("/seasons/details/"));
        var saved = (await services.Seasons.ListAsync(cancellationToken: Ct)).ShouldHaveSingleItem();
        saved.Label.ShouldBeNull();
        if (editing)
        {
            saved.Id.ShouldBe(SeasonId.From(id));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task Season_label_is_optional_on_create_and_can_be_cleared_on_update(string? label)
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);
        var created = await services.Seasons.CreateAsync(new SeasonForm { Sport = "F1", Label = label }, Ct);
        created.IsSuccess.ShouldBeTrue();
        (await services.Seasons.GetAsync(created.Value, Ct))!.Label.ShouldBeNull();

        var form = (await services.Seasons.GetFormAsync(created.Value, Ct))!;
        form.Label = " 2026 ";
        (await services.Seasons.UpdateAsync(created.Value, form, Ct)).IsSuccess.ShouldBeTrue();
        (await services.Seasons.GetAsync(created.Value, Ct))!.Label.ShouldBe("2026");
        form = (await services.Seasons.GetFormAsync(created.Value, Ct))!;
        form.Label = label;
        (await services.Seasons.UpdateAsync(created.Value, form, Ct)).IsSuccess.ShouldBeTrue();
        (await services.Seasons.GetFormAsync(created.Value, Ct))!.Label.ShouldBeNull();
    }

    private async Task<IRenderedComponent<SeasonList>> RenderSeasonListAsync(
        BunitContext context,
        Services services,
        string? sport = null
    )
    {
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddMudServices();
        context.Services.AddSingleton(services.Seasons);
        if (sport is not null)
        {
            var navigation = context.Services.GetRequiredService<NavigationManager>();
            navigation.NavigateTo(navigation.GetUriWithQueryParameter("sport", sport));
        }

        var page = context.Render<SeasonList>();
        await page.WaitForAssertionAsync(() => page.FindAll(".mud-progress-linear").ShouldBeEmpty());
        return page;
    }

    private async Task SeedSeasonListAsync() =>
        await fixture.ExecuteSqlAsync(
            """
            INSERT INTO `Sport` (`Name`) VALUES ('F1'), ('MotoGP'), ('Rally');
            INSERT INTO `Venue` (`Name`, `Country`) VALUES ('Test venue', 'GB');
            INSERT INTO `Season` (`Sport`, `Label`) VALUES ('F1', 'Alpha'), ('F1', NULL), ('F1', 'Planned'), ('MotoGP', NULL);
            INSERT INTO `Round` (`Date`, `Number`, `Season`, `Venue`, `Status`) VALUES
              ('2026-03-01', 1, 1, 'Test venue', 'Scheduled'),
              ('2026-04-01', 2, 1, 'Test venue', 'Scheduled'),
              ('2026-05-01', 1, 2, 'Test venue', 'Scheduled');
            """
        );

    [Fact]
    public async Task Season_list_shows_one_collapsed_panel_per_sport_with_links_to_season_details()
    {
        var services = await StartAsync();
        await SeedSeasonListAsync();
        await using var context = new BunitContext();

        var page = await RenderSeasonListAsync(context, services);

        page.FindAll(".mud-expand-panel").Count.ShouldBe(2);
        page.FindAll(".mud-expand-panel.mud-panel-expanded").ShouldBeEmpty();
        page.FindAll(".mud-data-grid").ShouldBeEmpty();
        var titles = page.FindAll(".season-panel-title").Select(title => title.TextContent.Trim()).ToArray();
        titles[0].ShouldContain("F1");
        titles[0].ShouldContain("3");
        titles[1].ShouldContain("MotoGP");
        page.Markup.ShouldNotContain("Rally");
        page.FindAll("a.season-row")
            .Select(link => link.GetAttribute("href"))
            .ShouldBe(["/seasons/details/3", "/seasons/details/2", "/seasons/details/1", "/seasons/details/4"]);
        page.FindAll("a[href*='/edit/'],a[href*='/delete/'],a[href$='/entries']").ShouldBeEmpty();
    }

    [Fact]
    public async Task Season_list_row_text_covers_labelled_unlabelled_and_roundless_seasons()
    {
        var services = await StartAsync();
        await SeedSeasonListAsync();
        await using var context = new BunitContext();

        var page = await RenderSeasonListAsync(context, services);

        var rows = page.FindAll("a.season-row")
            .Select(link =>
                (
                    Title: link.QuerySelector(".season-row-title")!.TextContent,
                    Meta: link.QuerySelector(".season-row-meta")?.TextContent
                )
            )
            .ToArray();
        rows[0].ShouldBe(("Planned – no rounds", null));
        rows[1].ShouldBe(("Fr, May 1, 2026 – Fr, May 1, 2026", "1 round"));
        rows[2].ShouldBe(("Alpha", "Su, March 1, 2026 – We, April 1, 2026 · 2 rounds"));
        rows[3].ShouldBe(("MotoGP – no rounds", null));
    }

    [Fact]
    public async Task Season_list_sport_filter_expands_only_that_sport_and_unknown_sport_shows_empty_message()
    {
        var services = await StartAsync();
        await SeedSeasonListAsync();
        await using var context = new BunitContext();

        var page = await RenderSeasonListAsync(context, services, "MotoGP");
        page.FindAll(".mud-expand-panel").Count.ShouldBe(1);
        page.FindAll(".mud-expand-panel.mud-panel-expanded").Count.ShouldBe(1);
        page.FindAll("a.season-row").Count.ShouldBe(1);

        await using var unknown = new BunitContext();
        var empty = await RenderSeasonListAsync(unknown, services, "Rally");
        empty.Markup.ShouldContain("No seasons found.");
        empty.FindAll(".mud-expand-panel").ShouldBeEmpty();
    }

    [Fact]
    public async Task Season_list_expands_the_only_sport_by_default()
    {
        var services = await StartAsync();
        await fixture.ExecuteSqlAsync(
            "INSERT INTO `Sport` (`Name`) VALUES ('F1'); INSERT INTO `Season` (`Sport`, `Label`) VALUES ('F1', '2026');"
        );
        await using var context = new BunitContext();

        var page = await RenderSeasonListAsync(context, services);

        page.FindAll(".mud-expand-panel.mud-panel-expanded").Count.ShouldBe(1);
    }

    [Fact]
    public async Task Team_picker_history_breaks_equal_start_date_ties_by_primitive_season_id()
    {
        var services = await StartAsync();
        await fixture.ExecuteSqlAsync(
            """
            INSERT INTO Sport (Name) VALUES ('F1');
            INSERT INTO Team (Name, Sport, Country) VALUES ('Synthetic team', 'F1', 'GB');
            INSERT INTO Season (Sport, Label) VALUES ('F1', 'Earlier'), ('F1', 'Later');
            INSERT INTO SeasonEntry (Season, Team, Name) VALUES (1, 1, 'First entry'), (2, 1, 'Second entry');
            """
        );

        var team = (await services.Cache.GetTeamsAsync(Ct)).ShouldHaveSingleItem();
        team.History.Select(entry => entry.SeasonId.Value).ShouldBe([2, 1]);
        team.LatestEntryName.ShouldBe("Second entry");
    }

    [Fact]
    public async Task Season_winners_are_validated_replaced_and_protected_by_concurrency()
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);
        await services.Sports.CreateAsync(new SportForm { Name = "Rally" }, Ct);
        (await services.Cache.GetParticipantsAsync(Ct)).ShouldBeEmpty();
        var carId = (
            await services.Teams.CreateAsync(
                new TeamForm
                {
                    Name = "Car",
                    Sport = "F1",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var otherSportTeamId = (
            await services.Teams.CreateAsync(
                new TeamForm
                {
                    Name = "Rally car",
                    Sport = "Rally",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var participantId = (
            await services.Participants.CreateAsync(
                new ParticipantForm
                {
                    FirstName = "Alex",
                    LastName = "Driver",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        (await services.Cache.GetParticipantsAsync(Ct))
            .Select(participant => participant.FirstName + " " + participant.LastName)
            .ShouldBe(["Alex Driver"]);
        var secondParticipantId = (
            await services.Participants.CreateAsync(
                new ParticipantForm
                {
                    FirstName = "Sam",
                    LastName = "Driver",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var seasonId = (
            await services.Seasons.CreateAsync(new SeasonForm { Sport = "f1", Label = "  2026  " }, Ct)
        ).Value;

        var wrongSport = await services.Entries.CreateAsync(
            seasonId,
            new SeasonEntryForm { TeamId = otherSportTeamId, Name = "Rally" },
            Ct
        );
        wrongSport.IsSuccess.ShouldBeFalse();
        wrongSport.Error.Kind.ShouldBe(ErrorKind.Validation);

        var createdEntry = await services.Entries.CreateAsync(
            seasonId,
            new SeasonEntryForm { TeamId = carId, Name = "Scuderia" },
            Ct
        );
        createdEntry.IsSuccess.ShouldBeTrue();
        (await services.Cache.GetTeamsAsync(Ct))
            .Single(team => team.Id == TeamId.From(carId))
            .History.Single()
            .Name.ShouldBe("Scuderia");
        (await services.Cache.GetSeasonEntriesAsync(Ct)).Single().Name.ShouldBe("Scuderia");

        var form = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        form.WinningTeam = otherSportTeamId;
        form.Winners = [participantId];
        var invalidTeam = await services.Seasons.UpdateAsync(seasonId, form, Ct);
        invalidTeam.IsSuccess.ShouldBeFalse();
        invalidTeam.Error.Fields!.ContainsKey(nameof(SeasonForm.WinningTeam)).ShouldBeTrue();

        form.WinningTeam = carId;
        form.Winners = [int.MaxValue];
        var invalidWinner = await services.Seasons.UpdateAsync(seasonId, form, Ct);
        invalidWinner.IsSuccess.ShouldBeFalse();
        invalidWinner.Error.Fields!.ContainsKey(nameof(SeasonForm.Winners)).ShouldBeTrue();

        form.Winners = [participantId, participantId];
        var duplicateWinner = await services.Seasons.UpdateAsync(seasonId, form, Ct);
        duplicateWinner.IsSuccess.ShouldBeFalse();
        duplicateWinner.Error.Fields!.ContainsKey(nameof(SeasonForm.Winners)).ShouldBeTrue();

        form.Winners = [participantId, secondParticipantId];
        form.Label = "";
        (await services.Seasons.UpdateAsync(seasonId, form, Ct)).IsSuccess.ShouldBeTrue();
        var current = (await services.Seasons.GetAsync(seasonId, Ct))!;
        current.Label.ShouldBeNull();
        current.WinningTeamName.ShouldBe("\U0001F1EC\U0001F1E7 Scuderia");
        current.WinningParticipants.ShouldBe(["\U0001F1EC\U0001F1E7 Alex Driver", "\U0001F1EC\U0001F1E7 Sam Driver"]);

        var stale = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        var fresh = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        fresh.Label = "2027";
        (await services.Seasons.UpdateAsync(seasonId, fresh, Ct)).IsSuccess.ShouldBeTrue();
        stale.Label = "stale";
        var conflict = await services.Seasons.UpdateAsync(seasonId, stale, Ct);
        conflict.Error.Kind.ShouldBe(ErrorKind.Conflict);

        var immutableSport = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        immutableSport.Sport = "Rally";
        var rejectedSport = await services.Seasons.UpdateAsync(seasonId, immutableSport, Ct);
        rejectedSport.Error.Kind.ShouldBe(ErrorKind.Validation);

        (await services.Entries.DeleteAsync(seasonId, carId, Ct)).Error.Kind.ShouldBe(ErrorKind.Conflict);
    }

    [Fact]
    public async Task Season_delete_removes_entries_and_winners_but_is_blocked_by_rounds()
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);
        var teamId = (
            await services.Teams.CreateAsync(
                new TeamForm
                {
                    Name = "Team",
                    Sport = "F1",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var participantId = (
            await services.Participants.CreateAsync(
                new ParticipantForm
                {
                    FirstName = "Alex",
                    LastName = "Driver",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var seasonId = (await services.Seasons.CreateAsync(new SeasonForm { Sport = "F1", Label = "2026" }, Ct)).Value;
        await services.Entries.CreateAsync(seasonId, new SeasonEntryForm { TeamId = teamId, Name = "Team 2026" }, Ct);
        var form = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        form.WinningTeam = teamId;
        form.Winners = [participantId];
        (await services.Seasons.UpdateAsync(seasonId, form, Ct)).IsSuccess.ShouldBeTrue();

        var deletion = (await services.Seasons.GetDeleteInfoAsync(seasonId, Ct))!;
        (deletion.EntryCount, deletion.WinnerCount, deletion.RoundCount).ShouldBe((1, 1, 0));
        (await services.Seasons.DeleteAsync(seasonId, Ct)).IsSuccess.ShouldBeTrue();
        (await services.Seasons.GetAsync(seasonId, Ct)).ShouldBeNull();
        (await services.Cache.GetSeasonEntriesAsync(Ct)).ShouldBeEmpty();
        (await services.Cache.GetTeamsAsync(Ct)).Single().History.ShouldBeEmpty();

        var seasonWithRound = (
            await services.Seasons.CreateAsync(new SeasonForm { Sport = "F1", Label = "2027" }, Ct)
        ).Value;
        await VenuesCreateAsyncForTest(fixture);
        await fixture.ExecuteSqlAsync(
            $"INSERT INTO `Round` (`Date`, `Number`, `Season`, `Venue`, `Status`) VALUES ('2027-01-01', 1, {seasonWithRound}, 'Test venue', 'Scheduled')"
        );
        var computedDates = (await services.Seasons.GetAsync(seasonWithRound, Ct))!;
        computedDates.StartDate.ShouldBe(new DateOnly(2027, 1, 1));
        computedDates.EndDate.ShouldBe(new DateOnly(2027, 1, 1));
        (await services.Seasons.ListAsync(cancellationToken: Ct)).Single().StartDate.ShouldBe(new DateOnly(2027, 1, 1));
        (await services.Seasons.DeleteAsync(seasonWithRound, Ct)).Error.Kind.ShouldBe(ErrorKind.Conflict);
        (await services.Seasons.GetAsync(seasonWithRound, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public async Task Season_entry_update_and_delete_validate_name_and_allow_only_non_winners_to_delete()
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);
        var teamId = (
            await services.Teams.CreateAsync(
                new TeamForm
                {
                    Name = "Team",
                    Sport = "F1",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var participantId = (
            await services.Participants.CreateAsync(
                new ParticipantForm
                {
                    FirstName = "Alex",
                    LastName = "Driver",
                    Country = "GB",
                },
                Ct
            )
        ).Value;
        var seasonId = (await services.Seasons.CreateAsync(new SeasonForm { Sport = "F1", Label = "2026" }, Ct)).Value;
        (
            await services.Entries.CreateAsync(seasonId, new SeasonEntryForm { TeamId = teamId, Name = "Original" }, Ct)
        ).IsSuccess.ShouldBeTrue();

        var stale = (await services.Entries.GetFormAsync(seasonId, teamId, Ct))!;
        var edit = (await services.Entries.GetFormAsync(seasonId, teamId, Ct))!;
        edit.Name = "Edited";
        (await services.Entries.UpdateAsync(seasonId, teamId, edit, Ct)).IsSuccess.ShouldBeTrue();
        stale.Name = "Stale";
        (await services.Entries.UpdateAsync(seasonId, teamId, stale, Ct)).Error.Kind.ShouldBe(ErrorKind.Conflict);

        var invalid = (await services.Entries.GetFormAsync(seasonId, teamId, Ct))!;
        invalid.Name = new string('x', SeasonEntryFormValidator.MaxNameLength + 1);
        (await services.Entries.UpdateAsync(seasonId, teamId, invalid, Ct)).Error.Kind.ShouldBe(ErrorKind.Validation);

        var season = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        season.WinningTeam = teamId;
        season.Winners = [participantId];
        (await services.Seasons.UpdateAsync(seasonId, season, Ct)).IsSuccess.ShouldBeTrue();
        (await services.Entries.DeleteAsync(seasonId, teamId, Ct)).Error.Kind.ShouldBe(ErrorKind.Conflict);

        season = (await services.Seasons.GetFormAsync(seasonId, Ct))!;
        season.WinningTeam = null;
        season.Winners = [];
        (await services.Seasons.UpdateAsync(seasonId, season, Ct)).IsSuccess.ShouldBeTrue();
        (await services.Entries.DeleteAsync(seasonId, teamId, Ct)).IsSuccess.ShouldBeTrue();
        (await services.Entries.GetAsync(seasonId, teamId, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task Season_form_validates_trimmed_label_and_maximum_length()
    {
        var services = await StartAsync();
        await services.Sports.CreateAsync(new SportForm { Name = "F1" }, Ct);

        var tooLong = await services.Seasons.CreateAsync(
            new SeasonForm { Sport = "F1", Label = new string('x', SeasonFormValidator.MaxLabelLength + 1) },
            Ct
        );
        tooLong.Error.Fields!.ContainsKey(nameof(SeasonForm.Label)).ShouldBeTrue();

        var created = await services.Seasons.CreateAsync(
            new SeasonForm { Sport = "F1", Label = $" {new string('x', SeasonFormValidator.MaxLabelLength)} " },
            Ct
        );
        created.IsSuccess.ShouldBeTrue();
        (await services.Seasons.GetAsync(created.Value, Ct))!.Label!.Length.ShouldBe(
            SeasonFormValidator.MaxLabelLength
        );
    }

    [Fact]
    public async Task Participant_lookup_refreshes_external_legacy_writes_after_max_age()
    {
        var services = await StartAsync(TimeSpan.FromMilliseconds(50));
        (await services.Cache.GetParticipantsAsync(Ct)).ShouldBeEmpty();

        await fixture.ExecuteSqlAsync(
            "INSERT INTO `Participant` (`Title`, `FirstName`, `LastName`, `Country`) VALUES ('', 'Legacy', 'Driver', 'GB')"
        );
        await Task.Delay(100, Ct);
        await services.Cache.GetParticipantsAsync(Ct);
        await Task.Delay(250, Ct);

        (await services.Cache.GetParticipantsAsync(Ct))
            .Select(participant => participant.FirstName + " " + participant.LastName)
            .ShouldBe(["Legacy Driver"]);
    }

    private static async Task VenuesCreateAsyncForTest(MariaDbFixture fixture)
    {
        await fixture.ExecuteSqlAsync("INSERT INTO `Venue` (`Name`, `Country`) VALUES ('Test venue', 'GB')");
    }
}
