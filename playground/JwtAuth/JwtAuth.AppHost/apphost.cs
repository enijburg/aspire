using Aspire.Hosting.DevJwt;

var builder = DistributedApplication.CreateBuilder(args);

var devJwt = builder.AddSharedDevJwtAuthority();

var apiOne = builder.AddDotnetProject("api-one", "../JwtAuth.ApiOne/JwtAuth.ApiOne.csproj")
    .WithSharedDevJwt(devJwt);
var apiTwo = builder.AddDotnetProject("api-two", "../JwtAuth.ApiTwo/JwtAuth.ApiTwo.csproj")
    .WithSharedDevJwt(devJwt);

builder.AddDotnetProject("tests", "../JwtAuth.Tests/JwtAuth.Tests.csproj")
    .WithSharedDevJwt(devJwt)
    .WithCurrentDevJwtToken(devJwt)
    .WithNewDevJwtToken(devJwt, name: "api-one-user", subject: "api-one-user", roles: ["api-one"])
    .WithNewDevJwtToken(devJwt, name: "both-user", subject: "both-user", roles: ["api-one", "api-two"])
    .WithNewDevJwtToken(devJwt, name: "api-two-user", subject: "api-two-user", roles: ["api-two"])
    .WithNewDevJwtToken(devJwt, name: "noscopes", subject: "test-bare")
    .WithReference(apiOne)
    .WithReference(apiTwo)
    .WaitFor(apiOne)
    .WaitFor(apiTwo)
    .WithEnvironment("ASPIRE_INTEGRATION_TEST_MODE", "apphost")
    .WithArgs("--settings", "test.runsettings")
    .WithExplicitStart();


await builder.Build().RunAsync();

