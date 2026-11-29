using AspireDTS.ServiceDefaults;
using AspireDTS.Worker;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.AzureManaged;

var builder = Host.CreateApplicationBuilder(args);

builder.AddServiceDefaults();

var dtsConnectionString =
    builder.Configuration.GetConnectionString("taskhub")
    ?? throw new InvalidOperationException("ConnectionStrings:taskhub is not set");

builder.Services.AddDurableTaskWorker(workerBuilder =>
{
    workerBuilder.UseDurableTaskScheduler(dtsConnectionString);
    workerBuilder.AddTasks(registry =>
    {
        registry.AddOrchestrator<HelloOrchestrator>();
        registry.AddActivity<SayHelloActivity>();
    });
});

var app = builder.Build();
await app.RunAsync();
