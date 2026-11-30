using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LineGuard.Application.Contracts;
using LineGuard.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace LineGuard.Tests;

public class LineGuardFactory : WebApplicationFactory<Program>
{
    public const string Password = "TestPass12345";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"lineguard-test-{Guid.NewGuid():N}.db");

    protected virtual int LoginPermitsPerMinute => 10_000;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        var settings = new Dictionary<string, string?>
        {
            ["Database:Provider"] = "Sqlite",
            ["ConnectionStrings:LineGuard"] = $"Data Source={_dbPath}",
            ["Jwt:SigningKey"] = "test-signing-key-that-is-long-enough-0123456789",
            ["Seed:DemoPassword"] = Password,
            ["Simulator:Enabled"] = "false",
            ["Simulator:ScaleSettleSeconds"] = "0.3",
            ["RateLimiting:LoginPermitsPerMinute"] = LoginPermitsPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["RateLimiting:AuthAnonymousPermitsPerMinute"] = "10000",
            ["RateLimiting:ApiPermitsPerMinute"] = "10000",
            ["Https:Redirect"] = "false",
            ["Serilog:MinimumLevel:Default"] = "Warning",
        };
        // UseSetting (not ConfigureAppConfiguration) so values read before Build() in Program.cs are overridden too.
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }
}

public sealed class StrictLoginLimitFactory : LineGuardFactory
{
    protected override int LoginPermitsPerMinute => 5;
}

public static class Api
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static async Task<AuthResponse> LoginAsync(this HttpClient client, string employeeId, ShiftCode? shift = ShiftCode.Shift1, string? password = null)
    {
        var res = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(employeeId, password ?? LineGuardFactory.Password, shift, "test-device"), Json);
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
    }

    public static async Task<HttpClient> ClientForAsync(this LineGuardFactory factory, string employeeId, ShiftCode? shift = ShiftCode.Shift1)
    {
        var client = factory.CreateClient();
        var auth = await client.LoginAsync(employeeId, shift);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return client;
    }

    public static Task<HttpResponseMessage> PostJsonAsync<T>(this HttpClient client, string url, T body) => client.PostAsJsonAsync(url, body, Json);

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"{(int)res.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, Json)!;
    }

    public static async Task<string> ErrorCodeAsync(this HttpResponseMessage res)
    {
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString()! : string.Empty;
    }

    public static async Task<string> SignAsync(this HttpClient client, string password, string purpose, string? employeeId = null)
    {
        var res = await client.PostAsJsonAsync("/api/v1/auth/verify-signature", new { password, purpose, employeeId }, Json);
        return (await res.ReadAsync<SignatureResponse>()).SignatureToken;
    }
}
