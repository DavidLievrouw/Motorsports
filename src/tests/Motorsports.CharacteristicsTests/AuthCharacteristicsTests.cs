using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Motorsports.Auth;
using Motorsports.CharacteristicsTests.Fixtures;
using Motorsports.Common;
using Motorsports.Infrastructure.Auth;
using Motorsports.Infrastructure.Entities;
using Motorsports.Web;
using Shouldly;

namespace Motorsports.CharacteristicsTests;

[Collection(MariaDbCollection.Name)]
public sealed partial class AuthCharacteristicsTests(MariaDbFixture fixture)
{
    private const string Password = "S3cret pässword!";

    private sealed class AuthApp(
        string connectionString,
        int loginLimit,
        bool secureCookies,
        string environment = "Development",
        bool configureKeyRingCertificate = true,
        TestDataProtectionCertificate? keyRingCertificate = null
    ) : WebApplicationFactory<Program>
    {
        private TestDataProtectionCertificate? _keyRingCertificate;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _keyRingCertificate?.Dispose();
            }
        }

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            if (environment != "Development" && configureKeyRingCertificate)
            {
                // Outside Development the key ring must be encrypted with a certificate held outside the database.
                var certificate = keyRingCertificate;
                if (certificate is null)
                {
                    certificate = TestDataProtectionCertificate.Create();
                    _keyRingCertificate = certificate;
                }
                certificate.Configure(builder);
            }

            builder.UseSetting("ConnectionStrings:Motorsports", connectionString);
            builder.UseSetting("Auth:SecureCookies", secureCookies.ToString());
            builder.UseSetting("Auth:Protection:IpAttempts", loginLimit.ToString());
            builder.ConfigureServices(services =>
                services
                    .AddHttpClient(PublicHostHealthCheck.ClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new HealthyPublicHostHandler())
            );
        }

        private sealed class HealthyPublicHostHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken
            ) =>
                Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Motorsports") }
                );
        }

        public HttpClient NewClient() =>
            CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
    }

    private static string LocationPathOf(HttpResponseMessage response) =>
        response.Headers.Location!.IsAbsoluteUri
            ? response.Headers.Location.PathAndQuery
            : response.Headers.Location.OriginalString;

    private async Task<AuthApp> StartAsync(int loginLimit = 1000, bool secureCookies = false)
    {
        await fixture.ResetSchemaAsync();
        return new AuthApp(fixture.ConnectionString, loginLimit, secureCookies);
    }

    private async Task SeedUserAsync(string username, bool force = false, bool deleted = false)
    {
        await using var context = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
        var user = new User
        {
            Id = UserId.From(Guid.NewGuid().ToString()),
            Username = username,
            ForceChangePassword = force,
            IsDeleted = deleted,
        };
        user.PasswordHashV3 = new PasswordHasher<User>().HashPassword(user, Password);
        context.Users.Add(user);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    [GeneratedRegex(
        @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""|<input[^>]*value=""([^""]+)""[^>]*name=""__RequestVerificationToken"""
    )]
    private static partial Regex TokenRegex();

    private static async Task<string> TokenAsync(HttpClient client, string path)
    {
        var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var match = TokenRegex().Match(html);
        match.Success.ShouldBeTrue($"no antiforgery token on {path} ({(int)response.StatusCode})");
        return WebUtility.HtmlDecode(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
    }

    private static async Task<HttpResponseMessage> LoginAsync(
        HttpClient client,
        string username,
        string password,
        string? returnUrl = null,
        string? token = null,
        bool rememberMe = false
    )
    {
        token ??= await TokenAsync(client, "/login");
        var form = new Dictionary<string, string>
        {
            ["Username"] = username,
            ["Password"] = password,
            ["ReturnUrl"] = returnUrl ?? "",
            ["__RequestVerificationToken"] = token,
        };
        if (rememberMe)
        {
            form["RememberMe"] = "true";
        }

        return await client.PostAsync("/login", new FormUrlEncodedContent(form), TestContext.Current.CancellationToken);
    }

    private async Task<string?> V3HashAsync(string username)
    {
        await using var context = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        return await context
            .Users.Where(u => u.Username == username)
            .Select(u => u.PasswordHashV3)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Anonymous_requests_are_redirected_to_login_with_a_local_return_url()
    {
        await using var app = await StartAsync();
        var client = app.NewClient();

        var response = await client.GetAsync("/", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        LocationPathOf(response).ShouldBe("/login?returnUrl=%2F");
    }

    [Fact]
    public async Task Login_and_access_denied_pages_are_public()
    {
        await using var app = await StartAsync();
        var client = app.NewClient();

        (await client.GetAsync("/login", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync("/accessdenied", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.OK
        );
        (await client.GetAsync("/health", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.OK
        );
    }

    [Fact]
    public async Task Blazor_bootstrap_script_is_available_without_login()
    {
        await using var app = await StartAsync();
        var response = await app.NewClient()
            .GetAsync("/_framework/blazor.web.js", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/javascript");
    }

    [Fact]
    public async Task Mobile_recovery_keeps_circuits_for_five_minutes_with_a_bounded_count_and_loads_styles()
    {
        await using var app = await StartAsync();
        var client = app.NewClient();
        var response = await client.GetAsync("/login", TestContext.Current.CancellationToken);
        var page = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var options = app.Services.GetRequiredService<IOptions<CircuitOptions>>().Value;

        options.DisconnectedCircuitRetentionPeriod.ShouldBe(TimeSpan.FromMinutes(5));
        options.DisconnectedCircuitMaxRetained.ShouldBe(20);
        page.ShouldContain("Motorsports.Web.");
        page.ShouldContain(".styles.css");
        page.ShouldContain("Restoring connection");
    }

    [Fact]
    public async Task Responses_include_security_headers()
    {
        await using var app = await StartAsync();
        var client = app.NewClient();
        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);
        response.Headers.Contains("Content-Security-Policy-Report-Only").ShouldBeFalse();
        var contentSecurityPolicy = response.Headers.GetValues("Content-Security-Policy").Single();

        contentSecurityPolicy.ShouldContain("default-src 'self'");
        contentSecurityPolicy.ShouldContain("base-uri 'self'");
        contentSecurityPolicy.ShouldContain("object-src 'none'");
        contentSecurityPolicy.ShouldContain("frame-ancestors 'none'");
        contentSecurityPolicy.ShouldContain("form-action 'self'");
        contentSecurityPolicy.ShouldContain("script-src 'self' 'nonce-");
        contentSecurityPolicy.ShouldContain("style-src 'self' 'unsafe-inline'");
        contentSecurityPolicy.ShouldContain("connect-src 'self' ws: wss:");
        contentSecurityPolicy.ShouldNotContain("unsafe-eval");
        response.Headers.GetValues("Permissions-Policy").ShouldContain("camera=(), microphone=(), geolocation=()");
        response.Headers.GetValues("Referrer-Policy").ShouldContain("strict-origin-when-cross-origin");
        response.Headers.GetValues("X-Content-Type-Options").ShouldContain("nosniff");
        response.Headers.GetValues("X-Frame-Options").ShouldContain("DENY");

        var loginPage = await client.GetAsync("/login", TestContext.Current.CancellationToken);
        var page = WebUtility.HtmlDecode(
            await loginPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)
        );
        loginPage.Headers.Contains("Content-Security-Policy-Report-Only").ShouldBeFalse();
        var loginCsp = loginPage
            .Headers.GetValues("Content-Security-Policy")
            .Single(policy => policy.Contains("default-src 'self'", StringComparison.Ordinal));
        var nonce = Regex.Match(loginCsp, "'nonce-([^']+)'").Groups[1].Value;
        nonce.ShouldNotBeEmpty();
        page.ShouldContain($"<script type=\"importmap\" nonce=\"{nonce}\">");
        page.ShouldContain($"<script nonce=\"{nonce}\" src=");
    }

    [Fact]
    public async Task Production_host_filter_rejects_unexpected_host_headers()
    {
        await using var app = new AuthApp(fixture.ConnectionString, 1000, false, "Production");
        var client = app.NewClient();

        using var allowedRequest = new HttpRequestMessage(HttpMethod.Get, "/health");
        allowedRequest.Headers.Host = "ms.dalion.eu";
        using var rejectedRequest = new HttpRequestMessage(HttpMethod.Get, "/health");
        rejectedRequest.Headers.Host = "evil.example";
        var allowed = await client.SendAsync(allowedRequest, TestContext.Current.CancellationToken);
        var rejected = await client.SendAsync(rejectedRequest, TestContext.Current.CancellationToken);

        allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        rejected.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Production_data_protection_keys_are_encrypted_at_rest()
    {
        await fixture.ResetSchemaAsync();
        await using var app = new AuthApp(fixture.ConnectionString, 1000, false, "Production");
        var client = app.NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/login");
        request.Headers.Host = "ms.dalion.eu";

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var context = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        var keyXml = await context
            .DataProtectionKeys.AsNoTracking()
            .Select(key => key.Xml)
            .SingleAsync(TestContext.Current.CancellationToken);
        keyXml.ShouldNotBeNull();
        keyXml.ShouldContain("encryptedSecret");
    }

    [Fact]
    public void Production_requires_a_key_ring_certificate()
    {
        using var app = new AuthApp(
            fixture.ConnectionString,
            1000,
            false,
            "Production",
            configureKeyRingCertificate: false
        );

        var exception = Should.Throw<InvalidOperationException>(() => app.NewClient());

        exception.ToString().ShouldContain("DataProtection:CertificatePath must be configured");
    }

    [Fact]
    public async Task Antiforgery_cookie_is_secure_when_secure_cookies_are_enabled()
    {
        await using var app = await StartAsync(secureCookies: true);
        var client = app.NewClient();
        client.BaseAddress = new Uri("https://localhost");

        var response = await client.GetAsync("/login", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var cookie = response
            .Headers.GetValues("Set-Cookie")
            .Single(c => c.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));
        cookie.ShouldContain("secure", Case.Insensitive);
        cookie.ShouldContain("httponly", Case.Insensitive);
    }

    [Fact]
    public async Task Data_protection_cookies_survive_another_application_instance()
    {
        await fixture.ResetSchemaAsync();
        await SeedUserAsync("shared-keys");
        await using var first = new AuthApp(fixture.ConnectionString, 1000, false);
        await using var second = new AuthApp(fixture.ConnectionString, 1000, false);
        var firstClient = first.NewClient();
        var login = await LoginAsync(firstClient, "shared-keys", Password);
        var authCookie = login
            .Headers.GetValues("Set-Cookie")
            .Single(cookie => cookie.StartsWith("ms.auth=", StringComparison.Ordinal))
            .Split(';', 2)[0];

        var secondClient = second.NewClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add("Cookie", authCookie);
        var response = await secondClient.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var context = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        (await context.DataProtectionKeys.CountAsync(TestContext.Current.CancellationToken)).ShouldBeGreaterThan(0);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public async Task Restoring_a_backup_without_key_rows_repopulates_the_ring_and_requires_a_new_login(
        string environment
    )
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await fixture.ResetSchemaAsync();
        await SeedUserAsync("restored-user");
        using var certificate = environment == "Production" ? TestDataProtectionCertificate.Create() : null;
        var factory = fixture.CreateContextFactory();
        var host = environment == "Production" ? "ms.dalion.eu" : "localhost";
        string oldCookie;
        string[] oldKeyNames;
        string[] migrationHistory;
        await using (
            var original = new AuthApp(
                fixture.ConnectionString,
                1000,
                false,
                environment,
                keyRingCertificate: certificate
            )
        )
        {
            using var client = original.NewClient();
            client.DefaultRequestHeaders.Host = host;
            using var login = await LoginAsync(client, "restored-user", Password);
            login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            oldCookie = login
                .Headers.GetValues("Set-Cookie")
                .Single(cookie => cookie.StartsWith("ms.auth=", StringComparison.Ordinal))
                .Split(';', 2)[0];
            using var authenticated = await client.GetAsync("/", cancellationToken);
            authenticated.StatusCode.ShouldBe(HttpStatusCode.OK);
            await using var context = await factory.CreateDbContextAsync(cancellationToken);
            oldKeyNames = await context
                .DataProtectionKeys.Select(key => key.FriendlyName!)
                .ToArrayAsync(cancellationToken);
            oldKeyNames.ShouldNotBeEmpty();
            migrationHistory = [.. await context.Database.GetAppliedMigrationsAsync(cancellationToken)];
        }

        await fixture.RestoreBackupWithoutKeyRingAsync(cancellationToken);

        await using (var context = await factory.CreateDbContextAsync(cancellationToken))
        {
            (await context.DataProtectionKeys.CountAsync(cancellationToken)).ShouldBe(0);
            (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).ShouldBe(migrationHistory);
            (await context.Users.CountAsync(user => user.Username == "restored-user", cancellationToken)).ShouldBe(1);
        }

        await using var restored = new AuthApp(
            fixture.ConnectionString,
            1000,
            false,
            environment,
            keyRingCertificate: certificate
        );
        using var restoredClient = restored.NewClient();
        restoredClient.DefaultRequestHeaders.Host = host;
        using var oldSession = new HttpRequestMessage(HttpMethod.Get, "/");
        oldSession.Headers.Add("Cookie", oldCookie);
        using var rejected = await restoredClient.SendAsync(oldSession, cancellationToken);
        rejected.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        LocationPathOf(rejected).ShouldBe("/login?returnUrl=%2F");

        using var newLogin = await LoginAsync(restoredClient, "restored-user", Password);
        newLogin.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        using var home = await restoredClient.GetAsync("/", cancellationToken);
        home.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var restoredContext = await factory.CreateDbContextAsync(cancellationToken);
        var newKeys = await restoredContext
            .DataProtectionKeys.AsNoTracking()
            .Select(key => new { key.FriendlyName, key.Xml })
            .ToArrayAsync(cancellationToken);
        newKeys.ShouldNotBeEmpty();
        newKeys.All(key => !oldKeyNames.Contains(key.FriendlyName)).ShouldBeTrue();
        if (environment == "Production")
        {
            newKeys.All(key => key.Xml?.Contains("encryptedSecret", StringComparison.Ordinal) == true).ShouldBeTrue();
        }
    }

    [Fact]
    public async Task Untrusted_forwarded_for_headers_do_not_bypass_login_rate_limiting()
    {
        await using var app = await StartAsync(loginLimit: 2);
        app.Services.GetRequiredService<IOptions<AuthProtectionOptions>>().Value.IpAttempts.ShouldBe(2);
        var client = app.NewClient();
        var token = await TokenAsync(client, "/login");

        for (var index = 0; index < 2; index++)
        {
            using var request = LoginRequest(token, $"203.0.113.{index + 1}");
            (await client.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
                HttpStatusCode.Redirect
            );
        }

        using var limited = LoginRequest(token, "203.0.113.200");
        (await client.SendAsync(limited, TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.TooManyRequests
        );
    }

    [Fact]
    public async Task Authenticated_navigation_has_a_change_password_link()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("legacy");
        var client = app.NewClient();
        await LoginAsync(client, "legacy", Password);

        var home = await client.GetAsync("/", TestContext.Current.CancellationToken);
        var markup = await home.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        home.StatusCode.ShouldBe(HttpStatusCode.OK);
        markup.ShouldContain("Next up");
        markup.ShouldNotContain("href=\"/account/change-password\"");
    }

    [Fact]
    public async Task Identity_user_logs_in_gets_a_secure_cookie_and_keeps_the_password_hash()
    {
        await using var app = await StartAsync(secureCookies: true);
        await SeedUserAsync("identity");
        var client = app.NewClient();
        client.BaseAddress = new Uri("https://localhost");
        await client.GetAsync("/login", TestContext.Current.CancellationToken);
        var hash = await V3HashAsync("identity");
        hash.ShouldNotBeNullOrEmpty();

        var response = await LoginAsync(client, "identity", Password);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        LocationPathOf(response).ShouldBe("/");
        var cookie = response
            .Headers.GetValues("Set-Cookie")
            .Single(c => c.StartsWith("ms.auth=", StringComparison.Ordinal));
        cookie.ShouldContain("httponly", Case.Insensitive);
        cookie.ShouldContain("samesite=lax", Case.Insensitive);
        cookie.ShouldContain("secure", Case.Insensitive);
        (await V3HashAsync("identity")).ShouldBe(hash);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var secondClient = app.NewClient();
        secondClient.BaseAddress = new Uri("https://localhost");
        var again = await LoginAsync(secondClient, "identity", Password);
        LocationPathOf(again).ShouldBe("/");
    }

    [Fact]
    public async Task Login_without_antiforgery_token_is_rejected_before_authentication_work()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("login-csrf");
        var client = app.NewClient();
        (await client.GetAsync("/login", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await client.PostAsync(
            "/login",
            new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["Username"] = "login-csrf",
                    ["Password"] = Password,
                    ["ReturnUrl"] = "",
                }
            ),
            TestContext.Current.CancellationToken
        );

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.Redirect
        );
        await using var context = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        (
            await context.AuthThrottleStates.SingleAsync(
                state => state.Key == "global",
                TestContext.Current.CancellationToken
            )
        ).Attempts.ShouldBe(0);
    }

    [Theory]
    [InlineData("legacy", "wrong password")]
    [InlineData("nobody", "whatever")]
    [InlineData("", "")]
    public async Task Failed_logins_show_one_generic_message(string username, string password)
    {
        await using var app = await StartAsync();
        await SeedUserAsync("legacy");
        var client = app.NewClient();

        var response = await LoginAsync(client, username, password);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        LocationPathOf(response).ShouldBe("/login?error=1");
        var page = await client.GetStringAsync("/login?error=1", TestContext.Current.CancellationToken);
        page.ShouldContain("Invalid username or password.");
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.Redirect
        );
    }

    [Fact]
    public async Task Deleted_user_cannot_sign_in_and_loses_the_session()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("gone", deleted: true);
        await SeedUserAsync("later");

        LocationPathOf(await LoginAsync(app.NewClient(), "gone", Password)).ShouldBe("/login?error=1");

        var client = app.NewClient();
        await LoginAsync(client, "later", Password);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await fixture.ExecuteSqlAsync("UPDATE `User` SET IsDeleted = 1 WHERE Username = 'later'");
        // The cookie is validated against the store every few minutes at most; a fresh login is refused at once.
        LocationPathOf(await LoginAsync(app.NewClient(), "later", Password)).ShouldBe("/login?error=1");
    }

    [Theory]
    [InlineData("/rounds/5?x=1", "/rounds/5?x=1")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example/", "/")]
    public async Task Only_local_return_urls_are_followed(string returnUrl, string expected)
    {
        await using var app = await StartAsync();
        await SeedUserAsync("legacy");

        var response = await LoginAsync(app.NewClient(), "legacy", Password, returnUrl);

        LocationPathOf(response).ShouldBe(expected);
    }

    [Fact]
    public async Task Login_post_without_antiforgery_token_is_rejected()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("legacy");
        var client = app.NewClient();

        var response = await client.PostAsync(
            "/login",
            new FormUrlEncodedContent(
                new Dictionary<string, string> { ["Username"] = "legacy", ["Password"] = Password }
            ),
            TestContext.Current.CancellationToken
        );

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.Redirect
        );
    }

    [Fact]
    public async Task Login_attempts_are_rate_limited_per_client()
    {
        await using var app = await StartAsync(loginLimit: 3);
        var client = app.NewClient();
        var token = await TokenAsync(client, "/login");

        for (var i = 0; i < 3; i++)
        {
            (await LoginAsync(client, "nobody", "x", token: token)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        (await LoginAsync(client, "nobody", "x", token: token)).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Hosts_share_limits_and_rejections_have_retry_after_without_blocking_health()
    {
        await using var first = await StartAsync(loginLimit: 2);
        var client = first.NewClient();
        await LoginAsync(client, "nobody", "wrong");
        await LoginAsync(client, "nobody", "wrong");
        await using var second = new AuthApp(fixture.ConnectionString, 2, false);
        var otherClient = second.NewClient();
        otherClient.DefaultRequestHeaders.Add("Cookie", "theme=light");

        var blocked = await LoginAsync(otherClient, "another-name", "wrong");

        blocked.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        blocked.Headers.RetryAfter!.Delta!.Value.ShouldBeGreaterThan(TimeSpan.Zero);
        blocked.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var page = await blocked.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        page.ShouldContain("data-theme=\"light\"");
        page.ShouldContain("class=\"auth-card\"");
        page.ShouldContain("role=\"alert\"");
        (
            await otherClient.GetAsync("/_content/Motorsports.Auth/auth.css", TestContext.Current.CancellationToken)
        ).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await otherClient.GetAsync("/health", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.OK
        );
        (await otherClient.GetAsync("/login", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.OK
        );
    }

    [Fact]
    public async Task Device_cookie_is_protected_secure_and_tampering_does_not_bypass_other_limits()
    {
        await using var app = await StartAsync(loginLimit: 1, secureCookies: true);
        var client = app.NewClient();
        client.BaseAddress = new Uri("https://localhost");
        var response = await LoginAsync(client, "nobody", "wrong");
        var cookie = response
            .Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("ms.device=", StringComparison.Ordinal));
        cookie.ShouldContain("httponly", Case.Insensitive);
        cookie.ShouldContain("secure", Case.Insensitive);
        cookie.ShouldContain("samesite=lax", Case.Insensitive);
        cookie.ShouldContain("max-age=2592000", Case.Insensitive);
        var other = app.NewClient();
        other.BaseAddress = new Uri("https://localhost");
        other.DefaultRequestHeaders.Add("Cookie", "ms.device=forged");
        var blocked = await LoginAsync(other, "different", "wrong");
        blocked.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        blocked
            .Headers.GetValues("Set-Cookie")
            .ShouldContain(value => value.StartsWith("ms.device=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Password_hash_concurrency_guard_rejects_before_reserving_database_state()
    {
        await using var app = await StartAsync();
        var client = app.NewClient();
        var token = await TokenAsync(client, "/login");
        var protection = app.Services.GetRequiredService<AuthProtection>();
        using var first = protection.TryEnter();
        using var second = protection.TryEnter();
        using var third = protection.TryEnter();
        using var fourth = protection.TryEnter();
        first.IsAcquired.ShouldBeTrue();
        fourth.IsAcquired.ShouldBeTrue();
        var blocked = await LoginAsync(client, "nobody", "wrong", token: token);
        blocked.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        await using var db = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        (await db.AuthThrottleStates.CountAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task Password_changes_use_the_same_account_failure_budget_as_login()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("protected-user");
        var client = app.NewClient();
        await LoginAsync(client, "protected-user", Password);
        var token = await TokenAsync(client, "/account/change-password");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            (
                await PostChangeAsync(client, token, "wrong", "new password value", "new password value")
            ).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }
        var blocked = await PostChangeAsync(client, token, Password, "new password value", "new password value");
        blocked.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        blocked.Headers.RetryAfter!.Delta!.Value.ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid-token")]
    public async Task Logout_is_post_only_with_antiforgery_and_ends_the_session(string? invalidToken)
    {
        await using var app = await StartAsync();
        await SeedUserAsync("legacy");
        var client = app.NewClient();
        await LoginAsync(client, "legacy", Password);
        var token = await TokenAsync(client, "/");

        (await client.GetAsync("/logout", TestContext.Current.CancellationToken)).StatusCode.ShouldNotBe(
            HttpStatusCode.OK
        );
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var invalidForm = new Dictionary<string, string>();
        if (invalidToken is not null)
        {
            invalidForm["__RequestVerificationToken"] = invalidToken;
        }
        (
            await client.PostAsync(
                "/logout",
                new FormUrlEncodedContent(invalidForm),
                TestContext.Current.CancellationToken
            )
        ).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await client.PostAsync(
            "/logout",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }),
            TestContext.Current.CancellationToken
        );

        LocationPathOf(response).ShouldBe("/login");
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.Redirect
        );
    }

    [Fact]
    public async Task Forced_password_change_blocks_the_app_until_the_password_is_changed()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("forced", force: true);
        var client = app.NewClient();

        var login = await LoginAsync(client, "forced", Password, "/");
        LocationPathOf(login).ShouldStartWith("/account/change-password");

        var blocked = await client.GetAsync("/", TestContext.Current.CancellationToken);
        blocked.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        LocationPathOf(blocked).ShouldStartWith("/account/change-password");

        var token = await TokenAsync(client, "/account/change-password");
        var wrong = await PostChangeAsync(
            client,
            token,
            "not the password",
            "brand new password",
            "brand new password"
        );
        wrong.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await client.GetStringAsync(LocationPathOf(wrong), TestContext.Current.CancellationToken)).ShouldContain(
            "The current password is incorrect."
        );
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.Redirect
        );

        token = await TokenAsync(client, "/account/change-password");
        var weak = await PostChangeAsync(client, token, Password, "short", "short");
        weak.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await client.GetStringAsync(LocationPathOf(weak), TestContext.Current.CancellationToken)).ShouldContain(
            "Review the password requirements"
        );

        token = await TokenAsync(client, "/account/change-password");
        var ok = await PostChangeAsync(client, token, Password, "brand new password", "brand new password");
        ok.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await using var context = await fixture
            .CreateContextFactory()
            .CreateDbContextAsync(TestContext.Current.CancellationToken);
        (
            await context.Users.SingleAsync(u => u.Username == "forced", TestContext.Current.CancellationToken)
        ).ForceChangePassword.ShouldBeFalse();

        // Old password no longer works, the new one does.
        LocationPathOf(await LoginAsync(app.NewClient(), "forced", Password)).ShouldBe("/login?error=1");
        LocationPathOf(await LoginAsync(app.NewClient(), "forced", "brand new password")).ShouldBe("/");
    }

    private static string? AuthCookieOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(c => c.StartsWith("ms.auth=", StringComparison.Ordinal))
            : null;

    private static DateTimeOffset? ExpiresOf(string cookie)
    {
        cookie.ShouldNotContain("max-age", Case.Insensitive);
        var match = Regex.Match(cookie, "expires=([^;]+)", RegexOptions.IgnoreCase);
        return match.Success
            ? DateTimeOffset.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    private static void ShouldExpireInDays(DateTimeOffset? expires, int days)
    {
        expires.ShouldNotBeNull();
        expires.Value.ShouldBeInRange(DateTimeOffset.UtcNow.AddDays(days - 1), DateTimeOffset.UtcNow.AddDays(days + 1));
    }

    [Fact]
    public async Task Remember_me_issues_a_persistent_cookie_and_plain_logins_stay_session_cookies()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("remember");
        var plain = AuthCookieOf(await LoginAsync(app.NewClient(), "remember", Password));
        plain.ShouldNotBeNull();
        ExpiresOf(plain).ShouldBeNull();

        var client = app.NewClient();
        var response = await LoginAsync(client, "remember", Password, rememberMe: true);

        LocationPathOf(response).ShouldBe("/");
        var cookie = AuthCookieOf(response);
        cookie.ShouldNotBeNull();
        ShouldExpireInDays(ExpiresOf(cookie), 30);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var token = await TokenAsync(client, "/");
        await client.PostAsync(
            "/logout",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }),
            TestContext.Current.CancellationToken
        );
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(
            HttpStatusCode.Redirect
        );
    }

    [Fact]
    public async Task Remember_me_lifetime_follows_the_configured_days()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("remember-days");
        using var configured = app.WithWebHostBuilder(builder => builder.UseSetting("Auth:RememberMeDays", "90"));

        var client = configured.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true }
        );
        var cookie = AuthCookieOf(await LoginAsync(client, "remember-days", Password, rememberMe: true));

        cookie.ShouldNotBeNull();
        ShouldExpireInDays(ExpiresOf(cookie), 90);
    }

    [Fact]
    public async Task Remembered_session_survives_a_password_change_and_stays_persistent()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("remember-change");
        var client = app.NewClient();
        await LoginAsync(client, "remember-change", Password, rememberMe: true);

        var token = await TokenAsync(client, "/account/change-password");
        var changed = await PostChangeAsync(client, token, Password, "brand new password", "brand new password");

        changed.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var cookie = AuthCookieOf(changed);
        cookie.ShouldNotBeNull();
        ShouldExpireInDays(ExpiresOf(cookie), 30);
        (await client.GetAsync("/", TestContext.Current.CancellationToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sliding_renewal_keeps_the_window_of_the_ticket()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("sliding");
        var format = app
            .Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(IdentityConstants.ApplicationScheme)
            .TicketDataFormat;

        async Task<HttpResponseMessage> AgedRequestAsync(bool rememberMe, int ageDays, int remainingDays)
        {
            var login = await LoginAsync(app.NewClient(), "sliding", Password, rememberMe: rememberMe);
            var value = AuthCookieOf(login)!.Split(';')[0]["ms.auth=".Length..];
            var ticket = format.Unprotect(value).ShouldNotBeNull();
            var now = DateTimeOffset.UtcNow;
            ticket.Properties.IssuedUtc = now.AddDays(-ageDays);
            ticket.Properties.ExpiresUtc = now.AddDays(remainingDays);
            var aged = format.Protect(ticket);
            var client = app.CreateClient(
                new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false }
            );
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Add("Cookie", $"ms.auth={aged}");
            return await client.SendAsync(request, TestContext.Current.CancellationToken);
        }

        var remembered = await AgedRequestAsync(rememberMe: true, ageDays: 16, remainingDays: 14);
        remembered.StatusCode.ShouldBe(HttpStatusCode.OK);
        var renewed = AuthCookieOf(remembered);
        renewed.ShouldNotBeNull();
        ShouldExpireInDays(ExpiresOf(renewed), 30);

        var session = await AgedRequestAsync(rememberMe: false, ageDays: 4, remainingDays: 3);
        session.StatusCode.ShouldBe(HttpStatusCode.OK);
        var sessionRenewed = AuthCookieOf(session);
        sessionRenewed.ShouldNotBeNull();
        ExpiresOf(sessionRenewed).ShouldBeNull();
        var sessionTicket = format.Unprotect(sessionRenewed.Split(';')[0]["ms.auth=".Length..]).ShouldNotBeNull();
        sessionTicket
            .Properties.ExpiresUtc.ShouldNotBeNull()
            .ShouldBeInRange(
                DateTimeOffset.UtcNow.AddDays(AuthOptions.SessionTicketDays - 1),
                DateTimeOffset.UtcNow.AddDays(AuthOptions.SessionTicketDays + 1)
            );
    }

    [Fact]
    public async Task Failed_login_keeps_the_remember_me_choice_on_the_login_page()
    {
        await using var app = await StartAsync();
        await SeedUserAsync("remember-fail");
        var client = app.NewClient();

        var failed = await LoginAsync(client, "remember-fail", "wrong", "/seasons", rememberMe: true);
        var location = LocationPathOf(failed);
        location.ShouldContain("rememberMe=true");
        location.ShouldContain("returnUrl=%2Fseasons");
        var checkedPage = await client.GetStringAsync(location, TestContext.Current.CancellationToken);
        checkedPage.ShouldMatch("""<input[^>]*name="RememberMe"[^>]*type="checkbox"[^>]*checked""");

        var plainFail = await LoginAsync(client, "remember-fail", "wrong");
        LocationPathOf(plainFail).ShouldBe("/login?error=1");
        var plainPage = await client.GetStringAsync("/login", TestContext.Current.CancellationToken);
        plainPage.ShouldMatch("""<input[^>]*name="RememberMe"[^>]*type="checkbox"[^>]*>""");
        plainPage.ShouldNotMatch("""<input[^>]*name="RememberMe"[^>]*checked""");
    }

    private static async Task<HttpResponseMessage> PostChangeAsync(
        HttpClient client,
        string token,
        string current,
        string next,
        string confirm
    ) =>
        await client.PostAsync(
            "/account/change-password",
            new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = token,
                    ["CurrentPassword"] = current,
                    ["NewPassword"] = next,
                    ["ConfirmPassword"] = confirm,
                }
            ),
            TestContext.Current.CancellationToken
        );

    private static HttpRequestMessage LoginRequest(string token, string forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/login")
        {
            Content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["Username"] = "nobody",
                    ["Password"] = "x",
                    ["ReturnUrl"] = "",
                    ["__RequestVerificationToken"] = token,
                }
            ),
        };
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return request;
    }
}
