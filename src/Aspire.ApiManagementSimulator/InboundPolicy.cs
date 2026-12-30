using Aspire.GatewaySimulators;
using Yarp.ReverseProxy.Forwarder;

namespace Aspire.ApiManagementSimulator;

// Request execution only; policy compilation and scope composition belong to PolicyDocument.
internal sealed class InboundPolicy(PolicyDocument document)
{
    private readonly PolicyDocument _document = document;
    public string? BackendAddress => _document.BackendAddress;
    internal IEnumerable<string> Describe() => _document.Describe();

    public static InboundPolicy Load(string? path, string? protectedHeader, TimeProvider? clock = null,
        string? signingKeyFile = null, GatewayOptions? options = null, PolicyServices? services = null) =>
        new(PolicyDocument.Load(path, protectedHeader, clock, signingKeyFile, options, services));

    // Test/standalone inbound execution surface; typed outcomes are used by slices.
    public async Task<bool> ApplyAsync(HttpContext http)
    {
        var context = PolicyContext.Create(http, _document.Settings, _document.Clock, _document.Services);
        var scope = _document.Resolve(context);
        var result = scope is null ? OperationNotFound(context) : await scope["inbound"].ApplyAsync(http);
        if (result.Flow == PolicyFlow.Reject) await HandleErrorAsync(context, scope ?? _document.Global, result);
        return result.Flow == PolicyFlow.Continue;
    }

    private static PolicyOutcome OperationNotFound(PolicyContext context) =>
        PolicyOutcome.Reject(context, 404, "configuration", "OperationNotFound", "No configured operation matched.");

    internal async Task ExecuteAsync(HttpContext http, Func<Task> forward, bool supportsResponseHook = false)
    {
        var context = PolicyContext.Create(http, _document.Settings, _document.Clock, _document.Services);
        var resolved = _document.Resolve(context);
        var scope = resolved ?? _document.Global;
        var originalBody = http.Response.Body;
        BoundedPolicyStream? buffer = null;
        void EnsureBuffer()
        {
            if (buffer is not null) return;
            buffer = new BoundedPolicyStream();
            http.Response.Body = buffer;
            context.ResponseIsBuffered = true;
        }

        // Standalone test callers do not have a pre-body response hook.
        if (!supportsResponseHook && (scope["outbound"].Count > 0 || scope["on-error"].Count > 0))
            EnsureBuffer();

        try
        {
            PolicyOutcome result;
            try
            {
                result = resolved is null ? OperationNotFound(context) : await scope["inbound"].ApplyAsync(http);
                if (result.Flow == PolicyFlow.Continue)
                {
                    context.Section = "backend";
                    result = await scope["backend"].ApplyAsync(http);
                    if (result.Flow == PolicyFlow.Continue)
                    {
                        if (scope["outbound"].MayReadRequestBody || scope["on-error"].MayReadRequestBody)
                            context.PrepareForwardCapture();
                        if (scope["outbound"].RequiresResponseBuffer || scope["outbound"].MayReadRequestBody || context.ForwardOptions?.BufferResponse == true)
                            EnsureBuffer();

                        PolicyOutcome? headerOutcome = null;
                        if (supportsResponseHook)
                        {
                            context.OnBackendHeaders = async () =>
                            {
                                if (context.ForwardOptions?.FailOnErrorStatus == true && http.Response.StatusCode >= 400)
                                {
                                    headerOutcome = BackendStatusFailure(context);
                                    return false;
                                }
                                if (buffer is not null) return true;
                                context.Section = "outbound";
                                headerOutcome = await scope["outbound"].ApplyAsync(http);
                                if (headerOutcome.Value.Flow != PolicyFlow.Continue) return false;
                                if (http.Response.StatusCode == 204)
                                {
                                    http.Response.ContentLength = null;
                                    return false;
                                }
                                if (http.Response.StatusCode == 304) return false;
                                return true;
                            };
                        }

                        await forward();
                        if (http.Features.Get<IForwarderErrorFeature>() is { } forwardError)
                            result = ForwardFailure(context, 502, forwardError.Error.ToString(), "Backend forwarding failed.");
                        else if (headerOutcome is { } outcome)
                            result = outcome;
                        else if (context.ForwardOptions?.FailOnErrorStatus == true && http.Response.StatusCode >= 400)
                            result = BackendStatusFailure(context);
                        else
                        {
                            context.Section = "outbound";
                            if (buffer is not null) context.ResponseBody = new PolicyBody(buffer.ToArray());
                            result = await scope["outbound"].ApplyAsync(http);
                        }
                    }
                }
            }
            catch (PolicyBodyLimitException)
            {
                result = PolicyOutcome.Reject(context, context.Section == "inbound" ? 413 : 502,
                    "body", "BodyLimitExceeded", "Policy body limit exceeded.");
            }
            catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
            {
                result = PolicyOutcome.Reject(context, 502, "policy", "Timeout", "Policy execution timed out.");
            }
            catch (Exception) when (!http.RequestAborted.IsCancellationRequested)
            {
                result = PolicyOutcome.Reject(context, 500, "policy", "ExpressionOrExecutionFailure", "Policy execution failed.");
            }

            if (result.Flow == PolicyFlow.Reject)
            {
                if (http.Response.HasStarted) { http.Abort(); return; }
                if (scope["on-error"].Count > 0) EnsureBuffer();
                if (!await HandleErrorAsync(context, scope, result)) return;
            }
            if (buffer is not null && !http.RequestAborted.IsCancellationRequested)
            {
                http.Response.Body = originalBody;
                if (HttpMethods.IsHead(http.Request.Method) || http.Response.StatusCode is 204 or 304)
                {
                    if (http.Response.StatusCode == 204) http.Response.ContentLength = null;
                }
                else
                {
                    if (context.ResponseBodyChanged) http.Response.ContentLength = buffer.Length;
                    buffer.Position = 0;
                    await buffer.CopyToAsync(originalBody, http.RequestAborted);
                }
            }
        }
        finally
        {
            context.OnBackendHeaders = null;
            context.FinishForwardCapture();
            if (buffer is not null)
            {
                http.Response.Body = originalBody;
                buffer.Dispose();
            }
        }
    }

    private static PolicyOutcome BackendStatusFailure(PolicyContext context) =>
        ForwardFailure(context, context.Http.Response.StatusCode, "BackendErrorStatus", "Backend returned an error status.");

    private static PolicyOutcome ForwardFailure(PolicyContext context, int status, string reason, string message)
    {
        var previous = context.Location;
        var previousSection = context.Section;
        context.Section = "backend";
        context.Location = context.ForwardLocation ?? previous;
        try
        {
            return PolicyOutcome.Reject(context, status, "forward-request", reason, message);
        }
        finally { context.Location = previous; context.Section = previousSection; }
    }

    private static async Task<bool> HandleErrorAsync(PolicyContext context, IReadOnlyDictionary<string, PolicyPipeline> scope,
        PolicyOutcome failure)
    {
        var http = context.Http;
        if (http.Response.HasStarted) { http.Abort(); return false; }
        await context.ApplyRejectionAsync(failure);
        context.Section = "on-error";
        var result = await scope["on-error"].ApplyAsync(http);
        if (result.Flow == PolicyFlow.Reject)
        {
            if (http.Response.HasStarted) { http.Abort(); return false; }
            // Never recurse or let a failed error handler replace the original
            // authentication/throttling response or its required headers.
            await context.ApplyRejectionAsync(result.Error is { Source: "validate-content", Reason: not ("PolicyExecutionFailure" or "BodyLimitExceeded") }
                ? result : failure);
        }
        if (http.Response.StatusCode == failure.Status && failure.Headers is { } requiredHeaders)
            foreach (var (name, value) in requiredHeaders)
                if (!http.Response.Headers.ContainsKey(name)) http.Response.Headers[name] = value;
        return true;
    }

}
