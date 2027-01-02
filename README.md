# Aspire

This solution targets Aspire 17.0 and .NET 10. It demonstrates Aspire hosting setups with custom extensions where the platform does not provide equivalent functionality.

Install the matching [Aspire CLI](https://aspire.dev/get-started/install-cli/) before building or running the AppHosts.

## Build and test

Use the .NET 10 SDK or later. The repository selects Microsoft.Testing.Platform in `global.json` rather than VSTest.

```powershell
aspire --version
dotnet restore Aspire.slnx
dotnet build Aspire.slnx --no-restore
dotnet test --solution Aspire.slnx --no-build
```

## Gateway simulators

Two independent, development-only hosting integrations provide a local YARP-based gateway
data plane, including optional mutual TLS, certificate-derived synthetic test identities,
and a deliberately limited API policy subset with conditional execution,
secondary requests, and response/error stages:

- [Aspire.Hosting.ApplicationGatewaySimulator](src/Aspire.Hosting.ApplicationGatewaySimulator/README.md)
- [Aspire.Hosting.ApiManagementSimulator](src/Aspire.Hosting.ApiManagementSimulator/README.md)
- [GatewaySimulation playground](playground/GatewaySimulation/README.md)

The playground builds the container images from source, creates fresh test
certificates and runs the same MSTest tests inside or outside Aspire. Docker is
required for the gateway playground and its integration tests. No Azure resource or
production credential is required. These are behavioral test simulators, not Azure
service replacements.

## Aspire.Hosting.Ssms

Adds an **Open in SSMS** dashboard command for a local SQL database resource.
The Windows-targeted integration automates SQL authentication and verifies the selected
query database without using the clipboard or passing passwords on the command line.
The portable target omits the command.

See [Aspire.Hosting.Ssms](src/Aspire.Hosting.Ssms/README.md) for setup, usage and
interactive Windows acceptance.

## Aspire.Testing.MSTest

A reusable library providing `AspireIntegrationTestHost` — an `IHost` implementation with a fluent builder API for Aspire integration tests. It supports dual-mode execution:

- **AppHost mode** — when launched by the Aspire orchestrator, the host uses Aspire service-discovery URIs for named `HttpClient` instances.
- **Standalone mode** — when launched from Test Explorer, ReSharper, or CI, the host builds and starts a `DistributedApplication` itself, waits for resources, and resolves endpoints directly.

### Usage

```csharp
var testHost = await AspireIntegrationTestHost.CreateBuilder()
    .WithResource("api-one")
    .WithResource("api-two")
    .WithActivitySource("MyTests")
    .WithServiceDefaults(builder => builder.AddServiceDefaults())
    .WithStandaloneBuilder(() =>
        DistributedApplicationTestingBuilder.CreateAsync<MyAppHost>())
    .BuildAsync();

await testHost.StartAsync();

// IHost.Services — no indirection needed
var client = testHost.CreateClient("api-one");

// Cleanup
await testHost.DisposeAsync();
```

Key features:
- Implements `IHost` and `IAsyncDisposable` for standard compatibility
- Fluent builder via `AspireIntegrationTestHost.CreateBuilder()`
- Explicit ownership marker (`ASPIRE_INTEGRATION_TEST_MODE=apphost` on the test resource), or explicit execution mode
- Named `HttpClient` registration with service-discovery or direct endpoint resolution
- OpenTelemetry activity source registration for test span visibility
- Certificate validation by default; per-client explicit development certificate opt-in
- Cancellable standalone startup with a configurable timeout
- Startup log buffering with `FlushStartupLog()` for proper test output attribution

### After startup

![Resources](docs/assets/JWTScreenshot1.png)

### Executing tests can be done repeatedly by clicking the manual start button, this works both in debug as in normal execution.

![Traces](docs/assets/JWTScreenshot2.png)

Test expectations and outcomes are logged as details

![Trace details](docs/assets/JWTScreenshot6.png)

Full structured logging from tests

![Structured logs](docs/assets/JWTScreenshot3.png)

Console logs in Aspire show full test output

![Console logging](docs/assets/JWTScreenshot4.png)

Executing the same tests from the Test Explorer in Visual Studio gives the same results. This can be used to run integration tests in the pipelines.

![Test Runner](docs/assets/JWTScreenshot5.png)

## AspireGroupSupport

This project demonstrates group aggregation of child resource with combined states. It uses the custom extensions from this repository with services that watch child resources, compute an aggregate status (e.g., Running, Starting, Finished), and publish updates to parent resources.

Key components:
- `AddGroup`: Create an aribitrary group as placeholder or child resources.
- `AggregateStatusFromChildrenService`: Observes child resource snapshots and derives a parent state.
- Known resource states: `Running`, `Starting`, `Waiting`, `NotStarted`, `Active`, `Finished`, and failure-related states.
- Notifications: Publishes aggregated updates so parent resources reflect the latest child states.

Usage:
- Run the solution in Visual Studio or `aspire run` from root.

```csharp
var step1 = builder.AddExecutable("step1", "powershell.exe", builder.AppHostDirectory)
    .WithArgs(
        "-NoLogo",
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy", "Bypass",
        "-Command",
        "Write-Host 'Setup...'; Start-Sleep -Seconds 3; Write-Host 'Done.'");

var step2 = builder.AddExecutable("step2", "powershell.exe", builder.AppHostDirectory)
    .WithArgs(
        "-NoLogo",
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy", "Bypass",
        "-Command",
        "Write-Host 'Setup...'; Start-Sleep -Seconds 6; Write-Host 'Done.'");

builder.AddGroup("my-group")
    .WithChildRelationship(step1)
    .WithChildRelationship(step2);
```


![alt text](docs/assets/GroupDemoSucceed.gif)


```csharp
var step2 = builder.AddExecutable("step2", "powershell.exe", builder.AppHostDirectory)
    .WithArgs(
        "-NoLogo",
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy", "Bypass",
        "-Command",
        "Write-Host 'Setup...'; Start-Sleep -Seconds 6; Write-Error 'Step2 failed'; exit 1");
```

![alt text](docs/assets/GroupDemoFailed.gif)
