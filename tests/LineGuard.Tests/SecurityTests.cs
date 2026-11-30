using System.Net;
using System.Net.Http.Headers;
using LineGuard.Application.Contracts;
using LineGuard.Domain;

namespace LineGuard.Tests;

public sealed class SecurityTests(LineGuardFactory factory) : IClassFixture<LineGuardFactory>
{
    [Fact]
    public async Task Login_returns_short_lived_access_and_refresh_tokens()
    {
        var client = factory.CreateClient();
        var auth = await client.LoginAsync("opr001");

        Assert.Equal(UserRole.Operator, auth.User.Role);
        Assert.Equal(ShiftCode.Shift1, auth.User.Shift);
        Assert.InRange((auth.AccessTokenExpiresAtUtc - DateTime.UtcNow).TotalMinutes, 14, 15.1);
        Assert.InRange((auth.RefreshTokenExpiresAtUtc - DateTime.UtcNow).TotalHours, 7.9, 8.01);
    }

    [Fact]
    public async Task Operator_must_bind_a_shift()
    {
        var res = await factory.CreateClient().PostJsonAsync("/api/v1/auth/login", new LoginRequest("OPR001", LineGuardFactory.Password, null, null));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        Assert.Equal("SHIFT_REQUIRED", await res.ErrorCodeAsync());
    }

    [Fact]
    public async Task Five_failed_logins_lock_the_account_even_for_the_correct_password()
    {
        var admin = await factory.ClientForAsync("adm001", null);
        var user = await (await admin.PostJsonAsync("/api/v1/users",
            new CreateUserRequest("LOCK01", "Lockout Test", "LockoutPass123", UserRole.Operator))).ReadAsync<UserDto>();

        var client = factory.CreateClient();
        for (var i = 0; i < 5; i++)
        {
            var bad = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("LOCK01", "wrong-password", ShiftCode.Shift1, null));
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            Assert.Equal("INVALID_CREDENTIALS", await bad.ErrorCodeAsync());
        }

        var locked = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("LOCK01", "LockoutPass123", ShiftCode.Shift1, null));
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal("ACCOUNT_LOCKED", await locked.ErrorCodeAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/users/{user.Id}/unlock", null)).StatusCode);
        var ok = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("LOCK01", "LockoutPass123", ShiftCode.Shift1, null));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Unknown_user_and_wrong_password_return_the_same_error()
    {
        var client = factory.CreateClient();
        var unknown = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("NOBODY", "whatever-pass", ShiftCode.Shift1, null));
        var wrong = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("PM001", "whatever-pass", null, null));
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await unknown.ErrorCodeAsync(), await wrong.ErrorCodeAsync());
    }

    [Theory]
    [InlineData("opr001", "GET", "/api/v1/users", HttpStatusCode.Forbidden)]
    [InlineData("opr001", "GET", "/api/v1/audit-logs", HttpStatusCode.Forbidden)]
    [InlineData("opr001", "GET", "/api/v1/qc/pending", HttpStatusCode.Forbidden)]
    [InlineData("qc001", "POST", "/api/v1/batches", HttpStatusCode.Forbidden)]
    [InlineData("pm001", "POST", "/api/v1/alerts/00000000-0000-0000-0000-000000000001/acknowledge", HttpStatusCode.Forbidden)]
    [InlineData("spv001", "GET", "/api/v1/audit-logs/verify", HttpStatusCode.Forbidden)]
    [InlineData("spv001", "GET", "/api/v1/users", HttpStatusCode.Forbidden)]
    [InlineData("adm001", "POST", "/api/v1/batches/00000000-0000-0000-0000-000000000001/capture-weight", HttpStatusCode.Forbidden)]
    [InlineData("pm001", "GET", "/api/v1/audit-logs/verify", HttpStatusCode.OK)]
    [InlineData("qc001", "GET", "/api/v1/qc/pending", HttpStatusCode.OK)]
    [InlineData("qc001", "GET", "/api/v1/machines", HttpStatusCode.OK)]
    public async Task Rbac_matrix_is_enforced(string employeeId, string method, string url, HttpStatusCode expected)
    {
        var shift = employeeId.StartsWith("opr", StringComparison.Ordinal) || employeeId.StartsWith("spv", StringComparison.Ordinal) ? ShiftCode.Shift1 : (ShiftCode?)null;
        var client = await factory.ClientForAsync(employeeId, shift);
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = new StringContent("{}", new MediaTypeHeaderValue("application/json"));
        var res = await client.SendAsync(request);
        Assert.Equal(expected, res.StatusCode);
    }

    [Fact]
    public async Task Requests_without_token_get_401_problem_details()
    {
        var res = await factory.CreateClient().GetAsync("/api/v1/machines");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal("UNAUTHENTICATED", await res.ErrorCodeAsync());
    }

    [Fact]
    public async Task Tampered_or_foreign_tokens_are_rejected()
    {
        var auth = await factory.CreateClient().LoginAsync("pm001", null);
        var parts = auth.AccessToken.Split('.');
        var forged = $"{parts[0]}.{parts[1]}.{new string('A', parts[2].Length)}";

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", forged);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/machines")).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_and_reuse_revokes_the_whole_session()
    {
        var client = factory.CreateClient();
        var first = await client.LoginAsync("pm001", null);

        var second = await (await client.PostJsonAsync("/api/v1/auth/refresh", new RefreshRequest(first.RefreshToken, null))).ReadAsync<AuthResponse>();
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.Equal(first.RefreshTokenExpiresAtUtc, second.RefreshTokenExpiresAtUtc, TimeSpan.FromSeconds(1)); // absolute session lifetime

        // Replay of the rotated token (stolen token scenario).
        var replay = await client.PostJsonAsync("/api/v1/auth/refresh", new RefreshRequest(first.RefreshToken, null));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

        // The legitimate newest token is revoked too, and so is its access token.
        var afterReuse = await client.PostJsonAsync("/api/v1/auth/refresh", new RefreshRequest(second.RefreshToken, null));
        Assert.Equal(HttpStatusCode.Unauthorized, afterReuse.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", second.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/machines")).StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_access_token_immediately()
    {
        var client = factory.CreateClient();
        var auth = await client.LoginAsync("pm001", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/machines")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostJsonAsync("/api/v1/auth/logout", new LogoutRequest(auth.RefreshToken))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/machines")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostJsonAsync("/api/v1/auth/refresh", new RefreshRequest(auth.RefreshToken, null))).StatusCode);
    }

    [Fact]
    public async Task Responses_carry_security_headers_and_correlation_id_without_internals()
    {
        var client = await factory.ClientForAsync("pm001", null);
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "test-corr-123");
        var res = await client.GetAsync($"/api/v1/machines/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", res.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("test-corr-123", res.Headers.GetValues("X-Correlation-Id").Single());
        var body = await res.Content.ReadAsStringAsync();
        Assert.Contains("test-corr-123", body, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_payload_is_rejected_by_validation()
    {
        var spv = await factory.ClientForAsync("spv001");
        var res = await spv.PostJsonAsync("/api/v1/batches", new { machineId = Guid.NewGuid(), productCode = "PP-H350", targetWeightKg = -5, tolerancePct = 50 });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("VALIDATION_FAILED", await res.ErrorCodeAsync());
    }
}

public sealed class RateLimitTests(StrictLoginLimitFactory factory) : IClassFixture<StrictLoginLimitFactory>
{
    [Fact]
    public async Task Login_is_limited_to_five_requests_per_minute()
    {
        var client = factory.CreateClient();
        for (var i = 0; i < 5; i++)
        {
            var res = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("NOBODY", "bad-password", null, null));
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }
        var limited = await client.PostJsonAsync("/api/v1/auth/login", new LoginRequest("NOBODY", "bad-password", null, null));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("RATE_LIMITED", await limited.ErrorCodeAsync());
    }
}
