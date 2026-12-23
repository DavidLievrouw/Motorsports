using System.Globalization;
using Microsoft.Playwright;

namespace Motorsports.PlaywrightTests;

[Collection(PlaywrightCollection.Name)]
public sealed class RoundsHomeBrowserTests(PlaywrightSuiteFixture fixture) : BrowserRegressionTestBase(fixture)
{
    [Theory]
    [MemberData(nameof(BrowserTestData.Profiles), MemberType = typeof(BrowserTestData))]
    public async Task Home_lists_current_seasons_last_without_horizontal_overflow(string profileName)
    {
        await Fixture.ResetThrottleStateAsync();
        var username = await Fixture.CreateUserAsync();
        await using var browser = await Fixture.OpenBrowserAsync(profileName);
        var touchProfile = IsTouchProfile(profileName);
        var label = $"PWC {Guid.NewGuid().ToString("N")[..8]}";
        var seasonId = await Fixture.CreateSeasonAsync(label, "PWCurrent");
        var openId = await Fixture.CreateRoundAsync(seasonId, new DateOnly(2099, 1, 1), "PW open");
        var doneId = await Fixture.CreateRoundAsync(seasonId, new DateOnly(2098, 12, 1), "PW done", "Finished");

        try
        {
            await ExecuteWithDiagnosticsAsync(
                browser,
                "Home current seasons",
                async () =>
                {
                    await SignInAsync(browser, username, touchProfile);
                    await browser.NavigateInteractiveAsync(Fixture.BaseUrl);
                    var page = browser.Page;
                    var headings = page.GetByRole(AriaRole.Heading, new() { Level = 2 });
                    await Assertions.Expect(headings.Last).ToHaveTextAsync("Current seasons");
                    var tile = page.Locator(".home-round").Filter(new() { HasText = label });
                    await Assertions.Expect(tile.GetByText("1/2 rounds done")).ToBeVisibleAsync();
                    await Assertions
                        .Expect(tile.GetByRole(AriaRole.Link, new() { Name = label }))
                        .ToHaveAttributeAsync("href", $"/seasons/details/{seasonId}");
                    Assert.False(
                        await page.EvaluateAsync<bool>(
                            "() => document.documentElement.scrollWidth > window.innerWidth + 1"
                        ),
                        $"{profileName} has horizontal page overflow on /."
                    );
                    browser.AssertNoBrowserErrors();
                }
            );
        }
        finally
        {
            await Fixture.DeleteRoundAsync(openId);
            await Fixture.DeleteRoundAsync(doneId);
        }
    }

    [Theory]
    [MemberData(nameof(BrowserTestData.Profiles), MemberType = typeof(BrowserTestData))]
    public async Task Home_shows_event_history_under_the_very_next_up_tile(string profileName)
    {
        await Fixture.ResetThrottleStateAsync();
        var username = await Fixture.CreateUserAsync();
        await using var browser = await Fixture.OpenBrowserAsync(profileName);
        var touchProfile = IsTouchProfile(profileName);
        var seasonId = await Fixture.CreateSeasonAsync("PWHOME", "PWHome");
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var historyName = $"PW History {suffix}";
        var nextName = $"PW Very next {suffix}";
        var historyId = await Fixture.CreateRoundAsync(seasonId, new DateOnly(1999, 5, 1), historyName, "Finished");
        var nextId = await Fixture.CreateRoundAsync(seasonId, new DateOnly(2000, 1, 1), nextName);

        try
        {
            await ExecuteWithDiagnosticsAsync(
                browser,
                "Home very next up history",
                async () =>
                {
                    await SignInAsync(browser, username, touchProfile);
                    await browser.NavigateInteractiveAsync(Fixture.BaseUrl);
                    var tile = browser.Page.Locator(".home-round").Filter(new() { HasText = nextName }).First;
                    await Assertions.Expect(tile.GetByText("Event history (last 10 years)")).ToBeVisibleAsync();
                    await Assertions.Expect(tile).ToContainTextAsync(historyName);
                    browser.AssertNoBrowserErrors();
                }
            );
        }
        finally
        {
            await Fixture.DeleteRoundAsync(nextId);
            await Fixture.DeleteRoundAsync(historyId);
        }
    }

    [Theory]
    [MemberData(nameof(BrowserTestData.Profiles), MemberType = typeof(BrowserTestData))]
    public async Task Due_round_can_be_created_and_marked_ready_to_watch(string profileName)
    {
        await Fixture.ResetThrottleStateAsync();
        var username = await Fixture.CreateUserAsync();
        await using var browser = await Fixture.OpenBrowserAsync(profileName);
        var touchProfile =
            profileName.StartsWith("Pixel", StringComparison.Ordinal)
            || profileName.StartsWith("iPhone", StringComparison.Ordinal);
        var roundName = $"PW Today {Guid.NewGuid():N}"[..16];

        await ExecuteWithDiagnosticsAsync(
            browser,
            "Round date entry and Ready to watch workflow",
            async () =>
            {
                await SignInAsync(browser, username, touchProfile);
                await browser.NavigateInteractiveAsync($"{Fixture.BaseUrl}/seasons/1/rounds/create");
                var today = await browser.Page.EvaluateAsync<string>("() => new Date().toISOString().slice(0, 10)");
                var date = browser.Page.GetByLabel("Date");
                await FillDateAsync(date, today);
                Assert.Equal(today, await date.InputValueAsync());
                var number = browser.Page.GetByRole(AriaRole.Spinbutton, new() { Name = "Number" });
                await number.FillAsync("0");
                await number.PressAsync("Tab");
                Assert.Equal("0", await number.InputValueAsync());
                await browser.Page.GetByLabel("Name", new() { Exact = true }).FillAsync(roundName);
                await SelectAutocompleteAsync(browser.Page, "Venue", "Silverstone", "Silverstone", touchProfile);
                await ActivateAsync(browser.Page.GetByRole(AriaRole.Button, new() { Name = "Create" }), touchProfile);
                await WaitForUrlAsync(browser.Page, "**/rounds/details/*");
                var roundId = int.Parse(
                    new Uri(browser.Page.Url).Segments[^1].TrimEnd('/'),
                    CultureInfo.InvariantCulture
                );
                await browser.ReloadInteractiveAsync();
                await Assertions.Expect(browser.Page.Locator("body")).ToContainTextAsync(roundName);

                await browser.NavigateInteractiveAsync(Fixture.BaseUrl);
                await browser.Page.GetByRole(AriaRole.Heading, new() { Name = "Next up", Exact = true }).WaitForAsync();
                var readyButton = browser
                    .Page.Locator(".home-round")
                    .Filter(new() { HasText = roundName })
                    .GetByRole(AriaRole.Button, new() { Name = "Ready to watch" });
                var readyResponse = browser.Page.WaitForResponseAsync(response =>
                    response.Url == $"{Fixture.BaseUrl}/rounds/{roundId}/ready-to-watch"
                    && response.Request.Method == "POST"
                );
                await ActivateAsync(readyButton, touchProfile);
                Assert.Equal(302, (await readyResponse).Status);
                await readyButton.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
                browser.AssertNoBrowserErrors();
            }
        );
    }
}
