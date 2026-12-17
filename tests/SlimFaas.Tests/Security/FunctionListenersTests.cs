using Microsoft.AspNetCore.Http;
using SlimFaas.Options;
using SlimFaas.Security;

namespace SlimFaas.Tests.Security;

public class FunctionListenersTests
{
    [Theory]
    [InlineData(5000, null)]
    [InlineData(null, 5001)]
    [InlineData(5001, 5001)]
    [InlineData(5001, 3262)]
    [InlineData(5003, 5000)]
    [InlineData(5001, 8080)]
    public void IncompleteOrConflictingPortConfigurationPreventsStartup(int? publicPort, int? privatePort)
    {
        var options = new SlimFaasOptions { PublicPort = publicPort, PrivatePort = privatePort };
        Assert.Throws<InvalidOperationException>(() => FunctionListeners.Create(options, [5000, 5001, 5003], 3262));
    }

    [Fact]
    public void SeparateListenersAreOptIn()
    {
        var options = new SlimFaasOptions();
        Assert.Null(FunctionListeners.Create(options, [5000], 3262));
        options.PublicPort = 5001;
        options.PrivatePort = 5000;
        Assert.Equal(new FunctionListeners(5001, 5000), FunctionListeners.Create(options, [5000, 5001], 3262));
    }

    [Theory]
    [InlineData("/ws")]
    [InlineData("/async-function-callback/name/id/success")]
    [InlineData("/internal/websocket/sync")]
    [InlineData("/wake-functions")]
    [InlineData("/data/sets")]
    public async Task PublicListenerOnlyServesInvocationRoutes(string path)
    {
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = 5001;
        context.Request.Path = path;
        await new FunctionListeners(5001, 5000).RouteAsync(context, _ => throw new InvalidOperationException());
        Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
    }
}
