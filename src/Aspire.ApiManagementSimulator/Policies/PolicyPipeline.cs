using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Aspire.ApiManagementSimulator;

// Compiled, ordered policy slices; each step owns its own parsing and execution.
internal sealed class PolicyPipeline
{
    internal const string TelemetryName = "Aspire.ApiManagementSimulator.Policies";
    private static readonly ActivitySource Activities = new(TelemetryName);
    private static readonly Meter Meter = new(TelemetryName);
    private static readonly Counter<long> Executions = Meter.CreateCounter<long>("apim.policy.executions");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("apim.policy.duration", "ms");
    private readonly List<Step> _steps = [];

    internal int Count => _steps.Count;

    internal void Add(string name, Func<HttpContext, Task<bool>> execute) =>
        _steps.Add(new Step(name, execute));

    internal async Task<bool> ApplyAsync(HttpContext context)
    {
        foreach (var step in _steps)
        {
            using var activity = Activities.StartActivity("apim.policy." + step.Name);
            var started = Stopwatch.GetTimestamp();
            var outcome = "error";
            try
            {
                var proceed = await step.Execute(context);
                outcome = proceed ? "continue" : "reject";
                if (!proceed)
                {
                    activity?.SetTag("http.response.status_code", context.Response.StatusCode);
                    return false;
                }
            }
            catch
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                var policy = PolicyContext.Get(context);
                policy.LastError ??= new(step.Name, "PolicyExecutionFailure", "Policy execution failed.", policy.Section);
                throw;
            }
            finally
            {
                // Only bounded policy names and outcomes. Never include request headers, keys or tokens.
                activity?.SetTag("apim.policy.name", step.Name);
                activity?.SetTag("apim.policy.outcome", outcome);
                var tags = new TagList
                {
                    { "apim.policy.name", step.Name },
                    { "apim.policy.outcome", outcome }
                };
                Executions.Add(1, tags);
                Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
            }
        }
        return true;
    }

    private sealed record Step(string Name, Func<HttpContext, Task<bool>> Execute);
}
