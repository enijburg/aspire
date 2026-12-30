using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Aspire.ApiManagementSimulator;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Tokens;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class JwtAndRateLimitPolicyTests
{
    [TestMethod]
    public async Task ValidJwt_RequiresAllClaimsAndExposesValidatedSubject()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var config = new TemporaryPolicy(Jwt(key) + """
            <rate-limit-by-key calls="1" renewal-period="10"
              counter-key='@(((Jwt)context.Variables["jwt"]).Claims.GetValueOrDefault("sub", ""))' />
            """);
        var policy = InboundPolicy.Load(config.Path, null);
        Assert.IsTrue(await policy.ApplyAsync(Context(Token(key, subject: "one"))));
        var limited = Context(Token(key, subject: "one"));
        Assert.IsFalse(await policy.ApplyAsync(limited));
        Assert.AreEqual(429, limited.Response.StatusCode);
        Assert.IsTrue(await policy.ApplyAsync(Context(Token(key, subject: "two"))));
    }

    [TestMethod]
    [DataRow("missing")]
    [DataRow("malformed")]
    [DataRow("wrong-signature")]
    [DataRow("wrong-issuer")]
    [DataRow("wrong-audience")]
    [DataRow("expired")]
    [DataRow("not-yet-valid")]
    [DataRow("missing-scope")]
    [DataRow("invalid-scope")]
    [DataRow("unsigned")]
    [DataRow("wrong-scheme")]
    [DataRow("duplicate")]
    public async Task InvalidJwt_IsRejectedBeforeRateLimit(string scenario)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var config = new TemporaryPolicy(Jwt(key) + """
            <rate-limit-by-key calls="1" renewal-period="10" counter-key="global" />
            """);
        var policy = InboundPolicy.Load(config.Path, null);
        var now = DateTime.UtcNow;
        var token = scenario switch
        {
            "missing" => null,
            "malformed" => "not.a.jwt",
            "wrong-signature" => Token(RandomNumberGenerator.GetBytes(32)),
            "wrong-issuer" => Token(key, issuer: "wrong"),
            "wrong-audience" => Token(key, audience: "wrong"),
            "expired" => Token(key, start: now.AddHours(-2), end: now.AddHours(-1)),
            "not-yet-valid" => Token(key, start: now.AddHours(1), end: now.AddHours(2)),
            "missing-scope" => Token(key, scope: null),
            "invalid-scope" => Token(key, scope: "read"),
            "unsigned" => Token(null),
            _ => Token(key)
        };
        var context = Context(token);
        if (scenario == "wrong-scheme")
        {
            context.Request.Headers.Authorization = "Basic " + token;
        }
        else if (scenario == "duplicate")
        {
            context.Request.Headers.Authorization = new[] { "Bearer " + token, "Bearer " + token };
        }
        Assert.IsFalse(await policy.ApplyAsync(context));
        Assert.AreEqual(401, context.Response.StatusCode);
        Assert.AreEqual("Bearer", context.Response.Headers.WWWAuthenticate.ToString());
        // A rejected token cannot use up the authenticated client's allowance.
        Assert.IsTrue(await policy.ApplyAsync(Context(Token(key))));
    }

    [TestMethod]
    public async Task MountedSigningKey_ValidatesAndMissingOrInvalidFileFailsClosed()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var config = new TemporaryPolicy(Jwt(key)
            .Replace(Convert.ToBase64String(key), "{{dev-jwt-signing-key}}", StringComparison.Ordinal));
        var keyFile = Path.Combine(Path.GetDirectoryName(config.Path)!, "key");
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(config.Path, null));
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(config.Path, null, signingKeyFile: keyFile));
        File.WriteAllText(keyFile, "invalid");
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(config.Path, null, signingKeyFile: keyFile));
        File.WriteAllText(keyFile, Convert.ToBase64String(key));
        var policy = InboundPolicy.Load(config.Path, null, signingKeyFile: keyFile);
        Assert.IsTrue(await policy.ApplyAsync(Context(Token(key))));
        Assert.IsFalse(await policy.ApplyAsync(Context(Token(RandomNumberGenerator.GetBytes(32)))));
    }

    [TestMethod]
    public async Task PolicyActivity_ContainsOnlyBoundedMetadata()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        using var config = new TemporaryPolicy(Jwt(key));
        using var parent = new Activity("policy-test").SetIdFormat(ActivityIdFormat.W3C).Start();
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PolicyPipeline.TelemetryName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentSpanId == parent.SpanId)
                    activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        var policy = InboundPolicy.Load(config.Path, null);
        Assert.IsTrue(await policy.ApplyAsync(Context(Token(key, subject: "private-subject"))));
        Assert.IsFalse(await policy.ApplyAsync(Context("malformed-token")));
        Assert.HasCount(2, activities);
        CollectionAssert.AreEquivalent(
            new[] { "continue", "reject" },
            activities.Select(activity => activity.GetTagItem("apim.policy.outcome") as string).ToArray());
        foreach (var activity in activities)
        {
            Assert.AreEqual("validate-jwt", activity.GetTagItem("apim.policy.name"));
            Assert.IsTrue(activity.TagObjects.All(tag => tag.Key is
                "apim.policy.name" or "apim.policy.outcome" or "http.response.status_code"));
        }
    }

    [TestMethod]
    public async Task SlidingWindow_ExpiresAndReturnsRetryAfter()
    {
        using var config = new TemporaryPolicy("""
            <rate-limit-by-key calls="2" renewal-period="10" counter-key="global"
              remaining-calls-header-name="X-Remaining" total-calls-header-name="X-Total" />
            """);
        var clock = new ManualClock();
        var policy = InboundPolicy.Load(config.Path, null, clock);
        var first = Context();
        Assert.IsTrue(await policy.ApplyAsync(first));
        Assert.AreEqual("1", first.Response.Headers["X-Remaining"].ToString());
        Assert.AreEqual("2", first.Response.Headers["X-Total"].ToString());
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.IsTrue(await policy.ApplyAsync(Context()));
        clock.Advance(TimeSpan.FromSeconds(2));
        var blocked = Context();
        Assert.IsFalse(await policy.ApplyAsync(blocked));
        Assert.AreEqual(429, blocked.Response.StatusCode);
        Assert.AreEqual("4", blocked.Response.Headers.RetryAfter.ToString());
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.IsTrue(await policy.ApplyAsync(Context()));
        var blockedAgain = Context();
        Assert.IsFalse(await policy.ApplyAsync(blockedAgain));
        Assert.AreEqual("4", blockedAgain.Response.Headers.RetryAfter.ToString());
    }

    [TestMethod]
    public async Task SyntheticKeyAndIp_ArePartitionedAndMissingKeyIsRejected()
    {
        using var config = new TemporaryPolicy("""
            <rate-limit-by-key calls="1" renewal-period="10"
              counter-key='@(context.Request.Headers.GetValueOrDefault("X-Synthetic-Key", ""))' />
            """);
        var policy = InboundPolicy.Load(config.Path, "X-Synthetic-Key");
        var missing = Context();
        Assert.IsFalse(await policy.ApplyAsync(missing));
        Assert.AreEqual(400, missing.Response.StatusCode);
        foreach (var value in new[] { "one", "two" })
        {
            var client = Context();
            client.Request.Headers["X-Synthetic-Key"] = value;
            Assert.IsTrue(await policy.ApplyAsync(client));
            var repeat = Context();
            repeat.Request.Headers["X-Synthetic-Key"] = value;
            Assert.IsFalse(await policy.ApplyAsync(repeat));
            Assert.AreEqual(429, repeat.Response.StatusCode);
        }

        using var ipConfig = new TemporaryPolicy("""
            <rate-limit-by-key calls="1" renewal-period="10" counter-key="@(context.Request.IpAddress)" />
            """);
        var ipPolicy = InboundPolicy.Load(ipConfig.Path, null);
        foreach (var address in new[] { "127.0.0.1", "127.0.0.2" })
        {
            var client = Context();
            client.Connection.RemoteIpAddress = IPAddress.Parse(address);
            Assert.IsTrue(await ipPolicy.ApplyAsync(client));
        }
    }

    [TestMethod]
    public async Task ConcurrentRequests_RespectExactLimit()
    {
        using var config = new TemporaryPolicy("""
            <rate-limit-by-key calls="10" renewal-period="60" counter-key="global" />
            """);
        var policy = InboundPolicy.Load(config.Path, null, new ManualClock());
        var results = await Task.WhenAll(Enumerable.Range(0, 100)
            .Select(_ => Task.Run(() => policy.ApplyAsync(Context()))));
        Assert.AreEqual(10, results.Count(result => result));
    }

    [TestMethod]
    [DataRow("<rate-limit-by-key calls='0' renewal-period='1' counter-key='global'/>")]
    [DataRow("<rate-limit-by-key calls='1' renewal-period='301' counter-key='global'/>")]
    [DataRow("<rate-limit-by-key calls='1' renewal-period='10' counter-key='@(1 + 1)'/>")]
    [DataRow("<rate-limit-by-key calls='1' renewal-period='10' counter-key='@(context.Request.Headers.GetValueOrDefault(&quot;X-Spoof&quot;, &quot;&quot;))'/>")]
    [DataRow("<rate-limit-by-key calls='1' renewal-period='10' counter-key='@(((Jwt)context.Variables[&quot;jwt&quot;]).Claims.GetValueOrDefault(&quot;sub&quot;, &quot;&quot;))'/>")]
    [DataRow("<validate-jwt require-signed-tokens='false'/>")]
    [DataRow("<validate-jwt require-expiration-time='false'/>")]
    [DataRow("<validate-jwt><openid-config url='https://example.test'/></validate-jwt>")]
    [DataRow("<validate-jwt><issuer-signing-keys><key>bad</key></issuer-signing-keys></validate-jwt>")]
    public void UnsupportedOrUnsafePolicy_FailsAtStartup(string policy)
    {
        using var config = new TemporaryPolicy(policy);
        Assert.ThrowsExactly<InvalidOperationException>(() => InboundPolicy.Load(config.Path, "X-Synthetic-Key"));
    }

    private static DefaultHttpContext Context(string? token = null)
    {
        var context = new DefaultHttpContext();
        if (token is not null)
        {
            context.Request.Headers.Authorization = "Bearer " + token;
        }
        return context;
    }

    private static string Token(byte[]? key, string subject = "client", string issuer = "issuer",
        string audience = "audience", string? scope = "read write", DateTime? start = null, DateTime? end = null)
    {
        var claims = new List<Claim> { new("sub", subject) };
        if (scope is not null)
        {
            claims.Add(new Claim("scope", scope));
        }
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(issuer, audience, claims,
            start ?? DateTime.UtcNow.AddMinutes(-1), end ?? DateTime.UtcNow.AddMinutes(5),
            key is null ? null : new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256)));
    }

    private static string Jwt(byte[] key) => $"""
        <validate-jwt header-name="Authorization" require-scheme="Bearer" output-token-variable-name="jwt">
          <issuer-signing-keys><key>{Convert.ToBase64String(key)}</key></issuer-signing-keys>
          <audiences><audience>audience</audience></audiences>
          <issuers><issuer>issuer</issuer></issuers>
          <required-claims><claim name="scope" match="all" separator=" ">
            <value>read</value><value>write</value>
          </claim></required-claims>
        </validate-jwt>
        """;

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        internal void Advance(TimeSpan amount) => Interlocked.Add(ref _timestamp, amount.Ticks);
    }

    private sealed class TemporaryPolicy : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("gateway-jwt-rate-");

        internal TemporaryPolicy(string content)
        {
            Path = System.IO.Path.Combine(_directory.FullName, "policy.xml");
            File.WriteAllText(Path, "<policies><inbound>" + content + "</inbound></policies>");
        }

        internal string Path { get; }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
