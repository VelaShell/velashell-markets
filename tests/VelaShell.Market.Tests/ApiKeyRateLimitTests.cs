using System.Net;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VelaShell.Market.Api.Options;
using VelaShell.Market.Api.Services;
using VelaShell.Market.Api.Services.ApiKeys;
using VelaShell.Market.Domain;

namespace VelaShell.Market.Tests;

/// <summary>API 密钥限流策略与 <see cref="RateLimiterOnce.UseRateLimiterOnce" /> 幂等性。</summary>
[TestClass]
public class ApiKeyRateLimitTests
{
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>MSTest 注入。</summary>
    public TestContext TestContext { get; set; } = null!;

    private CancellationToken Ct => TestContext.CancellationToken;

    [TestMethod]
    public async Task ApiKeyRateLimit_LimitsPerKeyAndDoesNotAffectAnotherKey()
    {
        InMemoryApiKeyStore store = new();
        GeneratedApiKey keyA = ApiKeyFormat.Generate();
        GeneratedApiKey keyB = ApiKeyFormat.Generate();
        DateTime created = BaseNow.UtcDateTime;
        DateTime expires = created.AddDays(90);

        foreach (GeneratedApiKey g in (GeneratedApiKey[])[keyA, keyB])
        {
            Assert.IsTrue(await store.TryInsertAsync(new()
            {
                Id = g.KeyId,
                OwnerSubject = PublishApiHost.Owner,
                Name = "ci",
                SecretHash = g.SecretHash,
                Patterns = ["*"],
                Permissions = [ApiKeyPermission.Read],
                CreatedAt = created,
                ExpiresAt = expires,
                PurgeAt = expires.AddDays(180)
            }, Ct));
        }

        ApiKeyOptions options = new() { Enabled = true, RequestsPerMinute = 2 };
        await using PublishApiHost host = await PublishApiHost.StartAsync(Ct, keyStore: store, options: options, time: new SalesClock(BaseNow));

        using (HttpResponseMessage r1 = await host.SendWithKeyAsync(keyA.Key, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            Assert.AreEqual(HttpStatusCode.OK, r1.StatusCode);
        }
        using (HttpResponseMessage r2 = await host.SendWithKeyAsync(keyA.Key, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            Assert.AreEqual(HttpStatusCode.OK, r2.StatusCode);
        }
        using (HttpResponseMessage r3 = await host.SendWithKeyAsync(keyA.Key, HttpMethod.Get, "/api/publish/whoami", Ct))
        {
            JsonElement json = await PublishApiHost.ReadJsonAsync(r3, HttpStatusCode.TooManyRequests, Ct);
            Assert.AreEqual("rate_limited", json.GetProperty("code").GetString());
            Assert.IsTrue(r3.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values));
            Assert.IsTrue(int.TryParse(values.Single(), out int seconds) && seconds >= 1);
        }

        // 另一把密钥独立计数,不受影响
        using HttpResponseMessage other = await host.SendWithKeyAsync(keyB.Key, HttpMethod.Get, "/api/publish/whoami", Ct);
        Assert.AreEqual(HttpStatusCode.OK, other.StatusCode);
    }

    [TestMethod]
    public async Task UseRateLimiterOnce_CallingTwiceDoesNotDoubleChargePermits()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy("probe", _ => RateLimitPartition.GetFixedWindowLimiter("single", _ => new()
            {
                PermitLimit = 2,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
        });

        await using WebApplication app = builder.Build();
        // 连续装两次:若没有幂等保护,每次请求会扣两张票,第二次就会 429。
        app.UseRateLimiterOnce();
        app.UseRateLimiterOnce();
        app.MapGet("/probe", () => Results.Ok()).RequireRateLimiting("probe");
        await app.StartAsync(Ct);

        using HttpClient client = new(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(app.Urls.Single()) };
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/probe", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/probe", Ct)).StatusCode);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, (await client.GetAsync("/probe", Ct)).StatusCode);
    }
}
