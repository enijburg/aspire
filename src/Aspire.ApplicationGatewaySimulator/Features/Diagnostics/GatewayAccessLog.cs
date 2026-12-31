using System.Diagnostics;
using Microsoft.AspNetCore.Connections.Features;

namespace Aspire.ApplicationGatewaySimulator.Features.Diagnostics;

// One access record per data-plane request, never logs headers, cookies, query values or certificates.
internal sealed partial class GatewayAccessLog(HttpContext context)
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly string _originalHost = context.Request.Host.Value ?? "";
    private readonly string _originalPath = context.Request.Path.Value ?? "/";
    internal string TransactionId { get; } = Guid.NewGuid().ToString("N");
    internal string? ListenerName { get; set; }
    internal string? RuleName { get; set; }
    internal string? BackendPoolName { get; set; }
    internal string? BackendSettingName { get; set; }
    internal string? BackendMember { get; set; }
    internal int? BackendStatus { get; set; }
    internal string? WafPolicyName { get; set; }
    internal string? WafRuleName { get; set; }
    internal string? WafAction { get; set; }
    internal string? ErrorInfo { get; set; }
    internal string? ClientCertificateVerification { get; set; }

    internal void Complete(ILogger logger, bool enabled)
    {
        var duration = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        Activity.Current?.SetTag("appgw.trace_id", TransactionId);
        Activity.Current?.SetTag("appgw.listener", ListenerName);
        Activity.Current?.SetTag("appgw.rule", RuleName);
        Activity.Current?.SetTag("appgw.backend_pool", BackendPoolName);
        Activity.Current?.SetTag("appgw.backend_setting", BackendSettingName);
        Activity.Current?.SetTag("appgw.backend_member", BackendMember);
        Activity.Current?.SetTag("appgw.error_info", ErrorInfo);
        Activity.Current?.SetTag("appgw.waf.policy", WafPolicyName);
        Activity.Current?.SetTag("appgw.waf.rule", WafRuleName);
        Activity.Current?.SetTag("appgw.waf.action", WafAction);
        var handshake = context.Features.Get<ITlsHandshakeFeature>();
        Activity.Current?.SetTag("appgw.tls.protocol", handshake?.Protocol.ToString());
        Activity.Current?.SetTag("appgw.tls.cipher_suite", handshake?.NegotiatedCipherSuite?.ToString());
        if (!enabled) return;
        Write(logger, TransactionId, ListenerName, RuleName, BackendPoolName, BackendSettingName, BackendMember,
            context.Request.Method, context.Request.Protocol, _originalHost, _originalPath,
            context.Response.StatusCode, BackendStatus, duration, ErrorInfo, ClientCertificateVerification,
            context.Connection.RemoteIpAddress?.ToString(), context.Connection.RemotePort,
            handshake?.Protocol.ToString(), handshake?.NegotiatedCipherSuite?.ToString());
    }

    [LoggerMessage(EventId = 200, Level = LogLevel.Information,
        Message = "ApplicationGatewayAccessLog TransactionId={TransactionId} ListenerName={ListenerName} RuleName={RuleName} BackendPoolName={BackendPoolName} BackendSettingName={BackendSettingName} BackendMember={BackendMember} HttpMethod={HttpMethod} HttpVersion={HttpVersion} OriginalHost={OriginalHost} RequestUri={RequestUri} HttpStatus={HttpStatus} BackendStatus={BackendStatus} TimeTaken={TimeTaken} ErrorInfo={ErrorInfo} SslClientVerify={SslClientVerify} ClientIp={ClientIp} ClientPort={ClientPort} SslProtocol={SslProtocol} SslCipher={SslCipher}")]
    private static partial void Write(ILogger logger, string transactionId, string? listenerName, string? ruleName,
        string? backendPoolName, string? backendSettingName, string? backendMember, string httpMethod, string httpVersion,
        string originalHost, string requestUri, int httpStatus, int? backendStatus, double timeTaken, string? errorInfo,
        string? sslClientVerify, string? clientIp, int clientPort, string? sslProtocol, string? sslCipher);
}
