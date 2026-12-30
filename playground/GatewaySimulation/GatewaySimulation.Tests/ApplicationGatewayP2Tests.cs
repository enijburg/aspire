using Aspire.ApplicationGatewaySimulator.Features.Configuration;
using Aspire.ApplicationGatewaySimulator.Features.ConnectionDraining;
using Aspire.ApplicationGatewaySimulator.Features.Diagnostics;
using Aspire.ApplicationGatewaySimulator.Features.Errors;
using Aspire.ApplicationGatewaySimulator.Features.MutualTls;
using Aspire.ApplicationGatewaySimulator.Features.Redirection;
using Aspire.ApplicationGatewaySimulator.Features.SessionAffinity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class ApplicationGatewayP2Tests
{
    [TestMethod]
    public async Task DrainDeadlineBelongsToOriginalRegistrationGeneration()
    {
        using var member = new MemberLifecycle(1);
        using var original = member.Acquire(sticky: false);
        Assert.IsNotNull(original);
        Assert.IsTrue(member.SetRegistered(false));
        Assert.IsNull(member.Acquire(sticky: false));
        using var sticky = member.Acquire(sticky: true);
        Assert.IsNotNull(sticky);
        Assert.IsTrue(member.SetRegistered(true));
        using var newRequest = member.Acquire(sticky: false);
        Assert.IsNotNull(newRequest);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = original.DrainToken.Register(() => completion.TrySetResult());
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(sticky.DrainToken.IsCancellationRequested);
        Assert.IsFalse(newRequest.DrainToken.IsCancellationRequested);
    }

    [TestMethod]
    public void MembershipSnapshotOnlyAllowsKnownUniqueMembers()
    {
        var config = new GatewayConfiguration();
        config.BackendPools["primary"] = new() { Destinations = new() { ["a"] = "https://a.synthetic.test" } };
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """{"primary":["a"]}""");
            Assert.IsFalse(MembershipSnapshot.Load(file, config).IsRegistered("PRIMARY", "A"));
            File.WriteAllText(file, """{}""");
            Assert.IsTrue(MembershipSnapshot.Load(file, config).IsRegistered("primary", "a"));
            File.WriteAllText(file, """{"primary":["unknown"]}""");
            Assert.ThrowsExactly<InvalidOperationException>(() => MembershipSnapshot.Load(file, config));
            File.WriteAllText(file, """{"primary":["a","a"]}""");
            Assert.ThrowsExactly<InvalidOperationException>(() => MembershipSnapshot.Load(file, config));
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public void RedirectIncludesOnlyExplicitlySelectedComponents()
    {
        var config = new GatewayConfiguration();
        var context = new DefaultHttpContext();
        context.Request.Path = "/synthetic value";
        context.Request.QueryString = new("?x=1");
        var redirect = new RedirectOptions { TargetUrl = "https://external.synthetic.test/base?fixed=1", StatusCode = 303 };
        GatewayRedirect.Validate(redirect, config);
        Assert.AreEqual("https://external.synthetic.test/base/synthetic%20value?fixed=1&x=1",
            GatewayRedirect.Location(context.Request, redirect, config));
        redirect.IncludePath = false;
        redirect.IncludeQueryString = false;
        Assert.AreEqual("https://external.synthetic.test/base?fixed=1", GatewayRedirect.Location(context.Request, redirect, config));
        redirect.TargetUrl = "file:///synthetic";
        Assert.ThrowsExactly<InvalidOperationException>(() => GatewayRedirect.Validate(redirect, config));
        redirect.TargetUrl = "https://external.synthetic.test/";
        redirect.StatusCode = 308;
        Assert.ThrowsExactly<InvalidOperationException>(() => GatewayRedirect.Validate(redirect, config));
    }

    [TestMethod]
    public void AffinityTokensAreScopedAndRevocationRequiresStrictAuthentication()
    {
        var key = new byte[32];
        var first = new AffinityCookies("primary", "standard", "ApplicationGatewayAffinity", key);
        var second = new AffinityCookies("secondary", "standard", "ApplicationGatewayAffinity", key);
        Assert.AreNotEqual(first.Token("a"), first.Token("b"));
        Assert.AreNotEqual(first.Token("a"), second.Token("a"));
        Assert.IsTrue(AffinityCookies.ValidName("Synthetic-Affinity"));
        Assert.IsFalse(AffinityCookies.ValidName("invalid;cookie"));
        var fingerprint = new string('A', 64);
        ClientRevocation.Validate([fingerprint], ClientAuthentication.Strict);
        Assert.ThrowsExactly<InvalidOperationException>(() => ClientRevocation.Validate([fingerprint], ClientAuthentication.Passthrough));
        Assert.ThrowsExactly<InvalidOperationException>(() => ClientRevocation.Validate(["synthetic"], ClientAuthentication.Strict));
    }

    [TestMethod]
    public async Task ErrorPagesAreListenerScopedAndAccessRecordOmitsQueryAndHeaders()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".html");
        try
        {
            File.WriteAllText(path, "<html>Synthetic error</html>");
            var config = new GatewayConfiguration();
            config.ErrorPages[502] = path;
            config.Listeners["strict"] = new() { ErrorPages = new() { [400] = path } };
            var errors = new GatewayErrors(config);
            var context = new DefaultHttpContext();
            context.Request.Host = new("strict.synthetic.test");
            context.Request.Path = "/synthetic";
            context.Request.QueryString = new("?key=synthetic-secret");
            context.Request.Headers["Authorization"] = "synthetic-token";
            context.Response.Body = new MemoryStream();
            var access = new GatewayAccessLog(context) { ListenerName = "strict", RuleName = "synthetic-rule" };
            await errors.WriteAsync(context, access, 502, "NoHealthyBackend");
            Assert.AreEqual("Bad Gateway", System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
            Assert.AreEqual(access.TransactionId, context.Response.Headers["X-AppGW-Trace-Id"].ToString());
            var logger = new RecordingLogger();
            access.Complete(logger, true);
            Assert.AreEqual(access.TransactionId, logger.Values["TransactionId"]);
            Assert.AreEqual("strict", logger.Values["ListenerName"]);
            Assert.AreEqual("NoHealthyBackend", logger.Values["ErrorInfo"]);
            Assert.AreEqual(502, logger.Values["HttpStatus"]);
            Assert.AreEqual("/synthetic", logger.Values["RequestUri"]);
            Assert.IsFalse(logger.Values.Values.Any(value => value?.ToString()?.Contains("synthetic-secret", StringComparison.Ordinal) == true ||
                value?.ToString()?.Contains("synthetic-token", StringComparison.Ordinal) == true));
            var other = new DefaultHttpContext();
            other.Response.Body = new MemoryStream();
            await errors.WriteAsync(other, new GatewayAccessLog(other), 502, "NoHealthyBackend");
            Assert.AreEqual("text/html; charset=utf-8", other.Response.ContentType);
            config.ErrorPages[404] = path;
            Assert.ThrowsExactly<InvalidOperationException>(() => new GatewayErrors(config));
        }
        finally { File.Delete(path); }
    }

    private sealed class RecordingLogger : ILogger
    {
        internal Dictionary<string, object?> Values { get; private set; } = new();
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Values = ((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value);
    }
}
