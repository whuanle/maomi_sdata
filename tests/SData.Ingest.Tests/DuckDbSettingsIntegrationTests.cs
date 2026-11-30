using System.IdentityModel.Tokens.Jwt;
using System.Net;
using Mediator;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using SData.Database;
using SData.Infra.Api;
using SData.Infra.Api.Conventions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Settings;
using SData.Settings.Api;
using SData.Settings.Handlers;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using Xunit;

namespace SData.Ingest.Tests;

public class DuckDbSettingsIntegrationTests
{
    [Fact]
    public async Task RuntimeSettings_AdminOnly_AndLegacyMemoryOverrideDoesNotChangeStartup()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sdata-memory-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var options = new SystemOptions();
        options.Database.Path = Path.Combine(directory, "settings.db");
        options.DuckDb.Path = Path.Combine(directory, "data.duckdb");
        var key = new SymmetricSecurityKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        try
        {
            await using (var app = Build(options, key))
            {
                await PrepareDatabaseAsync(app);
                var settings = app.Services.GetRequiredService<ISystemSettingsProvider>();
                await settings.SaveAsync("duckdb", """{"memoryLimit":"3GB"}""", default);
                await settings.SaveAsync(SettingKeys.Runtime, """{"duckDb":{"maxQueryDays":17}}""", default);
                await app.StartAsync();
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var client = new HttpClient { BaseAddress = new Uri(address) };
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/settings")).StatusCode);
                foreach (var role in new[] { "readonly", "write" })
                {
                    client.DefaultRequestHeaders.Authorization = new("Bearer", Token(role, key));
                    Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/settings")).StatusCode);
                }

                client.DefaultRequestHeaders.Authorization = new("Bearer", Token("admin", key));
                Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync("/api/settings/duckdb", new { memoryLimit = "3GB" })).StatusCode);
                var queried = await client.GetFromJsonAsync<JsonElement>("/api/settings");
                var duckDb = queried.GetProperty("runtime").GetProperty("duckDb");
                Assert.Equal(17, duckDb.GetProperty("maxQueryDays").GetInt32());
                Assert.False(duckDb.TryGetProperty("memoryLimit", out _));
                AssertUsesAutoTuning(app);
                await app.StopAsync();
            }

            await using (var restarted = Build(options, key))
            {
                await restarted.StartAsync();
                AssertUsesAutoTuning(restarted);
                Assert.Equal(17, restarted.Services.GetRequiredService<ISystemSettingsProvider>().GetRuntime().DuckDb.MaxQueryDays);
                await restarted.StopAsync();
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static WebApplication Build(SystemOptions options, SecurityKey key)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(options);
        builder.Services.AddDbContext<DatabaseContext>(o => o.UseSqlite("Data Source=" + options.Database.Path));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<IUserContext, UserContext>();
        builder.Services.AddScoped<IUserContextProvider, DefaultUserContextProvider>();
        builder.Services.AddSingleton<IIdProvider>(new DefaultIdProvider(1));
        builder.Services.AddSingleton<ISystemSettingsProvider, SystemSettingsProvider>();
        builder.Services.AddSingleton<ITuningState, TuningState>();
        builder.Services.AddSingleton<DuckDbConnectionManager>();
        builder.Services.AddSingleton<DuckDbSchemaBootstrapper>();
        builder.Services.AddSingleton<IS3SecretManager, S3SecretManager>();
        builder.Services.AddHostedService<StoreInitializer>();
        builder.Services.AddMediator();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
            o.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false, ValidateAudience = false, ValidateLifetime = true,
                IssuerSigningKey = key, ValidateIssuerSigningKey = true,
            });
        builder.Services.AddAuthorization();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<BusinessExceptionHandler>();
        builder.Services.AddControllers(o => o.Conventions.Add(new ApiRouteConvention("api")))
            .AddApplicationPart(typeof(SettingsController).Assembly);
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        return app;
    }

    private static async Task PrepareDatabaseAsync(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreatedAsync();
    }

    private static void AssertUsesAutoTuning(WebApplication app)
    {
        var tuning = app.Services.GetRequiredService<ITuningState>();
        var manager = app.Services.GetRequiredService<DuckDbConnectionManager>();
        Assert.Equal(tuning.DuckDbMemoryLimit, manager.MemoryLimit);
        Assert.NotEmpty(manager.EffectiveMemoryLimit);
    }

    private static string Token(string role, SecurityKey key)
        => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            claims: [new Claim(ClaimTypes.Role, role), new Claim("userid", "1")],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));
}
