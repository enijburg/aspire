using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Aspire.ApiManagementSimulator;

// Each policy slice owns its parsing and execution. Pipeline owns ordering and failure semantics.
internal sealed class PolicyPipeline
{
    internal const string TelemetryName = "Aspire.ApiManagementSimulator.Policies";
    private static readonly ActivitySource Activities = new(TelemetryName);
    private static readonly Meter Meter = new(TelemetryName);
    private static readonly Counter<long> Executions = Meter.CreateCounter<long>("apim.policy.executions");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("apim.policy.duration", "ms");
    private readonly List<Step> _steps = [];

    internal int Count => _steps.Count;
    internal bool HasForward => _steps.Any(step => step.Name == "forward-request" || step.Inherited?.HasForward == true);
    internal bool RequiresResponseBuffer => _steps.Any(step => step.RequiresResponseBuffer);
    internal string Describe() => string.Join(", ", _steps.Select(step => step.Inherited is not null
        ? step.Inherited.Describe() : step.Location.Scope + "/" + step.Name +
            (step.Location.Id is null ? "" : "#" + step.Location.Id) +
            (step.Branches is { Count: > 0 } branches ? " [" + string.Join(" | ", branches.Select(branch => branch.Describe())) + "]" : "")));
    internal bool MayReadRequestBody => _steps.Any(step => step.CaptureRequestBody || step.MayReadRequestBody);

    internal void Add(string name, Func<HttpContext, Task<PolicyOutcome>> execute,
        bool captureRequestBody = false, bool mayReadRequestBody = false, bool requiresResponseBuffer = false,
        PolicyLocation? location = null, PolicyPipeline? inherited = null, IReadOnlyList<PolicyPipeline>? branches = null) =>
        _steps.Add(new Step(name, execute, captureRequestBody, mayReadRequestBody, requiresResponseBuffer,
            location ?? new PolicyLocation("global", name, null), inherited, branches));

    internal async Task<PolicyOutcome> ApplyAsync(HttpContext http)
    {
        var context = PolicyContext.Get(http);
        foreach (var step in _steps)
        {
            using var activity = Activities.StartActivity("apim.policy." + step.Name);
            var started = Stopwatch.GetTimestamp();
            var outcome = "error";
            var previous = context.Location;
            context.Location = step.Location;
            try
            {
                if (step.CaptureRequestBody) await context.CaptureRequestAsync();
                var result = await step.Execute(http);
                outcome = result.Flow switch { PolicyFlow.Continue => "continue", PolicyFlow.ReturnResponse => "respond", _ => "reject" };
                if (result.Flow != PolicyFlow.Continue)
                {
                    activity?.SetTag("http.response.status_code",
                        result.Flow == PolicyFlow.Reject ? result.Status : http.Response.StatusCode);
                    return result;
                }
            }
            catch (PolicyBodyLimitException)
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                return PolicyOutcome.Reject(context, context.Section is "inbound" or "backend" ? 413 : 502,
                    step.Name, "BodyLimitExceeded", "Policy body limit exceeded.");
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                return PolicyOutcome.Reject(context, 502, step.Name, "Timeout", "Policy execution timed out.");
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                activity?.SetStatus(ActivityStatusCode.Error);
                return PolicyOutcome.Reject(context, 500, step.Name, "PolicyExecutionFailure", "Policy execution failed.");
            }
            finally
            {
                context.Location = previous;
                activity?.SetTag("apim.policy.name", step.Name);
                activity?.SetTag("apim.policy.outcome", outcome);
                var tags = new TagList { { "apim.policy.name", step.Name }, { "apim.policy.outcome", outcome } };
                Executions.Add(1, tags);
                Duration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, tags);
            }
        }
        return PolicyOutcome.Continue;
    }

    private sealed record Step(string Name, Func<HttpContext, Task<PolicyOutcome>> Execute,
        bool CaptureRequestBody, bool MayReadRequestBody, bool RequiresResponseBuffer,
        PolicyLocation Location, PolicyPipeline? Inherited, IReadOnlyList<PolicyPipeline>? Branches);
}
