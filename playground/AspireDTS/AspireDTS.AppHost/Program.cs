var builder = DistributedApplication.CreateBuilder(args);

// Aspire's built-in DTS emulator and task hub for local development.
var dts = builder.AddDurableTaskScheduler("dts-emulator")
    .RunAsEmulator();
var hub = dts.AddTaskHub("taskhub")
    .WithTaskHubName("default");

// SQL Server with a persistent lifetime so data survives AppHost restarts.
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

await builder.Build().RunAsync();
