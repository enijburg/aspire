using System.Text;
using System.Text.Json.Nodes;
using Aspire.ApiManagementSimulator;
using Aspire.GatewaySimulators;
using Microsoft.AspNetCore.Http;

namespace GatewaySimulation.Tests;

[TestClass]
public sealed class ValidateContentTests
{
    private const string Schema = """
        {"type":"object","properties":{"reference":{"type":"string","minLength":1},
        "quantity":{"type":"integer","minimum":1,"maximum":100}},
        "required":["reference","quantity"],"additionalProperties":false}
        """;

    [TestMethod]
    public async Task ValidRequest_IsNotConsumedAndDefaultSchemaIsResolved()
    {
        using var fixture = new Fixture(Schema);
        var policy = fixture.Policy(Validation(schemaId: false));
        const string payload = """{"reference":"synthetic-reference","quantity":2}""";
        var http = Context(payload, "Application/JSON; charset=utf-8");
        var forwarded = false;
        await policy.ExecuteAsync(http, async () =>
        {
            using var reader = new StreamReader(http.Request.Body, leaveOpen: true);
            Assert.AreEqual(payload, await reader.ReadToEndAsync());
            forwarded = true;
        });
        Assert.IsTrue(forwarded);
        Assert.AreEqual(0, Errors(http).Count);
    }

    [TestMethod]
    [DataRow("{", "InvalidJson")]
    [DataRow("{}", "SchemaMismatch")]
    [DataRow("{\"reference\":\"synthetic\",\"quantity\":\"2\"}", "SchemaMismatch")]
    [DataRow("{\"reference\":\"synthetic\",\"quantity\":0}", "SchemaMismatch")]
    [DataRow("{\"reference\":\"synthetic\",\"quantity\":2,\"extra\":true}", "SchemaMismatch")]
    [DataRow("{\"reference\":\"synthetic\",\"quantity\":1,\"quantity\":2}", "DuplicateJsonProperty")]
    public async Task InvalidRequests_PreventAndHaveSanitizedErrors(string payload, string reason)
    {
        using var fixture = new Fixture(Schema);
        var http = Context(payload);
        var policy = fixture.Policy(Validation(), onError:
            """<set-header name="X-Validation-Source"><value>@(context.LastError.Source)</value></set-header>""");
        await policy.ExecuteAsync(http, () => throw new AssertFailedException("Invalid body must not be forwarded."));
        Assert.AreEqual(400, http.Response.StatusCode);
        Assert.AreEqual("validate-content", http.Response.Headers["X-Validation-Source"].ToString());
        Assert.AreEqual(reason, Errors(http)[0]!["ValidationRule"]!.ToString());
        Assert.AreEqual("prevent", Errors(http)[0]!["Action"]!.ToString());
        Assert.AreEqual(reason, PolicyContext.Get(http).LastError!.Reason);
    }

    [TestMethod]
    [DataRow("detect", 1)]
    [DataRow("ignore", 0)]
    public async Task DetectAndIgnore_DoNotPrevent(string action, int count)
    {
        using var fixture = new Fixture(Schema);
        var http = Context("{}");
        Assert.IsTrue(await fixture.Policy(Validation(action)).ApplyAsync(http));
        Assert.AreEqual(count, Errors(http).Count);
        Assert.IsNull(PolicyContext.Get(http).LastError);
    }

    [TestMethod]
    [DataRow("prevent", false)]
    [DataRow("detect", true)]
    [DataRow("ignore", true)]
    public async Task UnspecifiedContentType_UsesConfiguredAction(string action, bool continues)
    {
        using var fixture = new Fixture(Schema);
        var http = Context("synthetic-value", "text/plain");
        Assert.AreEqual(continues, await fixture.Policy(Validation(unspecified: action)).ApplyAsync(http));
        Assert.AreEqual(action == "ignore" ? 0 : 1, Errors(http).Count);
    }

    [TestMethod]
    [DataRow("prevent", false)]
    [DataRow("detect", true)]
    [DataRow("ignore", true)]
    public async Task SizeCheck_UsesActualBodyEvenWithNoContentLength(string action, bool continues)
    {
        using var fixture = new Fixture(Schema);
        var http = Context("""{"reference":"synthetic-reference","quantity":2}""");
        http.Request.ContentLength = null;
        Assert.AreEqual(continues, await fixture.Policy(Validation(size: 10, sizeAction: action)).ApplyAsync(http));
        Assert.AreEqual(action == "ignore" ? 0 : 1, Errors(http).Count);
        if (action != "ignore") Assert.AreEqual("SizeExceeded", Errors(http)[0]!["ValidationRule"]!.ToString());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("application/vnd.synthetic+json")]
    public async Task ContentTypeMapping_UsesRegisteredJsonRule(string? contentType)
    {
        using var fixture = new Fixture(Schema);
        var http = Context("""{"reference":"synthetic-reference","quantity":2}""", contentType);
        const string map = """
            <content-type-map missing-content-type-value="application/json">
              <type from="application/vnd.synthetic+json" to="application/json"/>
            </content-type-map>
            """;
        Assert.IsTrue(await fixture.Policy(Validation(map: map)).ApplyAsync(http));
        Assert.AreEqual(0, Errors(http).Count);
    }

    [TestMethod]
    public async Task AdditionalPropertiesOverride_IsAppliedWithoutChangingRegisteredSchema()
    {
        using var fixture = new Fixture(Schema);
        const string payload = """{"reference":"synthetic-reference","quantity":2,"extra":true}""";
        Assert.IsTrue(await fixture.Policy(Validation(extra: """allow-additional-properties="true" """))
            .ApplyAsync(Context(payload)));
        Assert.IsFalse(await fixture.Policy(Validation()).ApplyAsync(Context(payload)));
    }

    [TestMethod]
    public async Task SchemaRef_ResolvesLocalPointersIncludingSiblingDefinitions()
    {
        using var fixture = new Fixture("""
            {"components":{"schemas":{"Envelope":{"type":"object","properties":{"value":{"$ref":"#/components/schemas/Value"}},"required":["value"]},
              "Value":{"type":"integer","minimum":7}}}}
            """);
        var policy = fixture.Policy(Validation(extra: """schema-ref="#/components/schemas/Envelope" """));
        Assert.IsTrue(await policy.ApplyAsync(Context("""{"value":7}""")));
        Assert.IsFalse(await policy.ApplyAsync(Context("""{"value":"7"}""")));
    }

    [TestMethod]
    [DataRow("{\"$ref\":\"https://synthetic.invalid/schema\"}")]
    [DataRow("{\"$ref\":\"#/missing\"}")]
    [DataRow("{\"$ref\":\"#\"}")]
    [DataRow("{\"$dynamicRef\":\"#synthetic\"}")]
    public void UnsupportedReferences_FailAtStartup(string schema)
    {
        using var fixture = new Fixture(schema);
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(Validation()));
    }

    [TestMethod]
    public void UnknownSchemaAndUnsupportedPolicyOptions_FailAtStartup()
    {
        using var fixture = new Fixture(Schema);
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(Validation().Replace("schema-id=\"synthetic\"", "schema-id=\"missing\"", StringComparison.Ordinal)));
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(Validation(extra: """case-insensitive-property-names="true" """)));
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(Validation(size: 1048577)));
        Assert.ThrowsExactly<InvalidOperationException>(() => fixture.Policy(Validation().Replace("validate-as=\"json\"", "validate-as=\"xml\"", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task OutboundPrevent_DiscardsInvalidBackendResponseAndRunsOnError()
    {
        using var fixture = new Fixture(Schema);
        var http = Context(null);
        using var output = new MemoryStream();
        http.Response.Body = output;
        await fixture.Policy("", outbound: Validation(), onError: "<set-body>Synthetic validation failure</set-body>")
            .ExecuteAsync(http, async () =>
            {
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync("""{"private":"synthetic-invalid"}""");
            });
        Assert.AreEqual(502, http.Response.StatusCode);
        Assert.AreEqual("Synthetic validation failure", Encoding.UTF8.GetString(output.ToArray()));
        Assert.AreEqual("outbound", PolicyContext.Get(http).LastError!.Section);
    }

    [TestMethod]
    public async Task OutboundDetect_PreservesBackendResponse()
    {
        using var fixture = new Fixture(Schema);
        var http = Context(null);
        using var output = new MemoryStream();
        http.Response.Body = output;
        const string payload = """{"synthetic":"invalid"}""";
        await fixture.Policy("", outbound: Validation("detect")).ExecuteAsync(http, async () =>
        {
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync(payload);
        });
        Assert.AreEqual(200, http.Response.StatusCode);
        Assert.AreEqual(payload, Encoding.UTF8.GetString(output.ToArray()));
        Assert.AreEqual("SchemaMismatch", Errors(http)[0]!["ValidationRule"]!.ToString());
    }

    private static JsonArray Errors(HttpContext http) => (JsonArray)PolicyContext.Get(http).Variables["validation"]!;

    private static string Validation(string action = "prevent", string unspecified = "prevent", int size = 1024,
        string sizeAction = "prevent", bool schemaId = true, string extra = "", string map = "") =>
        $"""
        <validate-content unspecified-content-type-action="{unspecified}" max-size="{size}"
            size-exceeded-action="{sizeAction}" errors-variable-name="validation">
          {map}
          <content type="application/json" validate-as="json" {(schemaId ? "schema-id=\"synthetic\"" : "")} action="{action}" {extra}/>
        </validate-content>
        """;

    private static DefaultHttpContext Context(string? body, string? contentType = "application/json")
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("synthetic.invalid");
        http.Request.ContentType = contentType;
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            http.Request.Body = new MemoryStream(bytes);
            http.Request.ContentLength = bytes.Length;
        }
        return http;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("synthetic-content-");
        private readonly GatewayOptions _options;

        internal Fixture(string schema)
        {
            var path = Path.Combine(_directory.FullName, "schema.json");
            File.WriteAllText(path, schema);
            _options = new GatewayOptions { PolicySchemaFiles = new() { ["synthetic"] = path },
                DefaultPolicySchema = "synthetic" };
        }

        internal InboundPolicy Policy(string inbound, string outbound = "", string onError = "")
        {
            var path = Path.Combine(_directory.FullName, "policy.xml");
            File.WriteAllText(path, $"<policies><inbound>{inbound}</inbound><outbound>{outbound}</outbound><on-error>{onError}</on-error></policies>");
            return InboundPolicy.Load(path, null, options: _options);
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }
}
