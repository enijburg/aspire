# Aspire.Hosting.Ssms

Opt-in, local-development-only **Open in SSMS** dashboard command for a
`SqlServerDatabaseResource`. It resolves the current Aspire SQL endpoint and selected database,
opens SSMS, enters credentials through Windows UI Automation, connects, and verifies both
the Object Explorer connection and the database in a new query editor. No SQL is executed.

## Usage

Reference the library from a Windows-targeted AppHost (for example
`net10.0-windows`):

```xml
<PropertyGroup>
  <TargetFramework>net10.0-windows</TargetFramework>
</PropertyGroup>
<ItemGroup>
  <ProjectReference Include="path/to/Aspire.Hosting.Ssms/Aspire.Hosting.Ssms.csproj" />
</ItemGroup>
```

```csharp
using Aspire.Hosting.Ssms;

var builder = DistributedApplication.CreateBuilder(args);
var sql = builder.AddSqlServer("sql");
var database = sql.AddDatabase("synthetic-db")
    .WithSsmsCommand();

builder.Build().Run();
```

By default the integration discovers SSMS 22 or later under Program Files. If needed, use
`WithSsmsCommand(ssmsPath: @"C:\Program Files\Microsoft SQL Server Management Studio 22\Release\Common7\IDE\SSMS.exe")`.
Select **Open in SSMS** from the running database's dashboard menu. The operation runs on
the AppHost machine, not in the dashboard browser.

The package also provides a portable `net10.0` target with the same extension method.
It deliberately omits the command so cross-platform AppHosts can reference the package
without a Windows Desktop dependency. The Windows target references Microsoft Windows
Desktop's WPF framework for its UI Automation API only; there are no Windows Forms or
WPF windows in this integration. The command is also omitted in publish mode and on
noninteractive hosts.

## Safety and scope

- Use only with a disposable local development SQL Server and a secured local dashboard.
  Explicitly opt in for each database resource; shared/production databases are not supported.
- SQL Server username/password authentication and a loopback endpoint with the current
  Aspire published port are required. Integrated and Microsoft Entra authentication are
  out of scope.
- The connection string's encryption and server-certificate trust settings are retained.
  Hostname/pinned-certificate overrides are rejected rather than silently weakened.
  IPv4 loopback replaces localhost only when certificate trust is explicitly enabled.
- SSMS starts without a connection argument that could trigger premature sign-in;
  late credential resolution and process-scoped UI Automation fill and verify the dialog.
  No password is passed in process arguments, inherited application environment,
  clipboard, simulated keystrokes, persisted credentials or logs.
- The password is submitted once, only to the uniquely verified dialog and password
  control. Remember Password is disabled, and only the correct endpoint, login and
  requested query database count as success. Existing unrelated sessions are not reused.
- Cancellation and stage deadlines are cooperative (90 seconds startup, 10 seconds
  credential entry, 30 seconds verification). A blocking native UI Automation provider
  call cannot be forcibly interrupted; the in-process lease remains held until it
  returns. SSMS is never killed by this integration.

## Validation

The portable test project covers credential/target resolution, certificate policy,
redacted errors and identity matching. Windows compilation checks the actual UI Automation
implementation; neither establishes live SSMS compatibility.

Build and run the focused tests:

```powershell
dotnet build src/Aspire.Hosting.Ssms/Aspire.Hosting.Ssms.csproj
dotnet test --project tests/Aspire.Hosting.Ssms.Tests/Aspire.Hosting.Ssms.Tests.csproj
```

Before enabling this in a real AppHost, perform interactive Windows acceptance using an
unlocked desktop, matching integrity levels, an English-language SSMS 22 build and a
disposable SQL resource. Record the SSMS build, Windows version, locale and result:

1. Select the command; verify the new SSMS connection has the correct host/port and
   login and opens a new selected query tab on the requested database. No SQL is executed.
2. Repeat for two different databases and a regenerated local SQL password; confirm the
   current resource settings are used, not a saved connection.
3. Exercise initially hidden or late-loading connection dialogs, an authentication
   dropdown popup, and an unrelated running SSMS instance.
4. Exercise invalid credentials, unavailable database, unallocated or changed port,
   cancellation before and after submission, certificate failures and competing commands.
   The dashboard must not report success unless the connection and query database were
   verified; there must be no credential retry, clipboard use or process termination.
5. Check that Remember Password remains unchecked and automated output contains no secrets.
6. Confirm publish mode and a portable/noninteractive AppHost have no command.

This integration is a best-effort adapter for the SSMS 22 English dialog family.
Later major versions, different locales and other dialog variants require separate live
acceptance. On an unsupported or ambiguous UI, automation fails closed; finish manually
in the launched SSMS window if appropriate.

