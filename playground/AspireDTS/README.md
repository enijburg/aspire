# AspireDTS Playground

A .NET Aspire playground that demonstrates how to wire up the [Azure Durable Task Scheduler (DTS)](https://learn.microsoft.com/en-us/azure/azure-functions/durable/durable-task-scheduler/durable-task-scheduler) emulator and a SQL Server database for local development.

The orchestration backend uses Aspire's built-in Durable Task Scheduler integration (`AddDurableTaskScheduler`, `RunAsEmulator`, and `AddTaskHub`). Aspire injects the task hub connection string through `WithReference`; the worker and client read it using `GetConnectionString("taskhub")`.

## Architecture

```mermaid
graph LR
    subgraph AspireDTS.AppHost
        dts["dts-emulator\n(container)"]
        sql["sql\n(SQL Server)"]
        db[(aspiredts)]
        worker["worker\n(Worker)"]
        client["client\n(Client)"]

        sql --> db
        dts -- ConnectionStrings__taskhub --> worker
        dts -- ConnectionStrings__taskhub --> client
        db -. WithReference .-> worker
    end
```

## Projects

| Project | Description |
|---|---|
| **AspireDTS.AppHost** | Aspire orchestrator. Registers the DTS emulator container, SQL Server, the worker, and the client. |
| **AspireDTS.Worker** | .NET Worker Service. Registers `HelloOrchestrator` and `SayHelloActivity` with the DTS backend using `UseDurableTaskScheduler`. |
| **AspireDTS.Client** | .NET Worker Service. Schedules a `HelloOrchestrator` instance against the DTS backend, waits for it to complete, and logs the result. Starts with `WithExplicitStart`. |
| **AspireDTS.ServiceDefaults** | Shared Aspire service defaults (OpenTelemetry, health checks). |

## AppHost Configuration

```csharp
// Aspire's built-in DTS emulator and task hub for local development.
var dts = builder.AddDurableTaskScheduler("dts-emulator")
    .RunAsEmulator();
var hub = dts.AddTaskHub("taskhub")
    .WithTaskHubName("default");

var sql = builder.AddSqlServer("sql")
    .WithLifetime(ContainerLifetime.Persistent);
var db = sql.AddDatabase("aspiredts");

builder.AddDotnetProject("worker", "../AspireDTS.Worker/AspireDTS.Worker.csproj")
    .WithReference(db)
    .WaitFor(sql)
    .WithReference(hub)
    .WaitFor(hub);

builder.AddDotnetProject("client", "../AspireDTS.Client/AspireDTS.Client.csproj")
    .WithReference(hub)
    .WaitFor(hub)
    .WithExplicitStart();
```

## DTS Emulator Endpoints

| Name | Target Port | Purpose |
|---|---|---|
| `grpc` | 8080 | gRPC endpoint used by the worker and client to connect to DTS |
| `http` | 8081 | HTTP endpoint |
| `dashboard` | 8082 | Built-in DTS emulator dashboard for inspecting orchestration state |

Aspire manages the emulator endpoints, dashboard URL, task hub name and resolved connection string. DTS hosting APIs remain experimental (`ASPIREDURABLETASK001`).

## Worker

```csharp
builder.Services.AddDurableTaskWorker(workerBuilder =>
{
    workerBuilder.UseDurableTaskScheduler(dtsConnectionString);
    workerBuilder.AddTasks(registry =>
    {
        registry.AddOrchestrator<HelloOrchestrator>();
        registry.AddActivity<SayHelloActivity>();
    });
});
```

### `HelloOrchestrator`

Calls `SayHelloActivity` for Tokyo, London, and the input city **in parallel** using `Task.WhenAll`, then joins the results.

```csharp
var results = await Task.WhenAll(
    context.CallActivityAsync<string>(nameof(SayHelloActivity), "Tokyo"),
    context.CallActivityAsync<string>(nameof(SayHelloActivity), "London"),
    context.CallActivityAsync<string>(nameof(SayHelloActivity), input));

return string.Join(" ", results);
```

### `SayHelloActivity`

Returns `"Hello, {city}!"` and logs the city name.

## Client

The client uses the `AzureManaged` DurableTask client to connect to the same DTS emulator endpoint:

```csharp
builder.Services.AddDurableTaskClient(clientBuilder =>
{
    clientBuilder.UseDurableTaskScheduler(dtsConnectionString);
});
```

On startup it schedules a `HelloOrchestrator` instance with `"World"` as input, waits for completion, and logs the output.

## Package Additions

| Package | Used by | Purpose |
|---|---|---|
| `Aspire.Hosting.Azure.Functions` | AppHost | Durable Task Scheduler emulator and task hub hosting |
| `Aspire.Hosting.Dotnet` | AppHost | Path-based .NET project hosting |
| `Aspire.Hosting.SqlServer` | AppHost | SQL Server container hosting |
| `Microsoft.DurableTask.Worker.AzureManaged` | Worker | DTS-native worker with `UseDurableTaskScheduler` |
| `Microsoft.DurableTask.Client.AzureManaged` | Client | DTS-native client with `UseDurableTaskScheduler` |
| `Microsoft.Data.SqlClient` | Worker | SQL Server connectivity |

## Prerequisites

- .NET 10 SDK
- Aspire CLI 17.0
- Docker (for the DTS emulator and SQL Server containers)
