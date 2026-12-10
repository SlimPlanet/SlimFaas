using SlimFaas.Options;

namespace SlimFaas.Security;

internal sealed record FunctionListeners(int PublicPort, int PrivatePort)
{
    internal static FunctionListeners? Create(SlimFaasOptions options, IList<int> declaredPorts, int raftPort)
    {
        if (options.PublicPort is null && options.PrivatePort is null)
            return null;

        if (options.PublicPort is not int publicPort || options.PrivatePort is not int privatePort ||
            publicPort == privatePort || !IsHttpPort(publicPort) || !IsHttpPort(privatePort))
            throw new InvalidOperationException("SlimFaas:PublicPort and PrivatePort must be distinct, declared HTTP ports separate from Raft and WebSocket.");

        return new(publicPort, privatePort);

        bool IsHttpPort(int port) => port is > 0 and <= 65535 && port != raftPort &&
            port != options.WebSocketPort && declaredPorts.Contains(port);
    }

    internal Task RouteAsync(HttpContext context, RequestDelegate next)
    {
        int port = context.Connection.LocalPort;
        PathString path = context.Request.Path;
        bool invocation = path.StartsWithSegments("/function", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWithSegments("/async-function", StringComparison.OrdinalIgnoreCase);
        if (invocation && (port == PublicPort || port == PrivatePort))
        {
            context.Features.Set(this);
        }
        else if (invocation || port == PublicPort)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return next(context);
    }

    internal static bool? AllowsPrivateInvocation(HttpContext context) =>
        context.Features.Get<FunctionListeners>() is { } listeners ? context.Connection.LocalPort == listeners.PrivatePort : null;

    internal static IResult Denied(HttpContext context) => context.Features.Get<FunctionListeners>() is null
        ? Results.NotFound() : Results.StatusCode(StatusCodes.Status403Forbidden);
}
